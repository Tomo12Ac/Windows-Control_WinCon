#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace WinCon;

// POST /app for WinCon V1 (launch only), integrated with the host: request
// recording and duplicate prevention go through the shared MutationHistory
// (via ExecuteAsync) and responses use ApiReply.
internal sealed class AppEndpoints
{
    private const int MaxRequestBodyBytes = 64 * 1024;
    private const int MaxRequestIdLength = 128;

    private readonly string _defaultCwd;
    private readonly MutationHistory _history;

    public AppEndpoints(string installation, MutationHistory history)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _defaultCwd = Path.GetFullPath(Path.Combine(installation, "Work"));
    }

    public void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/app", (Delegate)LaunchAsync);

    private async Task<IResult> LaunchAsync(HttpContext context)
    {
        byte[] bodyBytes;
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[8192];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer)) > 0)
            {
                if (ms.Length + read > MaxRequestBodyBytes)
                    return ApiReply.Failure(context, "invalid_request", "Request body too large.");
                ms.Write(buffer, 0, read);
            }
            bodyBytes = ms.ToArray();
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(bodyBytes),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ApiReply.Failure(context, "invalid_request", "Invalid JSON.");
        }
        if (root.ValueKind != JsonValueKind.Object)
            return ApiReply.Failure(context, "invalid_request", "Expected a JSON object.");

        if (!ReadString(root, "target", out var target) || string.IsNullOrWhiteSpace(target))
            return ApiReply.Failure(context, "invalid_request", "Invalid target.");
        if (!ReadString(root, "cwd", out var cwd))
            return ApiReply.Failure(context, "invalid_request", "Invalid cwd.");
        if (!ReadString(root, "client_request_id", out var requestId))
            return ApiReply.Failure(context, "invalid_request", "Invalid client_request_id.");
        if (requestId is not null &&
            (requestId.Length == 0 || requestId.Length > MaxRequestIdLength))
            return ApiReply.Failure(context, "invalid_request", "Invalid client_request_id.");

        var args = new List<string>();
        if (root.TryGetProperty("args", out var argsElement) &&
            argsElement.ValueKind != JsonValueKind.Null)
        {
            if (argsElement.ValueKind != JsonValueKind.Array)
                return ApiReply.Failure(context, "invalid_request", "args must be an array of strings.");
            foreach (var item in argsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    return ApiReply.Failure(context, "invalid_request", "args must be an array of strings.");
                args.Add(item.GetString()!);
            }
        }

        cwd ??= _defaultCwd;
        if (!Path.IsPathFullyQualified(cwd))
            return ApiReply.Failure(context, "invalid_request", "cwd must be absolute.");
        try { cwd = Path.GetFullPath(cwd); }
        catch (ArgumentException)
        {
            return ApiReply.Failure(context, "invalid_request", "Invalid cwd.");
        }
        if (!Directory.Exists(cwd))
            return ApiReply.Failure(context, "not_found", "Working directory not found.");

        string fileName = target!;
        if (!Path.IsPathFullyQualified(fileName))
        {
            string? found = ResolveFromPath(fileName);
            if (found is null)
                return ApiReply.Failure(context, "not_found", "Target not found.");
            fileName = found;
        }
        else if (!File.Exists(fileName))
        {
            return ApiReply.Failure(context, "not_found", "Target not found.");
        }

        string fingerprint = ComputeFingerprint(bodyBytes);
        string resolvedFile = fileName;
        string resolvedCwd = cwd;
        return await _history.ExecuteAsync(context, "/app", requestId,
            () => Task.FromResult(StartProcess(context, resolvedFile, resolvedCwd, args, requestId)),
            fingerprint);
    }

    private static IResult StartProcess(HttpContext context, string fileName,
        string cwd, List<string> args, string? requestId)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = cwd,
            UseShellExecute = false,
        };
        foreach (string a in args) startInfo.ArgumentList.Add(a);

        try
        {
            using var process = Process.Start(startInfo);
            return process is null
                ? ApiReply.Success(new
                {
                    // Handed to an already-running instance; no new process
                    // was created (per the plan: success, null id, reused).
                    process_id = (int?)null,
                    reused = true,
                    client_request_id = requestId
                })
                : ApiReply.Success(new
                {
                    process_id = (int?)process.Id,
                    reused = false,
                    client_request_id = requestId
                });
        }
        catch (Win32Exception e) when (e.NativeErrorCode is 740 or 1223)
        {
            // 740: elevation is required. 1223: the elevation prompt was
            // cancelled. Apps that require elevation are out of scope in V1.
            return ApiReply.Failure(context, "not_supported", "The application requires elevation.");
        }
        catch (Win32Exception e) when (e.NativeErrorCode is 2 or 3)
        {
            return ApiReply.Failure(context, "not_found", "Target not found.");
        }
        catch (Win32Exception)
        {
            return ApiReply.Failure(context, "internal", "Application launch failed.");
        }
        catch (InvalidOperationException)
        {
            return ApiReply.Failure(context, "internal", "Application launch failed.");
        }
    }

    private static string? ResolveFromPath(string name)
    {
        // If the name already carries an extension, try it as-is first;
        // otherwise also try the standard executable extensions.
        var candidates = new List<string> { name };
        if (!Path.HasExtension(name))
            candidates.AddRange(new[] { name + ".exe", name + ".com", name + ".bat", name + ".cmd" });
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator))
        {
            string d = dir.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(d)) continue;
            foreach (string candidate in candidates)
            {
                string full = Path.Combine(d, candidate);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    private static bool ReadString(JsonElement root, string name, out string? result)
    {
        result = null;
        if (!root.TryGetProperty(name, out var e) || e.ValueKind == JsonValueKind.Null)
            return true;
        if (e.ValueKind != JsonValueKind.String) return false;
        result = e.GetString();
        return true;
    }

    private static string ComputeFingerprint(byte[] bodyBytes)
    {
        using var doc = JsonDocument.Parse(bodyBytes);
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
            WriteCanonical(writer, doc.RootElement);
        return Convert.ToHexString(SHA256.HashData(ms.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var p in element.EnumerateObject()
                             .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(p.Name);
                    WriteCanonical(writer, p.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
