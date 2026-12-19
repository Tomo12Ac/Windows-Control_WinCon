using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WinCon;

// Compiled only into the validation build. No server, live notices or keyboard input.
internal static class V21Checks
{
    private static void Check(bool ok, string test)
    {
        if (!ok) throw new InvalidDataException(test);
    }

    public static async Task<int> RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("wincon-checks-");
        try
        {
            CheckLanguages(temp.FullName);
            var denied = CheckWindowLayout();
            await Notices();
            CheckArchiveOptions();
            await CheckArchiveJobs(temp.FullName, denied);
            await VerifyToolDownloads(temp.FullName);
            return 0;
        }
        finally
        {
            foreach (var path in new[] { "Test.json", V2Settings.FileName })
                File.Delete(Path.Combine(temp.FullName, path));
            temp.Delete();
        }
    }

    private static FileApiError CheckWindowLayout()
    {
        Exception? failure = null;
        FileApiError? protectionError = null;
        var thread = new Thread(() =>
        {
            try
            {
                foreach (var pack in new[] { "English", "Japanese" })
                {
                    var text = DisplayText.Load(Path.Combine(AppContext.BaseDirectory, "Languages"), pack,
                        CultureInfo.InvariantCulture);
                    foreach (var body in new[] { "A&B\n日本語", new string('文', 8192) })
                    {
                        using var popup = new NoticeWindow(text, "完了 & ready", body, 0);
                        _ = popup.Handle; // Never show a window.
                        popup.PerformLayout();
                        var screen = System.Windows.Forms.Screen.PrimaryScreen!.WorkingArea;
                        var button = popup.Dismiss;
                        Check(!popup.Visible && popup.Body.Text == body && !popup.Body.UseMnemonic &&
                            popup.Title.Bottom < popup.Body.Top && button.Text == text[Phrase.Close] &&
                            screen.Contains(popup.Bounds) && button.Parent!.ClientRectangle.Contains(button.Bounds),
                            $"hidden popup layout: {pack} {popup.Bounds} {button.Bounds} {button.Parent!.ClientRectangle}");
                        Check(Math.Abs(popup.Left * 2 + popup.Width - screen.Left - screen.Right) <= 2 &&
                            Math.Abs(popup.Top * 2 + popup.Height - screen.Top - screen.Bottom) <= 2, "popup center");
                    }
                    foreach (var probe in new[] { new ToolSupport(true, SevenZipState.Available, true),
                        new ToolSupport(false, SevenZipState.Missing, false), new ToolSupport(false, SevenZipState.Incomplete, false) })
                    {
                        using var form = new ToolWindow(text, probe, AppContext.BaseDirectory);
                        _ = form.Handle;
                        var controls = form.Controls[0].Controls.Cast<System.Windows.Forms.Control>();
                        Check(!form.Visible && controls.OfType<System.Windows.Forms.Button>().Count() ==
                            (probe.CanDownload ? 2 : 1), "conditional download control");
                        Check(controls.OfType<System.Windows.Forms.LinkLabel>().Count() ==
                            (probe.Tailscale ? 0 : 3), "official links");
                    }
                    using var dialog = new ArchivePrompt(text, new string('s', 360), "destination", true, true);
                    var previous = dialog.Handle;
                    Check(ArchivePrompt.IsPrompt(previous), "missing prompt marker");
                    dialog.RecreateForCheck();
                    Check(ArchivePrompt.IsPrompt(dialog.Handle) &&
                        (previous == dialog.Handle || !ArchivePrompt.IsPrompt(previous)), "recreated prompt marker");
                    dialog.PerformLayout();
                    Check(!dialog.Visible && dialog.AcceptButton is System.Windows.Forms.Button { Enabled: false } &&
                        dialog.CancelButton != null, "hidden prompt");
                    var fields = dialog.Controls[0].Controls.OfType<System.Windows.Forms.TextBox>().ToArray();
                    Check(fields.Length == 3 && fields.Count(f => f.UseSystemPasswordChar) == 1 &&
                        fields.Count(f => f.ReadOnly && f.Multiline && f.TabStop) == 2, "masked input and navigable paths");
                    var editable = fields.Single(f => f.UseSystemPasswordChar);
                    editable.Text = "local-test-only";
                    Check(((System.Windows.Forms.Button)dialog.AcceptButton!).Enabled, "nonempty prompt");
                    editable.Clear();
                    Check(!((System.Windows.Forms.Button)dialog.AcceptButton!).Enabled, "empty prompt");

                    using var denied = new ArchivePrompt(text, "source", "destination", false, false)
                        { SimulateProtectionFailure = true };
                    bool shown = false;
                    denied.VisibleChanged += (_, _) => shown |= denied.Visible;
                    try { denied.Show(); throw new Exception("unprotected prompt allowed"); }
                    catch (FileApiError ex) when (ex.Code == "not_supported") { protectionError = ex; }
                    Check(!shown && !denied.IsHandleCreated, "unprotected prompt retained");
                }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) throw failure;
        Console.WriteLine("PASS hidden forms, centering, short and long messages, prompt recreation, protection failure, English and Japanese");
        return protectionError ?? throw new Exception("missing protection failure");
    }

    private sealed class Backdrop : System.Windows.Forms.Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);
    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    // A tiny, known background behind the real edit control gives us a positive
    // pixel test. Never persist an image or take a screenshot of the full desktop.
    private static async Task CheckPrivatePrompt(DesktopNotices host, CancellationToken token)
    {
        var layout = DisplayLayout.Read();
        var color = Color.FromArgb(33, 146, 179);
        var title = "WinCon-check-" + Guid.NewGuid().ToString("N");
        Backdrop? backdrop = null;
        string promptTitle = "";
        Rectangle crop = default;
        nint edit = 0;
        try
        {
            await host.InspectPromptAsync(dialog =>
            {
                // The test may start behind the active app. Raise only this
                // fixture for the pixel comparison, without taking focus.
                Check(SetWindowPos(dialog.Handle, -1, 0, 0, 0, 0, 0x13), "prompt placement");
                var field = dialog.Controls[0].Controls.OfType<System.Windows.Forms.TextBox>()
                    .Single(f => f.UseSystemPasswordChar);
                var box = field.RectangleToScreen(field.ClientRectangle);
                crop = new Rectangle(box.Left + 4, box.Top + 2, 64, 8);
                Check(box.Contains(crop) && field.Visible && ArchivePrompt.IsPrompt(dialog.Handle), "visible password field");
                edit = field.Handle;
                promptTitle = dialog.Text += " " + Guid.NewGuid().ToString("N");
                backdrop = new Backdrop
                {
                    ShowInTaskbar = false, BackColor = color, Text = title,
                    StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                    FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
                    Bounds = Rectangle.Inflate(crop, 12, 12)
                };
                backdrop.Show();
                Check(SetWindowPos(backdrop.Handle, dialog.Handle, 0, 0, 0, 0, 0x13), "backdrop placement");
                backdrop.Refresh();
            });
            await Task.Delay(160, token);
            Check(DwmFlush() >= 0, "desktop composition unavailable");
            Check(WindowFromPoint(new Point(crop.X + 1, crop.Y + 1)) == edit,
                "password field must be in front of the test background");
            var monitor = layout.Monitors.Single(m => m.Bounds.Contains(crop));
            crop.Offset(-monitor.X, -monitor.Y);
            using var gate = new SemaphoreSlim(1, 1);
            using var history = new CaptureHistory(new V2Settings { SchemaVersion = 1 }, TimeProvider.System);
            var screen = new ScreenEndpoints(gate, history, DisplayLayout.Read, DisplayLayout.CopyPixels);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            await using var app = builder.Build();
            screen.Map(app);
            var route = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
                .OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText == "/screen");
            foreach (bool jpeg in new[] { false, true })
            {
                var request = new ScreenRequest(monitor, crop, jpeg ? new Size(32, 4) : crop.Size, jpeg, 95);
                string queryString = $"?monitor={monitor.Monitor}&x={crop.X}&y={crop.Y}&width={crop.Width}&height={crop.Height}";
                if (jpeg)
                {
                    var result = JsonSerializer.SerializeToElement(screen.AfterInput(layout, request, token));
                    var id = result.GetProperty("Data").GetProperty("CaptureId").GetString()!;
                    queryString = $"?monitor={monitor.Monitor}&capture_id={id}";
                }
                using var stream = new MemoryStream();
                var context = new DefaultHttpContext { RequestServices = app.Services, RequestAborted = token };
                context.Request.Method = "GET";
                context.Request.Path = "/screen";
                context.Request.QueryString = new QueryString(queryString);
                context.Response.Body = stream;
                await route.RequestDelegate!(context);
                Check(context.Response.StatusCode == 200 && context.Response.ContentType == (jpeg ? "image/jpeg" : "image/png"),
                    "screen response");
                stream.Position = 0;
                using var image = new Bitmap(stream);
                Check(image.Size == request.Output, "capture size");
                for (int y = 0; y < image.Height; y++)
                for (int x = 0; x < image.Width; x++)
                {
                    var pixel = image.GetPixel(x, y);
                    int limit = jpeg ? 5 : 0;
                    Check(Math.Abs(color.R - pixel.R) <= limit && Math.Abs(color.G - pixel.G) <= limit &&
                        Math.Abs(color.B - pixel.B) <= limit, "expected only the backdrop in the retained capture");
                }
            }
            Console.WriteLine("PASS live protected field: /screen PNG and retained resized JPEG contain only the test background");

            await using var worker = new UiWorker();
            var query = new UiQuery(Environment.ProcessId, null, layout.Monitors, layout.Fingerprint, 128, 8, 5);
            var data = await worker.QueryAsync(query, token);
            var windows = data.GetProperty("windows").EnumerateArray().ToArray();
            Check(windows.Any(w => w.GetProperty("title").GetString() == title) &&
                windows.All(w => w.GetProperty("title").GetString() != promptTitle), "UI PID prompt exclusion");
            try
            {
                await worker.QueryAsync(query with { Pid = null, Title = promptTitle }, token);
                throw new InvalidDataException("password dialog found by title");
            }
            catch (DesktopApiError ex) when (ex.Code == "not_found") { }
            Console.WriteLine("PASS UI worker: prompt absent by PID and title, ordinary test window still readable");
        }
        finally
        {
            if (backdrop != null) await host.InspectPromptAsync(_ => backdrop.Dispose());
        }
    }

    // Exercise the real dialog cancellation path without starting a job, requesting
    // any real input, writing files, or sending keyboard/mouse events.
    public static async Task<int> CancelDialogAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var stopJob = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        await using var host = new DesktopNotices("Japanese");
        var sample = new FileCall(JsonSerializer.SerializeToElement(new
        {
            op = "extract", path = "WinCon 2.1 表示テスト（入力不要）.7z", destination = "自動で閉じます"
        }));
        var waiting = host.AskAsync(sample, stopJob.Token);
        try
        {
            for (var i = 0; i < 100 && !waiting.IsCompleted; i++)
            {
                bool visible = await host.HasPromptAsync();
                if (visible) break;
                await Task.Delay(25, deadline.Token);
            }
            if (waiting.IsCompleted) { await waiting; throw new InvalidOperationException("Unexpected prompt completion"); }
            await Task.Delay(650, deadline.Token);
            Check(await host.HasPromptAsync(),
                "expected one visible local archive prompt");
            await CheckPrivatePrompt(host, deadline.Token);
            stopJob.Cancel();
            try { await waiting.WaitAsync(deadline.Token); throw new Exception("cancel not observed"); }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
            // A dispatcher roundtrip ensures FormClosed has completed.
            Check(!await host.HasPromptAsync(), "orphaned prompt");
            Console.WriteLine("PASS local archive dialog opened, cancelled and closed without input");
            return 0;
        }
        finally { stopJob.Cancel(); }
    }

    // Opt in separately. Uses only these two fixed samples, without any server or input.
    public static async Task<int> VisibleAsync(bool windowsOnly)
    {
        await using var host = new DesktopNotices("Japanese");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        int before;
        try { before = WindowsToast.HistoryCount(); }
        catch (System.Runtime.InteropServices.COMException) { before = 0; }
        Console.WriteLine($"WinCon entries before submission: {before}");
        try
        {
            var os = await host.ShowAsync(new("WinCon 2.1", "Windows標準通知の表示テストです。", "windows", 0), deadline.Token);
            Check(os == NoticeResult.Accepted, "Windows notification not accepted: " + os);
        }
        catch (System.Runtime.InteropServices.COMException e)
        {
            Console.WriteLine($"Windows notification error: 0x{e.HResult:X8} {e.StackTrace?.Split('\n')[1]}");
            return 3;
        }
        Console.WriteLine("PASS submitted Windows notification to Windows Runtime");
        await Task.Delay(1800, deadline.Token);
        int count = WindowsToast.HistoryCount();
        Console.WriteLine($"WinCon entries in notification center: {count}");
        if (count <= before) return 2;
        if (windowsOnly) return 0;
        var popup = new Notice("通知のテスト", "画面中央の小窓です。\n操作しなくても10秒後に閉じます。", "popup", 10);
        Check(await host.ShowAsync(popup, deadline.Token) == NoticeResult.Accepted, "popup not accepted");
        Console.WriteLine("PASS showed one centered notification");
        await Task.Delay(11000, deadline.Token);
        Check(!await host.HasPopupAsync(), "popup did not close");
        Console.WriteLine("PASS popup closed");
        return 0;
    }

    private static void CheckLanguages(string path)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "Languages");
        var ja = CultureInfo.GetCultureInfo("ja-JP");
        var en = CultureInfo.GetCultureInfo("en-US");
        foreach (var name in new[] { "Japanese", "English" })
        {
            var values = JsonSerializer.Deserialize<Dictionary<int, string>>(
                File.ReadAllText(Path.Combine(directory, name + ".json")))!;
            Check(Enum.GetValues<Phrase>().All(k => values.TryGetValue((int)k, out var value) &&
                !string.IsNullOrWhiteSpace(value)), "translation coverage");
        }
        var settings = Path.Combine(path, V2Settings.FileName);
        File.WriteAllText(settings, """{"schema_version":1}""");
        var options = V2Settings.Load(path);
        Check(options.DisplayLanguage == "auto" && !File.ReadAllText(settings).Contains("display_language"),
            "old settings must load without modification");
        var japanese = DisplayText.Load(directory, "auto", ja);
        Check(japanese[Phrase.Close] == "閉じる" && DisplayText.Load(directory, "auto", en)[Phrase.Close] == "Close",
            "Windows culture");
        Check(DisplayText.Load(directory, "English", ja)[Phrase.Close] == "Close", "manual setting");
        File.WriteAllText(settings, """{"schema_version":1,"display_language":"Test"}""");
        var file = Path.Combine(path, "Test.json");
        File.WriteAllText(file, """{"1":"Fermer","2":""}""");
        var custom = DisplayText.Load(path, V2Settings.Load(path).DisplayLanguage, ja);
        Check(custom[Phrase.Close] == "Fermer" && custom[Phrase.Cancel] == "Cancel", "partial translation");
        foreach (var malformed in new[] { "{", "null", """{"1":"x","1":"y"}""", """{"name":"invalid"}""" })
        {
            File.WriteAllText(file, malformed);
            Check(DisplayText.Load(path, "Test", ja)[Phrase.Close] == "Close", "invalid language fallback");
        }
        Check(DisplayText.Load(path, "Missing", en)[Phrase.Cancel] == "Cancel", "embedded fallback");
        Check(!DisplayText.IsName("../Test") && !DisplayText.IsName(@"C:\file") && !DisplayText.IsName(null), "name");
        Console.WriteLine("PASS display language, legacy settings, translation keys, fallback");
    }

    private static void CheckArchiveOptions()
    {
        var settings = new V2Settings { SchemaVersion = 1 };
        ArchiveOptions Parse(string json) =>
            ArchiveOptions.Parse(new FileCall(JsonSerializer.Deserialize<JsonElement>(json)), settings);
        foreach (var json in new[]
        {
            """{"op":"compress","format":"7z","password_prompt":true}""",
            """{"op":"compress","format":"zip","encryption":"aes256","password":"sample","password_prompt":true}""",
            """{"op":"extract","format":"tar","password_prompt":true}""",
            """{"op":"extract","format":"wim","password_prompt":true}""",
            """{"op":"extract","password_prompt":1}"""
        })
        {
            try { Parse(json); throw new Exception("Expected invalid archive options"); }
            catch (FileApiError ex) when (ex.Code == "invalid_request") { }
        }
        try
        {
            var zip = Parse("""{"op":"compress","format":"zip","encryption":"aes256","password_prompt":true}""");
            var legacy = Parse("""{"op":"compress","format":"zip","encryption":"aes256","password":"sample"}""");
            Check(zip.Password == null && legacy.Password == "sample" &&
                zip.Switches.SequenceEqual(legacy.Switches) && zip.Switches.Contains("-mem=AES256"), "ZIP options");
            var seven = Parse("""{"op":"compress","format":"7z","encryption":"aes256","encrypt_names":true,"password_prompt":true}""");
            Check(seven.Switches.Contains("-mhe=on"), "7z options");
            Check(Parse("""{"op":"extract","password_prompt":true}""").Password == null, "extract options");
            Console.WriteLine("PASS archive format, password source, ZIP and 7z options, V2 compatibility");
        }
        catch (FileApiError e) when (e.Code == "not_supported")
        {
            Console.WriteLine("SKIP valid archive options: 7-Zip unavailable");
        }
    }

    private static async Task CheckArchiveJobs(string root, FileApiError protectionError)
    {
        var options = new V2Settings { SchemaVersion = 1 };
        try { _ = ArchiveOptions.Find(options); }
        catch (FileApiError e) when (e.Code == "not_supported")
        {
            Console.WriteLine("SKIP archive roundtrip: 7-Zip unavailable");
            return;
        }
        var layout = new WinConLayout(root);
        Directory.CreateDirectory(layout.Temp);
        Directory.CreateDirectory(layout.Config);
        var sample = Path.Combine(root, "sample.txt");
        var archive = Path.Combine(root, "sample.7z");
        var output = Path.Combine(root, "unpacked");
        var cancelled = Path.Combine(root, "cancelled.7z");
        var example = Path.Combine(layout.Config, "WinCon.example.json");
        var settings = Path.Combine(layout.Config, "WinCon.json");
        try
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "..", "Config", "WinCon.example.json"), example);
            File.WriteAllText(sample, "WinCon archive test");
            using var logger = new Serilog.LoggerConfiguration().CreateLogger();
            var history = new MutationHistory(20, TimeSpan.FromMinutes(10), TimeProvider.System);
            var secret = Guid.NewGuid().ToString("N");
            var answer = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int asks = 0;
            async Task<string?> Ask(FileCall call, CancellationToken token)
            {
                Interlocked.Increment(ref asks);
                Check(!call.Has("password"), "plain password in prompt call");
                return await answer.Task.WaitAsync(token);
            }
            await using var files = new FileApi(layout, WinConSettings.Load(root), options, history,
                logger, CancellationToken.None, Ask);
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
            await using var app = builder.Build();
            files.Map(app);
            var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints)
                .OfType<RouteEndpoint>().ToDictionary(e => e.RoutePattern.RawText!);
            async Task<JsonElement> Send(string route, object? body, string? id = null, int expected = 200)
            {
                var context = new DefaultHttpContext { RequestServices = app.Services };
                context.Request.Method = body == null ? "GET" : "POST";
                context.Request.Path = route;
                if (id != null) context.Request.RouteValues["id"] = id;
                if (body != null)
                {
                    var data = JsonSerializer.SerializeToUtf8Bytes(body);
                    context.Request.ContentType = "application/json";
                    context.Request.ContentLength = data.Length;
                    context.Request.Body = new MemoryStream(data);
                }
                using var response = new MemoryStream();
                context.Response.Body = response;
                await routes[route].RequestDelegate!(context);
                var result = JsonSerializer.Deserialize<JsonElement>(response.ToArray());
                Check(!result.GetRawText().Contains(secret), "password in archive response");
                Check(context.Response.StatusCode == expected, $"archive {route} {context.Response.StatusCode}");
                return result.GetProperty(expected == 200 ? "data" : "error");
            }
            async Task<string> Start(object request)
            {
                var data = await Send("/file", request);
                return data.GetProperty("job_id").GetString()!;
            }
            async Task Finish(string id, string outcome)
            {
                for (int i = 0; i < 1000; i++)
                {
                    var job = await Send("/job/{id}", null, id);
                    if (job.GetProperty("state").GetString() == "done")
                    {
                        Check(job.GetProperty("outcome").GetString() == outcome,
                            "unexpected job outcome: " + job.GetProperty("outcome").GetString());
                        return;
                    }
                    await Task.Delay(20);
                }
                throw new TimeoutException("archive job");
            }
            var request = new { op = "compress", path = sample, destination = archive, format = "7z",
                encryption = "aes256", password_prompt = true, delete_source = false, client_request_id = "compress-1" };
            await Send("/file", new { op = "extract", path = sample, destination = output,
                password = "sample", password_prompt = true }, expected: 400);
            Check(asks == 0, "invalid options must not prompt");
            var first = await Start(request);
            await Send("/file", request);
            Check(!File.Exists(archive) && (await Send("/job/{id}", null, first)).GetProperty("state").GetString() == "running",
                "job must wait for local input");
            answer.SetResult(secret);
            await Finish(first, "succeeded");
            Check(asks == 1 && File.Exists(archive), "single prompt and archive");
            await Finish(await Start(new { op = "extract", path = archive, destination = output,
                password_prompt = true }), "succeeded");
            Check(asks == 2 && File.ReadAllText(Path.Combine(output, "sample.txt")) == File.ReadAllText(sample),
                "7z roundtrip");
            answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            answer.SetResult(null);
            var cancelRequest = request with { destination = cancelled, client_request_id = "cancel-1" };
            await Finish(await Start(cancelRequest), "cancelled");
            Check(asks == 3 && !File.Exists(cancelled), "cancelled input must not write");
            answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var waiting = await Start(cancelRequest with { client_request_id = "cancel-2" });
            for (int i = 0; i < 200 && Volatile.Read(ref asks) != 4; i++) await Task.Delay(10);
            Check(asks == 4, "prompt did not begin");
            await Send("/job/{id}/cancel", new { }, waiting);
            await Finish(waiting, "cancelled");
            Check(!File.Exists(cancelled) && File.Exists(sample), "cancelled job must not write");
            answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            answer.SetException(protectionError);
            var denied = await Start(cancelRequest with { client_request_id = "protection-failure", delete_source = true });
            await Finish(denied, "failed");
            var error = (await Send("/job/{id}", null, denied)).GetProperty("error");
            Check(error.GetProperty("code").GetString() == "not_supported" &&
                error.GetProperty("message").GetString() == protectionError.Message &&
                !File.Exists(cancelled) && File.ReadAllText(sample) == "WinCon archive test", "unprotected job must not write or delete");
            Console.WriteLine("PASS real 7-Zip roundtrip with simulated local input, deduplication, cancellation, protection failure, response privacy");
        }
        finally
        {
            foreach (var file in new[] { sample, archive, Path.Combine(output, "sample.txt"), cancelled, example, settings })
                File.Delete(file);
            foreach (var dir in new[] { output, layout.Config, layout.Temp, layout.Work })
                if (Directory.Exists(dir)) Directory.Delete(dir);
        }
    }

    private sealed class FakeFeed : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(request.RequestUri?.AbsoluteUri == ToolSupport.Url && request.Method == HttpMethod.Get, "pinned URL");
            Calls++;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                { Content = new ByteArrayContent("not an installer"u8.ToArray()) });
        }
    }

    private static async Task VerifyToolDownloads(string root)
    {
        var destination = Path.Combine(root, "test-download.bin");
        var existing = Path.Combine(root, ToolSupport.FileName);
        var probe = ToolSupport.Inspect(new V2Settings { SchemaVersion = 1 });
        Console.WriteLine($"Tool inventory: Tailscale={probe.Tailscale}, 7-Zip={probe.SevenZip}, 7z.sfx={probe.SelfExtract}");
        var configured = ToolSupport.Inspect(new V2Settings { SchemaVersion = 1,
            SevenZipPath = Path.Combine(root, "nonexistent", "7z.exe") });
        Check(configured.SevenZip == SevenZipState.Incomplete && !configured.CanDownload, "configured path");
        Check(new ToolSupport(true, SevenZipState.Missing, false).CanDownload ==
            (System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.X64),
            "download architecture");
        var sample = "fixed sample"u8.ToArray();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sample));
        using var feed = new FakeFeed();
        using var client = new HttpClient(feed);
        try
        {
            await ToolSupport.SaveAsync(new MemoryStream(sample), destination, hash, CancellationToken.None);
            Check(File.ReadAllBytes(destination).SequenceEqual(sample), "download integrity");
            try
            {
                await ToolSupport.SaveAsync(new MemoryStream(sample), destination, hash, CancellationToken.None);
                throw new Exception("existing file replaced");
            }
            catch (IOException) { }
            File.Delete(destination);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                await ToolSupport.SaveAsync(new MemoryStream(sample), destination, hash, cancelled.Token);
                throw new Exception("cancelled download was saved");
            }
            catch (OperationCanceledException) { }
            foreach (bool present in new[] { false, true })
            {
                if (present) File.WriteAllText(existing, "untouched");
                try
                {
                    await ToolSupport.DownloadAsync(root, client, CancellationToken.None);
                    throw new Exception("bad checksum accepted");
                }
                catch (InvalidDataException) { }
                Check(File.Exists(existing) == present && (!present || File.ReadAllText(existing) == "untouched"),
                    "failed verification must leave no new installer");
            }
            Check(feed.Calls == 1 && !Directory.EnumerateFiles(root, "*.part").Any() && !File.Exists(destination),
                "cleanup, reuse and cancellation");
            Console.WriteLine("PASS tool inventory, simulated feed, valid/corrupt/duplicate/cancelled download, no network");
        }
        finally { File.Delete(existing); File.Delete(destination); }
    }

    private static async Task Notices()
    {
        var history = new MutationHistory(30, TimeSpan.FromMinutes(10), TimeProvider.System);
        int sent = 0;
        var outcome = NoticeResult.Accepted;
        TaskCompletionSource<NoticeResult>? hold = null;
        Notice? latest = null;
        var endpoint = new NoticeEndpoint(history, (notice, _) =>
        {
            sent++;
            latest = notice;
            return hold?.Task ?? Task.FromResult(outcome);
        });
        using var services = new ServiceCollection().AddLogging()
            .ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower)
            .BuildServiceProvider();
        async Task<JsonElement> Post(string body, int code)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Method = "POST";
            context.Request.Path = "/notice";
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            using var output = new MemoryStream();
            context.Response.Body = output;
            var result = await endpoint.HandleAsync(context);
            await result.ExecuteAsync(context);
            Check(context.Response.StatusCode == code, $"expected {code}, received {context.Response.StatusCode}");
            var data = JsonSerializer.Deserialize<JsonElement>(output.ToArray());
            Check(data.GetProperty("ok").GetBoolean() == (code == 200), "envelope");
            Check(!data.GetRawText().Contains("plaintext-body"), "no message text in response");
            return data;
        }
        var original = """{"title":"A&B","body":"plaintext-body","mode":"popup","client_request_id":"one"}""";
        var ok = await Post(original, 200);
        Check(ok.GetProperty("data").GetProperty("accepted").GetBoolean() &&
            latest == new Notice("A&B", "plaintext-body", "popup", 10), "popup details");
        await Post("""{"mode":"popup","body":"plaintext-body","title":"A&B","duration_seconds":10,"client_request_id":"one"}""", 200);
        await Post(original.Replace("A&B", "different"), 400);
        Check(sent == 1 && history.Find("one") is { State: "done", Endpoint: "/notice" }, "deduplication");
        await Post("""{"title":"test","body":"完了","mode":"popup","duration_seconds":0}""", 200);
        Check(latest!.Seconds == 0, "manual close");
        await Post(JsonSerializer.Serialize(new { title = new string('x', 63), body = new string('y', 255), mode = "windows" }), 200);
        Check(latest!.Mode == "windows", "Windows notification");
        await Post("""{"title":"T","body":"default"}""", 200);
        Check(latest!.Mode == "windows", "omitted mode");
        await Post(JsonSerializer.Serialize(new { title = new string('t', 256), body = new string('あ', 8192),
            mode = "popup", duration_seconds = 86400, client_request_id = new string('a', 128) }), 200);
        Check(latest!.Seconds == 86400, "popup maximum");
        int previous = sent;
        foreach (var invalid in new[] {
            JsonSerializer.Serialize(new { title = "test", body = "body", mode = "popup", duration_seconds = 86401 }),
            JsonSerializer.Serialize(new { title = new string('t', 257), body = "text", mode = "popup" }),
            JsonSerializer.Serialize(new { title = "test", body = new string('y', 8193), mode = "popup" }),
            JsonSerializer.Serialize(new { title = "test", body = "text", client_request_id = new string('a', 129) }),
            "null", "{}", "{", """{"title":"T","body":" "}""",
            """{"title":"T","body":"x","mode":"unknown"}""",
            """{"title":"T","body":"x","mode":"windows","duration_seconds":2}""",
            """{"title":"T","body":"x","mode":"popup","duration_seconds":-1}""",
            """{"title":"T","body":"x","mode":"popup","extra":1}""",
            """{"title":"T","title":"S","body":"x","mode":"popup"}""",
            """{"title":"T","body":"x","mode":"popup","client_request_id":""}""",
            JsonSerializer.Serialize(new { title = new string('t', 64), body = "test", mode = "windows" }),
            JsonSerializer.Serialize(new { title = "test", body = new string('x', 256), mode = "windows" }),
            JsonSerializer.Serialize(new { title = "test", body = "a\0b", mode = "popup" })
        }) await Post(invalid, 400);
        Check(previous == sent, "invalid requests cannot display");
        hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var concurrent = original.Replace("one", "parallel");
        var waiting = Post(concurrent, 200);
        var receipt = await Post(concurrent, 200).WaitAsync(TimeSpan.FromSeconds(2));
        Check(sent == previous + 1 && receipt.GetProperty("data").GetProperty("state").GetString() == "running",
            "concurrent replay during display");
        hold.SetResult(NoticeResult.Accepted);
        await waiting;
        hold = null;
        outcome = NoticeResult.Locked;
        await Post(original.Replace("one", "two"), 423);
        Check(history.Find("two") is { State: "failed", ErrorCode: "locked" }, "locked receipt");
        outcome = NoticeResult.Busy;
        await Post(original.Replace("one", "three"), 409);
        Check(history.Find("three") is { State: "failed", ErrorCode: "busy" }, "busy receipt");
        outcome = NoticeResult.Disabled;
        await Post("""{"title":"T","body":"default"}""", 501);
        var xml = WindowsToast.Content(new Notice("<title>", "A&B <test> 完了", "windows", 0));
        var messages = System.Xml.Linq.XElement.Parse(xml).Descendants("text").Select(x => x.Value);
        Check(messages.SequenceEqual(new[] { "<title>", "A&B <test> 完了" }), "literal toast XML");
        await using var unused = new DesktopNotices("auto");
        Check(!await unused.HasPopupAsync(), "new dispatcher has no popup");
        Console.WriteLine("PASS POST /notice logic, both modes, limits, replay, lock/busy simulations and receipts");
    }
}
