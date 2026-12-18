using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace WinCon;

internal sealed record DisplayMonitor(int Monitor, int X, int Y, int Width, int Height, bool Primary, uint Dpi, string DevicePath)
{
    public Rectangle Bounds => new(X, Y, Width, Height);
}

internal sealed class DisplayLayout
{
    public DisplayMonitor[] Monitors { get; }
    public string Fingerprint { get; }

    internal DisplayLayout(DisplayMonitor[] monitors)
    {
        Monitors = monitors;
        Fingerprint = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            monitors.Select(monitor => new
            {
                monitor.Monitor, monitor.X, monitor.Y, monitor.Width, monitor.Height,
                monitor.Primary, monitor.Dpi, monitor.DevicePath
            }))));
    }

    public DisplayMonitor Find(int number) =>
        Monitors.FirstOrDefault(monitor => monitor.Monitor == number) ??
        throw new DesktopApiError("invalid_request", "Unknown monitor number.");

    public Point ToDesktop(int number, int width, int height, string? fingerprint, int x, int y)
    {
        if (!string.Equals(fingerprint, Fingerprint, StringComparison.Ordinal))
            throw new DesktopApiError("invalid_request", "The monitor layout fingerprint does not match.");
        if (width <= 0 || height <= 0 || x < 0 || x >= width || y < 0 || y >= height)
            throw new DesktopApiError("invalid_request", "The coordinates are outside the image.");
        var monitor = Find(number);
        return new Point(monitor.X + (int)((long)x * monitor.Width / width),
            monitor.Y + (int)((long)y * monitor.Height / height));
    }

    public static DisplayLayout Read()
    {
        var handles = new List<nint>();
        if (!EnumDisplayMonitors(nint.Zero, nint.Zero, (handle, _, _, _) =>
            {
                handles.Add(handle);
                return true;
            }, nint.Zero))
            throw new DesktopApiError("internal", "Monitor enumeration failed.");

        var monitors = new List<DisplayMonitor>();
        foreach (var handle in handles)
        {
            var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(handle, ref info))
                throw new DesktopApiError("internal", "Monitor information was unavailable.");
            var bounds = Rectangle.FromLTRB(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom);
            monitors.Add(new DisplayMonitor(0, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                (info.Flags & 1) != 0, ReadDpi(bounds), ReadDevicePath(info.Name)));
        }
        var ordered = monitors.OrderByDescending(monitor => monitor.Primary)
            .ThenBy(monitor => monitor.DevicePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(monitor => monitor.X)
            .ThenBy(monitor => monitor.Y)
            .Select((monitor, index) => monitor with { Monitor = index }).ToArray();
        return new DisplayLayout(ordered);
    }

    public static byte[] Capture(DisplayMonitor monitor)
    {
        using var image = new Bitmap(monitor.Width, monitor.Height, PixelFormat.Format32bppArgb);
        CopyPixels(monitor, image);
        using var output = new MemoryStream();
        image.Save(output, ImageFormat.Png);
        return output.ToArray();
    }

    public static void CopyPixels(DisplayMonitor region, Bitmap image)
    {
        using var graphics = Graphics.FromImage(image);
        graphics.CopyFromScreen(region.X, region.Y, 0, 0, region.Bounds.Size, CopyPixelOperation.SourceCopy);
    }

    private static uint ReadDpi(Rectangle bounds)
    {
        const uint noActivateToolWindow = 0x08000080;
        const uint popup = 0x80000000;
        var window = CreateWindowEx(noActivateToolWindow, "STATIC", null, popup,
            bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2, 1, 1,
            nint.Zero, nint.Zero, nint.Zero, nint.Zero);
        if (window == nint.Zero)
            throw new DesktopApiError("internal", "A monitor DPI probe could not be created.");
        try
        {
            var dpi = GetDpiForWindow(window);
            if (dpi == 0)
                throw new DesktopApiError("internal", "Monitor DPI was unavailable.");
            return dpi;
        }
        finally
        {
            DestroyWindow(window);
        }
    }

    private static string ReadDevicePath(string adapter)
    {
        const uint deviceInterfaceName = 1;
        var paths = new List<string>();
        for (uint index = 0; ; index++)
        {
            var device = new DisplayDevice { Size = (uint)Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(adapter, index, ref device, deviceInterfaceName))
                break;
            if (!string.IsNullOrWhiteSpace(device.Id))
                paths.Add(device.Id);
            else if (!string.IsNullOrWhiteSpace(device.Key))
                paths.Add(device.Key);
        }
        if (paths.Count == 0)
            throw new DesktopApiError("internal", "The monitor device path was unavailable.");
        paths.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join('|', paths);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool MonitorCallback(nint monitor, nint dc, nint bounds, nint data);

    [DllImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(nint dc, nint bounds, MonitorCallback callback, nint data);

    [DllImport("User32.dll", EntryPoint = "GetMonitorInfoW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("User32.dll", EntryPoint = "EnumDisplayDevicesW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? adapter, uint index, ref DisplayDevice device, uint flags);

    [DllImport("User32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint extended, string windowClass, string? title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("User32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    [DllImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);
}

internal sealed class DesktopApiError(string code, string message, object? data = null) : Exception(message)
{
    public string Code { get; } = code;
    public object? DataPayload { get; } = data;
}
