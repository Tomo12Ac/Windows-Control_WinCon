using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinCon;

internal enum NoticeResult { Accepted, Busy, Locked, Disabled }

internal sealed record Notice(string Title, string Body, string Mode, int Seconds);

internal sealed class NoticeEndpoint(MutationHistory history, Func<Notice, CancellationToken, Task<NoticeResult>> show)
{
    private sealed record Request(string? Title, string? Body, string? Mode,
        int? DurationSeconds, string? ClientRequestId);
    private static readonly JsonSerializerOptions Options = new()
    {
        AllowDuplicateProperties = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal async Task<IResult> HandleAsync(HttpContext context)
    {
        Request? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<Request>(context.Request.Body, Options, context.RequestAborted);
        }
        catch (JsonException) { return Invalid(context); }
        if (request == null || !Valid(request.Title) || !Valid(request.Body) ||
            request.ClientRequestId is { } id && (!Valid(id) || id.Length > 128))
            return Invalid(context);

        string mode = request.Mode ?? "windows";
        if (mode == "windows")
        {
            try
            {
                System.Xml.XmlConvert.VerifyXmlChars(request.Title!);
                System.Xml.XmlConvert.VerifyXmlChars(request.Body!);
            }
            catch (System.Xml.XmlException) { return Invalid(context); }
            if (request.DurationSeconds != null || request.Title!.Length > 63 || request.Body!.Length > 255)
                return ApiReply.Failure(context, "invalid_request",
                    "Windows notifications allow 63 title and 255 body UTF-16 units and no duration. Use popup for longer text.");
        }
        else if (mode != "popup" || request.DurationSeconds is < 0 or > 86400 ||
            request.Title!.Length > 256 || request.Body!.Length > 8192)
            return Invalid(context);

        var notice = new Notice(request.Title!, request.Body!, mode, mode == "popup" ? request.DurationSeconds ?? 10 : 0);
        string? fingerprint = request.ClientRequestId == null ? null :
            InputPlan.Fingerprint(JsonSerializer.SerializeToElement(notice));
        return await history.ExecuteAsync(context, "/notice", request.ClientRequestId, async () =>
        {
            var outcome = await show(notice, context.RequestAborted);
            return outcome switch
            {
                NoticeResult.Disabled => ApiReply.Unsupported(context, "Notifications are disabled in Windows."),
                NoticeResult.Locked => ApiReply.Failure(context, "locked", "The interactive session is not ready."),
                NoticeResult.Busy => ApiReply.Failure(context, "busy", "A popup is already open."),
                _ => ApiReply.Success(new { Accepted = true, Mode = mode })
            };
        }, fingerprint);
    }

    private static bool Valid(string? value) => !string.IsNullOrWhiteSpace(value) && !value.Contains('\0');
    private static IResult Invalid(HttpContext context) =>
        ApiReply.Failure(context, "invalid_request", "Invalid notification request.");
}
