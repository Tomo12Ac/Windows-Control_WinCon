using System.Globalization;
using System.Text.Json;

namespace WinCon;

internal sealed class DesktopEndpoints(WinConSettings settings, MutationHistory history,
    Func<string> sessionState, Func<DisplayLayout> readLayout) : IAsyncDisposable
{
    private readonly SemaphoreSlim operation = new(1);
    private readonly UiWorker worker = new();

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/screen/monitors", (Delegate)MonitorsAsync);
        routes.MapGet("/screen", (Delegate)ScreenAsync);
        routes.MapPost("/ui", (Delegate)UiAsync);
        routes.MapPost("/input", (Delegate)InputAsync);
    }

    private Task<IResult> MonitorsAsync(HttpContext context) => InDesktopAsync(context, () =>
    {
        var layout = readLayout();
        return Task.FromResult(ApiReply.Success(new
        {
            LayoutFingerprint = layout.Fingerprint,
            Monitors = layout.Monitors.Select(monitor => new
            {
                monitor.Monitor, monitor.X, monitor.Y, monitor.Width, monitor.Height, monitor.Primary, monitor.Dpi
            })
        }));
    });

    private Task<IResult> ScreenAsync(HttpContext context) => InDesktopAsync(context, () =>
    {
        var values = context.Request.Query["monitor"];
        if (values.Count != 1 || !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return Task.FromResult(ApiReply.Failure(context, "invalid_request", "A monitor number is required."));

        var layout = readLayout();
        var monitor = layout.Find(number);
        var capturedAt = DateTimeOffset.UtcNow;
        var png = DisplayLayout.Capture(monitor);
        RequireSameLayout(layout);
        var headers = context.Response.Headers;
        headers["X-MuseControl-Monitor"] = monitor.Monitor.ToString(CultureInfo.InvariantCulture);
        headers["X-MuseControl-Width"] = monitor.Width.ToString(CultureInfo.InvariantCulture);
        headers["X-MuseControl-Height"] = monitor.Height.ToString(CultureInfo.InvariantCulture);
        headers["X-MuseControl-Captured-At"] = capturedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        headers["X-MuseControl-Layout-Fingerprint"] = layout.Fingerprint;
        return Task.FromResult(Results.File(png, "image/png"));
    });

    private Task<IResult> UiAsync(HttpContext context) => InDesktopAsync(context, async () =>
    {
        UiBody? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<UiBody>(context.RequestAborted);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return ApiReply.Failure(context, "invalid_request", "Malformed UI request.");
        }
        if (request is null || (request.Pid is null) == string.IsNullOrWhiteSpace(request.Title) ||
            request.Pid is <= 0 || (request.Title is not null && string.IsNullOrWhiteSpace(request.Title)))
            return ApiReply.Failure(context, "invalid_request", "Specify either a positive pid or a nonempty title.");
        var layout = readLayout();
        if (layout.Monitors.Length == 0)
            return ApiReply.Failure(context, "internal", "The monitor layout is empty.");
        var query = new UiQuery(request.Pid, request.Title, layout.Monitors, layout.Fingerprint,
            settings.UiElementLimit, settings.UiDepthLimit, settings.UiTimeoutSeconds);
        var data = await worker.QueryAsync(query, context.RequestAborted);
        RequireSameLayout(layout);
        return ApiReply.Success(data);
    });

    private async Task<IResult> InputAsync(HttpContext context)
    {
        if (sessionState() != "ready")
            return ApiReply.Failure(context, "locked", "The interactive session is not ready.");
        InputRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<InputRequest>(context.RequestAborted);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return ApiReply.Failure(context, "invalid_request", "Malformed input request.");
        }
        if (request is null)
            return ApiReply.Failure(context, "invalid_request", "An input request is required.");

        return await history.ExecuteAsync(context, "/input", request.ClientRequestId,
            () => InDesktopAsync(context, async () =>
            {
                await DesktopInput.ExecuteAsync(request, readLayout, context.RequestAborted);
                return ApiReply.Success(new { Sent = true });
            }));
    }

    private async Task<IResult> InDesktopAsync(HttpContext context, Func<Task<IResult>> execute)
    {
        if (sessionState() != "ready")
            return ApiReply.Failure(context, "locked", "The interactive session is not ready.");
        if (!operation.Wait(0))
            return ApiReply.Failure(context, "busy", "Another desktop operation is active.");
        try
        {
            return await execute();
        }
        catch (DesktopApiError error)
        {
            return ApiReply.Failure(context, error.Code, error.Message, data: error.DataPayload);
        }
        finally
        {
            operation.Release();
        }
    }

    private void RequireSameLayout(DisplayLayout expected)
    {
        if (sessionState() != "ready")
            throw new DesktopApiError("locked", "The interactive session is not ready.");
        if (!string.Equals(expected.Fingerprint, readLayout().Fingerprint, StringComparison.Ordinal))
            throw new DesktopApiError("busy", "The monitor layout changed during the operation.");
    }

    public async ValueTask DisposeAsync()
    {
        await worker.DisposeAsync();
        operation.Dispose();
    }

    private sealed record UiBody(int? Pid, string? Title);
}
