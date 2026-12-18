using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using static WinCon.WindowApi;

namespace WinCon;

// One-shot checks. No listener, focus, input or app activation.
internal static class AppChecks
{
    // Only invented observations. No success result from this check is served over HTTP.
    public static void Replies(V2Settings settings)
    {
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        void Shape<T>(T value, string expected)
        {
            if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(value, json),
                    JsonSerializer.Deserialize<JsonElement>(expected)))
                throw new InvalidDataException($"Unexpected {typeof(T).Name} response.");
        }

        Shape(AppOutcome.Legacy(null, "fixture"), """{"process_id":null,"reused":true,"client_request_id":"fixture"}""");
        Shape(AppOutcome.Legacy(1, null), """{"process_id":1,"reused":false,"client_request_id":null}""");
        Shape(new AppCloseOutcome(true, null), """{"accepted":true,"exited":null}""");
        Shape(new AppFocusOutcome(true), """{"focused":true}""");
        Shape(AppOutcome.FocusRefused().Details, """{"focused":false}""");
        Shape(AppOutcome.AcceptedLaunch(null, false, null), """
            {"action":"launch","accepted":true,"launch_confirmed":false,"focused":null,"reused":null,
             "process_id":null,"started_at":null,"window_id":null,"client_request_id":null}
            """);

        AppWindow top = new("top", "", new Bounds(0, 0, 320, 200), IsMinimized: false, IsMaximized: false,
            IsForeground: false, IsVisible: true, VisibilityUnknownReason: null, IsCloaked: false,
            IsToolWindow: false, OnCurrentDesktop: true, Handle: 0, Owner: 0) { IsShown = true };
        var unknown = top with { Bounds = null, IsVisible = false, VisibilityUnknownReason = "bounds_unavailable" };
        var visibleJson = JsonSerializer.SerializeToElement(top, json);
        var unknownJson = JsonSerializer.SerializeToElement(unknown, json);
        if (!visibleJson.GetProperty("is_visible").GetBoolean() ||
            visibleJson.GetProperty("visibility_unknown_reason").ValueKind != JsonValueKind.Null ||
            unknownJson.GetProperty("is_visible").GetBoolean() ||
            unknownJson.GetProperty("visibility_unknown_reason").GetString() != "bounds_unavailable")
            throw new InvalidDataException("Unexpected window visibility fields.");
        var front = top with { WindowId = "front", IsForeground = true };
        AppInfo sample = new(1, "fixture", "2026-01-01T00:00:00.0000000Z", false, [top, front]);
        var away = top with { WindowId = "away", OnCurrentDesktop = false, IsCloaked = true, IsVisible = false };
        var hidden = top with { WindowId = "helper", IsShown = false, IsVisible = false };
        var zero = top with { Bounds = new Bounds(0, 0, 0, 0), IsVisible = false };
        var tool = top with { IsToolWindow = true, IsVisible = false };
        var cloaked = top with { IsCloaked = true, IsVisible = false };
        void ExpectFailure(string code, params AppWindow[] windows)
        {
            var observed = sample with { Windows = [.. windows] };
            try { ExistingApp.Select([new("fixture", observed)], [], true, null, settings); }
            catch (AppFailure e) when (e.Code == code) { return; }
            throw new InvalidDataException($"Expected {code} for existing app.");
        }
        ExpectFailure("forbidden", away);
        ExpectFailure("forbidden", hidden, away, tool, zero);
        ExpectFailure("not_found", hidden, tool, zero);
        ExpectFailure("not_found", cloaked, hidden);
        ExpectFailure("not_found", away, cloaked);
        ExpectFailure("not_found", away, unknown);
        ExpectFailure("internal", away, top with { IsVisible = false, OnCurrentDesktop = null });
        ExpectFailure("not_found");
        if (ExistingApp.Select([new("fixture", sample with { Windows = [away, hidden, top] })],
                [], true, null, settings)?.Window != top)
            throw new InvalidDataException("A visible current window must take priority.");
        var match = ExistingApp.Select([new("fixture", sample)], ["top", "front"], true, null, settings)
            ?? throw new InvalidDataException("No synthetic foreground candidate.");
        Shape(AppOutcome.ConfirmedFocus("fixture", match.App, match.Window), """
            {"action":"focus","accepted":true,"launch_confirmed":null,"focused":true,"reused":true,
             "process_id":1,"started_at":"2026-01-01T00:00:00.0000000Z","window_id":"front","client_request_id":"fixture"}
            """);
        var ambiguous = sample with { Windows = [top, top] };
        if (AppOutcome.AcceptedLaunch(null, true, false, sample, "top").WindowId != "top" ||
            AppOutcome.AcceptedLaunch(null, true, false, sample, "stale").WindowId != null ||
            AppOutcome.AcceptedLaunch(null, true, null, ambiguous, "top").WindowId != null ||
            AppOutcome.AcceptedLaunch(null, false, null, null, "top").WindowId != null)
            throw new InvalidDataException("Only an identified window may be returned.");
    }

    public static async Task<int> ProtectedFixture(int pid)
    {
        // WindowCatalog restricts both lookups to this specific fixture generation.
        using var catalog = new WindowCatalog([pid]);
        var initial = catalog.Snapshot(pid, null).Single();
        if (initial is not { ProcessName: "WinConStage2Fixture", IsProtected: false, StartedAt: not null }) return 2;
        var settings = new V2Settings { SchemaVersion = 1 };
        using var screen = new SemaphoreSlim(0, 1);
        using var slots = new SemaphoreSlim(settings.MaxConcurrentRequests);
        using var apps = new AppOperations(settings, new MutationHistory(10, TimeSpan.FromMinutes(1), TimeProvider.System),
            [pid], screen, slots);
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        async Task<bool> Check(int status, string code, bool retryable)
        {
            var context = new DefaultHttpContext { RequestServices = services };
            context.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(
                new { op = "close", process_id = pid, started_at = initial.StartedAt }));
            var output = new MemoryStream();
            context.Response.Body = output;
            await apps.HandleAsync(context);
            var failure = JsonSerializer.Deserialize<ApiFailure>(output.ToArray(), JsonSerializerOptions.Web);
            return context.Response.StatusCode == status && failure is { Ok: false, Error: { } error } &&
                   error.Code == code && error.Retryable == retryable;
        }

        // Hold the screen slot throughout. An unprotected target must stop at busy, never reach WM_CLOSE.
        if (!await Check(409, "busy", true)) return 3;
        // Extend only this one-shot process's name set, never the live server. A renamed field fails the test.
        var field = typeof(WindowCatalog).GetField("ProtectedNames", BindingFlags.NonPublic | BindingFlags.Static);
        if (field?.GetValue(null) is not HashSet<string> names ||
            !names.Contains("Tailscale") || !names.Contains("tailscaled") || !names.Contains("tailscale-ipn") ||
            !names.Add("winconstage2fixture")) return 4;
        if (catalog.Snapshot(pid, null).Single().IsProtected != true ||
            !await Check(403, "forbidden", false)) return 5;
        Console.WriteLine($"PASS isolated fixture PID {pid} busy 409 -> protected 403 retryable=false");
        return 0;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle process, ref uint length, StringBuilder id);

    public static int Calculator(int pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        var id = new StringBuilder(256);
        uint length = (uint)id.Capacity;
        if (process.IsInvalid || GetApplicationUserModelId(process, ref length, id) != 0 ||
            id.ToString() != "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App")
            return 2;
        using var catalog = new WindowCatalog(null);
        var app = catalog.Snapshot(pid, null).SingleOrDefault();
        if (app is not { ProcessName: "CalculatorApp", StartedAt: not null, IsProtected: false }) return 3;
        var visible = app.Windows.Where(w => w.IsVisible).ToArray();
        if (visible.Length != 1) return 4;
        var window = visible[0];
        if (GetWindowThreadProcessId(window.Handle, out int owner) == 0 || owner != window.Owner) return 5;
        if (owner != pid)
        {
            using var host = Process.GetProcessById(owner);
            if (host.ProcessName != "ApplicationFrameHost") return 6;
            bool childFound = false;
            EnumChildWindows(window.Handle, (child, _) =>
            {
                if (GetWindowThreadProcessId(child, out int childPid) != 0 && childPid == pid) childFound = true;
                return true;
            }, 0);
            if (!childFound) return 7;
        }
        // The identity is supplied by Windows. The selector does not implement launch_or_focus.
        var chosen = ExistingApp.Select([new(id.ToString(), app)], [window.WindowId], true, null,
            new V2Settings { SchemaVersion = 1 });
        if (chosen?.App.ProcessId != pid || chosen?.Window.Handle != window.Handle) return 8;
        Console.WriteLine($"PASS AUMID={id} app={pid} owner={owner} hosted={owner != pid} selected=true");
        return 0;
    }
}
