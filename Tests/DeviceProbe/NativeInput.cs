using System.Runtime.InteropServices;

internal static class NativeInput
{
    private const uint Up = 0x0002;
    private const uint Unicode = 0x0004;
    private const ushort Enter = 0x000d;
    private const ushort Shift = 0x00a0;
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;

    public static void MoveTo(Point target)
    {
        var desktop = SystemInformation.VirtualScreen;
        int Normalize(int pixel, int start, int extent) =>
            (int)(((long)(pixel - start) * 65536 + extent - 1) / extent);

        Send([new Input
        {
            Data = new InputData
            {
                Mouse = new MouseInput
                {
                    X = Normalize(target.X, desktop.Left, desktop.Width),
                    Y = Normalize(target.Y, desktop.Top, desktop.Height),
                    Flags = 0x0001u | 0x4000u | 0x8000u
                }
            }
        }]);
    }

    public static void Type(string text)
    {
        var events = new List<Input>();
        foreach (var character in text.Replace("\r\n", "\r", StringComparison.Ordinal))
        {
            if (character == '\r')
            {
                events.Add(Key(Enter, 0, 0));
                events.Add(Key(Enter, 0, Up));
            }
            else
            {
                events.Add(Key(0, character, Unicode));
                events.Add(Key(0, character, Unicode | Up));
            }
        }
        var batch = events.ToArray();
        var count = SendInput((uint)batch.Length, batch, Marshal.SizeOf<Input>());
        if (count != batch.Length)
        {
            if (count % 2 != 0)
                Send([batch[count]]);
            throw new InvalidOperationException("SendInput accepted only part of the text.");
        }
    }

    public static void TestCleanup(nint window)
    {
        Program.RequireForeground(window);
        Program.Check(!IsDown(Shift) && !IsDown(1), "An input was already held, so the interruption test was skipped.");
        try
        {
            Send([Key(Shift, 0, 0), Button(LeftDown)]);
            Program.Check(IsDown(Shift) && IsDown(1), "The test key and mouse button were not pressed.");
            throw new SimulatedInterruptionException();
        }
        catch (SimulatedInterruptionException)
        {
        }
        finally
        {
            Send([Button(LeftUp), Key(Shift, 0, Up)]);
        }
        Program.Check(!IsDown(Shift) && !IsDown(1), "The test key or mouse button remained pressed.");
    }

    private static bool IsDown(int virtualKey) => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private static Input Key(ushort key, ushort scan, uint flags) => new()
    {
        Type = 1,
        Data = new InputData { Keyboard = new KeyboardInput { VirtualKey = key, Scan = scan, Flags = flags } }
    };

    private static Input Button(uint flags) => new() { Data = new InputData { Mouse = new MouseInput { Flags = flags } } };

    private static void Send(Input[] events) =>
        Program.Check(SendInput((uint)events.Length, events, Marshal.SizeOf<Input>()) == events.Length,
            "SendInput accepted only part of the test input.");

    [DllImport("User32.dll")]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int inputSize);

    [DllImport("User32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    private sealed class SimulatedInterruptionException : Exception;
}
