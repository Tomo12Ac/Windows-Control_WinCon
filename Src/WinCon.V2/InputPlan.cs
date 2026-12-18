using System.Drawing;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Primitives;

namespace WinCon;

internal sealed record InputPlan(bool Sequence, InputStep[] Steps, ScreenRequest? Capture, long DelayMs)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly JsonSerializerOptions V1Json = new(JsonSerializerDefaults.Web)
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static DesktopApiError Invalid() => new("invalid_request", "Invalid input request.");

    public static string Fingerprint(JsonElement root)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes)) Write(writer, root);
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));

        static void Write(Utf8JsonWriter writer, JsonElement node)
        {
            switch (node.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var p in node.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(p.Name);
                        Write(writer, p.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in node.EnumerateArray()) Write(writer, item);
                    writer.WriteEndArray();
                    break;
                default: node.WriteTo(writer); break;
            }
        }
    }

    public static string? Text(JsonElement node, string key)
    {
        if (!node.TryGetProperty(key, out var value)) return null;
        return value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString() : throw Invalid();
    }

    public static InputPlan Parse(JsonElement root, DisplayLayout layout, V2Settings settings, bool legacy)
    {
        bool sequence = Text(root, "op") == "sequence";
        InputStep[] steps;
        if (sequence)
        {
            if (root.EnumerateObject().Any(p => p.Name is not ("op" or "steps" or "capture_id" or "monitor" or
                "width" or "height" or "layout_fingerprint" or "client_request_id" or "post_capture")) ||
                !root.TryGetProperty("steps", out var array) || array.ValueKind != JsonValueKind.Array ||
                array.GetArrayLength() < 1 || array.GetArrayLength() > settings.InputSequenceMaxSteps)
                throw Invalid();
            var defaults = root.Deserialize<InputRequest>(Json)!;
            var shared = Text(root, "capture_id");
            steps = array.EnumerateArray().Select(item => ParseStep(item, defaults, shared)).ToArray();
        }
        else steps = [ParseStep(root, null, null, legacy)];

        if (!root.TryGetProperty("post_capture", out var post)) return new(sequence, steps, null, 0);
        if (post.ValueKind != JsonValueKind.Object) throw Invalid();
        Dictionary<string, StringValues> query = new(StringComparer.Ordinal);
        long delay = 0;
        foreach (var field in post.EnumerateObject())
        {
            var value = field.Value;
            if (field.Name == "delay_seconds")
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var seconds) ||
                    seconds < 0 || seconds > settings.PostCaptureMaxDelaySeconds || seconds * 1000 % 1 != 0)
                    throw Invalid();
                delay = (long)(seconds * 1000);
                continue;
            }
            query[field.Name] = field.Name switch
            {
                "format" when value.ValueKind == JsonValueKind.String => value.GetString(),
                "keep_aspect" when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ when value.ValueKind == JsonValueKind.Number => value.GetRawText(),
                _ => throw Invalid()
            };
        }
        return new(sequence, steps, ScreenRequest.Parse(new QueryCollection(query), layout), delay);
    }

    private static InputStep ParseStep(JsonElement item, InputRequest? defaults, string? shared, bool legacy = false)
    {
        if (item.ValueKind != JsonValueKind.Object || defaults != null &&
            (item.TryGetProperty("client_request_id", out _) || item.TryGetProperty("post_capture", out _)) ||
            item.TryGetProperty("steps", out _)) throw Invalid();
        var r = item.Deserialize<InputRequest>(legacy ? V1Json : Json) ?? throw Invalid();
        string? id = Text(item, "capture_id");
        if (r.Op is "key" or "text")
        {
            if (id != null) throw Invalid();
            if (r.Op == "key") DesktopInput.ValidateKeys(r.Keys);
            else if (r.Text == null || r.Mode is not (null or "direct" or "clipboard")) throw Invalid();
            return new(r, null, Point.Empty);
        }
        if (r.Op is not ("move" or "click" or "tap" or "drag" or "swipe" or "scroll" or
            "horizontal_scroll" or "move_relative")) throw Invalid();
        if (id != null && defaults != null && id != shared &&
            (r.Monitor == null || r.Width == null || r.Height == null || r.LayoutFingerprint == null)) throw Invalid();
        r = r with { Monitor = r.Monitor ?? defaults?.Monitor, Width = r.Width ?? defaults?.Width,
            Height = r.Height ?? defaults?.Height, LayoutFingerprint = r.LayoutFingerprint ?? defaults?.LayoutFingerprint };
        id ??= shared;
        if (r.LayoutFingerprint == null) throw Invalid();
        if (r.Op == "move_relative")
        {
            static int Offset(JsonElement obj, string key) =>
                obj.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int i)
                    ? i : throw Invalid();
            return new(r, id, new Point(Offset(item, "dx"), Offset(item, "dy")));
        }
        if (r.Op is "click" or "tap" or "drag" or "swipe") DesktopInput.ValidateButton(r.Button);
        if (r.Op is "click" or "tap" && (r.Count < 1 || r.IntervalMs < 0)) throw Invalid();
        if (r.Op is "scroll" or "horizontal_scroll" && r.Delta is null or 0) throw Invalid();
        return new(r, id, Point.Empty);
    }
}

internal sealed record InputStep(InputRequest Request, string? CaptureId, Point Offset)
{
    public (InputRequest Action, Point Delta) Resolve(DisplayLayout layout, CaptureHistory history)
    {
        var r = Request;
        if (r.Op is "key" or "text") return (r, Point.Empty);
        if (r.LayoutFingerprint != layout.Fingerprint) throw InputPlan.Invalid();
        if (r.Op == "move_relative" && CaptureId == null) return (r, Offset);
        if (r.Monitor is not int number || r.Width is not int width || r.Height is not int height)
            throw InputPlan.Invalid();
        var monitor = layout.Find(number);
        if (r.Op == "move_relative")
            return (r, history.Delta(layout, CaptureId!, r.LayoutFingerprint, number, width, height, Offset.X, Offset.Y));
        Point Map(int? x, int? y)
        {
            if (x == null || y == null) throw InputPlan.Invalid();
            var p = CaptureId == null
                ? layout.ToDesktop(number, width, height, r.LayoutFingerprint, x.Value, y.Value)
                : history.ToDesktop(layout, CaptureId, r.LayoutFingerprint, number, width, height, x.Value, y.Value);
            return new Point(p.X - monitor.X, p.Y - monitor.Y);
        }
        var from = Map(r.X, r.Y);
        var to = r.Op is "drag" or "swipe" ? Map(r.ToX, r.ToY) : Point.Empty;
        return (r with { Width = monitor.Width, Height = monitor.Height, X = from.X, Y = from.Y,
            ToX = to.X, ToY = to.Y }, Point.Empty);
    }
}
