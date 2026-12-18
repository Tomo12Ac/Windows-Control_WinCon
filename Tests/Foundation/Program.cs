using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using WinCon;

if (args is ["--listener-checks"])
{
    await VerifyRebindAsync();
    return 0;
}
if (args is ["--worker-parent-fixture"])
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return 0;
}
if (args is ["--ui-worker", var pid, var started] &&
    int.TryParse(pid, out var parentPid) && long.TryParse(started, out var parentStarted))
{
    var fixtureEvent = Environment.GetEnvironmentVariable(UiWorkerChecks.FixtureVariable);
    if (fixtureEvent is not null)
        return await UiWorkerChecks.RunFixtureAsync(fixtureEvent);
    return await UiWorker.RunAsync(parentPid, parentStarted,
        error => Console.Error.WriteLine($"{error.GetType().FullName} (0x{error.HResult:x8})\n{error.StackTrace}"));
}

var desktopLive = args is [_, "--desktop-live" or "--desktop-text", _];
if ((!desktopLive && args.Length is < 1 or > 2) || (args.Length == 2 && args[1] != "--large-transfer"))
    throw new ArgumentException("Pass the WinCon project root.");

var installation = Path.GetFullPath(args[0]);
var testDirectory = Path.Combine(installation, "Work", "Tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testDirectory);

if (desktopLive)
{
    var configuration = Directory.CreateDirectory(Path.Combine(testDirectory, "Config")).FullName;
    File.Copy(Path.Combine(installation, "Config", "WinCon.example.json"), Path.Combine(configuration, "WinCon.example.json"));
    await DesktopLiveChecks.RunAsync(WinConSettings.Load(testDirectory), testDirectory, args[2], args[1] == "--desktop-text");
    return 0;
}

var settings = VerifyConfiguration(installation, testDirectory);
await VerifyRebindAsync();
await VerifyHttpAsync(testDirectory);
VerifyLogRetention(testDirectory);
await FileEndpointChecks.RunAsync(installation, testDirectory, args.Length == 2);
await VerifyDesktopContractsAsync(settings, testDirectory);
await UiWorkerChecks.RunAsync(installation, testDirectory);
await SystemLifecycleChecks.RunAsync(testDirectory);
Console.WriteLine("All foundation checks passed.");
return 0;

static WinConSettings VerifyConfiguration(string installation, string directory)
{
    var configDirectory = Directory.CreateDirectory(Path.Combine(directory, "Config")).FullName;
    var template = Path.Combine(configDirectory, "WinCon.example.json");
    var config = Path.Combine(configDirectory, "WinCon.json");
    File.Copy(Path.Combine(installation, "Config", "WinCon.example.json"), template);
    var defaults = WinConSettings.Load(directory);
    Check(defaults.Port == 18765 && defaults.RebindIntervalSeconds == 30, "defaults were not loaded");
    Check(File.ReadAllBytes(template).SequenceEqual(File.ReadAllBytes(config)), "initial configuration differs from template");
    var validJson = File.ReadAllText(config);
    foreach (var invalidJson in new[] { "{", validJson.Replace("18765", "65536"), validJson.Replace("120", "601") })
    {
        File.WriteAllText(config, invalidJson);
        try
        {
            WinConSettings.Load(directory);
            throw new Exception("invalid configuration was accepted");
        }
        catch (InvalidDataException)
        {
            Check(File.ReadAllText(config) == invalidJson, "invalid configuration was overwritten");
        }
    }
    Console.WriteLine("PASS configuration: generation, values, and malformed/out-of-range rejection");
    return defaults;
}

static async Task VerifyRebindAsync()
{
    foreach (var address in new[] { "100.64.0.0", "100.127.255.255" })
        Check(TailscaleBinding.IsTailscaleIPv4(IPAddress.Parse(address)), "Tailscale range rejected");
    foreach (var address in new[] { "100.63.255.255", "100.128.0.0", "127.0.0.1", "::ffff:100.64.1.1" })
        Check(!TailscaleBinding.IsTailscaleIPv4(IPAddress.Parse(address)), "unexpected source accepted");

    ListenerBinding? candidate = null;
    var bound = new List<ListenerBinding>();
    var closed = new List<ListenerBinding>();
    Exception? bindError = null;
    int failures = 0;
    await using var supervisor = new ListenerSupervisor(_ => Task.FromResult(candidate), (binding, _) =>
    {
        if (bindError != null) throw bindError;
        bound.Add(binding);
        return Task.FromResult<IAsyncDisposable>(new TestListener(() => closed.Add(binding)));
    }, (ok, _) => { if (!ok) failures++; });

    var first = new ListenerBinding(IPAddress.Parse("100.64.1.1"), "win.test.ts.net", "A");
    var second = new ListenerBinding(IPAddress.Parse("100.64.1.2"), "win.test.ts.net", "B");
    Check(first.Allows(new Microsoft.AspNetCore.Http.HostString("WIN.TEST.TS.NET.:18765"), 18765),
        "valid Host with explicit port was rejected");
    Check(!first.Allows(new Microsoft.AspNetCore.Http.HostString("win:invalid"), 18765),
        "Host with malformed port was accepted");
    Check(!first.Allows(new Microsoft.AspNetCore.Http.HostString("win.."), 18765),
        "Host with an extra root dot was accepted");
    await supervisor.RefreshAsync(default);
    Check(bound.Count == 0, "bound before an address was available");
    candidate = first;
    bindError = new IOException();
    await supervisor.RefreshAsync(default);
    bindError = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.AddressNotAvailable);
    await supervisor.RefreshAsync(default);
    Check(failures == 2 && bound.Count == 0, "transient bind errors were not retried");
    bindError = null;
    await supervisor.RefreshAsync(default);
    await supervisor.RefreshAsync(default);
    Check(bound.SequenceEqual([first]), "listener did not retry binding or duplicated the binding");
    candidate = null;
    await supervisor.RefreshAsync(default);
    Check(closed.SequenceEqual([first]), "listener remained active after its address vanished");
    candidate = first;
    await supervisor.RefreshAsync(default);
    candidate = second;
    await supervisor.RefreshAsync(default);
    candidate = second with { DnsName = "renamed.test.ts.net" };
    await supervisor.RefreshAsync(default);
    Check(bound.SequenceEqual([first, first, second, candidate]), "address or DNS changes did not rebind");
    Check(closed.SequenceEqual([first, first, second]), "old listener was not released");
    Console.WriteLine("PASS isolated discovery: no address, IO and socket bind retries, address loss and return, address and DNS changes");
}

static async Task VerifyHttpAsync(string directory)
{
    var logs = Directory.CreateDirectory(Path.Combine(directory, "Logs")).FullName;
    const string marker = "scrubbed-payload-canary";
    using (var logger = RequestLog.Open(logs))
    {
        var binding = new ListenerBinding(IPAddress.Loopback, "win.test.ts.net", "test");
        var allowSource = true;
        var history = new MutationHistory(200, TimeSpan.FromMinutes(10), TimeProvider.System);
        await using var app = WinConHttp.Build(binding, 0, Stopwatch.GetTimestamp(), logger,
            address => allowSource && IPAddress.Loopback.Equals(address), 4096, history: history);
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
            foreach (var host in new[] { "win", "WIN.TEST.TS.NET.", "127.0.0.1" })
            {
                using var reply = await SendAsync(client, "/health", host);
                var payload = reply.RootElement.GetProperty("data");
                Check(reply.RootElement.GetProperty("ok").GetBoolean(), "health response failed");
                Check(payload.GetProperty("api_version").GetInt32() == 1, "API version absent");
                Check(payload.GetProperty("session_state").GetString() is "ready" or "locked" or "disconnected",
                    "session state missing");
                Check(payload.GetProperty("shells").EnumerateArray().Any(shell => shell.GetString() == "cmd"),
                    "installed shell missing");
                Check(payload.GetProperty("capabilities").EnumerateArray().Select(value => value.GetString())
                    .SequenceEqual(["health", "requests"]),
                    "unexpected capabilities");
            }
            await AssertErrorAsync(client, "forbidden", "/health", "win.test.ts.net.bad.test");
            await AssertErrorAsync(client, "forbidden", "/health", "win:1");
            await AssertErrorAsync(client, "forbidden", "/health", "win", origin: "https://win.test.ts.net");
            await AssertErrorAsync(client, "forbidden", "/health", "win", method: HttpMethod.Options);
            await AssertErrorAsync(client, "invalid_request", "/unknown", "win", HttpMethod.Post, marker, "text/plain");
            await AssertErrorAsync(client, "not_found", "/unknown?private=" + marker, "win", HttpMethod.Post, marker, "application/json");
            await AssertErrorAsync(client, "invalid_request", "/file/upload", "win", HttpMethod.Post, marker, "application/json");
            await AssertErrorAsync(client, "not_found", "/file/upload", "win", HttpMethod.Post, marker, "application/octet-stream");
            var body = JsonSerializer.Serialize(new { client_request_id = "probe-id", command = marker });
            await AssertErrorAsync(client, "not_supported", "/command", "win", HttpMethod.Post, body, "application/json");
            await AssertErrorAsync(client, "not_supported", "/command", "win", HttpMethod.Post, body, "application/json");
            await AssertErrorAsync(client, "invalid_request", "/command", "win", HttpMethod.Post);
            await AssertErrorAsync(client, "invalid_request", "/command", "win", HttpMethod.Post, "{", "application/json");
            await AssertErrorAsync(client, "invalid_request", "/command", "win", HttpMethod.Post, "[]", "application/json");
            await AssertErrorAsync(client, "invalid_request", "/command", "win", HttpMethod.Post, "{\"client_request_id\":1}", "application/json");
            await AssertErrorAsync(client, "not_supported", "/job", "win");
            await AssertErrorAsync(client, "not_supported", "/job/" + marker, "win");
            await AssertErrorAsync(client, "not_found", "/requests?client_request_id=" + marker, "win");
            await AssertErrorAsync(client, "invalid_request", "/requests", "win");
            await AssertErrorAsync(client, "invalid_request", "/requests?client_request_id=a&client_request_id=b", "win");
            allowSource = false;
            await AssertErrorAsync(client, "forbidden", "/health", "win");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    var lines = File.ReadAllLines(Directory.GetFiles(logs, "*.jsonl").Single());
    Check(lines.Length == 23, "unexpected number of access log entries");
    foreach (var line in lines)
    {
        Check(!line.Contains(marker, StringComparison.Ordinal), "request data leaked into a log");
        using var entry = JsonDocument.Parse(line);
        var audit = entry.RootElement;
        Check(audit.GetProperty("timestamp").GetString()!.EndsWith('Z'), "log timestamp is not UTC");
        Check(audit.EnumerateObject().Count() == 5, "unexpected log fields");
    }
    Console.WriteLine("PASS HTTP: /health, reserved routes, source, Host, Origin, media type and JSON Lines");
}

static void VerifyLogRetention(string directory)
{
    var today = DateTime.Today;
    string DailyName(string folder, DateTime date, string sequence = "") =>
        Path.Combine(folder, $"wincon-{date:yyyyMMdd}{sequence}.jsonl");

    var rotating = Directory.CreateDirectory(Path.Combine(directory, "LogRotation")).FullName;
    var full = DailyName(rotating, today);
    const long rotationThreshold = 10 * 1024 * 1024;
    using (var file = File.Create(full))
        file.SetLength(rotationThreshold);
    using (var logger = RequestLog.Open(rotating))
        RequestLog.Write(logger, "/health", true, 0);
    Check(new FileInfo(full).Length == rotationThreshold, "the full log was appended to");
    Check(File.Exists(DailyName(rotating, today, "_001")), "the full log was not rotated");

    var age = Directory.CreateDirectory(Path.Combine(directory, "LogAge")).FullName;
    var expired = DailyName(age, today.AddDays(-15));
    var retained = DailyName(age, today.AddDays(-13));
    File.WriteAllText(expired, "{}");
    File.WriteAllText(retained, "{}");
    using (var logger = RequestLog.Open(age))
        RequestLog.Write(logger, "/health", true, 0);
    Check(!File.Exists(expired) && File.Exists(retained), "14-day retention was not applied");

    var count = Directory.CreateDirectory(Path.Combine(directory, "LogCount")).FullName;
    for (var index = 0; index < 31; index++)
        File.WriteAllText(DailyName(count, today, $"_{index + 1:000}"), "{}");
    using (var logger = RequestLog.Open(count))
        RequestLog.Write(logger, "/health", true, 0);
    Check(Directory.GetFiles(count, "wincon-*.jsonl").Length == 30, "30-file limit was not applied");
    Check(!File.Exists(DailyName(count, today, "_001")) && File.Exists(DailyName(count, today, "_031")),
        "log count retention did not preserve the newest files");
    Console.WriteLine("PASS log rotation and retention: 10 MiB, 14 days and 30 files");
}

static async Task VerifyDesktopContractsAsync(WinConSettings settings, string directory)
{
    var screen = new DisplayMonitor(0, -1920, 240, 1920, 1080, true, 144, "monitor-a");
    var layout = new DisplayLayout([screen]);
    Check(layout.ToDesktop(0, 960, 540, layout.Fingerprint, 10, 1) == new System.Drawing.Point(-1900, 242),
        "The mixed-scale and negative-coordinate conversion was wrong.");
    Check(layout.Fingerprint != new DisplayLayout([screen with { DevicePath = "monitor-b" }]).Fingerprint,
        "A replacement monitor did not change the fingerprint.");
    Check(layout.Fingerprint != new DisplayLayout([screen with { Dpi = 96 }]).Fingerprint,
        "A DPI change did not change the fingerprint.");

    var state = "locked";
    using var log = RequestLog.Open(Path.Combine(directory, "DesktopLogs"));
    var history = new MutationHistory(settings.RequestCountLimit, TimeSpan.FromMinutes(10), TimeProvider.System);
    await using var desktop = new DesktopEndpoints(settings, history, () => state, () => layout);
    var binding = new ListenerBinding(IPAddress.Loopback, "win.test.ts.net", "desktop-test");
    await using var app = WinConHttp.Build(binding, 0, Stopwatch.GetTimestamp(), log,
        IPAddress.Loopback.Equals, 4096, desktopEndpoints: desktop, history: history);
    await app.StartAsync();
    try
    {
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        await AssertErrorAsync(client, "locked", "/screen", "win");
        await AssertErrorAsync(client, "locked", "/ui", "win", HttpMethod.Post, "{\"title\":\"fixture\"}", "application/json");
        state = "disconnected";
        await AssertErrorAsync(client, "locked", "/input", "win", HttpMethod.Post, "{\"op\":\"text\",\"text\":\"fixture\"}", "application/json");
        state = "ready";
        using var monitors = await SendAsync(client, "/screen/monitors", "win");
        var data = monitors.RootElement.GetProperty("data");
        Check(data.GetProperty("layout_fingerprint").GetString() == layout.Fingerprint, "The monitor response fingerprint differed.");
        Check(data.GetProperty("monitors")[0].GetProperty("dpi").GetInt32() == 144, "The monitor response did not include DPI.");
        await AssertErrorAsync(client, "invalid_request", "/screen?monitor=1", "win");
        await AssertErrorAsync(client, "invalid_request", "/ui", "win", HttpMethod.Post, "{\"pid\":5,\"title\":\"both\"}", "application/json");
        await AssertErrorAsync(client, "invalid_request", "/input", "win", HttpMethod.Post,
            "{\"op\":\"tap\",\"monitor\":0,\"width\":1920,\"height\":1080,\"x\":4,\"y\":5,\"layout_fingerprint\":\"wrong\",\"client_request_id\":\"input-probe\"}",
            "application/json");
        using var input = await SendAsync(client, "/requests?client_request_id=input-probe", "win");
        var inputRecord = input.RootElement.GetProperty("data");
        Check(inputRecord.GetProperty("endpoint").GetString() == "/input" &&
            inputRecord.GetProperty("state").GetString() == "failed" &&
            inputRecord.GetProperty("error_code").GetString() == "invalid_request", "The rejected input was not recorded.");
        await AssertErrorAsync(client, "not_supported", "/app", "win", HttpMethod.Post, "{\"path\":\"fixture\"}", "application/json");
    }
    finally
    {
        await app.StopAsync();
    }
    Console.WriteLine("PASS isolated desktop contracts: lock/disconnect, monitor geometry, fingerprint, reserved app");
}

static async Task<JsonDocument> SendAsync(HttpClient client, string path, string host, HttpMethod? method = null,
    string? body = null, string? contentType = null, string? origin = null)
{
    using var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
    request.Headers.Host = host;
    if (origin is not null)
        request.Headers.Add("Origin", origin);
    if (body is not null)
        request.Content = new StringContent(body, Encoding.UTF8, contentType);
    using var response = await client.SendAsync(request);
    Check(!response.Headers.Contains("Access-Control-Allow-Origin"), "CORS was enabled");
    return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
}

static async Task AssertErrorAsync(HttpClient client, string code, string path, string host, HttpMethod? method = null,
    string? body = null, string? contentType = null, string? origin = null)
{
    using var reply = await SendAsync(client, path, host, method, body, contentType, origin);
    var payload = reply.RootElement;
    Check(!payload.GetProperty("ok").GetBoolean(), "expecting a failure response");
    var error = payload.GetProperty("error");
    Check(error.GetProperty("code").GetString() == code, $"expected error code {code}, got {error}");
    Check(!error.GetProperty("retryable").GetBoolean(), "invalid failure retry hint");
    Check(!payload.TryGetProperty("data", out _), "error contained unexpected data");
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

internal sealed class TestListener(Action close) : IAsyncDisposable
{
    public ValueTask DisposeAsync()
    {
        close();
        return ValueTask.CompletedTask;
    }
}
