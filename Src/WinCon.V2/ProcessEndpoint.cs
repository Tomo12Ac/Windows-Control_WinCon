using System.Globalization;

namespace WinCon;

internal sealed class ProcessEndpoint(int interval, int[]? fixtures, CancellationToken stopping)
{
    // A local fixture PID must never expose its successor after the test app exits.
    private readonly Dictionary<int,long>? testBirths = fixtures?.ToDictionary(id => id, id =>
    {
        var p = ProcessSampling.Read(id,true);
        if (p?.Name is not ("WinConStage2Fixture" or "WinConStage3Fixture") || !p.Birth.HasValue)
            throw new InvalidOperationException("Expected a dedicated process fixture.");
        return p.Birth.Value;
    });

    internal static Metrics ParseMetrics(string? value)
    {
        if (value == null) return Metrics.All;
        Metrics result = 0;
        foreach (var key in value.Split(','))
        {
            var metric = key switch
            {
                "cpu" => Metrics.Cpu,
                "gpu" => Metrics.Gpu,
                "memory" => Metrics.Memory,
                _ => throw new FormatException()
            };
            if (result.HasFlag(metric)) throw new FormatException();
            result |= metric;
        }
        return result;
    }

    private static int? Number(IQueryCollection q,string key)
    {
        if (!q.TryGetValue(key,out var value)) return null;
        if (!int.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out int n) || n <= 0)
            throw new FormatException();
        return n;
    }

    public async Task<IResult> HandleAsync(HttpContext ctx)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, stopping);
        deadline.CancelAfter(15000);
        var token = deadline.Token;
        int? pid, limit;
        Metrics metrics;
        var q = ctx.Request.Query;
        string sort = q["sort"].FirstOrDefault() ?? "process_id";
        try
        {
            if (q.Any(k => k.Key is not ("process_id" or "sort" or "limit" or "metrics") || k.Value.Count != 1) ||
                sort is not ("cpu" or "gpu" or "process_id")) throw new FormatException();
            metrics = ParseMetrics(q["metrics"].FirstOrDefault());
            if ((sort == "cpu" && !metrics.HasFlag(Metrics.Cpu)) ||
                (sort == "gpu" && !metrics.HasFlag(Metrics.Gpu))) throw new FormatException();
            pid = Number(q,"process_id");
            limit = Number(q,"limit");
            if (pid != null && (limit != null || q.ContainsKey("sort"))) throw new FormatException();
        }
        catch (FormatException) { return ApiReply.Failure(ctx,"invalid_request","Invalid process query."); }

        try
        {
            static IResult Missing(HttpContext c) => ApiReply.Failure(c,"not_found","Original process not found.");
            ProcessPoint? original = null;
            if (pid is int requested)
            {
                if (testBirths != null && !testBirths.ContainsKey(requested)) return Missing(ctx);
                // Fix the identity before queueing the timed measurement.
                original = ProcessSampling.Read(requested, true, metrics.HasFlag(Metrics.Memory));
                if (original == null || (testBirths != null && original.Birth != testBirths[requested]))
                    return Missing(ctx);
            }
            int[]? only = pid.HasValue ? [pid.Value] : fixtures;
            // Each request owns its counters and deadline. A blocked OS call cannot hold
            // the response or other requests behind a shared flight or recovery marker.
            var sample = await Task.Run(() =>
                ProcessSampling.CollectAsync(interval, only, metrics, token, original), token).WaitAsync(token);
            var visible = testBirths == null ? sample.Values :
                sample.Values.Where(v => testBirths.TryGetValue(v.Id, out var birth) && v.Birth == birth).ToArray();
            if (pid.HasValue && visible.Length == 0) return Missing(ctx);
            int total = visible.Length;
            var rows = Sort(visible, sort).Take(limit ?? int.MaxValue);
            var processes = rows.Select(r => new {
                ProcessId=r.Id, ProcessName=r.Name,
                StartedAt=r.Birth is long birth ? DateTime.FromFileTimeUtc(birth).ToString("O",CultureInfo.InvariantCulture) : null,
                CpuPercent=Round(r.Cpu), GpuPercent=Round(r.Gpu), r.GpuId, GpuEngine=r.Engine,
                WorkingSetBytes=r.Working, PrivateBytes=r.Private
            }).ToArray();
            token.ThrowIfCancellationRequested();
            return ApiReply.Success(new { SampledAt=sample.SampledAt.ToString("O",CultureInfo.InvariantCulture),
                SampleIntervalMs=sample.Interval, TotalCount=total, Processes=processes });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return ApiReply.Failure(ctx,"timeout","Process measurement deadline exceeded."); }
        catch (Exception) { return ApiReply.Failure(ctx,"internal","Process measurement failed."); }
    }

    internal static double? Round(double? value) => value is double x ? Math.Round(x,2,MidpointRounding.AwayFromZero) : null;
    internal static IEnumerable<ProcessValue> Sort(IEnumerable<ProcessValue> rows,string order) => order switch
    {
        "cpu" => rows.OrderByDescending(p=>p.Cpu).ThenBy(p=>p.Id),
        "gpu" => rows.OrderByDescending(p=>p.Gpu).ThenBy(p=>p.Id),
        _ => rows.OrderBy(p=>p.Id)
    };
}
