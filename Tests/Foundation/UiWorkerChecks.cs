using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WinCon;

internal static class UiWorkerChecks
{
    public const string FixtureVariable = "MUSECONTROL_WINCON_TEST_UI_WORKER";

    public static async Task RunAsync(string installation, string directory)
    {
        await VerifyTimeoutRecoveryAsync(installation, directory);
        await VerifyParentExitAsync();
        Console.WriteLine("PASS UI worker: timeout, exclusive gate recovery, and exit after the parent is forcibly stopped");
    }

    public static async Task<int> RunFixtureAsync(string eventName)
    {
        using var fixture = EventWaitHandle.OpenExisting(eventName);
        var stall = fixture.WaitOne(0);
        string? line;
        while ((line = await Console.In.ReadLineAsync()) is not null)
        {
            if (stall)
            {
                Console.WriteLine("{\"count\":3}");
                Console.Out.Flush();
                fixture.Reset();
                await Task.Delay(Timeout.InfiniteTimeSpan);
            }
            Console.WriteLine("{\"data\":{\"fixture\":true}}");
            Console.Out.Flush();
        }
        return 0;
    }

    private static async Task VerifyTimeoutRecoveryAsync(string installation, string directory)
    {
        var staging = Path.Combine(directory, "UiWorkerFixture");
        var configuration = Directory.CreateDirectory(Path.Combine(staging, "Config")).FullName;
        var template = File.ReadAllText(Path.Combine(installation, "Config", "WinCon.example.json"));
        File.WriteAllText(Path.Combine(configuration, "WinCon.example.json"),
            template.Replace("\"ui_timeout_seconds\": 10", "\"ui_timeout_seconds\": 3", StringComparison.Ordinal));
        var settings = WinConSettings.Load(staging);
        var eventName = $@"Local\MuseControl.WinCon.Tests.UiStall.{Guid.NewGuid():N}";
        using var fixture = new EventWaitHandle(true, EventResetMode.ManualReset, eventName);
        var former = Environment.GetEnvironmentVariable(FixtureVariable);
        Environment.SetEnvironmentVariable(FixtureVariable, eventName);
        try
        {
            using var logger = RequestLog.Open(Path.Combine(staging, "Logs"));
            var layout = new DisplayLayout([new DisplayMonitor(0, 0, 0, 800, 600, true, 96, "fixture-display")]);
            var history = new MutationHistory(200, TimeSpan.FromMinutes(10), TimeProvider.System);
            await using var desktop = new DesktopEndpoints(settings, history, () => "ready", () => layout);
            var binding = new ListenerBinding(IPAddress.Loopback, "win.test.ts.net", "worker-timeout");
            await using var server = WinConHttp.Build(binding, 0, Stopwatch.GetTimestamp(), logger,
                IPAddress.Loopback.Equals, 4096, desktopEndpoints: desktop);
            await server.StartAsync();
            try
            {
                using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()), Timeout = TimeSpan.FromSeconds(12) };
                client.DefaultRequestHeaders.Host = "win";
                var stalled = client.PostAsJsonAsync("/ui", new { title = "worker fixture" });
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                while (fixture.WaitOne(0))
                    await Task.Delay(20, deadline.Token);
                using var busy = await ReadAsync(await client.GetAsync("/screen/monitors"));
                Check(busy.RootElement.GetProperty("error").GetProperty("code").GetString() == "busy",
                    "Another display operation entered while the worker was stuck.");
                using var timeout = await ReadAsync(await stalled);
                var reply = timeout.RootElement;
                Check(reply.GetProperty("error").GetProperty("code").GetString() == "timeout" &&
                    reply.GetProperty("data").GetProperty("truncated").GetBoolean() &&
                    reply.GetProperty("data").GetProperty("count").GetInt32() == 3,
                    "A stalled worker did not report timeout and partial progress.");
                using var recovered = await ReadAsync(await client.PostAsJsonAsync("/ui", new { title = "worker fixture" }));
                Check(recovered.RootElement.GetProperty("data").GetProperty("fixture").GetBoolean(),
                    "The restarted UI worker did not serve a new query.");
            }
            finally
            {
                await server.StopAsync();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(FixtureVariable, former);
        }
    }

    private static async Task VerifyParentExitAsync()
    {
        using var parent = Launch("--worker-parent-fixture");
        using var worker = Launch("--ui-worker", parent.Id.ToString(CultureInfo.InvariantCulture),
            parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        try
        {
            await worker.StandardInput.WriteLineAsync("{\"pid\":2147483647,\"timeout_seconds\":3}");
            await worker.StandardInput.FlushAsync();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var health = await worker.StandardOutput.ReadLineAsync(deadline.Token);
            Check(health?.Contains("\"not_found\"", StringComparison.Ordinal) == true,
                "The worker failed to answer before its parent was stopped.");
            parent.Kill();
            await parent.WaitForExitAsync(deadline.Token);
            await worker.WaitForExitAsync(deadline.Token);
            Check(worker.ExitCode == 0, "The UI worker did not self-exit after its parent ended.");
        }
        finally
        {
            if (!parent.HasExited)
                parent.Kill();
            if (!worker.HasExited)
                worker.Kill();
        }
    }

    private static Process Launch(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        if (string.Equals(Path.GetFileName(Environment.ProcessPath), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(UiWorkerChecks).Assembly.Location);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start the worker fixture.");
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response)
    {
        using (response)
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static void Check(bool success, string message)
    {
        if (!success)
            throw new InvalidOperationException(message);
    }
}
