using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using static WinCon.WindowApi;

namespace WinCon;

internal sealed partial class AppOperations(V2Settings settings, MutationHistory history, int[]? fixtures,
    SemaphoreSlim screen, SemaphoreSlim? stage6Slots, string? defaultCwd = null) : IDisposable
{
    private readonly WindowCatalog catalog = new(fixtures);
    public void Dispose() => catalog.Dispose();

    public async Task HandleAsync(HttpContext context)
    {
        AppRequest r;
        try { r = await AppRequest.ReadAsync(context, settings.AppWaitTimeoutSeconds * 1000, stage6Slots != null); }
        catch (AppFailure e) { await e.Reply(context).ExecuteAsync(context); return; }
        catch (JsonException) { await AppFailure.Invalid().Reply(context).ExecuteAsync(context); return; }
        bool counted = stage6Slots != null && r.Op != "force_close";
        if (counted && !stage6Slots!.Wait(0))
        {
            await ApiReply.Failure(context, "busy", "Concurrent request limit reached.").ExecuteAsync(context);
            return;
        }
        try
        {
            var reply = await DispatchAsync(context, r);
            await reply.ExecuteAsync(context);
        }
        finally { if (counted) stage6Slots!.Release(); }
    }

    private async Task<IResult> DispatchAsync(HttpContext context, AppRequest r)
    {
        async Task<IResult> Execute()
        {
            try
            {
                if (AppRequest.IsLaunchOrForce(r.Op))
                {
                    if (r.Elevate) return ApiReply.Unsupported(context, "Elevation is not supported.");
                    if (r.Op == "launch_or_focus") RequireDesktop();
                    return await LaunchOrForceAsync(r, context.RequestAborted);
                }
                return await Run(r, context.RequestAborted);
            }
            catch (AppFailure e) { return e.Reply(context); }
            catch (UnauthorizedAccessException) { return AppFailure.Denied().Reply(context); }
            catch (Exception) when (!context.RequestAborted.IsCancellationRequested)
            {
                return ApiReply.Failure(context, "internal", "Could not complete app operation.");
            }
        }
        // Resolve the target inside the operation so a retry after the window closes can find its record.
        return r.Mutates ? await history.ExecuteAsync(context, "/app", r.ClientRequestId, Execute, r.Fingerprint)
                         : await Execute();
    }

    private static void RequireDesktop()
    {
        if (WindowsSession.GetState() != "ready") throw new AppFailure("locked", "Desktop is unavailable.");
    }

    private static bool Matches(AppRequest r, AppWindow w) =>
        (r.WindowId == null || w.WindowId == r.WindowId) &&
        (r.Title == null || w.Title.Contains(r.Title, StringComparison.OrdinalIgnoreCase));

    private async Task<IResult> Run(AppRequest r, CancellationToken cancel)
    {
        var clock = Stopwatch.StartNew();
        if (r.Mutates) RequireDesktop();
        var apps = catalog.Snapshot(r.ProcessId, r.ProcessName, processOnly: r.Op == "wait_exit");
        if (r.Title != null || r.WindowId != null)
        {
            apps.RemoveAll(app => !app.Windows.Any(w => Matches(r, w)));
            if (r.Title != null)
                foreach (var item in apps) item.Windows.RemoveAll(w => !Matches(r, w));
        }
        if (r.Op == "list")
            return ApiReply.Success(new { Apps = apps.Where(a => a.Windows.Count > 0).ToArray() });
        if (apps.Count == 0) throw AppFailure.Missing();
        if (apps.Count > 1)
            throw new AppFailure("invalid_request", "Multiple processes match.", new { Candidates = apps });
        var app = apps[0];
        if (r.StartedAt != null && app.StartedAt == null) throw AppFailure.Denied();
        if (r.StartedAt != null && app.StartedAt != r.StartedAt) throw AppFailure.Missing();
        if (r.Op == "status") return ApiReply.Success(app);
        if (r.Wait) return await WaitForTarget(r, app, clock, cancel);
        if (r.Op == "close" && app.IsProtected != false) throw AppFailure.Denied();
        if (!screen.Wait(0)) throw new AppFailure("busy", "Another desktop operation is active.");
        try
        {
            var candidates = app.Windows.Where(w => Matches(r, w) && (r.WindowId != null || w.IsVisible)).ToArray();
            if (candidates.Length > 1)
                throw new AppFailure("invalid_request", "Several windows match.", new { Candidates = candidates });
            if (candidates.Length == 0)
            {
                var tools = app.Windows.Where(w => w.IsToolWindow && Matches(r, w)).ToArray();
                if (tools.Length > 0)
                    throw new AppFailure("not_found", "Specify a tool window by window_id.", new { Candidates = tools });
                if (r.Op == "close" && app.Windows.Count == 0)
                    throw new AppFailure("not_supported", "No window can receive a normal close request.");
                throw AppFailure.Missing();
            }
            return await Change(r, app, candidates[0], cancel);
        }
        finally { screen.Release(); }
    }

    private async Task<IResult> WaitForTarget(AppRequest r, AppInfo initial, Stopwatch clock, CancellationToken cancel)
    {
        using var process = WindowCatalog.Watch(initial);
        var snapshot = initial;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            if (WindowCatalog.Exited(process))
            {
                if (r.Op == "wait_ready") throw AppFailure.Missing();
                return ApiReply.Success(new { Exited = true, ElapsedMs = clock.ElapsedMilliseconds });
            }
            if (r.Op == "wait_ready" && snapshot?.StartedAt == initial.StartedAt)
            {
                var windows = snapshot!.Windows.Where(w => w.IsVisible && Matches(r, w)).ToArray();
                if (windows.Length != 0)
                {
                    if (WindowCatalog.Exited(process)) throw AppFailure.Missing();
                    return ApiReply.Success(new { Windows = windows, ElapsedMs = clock.ElapsedMilliseconds });
                }
            }
            long remaining = r.TimeoutMs - clock.ElapsedMilliseconds;
            if (remaining <= 0 && r.Op == "wait_ready" && snapshot == null)
                throw new AppFailure("internal", "Could not confirm process identity.");
            if (remaining <= 0)
                throw new AppFailure("timeout", "The wait operation timed out.", new { ElapsedMs = clock.ElapsedMilliseconds });
            await Task.Delay((int)Math.Min(remaining, 100), cancel);
            if (r.Op == "wait_ready")
            {
                try { snapshot = catalog.Poll(initial.ProcessId); }
                catch (AppFailure e) when (e.Code == "internal") { snapshot = null; }
                if (snapshot is { StartedAt: null }) throw AppFailure.Denied();
            }
        }
    }

    private static bool IntersectsMonitor(Bounds b)
    {
        bool found = false;
        if (!EnumDisplayMonitors(0, 0, (nint monitor, nint dc, ref Rect area, nint data) =>
        {
            if (b.X < area.Right && (long)b.X + b.Width > area.Left &&
                b.Y < area.Bottom && (long)b.Y + b.Height > area.Top) found = true;
            return true;
        }, 0)) throw new AppFailure("internal", "Monitor layout unavailable.");
        return found;
    }

    private static void CheckNative(bool ok)
    {
        if (ok) return;
        throw Marshal.GetLastWin32Error() switch
        {
            5 => AppFailure.Denied(),
            1400 => AppFailure.Missing(),
            _ => new AppFailure("internal", "Window operation failed.")
        };
    }

    private async Task<IResult> Change(AppRequest r, AppInfo app, AppWindow target, CancellationToken cancel)
    {
        if (target.OnCurrentDesktop != true) throw AppFailure.Denied();
        if (!target.IsVisible && !(target.IsToolWindow && IsWindowVisible(target.Handle) && target.IsCloaked == false))
            throw AppFailure.Missing();
        var hwnd = target.Handle;
        var b = target.Bounds;
        if (r.Op is "move_window" or "resize_window")
        {
            if (b == null || target.IsMinimized || target.IsMaximized) throw AppFailure.Invalid();
            b = new(r.X ?? b.X, r.Y ?? b.Y, r.Width ?? b.Width, r.Height ?? b.Height);
            if ((long)b.X + b.Width > int.MaxValue || (long)b.Y + b.Height > int.MaxValue || !IntersectsMonitor(b))
                throw AppFailure.Invalid();
        }
        using var process = WindowCatalog.Watch(app);
        RequireDesktop();
        catalog.Validate(app, target, r.Op == "close");
        if (WindowCatalog.Exited(process)) throw AppFailure.Missing();
        switch (r.Op)
        {
            case "close":
                // Only WM_CLOSE to one identified window. Never dismiss prompts or escalate.
                CheckNative(PostMessageW(hwnd, 0x10, 0, 0));
                return ApiReply.Success(new AppCloseOutcome(true, WindowCatalog.Exited(process)));
            case "focus":
                if (target.IsMinimized) CheckNative(ShowWindowAsync(hwnd, 9));
                FocusWindow(hwnd);
                break;
            case "minimize": case "maximize": case "restore":
                CheckNative(ShowWindowAsync(hwnd, r.Op switch { "minimize" => 6, "maximize" => 3, _ => 9 }));
                break;
            case "move_window": case "resize_window":
                // ASYNCWINDOWPOS | NOACTIVATE | NOZORDER | (NOSIZE or NOMOVE).
                CheckNative(SetWindowPos(hwnd, 0, b!.X, b.Y, b.Width, b.Height,
                    0x4014u | (r.Op == "move_window" ? 1u : 2u)));
                break;
            default: throw AppFailure.Invalid();
        }

        var time = Stopwatch.StartNew();
        Bounds? previous = null;
        while (true)
        {
            await Task.Delay(25, cancel);
            catalog.Validate(app, target, false);
            bool minimized = IsIconic(hwnd), maximized = IsZoomed(hwnd);
            if (r.Op == "focus")
            {
                if (GetForegroundWindow() == hwnd && !minimized) return ApiReply.Success(new AppFocusOutcome(true));
                if (time.ElapsedMilliseconds >= 750)
                    throw AppOutcome.FocusRefused();
                continue;
            }
            if (!GetWindowRect(hwnd, out var rect)) throw AppFailure.Missing();
            var actual = new Bounds(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
            var completed = r.Op switch
            {
                "minimize" => minimized,
                "maximize" => maximized,
                "restore" => !minimized && !maximized,
                "move_window" => actual.X == b!.X && actual.Y == b.Y,
                // A minimum size imposed by the OS or app can round a small request up.
                "resize_window" => (actual.Width == b!.Width && actual.Height == b.Height) ||
                    (actual == previous && time.ElapsedMilliseconds >= 100 && IsMinimumSize(hwnd, target.Bounds!, b, actual)),
                _ => false
            };
            previous = actual;
            if (completed)
                return ApiReply.Success(new { Bounds = actual, IsMinimized = minimized, IsMaximized = maximized });
            if (time.ElapsedMilliseconds >= 1000) throw new AppFailure("timeout", "Window state did not settle.");
        }
    }

    // A background host has no foreground rights of its own. Briefly sharing
    // the foreground and target input queues lets the activation through;
    // the caller still verifies the window actually became foreground.
    private static void FocusWindow(nint hwnd)
    {
        nint foreground = GetForegroundWindow();
        if (foreground == hwnd) return;
        uint current = GetCurrentThreadId();
        uint foregroundThread = foreground == 0 ? 0 : GetWindowThreadProcessId(foreground, out _);
        uint targetThread = GetWindowThreadProcessId(hwnd, out _);
        bool attachedForeground = foregroundThread != 0 && foregroundThread != current &&
            AttachThreadInput(current, foregroundThread, true);
        bool attachedTarget = targetThread != 0 && targetThread != current &&
            targetThread != foregroundThread && AttachThreadInput(current, targetThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(current, targetThread, false);
            if (attachedForeground) AttachThreadInput(current, foregroundThread, false);
        }
    }

    private static bool IsMinimumSize(nint hwnd, Bounds before, Bounds requested, Bounds actual)
    {
        uint dpi = GetDpiForWindow(hwnd);
        if (dpi == 0) return false;
        if (!MatchesMinimum(before.Width, requested.Width, actual.Width, GetSystemMetricsForDpi(34, dpi)) ||
            !MatchesMinimum(before.Height, requested.Height, actual.Height, GetSystemMetricsForDpi(35, dpi))) return false;
        if (actual.Width != before.Width || actual.Height != before.Height) return true;
        // Already at the system minimum: a matching rectangle alone cannot prove
        // that the window responds. WM_NULL, SMTO_BLOCK | ABORTIFHUNG | ERRORONEXIT.
        return SendMessageTimeoutW(hwnd, 0, 0, 0, 0x23, 15, out _) != 0;
    }

    // A window's effective minimum can exceed SM_CXMINTRACK / SM_CYMINTRACK on a
    // different display. Only accept that extra rounding on an axis that actually shrank.
    internal static bool MatchesMinimum(int before, int requested, int actual, int minimum) =>
        actual == Math.Max(requested, minimum) ||
        (requested < minimum && actual > minimum && actual < before);
}
