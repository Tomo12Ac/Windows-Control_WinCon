using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WinCon;

internal static class WindowApi
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Msg
    {
        public nint Handle;
        public uint Message;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(nint hwnd, out int current);
    }

    internal delegate bool EnumProc(nint hwnd, nint data);
    internal delegate bool MonitorProc(nint monitor, nint dc, ref Rect bounds, nint data);
    internal delegate void EventProc(nint hook, uint type, nint hwnd, int obj, int child, uint thread, uint time);

    [DllImport("user32")] internal static extern bool EnumWindows(EnumProc proc, nint data);
    [DllImport("user32")] internal static extern bool EnumChildWindows(nint hwnd, EnumProc proc, nint data);
    [DllImport("user32")] internal static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorProc proc, nint data);
    [DllImport("user32")] internal static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32")] internal static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32")] internal static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] internal static extern bool IsZoomed(nint hwnd);
    [DllImport("user32")] internal static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] internal static extern nint GetForegroundWindow();
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32")] internal static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32")] internal static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern int GetWindowTextW(nint hwnd, StringBuilder text, int length);
    [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern int GetClassNameW(nint hwnd, StringBuilder text, int length);
    [DllImport("dwmapi")] internal static extern int DwmGetWindowAttribute(nint hwnd, int key, out int value, int size);
    [DllImport("user32", SetLastError = true)] internal static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32", SetLastError = true)] internal static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32")] internal static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] internal static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32")] internal static extern bool AttachThreadInput(uint attach, uint attachTo, bool connect);
    [DllImport("user32", SetLastError = true)] internal static extern bool PostMessageW(nint hwnd, uint message, nuint w, nint l);
    [DllImport("user32")] internal static extern nint SendMessageTimeoutW(nint hwnd, uint message, nuint w, nint l,
        uint flags, uint timeoutMs, out nuint result);
    [DllImport("user32")] internal static extern nint SetWinEventHook(uint min, uint max, nint module, EventProc callback,
        uint pid, uint tid, uint flags);
    [DllImport("user32")] internal static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] internal static extern int GetMessageW(out Msg msg, nint hwnd, uint min, uint max);
    [DllImport("user32")] internal static extern bool PeekMessageW(out Msg msg, nint hwnd, uint min, uint max, uint flags);
    [DllImport("user32")] internal static extern bool PostThreadMessageW(uint tid, uint msg, nuint w, nint l);
    [DllImport("kernel32")] internal static extern uint GetCurrentThreadId();
    [DllImport("kernel32", SetLastError = true)] internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32")] internal static extern bool GetProcessTimes(SafeProcessHandle handle, out long creation,
        out long exit, out long kernel, out long user);
    [DllImport("kernel32")] internal static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32")] internal static extern bool ProcessIdToSessionId(int pid, out int session);
}
