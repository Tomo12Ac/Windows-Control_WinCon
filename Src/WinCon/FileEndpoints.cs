using System.Text;
using System.Text.Json;
using Microsoft.Net.Http.Headers;

namespace WinCon;

internal sealed class FileEndpoints(string installation, WinConSettings settings, MutationHistory history)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        AllowDuplicateProperties = false
    };

    private readonly WinConFileSystem files = new(installation, settings);
    private readonly FileOperationGate gate = new();
    private readonly SemaphoreSlim transfers = new(settings.FileTransferConcurrency);

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapPost("/file", (Delegate)FileAsync);
        routes.MapGet("/file/download", (Delegate)DownloadAsync);
        routes.MapPost("/file/upload", (Delegate)UploadAsync);
    }

    private async Task<IResult> FileAsync(HttpContext context)
    {
        try
        {
            var request = await JsonSerializer.DeserializeAsync<FileRequest>(context.Request.Body, JsonOptions,
                context.RequestAborted);
            if (request is null || string.IsNullOrWhiteSpace(request.Path))
                return ApiReply.Failure(context, "invalid_request", "op and path are required.");

            var mutable = request.Op is "write" or "delete" or "move" or "copy" or "mkdir";
            if (mutable)
            {
                return await history.ExecuteAsync(context, "/file", request.ClientRequestId,
                    () => WithFileErrorsAsync(context, () => RunFileAsync(context, request, mutable)));
            }
            return await RunFileAsync(context, request, mutable);
        }
        catch (JsonException)
        {
            return ApiReply.Failure(context, "invalid_request", "Malformed file request.");
        }
        catch (Exception error) when (IsFileError(error) && !context.Response.HasStarted)
        {
            return ToReply(context, error);
        }
    }

    private async Task<IResult> RunFileAsync(HttpContext context, FileRequest request, bool mutable)
    {
        var source = files.Resolve(request.Path!);
        if (mutable)
            files.Guard(source);
        var destination = request.Op is "move" or "copy"
            ? files.Resolve(RequireParameter(request.Destination, "destination"))
            : null;
        if (destination is not null)
            files.Guard(destination);
        var subtree = source.IsDirectory && request.Op is "move" or "copy" or "delete";
        var scopes = new List<FileScope> { new(source.Resolved, subtree, mutable) };
        if (destination is not null)
            scopes.Add(new FileScope(destination.Resolved, subtree, true));
        using var lease = await gate.EnterAsync([.. scopes], context.RequestAborted);
        if (lease is null)
            return ApiReply.Failure(context, "busy", "A file or directory operation overlaps this request.");
        source = Recheck(source, mutable);
        if (destination is not null)
            destination = Recheck(destination, mutable);

        switch (request.Op)
        {
            case "list":
                return ApiReply.Success(new { Entries = WinConFileSystem.List(source) });
            case "info":
                WinConFileSystem.RequireExists(source);
                return ApiReply.Success(WinConFileSystem.Info(source.Resolved));
            case "read":
            {
                var encoding = GetEncoding(request.Encoding);
                await WinConFileSystem.ReadTextAsync(source, encoding, detectBom: request.Encoding is null, context);
                return Results.Empty;
            }
            case "write":
            {
                var text = request.Text ?? throw new FileApiError("invalid_request", "text is required.");
                var written = await files.WriteAsync(source, text, request.Append, context.RequestAborted);
                return ApiReply.Success(new { BytesWritten = written });
            }
            case "delete":
                files.Delete(source, request.Recursive, context.RequestAborted);
                return ApiReply.Success(new { Path = source.Resolved });
            case "copy":
                await files.CopyAsync(source, destination!, context.RequestAborted);
                return ApiReply.Success(new { Path = destination!.Resolved });
            case "move":
                await files.MoveAsync(source, destination!, context.RequestAborted);
                return ApiReply.Success(new { Path = destination!.Resolved });
            case "mkdir":
                Directory.CreateDirectory(source.Resolved);
                return ApiReply.Success(new { Path = source.Resolved });
            default:
                return ApiReply.Failure(context, "invalid_request", "Unknown file operation.");
        }
    }

    private Task<IResult> UploadAsync(HttpContext context)
    {
        var ids = context.Request.Query["client_request_id"];
        if (ids.Count > 1)
            return Task.FromResult(ApiReply.Failure(context, "invalid_request", "Use one client_request_id."));
        return history.ExecuteAsync(context, "/file/upload", ids.Count == 0 ? null : ids[0], () =>
            WithFileErrorsAsync(context, () => RunUploadAsync(context)));
    }

    private async Task<IResult> RunUploadAsync(HttpContext context)
    {
        var request = context.Request;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
            !mediaType.MediaType.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) ||
            request.ContentLength is not { } length || length > settings.FileTransferBytes)
            return ApiReply.Failure(context, "invalid_request", "A supported Content-Length and application/octet-stream are required.");

        var path = files.Resolve(QueryPath(context));
        files.Guard(path);
        if (!transfers.Wait(0))
            return ApiReply.Failure(context, "busy", "The file transfer limit was reached.");
        try
        {
            using var lease = await gate.EnterAsync([new(path.Resolved, false, true)], context.RequestAborted);
            if (lease is null)
                return ApiReply.Failure(context, "busy", "A directory operation overlaps this upload.");
            path = Recheck(path, mutable: true);
            await files.UploadAsync(path, request.Body, length, context.RequestAborted);
            return ApiReply.Success(new { BytesWritten = length });
        }
        finally
        {
            transfers.Release();
        }
    }

    private async Task<IResult> DownloadAsync(HttpContext context)
    {
        if (!transfers.Wait(0))
            return ApiReply.Failure(context, "busy", "The file transfer limit was reached.");
        try
        {
            var path = files.Resolve(QueryPath(context));
            using var lease = await gate.EnterAsync([new(path.Resolved, false, false)], context.RequestAborted);
            if (lease is null)
                return ApiReply.Failure(context, "busy", "A directory operation overlaps this download.");
            path = Recheck(path, mutable: false);
            WinConFileSystem.RequireExists(path);
            await using var source = WinConFileSystem.OpenRead(path.Resolved);
            var length = source.Length;
            if (length > settings.FileTransferBytes)
                return ApiReply.Failure(context, "internal", "The file exceeds the transfer limit.");

            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = length;
            await files.DownloadAsync(source, context.Response.Body, length, context.RequestAborted);
            return Results.Empty;
        }
        catch (Exception error) when (IsFileError(error) && !context.Response.HasStarted)
        {
            context.Response.ContentType = null;
            context.Response.ContentLength = null;
            return ToReply(context, error);
        }
        finally
        {
            transfers.Release();
        }
    }

    private static async Task<IResult> WithFileErrorsAsync(HttpContext context, Func<Task<IResult>> operation)
    {
        try
        {
            return await operation();
        }
        catch (Exception error) when (IsFileError(error) && !context.Response.HasStarted)
        {
            return ToReply(context, error);
        }
    }

    private FilePath Recheck(FilePath expected, bool mutable)
    {
        var current = files.Resolve(expected.Requested);
        if (!string.Equals(current.Resolved, expected.Resolved, StringComparison.OrdinalIgnoreCase) ||
            current.IsDirectory != expected.IsDirectory)
            throw new FileApiError("busy", "The filesystem path changed during the request.");
        if (mutable)
            files.Guard(current);
        return current;
    }

    private static string QueryPath(HttpContext context)
    {
        var paths = context.Request.Query["path"];
        return paths.Count == 1
            ? RequireParameter(paths[0], "path")
            : throw new FileApiError("invalid_request", "A single path is required.");
    }

    private static string RequireParameter(string? value, string parameter) =>
        !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new FileApiError("invalid_request", $"{parameter} is required.");

    private static Encoding GetEncoding(string? name)
    {
        if (name is null)
            return Encoding.UTF8;
        try
        {
            return Encoding.GetEncoding(name);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw new FileApiError("invalid_request", "Unknown text encoding.");
        }
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or BadHttpRequestException or FileApiError;

    private static IResult ToReply(HttpContext context, Exception error)
    {
        if (error is FileApiError failure)
            return ApiReply.Failure(context, failure.Code, failure.Message, failure.Retryable, failure.DataPayload);
        var code = WinConFileSystem.ErrorCode(error);
        var message = code switch
        {
            "busy" => "The file is in use.",
            "not_found" => "The requested file or directory was not found.",
            "invalid_request" => "Invalid path or file request.",
            _ => "The filesystem operation failed."
        };
        return ApiReply.Failure(context, code, message);
    }

    private sealed record FileRequest(string? Op, string? Path, string? Destination, string? Text,
        bool Append, bool Recursive, string? Encoding, string? ClientRequestId);
}
