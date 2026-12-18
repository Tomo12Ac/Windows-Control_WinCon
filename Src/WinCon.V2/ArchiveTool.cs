using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using static WinCon.FileCall;

namespace WinCon;

internal sealed class ArchiveTool(ArchiveOptions options, string work, CancellationToken token)
{
    // Archive workers remain in the job from creation, including at host crash.
    private static readonly Lazy<SafeFileHandle> Lifetime = new(CreateLifetime);
    private static SafeFileHandle CreateLifetime()
    {
        var job = CreateJobObjectW(0, null);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, BasicLimitInformation.LimitFlags at byte 16.
        var info = new byte[IntPtr.Size == 8 ? 144 : 112];
        // Only RestartSuccessor explicitly requests breakaway. Never use SILENT_BREAKAWAY_OK.
        const uint killOnClose = 0x2000, explicitBreakaway = 0x0800;
        BitConverter.GetBytes(killOnClose | explicitBreakaway).CopyTo(info, 16);
        if (job.IsInvalid || !SetInformationJobObject(job, 9, info, info.Length) ||
            !AssignProcessToJobObject(job, new nint(-1)))
        {
            job.Dispose();
            throw new FileApiError("internal", "Archive worker isolation unavailable.");
        }
        return job; // process lifetime, non-inheritable handle
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [DllImport("kernel32.dll")]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int type, byte[] info, int size);
    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    // Entries have already been selected using the requested update policy.
    public Task Create(string archive, string directory, string manifest, string? exclusions, Func<Process, Task, Task>? observe)
    {
        // Only our generated child masks use wildcard matching. The selected
        // names still use literal matching, including in absolute path mode.
        string[] masks = exclusions == null ? [] : ["-xw@" + exclusions];
        return Run(["a", ..options.Switches, "-scsUTF-8", "-i@" + manifest, ..masks, "--", archive], directory, null, observe);
    }

    public Task Test(string archive, string format) => Run(["t", "-t" + format, "--", archive], work, null);

    public Task Restore(string archive, string format, ArchiveEntry entry, Stream output) =>
        ReadEntry(archive, format, entry, (_, data) => output.WriteAsync(data, token));

    public Task ReadEntry(string archive, string format, ArchiveEntry entry, Func<long, ReadOnlyMemory<byte>, ValueTask> consume) =>
        Run(["x", "-so", "-t" + format, "--", archive, entry.Name], work, async source =>
        {
            var buffer = new byte[65536];
            long remaining = entry.Size;
            while (true)
            {
                int n = await source.ReadAsync(buffer, token);
                if (n == 0) break;
                if (n > remaining) throw Denied();
                await consume(entry.Size - remaining, buffer.AsMemory(0, n));
                remaining -= n;
            }
            if (remaining != 0) throw Invalid("Archive entry incomplete.");
        });

    public async Task<ArchiveIndex> Inspect(string archive)
    {
        ArchiveIndex? index = null;
        // During an SFX update the .exe work file can still be an ordinary 7z archive.
        // Automatic PE detection would add a warning footer to the structured listing.
        string[] list = options.SfxModule == null ? ["l", "-slt", "--", archive]
            : ["l", "-slt", "-t7z", "--", archive];
        await Run(list, work, async source =>
        {
            using var reader = new StreamReader(source, new UTF8Encoding(false, true), false);
            index = await ArchiveIndex.Parse(reader, token);
        });
        if (index == null || options.Format != null && options.Format != index.Format ||
            options.Password != null && index.Format is "tar" or "wim") throw Invalid();
        return index;
    }

    private async Task Run(string[] args, string cwd, Func<Stream, Task>? consume,
        Func<Process, Task, Task>? observe = null)
    {
        token.ThrowIfCancellationRequested();
        _ = Lifetime.Value;
        var start = new ProcessStartInfo(options.Exe)
        {
            CreateNoWindow = true, WorkingDirectory = cwd, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment["TEMP"] = start.Environment["TMP"] = work;
        start.ArgumentList.Add(args[0]);
        foreach (var arg in new[] { "-sccUTF-8", "-spd", "-bd", "-y" }) start.ArgumentList.Add(arg);
        if (options.Password != null) start.ArgumentList.Add("-p" + options.Password);
        foreach (var arg in args.Skip(1)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException();
        static void Stop(Process child)
        {
            try { if (!child.HasExited) child.Kill(); }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        using var cancellation = token.Register(() => Stop(process));
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.BaseStream;
            if (consume != null) await consume(output);
            else
            {
                var draining = output.CopyToAsync(Stream.Null, token);
                if (observe != null) await observe(process, draining);
                await draining;
            }
            await process.WaitForExitAsync(token);
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                if (args[0] is "l" or "x" or "t" && process.ExitCode == 2)
                    throw Invalid("Cannot read the archive. Check the format, contents and password.");
                throw new FileApiError("internal", "Archive tool did not complete successfully.");
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        finally
        {
            Stop(process);
            await process.WaitForExitAsync();
            await drain;
        }
    }
}

internal sealed record ArchiveEntry(string Name, bool Directory, long Size, DateTime? Modified, string? Crc, int FileIndex)
{
    public string Key => Name.Replace('/', '\\').TrimEnd('\\');
}

internal sealed record ArchiveIndex(string Format, Dictionary<string, ArchiveEntry> Entries)
{
    public static async Task<ArchiveIndex> Parse(StreamReader reader, CancellationToken ct)
    {
        string? format = null;
        bool listing = false;
        int fileIndex = 0;
        var entries = new Dictionary<string, ArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        while (await reader.ReadLineAsync(ct) is string line)
        {
            ct.ThrowIfCancellationRequested();
            if (!listing)
            {
                if (line.StartsWith("Type = ", StringComparison.Ordinal)) format = line[7..].ToLowerInvariant();
                if (line == "----------") listing = true;
                continue;
            }
            if (line.Length == 0) { Finish(); continue; }
            int split = line.IndexOf(" = ", StringComparison.Ordinal);
            if (split < 1 || !fields.TryAdd(line[..split], line[(split + 3)..])) throw Invalid();
        }
        Finish();
        if (!listing || format is not ("7z" or "zip" or "tar" or "wim")) throw Invalid("Unsupported archive format.");
        return new ArchiveIndex(format, entries);

        void Finish()
        {
            if (fields.Count == 0) return;
            if (!fields.TryGetValue("Path", out var name) || name.Length == 0) throw Invalid();
            string attrs = fields.GetValueOrDefault("Attributes", "");
            string mode = fields.GetValueOrDefault("Mode", "");
            if (fields.Any(kv => kv.Key is "Symbolic Link" or "Hard Link" or "Reparse" or "Alternate Stream" &&
                kv.Value is not ("" or "-")) || attrs.Contains(" l") || mode.StartsWith('l') || attrs.StartsWith('L'))
                throw Denied();
            bool dir = fields.GetValueOrDefault("Folder") == "+" || attrs.StartsWith('D') || mode.StartsWith('d');
            var sizeText = fields.GetValueOrDefault("Size", dir ? "0" : "");
            // 7-Zip's WIM listing leaves the size of a directory blank.
            if (dir && format == "wim" && sizeText.Length == 0) sizeText = "0";
            if (!long.TryParse(sizeText, out var size) || size < 0 ||
                dir && size != 0) throw Invalid();
            DateTime? modified = DateTime.TryParse(fields.GetValueOrDefault("Modified"),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var time)
                ? time.ToUniversalTime() : null;
            var item = new ArchiveEntry(name, dir, size, modified, fields.GetValueOrDefault("CRC"), dir ? -1 : fileIndex++);
            if (item.Key.Length == 0 || !entries.TryAdd(item.Key, item)) throw Invalid("Duplicate archive path.");
            fields.Clear();
        }
    }
}
