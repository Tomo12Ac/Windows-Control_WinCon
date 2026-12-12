using System.Buffers;

namespace WinCon;

internal sealed class FileTransfer(TimeSpan idleTimeout)
{
    private const int BufferSize = 64 * 1024;

    public async Task CopyExactlyAsync(Stream source, Stream destination, long size, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            idle.CancelAfter(idleTimeout);
            try
            {
                var remaining = size;
                while (remaining > 0)
                {
                    var block = buffer.AsMemory(0, (int)Math.Min(BufferSize, remaining));
                    var count = await source.ReadAsync(block, idle.Token);
                    if (count == 0)
                        throw new EndOfStreamException("Fewer bytes than declared were received.");
                    idle.CancelAfter(idleTimeout);
                    await destination.WriteAsync(block[..count], idle.Token);
                    idle.CancelAfter(idleTimeout);
                    remaining -= count;
                }
                await destination.FlushAsync(idle.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new FileApiError("timeout", "The transfer made no progress.");
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public static async Task WriteAtomicallyAsync(string destination, long size,
        Func<Stream, Task> write, CancellationToken cancellationToken, bool overwrite = true)
    {
        var directory = RequireParent(destination);
        RequireSpace(directory, size);
        var temporary = Path.Combine(directory, $".wincon-{Guid.NewGuid():N}.tmp");
        var created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                created = true;
                await write(stream);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite);
        }
        finally
        {
            if (created)
                File.Delete(temporary);
        }
    }

    public static string RequireParent(string destination)
    {
        var parent = Path.GetDirectoryName(destination);
        return !string.IsNullOrEmpty(parent) && Directory.Exists(parent)
            ? parent
            : throw new DirectoryNotFoundException("The destination directory was not found.");
    }

    public static void RequireSpace(string directory, long size)
    {
        if ((ulong)size > FilePath.AvailableBytes(directory) / 2)
            throw new FileApiError("internal", "Insufficient free space.", retryable: false);
    }
}

internal sealed class FileApiError(string code, string message, object? data = null, bool? retryable = null)
    : Exception(message)
{
    public string Code { get; } = code;
    public object? DataPayload { get; } = data;
    public bool? Retryable { get; } = retryable;
}
