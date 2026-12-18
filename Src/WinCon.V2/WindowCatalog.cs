using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;
using static WinCon.WindowApi;

namespace WinCon;

internal sealed record Bounds(int X, int Y, int Width, int Height);

internal sealed record AppWindow(string WindowId, string Title, Bounds? Bounds, bool IsMinimized, bool IsMaximized,
    bool IsForeground, bool IsVisible, string? VisibilityUnknownReason, bool? IsCloaked, bool IsToolWindow, bool? OnCurrentDesktop,
    [property: JsonIgnore] nint Handle, [property: JsonIgnore] int Owner)
{
    // Windows can cloak a shown window when it belongs to another desktop.
    internal bool IsShown { get; init; }
}

internal sealed record AppInfo(int ProcessId, string? ProcessName, string? StartedAt, bool? IsProtected,
    List<AppWindow> Windows);

internal sealed class WindowCatalog : IDisposable
{
    private sealed record Identity(int Pid, string? Started, int Owner, uint Thread, string ClassName);
    private readonly Dictionary<nint, (Identity Identity, string Key)> identities = [];
    private readonly string instance = Guid.NewGuid().ToString("N");
    private long generation;
    private readonly object gate = new();
    private readonly EventProc callback;
    private readonly Thread pump;
    private readonly ManualResetEventSlim ready = new();
    private readonly Dictionary<int, string?>? fixtures;
    private uint pumpId;
    private volatile bool observing;
    private readonly int session = Process.GetCurrentProcess().SessionId;
    // The plan protects only WinCon itself and Tailscale. OS processes are not
    // protected by name or criticality; an unreadable identity stays unknown.
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tailscale", "tailscaled", "tailscale-ipn"
    };

    internal static bool IsProtectedName(string? name) =>
        name != null && ProtectedNames.Contains(name);

    public WindowCatalog(int[]? allowed)
    {
        if (allowed != null)
        {
            fixtures = [];
            foreach (int pid in allowed)
            {
                var info = Inspect(pid);
                if (info?.ProcessName != "WinConStage2Fixture" || info.StartedAt is null)
                    throw new InvalidOperationException("Expected the dedicated stage 2 fixture.");
                fixtures.Add(pid, info.StartedAt);
            }
        }
        callback = (_, _, hwnd, obj, child, _, _) =>
        {
            if (obj == 0 && child == 0 && hwnd != 0)
                lock (gate) identities.Remove(hwnd);
        };
        pump = new Thread(Observe) { IsBackground = true, Name = "Window generation events" };
        pump.Start();
        if (!ready.Wait(TimeSpan.FromSeconds(5)) || !observing)
            throw new InvalidOperationException("Window monitoring unavailable.");
    }

    private void Observe()
    {
        pumpId = GetCurrentThreadId();
        PeekMessageW(out _, 0, 0, 0, 0);
        // EVENT_OBJECT_CREATE through EVENT_OBJECT_DESTROY, out of context.
        var hook = SetWinEventHook(0x8000, 0x8001, 0, callback, 0, 0, 0);
        observing = hook != 0;
        ready.Set();
        if (!observing) return;
        try { while (GetMessageW(out _, 0, 0, 0) > 0) { } }
        finally { observing = false; UnhookWinEvent(hook); }
    }

    public void Dispose()
    {
        PostThreadMessageW(pumpId, 0x12, 0, 0);
        pump.Join(2000);
        ready.Dispose();
    }

    private static string? Start(SafeProcessHandle handle) =>
        GetProcessTimes(handle, out long time, out _, out _, out _)
            ? DateTime.FromFileTimeUtc(time).ToString(AppRequest.Timestamp, CultureInfo.InvariantCulture) : null;

    public static SafeProcessHandle Watch(AppInfo info)
    {
        if (info.StartedAt is null) throw AppFailure.Denied();
        var handle = OpenProcess(0x101000, false, info.ProcessId); // SYNCHRONIZE | QUERY_LIMITED_INFORMATION
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw error == 87 ? AppFailure.Missing() : AppFailure.Denied();
        }
        var started = Start(handle);
        if (started == info.StartedAt) return handle;
        handle.Dispose();
        throw started is null ? AppFailure.Denied() : AppFailure.Missing();
    }

    public static bool Exited(SafeProcessHandle handle) => WaitForSingleObject(handle, 0) switch
    {
        0 => true,
        258 => false,
        _ => throw new AppFailure("internal", "Process state unavailable.")
    };

    internal AppInfo? InspectProcess(int pid) => Inspect(pid);

    internal static string? StartedAtOf(SafeProcessHandle handle) => Start(handle);

    // Identity facts for launch matching. A null path or AUMID means the fact
    // could not be read, never that the process lacks one.
    internal (AppInfo? Info, string? ImagePath, string? Aumid) IdentityOf(int pid)
    {
        var info = Inspect(pid);
        if (info is null) return (null, null, null);
        using var handle = OpenProcess(0x1000, false, pid);
        if (handle.IsInvalid) return (info, null, null);
        return (info, ProcessSampling.ImagePath(handle), ProcessSampling.Aumid(handle));
    }

    private AppInfo? Inspect(int pid)
    {
        if (!ProcessIdToSessionId(pid, out var ownerSession) || ownerSession != session) return null;
        using var handle = OpenProcess(0x101000, false, pid);
        if (handle.IsInvalid)
            return Marshal.GetLastWin32Error() == 87 ? null : new(pid, null, null, null, []);
        // A terminated process can still be opened while another observer owns a handle.
        if (Exited(handle)) return null;
        var name = ProcessSampling.ImageName(handle);
        var started = Start(handle);
        bool? protect = pid == Environment.ProcessId || IsProtectedName(name)
            ? true : string.IsNullOrEmpty(name) ? null : false;
        return new(pid, name, started, protect, []);
    }

    private static string WindowClass(nint hwnd)
    {
        var name = new StringBuilder(256);
        return GetClassNameW(hwnd, name, name.Capacity) > 0 ? name.ToString() : "";
    }

    private static int ApplicationPid(nint hwnd, int owner, string type)
    {
        if (type != "ApplicationFrameWindow") return owner;
        var apps = new HashSet<int>();
        EnumChildWindows(hwnd, (child, _) =>
        {
            GetWindowThreadProcessId(child, out int pid);
            if (pid > 0 && pid != owner && WindowClass(child) == "Windows.UI.Core.CoreWindow") apps.Add(pid);
            return true;
        }, 0);
        return apps.Count == 1 ? apps.First() : owner;
    }

    private static IVirtualDesktopManager? DesktopManager()
    {
        try
        {
            var cls = Type.GetTypeFromCLSID(new Guid("AA509086-5CA9-4C25-8F95-589D3C07B48A"))!;
            return (IVirtualDesktopManager?)Activator.CreateInstance(cls);
        }
        catch (COMException) { return null; }
    }

    private AppWindow? Read(nint hwnd, int owner, uint thread, string type, AppInfo app, IVirtualDesktopManager? desktops)
    {
        var identity = new Identity(app.ProcessId, app.StartedAt, owner, thread, type);
        string key;
        lock (gate)
        {
            if (!observing) throw new AppFailure("internal", "Window event monitor stopped.");
            if (!identities.TryGetValue(hwnd, out var prev) || prev.Identity != identity)
                identities[hwnd] = (identity, key = $"{instance}-{++generation:x}");
            else key = prev.Key;
        }
        var text = new StringBuilder(32768);
        GetWindowTextW(hwnd, text, text.Capacity);
        bool? current = desktops?.IsWindowOnCurrentVirtualDesktop(hwnd, out int here) == 0 ? here != 0 : null;
        bool? cloaked = DwmGetWindowAttribute(hwnd, 14, out int hidden, 4) == 0 ? hidden != 0 : null;
        var tool = (GetWindowLongW(hwnd, -20) & 0x80) != 0;
        Bounds? bounds = GetWindowRect(hwnd, out var r) ? new(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top) : null;
        bool shown = IsWindowVisible(hwnd);
        bool otherwiseVisible = shown && current == true && cloaked == false && !tool;
        bool visible = otherwiseVisible && bounds is { Width: > 0, Height: > 0 };
        // Only an otherwise-visible window whose size could not be read is
        // indeterminate; every other false is a determined non-visible state.
        string? visibilityUnknownReason = otherwiseVisible && bounds is null ? "bounds_unavailable" : null;
        if (GetWindowThreadProcessId(hwnd, out var check) != thread || check != owner) return null;
        lock (gate)
            if (!identities.TryGetValue(hwnd, out var now) || now.Key != key) return null;
        return new(key, text.ToString(), bounds, IsIconic(hwnd), IsZoomed(hwnd), GetForegroundWindow() == hwnd,
            visible, visibilityUnknownReason, cloaked, tool, current, hwnd, owner) { IsShown = shown };
    }

    public void Validate(AppInfo app, AppWindow window, bool closing)
    {
        var hwnd = window.Handle;
        var thread = GetWindowThreadProcessId(hwnd, out int owner);
        var type = WindowClass(hwnd);
        var fresh = Inspect(app.ProcessId) ?? throw AppFailure.Missing();
        if (owner != window.Owner || ApplicationPid(hwnd, owner, type) != app.ProcessId) throw AppFailure.Missing();
        if (app.StartedAt is null || fresh.StartedAt is null || type.Length == 0) throw AppFailure.Denied();
        if (closing && fresh.IsProtected != false) throw AppFailure.Denied();
        var desktops = DesktopManager();
        try
        {
            if (desktops == null || desktops.IsWindowOnCurrentVirtualDesktop(hwnd, out int here) != 0 || here == 0)
                throw AppFailure.Denied();
        }
        finally { if (desktops != null) Marshal.ReleaseComObject(desktops); }
        lock (gate)
        {
            if (!observing || !identities.TryGetValue(hwnd, out var entry) || entry.Key != window.WindowId ||
                entry.Identity != new Identity(app.ProcessId, fresh.StartedAt, owner, thread, type))
                throw AppFailure.Missing();
        }
    }

    // Only concurrent wait_ready polls share a sample. Initial resolution and changes always read live.
    private readonly Dictionary<int, (long At, AppInfo? Info)> samples = [];
    public AppInfo? Poll(int pid)
    {
        lock (samples)
        {
            long now = Stopwatch.GetTimestamp();
            if (samples.TryGetValue(pid, out var entry) && Stopwatch.GetElapsedTime(entry.At, now).TotalMilliseconds < 50)
                return entry.Info;
            foreach (int key in samples.Where(p => Stopwatch.GetElapsedTime(p.Value.At, now).TotalMilliseconds >= 50)
                                       .Select(p => p.Key).ToArray())
                samples.Remove(key);
            var current = Snapshot(pid, null).SingleOrDefault();
            samples[pid] = (now, current);
            return current;
        }
    }

    // Launch matching and force_close act on explicitly identified processes
    // even in fixture-restricted test hosts, so their window lookup can opt
    // out of the fixture list. The eleven window operations stay restricted.
    private AppInfo? Lookup(int pid, bool unrestricted = false)
    {
        if (!unrestricted && fixtures != null && !fixtures.ContainsKey(pid)) return null;
        var app = Inspect(pid);
        return unrestricted || fixtures == null || fixtures[pid] == app?.StartedAt ? app : null;
    }

    public List<AppInfo> Snapshot(int? filter, string? name, bool processOnly = false,
        bool unrestricted = false)
    {
        if (filter is int id && processOnly)
            return Lookup(id, unrestricted) is { } target ? [target] : [];
        var items = new Dictionary<int, AppInfo>();
        var windows = new List<nint>();
        if (!EnumWindows((hwnd, _) => { windows.Add(hwnd); return true; }, 0))
            throw new AppFailure("internal", "Window enumeration unavailable.");
        IVirtualDesktopManager? desktops = null;
        try
        {
            foreach (var hwnd in windows)
            {
                var thread = GetWindowThreadProcessId(hwnd, out int owner);
                if (thread == 0 || !unrestricted && fixtures != null && !fixtures.ContainsKey(owner)) continue;
                var type = WindowClass(hwnd);
                int pid = ApplicationPid(hwnd, owner, type);
                if (filter != null && pid != filter || !unrestricted && fixtures != null && !fixtures.ContainsKey(pid)) continue;
                if (!items.TryGetValue(pid, out var app))
                {
                    app = Lookup(pid, unrestricted);
                    if (app is null) continue;
                    items.Add(pid, app);
                }
                desktops ??= DesktopManager();
                var window = Read(hwnd, owner, thread, type, app, desktops);
                if (window != null) app.Windows.Add(window);
            }
        }
        finally { if (desktops != null) Marshal.ReleaseComObject(desktops); }

        if (filter is int wanted && !items.ContainsKey(wanted) && Lookup(wanted, unrestricted) is { } info)
            items.Add(wanted, info);
        if (name != null && fixtures != null)
            foreach (int pid in fixtures.Keys)
                if (!items.ContainsKey(pid) && Lookup(pid) is { } extra) items.Add(pid, extra);
        if (name != null && fixtures == null)
        {
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                {
                    if (!items.ContainsKey(p.Id) && Inspect(p.Id) is { } extra) items.Add(p.Id, extra);
                }
        }
        return items.Values.Where(a => name == null || string.Equals(a.ProcessName, name, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
