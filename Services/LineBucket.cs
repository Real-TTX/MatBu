namespace MatBu.Services;

/// <summary>
/// What may still pass on one line in one direction: it fills with the limit and holds a quarter of a second of it, so everything that shares the line keeps to the
/// limit together. Whoever has to wait gets its turn piece by piece, one after the other, and a change of the limit counts for those who are waiting already.
/// </summary>
/// <param name="bytesPerSecond">Asked again and again; 0 = no limit. Must not fail.</param>
/// <param name="leastBurst">If a quarter of a second is less than this, it holds this much. Asked again and again as well.</param>
/// <param name="isEven">What it holds is not let through at once but little by little, never faster than half as fast again as the limit.</param>
internal sealed class LineBucket(Func<long> bytesPerSecond, TimeProvider clock, Func<long>? leastBurst = null, bool isEven = false)
{
    /// <summary>As much is let through at a time, so that everyone who waits moves on all the time.</summary>
    public const int Piece = 16 * 1024;
    public const long LeastBurst = 64 * 1024;
    /// <summary>What passed without being let through counts, but nobody waits longer than this for it.</summary>
    private static readonly TimeSpan MostDebt = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LookAgain = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Shortest = TimeSpan.FromMilliseconds(1);

    private readonly Lock _gate = new();
    private readonly LinkedList<Waiter> _waiting = [];
    private ITimer? _timer;
    private double _left;
    /// <summary>Only when it is even: what is still to be made up for.</summary>
    private double _saved;
    /// <summary>When <see cref="_left"/> was right; null while there is no limit.</summary>
    private long? _at;
    private long _rate;

    private sealed class Waiter(int bytes, long? until, bool isUrgent)
    {
        public int Bytes => bytes;
        public long? Until => until;
        public bool IsUrgent => isUrgent;
        public TaskCompletionSource<bool> Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public TimeProvider Clock => clock;
    public bool IsLimited => bytesPerSecond() > 0;
    /// <summary>How many are waiting.</summary>
    public int Waiting { get { lock (_gate) return _waiting.Count; } }
    /// <summary>How long so much takes when nothing else is on the line.</summary>
    public TimeSpan TimeFor(long bytes) => bytesPerSecond() is > 0 and var rate ? TimeSpan.FromSeconds((double)bytes / rate) : TimeSpan.Zero;

    /// <summary>How much passes in this time; without a limit more than anybody ever sends.</summary>
    public long BytesIn(TimeSpan time) => bytesPerSecond() is > 0 and var rate ? (long)(rate * time.TotalSeconds) : long.MaxValue / 4;

    /// <summary>Waits until so much may pass. False: <paramref name="atMost"/> was over first, and nothing was let through.</summary>
    /// <param name="isUrgent">Before all others that are waiting.</param>
    public ValueTask<bool> TakeAsync(int bytes, TimeSpan atMost, bool isUrgent = false, CancellationToken cancellationToken = default)
    {
        // Without a limit this is all that happens. Who is still waiting is let go by the timer.
        if (bytes <= 0 || !IsLimited) return new ValueTask<bool>(true);
        Waiter waiter;
        lock (_gate)
        {
            Serve();
            if (_rate == 0) return new ValueTask<bool>(true);
            // More than nothing is left only when nobody waits.
            if (_left > 0)
            {
                _left -= bytes;
                return new ValueTask<bool>(true);
            }
            if (atMost == TimeSpan.Zero) return new ValueTask<bool>(false);
            waiter = new Waiter(bytes, atMost == Timeout.InfiniteTimeSpan ? null : clock.GetTimestamp() + (long)(atMost.TotalSeconds * clock.TimestampFrequency), isUrgent);
            Enqueue(waiter);
            Schedule();
        }
        return WaitAsync(waiter, cancellationToken);
    }

    /// <summary>So much has passed without waiting: what comes after it waits longer.</summary>
    public void Charge(long bytes)
    {
        if (!IsLimited) return;
        lock (_gate)
        {
            Serve();
            _left = Math.Max(_left - bytes, -_rate * MostDebt.TotalSeconds);
        }
    }

    private async ValueTask<bool> WaitAsync(Waiter waiter, CancellationToken cancellationToken)
    {
        await using var registration = cancellationToken.UnsafeRegister(_ =>
        {
            lock (_gate)
                if (!_waiting.Remove(waiter)) return;
            waiter.Source.TrySetCanceled(cancellationToken);
        }, null);
        return await waiter.Source.Task;
    }

    // ---- Under the lock ------------------------------------------------------------------------------------------------------------

    private void Enqueue(Waiter waiter)
    {
        if (!waiter.IsUrgent)
        {
            _waiting.AddLast(waiter);
            return;
        }
        var node = _waiting.First;
        while (node is { Value.IsUrgent: true }) node = node.Next;
        if (node is null) _waiting.AddLast(waiter);
        else _waiting.AddBefore(node, waiter);
    }

    private void Serve()
    {
        var now = clock.GetTimestamp();
        _rate = bytesPerSecond();
        if (_rate == 0) _at = null;
        else
        {
            Fill(_at is { } at ? clock.GetElapsedTime(at, now).TotalSeconds * _rate : null);
            _at = now;
        }
        while (_waiting.First is { Value: var next } && (_rate == 0 || _left > 0))
        {
            _waiting.RemoveFirst();
            _left -= next.Bytes;
            next.Source.TrySetResult(true);
        }
        for (var node = _waiting.First; node is not null;)
        {
            var (waiter, following) = (node.Value, node.Next);
            if (waiter.Until <= now)
            {
                _waiting.Remove(node);
                waiter.Source.TrySetResult(false);
            }
            node = following;
        }
    }

    /// <param name="allowed">So much more may pass since the last time; null = the limit has just begun.</param>
    private void Fill(double? allowed)
    {
        // When it is even: enough for a timer that rings late.
        var most = isEven ? Math.Max(Piece, _rate / 20.0) : Math.Max(leastBurst?.Invoke() ?? LeastBurst, _rate / 4.0);
        if (allowed is not { } more)
        {
            (_left, _saved) = (most, 0);
            return;
        }
        var made = Math.Min(_saved, more / 2);
        _left += more + made;
        if (isEven) _saved = Math.Min(_rate / 4.0, _saved - made + Math.Max(0, _left - most));
        _left = Math.Min(_left, most);
    }

    private void Schedule()
    {
        if (_waiting.Count == 0) return;
        var wait = Math.Min(-_left / _rate, LookAgain.TotalSeconds);
        var now = clock.GetTimestamp();
        foreach (var waiter in _waiting)
            if (waiter.Until is { } until) wait = Math.Min(wait, clock.GetElapsedTime(now, until).TotalSeconds);
        _timer ??= clock.CreateTimer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timer.Change(TimeSpan.FromSeconds(Math.Max(wait, Shortest.TotalSeconds)), Timeout.InfiniteTimeSpan);
    }

    private void Tick()
    {
        lock (_gate)
        {
            Serve();
            Schedule();
        }
    }
}
