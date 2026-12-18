namespace WinCon;

internal sealed record AppCloseOutcome(bool Accepted, bool? Exited);
internal sealed record AppFocusOutcome(bool Focused);
internal sealed record LegacyAppOutcome(int? ProcessId, bool Reused, string? ClientRequestId);

// Response model for stage 6 launch and focus results.
// Unknown observations stay null. A handler accepting a request is not proof of display.
internal sealed record AppOutcome(string Action, bool Accepted, bool? LaunchConfirmed, bool? Focused,
    bool? Reused, int? ProcessId, string? StartedAt, string? WindowId, string? ClientRequestId)
{
    public static AppOutcome AcceptedLaunch(string? id, bool confirmed, bool? reused,
        AppInfo? identified = null, string? windowId = null)
    {
        // A process can be identified even when a particular window cannot.
        if (string.IsNullOrWhiteSpace(windowId) ||
            identified?.Windows.Count(w => w.WindowId == windowId) != 1)
            windowId = null;
        return new("launch", true, confirmed, null, reused, identified?.ProcessId, identified?.StartedAt,
            windowId, id);
    }

    public static AppOutcome ConfirmedFocus(string? id, AppInfo app, AppWindow window)
    {
        if (!app.Windows.Contains(window)) throw AppFailure.Missing();
        if (!window.IsForeground || window.IsMinimized) throw FocusRefused();
        return new("focus", true, null, true, true, app.ProcessId, app.StartedAt, window.WindowId, id);
    }

    public static AppFailure FocusRefused() =>
        new("forbidden", "Foreground activation was refused.", new AppFocusOutcome(false));

    public static LegacyAppOutcome Legacy(int? processId, string? id) =>
        new(processId, processId == null, id);
}

// A read-only decision on an already observed snapshot; the caller focuses or launches.
// The application identity is distinct from the display name. Order is global across processes.
internal sealed record AppObservation(string? Identity, AppInfo Process);
internal static class ExistingApp
{
    public static (AppInfo App, AppWindow Window)? Select(IReadOnlyList<AppObservation> matches,
        IReadOnlyList<string> topToBottom, bool lookupComplete, TimeSpan? pendingAge, V2Settings settings)
    {
        if (!lookupComplete)
            throw new AppFailure("busy", "Application lookup in progress.");
        if (matches.Count == 0)
        {
            if (pendingAge < TimeSpan.FromSeconds(settings.AppWaitTimeoutSeconds))
                throw new AppFailure("busy", "Previous activation is unconfirmed.");
            return null;
        }
        if (matches.Select(m => m.Identity).Distinct(StringComparer.Ordinal).Skip(1).Any())
            throw new AppFailure("invalid_request", "Multiple applications match.",
                new { Candidates = matches.Select(m => m.Process).ToArray() });
        if (matches.Any(m => string.IsNullOrWhiteSpace(m.Identity) || m.Process.StartedAt == null))
            throw AppFailure.Denied();

        var windows = matches.SelectMany(m => m.Process.Windows.Select(w => (App: m.Process, Window: w))).ToArray();
        var candidates = windows.Where(p => p.Window is
            { IsVisible: true, IsToolWindow: false, IsCloaked: false, OnCurrentDesktop: true }).ToArray();
        if (candidates.Length == 0)
        {
            if (windows.Length != 0 && windows.All(p => p.Window.OnCurrentDesktop == false))
                throw AppFailure.Denied();
            // Hidden helper windows can stay on this desktop after the main
            // window moves. Keep them in status results, not the desktop decision.
            if (windows.Any(p => p.Window is { OnCurrentDesktop: false, IsShown: true,
                    IsToolWindow: false, Bounds: { Width: > 0, Height: > 0 } }) &&
                !windows.Any(p => p.Window is { OnCurrentDesktop: not false, IsShown: true,
                    IsToolWindow: false, Bounds: null or { Width: > 0, Height: > 0 } }))
                throw AppFailure.Denied();
            if (windows.Any(p => p.Window.OnCurrentDesktop == null || p.Window.IsCloaked == null))
                throw new AppFailure("internal", "Window state unavailable.");
            throw AppFailure.Missing();
        }
        foreach (var candidate in candidates)
            if (candidate.Window.IsForeground) return candidate;
        if (candidates.Length == 1) return candidates[0];
        var byId = candidates.ToDictionary(p => p.Window.WindowId, StringComparer.Ordinal);
        foreach (var id in topToBottom)
            if (byId.TryGetValue(id, out var selected)) return selected;
        throw new AppFailure("internal", "Window order unavailable.");
    }
}
