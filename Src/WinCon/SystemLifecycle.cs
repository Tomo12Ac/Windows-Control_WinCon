using System.Text.Json;

namespace WinCon;

internal sealed class SystemLifecycle(TimeSpan grace, MutationHistory history,
    Action<Guid> launchSuccessor, Func<Task> stop, RestartResult? restartResult = null)
{
    private readonly object gate = new();
    private readonly HashSet<HttpContext> active = [];
    private Shutdown? shutdown;
    private bool ending;

    public RestartResult? LastRestart => restartResult;

    public bool RestartRequested
    {
        get { lock (gate) return shutdown?.RestartId is not null; }
    }

    public IDisposable? TryEnter(HttpContext context)
    {
        lock (gate)
        {
            if (shutdown is not null)
                return null;
            active.Add(context);
            return new RequestLease(this, context);
        }
    }

    public void Map(IEndpointRouteBuilder routes) => routes.MapPost("/system", (Delegate)HandleAsync);

    private async Task<IResult> HandleAsync(HttpContext context)
    {
        SystemRequest? request;
        try
        {
            request = await context.Request.ReadFromJsonAsync<SystemRequest>(context.RequestAborted);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return ApiReply.Failure(context, "invalid_request", "Malformed system request.");
        }
        if (request?.Op is not ("stop" or "restart" or "restart_force"))
            return ApiReply.Failure(context, "invalid_request", "Unknown system operation.");

        return await history.ExecuteAsync(context, "/system", request.ClientRequestId,
            () => Task.FromResult(Accept(context, request.Op)));
    }

    private IResult Accept(HttpContext context, string op)
    {
        Shutdown selected;
        Guid? restartResultId;
        var force = op == "restart_force";
        lock (gate)
        {
            if (ending)
                return ApiReply.Failure(context, "busy", "Shutdown is finishing.");
            if (shutdown is not null && (!force || shutdown.ForceRequested))
                return ApiReply.Failure(context, "busy", "Shutdown is already in progress.");

            selected = shutdown ?? new Shutdown();
            if (op != "stop" && selected.RestartId is null)
            {
                var id = Guid.NewGuid();
                try
                {
                    launchSuccessor(id);
                    selected.RestartId = id;
                }
                catch (Exception error) when (error is IOException or InvalidOperationException
                    or System.ComponentModel.Win32Exception)
                {
                    return ApiReply.Failure(context, "internal", "The restart successor could not be started.");
                }
            }
            selected.ForceRequested |= force;
            if (selected.RepliesPending++ == 0)
                selected.RepliesSent = NewSignal();
            shutdown = selected;
            restartResultId = selected.RestartId;
            if (active.Count == 0)
                selected.Idle.TrySetResult();
        }

        var completionNotified = 0;
        void ResponseFinished()
        {
            if (Interlocked.Exchange(ref completionNotified, 1) != 0)
                return;
            lock (gate)
            {
                if (--selected.RepliesPending == 0)
                    selected.RepliesSent.TrySetResult();
            }
            BeginDrain(selected, force);
        }
        var registration = context.RequestAborted.Register(ResponseFinished);
        context.Response.OnCompleted(() =>
        {
            registration.Dispose();
            ResponseFinished();
            return Task.CompletedTask;
        });

        return restartResultId is { } restartId
            ? ApiReply.Success(new { Accepted = true, RestartId = restartId })
            : ApiReply.Success(new { Accepted = true });
    }

    private void BeginDrain(Shutdown selected, bool force)
    {
        if (force)
            selected.Force.TrySetResult();
        if (Interlocked.Exchange(ref selected.Started, 1) == 0)
            _ = DrainAsync(selected);
    }

    private async Task DrainAsync(Shutdown selected)
    {
        await Task.WhenAny(selected.Idle.Task, selected.Force.Task, Task.Delay(grace));
        while (true)
        {
            Task response;
            lock (gate)
            {
                if (selected.RepliesPending == 0)
                {
                    ending = true;
                    foreach (var context in active.ToArray())
                        context.Abort();
                    break;
                }
                response = selected.RepliesSent.Task;
            }
            await response;
        }
        await stop();
    }

    private void Leave(HttpContext context)
    {
        lock (gate)
        {
            active.Remove(context);
            if (active.Count == 0)
                shutdown?.Idle.TrySetResult();
        }
    }

    private sealed record SystemRequest(string? Op, string? ClientRequestId);
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Shutdown
    {
        public Guid? RestartId { get; set; }
        public bool ForceRequested { get; set; }
        public int Started;
        public int RepliesPending { get; set; }
        public TaskCompletionSource RepliesSent { get; set; } = NewSignal();
        public TaskCompletionSource Idle { get; } = NewSignal();
        public TaskCompletionSource Force { get; } = NewSignal();
    }

    private sealed class RequestLease(SystemLifecycle owner, HttpContext context) : IDisposable
    {
        public void Dispose() => owner.Leave(context);
    }
}

internal sealed record RestartResult(Guid RestartId, DateTimeOffset FinishedAt, bool UnconfirmedRemaining);
