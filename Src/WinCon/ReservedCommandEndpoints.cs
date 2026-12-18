using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace WinCon;

internal static class ReservedCommandEndpoints
{
    // The integrated host already owns /app and file jobs. Register only the reserved route.
    public static void MapCommand(IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/command", (Delegate)ValidateJsonAsync);

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        MapCommand(endpoints);
        endpoints.MapPost("/app", (Delegate)ValidateJsonAsync);
        endpoints.MapGet("/job", (HttpContext context) => Unavailable(context));
        endpoints.MapGet("/job/{id}", (HttpContext context) => Unavailable(context));
    }

    private static async Task<IResult> ValidateJsonAsync(HttpContext context)
    {
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true)
            return ApiReply.Failure(context, "invalid_request", "A JSON request body is required.");

        // The reserved route checks only fields that the plan names explicitly.
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body,
                new JsonDocumentOptions { AllowDuplicateProperties = false }, context.RequestAborted);
            if (body.RootElement.ValueKind != JsonValueKind.Object)
                return ApiReply.Failure(context, "invalid_request", "The request body must be a JSON object.");
            if (body.RootElement.TryGetProperty("client_request_id", out var id) &&
                (id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())))
                return ApiReply.Failure(context, "invalid_request", "client_request_id must be a nonempty string.");
        }
        catch (JsonException)
        {
            return ApiReply.Failure(context, "invalid_request", "Malformed JSON request body.");
        }

        return Unavailable(context);
    }

    private static IResult Unavailable(HttpContext context) =>
        ApiReply.Unsupported(context, "This endpoint is not implemented.");
}
