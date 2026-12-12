using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WinCon;

if (args.Length != 1)
{
    Console.Error.WriteLine("Supply the WinCon Windows directory.");
    return 1;
}

var installation = Path.GetFullPath(args[0]);
var work = Path.Combine(installation, "Work", "Tests", $"SessionLock-{Guid.NewGuid():N}");
var config = Directory.CreateDirectory(Path.Combine(work, "Config")).FullName;
File.Copy(Path.Combine(installation, "Config", "WinCon.example.json"), Path.Combine(config, "WinCon.example.json"));
var settings = WinConSettings.Load(work);
var history = new MutationHistory(settings.RequestCountLimit, TimeSpan.FromSeconds(settings.RequestRetentionSeconds), TimeProvider.System);
await using var desktop = new DesktopEndpoints(settings, history, WindowsSession.GetState,
    () => throw new InvalidOperationException("The lock check must stop before accessing the desktop."));

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
builder.Configuration.Sources.Clear();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
await using var app = builder.Build();
app.MapGet("/health", () => ApiReply.Success(new { SessionState = WindowsSession.GetState() }));
desktop.Map(app);
await app.StartAsync();
using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
try
{
    Require(await ReadStateAsync() == "ready", "Expected ready before locking Windows.");
    Console.WriteLine("PASS initial ready. Waiting for the user to lock Windows.");
    await WaitForAsync("locked");
    await CheckLockedAsync(await client.GetAsync("/screen?monitor=0", HttpCompletionOption.ResponseHeadersRead), "/screen");
    await CheckLockedAsync(await client.PostAsJsonAsync("/ui", new { title = "session-lock probe" }), "/ui");
    await CheckLockedAsync(await client.PostAsJsonAsync("/input", new { op = "session-lock-probe" }), "/input");
    Require(await ReadStateAsync() == "locked", "Windows was unlocked before the checks completed.");
    Console.WriteLine("PASS locked health and HTTP 423 on /screen, /ui, and /input. Waiting for unlock.");
    await WaitForAsync("ready");
    Console.WriteLine("PASS ready after unlock.");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally
{
    await app.StopAsync();
}

async Task<string?> ReadStateAsync(CancellationToken cancellationToken = default)
{
    using var reply = await client.GetFromJsonAsync<JsonDocument>("/health", cancellationToken);
    return reply!.RootElement.GetProperty("data").GetProperty("session_state").GetString();
}

async Task WaitForAsync(string expected)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
    try
    {
        while (await ReadStateAsync(timeout.Token) != expected)
            await Task.Delay(250, timeout.Token);
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
    {
        throw new InvalidOperationException($"Timed out waiting for session_state={expected}.");
    }
}

static async Task CheckLockedAsync(HttpResponseMessage reply, string route)
{
    using (reply)
    {
        Require((int)reply.StatusCode == 423, $"{route} returned HTTP {(int)reply.StatusCode} instead of 423.");
        using var body = await reply.Content.ReadFromJsonAsync<JsonDocument>();
        var root = body!.RootElement;
        Require(!root.GetProperty("ok").GetBoolean() && root.GetProperty("error").GetProperty("code").GetString() == "locked",
            $"{route} did not return the locked error.");
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
