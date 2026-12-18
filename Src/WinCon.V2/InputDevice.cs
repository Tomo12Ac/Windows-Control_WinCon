using System.Drawing;
using System.Runtime.InteropServices;

namespace WinCon;

internal static partial class DesktopInput
{
    internal static void ValidateKeys(string[]? keys) => ResolveKeys(keys);
    internal static void ValidateButton(string? button) => ResolveMouseButton(button);

    internal sealed record ReleaseResult(bool Interrupted, int ReleasedCount, int RemainingCount);

    // The desktop semaphore serializes normal operations. This shorter lock only covers
    // event submission and bookkeeping, so release_all can interrupt delayed gestures.
    internal sealed class Controller
    {
        private readonly TrackedSender sender = new();
        private CancellationTokenSource? current;

        public void Begin(CancellationTokenSource interrupt)
        {
            lock (sender.Gate)
            {
                if (sender.Held.Count != 0)
                    throw new DesktopApiError("busy", "Pending input release.");
                current = interrupt;
                sender.Partial = false;
            }
        }

        public ReleaseResult ReleaseAll(bool interrupt)
        {
            lock (sender.Gate)
            {
                bool interrupted = interrupt && current is { IsCancellationRequested: false };
                if (!interrupt) current = null;
                int before = sender.Held.Count;
                if (before > 0 && WindowsSession.GetState() == "ready")
                {
                    for (int i = before - 1; i >= 0; --i)
                        if (TrackedSender.Submit([sender.Held[i]]) == 1) sender.Held.RemoveAt(i);
                }
                // Cancellation can resume a waiting gesture inline, including its cleanup.
                // Finalize counts first, while the gate still excludes any new press.
                var result = new ReleaseResult(interrupted, before - sender.Held.Count, sender.Held.Count);
                if (interrupted) current!.Cancel();
                return result;
            }
        }

        public bool Partial => sender.Partial;
        public Point Cursor() => sender.Cursor();

        public static Point Relative(DisplayLayout layout, Point origin, Point delta)
        {
            long x = (long)origin.X + delta.X, y = (long)origin.Y + delta.Y;
            if (x is < int.MinValue or > int.MaxValue || y is < int.MinValue or > int.MaxValue)
                throw InputPlan.Invalid();
            var point = new Point((int)x, (int)y);
            return layout.Monitors.Any(m => m.Bounds.Contains(point)) ? point : throw InputPlan.Invalid();
        }

        public async Task ExecuteAsync(InputRequest action, Point delta, Func<DisplayLayout> read,
            CancellationToken cancel)
        {
            sender.Partial = false;
            sender.Cancel = cancel;
            cancel.ThrowIfCancellationRequested();
            if (action.Op == "move_relative")
                sender.MoveTo(Relative(read(), Cursor(), delta));
            else if (action.Op == "horizontal_scroll")
            {
                await ExecuteCoreAsync(action with { Op = "move" }, read, cancel, sender);
                sender.WheelEvent(Mouse(0x1000, unchecked((uint)action.Delta!.Value)));
            }
            else await ExecuteCoreAsync(action, read, cancel, sender);
            sender.Partial = false;
        }
    }

    private sealed class TrackedSender : IInputSender
    {
        public readonly object Gate = new();
        public readonly List<Input> Held = [];
        public CancellationToken Cancel;
        public bool Partial;

#if STAGE4_TEST
        private Point simulated;
        public Point Cursor() => simulated;
        public static int Submit(Input[] events) => events.Length;
#else
        [DllImport("User32.dll", SetLastError = true)]
        private static extern bool GetPhysicalCursorPos(out Point point);

        public Point Cursor()
        {
            if (GetPhysicalCursorPos(out var p)) return p;
            throw new DesktopApiError(Marshal.GetLastPInvokeError() == 5 ? "forbidden" : "internal",
                "Cannot read the cursor position.");
        }

        public static int Submit(Input[] events) =>
            (int)SendInput((uint)events.Length, events, Marshal.SizeOf<Input>());
#endif

        public void MoveTo(Point point)
        {
            lock (Gate)
            {
                Cancel.ThrowIfCancellationRequested();
#if STAGE4_TEST
                simulated = point;
#else
                Move(point);
#endif
                Partial = true;
            }
        }

        private void Emit(Input input)
        {
            Cancel.ThrowIfCancellationRequested();
            if (Submit([input]) != 1) throw Rejected();
            Partial = true;
        }

        public void WheelEvent(Input input) { lock (Gate) Emit(input); }

        public void Press(Input down, Input up)
        {
            lock (Gate)
            {
                Emit(down);
                Held.Add(up);
            }
        }

        public void Release()
        {
            lock (Gate)
            {
                Cancel.ThrowIfCancellationRequested();
                Emit(Held[^1]);
                Held.RemoveAt(Held.Count - 1);
            }
        }

        private static DesktopApiError Rejected() => new("internal", "Windows did not accept all input events.");

        public void Chord(Input[] events) => Batch(events, true);
        public void Type(Input[] events) => Batch(events, false);

        private void Batch(Input[] events, bool chord)
        {
            lock (Gate)
            {
                Cancel.ThrowIfCancellationRequested();
                int sent = Submit(events);
                Partial |= sent != 0;
                if (sent == events.Length) return;
                // Chords release in reverse order. Text pairs each down with its own up.
                if (chord)
                    for (int i = 0; i < Math.Min(sent, events.Length - sent); i++)
                        Held.Add(events[events.Length - 1 - i]);
                else if (sent % 2 != 0) Held.Add(events[sent]);
                throw Rejected();
            }
        }

        public Task ClipboardAsync(string text, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
#if STAGE4_TEST
            return Task.CompletedTask;
#else
            return SetClipboardAsync(text, cancel);
#endif
        }
    }
}
