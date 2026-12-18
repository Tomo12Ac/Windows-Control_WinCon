using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace WinCon;

internal sealed class AppFailure(string code, string message, object? details = null) : Exception(message)
{
    public object? Details => details;
    public string Code => code;
    public IResult Reply(HttpContext context) => ApiReply.Failure(context, Code, Message, data: Details);
    public static AppFailure Missing() => new("not_found", "Target no longer exists or does not match.");
    public static AppFailure Invalid() => new("invalid_request", "Invalid app request.");
    public static AppFailure Denied() => new("forbidden", "Target is protected or inaccessible.");
}

internal sealed record AppRequest(string Op, int? ProcessId, string? StartedAt, string? ProcessName,
    string? Title, string? WindowId, string? ClientRequestId, int? X, int? Y, int? Width, int? Height,
    int TimeoutMs, string? Fingerprint, bool Elevate = false, string? Kind = null, string? Target = null,
    string[]? Args = null, string? Cwd = null)
{
    public const string Timestamp = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
    public bool Wait => Op is "wait_ready" or "wait_exit";
    public bool Mutates => !Wait && Op is not ("list" or "status");
    public static bool IsLaunchOrForce(string op) => op is "launch" or "launch_or_focus" or "force_close";

    public static async Task<AppRequest> ReadAsync(HttpContext ctx, int maximum, bool stage6)
    {
        if (ctx.Request.ContentLength > 1048576)
            throw AppFailure.Invalid();
        using var buffer = new MemoryStream();
        var block = new byte[8192];
        int size;
        while ((size = await ctx.Request.Body.ReadAsync(block, ctx.RequestAborted)) != 0)
        {
            if (buffer.Length + size > 1048576) throw AppFailure.Invalid();
            buffer.Write(block, 0, size);
        }
        using var doc = JsonDocument.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length),
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        var obj = doc.RootElement;
        if (obj.ValueKind != JsonValueKind.Object) throw AppFailure.Invalid();
        string? Text(string key, bool nullable = false)
        {
            if (!obj.TryGetProperty(key, out var v)) return null;
            if (nullable && v.ValueKind == JsonValueKind.Null) return null;
            if (v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString()))
                throw AppFailure.Invalid();
            return v.GetString();
        }
        int? Number(string key)
        {
            if (!obj.TryGetProperty(key, out var v)) return null;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var i)) throw AppFailure.Invalid();
            return i;
        }

        var op = Text("op") ?? "launch";
        if (stage6 && IsLaunchOrForce(op))
        {
            var requestId = Text("client_request_id", nullable: op == "launch");
            if (requestId?.Length > 128) throw AppFailure.Invalid();
            bool elevate = false;
            if (op == "force_close")
            {
                int? forcePid = Number("process_id");
                string? forceStarted = Text("started_at");
                if (obj.EnumerateObject().Any(p => p.Name is not ("op" or "process_id" or "started_at" or "client_request_id"))
                    || forcePid is not > 0 || !ValidTimestamp(forceStarted))
                    throw AppFailure.Invalid();
                return new(op, forcePid, forceStarted, null, null, null, requestId, null, null, null, null,
                    maximum, FingerprintFor(obj, requestId));
            }
            string? kind = Text("kind");
            string target = Text("target") ?? throw AppFailure.Invalid();
            string? cwd = Text("cwd", nullable: true);
            ValidateLaunch(obj, op, kind, target, cwd);
            if (obj.TryGetProperty("elevate", out var flag))
                elevate = flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? flag.GetBoolean() : throw AppFailure.Invalid();
            string[]? args = obj.TryGetProperty("args", out var list) &&
                list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(a => a.GetString()!).ToArray() : null;
            return new(op, null, null, null, null, null, requestId, null, null, null, null,
                maximum, FingerprintFor(obj, requestId), elevate, kind, target, args, cwd);
        }
        if (op == "launch" && Text("target") is null) throw AppFailure.Invalid();
        if (op is "launch" or "launch_or_focus")
            throw new AppFailure("not_supported", "Launch is unavailable in the development build.");
        if (op is not ("list" or "status" or "wait_ready" or "wait_exit" or "close" or "focus" or
            "minimize" or "maximize" or "restore" or "move_window" or "resize_window")) throw AppFailure.Invalid();
        bool wait = op is "wait_ready" or "wait_exit";
        bool change = !wait && op is not ("list" or "status");
        foreach (var p in obj.EnumerateObject())
        {
            bool valid = p.Name switch
            {
                "op" or "title" or "process_name" => true,
                "process_id" or "started_at" => op != "list",
                "window_id" => op != "list" && !wait,
                "client_request_id" => change,
                "x" or "y" => op == "move_window",
                "width" or "height" => op == "resize_window",
                "timeout_ms" => wait,
                _ => false
            };
            if (!valid) throw AppFailure.Invalid();
        }
        var pid = Number("process_id");
        var name = Text("process_name");
        var title = Text("title");
        var window = Text("window_id");
        var started = Text("started_at");
        int selectors = (pid.HasValue ? 1 : 0) + (title != null ? 1 : 0) +
                        (window != null ? 1 : 0) + (name != null ? 1 : 0);
        if (pid <= 0 || selectors > 1 || (op != "list" && selectors != 1) ||
            (change && pid.HasValue && started is null) ||
            (started != null && (!pid.HasValue || !ValidTimestamp(started))))
            throw AppFailure.Invalid();
        var id = Text("client_request_id");
        var timeout = Number("timeout_ms") ?? maximum;
        int? x = Number("x"), y = Number("y"), w = Number("width"), h = Number("height");
        if (id?.Length > 128 || timeout < 0 || timeout > maximum ||
            (op == "move_window" && (x is null || y is null)) ||
            (op == "resize_window" && (w is not > 0 || h is not > 0))) throw AppFailure.Invalid();

        return new(op, pid, started, name, title, window, id, x, y, w, h, timeout, FingerprintFor(obj, id));
    }

    private static bool ValidTimestamp(string? value) => DateTime.TryParseExact(value, Timestamp,
        CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _);

    private static void ValidateLaunch(JsonElement obj, string op, string? kind, string target, string? cwd)
    {
        bool focus = op == "launch_or_focus";
        if (kind is not (null or "executable" or "shortcut" or "file" or "folder" or "uri" or "aumid") ||
            (focus && kind is not ("executable" or "shortcut" or "aumid")) || target.Contains('\0'))
            throw AppFailure.Invalid();
        foreach (var property in obj.EnumerateObject())
        {
            if (property.Name is "op" or "target" or "kind" or "client_request_id" or "elevate") continue;
            if (property.Name is "args" or "cwd" && kind is null or "executable") continue;
            throw AppFailure.Invalid();
        }

        if (cwd != null && (cwd.Contains('\0') || !Path.IsPathFullyQualified(cwd))) throw AppFailure.Invalid();
        if (obj.TryGetProperty("args", out var args) && args.ValueKind != JsonValueKind.Null &&
            (args.ValueKind != JsonValueKind.Array ||
                args.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.String || a.GetString()!.Contains('\0'))))
            throw AppFailure.Invalid();
        if (kind is "file" or "folder" or "shortcut" && !Path.IsPathFullyQualified(target))
            throw AppFailure.Invalid();
        if (kind == "shortcut" && !target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            throw AppFailure.Invalid();
        if (kind == "uri" && (Path.IsPathFullyQualified(target) ||
            !Uri.TryCreate(target, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString()))
            throw AppFailure.Invalid();
    }

    private static string? FingerprintFor(JsonElement obj, string? id)
    {
        if (id == null) return null;
        // Only the top level is an object. Preserve argument order when writing the array.
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            foreach (var p in obj.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                p.WriteTo(writer);
            writer.WriteEndObject();
        }
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
    }
}
