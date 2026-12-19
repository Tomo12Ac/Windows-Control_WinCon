using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.UIA3;

namespace WinCon;

internal sealed partial record UiQuery(int? Pid, string? Title, DisplayMonitor[] Monitors, string LayoutFingerprint,
    int ElementLimit, int DepthLimit, int TimeoutSeconds);
internal sealed record UiWindow(long Handle, int Pid, string Title);
internal sealed record UiBounds(int X, int Y, int Width, int Height);
internal sealed partial record UiNode(string Text, string Role, bool Clickable, UiBounds Bounds,
    int Monitor, bool SpansMonitors, string AutomationId, List<UiNode> Children);

internal sealed class UiTree(UiQuery query, Action<int> report)
{
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly TimeSpan softLimit = TimeSpan.FromMilliseconds(query.TimeoutSeconds * 950L);
    private int count;
    private bool truncated;

#if WINCON_V2
    public object Read()
    {
        try { return ReadTree(); }
        catch (TimeoutException)
        {
            // UI Automation may time out before the host's worker deadline.
            throw new DesktopApiError("timeout", "UI Automation timed out.",
                new { Truncated = true, Count = count });
        }
    }

    private object ReadTree()
#else
    public object Read()
#endif
    {
#if STAGE4_TEST
        var windows = ScreenFixture.UiWindows(query);
#else
        var windows = FindWindows(query.Pid, query.Title);
#endif
        if (windows.Count == 0)
            throw new DesktopApiError("not_found", "No matching window was found.");
        if (query.Title is not null && windows.Count > 1)
            throw new DesktopApiError("invalid_request", "Several window titles match.", new { Candidates = windows });

#if STAGE4_TEST
        var roots = ScreenFixture.UiRoots(query, out count, out truncated);
        report(count);
#else
        using var automation = new UIA3Automation();
        var walker = automation.TreeWalkerFactory.GetControlViewWalker();
        var roots = new List<UiNode>();
        foreach (var window in windows)
        {
            if (AtLimit())
                break;
            var root = ReadNode(walker, automation.FromHandle((nint)window.Handle), 0);
            if (root is not null)
                roots.Add(root);
        }
#endif
        var monitor = roots.Count == 0
            ? query.Monitors[0]
            : query.Monitors.First(item => item.Monitor == roots[0].Monitor);
        var monitors = query.Monitors.Select(item => new { item.Monitor, item.Width, item.Height });
#if WINCON_V2
        if (query.Filter is { } filter)
        {
            var (returned, matched) = filter.Apply(roots);
            return new
            {
                monitor.Monitor, monitor.Width, monitor.Height, query.LayoutFingerprint,
                Monitors = monitors, Windows = windows, Elements = roots, Truncated = truncated,
                Count = returned, MatchedCount = matched, ScannedCount = count
            };
        }
#endif
        return new
        {
            monitor.Monitor, monitor.Width, monitor.Height, query.LayoutFingerprint,
            Monitors = monitors,
            Windows = windows,
            Elements = roots,
            Truncated = truncated,
            Count = count
        };
    }

    private UiNode? ReadNode(ITreeWalker walker, AutomationElement element, int depth)
    {
        if (AtLimit())
            return null;

        var bounds = element.BoundingRectangle;
        var monitor = FindMonitor(bounds);
        var relative = new UiBounds(bounds.X - monitor.X, bounds.Y - monitor.Y, bounds.Width, bounds.Height);
        var spans = query.Monitors.Count(item => item.Bounds.IntersectsWith(bounds)) > 1;
        var properties = element.Properties;
        var node = new UiNode(properties.Name.ValueOrDefault ?? "", properties.ControlType.ValueOrDefault.ToString(),
            properties.IsEnabled.ValueOrDefault && element.TryGetClickablePoint(out _), relative, monitor.Monitor,
            spans, properties.AutomationId.ValueOrDefault ?? "", []);
        report(++count);

        if (elapsed.Elapsed >= softLimit)
        {
            truncated = true;
            return node;
        }
        var child = walker.GetFirstChild(element);
        while (child is not null)
        {
            if (depth >= query.DepthLimit || AtLimit())
            {
                truncated = true;
                break;
            }
            var childNode = ReadNode(walker, child, depth + 1);
            if (childNode is not null)
                node.Children.Add(childNode);
            if (elapsed.Elapsed >= softLimit)
            {
                truncated = true;
                break;
            }
            child = walker.GetNextSibling(child);
        }
        return node;
    }

    private bool AtLimit()
    {
        if (count < query.ElementLimit && elapsed.Elapsed < softLimit)
            return false;
        truncated = true;
        return true;
    }

    private DisplayMonitor FindMonitor(Rectangle bounds)
    {
        var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        var containing = query.Monitors.FirstOrDefault(monitor => monitor.Bounds.Contains(center));
        if (containing is not null)
            return containing;
        return query.Monitors.MinBy(monitor =>
        {
            var x = Math.Clamp(center.X, monitor.X, monitor.X + monitor.Width - 1);
            var y = Math.Clamp(center.Y, monitor.Y, monitor.Y + monitor.Height - 1);
            return Math.Pow((long)center.X - x, 2) + Math.Pow((long)center.Y - y, 2);
        })!;
    }

    private static List<UiWindow> FindWindows(int? desiredPid, string? desiredTitle)
    {
        var windows = new List<UiWindow>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle))
                return true;
            GetWindowThreadProcessId(handle, out var pid);
            if (desiredPid is not null && pid != (uint)desiredPid.Value)
                return true;
#if WINCON_V2
            // Omit the local archive prompt before matching titles, counting
            // candidates or asking UI Automation to read any of its controls.
            if (ArchivePrompt.IsPrompt(handle))
                return true;
#endif
            var name = new StringBuilder(GetWindowTextLength(handle) + 1);
            GetWindowText(handle, name, name.Capacity);
            var title = name.ToString();
            if (desiredTitle is null || title.Contains(desiredTitle, StringComparison.OrdinalIgnoreCase))
                windows.Add(new UiWindow((long)handle, (int)pid, title));
            return true;
        }, nint.Zero);
        return windows;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool WindowCallback(nint handle, nint data);

    [DllImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(WindowCallback callback, nint data);

    [DllImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("User32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint pid);

    [DllImport("User32.dll", EntryPoint = "GetWindowTextLengthW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint handle);

    [DllImport("User32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint handle, StringBuilder buffer, int length);
}
