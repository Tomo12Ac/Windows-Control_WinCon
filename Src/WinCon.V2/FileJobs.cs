using System.Text.Json;
using static WinCon.FileCall;

namespace WinCon;

internal sealed class ArchivePromptCancelled : OperationCanceledException { }

internal sealed class FileJobs(WinConSettings common, V2Settings options, MutationHistory history,
    CancellationToken stopping) : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, Job> entries = [];
    private bool closing;

    // Command jobs share the /job routes; their views come from the command
    // module so both kinds list, resolve and cancel through one surface.
    internal CommandEndpoints? Commands { get; set; }

    private sealed class Job(string op, string? requestId)
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly CancellationTokenSource Cancel = new();
        public readonly DateTime StartedAt = DateTime.UtcNow;
        public Task Task = Task.CompletedTask;
        public DateTime? FinishedAt;
        public string? Outcome;
        public object? Result;
        public ApiError? Error;
        public object? FailureData;
        public bool CancelRequested;
        public int? Progress;
        public string? RequestId => requestId;
        public string State => Outcome == null ? "running" : "done";

        public object View(bool detail)
        {
            var fields = new Dictionary<string, object?>
            {
                ["job_id"] = Id, ["kind"] = "file", ["op"] = op, ["client_request_id"] = RequestId,
                ["state"] = State, ["outcome"] = Outcome, ["started_at"] = StartedAt, ["finished_at"] = FinishedAt,
                ["cancel_requested"] = CancelRequested, ["progress_percent"] = Progress, ["error"] = Error
            };
            if (detail) fields["result"] = Result;
            if (detail && FailureData != null) fields["data"] = FailureData;
            return fields;
        }
    }

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/job", (HttpContext c) => List(c));
        routes.MapGet("/job/{id}", (HttpContext c, string id) => Get(c, id));
        routes.MapPost("/job/{id}/cancel", (Delegate)CancelAsync);
    }

    private void Prune()
    {
        var now = DateTime.UtcNow;
        foreach (var old in entries.Values.Where(j => j.FinishedAt != null &&
            now - j.FinishedAt.Value >= TimeSpan.FromSeconds(common.JobRetentionSeconds)).ToArray())
            entries.Remove(old.Id);
    }

    public object Start(FileCall call, Func<Guid, CancellationToken, Action<int>, Task<object>> work)
    {
        lock (gate)
        {
            Prune();
            if (closing || stopping.IsCancellationRequested ||
                entries.Values.Count(j => j.Outcome == null) >= options.JobConcurrency)
                throw new FileApiError("busy", "File job limit reached.");
            if (entries.Count >= common.JobCountLimit)
            {
                var old = entries.Values.Where(j => j.Outcome != null).MinBy(j => j.FinishedAt);
                if (old == null) throw new FileApiError("busy", "Job record limit reached.");
                entries.Remove(old.Id);
            }
            var job = new Job(call.Op, call.Id);
            entries.Add(job.Id, job);
            job.Task = Task.Run(() => RunAsync(job, work));
            return new { Accepted = true, JobId = job.Id, ClientRequestId = job.RequestId };
        }
    }

    private async Task RunAsync(Job job, Func<Guid, CancellationToken, Action<int>, Task<object>> work)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(job.Cancel.Token, stopping);
        using var stopTimer = new CancellationTokenSource();
        var timer = EnforceLifetime(deadline, stopTimer.Token);
        string outcome;
        object? result = null;
        FileApiError? failure = null;
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            result = await work(job.Id, deadline.Token, n => { lock (gate) job.Progress = Math.Clamp(n, 0, 99); });
            outcome = "succeeded";
        }
        catch (OperationCanceledException error) when (error is ArchivePromptCancelled ||
            job.Cancel.IsCancellationRequested || stopping.IsCancellationRequested)
        {
            outcome = "cancelled";
        }
        catch (Exception error)
        {
            failure = Error(error);
            outcome = failure.Code == "timeout" ? "timed_out" : "failed";
        }
        stopTimer.Cancel();
        await timer;
        lock (gate)
        {
            job.Outcome = outcome;
            job.Result = result;
            if (failure != null) { job.Error = Detail(failure); job.FailureData = failure.DataPayload; }
            if (outcome == "succeeded") job.Progress = 100;
            job.FinishedAt = DateTime.UtcNow;
            job.Cancel.Dispose();
        }
    }

    private async Task EnforceLifetime(CancellationTokenSource deadline, CancellationToken stop)
    {
        // Task.Delay has a smaller range than the existing seconds setting.
        try
        {
            int seconds = common.JobMaxRuntimeSeconds;
            while (seconds > 0)
            {
                int chunk = Math.Min(seconds, 86400);
                await Task.Delay(TimeSpan.FromSeconds(chunk), stop);
                seconds -= chunk;
            }
            await deadline.CancelAsync();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private IResult List(HttpContext c)
    {
        string? id = c.Request.Query["client_request_id"], state = c.Request.Query["state"];
        (DateTimeOffset StartedAt, object View)[] fileJobs;
        lock (gate)
        {
            Prune();
            fileJobs = entries.Values.Where(j =>
                (id == null || j.RequestId == id) && (state == null || j.State == state))
                .Select(j => (new DateTimeOffset(j.StartedAt, TimeSpan.Zero), j.View(false))).ToArray();
        }
        var jobs = fileJobs.Concat(Commands?.ListViews(id, state) ?? [])
            .OrderByDescending(j => j.StartedAt).Select(j => j.View).ToArray();
        return ApiReply.Success(new { Jobs = jobs });
    }

    private static IResult Missing(HttpContext c) => ApiReply.Failure(c, "not_found", "Job not found.");

    private IResult Get(HttpContext c, string id)
    {
        lock (gate)
        {
            Prune();
            if (Guid.TryParseExact(id, "D", out var key) && entries.TryGetValue(key, out var job))
                return ApiReply.Success(job.View(true));
        }
        return Commands?.GetView(id) is { } view ? ApiReply.Success(view) : Missing(c);
    }

    private async Task<IResult> CancelAsync(HttpContext c, string id)
    {
        try
        {
            using var doc = await FileApi.ReadAsync(c);
            var request = new FileCall(doc.RootElement);
            request.Only("client_request_id");
            return await history.ExecuteAsync(c, "/job/" + id + "/cancel", request.Id, () =>
            {
                lock (gate)
                {
                    Prune();
                    if (Guid.TryParseExact(id, "D", out var key) && entries.TryGetValue(key, out var job))
                    {
                        bool accepted = job.Outcome == null;
                        if (accepted && !job.CancelRequested)
                        {
                            job.CancelRequested = true;
                            _ = job.Cancel.CancelAsync();
                        }
                        return Task.FromResult(ApiReply.Success(new { JobId = key, Accepted = accepted, job.State, job.Outcome }));
                    }
                }
                if (Commands?.CancelJob(id) is { } command)
                    return Task.FromResult(ApiReply.Success(new
                    {
                        JobId = Guid.ParseExact(id, "D"), command.Accepted, command.State, command.Outcome
                    }));
                return Task.FromResult(Missing(c));
            }, request.Fingerprint());
        }
        catch (Exception e) { return FileApi.Fail(c, e); }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] pending;
        lock (gate)
        {
            closing = true;
            foreach (var job in entries.Values.Where(j => j.Outcome == null)) _ = job.Cancel.CancelAsync();
            pending = entries.Values.Select(j => j.Task).ToArray();
        }
        await Task.WhenAll(pending);
    }
}
