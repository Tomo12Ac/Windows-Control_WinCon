using System.Drawing;
using System.Text.Json;

namespace WinCon;

internal sealed class InputEndpoints(V2Settings settings, MutationHistory history, SemaphoreSlim desktop,
    SemaphoreSlim slots, CaptureHistory captures, ScreenEndpoints screens, Func<DisplayLayout> readLayout,
    CancellationToken stopping)
{
    private readonly DesktopInput.Controller device = new();

    public async Task HandleAsync(HttpContext ctx)
    {
        bool counted = false;
        try
        {
            using var body = await JsonDocument.ParseAsync(ctx.Request.Body,
                new JsonDocumentOptions { AllowDuplicateProperties = false }, ctx.RequestAborted);
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InputPlan.Invalid();
            bool legacy = LegacyRequest.Operation(root) is ("key" or "text" or "move" or "click" or
                "tap" or "drag" or "swipe" or "scroll") && !root.TryGetProperty("capture_id", out _) &&
                !root.TryGetProperty("post_capture", out _);
            if (legacy)
                root = LegacyRequest.Select(root, "op", "monitor", "width", "height", "layout_fingerprint",
                    "x", "y", "to_x", "to_y", "button", "count", "interval_ms", "delta", "keys", "text",
                    "mode", "client_request_id");
            var op = InputPlan.Text(root, "op") ?? throw InputPlan.Invalid();
            if (op is "cursor_position" or "release_all" && root.EnumerateObject().Count() != 1)
                throw InputPlan.Invalid();

            IResult reply;
            if (op == "release_all") reply = Release(ctx);
            else if (!(counted = slots.Wait(0)))
                reply = ApiReply.Failure(ctx, "busy", "Concurrent request limit reached.");
            else if (op == "cursor_position") reply = Cursor(ctx);
            else
            {
                var id = root.TryGetProperty("client_request_id", out var value) && value.ValueKind == JsonValueKind.Null
                    ? null : InputPlan.Text(root, "client_request_id");
                reply = await history.ExecuteAsync(ctx, "/input", id, () => RunAsync(ctx, root, op == "sequence", legacy),
                    legacy || id == null ? null : InputPlan.Fingerprint(root));
            }
            await reply.ExecuteAsync(ctx);
        }
        catch (JsonException) when (!ctx.Response.HasStarted)
        {
            await ApiReply.Failure(ctx, "invalid_request", "Invalid input JSON.").ExecuteAsync(ctx);
        }
        catch (DesktopApiError e) when (!ctx.Response.HasStarted)
        {
            await ApiReply.Failure(ctx, e.Code, e.Message, data: e.DataPayload).ExecuteAsync(ctx);
        }
        finally { if (counted) slots.Release(); }
    }

    private IResult Release(HttpContext ctx)
    {
        var result = device.ReleaseAll(true);
        if (result.RemainingCount == 0) return ApiReply.Success(result);
        return ApiReply.Failure(ctx, WindowsSession.GetState() == "ready" ? "internal" : "locked",
            "Some input could not be released.", false, result);
    }

    private static void Ready()
    {
        if (WindowsSession.GetState() != "ready")
            throw new DesktopApiError("locked", "The interactive session is not ready.");
    }

    private DisplayLayout Read(DisplayLayout? expected = null)
    {
        Ready();
        var layout = readLayout();
        captures.Observe(layout);
        if (expected != null && layout.Fingerprint != expected.Fingerprint)
            throw new DesktopApiError("busy", "The display layout changed.");
        return layout;
    }

    private IResult Cursor(HttpContext ctx)
    {
        Ready();
        if (!desktop.Wait(0)) return ApiReply.Failure(ctx, "busy", "Another desktop operation is active.");
        try
        {
            var layout = Read();
            var point = device.Cursor();
            Read(layout);
            var m = layout.Monitors.FirstOrDefault(m => m.Bounds.Contains(point))
                ?? throw new DesktopApiError("busy", "Cursor is outside the display layout.");
            return ApiReply.Success(new { m.Monitor, m.Width, m.Height, X = point.X - m.X, Y = point.Y - m.Y,
                LayoutFingerprint = layout.Fingerprint });
        }
        finally { desktop.Release(); }
    }

    private void Preflight(InputPlan plan, DisplayLayout layout)
    {
        Point? position = null;
        foreach (var step in plan.Steps)
        {
            var (r, delta) = step.Resolve(layout, captures);
            if (r.Op == "move_relative")
                position = DesktopInput.Controller.Relative(layout, position ?? device.Cursor(), delta);
            else if (r.Op is not ("key" or "text"))
            {
                var m = layout.Find(r.Monitor!.Value);
                bool drag = r.Op is "drag" or "swipe";
                position = new Point(m.X + (drag ? r.ToX : r.X)!.Value, m.Y + (drag ? r.ToY : r.Y)!.Value);
            }
        }
    }

    private async Task<IResult> RunAsync(HttpContext ctx, JsonElement root, bool sequence, bool legacy)
    {
        using var interrupt = new CancellationTokenSource();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(interrupt.Token, ctx.RequestAborted, stopping);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        bool acquired = false, active = false;
        int completed = 0;
        int? failedIndex = null;
        try
        {
            Ready();
            if (!(acquired = desktop.Wait(0))) throw new DesktopApiError("busy", "Another desktop operation is active.");
            device.Begin(interrupt);
            active = true;
            var layout = Read();
            var plan = InputPlan.Parse(root, layout, settings, legacy);
            Preflight(plan, layout);
            if (sequence) deadline.CancelAfter(settings.InputSequenceTimeoutMs);
            long began = Environment.TickCount64;
            foreach (var step in plan.Steps)
            {
                failedIndex = completed;
                deadline.Token.ThrowIfCancellationRequested();
                var (action, delta) = step.Resolve(Read(layout), captures);
                await device.ExecuteAsync(action, delta, () => Read(layout), deadline.Token);
                completed++;
                failedIndex = null;
                if (sequence && Environment.TickCount64 - began >= settings.InputSequenceTimeoutMs)
                    throw new DesktopApiError("timeout", "Input sequence timed out.");
            }
            Dictionary<string, object> data = new() { ["sent"] = true };
            if (sequence) data["executed_count"] = completed;
            if (plan.Capture != null)
                data["post_capture"] = await CaptureAsync(layout, plan.Capture, plan.DelayMs, lifetime.Token);
            return ApiReply.Success(data);
        }
        catch (Exception error)
        {
            var e = error switch
            {
                JsonException => InputPlan.Invalid(),
                OperationCanceledException when interrupt.IsCancellationRequested =>
                    new DesktopApiError("busy", "release_all"),
                OperationCanceledException when lifetime.IsCancellationRequested =>
                    new DesktopApiError("busy", "Input was cancelled."),
                OperationCanceledException => new DesktopApiError("timeout", "Input sequence timed out."),
                DesktopApiError known => known,
                UnauthorizedAccessException => new DesktopApiError("forbidden", "Access denied."),
                _ => new DesktopApiError("internal", "Input failed.")
            };
            bool partial = active && device.Partial;
            Dictionary<string, object?> data = new();
            if (sequence)
            {
                data["executed_count"] = completed;
                data["failed_index"] = failedIndex;
                data["partial"] = partial;
            }
            if (e.Code == "busy") data["reason"] = e.Message;
            bool retry = e.Code is "busy" or "timeout" && !partial && completed == 0 && !interrupt.IsCancellationRequested;
            return ApiReply.Failure(ctx, e.Code, e.Message, retry, data.Count > 0 ? data : e.DataPayload);
        }
        finally
        {
            try { if (active) device.ReleaseAll(false); }
            finally { if (acquired) desktop.Release(); }
        }
    }

    private async Task<object> CaptureAsync(DisplayLayout layout, ScreenRequest capture, long delay,
        CancellationToken cancel)
    {
        try
        {
            while (delay > 0)
            {
                int chunk = (int)Math.Min(delay, int.MaxValue);
                await Task.Delay(chunk, cancel);
                delay -= chunk;
            }
            return screens.AfterInput(layout, capture, cancel);
        }
        catch (Exception error)
        {
            // A nested failure must not mark the already-sent mutation as failed.
            var e = error switch
            {
                DesktopApiError known => known,
                OperationCanceledException => new DesktopApiError("busy", "Post-capture cancelled."),
                UnauthorizedAccessException => new DesktopApiError("forbidden", "Access denied."),
                _ => new DesktopApiError("internal", "Post-capture failed.")
            };
            return new ApiFailure(false, new ApiError(e.Code, e.Message, false));
        }
    }
}
