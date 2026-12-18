using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinCon;

internal sealed partial class FileApi
{
    private static string ScratchMarker(string work) => ".wincon-compress-v1-" + Path.GetFileName(work)[8..];
    private const uint OpenLink = 0x00200000, DirectoryAccess = 0x02000000, DeleteAccess = 0x10000;
    // Two fixed 48-character file IDs precede the directory identity and format.
    private const int IdLength = 48, MembersSlot = 0, OutputSlot = IdLength, Header = 2 * IdLength;

    // Use the same OS directory identity as source verification. A marker copied
    // into a different folder, even under the same name, must not authorize deletion.
    private static string? ScratchIdentity(SafeFileHandle handle)
    {
        if (handle.IsInvalid || File.GetAttributes(handle).HasFlag(FileAttributes.ReparsePoint) ||
            !GetFileInformationByHandleEx(handle, 18, out var id, 24)) return null;
        return $"{id.Volume:x16}{id.Low:x16}{id.High:x16}";
    }

    private void RecordScratchFile(SafeFileHandle? marker, SafeFileHandle handle, int? slot)
    {
        if (marker == null) return;
        try
        {
            if (ScratchIdentity(handle) is { } token)
            {
                // Append the optional exclusion-list identity after the output name.
                // Existing markers without a list keep the same layout.
                if (slot is int offset) RandomAccess.Write(marker, Encoding.ASCII.GetBytes(token), offset);
                else RandomAccess.Write(marker, Encoding.ASCII.GetBytes(":" + token), RandomAccess.GetLength(marker));
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        logger.Warning("Compression scratch file identity unavailable, unidentified file will be retained");
    }

    // 7-Zip uses CREATE_NEW and shares its writer for reading. Pin the file against
    // replacement and require an active writer while our own worker is still alive.
    // A completed, unlocked file that just happens to have this name is not evidence.
    private async Task ObserveNewArchive(SafeFileHandle marker, string archive, Process worker, Task draining)
    {
        string path = FilePath.ToExtended(archive);
        try
        {
            for (int delay = 8; !draining.IsCompleted && !worker.HasExited; delay = Math.Min(delay * 2, 256))
            {
                using (var pin = CreateFileW(path, 0x80000000, FileShare.ReadWrite, 0, FileMode.Open, OpenLink, 0))
                {
                    if (!pin.IsInvalid)
                    {
                        if (File.GetCreationTimeUtc(pin) < worker.StartTime.ToUniversalTime()) return;
                        using var check = CreateFileW(path, 0x80000000, FileShare.Read, 0, FileMode.Open, OpenLink, 0);
                        if (check.IsInvalid && Marshal.GetLastPInvokeError() == 32 && !worker.HasExited)
                            RecordScratchFile(marker, pin, OutputSlot);
                        return;
                    }
                }
                await Task.WhenAny(draining, Task.Delay(delay));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            logger.Warning("Compression output could not be identified for recovery");
        }
    }

    private SafeFileHandle? MarkCompressionScratch(string work, string outputName)
    {
        SafeFileHandle? marker = null;
        try
        {
            using var directory = CreateFileW(FilePath.ToExtended(work), 0x80, FileShare.ReadWrite, 0,
                FileMode.Open, DirectoryAccess | OpenLink, 0);
            if (ScratchIdentity(directory) is not { } identity)
            {
                logger.Warning("Compression directory identity unavailable, startup recovery skipped for this job");
                return null;
            }
            marker = File.OpenHandle(Path.Combine(work, ScratchMarker(work)), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            RandomAccess.Write(marker, Encoding.ASCII.GetBytes($"{Path.GetFileName(work)}-{identity}:{outputName}"), Header);
            return marker; // held exclusively until the archive operation ends
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            marker?.Dispose();
            logger.Warning("Compression scratch could not be marked for recovery");
            return null;
        }
    }

    // Called once before accepting requests. Do not block startup if a leftover is
    // inaccessible. Older workspaces and extraction jobs never carry this marker.
    private void RecoverCompressionScratch()
    {
        try
        {
            foreach (string work in Directory.EnumerateDirectories(layout.Temp, "archive-*"))
            {
                string name = Path.GetFileName(work);
                if (!name.StartsWith("archive-", StringComparison.Ordinal) ||
                    !Guid.TryParseExact(name.AsSpan(8), "N", out _)) continue;
                try { RecoverCompressionDirectory(work); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FileApiError or ArgumentException)
                {
                    logger.Warning("Skipped unavailable compression scratch");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Warning("Compression scratch inventory unavailable");
        }
    }

    private void RecoverCompressionDirectory(string work)
    {
        using var directory = CreateFileW(FilePath.ToExtended(work), 0x80 | DeleteAccess, FileShare.ReadWrite, 0,
            FileMode.Open, DirectoryAccess | OpenLink, 0);
        string markerName = ScratchMarker(work);
        if (ScratchIdentity(directory) is not { } identity || !File.Exists(Path.Combine(work, markerName))) return;
        var path = files.Resolve(work);
        if (!path.IsDirectory || !path.Resolved.Equals(work, StringComparison.OrdinalIgnoreCase)) return;
        files.Guard(path);

        // Pin all files before deleting any. No recursive delete,
        // no paths supplied by the marker, no shared opens or followed links.
        var handles = new List<SafeFileHandle>(4);
        try
        {
            SafeFileHandle Open(string file)
            {
                if (File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) throw new IOException();
                files.Guard(files.Resolve(file));
                var handle = CreateFileW(FilePath.ToExtended(file), 0x80000000 | DeleteAccess, FileShare.None,
                    0, FileMode.Open, OpenLink, 0);
                handles.Add(handle);
                if (handle.IsInvalid || (File.GetAttributes(handle) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw new IOException();
                return handle;
            }
            var marker = Open(Path.Combine(work, markerName));
            long length = RandomAccess.GetLength(marker);
            if (length <= Header || length > Header + 128 + 1 + IdLength) return;
            Span<byte> data = stackalloc byte[(int)length];
            if (RandomAccess.Read(marker, data, 0) != length) return;
            string text = Encoding.ASCII.GetString(data);
            string prefix = $"{Path.GetFileName(work)}-{identity}:";
            if (!text.AsSpan(Header).StartsWith(prefix, StringComparison.Ordinal)) return;
            string output = text[(Header + prefix.Length)..];
            string? exclusionId = null;
            int separator = output.IndexOf(':');
            if (separator >= 0)
            {
                exclusionId = output[(separator + 1)..];
                if (exclusionId.Length != IdLength || exclusionId.Any(c => !char.IsAsciiHexDigit(c))) return;
                output = output[..separator];
            }
            if (output.Length < 35 || !Guid.TryParseExact(output.AsSpan(0, 32), "N", out _) ||
                output[32..] is not (".7z" or ".zip" or ".tar" or ".wim" or ".exe")) return;
            string members = output[..32] + ".txt";
            string exclusions = output[..32] + ".omit";
            foreach (string item in Directory.EnumerateFileSystemEntries(work))
            {
                string name = Path.GetFileName(item);
                if (name == markerName) continue;
                string? expected = name == output ? text.Substring(OutputSlot, IdLength)
                    : name == members ? text.Substring(MembersSlot, IdLength)
                    : name == exclusions ? exclusionId : null;
                if (expected == null || ScratchIdentity(Open(item)) != expected) return;
            }
            int delete = 1;
            // Remove the marker last so an interrupted cleanup can be retried.
            for (int i = handles.Count - 1; i >= 0; i--)
            {
                if (!SetFileInformationByHandle(handles[i], 4, in delete, sizeof(int))) throw new IOException();
                handles[i].Dispose();
            }
            if (!SetFileInformationByHandle(directory, 4, in delete, sizeof(int))) throw new IOException();
        }
        finally { foreach (var handle in handles) handle.Dispose(); }
    }
}
