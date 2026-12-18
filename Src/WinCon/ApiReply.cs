using System.Text.Json.Serialization;

namespace WinCon;

internal sealed record ApiError(string Code, string Message, bool Retryable);

internal sealed record ApiFailure(bool Ok, ApiError Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Data = null);

internal static class ApiReply
{
    public static IResult Success<T>(T data) => Results.Json(new { Ok = true, Data = data });

    // Use the same error registration as other failures so callers with a receipt
    // record the original operation as failed, even if a later lookup returns 200.
    public static IResult Unsupported(HttpContext context, string message) =>
        Failure(context, "not_supported", message, retryable: false);

    public static IResult Failure(HttpContext context, string code, string message,
        bool? retryable = null, object? data = null)
    {
        context.Items[typeof(ApiError)] = code;
#if WINCON_V2
        // Only short, fixed messages are supplied by the V2 contention paths.
        if (code == "busy" && data == null)
            data = new { Reason = message.Length <= 300 ? message : message[..300] };
#endif
        var status = code switch
        {
            "invalid_request" => 400,
            "forbidden" => 403,
            "not_found" => 404,
            "busy" => 409,
            "locked" => 423,
            "not_supported" => 501,
            "timeout" => 504,
            "internal" => 500,
            _ => throw new ArgumentOutOfRangeException(nameof(code))
        };
        return Results.Json(new ApiFailure(false,
            new ApiError(code, message, retryable ?? (code is "busy" or "timeout")), data), statusCode: status);
    }
}
