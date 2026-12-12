using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using WinCon;

internal static class SystemLifecycleChecks
{
    public static async Task RunAsync(string directory)
    {
        await VerifyAsync(directory, "stop");
        await VerifyAsync(directory, "restart");
        await VerifyAsync(directory, "restart_force");
        Console.WriteLine("PASS isolated lifecycle: graceful stop, restart ID, forced escalation, launch failure, and stopped intake");
    }

    private static async Task VerifyAsync(string directory, string action)
    {
        using var logger = RequestLog.Open(Path.Combine(directory, "SystemLogs-" + action));
        var history = new MutationHistory(200, TimeSpan.FromMinutes(10), TimeProvider.System);
        var launched = new List<Guid>();
        var failLaunch = true;
        var stopped = NewSignal();
        var entered = NewSignal();
        var release = NewSignal();
        var previous = new RestartResult(Guid.NewGuid(), DateTimeOffset.UtcNow, true);
        var lifecycle = new SystemLifecycle(TimeSpan.FromSeconds(10), history, id =>
        {
            if (failLaunch)
                throw new IOException("Simulated successor startup failure.");
            launched.Add(id);
        }, () =>
        {
            stopped.TrySetResult();
            return Task.CompletedTask;
        }, previous);
        var binding = new ListenerBinding(IPAddress.Loopback, "win.test.ts.net", "system-test");
        await using var server = WinConHttp.Build(binding, 0, Stopwatch.GetTimestamp(), logger, IPAddress.Loopback.Equals,
            4096, lifecycle: lifecycle, history: history);
        server.MapGet("/test-short-call", async (HttpContext context) =>
        {
            context.Response.ContentType = "application/json";
            await context.Response.StartAsync(context.RequestAborted);
            entered.SetResult();
            await release.Task.WaitAsync(context.RequestAborted);
            await context.Response.WriteAsync("{\"ok\":true,\"data\":{\"completed\":true}}", context.RequestAborted);
        });
        await server.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(server.Urls.Single()), Timeout = TimeSpan.FromSeconds(5) };
            client.DefaultRequestHeaders.Host = "win";
            await ReadAsync(await client.PostAsJsonAsync("/system", new { op = "shutdown_pc" }), "invalid_request");
            await ReadAsync(await client.PostAsJsonAsync("/system", new { op = "restart", client_request_id = "system-probe" }), "internal");
            var record = await ReadAsync(await client.GetAsync("/requests?client_request_id=system-probe"));
            Check(record.GetProperty("endpoint").GetString() == "/system" && record.GetProperty("state").GetString() == "failed" &&
                record.GetProperty("error_code").GetString() == "internal", "The lifecycle failure was not visible in request history.");
            var health = await ReadAsync(await client.GetAsync("/health"));
            Check(health.GetProperty("last_restart").GetProperty("restart_id").GetGuid() == previous.RestartId,
                "Health lost the previous restart information.");
            failLaunch = false;

            var active = client.GetAsync("/test-short-call");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var first = await ReadAsync(await client.PostAsJsonAsync("/system", new { op = action }));
            Check(first.GetProperty("accepted").GetBoolean(), "The lifecycle request was not accepted.");
            var isRestart = action != "stop";
            Check(first.TryGetProperty("restart_id", out var restartId) == isRestart, "The restart ID did not match the action.");
            Check(launched.Count == (isRestart ? 1 : 0), "Unexpected number of successor launches.");
            if (isRestart)
                Check(restartId.GetGuid() == launched[0], "The acceptance ID did not match the successor.");

            if (action == "restart_force")
            {
                await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
                await CheckAbortedAsync(active);
                return;
            }

            await ReadAsync(await client.GetAsync("/health"), "busy");
            await ReadAsync(await client.PostAsJsonAsync("/system", new { op = "restart" }), "busy");
            Check(!stopped.Task.IsCompleted, "The service stopped while its short request was pending.");
            if (action == "restart")
            {
                var forced = await ReadAsync(await client.PostAsJsonAsync("/system", new { op = "restart_force" }));
                Check(forced.GetProperty("restart_id").GetGuid() == launched.Single(), "Force escalation created another restart.");
                await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
                await CheckAbortedAsync(active);
            }
            else
            {
                release.SetResult();
                var outcome = await ReadAsync(await active);
                Check(outcome.GetProperty("completed").GetBoolean(), "Graceful stop did not drain the short request.");
                await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        finally
        {
            release.TrySetResult();
            await server.StopAsync();
        }
    }

    private static async Task CheckAbortedAsync(Task<HttpResponseMessage> request)
    {
        try
        {
            using var result = await request.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (HttpRequestException)
        {
            return;
        }
        throw new InvalidOperationException("The active request was not aborted.");
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, string? error = null)
    {
        using (response)
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var root = document.RootElement;
            if (error is null)
            {
                Check(response.IsSuccessStatusCode && root.GetProperty("ok").GetBoolean(), root.ToString());
                return root.GetProperty("data").Clone();
            }
            Check(!response.IsSuccessStatusCode && root.GetProperty("error").GetProperty("code").GetString() == error,
                $"Expected {error}: {root}");
            return default;
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Check(bool success, string message)
    {
        if (!success)
            throw new InvalidOperationException(message);
    }
}
