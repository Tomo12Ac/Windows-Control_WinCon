using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;

namespace WinCon;

internal sealed class ScreenEndpoints(SemaphoreSlim desktop, CaptureHistory history,
    Func<DisplayLayout> readLayout, Action<DisplayMonitor, Bitmap> copyPixels)
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/screen", (HttpContext ctx) => Run(ctx, Capture));
        routes.MapGet("/screen/monitors", (HttpContext ctx) => Run(ctx, Monitors));
    }

    private IResult Run(HttpContext context, Func<HttpContext,DisplayLayout,IResult> handler)
    {
        if (WindowsSession.GetState() != "ready")
            return ApiReply.Failure(context, "locked", "The interactive session is not ready.");
        if (!desktop.Wait(0))
            return ApiReply.Failure(context, "busy", "Another desktop operation is active.");
        try
        {
            var layout = readLayout();
            history.Observe(layout);
            return handler(context, layout);
        }
        catch (DesktopApiError error)
        {
            return ApiReply.Failure(context, error.Code, error.Message, data: error.DataPayload);
        }
        finally { desktop.Release(); }
    }

    private static IResult Monitors(HttpContext context, DisplayLayout layout) => ApiReply.Success(new
    {
        LayoutFingerprint = layout.Fingerprint,
        Monitors = layout.Monitors.Select(m => new { m.Monitor, m.X, m.Y, m.Width, m.Height, m.Primary, m.Dpi })
    });

    private IResult Capture(HttpContext context, DisplayLayout layout)
    {
        var query = context.Request.Query;
        ScreenFrame frame;
        if (query.TryGetValue("capture_id", out var id))
        {
            if (id.Count != 1 || string.IsNullOrEmpty(id[0]) || query.Count != 2 ||
                !query.TryGetValue("monitor", out var number) || number.Count != 1 ||
                !int.TryParse(number[0], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                throw new DesktopApiError("invalid_request", "Specify only monitor and capture_id.");
            frame = history.GetImage(layout, index, id[0]!);
            CheckLayout(layout);
        }
        else frame = Take(layout, ScreenRequest.Parse(query, layout, allowLegacy: true), false, context.RequestAborted);

        var headers = context.Response.Headers;
        headers["X-MuseControl-Monitor"] = frame.Monitor.ToString(CultureInfo.InvariantCulture);
        headers["X-MuseControl-Width"] = frame.Width.ToString(CultureInfo.InvariantCulture);
        headers["X-MuseControl-Height"] = frame.Height.ToString(CultureInfo.InvariantCulture);
        headers["X-MuseControl-Captured-At"] = frame.CapturedAt;
        headers["X-MuseControl-Layout-Fingerprint"] = frame.LayoutFingerprint;
        headers["X-MuseControl-Capture-Id"] = frame.CaptureId;
        return Results.File(frame.Bytes, "image/" + frame.Format);
    }

    private void CheckLayout(DisplayLayout layout)
    {
        if (WindowsSession.GetState() != "ready")
            throw new DesktopApiError("locked", "The interactive session is not ready.");
        var current = readLayout();
        history.Observe(current);
        if (layout.Fingerprint != current.Fingerprint)
            throw new DesktopApiError("busy", "The monitor layout changed during capture.");
    }

    // Input already holds the desktop semaphore through the post-capture delay.
    public object AfterInput(DisplayLayout layout, ScreenRequest request, CancellationToken cancel)
    {
        CheckLayout(layout);
        var image = Take(layout, request, true, cancel);
        return new { Ok = true, Data = new { image.CaptureId, image.Monitor, image.Width,
            image.Height, image.LayoutFingerprint, image.CapturedAt, image.Format } };
    }

    private ScreenFrame Take(DisplayLayout layout, ScreenRequest request, bool retain, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var monitor = request.Monitor;
        var region = monitor with
        {
            X = monitor.X + request.Crop.X, Y = monitor.Y + request.Crop.Y,
            Width = request.Crop.Width, Height = request.Crop.Height
        };
        var capturedAt = DateTime.UtcNow;
        byte[] bytes;
        using (var source = new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb))
        {
            copyPixels(region, source);
            cancel.ThrowIfCancellationRequested();
            bytes = Encode(source, request);
        }

        CheckLayout(layout);
        cancel.ThrowIfCancellationRequested();
        return history.Add(layout, request, capturedAt.ToString("O", CultureInfo.InvariantCulture), bytes, retain);
    }

    private static byte[] Encode(Bitmap source, ScreenRequest request)
    {
        using var resized = request.Output == source.Size ? null :
            new Bitmap(request.Output.Width, request.Output.Height, PixelFormat.Format24bppRgb);
        if (resized != null)
        {
            using var graphics = Graphics.FromImage(resized);
            using var edges = new ImageAttributes();
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.Half;
            edges.SetWrapMode(WrapMode.TileFlipXY);
            graphics.DrawImage(source, new Rectangle(Point.Empty, request.Output), 0, 0,
                source.Width, source.Height, GraphicsUnit.Pixel, edges);
        }
        var target = resized ?? source;
        using var output = new MemoryStream();
        if (request.Jpeg)
        {
            var codec = ImageCodecInfo.GetImageEncoders().Single(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var options = new EncoderParameters(1);
            options.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)request.Quality);
            target.Save(output, codec, options);
        }
        else target.Save(output, ImageFormat.Png);
        return output.ToArray();
    }
}
