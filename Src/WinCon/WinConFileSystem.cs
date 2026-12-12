using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;

namespace WinCon;

internal sealed class WinConFileSystem(string installation, WinConSettings settings)
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private readonly string work = Path.Combine(installation, "Work");
    private readonly FileTransfer transfer = new(TimeSpan.FromSeconds(settings.FileTransferIdleSeconds));

    public FilePath Resolve(string path) => FilePath.Resolve(path, work);

    public void Guard(FilePath path)
    {
        foreach (var excluded in settings.ExcludedPaths)
        {
            var protectedPath = FilePath.Resolve(excluded, installation);
            if (FilePath.Contains(protectedPath.Resolved, path.Resolved) ||
                FilePath.Contains(protectedPath.Requested, path.Requested))
                throw new FileApiError("forbidden", "The operation targets an excluded path.",
                    new { Path = protectedPath.Resolved });
        }
    }

    public static void RequireExists(FilePath path)
    {
        if (!path.Exists)
            throw new FileNotFoundException("The requested path was not found.");
    }

    public static FileEntry Info(string path)
    {
        var attributes = File.GetAttributes(path);
        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        return new FileEntry(info.Name, path, isDirectory, info is FileInfo file ? file.Length : null,
            info.LastWriteTimeUtc);
    }

    public static FileEntry[] List(FilePath folder)
    {
        RequireExists(folder);
        if (!folder.IsDirectory)
            throw new FileApiError("internal", "The path is not a directory.");
        return Directory.EnumerateFileSystemEntries(folder.Resolved).Select(Info)
            .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static async Task ReadTextAsync(FilePath path, Encoding encoding, bool detectBom, HttpContext context)
    {
        RequireExists(path);
        using var reader = new StreamReader(path.Resolved, encoding, detectBom);
        var characters = new char[4097];
        var cancel = context.RequestAborted;
        var count = await reader.ReadAsync(characters.AsMemory(0, 4096), cancel);
        context.Response.ContentType = "application/json; charset=utf-8";
        await context.Response.WriteAsync("{\"ok\":true,\"data\":{\"text\":\"", cancel);
        while (count > 0)
        {
            if (char.IsHighSurrogate(characters[count - 1]))
                count += await reader.ReadAsync(characters.AsMemory(count, 1), cancel);
            var escaped = JavaScriptEncoder.Default.Encode(new string(characters, 0, count));
            await context.Response.WriteAsync(escaped, cancel);
            count = await reader.ReadAsync(characters.AsMemory(0, 4096), cancel);
        }
        var name = JavaScriptEncoder.Default.Encode(reader.CurrentEncoding.WebName);
        await context.Response.WriteAsync($"\",\"encoding\":\"{name}\"}}}}", cancel);
    }

    public async Task<long> WriteAsync(FilePath path, string text, bool append, CancellationToken cancellationToken)
    {
        var data = Utf8.GetBytes(text);
        if (!append)
        {
            await FileTransfer.WriteAtomicallyAsync(path.Resolved, data.LongLength,
                stream => stream.WriteAsync(data, cancellationToken).AsTask(), cancellationToken);
            return data.LongLength;
        }

        var directory = FileTransfer.RequireParent(path.Resolved);
        FileTransfer.RequireSpace(directory, data.LongLength);
        await using var stream = new FileStream(path.Resolved, FileMode.Append, FileAccess.Write, FileShare.Read,
            bufferSize: 1, FileOptions.Asynchronous);
        return await AppendAsync(stream, data, cancellationToken);
    }

    internal static async Task<long> AppendAsync(Stream stream, byte[] data, CancellationToken cancellationToken)
    {
        var offset = stream.Length;
        long acknowledged = 0;
        try
        {
            for (var position = 0; position < data.Length;)
            {
                var length = Math.Min(64 * 1024, data.Length - position);
                await stream.WriteAsync(data.AsMemory(position, length), cancellationToken);
                position += length;
                acknowledged = position;
            }
            await stream.FlushAsync(cancellationToken);
            return acknowledged;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            long bytesWritten;
            var exact = true;
            try
            {
                bytesWritten = Math.Max(0, stream.Length - offset);
            }
            catch (IOException)
            {
                bytesWritten = acknowledged;
                exact = false;
            }
            throw new FileApiError(ErrorCode(error), "Append did not complete.",
                new { BytesWritten = bytesWritten, BytesWrittenExact = exact });
        }
    }

    public async Task UploadAsync(FilePath path, Stream body, long length, CancellationToken cancellationToken)
    {
        await FileTransfer.WriteAtomicallyAsync(path.Resolved, length,
            stream => transfer.CopyExactlyAsync(body, stream, length, cancellationToken), cancellationToken);
    }

    public Task DownloadAsync(Stream source, Stream body, long length, CancellationToken cancellationToken) =>
        transfer.CopyExactlyAsync(source, body, length, cancellationToken);

    public async Task CopyAsync(FilePath source, FilePath destination, CancellationToken cancellationToken) =>
        await CopyAsync(source, destination, false, cancellationToken);

    public async Task MoveAsync(FilePath source, FilePath destination, CancellationToken cancellationToken)
    {
        RequireExists(source);
        RequireDistinct(source, destination);
        if (destination.Exists)
            throw new FileApiError("internal", "The destination already exists.");
        var link = LinkTarget(source);
        if (source.IsDirectory && link is null)
            _ = InspectTree(source, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        if (!FilePath.AreDifferentVolumes(Path.GetDirectoryName(source.Requested), Path.GetDirectoryName(destination.Resolved)))
        {
            if (MoveFileEx(FilePath.ToExtended(source.Requested), FilePath.ToExtended(destination.Resolved), 0))
                return;
            var error = Marshal.GetLastPInvokeError();
            if (error != 17)
                throw new IOException("Could not move the file.", unchecked((int)(0x80070000u | (uint)error)));
        }

        FilePath.CheckMoveSharing(source.Requested);
        if (link is null)
            await CopyAsync(source, destination, true, cancellationToken);
        else
            CreateLink(destination.Resolved, source.IsDirectory, link);
        try
        {
            Delete(source, recursive: source.IsDirectory, cancellationToken);
        }
        catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException
            or FileApiError or OperationCanceledException)
        {
            throw new FileApiError("internal", "The copy succeeded, but deleting the source failed.",
                new
                {
                    Path = source.Requested,
                    Destination = destination.Resolved,
                    Copied = true,
                    SourceDeleted = false,
                    SourceRetained = true,
                    DestinationRetained = true
                });
        }
    }

    public void Delete(FilePath path, bool recursive, CancellationToken cancellationToken)
    {
        RequireExists(path);
        if (path.IsDirectory)
        {
            if (!recursive)
                throw new FileApiError("invalid_request", "recursive is required to delete a directory.");
            if (LinkTarget(path) is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Directory.Delete(path.Requested, recursive: false);
                return;
            }
            if (string.Equals(path.Resolved, Path.GetPathRoot(path.Resolved), StringComparison.OrdinalIgnoreCase))
                throw new FileApiError("internal", "A drive or share root cannot be deleted.");
            _ = InspectTree(path, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Delete(path.Requested, recursive: true);
        }
        else
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Delete(path.Requested);
        }
    }

    public static string ErrorCode(Exception error) => error switch
    {
        FileApiError failure => failure.Code,
        FileNotFoundException or DirectoryNotFoundException => "not_found",
        ArgumentException or EndOfStreamException or BadHttpRequestException => "invalid_request",
        IOException io when io.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021) => "busy",
        _ => "internal"
    };

    private async Task CopyAsync(FilePath source, FilePath destination, bool forMove, CancellationToken cancellationToken)
    {
        RequireExists(source);
        RequireDistinct(source, destination);
        if (!source.IsDirectory)
        {
            await using var input = OpenRead(source.Resolved);
            await FileTransfer.WriteAtomicallyAsync(destination.Resolved, input.Length,
                stream => transfer.CopyExactlyAsync(input, stream, input.Length, cancellationToken),
                cancellationToken, overwrite: !forMove);
            return;
        }

        if (destination.Exists)
            throw new FileApiError("internal", "The destination already exists.");
        var entries = InspectTree(source, cancellationToken);
        var parent = FileTransfer.RequireParent(destination.Resolved);
        FileTransfer.RequireSpace(parent, entries.Sum(item => item.Size));
        var staged = Path.Combine(parent, $".wincon-{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(staged);
        try
        {
            foreach (var item in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var target = Path.Combine(staged, item.RelativePath);
                if (item.Link is not null)
                {
                    CreateLink(target, item.IsDirectory, item.Link);
                }
                else if (item.IsDirectory)
                {
                    Directory.CreateDirectory(target);
                }
                else
                {
                    await using var input = OpenRead(Path.Combine(source.Resolved, item.RelativePath));
                    await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write,
                        FileShare.None, 64 * 1024, FileOptions.Asynchronous);
                    await transfer.CopyExactlyAsync(input, output, input.Length, cancellationToken);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(staged, destination.Resolved);
        }
        finally
        {
            if (Directory.Exists(staged))
                Directory.Delete(staged, recursive: true);
        }
    }

    private List<TreeEntry> InspectTree(FilePath root, CancellationToken cancellationToken)
    {
        var entries = new List<TreeEntry>();
        var directories = new Stack<string>();
        directories.Push(root.Resolved);
        while (directories.TryPop(out var directory))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var attributes = File.GetAttributes(path);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
                var link = info.LinkTarget;
                Guard(Resolve(path));
                entries.Add(new TreeEntry(Path.GetRelativePath(root.Resolved, path),
                    isDirectory, link is null && info is FileInfo file ? file.Length : 0, link));
                if (isDirectory && link is null)
                    directories.Push(path);
            }
        }
        return entries;
    }

    internal static FileStream OpenRead(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static string? LinkTarget(FilePath path)
    {
        FileSystemInfo item = path.IsDirectory ? new DirectoryInfo(path.Requested) : new FileInfo(path.Requested);
        return item.LinkTarget;
    }

    private static void CreateLink(string path, bool directory, string target)
    {
        if (directory)
            Directory.CreateSymbolicLink(path, target);
        else
            File.CreateSymbolicLink(path, target);
    }

    private static void RequireDistinct(FilePath source, FilePath destination)
    {
        if (string.Equals(source.Resolved, destination.Resolved, StringComparison.OrdinalIgnoreCase) ||
            (source.IsDirectory && FilePath.Contains(source.Resolved, destination.Resolved)))
            throw new FileApiError("internal", "The destination overlaps the source.");
    }

    [DllImport("Kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);

    private sealed record TreeEntry(string RelativePath, bool IsDirectory, long Size, string? Link);
}

internal sealed record FileEntry(string Name, string Path, bool IsDirectory, long? Size, DateTime ModifiedAt);
