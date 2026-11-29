namespace CDPIUI.Core.Store;

/// <summary>Grants one in-process owner of a Store item's files and registration.</summary>
internal sealed class StoreItemMutationGate
{
    private readonly object _sync = new();
    private readonly Dictionary<string, Ownership> _active = new(StringComparer.OrdinalIgnoreCase);

    internal IDisposable? TryEnter(string itemId)
    {
        lock (_sync)
        {
            return _active.ContainsKey(itemId) ? null : Claim(itemId);
        }
    }

    internal async Task<IDisposable?> WaitToEnterAsync(string itemId, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Task released;
            lock (_sync)
            {
                if (!_active.TryGetValue(itemId, out Ownership? existing))
                    return Claim(itemId);
                released = existing.Released.Task;
            }

            try
            {
                await released.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        return null;
    }

    // The caller holds _sync through claim and publication.
    private Ownership Claim(string itemId)
    {
        var ownership = new Ownership(this, itemId);
        _active.Add(itemId, ownership);
        return ownership;
    }

    private void Release(Ownership ownership)
    {
        lock (_sync)
        {
            if (!_active.TryGetValue(ownership.ItemId, out Ownership? current) || current != ownership)
                return;

            _active.Remove(ownership.ItemId);
            ownership.Released.SetResult();
        }
    }

    private sealed class Ownership(StoreItemMutationGate gate, string itemId) : IDisposable
    {
        public string ItemId { get; } = itemId;
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => gate.Release(this);
    }
}
