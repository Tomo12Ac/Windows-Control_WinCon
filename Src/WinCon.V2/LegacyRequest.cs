using System.Text.Json;

namespace WinCon;

// V1 used case-insensitive JSON property names and ignored unknown fields.
// Only normalize top-level V1 calls. In particular, a batch item or a V2 option stays strict.
internal static class LegacyRequest
{
    public static string? Operation(JsonElement root)
    {
        if (!root.TryGetProperty("op", out var op))
        {
            foreach (var field in root.EnumerateObject())
                if (field.Name.Equals("op", StringComparison.OrdinalIgnoreCase)) { op = field.Value; break; }
        }
        return op.ValueKind == JsonValueKind.String ? op.GetString() : null;
    }

    public static JsonElement Select(JsonElement root, params ReadOnlySpan<string> fields)
    {
        bool canonical = true;
        foreach (var field in root.EnumerateObject())
            if (!fields.Contains(field.Name)) { canonical = false; break; }
        if (canonical) return root;

        var normalized = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in root.EnumerateObject())
        {
            var key = p.Name.ToLowerInvariant();
            if (fields.Contains(key) && !normalized.TryAdd(key, p.Value)) throw new JsonException();
        }
        return JsonSerializer.SerializeToElement(normalized);
    }
}
