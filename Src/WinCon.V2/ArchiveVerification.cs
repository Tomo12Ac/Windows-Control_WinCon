using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using static WinCon.FileCall;

namespace WinCon;

internal sealed partial class FileApi
{
    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdentity id, int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, in int value, int length);

    private sealed record SourceItem(FileEntry File, string Key, FileIdentity? Identity)
    {
        private static SafeFileHandle Open(FileEntry file, bool shared, bool deleting)
        {
            const uint read = 0x80000000, attributes = 0x80, delete = 0x10000;
            return CreateFileW(FilePath.ToExtended(file.Path), (file.IsDirectory ? attributes : read) | (deleting ? delete : 0),
                shared ? FileShare.ReadWrite | FileShare.Delete : FileShare.Read, 0, FileMode.Open,
                0x02000000 | 0x00200000, 0); // Backup semantics for directories, never follow the last link.
        }

        public static SourceItem Capture(FileEntry entry, string key, bool shared, bool needId)
        {
            using var handle = Open(entry, shared, false);
            if (handle.IsInvalid) throw Marshal.GetLastPInvokeError() is 32 or 33 ? Busy() : Denied();
            return new(entry, key, needId && GetFileInformationByHandleEx(handle, 18, out var id, 24) ? id : null);
        }

        public SafeFileHandle Lock()
        {
            var handle = Open(File, false, true);
            try
            {
                if (handle.IsInvalid || !GetFileInformationByHandleEx(handle, 18, out var id, 24) || Identity != id ||
                    System.IO.File.GetAttributes(handle).HasFlag(FileAttributes.ReparsePoint) ||
                    System.IO.File.GetLastWriteTimeUtc(handle) != File.ModifiedAt ||
                    !File.IsDirectory && RandomAccess.GetLength(handle) != File.Size)
                    throw Busy();
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }
    }

    private async Task RemoveVerifiedSources(ArchiveTool tool, ArchiveResult result, List<SourceItem> sources,
        List<SourceItem> directories, ArchiveIndex index, Guid jobId, CancellationToken ct)
    {
        var handles = new List<SafeFileHandle>();
        try
        {
            var ordered = sources.Concat(directories.AsEnumerable().Reverse()).ToArray();
            foreach (var item in ordered)
            {
                ct.ThrowIfCancellationRequested();
                Resolve(item.File.Path);
                var handle = item.Lock();
                handles.Add(handle);
                if (item.File.IsDirectory) continue;
                if (!await CompareSource(tool, result, index.Entries[item.Key], handle, jobId, ct))
                {
                    result.DeleteReason = result.Verification == "sample" ? "sample_mismatch" : "hash_mismatch";
                    return;
                }
            }

            // All comparisons precede the first deletion. Directories are last, and must be empty.
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < handles.Count; ++i)
            {
                var expected = ordered[i].File;
                if (File.GetLastWriteTimeUtc(handles[i]) != expected.ModifiedAt ||
                    !expected.IsDirectory && RandomAccess.GetLength(handles[i]) != expected.Size)
                { result.DeleteReason = "source_changed"; return; }
            }
            foreach (var handle in handles)
            {
                if (ct.IsCancellationRequested) { result.DeleteReason = "cancelled"; return; }
                int delete = 1;
                if (!SetFileInformationByHandle(handle, 4, in delete, sizeof(int)))
                { result.DeleteReason = "delete_failed"; return; }
                handle.Dispose();
                result.DeletedCount++;
                result.RetainedCount--;
            }
            result.SourceDeleted = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FileApiError or NotSupportedException)
        {
            result.DeleteReason = "verification_unavailable_or_changed";
        }
        finally { foreach (var handle in handles) handle.Dispose(); }
    }

    // Sorted, non-overlapping windows. A short file is verified as a single range.
    private static long[] Offsets(long length, int width)
    {
        if (length < 5L * width) return [0];
        long last = length - width, middle = last / 2;
        long start = Random.Shared.NextInt64(width, middle - width + 1);
        if (Random.Shared.Next(2) == 0) start = last - start;
        // For odd lengths mirror the left interval without crossing the central sample.
        return start < middle ? [0, start, middle, last] : [0, middle, start, last];
    }

    private void LogComparison(Guid id, ArchiveEntry entry, string mode, long offset, long length, string result)
    {
        // RequestLog serializes scalar properties only. Do not pass file names, bytes, or hashes.
        logger.ForContext("endpoint", "/file")
            .ForContext("job_id", id.ToString("D"))
            .ForContext("file_index", entry.FileIndex)
            .ForContext("verification", mode)
            .ForContext("offset", offset)
            .ForContext("length", length)
            .ForContext("result", result)
            .Information("Archive source verification");
    }

    private async Task<bool> CompareSource(ArchiveTool tool, ArchiveResult result, ArchiveEntry entry,
        SafeFileHandle handle, Guid id, CancellationToken ct)
    {
        var mode = result.Verification!;
        if (mode == "skip")
        {
            LogComparison(id, entry, mode, 0, 0, "skipped");
            return true;
        }
        int width = options.ArchiveSampleBytes;
        var offsets = mode == "full" ? new long[] { 0 } : Offsets(entry.Size, width);
        bool whole = offsets.Length == 1;
        long length = whole ? entry.Size : width;
        int window = 0;
        long consumed = 0;
        bool match = true;
        byte[] buffer = new byte[65536];
        using var sourceHash = whole ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        using var memberHash = whole ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        try
        {
            // 7z may need to decompress through the last byte. Consume stdout once, without a
            // restored temporary file. Only the selected source ranges are read in sample mode.
            await tool.ReadEntry(result.Destination, result.Format!, entry, (position, data) =>
            {
                long end = position + data.Length;
                while (window < offsets.Length && offsets[window] + consumed < end)
                {
                    ct.ThrowIfCancellationRequested();
                    long start = offsets[window] + consumed;
                    int count = (int)Math.Min(length - consumed, end - start);
                    var bytes = data.Span.Slice((int)(start - position), count);
                    int n = 0;
                    while (n < count)
                    {
                        int read = RandomAccess.Read(handle, buffer.AsSpan(n, count - n), start + n);
                        if (read == 0) throw new EndOfStreamException();
                        n += read;
                        consumed += read;
                    }
                    if (whole)
                    {
                        sourceHash!.AppendData(buffer, 0, count);
                        memberHash!.AppendData(bytes);
                    }
                    else match &= bytes.SequenceEqual(buffer.AsSpan(0, count));
                    if (consumed == length)
                    {
                        if (whole) match = sourceHash!.GetHashAndReset().AsSpan().SequenceEqual(memberHash!.GetHashAndReset());
                        LogComparison(id, entry, mode, offsets[window], consumed, match ? "matched" : "mismatch");
                        window++;
                        consumed = 0;
                        if (!match) throw new ComparisonMismatch();
                    }
                }
                return ValueTask.CompletedTask;
            });
            if (entry.Size == 0)
            {
                LogComparison(id, entry, mode, 0, 0, "matched");
                return true;
            }
            return window == offsets.Length;
        }
        catch (ComparisonMismatch) { return false; }
        catch
        {
            if (window < offsets.Length) LogComparison(id, entry, mode, offsets[window], consumed, "incomplete");
            else LogComparison(id, entry, mode, entry.Size, 0, "entry_error");
            throw;
        }
    }

    private sealed class ComparisonMismatch : Exception;
}
