namespace MatBu.Services.ProxmoxReceiver;

/// <summary>
/// Limits how many bytes of blocks are in work at the same time over all sessions. Whoever wants more waits; the sessions take turns, so that a slow target
/// serves all of them and not the first one alone. One owner (a repository) never gets everything, so a target that does not answer cannot stop the backups
/// into the others, and one session never gets the whole share of its owner, so a client that does not answer cannot stop the others there.
/// </summary>
internal sealed class MemoryBudget(long limit)
{
    private sealed record Waiter(long Bytes, TaskCompletionSource<IDisposable> Granted);

    private sealed class Line(object session, string owner, long sessionLimit, long ownerLimit)
    {
        public object Session => session;
        public long SessionLimit => sessionLimit;
        public string Owner => owner;
        public long OwnerLimit => ownerLimit;
        public LinkedList<Waiter> Waiters { get; } = [];
    }

    private readonly Lock _gate = new();
    /// <summary>One line per session that waits; the one whose turn it is comes first.</summary>
    private readonly LinkedList<Line> _lines = [];
    /// <summary>Bytes per owner and per session.</summary>
    private readonly Dictionary<object, long> _used = [];
    private long _total;

    public long Used { get { lock (_gate) return _total; } }

    public async Task<IDisposable> AcquireAsync(object session, string owner, long bytes, long sessionLimit, long ownerLimit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // A single block larger than the limit still has to get through.
        var waiter = new Waiter(Math.Min(Math.Min(bytes, sessionLimit), Math.Min(ownerLimit, limit)), new TaskCompletionSource<IDisposable>(TaskCreationOptions.RunContinuationsAsynchronously));
        Line line;
        lock (_gate)
        {
            line = _lines.FirstOrDefault(item => ReferenceEquals(item.Session, session) && item.Owner == owner) ?? _lines.AddLast(new Line(session, owner, sessionLimit, ownerLimit)).Value;
            line.Waiters.AddLast(waiter);
            GrantWaiting();
        }
        await using var registration = cancellationToken.Register(() =>
        {
            lock (_gate)
            {
                if (!line.Waiters.Remove(waiter)) return;
                if (line.Waiters.Count == 0) _lines.Remove(line);
                GrantWaiting();
            }
            waiter.Granted.TrySetCanceled(cancellationToken);
        });
        return await waiter.Granted.Task;
    }

    private void GrantWaiting()
    {
        for (var node = _lines.First; node is not null;)
        {
            var line = node.Value;
            var bytes = line.Waiters.First!.Value.Bytes;
            if (_total + bytes > limit) return;
            if (_used.GetValueOrDefault(line.Owner) + bytes > line.OwnerLimit || _used.GetValueOrDefault(line.Session) + bytes > line.SessionLimit)
            {
                // It waits only for its own repository or itself; nobody has to stand behind it.
                node = node.Next;
                continue;
            }
            var waiter = line.Waiters.First!.Value;
            line.Waiters.RemoveFirst();
            _lines.Remove(node);
            if (line.Waiters.Count > 0) _lines.AddLast(node);
            Count(line.Owner, line.Session, bytes);
            waiter.Granted.SetResult(new Lease(this, line.Owner, line.Session, bytes));
            node = _lines.First;
        }
    }

    private void Count(string owner, object session, long bytes)
    {
        _total += bytes;
        foreach (var key in new[] { owner, session })
            if ((_used[key] = _used.GetValueOrDefault(key) + bytes) == 0) _used.Remove(key);
    }

    private void Release(string owner, object session, long bytes)
    {
        lock (_gate)
        {
            Count(owner, session, -bytes);
            GrantWaiting();
        }
    }

    private sealed class Lease(MemoryBudget budget, string owner, object session, long bytes) : IDisposable
    {
        private int _released;
        public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) budget.Release(owner, session, bytes); }
    }
}
