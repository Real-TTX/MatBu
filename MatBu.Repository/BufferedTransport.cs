namespace MatBu.Services.Repository;

/// <summary>A way on which requests wait in memory. The room is taken before the body is read, and the body goes on as it is.</summary>
internal interface IBufferedTransport : IRepositoryTransport
{
    BodyBudget Requests { get; }
    /// <summary><see cref="IRepositoryTransport.InvokeAsync"/> for a caller who has taken the room for the body.</summary>
    Task<byte[]> InvokeReservedAsync(string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken);
}

/// <summary>
/// Memory for bodies that wait: whoever finds none left waits too, in the order of arrival. Small ones pass, so that a sign of life never waits for blocks. One
/// that is larger than everything there is gets all of it.
/// </summary>
internal sealed class BodyBudget(long capacity)
{
    private const int Free = 64 * 1024;
    private readonly Lock _gate = new();
    private readonly LinkedList<(long Bytes, TaskCompletionSource Granted)> _waiting = [];
    private long _used;

    public long Used { get { lock (_gate) return _used; } }
    public int Waiting { get { lock (_gate) return _waiting.Count; } }

    public async Task<IDisposable> ReserveAsync(long bytes, CancellationToken cancellationToken)
    {
        if (bytes <= Free) return new Reservation(this, 0);
        bytes = Math.Min(bytes, capacity);
        LinkedListNode<(long, TaskCompletionSource)> node;
        lock (_gate)
        {
            if (_waiting.Count == 0 && _used + bytes <= capacity)
            {
                _used += bytes;
                return new Reservation(this, bytes);
            }
            node = _waiting.AddLast((bytes, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        }
        try { await node.Value.Item2.Task.WaitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (node.List is not null) _waiting.Remove(node);
                // Granted at the very moment the waiting ended.
                else _used -= bytes;
                Grant();
            }
            throw;
        }
        return new Reservation(this, bytes);
    }

    /// <summary>Null when there was no room for so long.</summary>
    public async Task<IDisposable?> TryReserveAsync(long bytes, TimeSpan patience, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(patience);
        try { return await ReserveAsync(bytes, limit.Token); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    private void Release(long bytes)
    {
        lock (_gate)
        {
            _used -= bytes;
            Grant();
        }
    }

    private void Grant()
    {
        while (_waiting.First is { } first && _used + first.Value.Bytes <= capacity)
        {
            _used += first.Value.Bytes;
            _waiting.RemoveFirst();
            first.Value.Granted.SetResult();
        }
    }

    private sealed class Reservation(BodyBudget budget, long bytes) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0 && bytes > 0) budget.Release(bytes);
        }
    }
}
