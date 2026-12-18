using System.Drawing;

namespace WinCon;

internal sealed record ScreenFrame(string CaptureId, int Monitor, int Width, int Height,
    string LayoutFingerprint, string CapturedAt, string Format, byte[] Bytes);

// Only post-captures retain bytes. Evicting bytes must not remove geometry.
internal sealed class CaptureHistory(V2Settings settings, TimeProvider clock) : IDisposable
{
    private sealed record Entry(long At, int Monitor, Size Original, Rectangle Crop, Size Output);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Queue<string> order = new();
    private readonly Dictionary<string, ScreenFrame> images = new(StringComparer.Ordinal);
    private readonly Queue<string> imageOrder = new();
    private long bytes;
    private ITimer? expiry;
    private readonly TimeSpan lifetime = TimeSpan.FromSeconds(settings.CaptureRetentionSeconds);
    private readonly object gate = new();
    private string? fingerprint;

    private void DropImage()
    {
        var id = imageOrder.Dequeue();
        bytes -= images[id].Bytes.LongLength;
        images.Remove(id);
    }

    private void DropOldest()
    {
        var id = order.Dequeue();
        entries.Remove(id);
        if (imageOrder.TryPeek(out var first) && first == id) DropImage();
    }

    private void Expire(long now)
    {
        while (order.TryPeek(out var id) && clock.GetElapsedTime(entries[id].At, now) >= lifetime)
            DropOldest();
    }

    private void Prune(string current, long now)
    {
        if (current != fingerprint)
        {
            entries.Clear();
            order.Clear();
            images.Clear();
            imageOrder.Clear();
            bytes = 0;
            fingerprint = current;
        }
        Expire(now);
    }

    public void Observe(DisplayLayout layout)
    {
        lock (gate) Prune(layout.Fingerprint, clock.GetTimestamp());
    }

    public ScreenFrame Add(DisplayLayout layout, ScreenRequest request, string capturedAt, byte[] data, bool retain)
    {
        lock (gate)
        {
            long now = clock.GetTimestamp();
            Prune(layout.Fingerprint, now);
            if (retain && data.LongLength > settings.PostCaptureMaxBytes)
                throw new DesktopApiError("internal", "The image exceeds the retention budget.");
            while (entries.Count >= settings.CaptureCountLimit) DropOldest();
            var id = Guid.NewGuid().ToString("N");
            var frame = new ScreenFrame(id, request.Monitor.Monitor, request.Output.Width,
                request.Output.Height, layout.Fingerprint, capturedAt, request.Jpeg ? "jpeg" : "png", data);
            entries.Add(id, new Entry(now, request.Monitor.Monitor, request.Monitor.Bounds.Size,
                request.Crop, request.Output));
            order.Enqueue(id);
            if (retain)
            {
                while (bytes > settings.PostCaptureMaxBytes - data.LongLength) DropImage();
                images.Add(id, frame);
                imageOrder.Enqueue(id);
                bytes += data.LongLength;
                expiry ??= clock.CreateTimer(_ =>
                {
                    lock (gate)
                    {
                        Expire(clock.GetTimestamp());
                        if (images.Count == 0) { expiry?.Dispose(); expiry = null; }
                    }
                }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
            return frame;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            expiry?.Dispose();
            expiry = null;
            images.Clear();
            imageOrder.Clear();
            bytes = 0;
        }
    }

    public ScreenFrame GetImage(DisplayLayout layout, int monitor, string id)
    {
        lock (gate)
        {
            Prune(layout.Fingerprint, clock.GetTimestamp());
            return images.TryGetValue(id, out var frame) && frame.Monitor == monitor ? frame :
                throw new DesktopApiError("invalid_request", "No matching retained image.");
        }
    }

    public Point Delta(DisplayLayout layout, string id, string? layoutFingerprint, int monitor,
        int width, int height, int dx, int dy)
    {
        lock (gate)
        {
            Prune(layout.Fingerprint, clock.GetTimestamp());
            if (layoutFingerprint != layout.Fingerprint || !entries.TryGetValue(id, out var e) ||
                e.Monitor != monitor || e.Output != new Size(width, height))
                throw new DesktopApiError("invalid_request", "Invalid capture geometry.");
            static int Scale(int delta, int source, int output)
            {
                long n = (long)delta * source;
                long v = (n + Math.Sign(n) * (output / 2)) / output;
                return v is < int.MinValue or > int.MaxValue
                    ? throw new DesktopApiError("invalid_request", "Invalid relative offset.") : (int)v;
            }
            return new Point(Scale(dx, e.Crop.Width, width), Scale(dy, e.Crop.Height, height));
        }
    }

    // A pixel denotes its centre. Resolve against the actual encoded size, not the requested box.
    public Point ToDesktop(DisplayLayout current, string id, string? layoutFingerprint, int monitor,
        int width, int height, int x, int y)
    {
        var display = current.Find(monitor);
        lock (gate)
        {
            Prune(current.Fingerprint, clock.GetTimestamp());
            if (layoutFingerprint != current.Fingerprint || string.IsNullOrEmpty(id) ||
                !entries.TryGetValue(id, out var entry) || entry.Monitor != monitor ||
                entry.Original != display.Bounds.Size || entry.Output != new Size(width, height) ||
                x < 0 || x >= width || y < 0 || y >= height)
                throw new DesktopApiError("invalid_request", "Invalid capture or image coordinates.");

            static int Map(int pixel, int source, int output) => (int)((2L * pixel + 1) * source / (2L * output));
            return new Point(display.X + entry.Crop.X + Map(x, entry.Crop.Width, width),
                             display.Y + entry.Crop.Y + Map(y, entry.Crop.Height, height));
        }
    }
}
