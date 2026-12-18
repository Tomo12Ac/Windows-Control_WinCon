using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinCon;

internal sealed partial record UiQuery
{
    public UiFilter? Filter { get; init; }
}

internal sealed partial record UiNode
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Matched { get; set; }
}

internal sealed record UiFilter(string? Text, string? Role, bool? Clickable)
{
    internal static UiFilter? Parse(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined) return null;
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException();
        string? text = null, role = null;
        bool? clickable = null;
        foreach (var p in value.EnumerateObject())
        {
            switch (p.Name)
            {
                case "text": text = NonBlank(p.Value); break;
                case "role": role = NonBlank(p.Value); break;
                case "clickable" when p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    clickable = p.Value.GetBoolean();
                    break;
                default: throw new JsonException();
            }
        }
        if (text == null && role == null && clickable == null) throw new JsonException();
        return new(text, role, clickable);

        static string NonBlank(JsonElement element) =>
            element.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(element.GetString())
                ? element.GetString()! : throw new JsonException();
    }

    // Each worker request owns its tree. Prune it before serializing to the host.
    internal (int Returned, int Matched) Apply(List<UiNode> roots)
    {
        int returned = 0, matched = 0;
        bool Remove(UiNode node)
        {
            node.Children.RemoveAll(Remove);
            bool hit = (Clickable == null || Clickable == node.Clickable) &&
                (Role == null || Role.Equals(node.Role, StringComparison.OrdinalIgnoreCase)) &&
                (Text == null || node.Text.Contains(Text, StringComparison.OrdinalIgnoreCase));
            if (!hit && node.Children.Count == 0) return true;
            node.Matched = hit;
            if (hit) matched++;
            returned++;
            return false;
        }
        roots.RemoveAll(Remove);
        return (returned, matched);
    }
}

internal sealed class UiEndpoint(WinConSettings settings, UiWorker worker, SemaphoreSlim desktop,
    Func<DisplayLayout> readLayout, CaptureHistory captures)
{
    private sealed record Request(int? Pid, string? Title, JsonElement Filter);
    private static readonly JsonSerializerOptions RequestOptions = new(JsonSerializerDefaults.Web)
        { AllowDuplicateProperties = false };
    private static readonly JsonSerializerOptions ResponseOptions = new() { MaxDepth = 128 };

    public async Task<IResult> HandleAsync(HttpContext context)
    {
        if (WindowsSession.GetState() != "ready")
            return ApiReply.Failure(context, "locked", "The interactive session is not ready.");
        Request? request;
        UiFilter? filter;
        try
        {
            request = await context.Request.ReadFromJsonAsync<Request>(RequestOptions, context.RequestAborted);
            if (request == null || (request.Pid == null) == string.IsNullOrWhiteSpace(request.Title) ||
                request.Pid is <= 0 || request.Title != null && string.IsNullOrWhiteSpace(request.Title))
                return ApiReply.Failure(context, "invalid_request", "Specify either a positive pid or a nonempty title.");
            filter = UiFilter.Parse(request.Filter);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return ApiReply.Failure(context, "invalid_request", "Malformed UI request or filter.");
        }

        if (!desktop.Wait(0)) return ApiReply.Failure(context, "busy", "Another desktop operation is active.");
        try
        {
            var layout = readLayout();
            captures.Observe(layout);
            if (layout.Monitors.Length == 0)
                return ApiReply.Failure(context, "internal", "The monitor layout is empty.");
            var query = new UiQuery(request.Pid, request.Title, layout.Monitors, layout.Fingerprint,
                settings.UiElementLimit, settings.UiDepthLimit, settings.UiTimeoutSeconds) { Filter = filter };
            var data = await worker.QueryAsync(query, context.RequestAborted);
            if (WindowsSession.GetState() != "ready")
                return ApiReply.Failure(context, "locked", "The interactive session is not ready.");
            var current = readLayout();
            captures.Observe(current);
            if (layout.Fingerprint != current.Fingerprint)
                return ApiReply.Failure(context, "busy", "The monitor layout changed during the operation.");
            return Results.Json(new { ok = true, data }, ResponseOptions);
        }
        catch (DesktopApiError error)
        {
            return ApiReply.Failure(context, error.Code, error.Message, data: error.DataPayload);
        }
        finally { desktop.Release(); }
    }
}
