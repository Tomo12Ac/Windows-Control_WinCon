using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace WinCon;

internal readonly record struct FileCall(JsonElement Json, bool Legacy = false)
{
    public static FileCall FromRequest(JsonElement root)
    {
        var op = LegacyRequest.Operation(root);
        var request = op switch
        {
            "list" when !root.TryGetProperty("offset", out _) && !root.TryGetProperty("limit", out _)
                => LegacyRequest.Select(root, "op", "path"),
            "info" => LegacyRequest.Select(root, "op", "path"),
            "read" => LegacyRequest.Select(root, "op", "path", "encoding"),
            "write" => LegacyRequest.Select(root, "op", "path", "text", "append", "client_request_id"),
            "delete" => LegacyRequest.Select(root, "op", "path", "recursive", "client_request_id"),
            "mkdir" => LegacyRequest.Select(root, "op", "path", "client_request_id"),
            "copy" or "move" => LegacyRequest.Select(root, "op", "path", "destination", "client_request_id"),
            _ => default
        };
        return request.ValueKind == JsonValueKind.Undefined ? new(root) : new(request, Legacy: true);
    }

    public static FileApiError Invalid(string message = "Invalid file request.") => new("invalid_request", message);
    public static FileApiError Denied() => new("forbidden", "The file operation is not allowed.");
    public static FileApiError Busy() => new("busy", "File operation in progress or target changed.");
    public static FileApiError Unsupported() => new("not_supported", "This option is not supported.");
    public static FileApiError Timeout() => new("timeout", "The file operation timed out.");
    public static FileApiError Error(Exception error)
    {
        if (error is FileApiError api) return api;
        if (error is JsonException or FormatException or OverflowException) return Invalid();
        if (error is UnauthorizedAccessException || (error is IOException && (error.HResult & 65535) == 5)) return Denied();
        if (error is OperationCanceledException) return Timeout();
        return WinConFileSystem.ErrorCode(error) switch
        {
            "busy" => Busy(), "not_found" => new("not_found", "File or directory not found."),
            "invalid_request" => Invalid(), _ => new("internal", "File operation failed.")
        };
    }

    public static ApiError Detail(FileApiError e) =>
        new(e.Code, e.Message, e.Retryable ?? e.Code is "busy" or "timeout");

    public bool Has(string name) => Json.TryGetProperty(name, out _);
    public string? Text(string name, bool empty = false, bool nullable = false)
    {
        if (!Json.TryGetProperty(name, out var value) || nullable && value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw Invalid();
        string text = value.GetString()!;
        if (!empty && string.IsNullOrWhiteSpace(text)) throw Invalid();
        return text;
    }
    public string Required(string key) => Text(key) ?? throw Invalid();
    public bool Flag(string key, bool fallback = false) => !Json.TryGetProperty(key, out var value)
        ? fallback : value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw Invalid();

    public long Long(string key, long fallback = 0, long min = 1, long max = long.MaxValue)
    {
        if (!Json.TryGetProperty(key, out var value)) return fallback;
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) && n >= min && n <= max
            ? n : throw Invalid();
    }
    public int Number(string key, int fallback, int max) => (int)Long(key, fallback, 1, max);

    public void Only(string names)
    {
        var allowed = names.Split(' ');
        if (Json.EnumerateObject().Any(p => !allowed.Contains(p.Name, StringComparer.Ordinal))) throw Invalid();
    }

    public string Op => Json.ValueKind == JsonValueKind.Object ? Required("op") : throw Invalid();
    public string? Id => Text("client_request_id", nullable: true) is { } id
        ? id.Length <= 128 ? id : throw Invalid() : null;
    public bool Archive => Op is "compress" or "extract";
    public bool Job => Flag("job", Archive);
    public bool Changes => Op is "batch" or "mkdir" or "write" or "delete" or "move" or "copy" or "recycle"
        || Op == "attributes" && Has("set") || Job;
    public int Deadline(V2Settings options) => Op is "search" or "search_text"
        ? Number("timeout_ms", options.SearchTimeoutSeconds * 1000, options.SearchTimeoutSeconds * 1000) : 0;

    // The batch envelope must contain only synchronous file operations. Argument
    // errors on a known operation still belong to that item when it runs.
    private static string OperationFields(string op, bool batchItem = false) => op switch
    {
        "list" => "offset limit",
        "info" or "mkdir" or "recycle" => "",
        "read" => "encoding", "write" => "text append", "delete" => "recursive",
        "copy" or "move" => "destination",
        "attributes" => "set", "read_range" => "offset length",
        "hash" => "algorithm job", "directory_size" => "job",
        "search" => "pattern recursive case_sensitive limit timeout_ms job entry_type",
        "search_text" => "pattern recursive case_sensitive limit timeout_ms job query",
        "extract" when !batchItem => "destination format job conflict password password_prompt",
        "compress" when !batchItem => "destination format job conflict password password_prompt level method dictionary_bytes word_size " +
            "solid_block_bytes threads memory_limit_bytes self_extract include_shared encryption encrypt_names " +
            "path_mode delete_source delete_verification archive_test",
        _ => throw Invalid()
    };

    public void Validate(V2Settings settings)
    {
        string op = Op;
        if (op == "batch")
        {
            Only("op items client_request_id");
            if (!Json.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
                items.GetArrayLength() < 1 || items.GetArrayLength() > settings.BatchMaxItems) throw Invalid();
            foreach (var element in items.EnumerateArray())
            {
                var item = new FileCall(element);
                _ = OperationFields(item.Op, batchItem: true);
                if (item.Has("job") || item.Has("client_request_id")) throw Invalid();
            }
            return;
        }
        _ = Required("path");
        Only("op path client_request_id " + OperationFields(op));
        if (Id != null && !Changes || Archive && !Job) throw Invalid();
        _ = Job;
        if (op == "list")
        {
            if (Has("offset") != Has("limit")) throw Invalid();
            _ = Long("offset", 0, 0, int.MaxValue);
            _ = Number("limit", 0, settings.FileListMaxPageSize);
        }
        if (op is "search" or "search_text")
        {
            _ = Deadline(settings);
            _ = Number("limit", settings.SearchResultLimit, settings.SearchResultLimit);
            _ = Flag("recursive", true);
            _ = Flag("case_sensitive");
            string pattern = Text("pattern") ?? (op == "search" ? throw Invalid() : "*");
            if (pattern.IndexOfAny(['/', '\\', '\0']) >= 0 ||
                Text("entry_type") is not (null or "file" or "directory" or "all")) throw Invalid();
            if (op == "search_text" && Text("query", true) is not { Length: > 0 }) throw Invalid();
        }
        if (op == "hash" && Text("algorithm") is not (null or "sha256")) throw Invalid();
        if (op == "read_range" && (!Has("offset") || !Has("length") ||
            Long("offset", 0, 0) > long.MaxValue - Number("length", 0, settings.ReadRangeMaxBytes))) throw Invalid();
        if (op == "attributes" && Has("set"))
        {
            var flags = Json.GetProperty("set");
            if (flags.ValueKind != JsonValueKind.Object || !flags.EnumerateObject().Any()) throw Invalid();
            new FileCall(flags).Only("read_only hidden system");
            foreach (var p in flags.EnumerateObject())
                if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
        }
    }

    // Keyed per process. Neither the password nor a stable hash of it is kept in the request store.
    private static readonly byte[] Secret = RandomNumberGenerator.GetBytes(32);
    public string? Fingerprint() => Id == null ? null : Convert.ToHexString(
        HMACSHA256.HashData(Secret, Encoding.UTF8.GetBytes(InputPlan.Fingerprint(Json))));
}
