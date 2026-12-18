using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace WinCon;

internal sealed record InputRequest(string? Op, int? Monitor, int? Width, int? Height, string? LayoutFingerprint,
    int? X, int? Y, int? ToX, int? ToY, string? Button, int? Count, int? IntervalMs, int? Delta,
    string[]? Keys, string? Text, string? Mode, string? ClientRequestId);

internal static partial class DesktopInput
{
    private const uint KeyUp = 2;
    private const uint Unicode = 4;
    private const ushort Enter = 13;
    private const uint Wheel = 0x0800;
    private const uint MoveAbsoluteVirtual = 0xe001;

    public static async Task ExecuteAsync(InputRequest request, Func<DisplayLayout> layoutProvider, CancellationToken cancel)
    {
        using var sender = new Sender();
        await ExecuteCoreAsync(request, layoutProvider, cancel, sender);
    }

    private interface IInputSender
    {
        void MoveTo(Point point);
        void WheelEvent(Input input);
        void Press(Input down, Input up);
        void Release();
        void Chord(Input[] events);
        void Type(Input[] events);
        Task ClipboardAsync(string text, CancellationToken cancel);
    }

    private static async Task ExecuteCoreAsync(InputRequest request, Func<DisplayLayout> layoutProvider,
        CancellationToken cancel, IInputSender sender)
    {
        var op = request.Op switch { "tap" => "click", "swipe" => "drag", _ => request.Op };
        if (op is "move" or "click" or "drag" or "scroll")
        {
            var layout = layoutProvider();
            var point = Map(layout, request, request.X, request.Y);
            if (op == "drag")
            {
                var target = Map(layout, request, request.ToX, request.ToY);
                var button = ResolveMouseButton(request.Button);
                sender.MoveTo(point);
                await Task.Delay(TimeSpan.FromMilliseconds(32), cancel);
                VerifyLayout(layout, layoutProvider);
                sender.Press(Mouse(button.Down), Mouse(button.Up));
                const int steps = 8;
                for (var step = 1; step <= steps; step++)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(16), cancel);
                    VerifyLayout(layout, layoutProvider);
                    sender.MoveTo(new Point(point.X + (int)(((long)target.X - point.X) * step / steps),
                        point.Y + (int)(((long)target.Y - point.Y) * step / steps)));
                }
                await Task.Delay(TimeSpan.FromMilliseconds(16), cancel);
                sender.Release();
            }
            else if (op == "click")
            {
                var button = ResolveMouseButton(request.Button);
                var count = request.Count ?? 1;
                var interval = request.IntervalMs ?? 0;
                if (count < 1 || interval < 0)
                    throw new DesktopApiError("invalid_request", "Invalid click count or interval.");
                sender.MoveTo(point);
                for (var click = 0; click < count; click++)
                {
                    cancel.ThrowIfCancellationRequested();
                    VerifyLayout(layout, layoutProvider);
                    sender.Press(Mouse(button.Down), Mouse(button.Up));
                    sender.Release();
                    if (click != count - 1 && interval > 0)
                        await Task.Delay(interval, cancel);
                }
            }
            else if (op == "scroll")
            {
                if (request.Delta is null or 0)
                    throw new DesktopApiError("invalid_request", "A nonzero scroll delta is required.");
                sender.MoveTo(point);
                sender.WheelEvent(Mouse(Wheel, unchecked((uint)request.Delta.Value)));
            }
            else
            {
                sender.MoveTo(point);
            }
            return;
        }

        switch (op)
        {
            case "key":
                SendKeys(sender, request.Keys, cancel);
                break;
            case "text":
                if (request.Text is null)
                    throw new DesktopApiError("invalid_request", "text is required.");
                if (request.Mode is null or "direct")
                    Type(sender, request.Text, cancel);
                else if (request.Mode == "clipboard")
                {
                    await sender.ClipboardAsync(request.Text, cancel);
                    SendKeys(sender, ["Ctrl", "V"], cancel);
                }
                else
                {
                    throw new DesktopApiError("invalid_request", "Unknown text input mode.");
                }
                break;
            default:
                throw new DesktopApiError("invalid_request", "Unknown input operation.");
        }
    }

    private static Point Map(DisplayLayout layout, InputRequest request, int? x, int? y)
    {
        if (request.Monitor is null || request.Width is null || request.Height is null || x is null || y is null)
            throw new DesktopApiError("invalid_request", "Monitor, image dimensions and coordinates are required.");
        return layout.ToDesktop(request.Monitor.Value, request.Width.Value, request.Height.Value,
            request.LayoutFingerprint, x.Value, y.Value);
    }

    private static void Move(Point point)
    {
        var left = GetSystemMetrics(76);
        var top = GetSystemMetrics(77);
        var width = GetSystemMetrics(78);
        var height = GetSystemMetrics(79);
        if (width <= 0 || height <= 0 || point.X < left || point.Y < top ||
            point.X >= (long)left + width || point.Y >= (long)top + height)
            throw new DesktopApiError("busy", "The virtual desktop layout changed.");
        var input = Mouse(MoveAbsoluteVirtual);
        input.Data.Mouse.X = Normalize(point.X, left, width);
        input.Data.Mouse.Y = Normalize(point.Y, top, height);
        Send(input);
    }

    internal static int Normalize(int pixel, int origin, int extent) =>
        (int)((((long)pixel - origin) * 65536 + extent - 1) / extent);

    private static void VerifyLayout(DisplayLayout expected, Func<DisplayLayout> read)
    {
        if (read().Fingerprint != expected.Fingerprint)
            throw new DesktopApiError("busy", "The monitor layout changed during input.");
    }

    private static (uint Down, uint Up) ResolveMouseButton(string? button) => button switch
    {
        null or "left" => (0x0002, 0x0004),
        "right" => (0x0008, 0x0010),
        "middle" => (0x0020, 0x0040),
        _ => throw new DesktopApiError("invalid_request", "Unknown mouse button.")
    };

    private static ushort[] ResolveKeys(string[]? names)
    {
        if (names is null || names.Length == 0)
            throw new DesktopApiError("invalid_request", "keys must contain at least one key.");
        var keys = names.Select(ParseKey).ToArray();
        if (keys.Distinct().Count() != keys.Length)
            throw new DesktopApiError("invalid_request", "A key occurs more than once.");
        return keys;
    }

    private static void SendKeys(IInputSender sender, string[]? names, CancellationToken cancel)
    {
        var keys = ResolveKeys(names);
        cancel.ThrowIfCancellationRequested();
        var events = new Input[keys.Length * 2];
        for (var index = 0; index < keys.Length; index++)
        {
            var key = keys[index];
            var flags = ExtendedKey(key) ? 1u : 0u;
            events[index] = Key(key, 0, flags);
            events[events.Length - index - 1] = Key(key, 0, flags | KeyUp);
        }
        sender.Chord(events);
    }

    private static ushort ParseKey(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains(','))
            throw new DesktopApiError("invalid_request", "Invalid key name.");
        if (name.Length == 1 && name[0] is >= '0' and <= '9')
            return name[0];
        var canonical = name.ToUpperInvariant() switch
        {
            "CTRL" => "ControlKey",
            "SHIFT" => "ShiftKey",
            "ALT" => "Menu",
            "ESC" => "Escape",
            "WIN" => "LWin",
            _ => name
        };
        if (!char.IsLetter(canonical[0]) || !Enum.TryParse<Keys>(canonical, true, out var value) ||
            !Enum.IsDefined(value) || (int)value is < 1 or > 254)
            throw new DesktopApiError("invalid_request", "Invalid key name.");
        return (ushort)value;
    }

    private static bool ExtendedKey(ushort key) =>
        key is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2c or
            0x2d or 0x2e or 0x5b or 0x5c or 0x6f or 0x90 or 0xa3 or 0xa5;

    private static void Type(IInputSender sender, string text, CancellationToken cancel)
    {
        var normalized = text.Replace("\r\n", "\r", StringComparison.Ordinal);
        for (var offset = 0; offset < normalized.Length;)
        {
            cancel.ThrowIfCancellationRequested();
            var count = Math.Min(128, normalized.Length - offset);
            if (offset + count < normalized.Length && char.IsHighSurrogate(normalized[offset + count - 1]))
                count--;
            var events = new Input[count * 2];
            for (var index = 0; index < count; index++)
            {
                var character = normalized[offset + index];
                if (character is '\r' or '\n')
                {
                    events[index * 2] = Key(Enter, 0, 0);
                    events[index * 2 + 1] = Key(Enter, 0, KeyUp);
                }
                else
                {
                    events[index * 2] = Key(0, character, Unicode);
                    events[index * 2 + 1] = Key(0, character, Unicode | KeyUp);
                }
            }
            sender.Type(events);
            offset += count;
        }
    }

    private static Task SetClipboardAsync(string text, CancellationToken cancel)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                cancel.ThrowIfCancellationRequested();
                if (text.Length == 0)
                    Clipboard.Clear();
                else
                    Clipboard.SetText(text, TextDataFormat.UnicodeText);
                finished.SetResult();
            }
            catch (ExternalException)
            {
                finished.SetException(new DesktopApiError("busy", "The clipboard is in use."));
            }
            catch (Exception error)
            {
                finished.SetException(error);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return finished.Task;
    }

    private static Input Mouse(uint flags, uint data = 0) =>
        new() { Data = new InputData { Mouse = new MouseInput { Flags = flags, MouseData = data } } };

    private static Input Key(ushort key, ushort scan, uint flags) => new()
    {
        Type = 1,
        Data = new InputData { Keyboard = new KeyboardInput { VirtualKey = key, Scan = scan, Flags = flags } }
    };

    private static void Send(Input input)
    {
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1)
            throw new DesktopApiError("internal", "Windows did not accept the input event.");
    }

    private sealed class Sender : IInputSender, IDisposable
    {
        public void MoveTo(Point point) => Move(point);
        public void WheelEvent(Input input) => Send(input);
        public Task ClipboardAsync(string text, CancellationToken cancel) => SetClipboardAsync(text, cancel);
        private readonly Stack<Input> held = new();
        public void Press(Input down, Input up)
        {
            Send(down);
            held.Push(up);
        }

        public void Release()
        {
            Send(held.Peek());
            held.Pop();
        }

        public void Chord(Input[] events)
        {
            var sent = (int)SendInput((uint)events.Length, events, Marshal.SizeOf<Input>());
            if (sent == events.Length)
                return;

            var keys = events.Length / 2;
            var unreleased = sent <= keys ? sent : events.Length - sent;
            for (var index = 0; index < unreleased; index++)
                held.Push(events[events.Length - index - 1]);
            throw new DesktopApiError("internal", "Windows did not accept the complete key combination.");
        }

        public void Type(Input[] events)
        {
            var sent = (int)SendInput((uint)events.Length, events, Marshal.SizeOf<Input>());
            if (sent % 2 != 0)
                held.Push(events[sent]);
            if (sent != events.Length)
                throw new DesktopApiError("internal", "Windows did not accept the complete text event.");
        }

        public void Dispose()
        {
            var failed = false;
            while (held.TryPop(out var release))
            {
                if (SendInput(1, [release], Marshal.SizeOf<Input>()) != 1 &&
                    SendInput(1, [release], Marshal.SizeOf<Input>()) != 1)
                    failed = true;
            }
            if (failed)
                throw new DesktopApiError("internal", "Windows rejected an input release event.");
        }
    }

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

    [DllImport("User32.dll")]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int inputSize);

    [DllImport("User32.dll")]
    private static extern int GetSystemMetrics(int metric);
}
