using System.Diagnostics;

namespace MatBu.Services.Repository;

/// <summary>
/// Limits what is on its way over a line at once to what the line takes in about a minute, and always lets one request through. On a slow line four large blocks side by side would each
/// need minutes, and all of them start anew when it breaks; on any other the limit is never reached. What is counted may be plain or compressed, as long as it is always the same.
/// </summary>
/// <param name="known">So much may be on its way, where that need not be found out.</param>
internal sealed class LineLoad(bool isRemote, TimeSpan? within = null, Func<long>? known = null)
{
    // One large block. As much is on its way until the first answer has shown how fast the line is.
    private const long Least = FastCdc.Maximum;
    // Less than that says more about the round trip than about the line, unless it took very long.
    private const long Telling = 1024 * 1024;

    private readonly TimeSpan _within = within ?? TimeSpan.FromMinutes(1);
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Lock _gate = new();
    private TaskCompletionSource _freed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _most = Least, _onItsWay, _arrived;

    public async Task<T> RunAsync<T>(long bytes, Func<Task<T>> request, CancellationToken cancellationToken)
    {
        if (!isRemote) return await request();
        var before = await TakeAsync(bytes, cancellationToken);
        var started = Stopwatch.GetTimestamp();
        var hasArrived = false;
        try
        {
            var answer = await request();
            hasArrived = true;
            return answer;
        }
        finally
        {
            TaskCompletionSource freed;
            lock (_gate)
            {
                _onItsWay -= bytes;
                var elapsed = Stopwatch.GetElapsedTime(started);
                if (hasArrived)
                {
                    _arrived += bytes;
                    // With everything that arrived beside it: together they are what the line takes.
                    if (bytes >= Telling || elapsed > _within / 6) _most = (long)Math.Clamp((_arrived - before) * (_within / (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.FromTicks(1))), Least, long.MaxValue / 4);
                }
                freed = _freed;
                _freed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            freed.TrySetResult();
        }
    }

    /// <summary>One after the other, so that small requests do not keep a large one waiting for ever.</summary>
    private async Task<long> TakeAsync(long bytes, CancellationToken cancellationToken)
    {
        await _turn.WaitAsync(cancellationToken);
        try
        {
            while (true)
            {
                Task freed;
                lock (_gate)
                {
                    if (_onItsWay == 0 || _onItsWay + bytes <= (known?.Invoke() ?? _most))
                    {
                        _onItsWay += bytes;
                        return _arrived;
                    }
                    freed = _freed.Task;
                }
                await freed.WaitAsync(cancellationToken);
            }
        }
        finally { _turn.Release(); }
    }
}
