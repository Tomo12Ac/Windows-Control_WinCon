using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using WinCon;

internal static class DesktopLiveChecks
{
    public static async Task RunAsync(WinConSettings settings, string directory, string fixtureExe, bool textOnly)
    {
        Check(WindowsSession.GetState() == "ready", "The interactive Windows session is not ready.");
        var title = $"WinCon V1 test {Guid.NewGuid():N}";
        var stateFile = Path.Combine(directory, "desktop-target.jsonl");
        using var fixture = StartFixture(fixtureExe, stateFile, title);
        using var logger = RequestLog.Open(Path.Combine(directory, "DesktopLiveLogs"));
        var history = new MutationHistory(settings.RequestCountLimit, TimeSpan.FromMinutes(10), TimeProvider.System);
        await using var desktop = new DesktopEndpoints(settings, history, WindowsSession.GetState, DisplayLayout.Read);
        var binding = new ListenerBinding(IPAddress.Loopback, "win.test.ts.net", "desktop-live");
        await using var server = WinConHttp.Build(binding, 0, Stopwatch.GetTimestamp(), logger,
            IPAddress.Loopback.Equals, 64 * 1024, desktopEndpoints: desktop);
        try
        {
            var state = await AwaitStateAsync(stateFile, _ => true);
            var handle = (nint)state.GetProperty("Handle").GetInt64();
            await server.StartAsync();
            using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()), Timeout = TimeSpan.FromSeconds(18) };
            client.DefaultRequestHeaders.Host = "win";
            if (textOnly)
            {
                Console.WriteLine("Waiting for the WinCon V1 test window to become foreground for text and clipboard.");
                await WaitForForegroundAsync(handle);
                await Task.Delay(500);
                await VerifyTextAsync(client, handle, stateFile);
                await VerifyAmbiguousTitleAsync(client, fixtureExe, stateFile, title);
                return;
            }

            var layout = await SuccessAsync(await client.GetAsync("/screen/monitors"));
            var fingerprint = layout.GetProperty("layout_fingerprint").GetString();
            foreach (var monitor in layout.GetProperty("monitors").EnumerateArray())
            {
                var id = monitor.GetProperty("monitor").GetInt32();
                using var snapshot = await client.GetAsync($"/screen?monitor={id}");
                Check(snapshot.IsSuccessStatusCode, $"Screen request returned {snapshot.StatusCode}.");
                var bytes = await snapshot.Content.ReadAsByteArrayAsync();
                Check(snapshot.Content.Headers.ContentType?.MediaType == "image/png" &&
                    snapshot.Content.Headers.ContentLength == bytes.Length && bytes.Length > 24, "Missing PNG response metadata.");
                Check(snapshot.Headers.GetValues("X-MuseControl-Monitor").Single() == id.ToString() &&
                    snapshot.Headers.GetValues("X-MuseControl-Width").Single() == monitor.GetProperty("width").GetInt32().ToString() &&
                    snapshot.Headers.GetValues("X-MuseControl-Height").Single() == monitor.GetProperty("height").GetInt32().ToString() &&
                    snapshot.Headers.GetValues("X-MuseControl-Layout-Fingerprint").Single() == fingerprint,
                    "Screen metadata and monitor metadata differed.");
                Check(DateTimeOffset.TryParse(snapshot.Headers.GetValues("X-MuseControl-Captured-At").Single(), out var capture) &&
                    capture.Offset == TimeSpan.Zero, "The capture time was not UTC.");
                Check(BinaryPrimitives.ReadUInt64BigEndian(bytes) == 0x89504e470d0a1a0a &&
                    BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)) == monitor.GetProperty("width").GetInt32() &&
                    BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)) == monitor.GetProperty("height").GetInt32(),
                    "The PNG dimensions differed from monitor metadata.");
            }
            Console.WriteLine("PASS current Windows monitors, PNG length, dimensions and required headers");

            var ui = await SuccessAsync(await client.PostAsJsonAsync("/ui", new { title }));
            Check(ui.GetProperty("layout_fingerprint").GetString() == fingerprint, "UI coordinates have another layout.");
            var nodes = ui.GetProperty("elements").EnumerateArray().SelectMany(WalkTree).ToArray();
            Check(nodes.Any(node => node.GetProperty("text").GetString() == "WinCon test button" &&
                node.GetProperty("clickable").GetBoolean()), "UIA did not return the clickable fixture button.");
            Check(nodes.Any(node => node.GetProperty("text").GetString() == "WinCon test text"), "UIA did not return the fixture text box.");
            var byPid = await SuccessAsync(await client.PostAsJsonAsync("/ui", new { pid = fixture.Id }));
            Check(byPid.GetProperty("count").GetInt32() >= 3, "The PID-based UI query did not return the target.");
            Console.WriteLine("PASS UIA by title and PID. Waiting for the WinCon V1 test window to become foreground.");

            await WaitForForegroundAsync(handle);
            await Task.Delay(500);
            state = await AwaitStateAsync(stateFile, _ => true);
            await SendPointAsync(client, handle, layout, state, "PadStart", "move");
            var pointer = state.GetProperty("PadStart");
            await VerifyPointerAsync(pointer.GetProperty("X").GetInt32(), pointer.GetProperty("Y").GetInt32());
            Console.WriteLine("PASS pointer location after move");
            await SendPointAsync(client, handle, layout, state, "Button", "tap");
            await AwaitStateAsync(stateFile, app => app.GetProperty("Clicks").GetInt32() == 1);
            await SendPointAsync(client, handle, layout, state, "PadStart", "swipe", "PadEnd");
            string? dragFailure = null;
            try
            {
                await AwaitStateAsync(stateFile, app => app.GetProperty("Drags").GetInt32() == 1);
                Console.WriteLine("PASS fixture drag");
            }
            catch (OperationCanceledException)
            {
                var last = await AwaitStateAsync(stateFile, _ => true);
                dragFailure = $"Drag check did not complete (downs={last.GetProperty("PadDowns").GetInt32()}, ups={last.GetProperty("PadUps").GetInt32()}).";
                Console.Error.WriteLine(dragFailure);
            }
            await SendPointAsync(client, handle, layout, state, "Field", "click");
            await SendPointAsync(client, handle, layout, state, "Field", "scroll");
            string? wheelFailure = null;
            try
            {
                await AwaitStateAsync(stateFile, app => app.GetProperty("Wheel").GetInt32() != 0);
                Console.WriteLine("PASS fixture wheel");
            }
            catch (OperationCanceledException)
            {
                wheelFailure = "The dedicated window did not observe a wheel event.";
                Console.Error.WriteLine(wheelFailure);
            }
            await VerifyTextAsync(client, handle, stateFile);
            await VerifyAmbiguousTitleAsync(client, fixtureExe, stateFile, title);
            Check(dragFailure is null, dragFailure ?? "");
            Check(wheelFailure is null, wheelFailure ?? "");
        }
        finally
        {
            await server.StopAsync();
            await StopFixtureAsync(fixture);
        }
    }

    private static async Task VerifyTextAsync(HttpClient client, nint handle, string stateFile)
    {
        RequireForeground(handle);
        await SuccessAsync(await client.PostAsJsonAsync("/input", new { op = "key", keys = new[] { "Ctrl", "F6" } }));
        await AwaitStateAsync(stateFile, app => app.GetProperty("Chords").GetInt32() == 1);
        Console.WriteLine("PASS dedicated window keyboard combination");
        await Task.Delay(100);
        const string direct = "日本語🙂\r\n直接入力";
        RequireForeground(handle);
        await SuccessAsync(await client.PostAsJsonAsync("/input", new { op = "text", text = direct }));
        await AwaitStateAsync(stateFile, app => app.GetProperty("Text").GetString() == direct);
        Console.WriteLine("PASS dedicated window direct Unicode and newline");
        const string clipboard = "\r\n貼り付け🚀";
        RequireForeground(handle);
        await SuccessAsync(await client.PostAsJsonAsync("/input", new { op = "text", mode = "clipboard", text = clipboard }));
        await AwaitStateAsync(stateFile, app => app.GetProperty("Text").GetString() == direct + clipboard);
        Console.WriteLine("PASS dedicated window clipboard Unicode and newline");
    }

    private static async Task VerifyAmbiguousTitleAsync(HttpClient client, string fixtureExe, string stateFile, string title)
    {
        using var duplicate = StartFixture(fixtureExe, stateFile + ".duplicate", title);
        try
        {
            await AwaitStateAsync(stateFile + ".duplicate", _ => true);
            using var response = await client.PostAsJsonAsync("/ui", new { title });
            using var value = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var error = value.RootElement;
            Check(error.GetProperty("error").GetProperty("code").GetString() == "invalid_request" &&
                error.GetProperty("data").GetProperty("candidates").GetArrayLength() == 2,
                "A title matching two fixture windows did not return both candidates.");
            Console.WriteLine("PASS ambiguous title detection");
        }
        finally
        {
            await StopFixtureAsync(duplicate);
        }
    }

    private static Process StartFixture(string executable, string stateFile, string title)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("--target");
        info.ArgumentList.Add(stateFile);
        info.ArgumentList.Add(title);
        return Process.Start(info) ?? throw new InvalidOperationException("Could not start the test window.");
    }

    private static async Task StopFixtureAsync(Process process)
    {
        if (!process.HasExited)
            process.Kill();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task WaitForForegroundAsync(nint handle)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        while (GetForegroundWindow() != handle)
            await Task.Delay(50, deadline.Token);
    }

    private static void RequireForeground(nint handle) =>
        Check(GetForegroundWindow() == handle, "The fixture window lost focus. Test input stopped.");

    private static async Task VerifyPointerAsync(int expectedX, int expectedY)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        CursorPoint actual;
        do
        {
            Check(GetCursorPos(out actual), "The OS pointer location could not be read.");
            if (Math.Abs(actual.X - expectedX) <= 1 && Math.Abs(actual.Y - expectedY) <= 1)
                return;
            await Task.Delay(30);
        } while (DateTime.UtcNow < deadline);
        throw new InvalidOperationException(
            $"Expected fixture point ({expectedX}, {expectedY}); the OS pointer remained at ({actual.X}, {actual.Y}).");
    }

    private static async Task SendPointAsync(HttpClient client, nint handle, JsonElement layout, JsonElement state,
        string position, string operation, string? endPosition = null)
    {
        var point = state.GetProperty(position);
        var x = point.GetProperty("X").GetInt32();
        var y = point.GetProperty("Y").GetInt32();
        var monitor = layout.GetProperty("monitors").EnumerateArray().Single(item =>
            x >= item.GetProperty("x").GetInt32() && x < item.GetProperty("x").GetInt32() + item.GetProperty("width").GetInt32() &&
            y >= item.GetProperty("y").GetInt32() && y < item.GetProperty("y").GetInt32() + item.GetProperty("height").GetInt32());
        var left = monitor.GetProperty("x").GetInt32();
        var top = monitor.GetProperty("y").GetInt32();
        var end = endPosition is null ? point : state.GetProperty(endPosition);
        RequireForeground(handle);
        await SuccessAsync(await client.PostAsJsonAsync("/input", new
        {
            op = operation,
            monitor = monitor.GetProperty("monitor").GetInt32(),
            width = monitor.GetProperty("width").GetInt32(),
            height = monitor.GetProperty("height").GetInt32(),
            layout_fingerprint = layout.GetProperty("layout_fingerprint").GetString(),
            x = x - left,
            y = y - top,
            to_x = end.GetProperty("X").GetInt32() - left,
            to_y = end.GetProperty("Y").GetInt32() - top,
            delta = 120
        }));
    }

    private static async Task<JsonElement> AwaitStateAsync(string path, Func<JsonElement, bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (true)
        {
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                string? last = null;
                while (await reader.ReadLineAsync(deadline.Token) is { } line)
                    last = line;
                if (last is not null)
                {
                    try
                    {
                        using var data = JsonDocument.Parse(last);
                        if (condition(data.RootElement))
                            return data.RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        // A fixture write in progress may not have finished the last line.
                    }
                }
            }
            await Task.Delay(40, deadline.Token);
        }
    }

    private static IEnumerable<JsonElement> WalkTree(JsonElement node)
    {
        yield return node;
        foreach (var child in node.GetProperty("children").EnumerateArray().SelectMany(WalkTree))
            yield return child;
    }

    private static async Task<JsonElement> SuccessAsync(HttpResponseMessage response)
    {
        using (response)
        using (var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Check(response.IsSuccessStatusCode && body.RootElement.GetProperty("ok").GetBoolean(), body.RootElement.ToString());
            return body.RootElement.GetProperty("data").Clone();
        }
    }

    private static void Check(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    [DllImport("User32.dll")]
    private static extern nint GetForegroundWindow();

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out CursorPoint point);
}
