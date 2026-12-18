using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinCon;

internal sealed class FilePath
{
    public string Requested { get; }
    public string Resolved { get; }
    public bool Exists { get; }
    public bool IsDirectory { get; }

    private FilePath(string requested, string resolved, bool exists, bool isDirectory)
    {
        Requested = requested;
        Resolved = resolved;
        Exists = exists;
        IsDirectory = isDirectory;
    }

    public static FilePath Resolve(string path, string baseDirectory) =>
        ResolveWithInfo(path, baseDirectory, out _);

    // The handle used to resolve the path already supplies size, attributes and write time.
    internal static FilePath ResolveWithInfo(string path, string baseDirectory, out FileInformation info)
    {
        var requested = Normalize(path, baseDirectory);
        var candidate = requested;
        var remaining = new Stack<string>();

        while (true)
        {
            using var handle = OpenPath(candidate, followLinks: true);
            if (!handle.IsInvalid)
            {
                if (GetFileType(handle) != 1)
                    throw new ArgumentException("Expected a file or directory path.");
                if (!GetFileInformationByHandle(handle, out info))
                    throw LastIoError("Could not inspect the file.");

                var directory = (info.Attributes & FileAttributes.Directory) != 0;
                var resolved = GetFinalPath(handle);
                if (remaining.Count == 0)
                    return new FilePath(requested, resolved, true, directory);
                if (!directory)
                    throw new DirectoryNotFoundException("A path component is not a directory.");
                foreach (var part in remaining)
                    resolved = Path.Combine(resolved, part);
                info = default; // The open handle was for an ancestor, not the missing entry.
                return new FilePath(requested, resolved, false, false);
            }

            var error = Marshal.GetLastPInvokeError();
            if (error is not (2 or 3))
                throw IoError(error, "Could not open the file.");

            // A missing link target cannot be treated as a plain, creatable path.
            using var link = OpenPath(candidate, followLinks: false);
            if (!link.IsInvalid)
                throw new FileNotFoundException("The file link target was not found.");

            var parent = Path.GetDirectoryName(candidate);
            if (string.IsNullOrEmpty(parent))
                throw new DirectoryNotFoundException("The drive or share was not found.");
            remaining.Push(Path.GetFileName(candidate));
            candidate = parent;
        }
    }

    public static bool Contains(string parent, string path) =>
        string.Equals(parent, path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    public static ulong AvailableBytes(string existingDirectory)
    {
        if (!GetDiskFreeSpaceEx(existingDirectory, out var available, out _, out _))
            throw LastIoError("Could not check the free space.");
        return available;
    }

    public static bool AreDifferentVolumes(string? sourceDirectory, string? destinationDirectory)
    {
        var sourceVolume = GetVolumeId(sourceDirectory);
        var destinationVolume = GetVolumeId(destinationDirectory);
        return sourceVolume is not null && destinationVolume is not null &&
            !string.Equals(sourceVolume, destinationVolume, StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetVolumeId(string? directory)
    {
        if (directory is null)
            return null;
        using var handle = OpenPath(directory, followLinks: true);
        if (handle.IsInvalid)
            return null;

        const uint volumeGuidAndOpenedName = 0x1 | 0x8;
        var path = ReadFinalPath(handle, volumeGuidAndOpenedName);
        const string volumePrefix = @"\\?\Volume{";
        if (path is null || !path.StartsWith(volumePrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var end = path.IndexOf('}', volumePrefix.Length);
        return end < 0 ? null : path[..(end + 1)];
    }

    public static void CheckMoveSharing(string path)
    {
        const uint deleteAccess = 0x00010000;
        using var handle = OpenPath(path, followLinks: false, desiredAccess: deleteAccess);
        if (!handle.IsInvalid)
            return;
        var error = Marshal.GetLastPInvokeError();
        if (error is 32 or 33)
            throw IoError(error, "The source is in use.");
        // A deletion ACL must not prevent copying. The actual delete is checked after the copy.
    }

    private static string Normalize(string path, string baseDirectory)
    {
        var normalized = path.Replace('/', '\\');
        var colon = normalized.IndexOf(':');
        if (string.IsNullOrWhiteSpace(normalized) ||
            normalized.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            normalized.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            normalized.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            (colon != -1 && (colon != 1 || normalized.IndexOf(':', colon + 1) >= 0)) ||
            (Path.IsPathRooted(normalized) && !Path.IsPathFullyQualified(normalized)))
            throw new ArgumentException("Expected a file or directory path.");

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(normalized, baseDirectory));
        var root = Path.GetPathRoot(full)!;
        if (root.StartsWith(@"\\", StringComparison.Ordinal) &&
            root.TrimEnd('\\').Split('\\')[^1].ToUpperInvariant() is "PIPE" or "MAILSLOT" or "IPC$")
            throw new ArgumentException("Expected a file or directory path.");
        foreach (var part in full[Math.Min(full.Length, root.Length)..].Split('\\'))
        {
            var device = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (part.EndsWith('.') || part.EndsWith(' ') ||
                device is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (device.Length == 4 && (device.StartsWith("COM") || device.StartsWith("LPT")) &&
                    "123456789¹²³".Contains(device[3])))
                throw new ArgumentException("Expected a file or directory path.");
        }
        return full;
    }

    private static SafeFileHandle OpenPath(string path, bool followLinks, uint desiredAccess = 0)
    {
        const uint backupSemantics = 0x02000000;
        const uint openReparsePoint = 0x00200000;
        return CreateFile(ToExtended(path), desiredAccess, FileShare.ReadWrite | FileShare.Delete, nint.Zero,
            FileMode.Open, backupSemantics | (followLinks ? 0u : openReparsePoint), nint.Zero);
    }

    public static string ToExtended(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        ? @"\\?\UNC\" + path[2..]
        : @"\\?\" + path;

    private static string GetFinalPath(SafeFileHandle handle)
    {
        var path = ReadFinalPath(handle, 0) ?? throw LastIoError("Could not resolve the physical path.");
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            path = path[4..];
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("The physical path is not a file path.");
        return Path.TrimEndingDirectorySeparator(path);
    }

    private static string? ReadFinalPath(SafeFileHandle handle, uint flags)
    {
        var buffer = new StringBuilder(260);
        var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, flags);
        if (length >= buffer.Capacity)
        {
            buffer = new StringBuilder(checked((int)length + 1));
            length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, flags);
        }
        return length == 0 || length >= buffer.Capacity ? null : buffer.ToString();
    }

    private static IOException LastIoError(string message) => IoError(Marshal.GetLastPInvokeError(), message);

    private static IOException IoError(int error, string message) =>
        new(message, unchecked((int)(0x80070000u | (uint)error)));

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerial;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint FileIndexHigh;
        public uint FileIndexLow;

        public readonly long Length => ((long)SizeHigh << 32) | SizeLow;
        public readonly DateTime ModifiedUtc => DateTime.FromFileTimeUtc(
            ((long)LastWriteTime.dwHighDateTime << 32) | (uint)LastWriteTime.dwLowDateTime);
    }

    [DllImport("Kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint desiredAccess, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("Kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("Kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);

    [DllImport("Kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);

    [DllImport("Kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
}
