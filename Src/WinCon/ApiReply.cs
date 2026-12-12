using System.Text.Json.Serialization;

namespace WinCon;

internal sealed record ApiError(string Code, string Message, bool Retryable);

internal sealed record ApiFailure(bool Ok, ApiError Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Data = null);

internal static class ApiReply
{
    public static IResult Success<T>(T data) => Results.Json(new { Ok = true, Data = data });

    public static IResult Failure(HttpContext context, string code, string message,
        bool? retryable = null, object? data = null)
    {
        context.Items[typeof(ApiError)] = code;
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
