using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

// One real, hidden, never-activated window at a time. Keep the class, title,
// PID and thread identical so that only the native lifetime changes.
internal static class WindowReuse
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint ex, string type, string title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint handle);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetParent(nint handle, nint newParent);

    private static nint Create(nint parent = 0)
    {
        var handle = CreateWindowExW(0x08000000, "STATIC", "WinCon Stage2 Reuse", 0x80000000,
            4, 4, 160, 90, parent, 0, 0, 0);
        return handle != 0 ? handle : throw new InvalidOperationException("Cannot create hidden test window.");
    }

    public static void Run()
    {
        var first = Create();
        var handle = first;
        try
        {
            Console.WriteLine(JsonSerializer.Serialize(new { hwnd = first.ToInt64() }));
            if (Console.ReadLine() != "cycle") return;
            var clock = Stopwatch.StartNew();
            int cycles = 0;
            do
            {
                if (!DestroyWindow(handle)) throw new InvalidOperationException("Test window still exists.");
                handle = 0;
                // Intermediate handles need no desktop surface. Let Windows
                // allocate every value; never substitute or truncate a handle.
                handle = Create(-3); // HWND_MESSAGE
                cycles++;
            } while (handle != first && cycles < 80000 && clock.ElapsedMilliseconds < 100000);
            if (handle == first && SetParent(handle, 0) == 0 && Marshal.GetLastPInvokeError() != 0)
                throw new InvalidOperationException("Cannot expose the reused test window to EnumWindows.");
            Console.WriteLine(JsonSerializer.Serialize(new { hwnd = handle.ToInt64(), cycles, ms = clock.ElapsedMilliseconds }));
            Console.ReadLine();
        }
        finally { if (handle != 0) DestroyWindow(handle); }
    }
}
