using System.Drawing;

namespace WinCon;

// Isolated file harness only. These checks run without terminating a host.
internal sealed partial class FileApi
{
    private async Task CheckArchiveObserver()
    {
        CheckArchiveLists();
        using var worker = System.Diagnostics.Process.GetCurrentProcess();
        foreach (string mode in new[] { "closed", "reader", "old", "delayed" })
        {
            string path = Path.Combine(layout.Temp, Guid.NewGuid().ToString("N") + ".probe");
            using var marker = File.OpenHandle(path + ".id", FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None, FileOptions.DeleteOnClose);
            var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            FileStream? holder = null;
            try
            {
                if (mode != "delayed") File.WriteAllText(path, "test");
                if (mode == "reader") holder = File.OpenRead(path);
                if (mode == "old")
                {
                    File.SetCreationTimeUtc(path, worker.StartTime.ToUniversalTime().AddHours(-1));
                    holder = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.Read);
                }
                Task observation = ObserveNewArchive(marker, path, worker, end.Task);
                if (mode == "delayed")
                {
                    await Task.Delay(700);
                    holder = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                }
                await observation.WaitAsync(TimeSpan.FromSeconds(3));
                if ((RandomAccess.GetLength(marker) > 0) != (mode == "delayed"))
                    throw new InvalidDataException("Unexpected compression observer result for " + mode);
            }
            finally
            {
                end.TrySetResult();
                holder?.Dispose();
                File.Delete(path);
            }
        }
    }

    private void CheckArchiveLists()
    {
        foreach (string mode in new[] { "original", "filtered", "changed", "unknown" })
        {
            string work = Path.Combine(layout.Temp, "archive-" + Guid.NewGuid().ToString("N"));
            string stem = Guid.NewGuid().ToString("N");
            string prefix = Path.Combine(work, stem);
            Directory.CreateDirectory(work);
            using (var marker = MarkCompressionScratch(work, stem + ".7z") ?? throw new IOException())
            {
                using var members = File.OpenHandle(prefix + ".txt", FileMode.CreateNew, FileAccess.Write);
                using var archive = File.OpenHandle(prefix + ".7z", FileMode.CreateNew, FileAccess.Write);
                RecordScratchFile(marker, members, MembersSlot);
                RecordScratchFile(marker, archive, OutputSlot);
                if (mode != "original")
                {
                    using var masks = File.OpenHandle(prefix + ".omit", FileMode.CreateNew, FileAccess.Write);
                    if (mode != "unknown") RecordScratchFile(marker, mode == "changed" ? members : masks, null);
                }
            }
            RecoverCompressionDirectory(work);
            if (mode is "changed" or "unknown")
            {
                if (!File.Exists(prefix + ".omit") || !File.Exists(prefix + ".txt") ||
                    !File.Exists(prefix + ".7z") || !File.Exists(Path.Combine(work, ScratchMarker(work))))
                    throw new InvalidDataException("Unrecognized exclusion list was not preserved.");
                // This test owns the mismatched file, the recovery code must leave it alone.
                File.Delete(prefix + ".omit");
                RecoverCompressionDirectory(work);
            }
            if (Directory.Exists(work)) throw new InvalidDataException("Registered scratch was not removed.");
        }
    }
}

// Linked only into ScreenHarness. No desktop pixels or user files are read.
internal static class ScreenFixture
{
    private static readonly DisplayMonitor Monitor = new(0, 0, 0, 640, 360, true, 96, "fixture");
    private static readonly DisplayMonitor Left = new(1, -800, -100, 800, 600, false, 144, "left");
    private static readonly DisplayMonitor Below = new(2, 80, 360, 480, 320, false, 120, "below");
    private static readonly bool Mixed = Environment.GetEnvironmentVariable("WINCON_TEST_MIXED_DPI") == "1";
    public static DisplayLayout Read() => Mixed ? new([Monitor, Left, Below]) : new([Monitor]);

    public static void CheckStage8()
    {
        static FileEntry Entry(string name) => new(name, name, false, 0, DateTime.UnixEpoch);
        var ordered = FileApi.OrderForList([Entry("b"), Entry("a"), Entry("A")]);
        if (!ordered.Select(e => e.Name).SequenceEqual(["A", "a", "b"]))
            throw new InvalidDataException("Unexpected case-sensitive tie order.");
        CheckCaptureHistory();
        CheckArchiveSizes();
        var present = Environment.ProcessPath!;
        var absent = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        if (!RecycleBin.Completed(0, true, present) || RecycleBin.Completed(0, false, absent) ||
            !RecycleBin.Completed(0x00270008, true, absent) || RecycleBin.Completed(0x00270008, true, present) ||
            RecycleBin.Completed(0x00270008, false, absent) || RecycleBin.Completed(1, true, absent) ||
            RecycleBin.Completed(unchecked((int)0x80070005), true, absent))
            throw new InvalidDataException("Recycle status classification failed.");
    }

    private static void CheckArchiveSizes()
    {
        static ArchiveEntry Parse(string format, string folder, string size)
        {
            var listing = $"Type = {format}\n----------\nPath = item\nFolder = {folder}\nSize = {size}\n";
            using var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(listing));
            using var reader = new StreamReader(input);
            return ArchiveIndex.Parse(reader, CancellationToken.None).GetAwaiter().GetResult().Entries["item"];
        }
        if (Parse("wim", "+", "") is not { Directory: true, Size: 0 } ||
            Parse("wim", "-", "23") is not { Directory: false, Size: 23 })
            throw new InvalidDataException("Incorrect WIM sizes.");
        foreach (var (format, folder, size) in new[] {
            ("wim", "-", ""), ("wim", "-", "-1"), ("wim", "+", "1"), ("wim", "+", "NaN"), ("zip", "+", "") })
        {
            try { Parse(format, folder, size); }
            catch (FileApiError e) when (e.Code == "invalid_request") { continue; }
            throw new InvalidDataException($"Invalid {format} size was accepted.");
        }
    }

    // Run explicitly outside HTTP tests, so regular smoke checks do not allocate large buffers.
    public static void CheckDefaultBudget()
    {
        const int mib = 1024 * 1024;
        var options = new V2Settings { SchemaVersion = 1 };
        if (options.PostCaptureMaxBytes != 64L * mib) throw new InvalidDataException("Unexpected default byte limit.");
        var layout = new DisplayLayout([Monitor]);
        var request = new ScreenRequest(Monitor, Monitor.Bounds, Monitor.Bounds.Size, false, 85);
        using var history = new CaptureHistory(options, TimeProvider.System);
        string Add(int length, byte marker)
        {
            var bytes = new byte[length];
            Array.Fill(bytes, marker);
            return history.Add(layout, request, "fixture", bytes, true).CaptureId;
        }
        var ids = Enumerable.Range(1, 4).Select(i => Add(16 * mib, (byte)i)).ToArray();
        void Verify(int index)
        {
            var bytes = history.GetImage(layout, 0, ids[index]).Bytes;
            if (bytes.Length != 16 * mib || bytes[0] != index + 1 || bytes[^1] != index + 1)
                throw new InvalidDataException("Retained frame data changed.");
        }
        for (int i = 0; i < ids.Length; i++) Verify(i);
        Reject(() => Add(64 * mib + 1, 5), "internal");
        Verify(0);
        Add(1, 6);
        Reject(() => history.GetImage(layout, 0, ids[0]));
        for (int i = 1; i < ids.Length; i++) Verify(i);
        if (history.ToDesktop(layout, ids[0], layout.Fingerprint, 0, 640, 360, 17, 25) != new Point(17, 25))
            throw new InvalidDataException("Image eviction lost coordinates.");
        Console.WriteLine("PASS 64 MiB exact, oversized frame rejected, one extra byte evicted oldest bytes only");
    }

    private static void Reject(Action action, string code = "invalid_request")
    {
        try { action(); }
        catch (DesktopApiError e) when (e.Code == code) { return; }
        throw new InvalidDataException($"Expected capture error: {code}");
    }

    // Isolated from the HTTP host's state. Small stand-in byte arrays exercise the same byte budget.
    private static void CheckCaptureHistory()
    {
        var layout = new DisplayLayout([Monitor, Left]);
        var request = new ScreenRequest(Left, new Rectangle(80, 60, 320, 180), new Size(160, 90), false, 85);
        var settings = new V2Settings { SchemaVersion = 1, PostCaptureMaxBytes = 6 };
        using var history = new CaptureHistory(settings, TimeProvider.System);
        string Add(int size) => history.Add(layout, request, "fixture", new byte[size], true).CaptureId;
        Point Origin(string id) => history.ToDesktop(layout, id, layout.Fingerprint, 1, 160, 90, 0, 0);
        var first = Add(3);
        var second = Add(3);
        if (Origin(first) != new Point(-719, -39) || history.GetImage(layout, 1, first).Bytes.Length != 3)
            throw new InvalidDataException("Negative monitor origin or exact byte budget mismatch.");
        Reject(() => history.GetImage(layout, 0, first));
        Reject(() => history.ToDesktop(layout, first, layout.Fingerprint, 0, 160, 90, 0, 0));
        Reject(() => Add(7), "internal");
        _ = history.GetImage(layout, 1, first);
        var newest = Add(1);
        Reject(() => history.GetImage(layout, 1, first));
        _ = history.GetImage(layout, 1, second);
        if (Origin(first) != new Point(-719, -39))
            throw new InvalidDataException("Evicting bytes discarded geometry.");

        using var restarted = new CaptureHistory(settings, TimeProvider.System);
        Reject(() => restarted.GetImage(layout, 1, newest));
        Reject(() => restarted.ToDesktop(layout, newest, layout.Fingerprint, 1, 160, 90, 0, 0));
        // Changing just DPI invalidates all IDs, even after switching back to the old layout.
        history.Observe(new DisplayLayout([Monitor, Left with { Dpi = 96 }]));
        history.Observe(layout);
        Reject(() => history.GetImage(layout, 1, newest));
        Reject(() => Origin(newest));
    }

    public static List<UiWindow> UiWindows(UiQuery query)
    {
        // Simulate a provider stuck before the first item. Only the worker should time out.
        if (query.Pid == 105) Thread.Sleep(TimeSpan.FromSeconds(query.TimeoutSeconds + 2d));
        UiWindow[] windows = [new(1, 101, "Editor A"), new(2, 102, "Editor B"), new(3, 103, "Nested"),
            new(4, 106, "Provider timeout")];
        return windows.Where(w => query.Pid is int pid ? w.Pid == pid :
            w.Title.Contains(query.Title!, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static List<UiNode> UiRoots(UiQuery query, out int count, out bool truncated)
    {
        static UiNode Node(string text, string role, bool clickable, params UiNode[] children) =>
            new(text, role, clickable, new UiBounds(20, 30, 80, 22), 0, false, "", [.. children]);
        truncated = query.Pid == 102;
        if (query.Pid == 106)
        {
            count = 3;
            throw new TimeoutException("Synthetic provider timeout after three elements.");
        }
        if (query.Pid == 103)
        {
            count = Math.Min(query.DepthLimit, 32) + 1;
            var branch = Node("保存", "Button", true);
            for (int i = 1; i < count; i++) branch = Node("Pane", "Group", false, branch);
            return [branch];
        }
        count = 6;
        return [Node("Editor", "Window", false, Node("操作", "Group", false,
            Node("保存", "Button", true), Node("名前を付けて保存", "Button", true),
            Node("保存先", "Text", false)), Node("閉じる", "Button", true))];
    }

    // This only serializes invented observations. The HTTP routes never simulate execution.
    public static void CheckAppReplies(V2Settings settings)
    {
        // Actual 200% -> 100% result. No progress, expansion or an unrelated
        // resize on a normal-sized axis must not pass the new fallback.
        if (!AppOperations.MatchesMinimum(540, 1, 160, 136) ||
            !AppOperations.MatchesMinimum(304, 1, 39, 39) ||
            AppOperations.MatchesMinimum(540, 1, 540, 136) ||
            AppOperations.MatchesMinimum(540, 1, 550, 136) ||
            AppOperations.MatchesMinimum(540, 1, 125, 136) ||
            AppOperations.MatchesMinimum(540, 240, 300, 136))
            throw new InvalidDataException("Incorrect minimum-size adjustment.");

        AppChecks.Replies(settings);
    }

    public static void CopyPixels(DisplayMonitor region, Bitmap bitmap)
    {
        var display = Read().Find(region.Monitor);
        if (!display.Bounds.Contains(region.Bounds)) throw new InvalidOperationException();
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.DarkBlue);
            var marker = region.Monitor switch { 1 => Brushes.Lime, 2 => Brushes.Red, _ => Brushes.Gold };
            g.FillRectangle(marker, display.X + 80 - region.X, display.Y + 60 - region.Y, 160, 90);
        }
    }
}
