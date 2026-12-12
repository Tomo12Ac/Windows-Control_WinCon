namespace WinCon;

internal sealed record FileScope(string Path, bool Subtree, bool Write)
{
    public bool Overlaps(FileScope other) =>
        string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase) ||
        (Subtree && FilePath.Contains(Path, other.Path)) ||
        (other.Subtree && FilePath.Contains(other.Path, Path));
}

internal sealed class FileOperationGate
{
    private readonly object gate = new();
    private readonly List<Lease> active = [];
    private TaskCompletionSource changed = NewSignal();

    public async Task<IDisposable?> EnterAsync(FileScope[] scopes, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task wait;
            lock (gate)
            {
                var mustWait = false;
                foreach (var running in active)
                foreach (var existing in running.Scopes)
                foreach (var requested in scopes)
                {
                    if (!existing.Overlaps(requested) || (!existing.Write && !requested.Write))
                        continue;
                    if (existing.Subtree || requested.Subtree)
                        return null;
                    mustWait |= existing.Write && requested.Write;
                }

                if (!mustWait)
                {
                    var lease = new Lease(this, scopes);
                    active.Add(lease);
                    return lease;
                }
                wait = changed.Task;
            }
            await wait.WaitAsync(cancellationToken);
        }
    }

    private void Release(Lease lease)
    {
        lock (gate)
        {
            active.Remove(lease);
            changed.TrySetResult();
            changed = NewSignal();
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class Lease(FileOperationGate owner, FileScope[] scopes) : IDisposable
    {
        public FileScope[] Scopes { get; } = scopes;
        public void Dispose() => owner.Release(this);
    }
}
