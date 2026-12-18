using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using static WinCon.FileCall;

namespace WinCon;

internal sealed partial class FileApi
{
    private sealed class Skipped
    {
        public long Excluded { get; set; }
        public long Links { get; set; }
        public long Binary { get; set; }
        public long Unreadable { get; set; }
        public bool Any() => Excluded + Links + Binary + Unreadable > 0;
    }

    private static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException or DecoderFallbackException;

    // Map excluded destination branches to their counterparts under the source.
    // The destination does not exist yet. Do not test the random staging path instead.
    private HashSet<string> CopyExclusions(FilePath source, FilePath dest)
    {
        var omit = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in settings.ExcludedPaths)
        {
            var child = FilePath.Resolve(name, layout.Root);
            Add(dest.Requested, child.Requested);
            Add(dest.Resolved, child.Resolved);
        }
        return omit;

        void Add(string root, string excluded)
        {
            if (FilePath.Contains(root, excluded))
                omit.Add(Path.Combine(source.Resolved, Path.GetRelativePath(root, excluded)));
        }
    }

    private async Task<object> CopyFolder(FilePath source, FilePath dest, CancellationToken ct)
    {
        if (FilePath.Contains(source.Resolved, dest.Resolved)) throw Invalid();
        if (dest.Exists) throw new FileApiError("internal", "The destination already exists.");
        var parent = FileTransfer.RequireParent(dest.Resolved);
        var skipped = new Skipped();
        var entries = Walk(source.Resolved, true, skipped, ct, omit: CopyExclusions(source, dest)).ToArray();
        if (skipped.Unreadable > 0) throw Denied();
        var scratch = Resolve(Path.Combine(parent, $".wincon-{Guid.NewGuid():N}.tmp"));
        if (scratch.Exists) throw Busy();
        FileTransfer.RequireSpace(parent, entries.Sum(e => e.Size ?? 0));
        Directory.CreateDirectory(scratch.Resolved);
        bool moved = false;
        try
        {
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(source.Resolved, entry.Path);
                var target = Resolve(Path.Combine(scratch.Resolved, relative)).Resolved;
                if (!FilePath.Contains(scratch.Resolved, target)) throw Denied();
                if (entry.IsDirectory) Directory.CreateDirectory(target);
                else
                {
                    await using var input = WinConFileSystem.OpenRead(entry.Path);
                    await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    await input.CopyToAsync(output, ct);
                }
            }
            ct.ThrowIfCancellationRequested();
            Directory.Move(scratch.Resolved, dest.Resolved);
            moved = true;
        }
        finally { if (!moved) Directory.Delete(scratch.Resolved, recursive: true); }
        return new { Path = dest.Resolved, skipped };
    }

    private IEnumerable<FileEntry> Walk(string root, bool recursive, Skipped skipped, CancellationToken ct,
        string? scratch = null, HashSet<string>? omit = null)
    {
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            using var iterator = ListChildren(dir, skipped, ct, scratch, omit).GetEnumerator();
            while (true)
            {
                // A failure to open the requested root is an error. A failure
                // below it counts once for that branch and scanning continues.
                try { if (!iterator.MoveNext()) break; }
                catch (Exception ex) when (dir != root && Unreadable(ex)) { skipped.Unreadable++; break; }
                var entry = iterator.Current;
                if (recursive && entry.IsDirectory) pending.Push(entry.Path);
                yield return entry;
            }
        }
    }

    private IEnumerable<FileEntry> ListChildren(string root, Skipped skipped, CancellationToken ct,
        string? scratch = null, HashSet<string>? omit = null)
    {
        // Only an ancestor, the directory itself or an immediate child can match here.
        // Check both names, including exclusions that resolve through a junction.
        bool Relevant(string path) => FilePath.Contains(path, root) ||
            string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase);
        FilePath[]? excluded = null;

        foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(item.FullName, scratch, StringComparison.OrdinalIgnoreCase)) continue;
            // Resolve once per non-empty directory, never across requests.
            excluded ??= settings.ExcludedPaths.Select(name => FilePath.Resolve(name, layout.Root))
                .Where(p => Relevant(p.Requested) || Relevant(p.Resolved)).ToArray();
            FileEntry entry;
            try
            {
                // Attributes come from directory enumeration. Use the resolved handle for
                // metadata, since a directory entry can lag behind writes via a hard link.
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) { skipped.Links++; continue; }
                if (omit?.Contains(item.FullName) == true) { skipped.Excluded++; continue; }
                var path = FilePath.ResolveWithInfo(item.FullName, layout.Work, out var info);
                CheckResolved(path, excluded);
                if (!FilePath.Contains(root, path.Resolved)) throw Denied();
                if (!path.Exists) { skipped.Unreadable++; continue; }
                entry = new FileEntry(Path.GetFileName(path.Resolved), path.Resolved, path.IsDirectory,
                    path.IsDirectory ? null : info.Length, info.ModifiedUtc);
            }
            catch (FileApiError e) when (e.Code == "forbidden") { skipped.Excluded++; continue; }
            catch (Exception ex) when (Unreadable(ex)) { skipped.Unreadable++; continue; }
            yield return entry;
        }
    }

    // Case-sensitive folders can contain names that compare equal ignoring case.
    internal static FileEntry[] OrderForList(IEnumerable<FileEntry> entries) =>
        entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Name, StringComparer.Ordinal).ToArray();

    private async Task<object> Scan(FileCall r, FilePath source, CancellationToken ct)
    {
        if (!source.IsDirectory) throw Invalid("Directory required.");
        var skipped = new Skipped();
        var op = r.Op;
        if (op == "list")
        {
            // Finish the listing before slicing so skipped includes entries beyond the last page.
            var all = OrderForList(ListChildren(source.Resolved, skipped, ct));
            if (!r.Has("offset")) return new { Entries = all, skipped };

            int offset = r.Json.GetProperty("offset").GetInt32();
            int pageSize = r.Json.GetProperty("limit").GetInt32();
            int start = Math.Min(offset, all.Length);
            int count = Math.Min(pageSize, all.Length - start);
            int end = start + count;
            bool hasMore = end < all.Length;
            return new { Entries = all[start..end], skipped, offset, Limit = pageSize, count, hasMore,
                NextOffset = hasMore ? end : (int?)null };
        }
        var entries = Walk(source.Resolved, r.Flag("recursive", true), skipped, ct);
        if (op == "directory_size")
        {
            long bytes = 0, fileCount = 0, directoryCount = 0;
            foreach (var entry in entries)
                if (entry.IsDirectory) directoryCount++;
                else { fileCount++; bytes = checked(bytes + entry.Size!.Value); }
            return new { Path = source.Resolved, bytes, fileCount, directoryCount, skipped, Partial = skipped.Any() };
        }
        var results = new List<object>();
        int limit = r.Number("limit", options.SearchResultLimit, options.SearchResultLimit);
        var pattern = r.Text("pattern") ?? "*";
        var kind = r.Text("entry_type");
        var sensitive = r.Flag("case_sensitive");
        foreach (var entry in entries)
        {
            if (entry.IsDirectory && (kind == "file" || op == "search_text") || !entry.IsDirectory && kind == "directory" ||
                !FileSystemName.MatchesSimpleExpression(pattern, entry.Name, !sensitive)) continue;
            if (op == "search") results.Add(entry);
            else
            {
                try
                {
                    var hits = await FindLines(entry.Path, r.Text("query", true)!, sensitive,
                        limit - results.Count, ct);
                    if (hits == null) skipped.Binary++;
                    else results.AddRange(hits);
                }
                catch (Exception ex) when (Unreadable(ex)) { skipped.Unreadable++; }
            }
            if (results.Count > limit) break;
        }
        ct.ThrowIfCancellationRequested();
        bool truncated = results.Count > limit;
        if (truncated) results.RemoveAt(limit);
        return op == "search" ? new { Entries = results, results.Count, truncated, skipped }
            : new { Matches = results, results.Count, truncated, skipped };
    }

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static Encoding Strict932 => Encoding.GetEncoding(932, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    private async Task<List<object>?> FindLines(string path, string query, bool sensitive, int remaining, CancellationToken ct)
    {
        await using var input = WinConFileSystem.OpenRead(path);
        var header = new byte[Math.Min(input.Length, 4096)];
        await input.ReadExactlyAsync(header, ct);
        if (header is [255, 254, ..] or [254, 255, ..]) throw new DecoderFallbackException();
        if (header.Contains((byte)0)) return null;
        var start = header is [239, 187, 191, ..] ? 3 : 0;
        try { return await Search(StrictUtf8, "utf-8"); }
        catch (DecoderFallbackException) { return await Search(Strict932, "cp932"); }

        async Task<List<object>?> Search(Encoding decoder, string encoding)
        {
            input.Position = start;
            using var reader = new StreamReader(input, decoder, false, 8192, leaveOpen: true);
            var hits = new List<object>();
            long lineNumber = 0;
            while (await reader.ReadLineAsync(ct) is string line)
            {
                ct.ThrowIfCancellationRequested();
                lineNumber++;
                if (line.Contains('\0')) return null;
                if (hits.Count > remaining) continue; // Still validate the rest with the same decoder.
                int col = line.IndexOf(query, sensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                if (col < 0) continue;
                int count = Math.Min(options.SearchPreviewChars, line.Length - col);
                if (char.IsHighSurrogate(line[col + count - 1])) count--;
                hits.Add(new { path, lineNumber, Column = col + 1, encoding, Preview = line.Substring(col, count),
                    PreviewTruncated = col + count < line.Length });
            }
            return hits;
        }
    }

    private static async Task<object> ReadFile(FileCall r, string path, CancellationToken ct)
    {
        await using var input = WinConFileSystem.OpenRead(path);
        long size = input.Length;
        if (r.Op == "read")
        {
            var name = r.Text("encoding", nullable: true);
            using var reader = new StreamReader(input, name == null ? Encoding.UTF8 : Encoding.GetEncoding(name), name == null);
            return new { Text = await reader.ReadToEndAsync(ct), Encoding = reader.CurrentEncoding.WebName };
        }
        if (r.Op == "hash")
        {
            var modified = File.GetLastWriteTimeUtc(input.SafeFileHandle);
            string hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(input, ct));
            if (input.Length != size || input.Position != size || File.GetLastWriteTimeUtc(input.SafeFileHandle) != modified)
                throw Busy();
            return new { path, Algorithm = "sha256", hash, Bytes = size };
        }
        long offset = r.Long("offset", 0, 0, size);
        input.Position = offset;
        var buffer = new byte[Math.Min(size - offset, r.Long("length"))];
        await input.ReadExactlyAsync(buffer, ct);
        return new { path, offset, BytesRead = buffer.Length, size, Eof = input.Position == size,
            ContentBase64 = Convert.ToBase64String(buffer) };
    }

    private static object Attributes(FileCall r, string path)
    {
        var before = File.GetAttributes(path);
        var flags = before;
        if (r.Has("set"))
        {
            foreach (var p in r.Json.GetProperty("set").EnumerateObject())
            {
                var bit = p.Name switch { "read_only" => FileAttributes.ReadOnly, "hidden" => FileAttributes.Hidden,
                    "system" => FileAttributes.System, _ => throw Invalid() };
                flags = p.Value.GetBoolean() ? flags | bit : flags & ~bit;
            }
            if (flags != before)
            {
                flags &= ~FileAttributes.Normal;
                File.SetAttributes(path, flags == 0 ? FileAttributes.Normal : flags);
                flags = File.GetAttributes(path);
            }
        }
        return new { path, ReadOnly = flags.HasFlag(FileAttributes.ReadOnly), Hidden = flags.HasFlag(FileAttributes.Hidden),
            System = flags.HasFlag(FileAttributes.System), Changed = flags != before };
    }
}
