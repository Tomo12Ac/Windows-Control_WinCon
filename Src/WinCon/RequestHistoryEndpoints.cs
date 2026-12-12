namespace WinCon;

internal static class RequestHistoryEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints, MutationHistory history) =>
        endpoints.MapGet("/requests", (HttpContext context) =>
        {
            var ids = context.Request.Query["client_request_id"];
            if (ids.Count != 1 || string.IsNullOrWhiteSpace(ids[0]))
                return ApiReply.Failure(context, "invalid_request", "A single client_request_id is required.");

            var record = history.Find(ids[0]!);
            return record is null
                ? ApiReply.Failure(context, "not_found", "Request record not found; execution status is unknown.")
                : ApiReply.Success(record);
        });
}
