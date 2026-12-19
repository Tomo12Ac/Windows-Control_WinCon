using System.Text;
using static WinCon.FileCall;

namespace WinCon;

internal sealed partial class FileApi
{
    private sealed class ArchiveResult(string path, string destination, ArchiveOptions plan)
    {
        public string Path => path;
        public string Destination => destination;
        public string? Format { get; set; } = plan.Format;
        public long FilesProcessed { get; set; }
        public long BytesProcessed { get; set; }
        public Skipped Skipped { get; } = new();
        public int UpdatedSkipped { get; set; }
        public bool Partial => Skipped.Any() || UpdatedSkipped > 0;
        public bool CleanupIncomplete { get; set; }
        public long? EstimatedMemoryBytes { get; } = plan.EstimatedMemoryBytes;
        public string? Verification { get; } = plan.Verification;
        public bool? SourceDeleted { get; set; }
        public int DeletedCount { get; set; }
        public int RetainedCount { get; set; }
        public string? DeleteReason { get; set; }
    }

    private void CheckArchivePaths(FileCall call)
    {
        var source = Resolve(call.Required("path"));
        WinConFileSystem.RequireExists(source);
        var output = Resolve(call.Required("destination"));
        if (string.Equals(source.Resolved, output.Resolved, StringComparison.OrdinalIgnoreCase)) throw Invalid();
        if (call.Op == "compress")
        {
            if (output.IsDirectory || output.Exists && (call.Text("conflict") ?? "error") == "error" ||
                source.IsDirectory && FilePath.Contains(source.Resolved, output.Resolved) ||
                Path.GetDirectoryName(source.Resolved) == null) throw Invalid();
            FileTransfer.RequireParent(output.Resolved);
        }
        else if (source.IsDirectory || output.Exists && !output.IsDirectory) throw Invalid();
        files.Guard(files.Resolve(layout.Temp));
    }

    private async Task<object> RunArchive(FileCall call, FilePath source, FilePath dest, ArchiveOptions plan,
        Action<int> progress, Guid jobId, CancellationToken ct)
    {
        CheckArchivePaths(call);
        string work = Path.Combine(layout.Temp, "archive-" + Guid.NewGuid().ToString("N"));
        var result = new ArchiveResult(source.Resolved, dest.Resolved, plan);
        var tool = new ArchiveTool(plan, work, ct);
        var scratch = files.Resolve(work);
        files.Guard(scratch);
        if (scratch.Exists || !FilePath.Contains(layout.Temp, scratch.Resolved)) throw Denied();
        Directory.CreateDirectory(work);
        try
        {
            try
            {
                progress(1);
                if (call.Op == "extract") await Extract(tool, work, result, plan, progress, ct);
                else await Compress(tool, work, result, plan, progress, jobId, ct);
            }
            finally
            {
                try
                {
                    var path = files.Resolve(work);
                    if (path.Resolved.Equals(scratch.Resolved, StringComparison.OrdinalIgnoreCase) && path.IsDirectory)
                        Directory.Delete(work, recursive: true);
                    else result.CleanupIncomplete = true;
                }
                catch (Exception) { result.CleanupIncomplete = true; }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var e = Error(ex);
            throw new FileApiError(e.Code, e.Message, new { result.CleanupIncomplete, result.FilesProcessed }, e.Retryable);
        }
        return result;
    }

    private FilePath OutputPath(ArchiveResult result, ArchiveEntry entry)
    {
        var key = entry.Key;
        if (Path.IsPathRooted(key) || key.Split('\\').Any(part => part is "" or "." or ".." ||
            part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.EndsWith(' ') || part.EndsWith('.')))
            throw Denied();
        var path = Resolve(Path.Combine(result.Destination, key));
        if (!FilePath.Contains(result.Destination, path.Resolved) ||
            !path.Resolved.Equals(path.Requested, StringComparison.OrdinalIgnoreCase)) throw Denied();
        if (path.Resolved.Equals(result.Path, StringComparison.OrdinalIgnoreCase) ||
            path.Exists && path.IsDirectory != entry.Directory) throw Invalid();
        return path;
    }

    private static bool Newer(DateTime incoming, DateTime? previous, string format) =>
        previous is DateTime old && incoming > old && incoming - old >=
            (format == "zip" ? TimeSpan.FromSeconds(2) : format == "tar" ? TimeSpan.FromSeconds(1) : TimeSpan.FromTicks(1));

    private async Task Extract(ArchiveTool tool, string work, ArchiveResult result, ArchiveOptions plan,
        Action<int> progress, CancellationToken ct)
    {
        await using var guard = WinConFileSystem.OpenRead(result.Path);
        var index = await tool.Inspect(result.Path);
        result.Format = index.Format;
        var outputs = new List<(FilePath Target, ArchiveEntry Item, string Temp)>();
        long remaining = options.ExtractMaxBytes;
        foreach (var item in index.Entries.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Size > remaining) throw Denied();
            remaining -= item.Size;
            var target = OutputPath(result, item);
            for (var parent = Path.GetDirectoryName(item.Key); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (index.Entries.TryGetValue(parent, out var folder) && !folder.Directory) throw Invalid();
            if (target.Exists && !item.Directory)
            {
                if (plan.Conflict == "error") throw Invalid("Destination exists.");
                if (plan.Conflict == "update" && (item.Modified == null ||
                    !Newer(item.Modified.Value, File.GetLastWriteTimeUtc(target.Resolved), index.Format)))
                { result.UpdatedSkipped++; continue; }
            }
            outputs.Add((target, item, Path.Combine(work, Guid.NewGuid().ToString("N"))));
        }
        progress(10);
        int count = 0;
        // Native extraction is limited to stdout. No member name is ever used as a tool output path.
        foreach (var output in outputs)
        {
            ct.ThrowIfCancellationRequested();
            if (!output.Item.Directory)
            {
                await using var file = new FileStream(output.Temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await tool.Restore(result.Path, index.Format, output.Item, file);
            }
            progress(10 + 75 * ++count / outputs.Count);
        }
        ct.ThrowIfCancellationRequested();
        var created = new Stack<(string Name, bool Directory)>();
        void EnsureDirectory(string dir)
        {
            Stack<string> missing = new();
            for (string? p = dir; p != null && !Directory.Exists(p); p = Path.GetDirectoryName(p))
                missing.Push(p);
            while (missing.TryPop(out var p))
            {
                Resolve(p);
                Directory.CreateDirectory(p);
                created.Push((p, true));
            }
        }
        try
        {
            EnsureDirectory(result.Destination);
            foreach (var (target, item, temp) in outputs)
            {
                ct.ThrowIfCancellationRequested();
                var name = OutputPath(result, item).Resolved;
                if (item.Directory) { EnsureDirectory(name); continue; }
                EnsureDirectory(Path.GetDirectoryName(name)!);
                await using var input = WinConFileSystem.OpenRead(temp);
                await FileTransfer.WriteAtomicallyAsync(name, item.Size, s => input.CopyToAsync(s, ct), ct, target.Exists);
                if (!target.Exists) created.Push((name, false));
                if (item.Modified != null) File.SetLastWriteTimeUtc(name, item.Modified.Value);
                result.FilesProcessed++;
                result.BytesProcessed += item.Size;
            }
        }
        catch
        {
            foreach (var (name, directory) in created)
            {
                try { if (directory) Directory.Delete(name, false); else File.Delete(name); }
                catch (Exception) { result.CleanupIncomplete = true; }
            }
            throw;
        }
    }

    // The standard GUI module is followed immediately by the 7z stream. Never execute the output.
    private static async Task VerifySfx(string path, string module, CancellationToken ct)
    {
        await using var stub = WinConFileSystem.OpenRead(module);
        await using var output = WinConFileSystem.OpenRead(path);
        if (stub.Length < 2 || output.Length < stub.Length + 6) throw Invalid("Incomplete self-extracting archive.");
        var expected = new byte[65536];
        var actual = new byte[65536];
        while (stub.Position < stub.Length)
        {
            int n = (int)Math.Min(expected.Length, stub.Length - stub.Position);
            await stub.ReadExactlyAsync(expected.AsMemory(0, n), ct);
            await output.ReadExactlyAsync(actual.AsMemory(0, n), ct);
            if (!expected.AsSpan(0, n).SequenceEqual(actual.AsSpan(0, n)))
                throw Invalid("Archive does not contain the standard 7z.sfx.");
        }
        await output.ReadExactlyAsync(actual.AsMemory(0, 6), ct);
        if (actual.AsSpan(0, 6) is not [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C])
            throw Invalid("Missing 7z stream after the standard module.");
    }

    private async Task Compress(ArchiveTool tool, string work, ArchiveResult result, ArchiveOptions plan,
        Action<int> progress, Guid jobId, CancellationToken ct)
    {
        var root = WinConFileSystem.Info(result.Path);
        string parent = Path.GetDirectoryName(root.Path)!;
        string scratchName = Guid.NewGuid().ToString("N");
        string archiveName = scratchName + "." + (plan.SfxModule == null ? plan.Format : "exe");
        string archive = Path.Combine(work, archiveName);
        using var lease = MarkCompressionScratch(work, archiveName);
        ArchiveIndex? previous = null;
        if (plan.Conflict == "update" && File.Exists(result.Destination))
        {
            await using var old = WinConFileSystem.OpenRead(result.Destination);
            await using (var copy = new FileStream(archive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                RecordScratchFile(lease, copy.SafeFileHandle, OutputSlot);
                await old.CopyToAsync(copy, ct);
            }
            previous = await tool.Inspect(archive);
        }
        List<FileEntry> tree = [root];
        if (root.IsDirectory) tree.AddRange(Walk(root.Path, true, result.Skipped, ct, work));
        if (result.Skipped.Unreadable > 0) throw Denied();
        var selected = new List<SourceItem>();
        var directories = new List<SourceItem>();
        var manifest = new List<string>();
        // A folder can be empty in the requested view even when it contains
        // skipped children on disk. Do not ask 7-Zip to rediscover those children.
        var parents = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 1; i < tree.Count; i++) parents.Add(Path.GetDirectoryName(tree[i].Path)!);
        var filteredFolders = new List<string>();
        foreach (var entry in tree)
        {
            ct.ThrowIfCancellationRequested();
            string key = plan.Absolute ? entry.Path : Path.GetRelativePath(parent, entry.Path);
            if (entry.IsDirectory)
            {
                if (plan.Verification != null) directories.Add(SourceItem.Capture(entry, key, true, true));
                if (parents.Contains(entry.Path)) continue;
                manifest.Add(key);
                if (Directory.EnumerateFileSystemEntries(entry.Path).Any()) filteredFolders.Add(key);
                continue;
            }
            if (previous != null && previous.Entries.TryGetValue(key, out var old))
            {
                if (old.Directory) throw Invalid();
                if (!Newer(entry.ModifiedAt, old.Modified, previous.Format)) { result.UpdatedSkipped++; continue; }
            }
            var stamp = SourceItem.Capture(entry, key, plan.Shared, plan.Verification != null);
            selected.Add(stamp);
            manifest.Add(key);
        }
        if (manifest.Count == 0 && previous == null) throw Invalid("No entries to archive.");
        progress(15);
        // An update can require the standard SFX header even when all members were skipped.
        if (manifest.Count > 0 || plan.SfxModule != null)
        {
            async Task<string> WriteList(string extension, IEnumerable<string> names, int? slot)
            {
                string path = Path.Combine(work, scratchName + extension);
                await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    4096, FileOptions.Asynchronous);
                RecordScratchFile(lease, file.SafeFileHandle, slot);
                await using var writer = new StreamWriter(file, new UTF8Encoding(false));
                foreach (string entry in names) await writer.WriteLineAsync(entry.AsMemory(), ct);
                return path;
            }
            string list = await WriteList(".txt", manifest, MembersSlot);
            string? exclude = filteredFolders.Count == 0 ? null :
                await WriteList(".omit", filteredFolders.Select(key => Path.Combine(key, "*")), null);
            await tool.Create(archive, parent, list, exclude, lease != null && previous == null
                ? (worker, running) => ObserveNewArchive(lease, archive, worker, running) : null);
        }
        progress(55);
        if (plan.SfxModule != null) await VerifySfx(archive, plan.SfxModule, ct);
        var index = await tool.Inspect(archive);
        if (filteredFolders.Count > 0)
        {
            foreach (var key in filteredFolders)
                if (!index.Entries.TryGetValue(key, out var folder) || !folder.Directory)
                    throw Invalid("Archive is missing a filtered directory.");
            var approved = tree.Select(entry => plan.Absolute ? entry.Path : Path.GetRelativePath(parent, entry.Path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, stored) in index.Entries)
            {
                if (approved.Contains(key) || previous?.Entries.ContainsKey(key) == true) continue;
                // Absolute WIM names include a directory record for each parent,
                // including the drive. No files or sibling directories qualify.
                if (plan.Absolute && index.Format == "wim" && stored.Directory &&
                    FilePath.Contains(key, root.Path)) continue;
                throw Invalid("Archive contains an unexpected entry.");
            }
        }
        if (plan.Test) await tool.Test(archive, index.Format);
        foreach (var item in selected)
        {
            if (!index.Entries.TryGetValue(item.Key, out var stored) || stored.Directory || stored.Size != item.File.Size)
                throw Invalid("Archive is missing a source file or has the wrong size.");
            result.BytesProcessed += stored.Size;
            result.FilesProcessed++;
        }
        progress(75);
        if (plan.Verification != null)
        {
            result.SourceDeleted = false;
            result.RetainedCount = tree.Count;
            if (result.Partial) result.DeleteReason = "skipped_entries";
            else if (index.Entries.Values.Count(e => !e.Directory) != selected.Count)
                result.DeleteReason = "file_count_mismatch";
            else if (FilePath.Contains(root.Path, work)) result.DeleteReason = "active_workspace";
            else if (selected.Concat(directories).Any(x => x.Identity == null)) result.DeleteReason = "identity_unavailable";
            else if (manifest.Any(name => !index.Entries.ContainsKey(name))) result.DeleteReason = "missing_entry";
        }
        await using var output = WinConFileSystem.OpenRead(archive);
        string dest = Resolve(result.Destination).Resolved;
        await FileTransfer.WriteAtomicallyAsync(dest, output.Length, s => output.CopyToAsync(s, ct), ct,
            plan.Conflict != "error");
        progress(85);
        if (plan.Verification != null && result.DeleteReason == null)
        {
            try
            {
                if (root.IsDirectory) GuardParent(Resolve(root.Path));
                await using var published = WinConFileSystem.OpenRead(dest);
                if (plan.SfxModule != null) await VerifySfx(dest, plan.SfxModule, ct);
                // Compare published metadata while holding the archive open. Do not hash the entire
                // archive in sample mode. Membership and byte counts are required in every mode.
                var current = await tool.Inspect(dest);
                if (published.Length != output.Length || index.Format != current.Format ||
                    index.Entries.Count != current.Entries.Count ||
                    index.Entries.Any(p => !current.Entries.TryGetValue(p.Key, out var entry) ||
                        p.Value.Size != entry.Size || p.Value.Directory != entry.Directory ||
                        p.Value.Crc != entry.Crc))
                    throw Invalid("Published archive listing differs from the created archive.");
                if (root.IsDirectory)
                {
                    var skipped = new Skipped();
                    var names = tree.Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    names.Remove(root.Path);
                    foreach (var e in Walk(root.Path, true, skipped, ct))
                        if (!names.Remove(e.Path)) { result.DeleteReason = "source_changed"; return; }
                    if (names.Count != 0 || skipped.Any()) { result.DeleteReason = "source_changed"; return; }
                }
                await RemoveVerifiedSources(tool, result, selected, directories, current, jobId, ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FileApiError { Code: "forbidden" })
            {
                result.DeleteReason = "verification_unavailable";
            }
        }
    }
}
