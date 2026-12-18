namespace WinCon;

internal sealed record MutationRecord(string ClientRequestId, string Endpoint, DateTimeOffset StartedAt,
    string State, string? ErrorCode);

internal sealed class MutationHistory(int capacity, TimeSpan retention, TimeProvider time)
{
    private readonly object gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public async Task<IResult> ExecuteAsync(HttpContext context, string endpoint, string? id,
        Func<Task<IResult>> operation, string? fingerprint = null)
    {
        MutationTicket? ticket = null;
        if (id is not null)
        {
            if (string.IsNullOrWhiteSpace(id))
                return ApiReply.Failure(context, "invalid_request", "client_request_id must be a nonempty string.");
            var attempt = Begin(id, endpoint, fingerprint);
            if (attempt.FingerprintMismatch)
                return ApiReply.Failure(context, "invalid_request", "client_request_id was used for a different request.");
            if (attempt.Existing is not null)
                return ApiReply.Success(attempt.Existing);
            ticket = attempt.Ticket;
            if (ticket is null)
                return ApiReply.Failure(context, "busy", "The request record limit was reached.");
        }

        try
        {
            ticket?.Start();
            return await operation();
        }
        catch
        {
            context.Items[typeof(ApiError)] = "internal";
            throw;
        }
        finally
        {
            ticket?.Complete(context.Items[typeof(ApiError)] as string);
        }
    }

    public MutationRecord? Find(string id)
    {
        lock (gate)
        {
            RemoveExpired(time.GetUtcNow());
            return entries.TryGetValue(id, out var entry) ? entry.Record : null;
        }
    }

    public (MutationRecord? Existing, MutationTicket? Ticket, bool FingerprintMismatch) Begin(
        string id, string endpoint, string? fingerprint = null) =>
        Begin(id, endpoint, fingerprint, true, out _);

    // Take a consistent snapshot of both the state and any fully received upload body.
    public (MutationRecord? Existing, MutationTicket? Ticket, bool FingerprintMismatch) Begin(
        string id, string endpoint, string? fingerprint, bool canStart, out string? uploadDigest)
    {
        uploadDigest = null;
        lock (gate)
        {
            var now = time.GetUtcNow();
            RemoveExpired(now);

            if (entries.TryGetValue(id, out var entry))
            {
                bool differentEndpoint = !string.Equals(entry.Record.Endpoint, endpoint, StringComparison.Ordinal);
#if !WINCON_V2
                // The original V1 store allowed an unkeyed record to be reused across endpoints.
                differentEndpoint &= fingerprint is not null;
#endif
                if (differentEndpoint || !string.Equals(entry.Fingerprint, fingerprint, StringComparison.Ordinal))
                    return (null, null, true);
                uploadDigest = entry.UploadDigest;
                return (entry.Record, null, false);
            }

            if (!canStart) return (null, null, false);
            if (entries.Count >= capacity)
            {
                var completed = entries.Values.Where(entry => entry.Completed is not null)
                    .MinBy(entry => entry.Completed);
                if (completed is null)
                    return (null, null, false);
                entries.Remove(completed.Record.ClientRequestId);
            }

            entry = new Entry(new MutationRecord(id, endpoint, now, "received", null), fingerprint);
            entries.Add(id, entry);
            return (null, new MutationTicket(this, entry), false);
        }
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        foreach (var old in entries.Values.Where(entry => entry.Completed is { } until && now - until >= retention).ToArray())
            entries.Remove(old.Record.ClientRequestId);
    }

    private void SetState(Entry entry, string state, string? error)
    {
        lock (gate)
        {
            if (entry.Completed is not null ||
                !entries.TryGetValue(entry.Record.ClientRequestId, out var current) || !ReferenceEquals(current, entry))
                return;
            entry.Record = entry.Record with { State = state, ErrorCode = error };
            if (state is "done" or "failed")
                entry.Completed = time.GetUtcNow();
        }
    }

    internal sealed class MutationTicket(MutationHistory owner, Entry entry)
    {
        public void Start() => owner.SetState(entry, "running", null);
        public void ReceivedUpload(string digest)
        {
            lock (owner.gate) entry.UploadDigest = digest;
        }
        public void Complete(string? error) => owner.SetState(entry, error is null ? "done" : "failed", error);
    }

    internal sealed class Entry(MutationRecord record, string? fingerprint)
    {
        public string? Fingerprint { get; } = fingerprint;
        public string? UploadDigest { get; set; }
        public MutationRecord Record { get; set; } = record;
        public DateTimeOffset? Completed { get; set; }
    }
}
