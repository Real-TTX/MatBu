using System.Diagnostics;

namespace MatBu.Services.Repository;

/// <summary>
/// The session of a run. Reading a source may take hours in which the repository hears nothing and would close the session; this one gives a sign of life
/// whenever nothing was asked or sent for a while. Closing the session itself stays with whoever opened it.
/// </summary>
internal sealed class WatchedSession : IRepositorySession
{
    private readonly IRepositorySession _inner;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _watch;
    private long _last = Stopwatch.GetTimestamp();
    private int _calls;
    private RepositorySessionLostException? _lost;

    /// <param name="inner">The session that is watched.</param>
    /// <param name="interval">The longest silence.</param>
    public WatchedSession(IRepositorySession inner, TimeSpan interval)
    {
        _inner = inner;
        _watch = Task.Run(() => WatchAsync(interval / 4, interval / 2));
    }

    public SessionInfo Info => _inner.Info;
    public bool IsRemote => _inner.IsRemote;
    public int PreferredPutLength => _inner.PreferredPutLength;

    /// <summary>The session is over, and nobody noticed yet because nothing was sent: there is no point in reading on.</summary>
    public void ThrowIfLost()
    {
        if (_lost is { } lost) throw lost;
    }

    private async Task WatchAsync(TimeSpan step, TimeSpan silence)
    {
        try
        {
            using var timer = new PeriodicTimer(step);
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                if (Volatile.Read(ref _calls) > 0 || Stopwatch.GetElapsedTime(Interlocked.Read(ref _last)) < silence) continue;
                try { await KeepAliveAsync(_stop.Token); }
                catch (RepositorySessionLostException ex)
                {
                    _lost = ex;
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* the next tick tries again; if it is serious, the next real call says so */ }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<T> CallAsync<T>(Task<T> call)
    {
        Interlocked.Increment(ref _calls);
        try { return await call; }
        finally
        {
            Interlocked.Exchange(ref _last, Stopwatch.GetTimestamp());
            Interlocked.Decrement(ref _calls);
        }
    }

    private Task CallAsync(Task call) => CallAsync(Wrap(call));

    private static async Task<bool> Wrap(Task call)
    {
        await call;
        return true;
    }

    public Task<bool[]> MissingAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) => CallAsync(_inner.MissingAsync(ids, cancellationToken));
    public Task<long> PutAsync(IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken) => CallAsync(_inner.PutAsync(chunks, cancellationToken));
    public Task FlushAsync(CancellationToken cancellationToken) => CallAsync(_inner.FlushAsync(cancellationToken));
    public Task<SnapshotInfo> CommitAsync(SnapshotDocument snapshot, CancellationToken cancellationToken) => CallAsync(_inner.CommitAsync(snapshot, cancellationToken));
    public Task<IReadOnlyList<StoredChunk>> ReadAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) => CallAsync(_inner.ReadAsync(ids, cancellationToken));
    public Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string? group, CancellationToken cancellationToken) => CallAsync(_inner.ListSnapshotsAsync(group, cancellationToken));
    public Task<IReadOnlyList<string>> ListDeletedSnapshotsAsync(CancellationToken cancellationToken) => CallAsync(_inner.ListDeletedSnapshotsAsync(cancellationToken));
    public Task<SnapshotDocument?> GetSnapshotAsync(string snapshotId, CancellationToken cancellationToken) => CallAsync(_inner.GetSnapshotAsync(snapshotId, cancellationToken));
    public Task<int> DeleteSnapshotsAsync(IReadOnlyList<string> snapshotIds, CancellationToken cancellationToken) => CallAsync(_inner.DeleteSnapshotsAsync(snapshotIds, cancellationToken));
    public Task MarkSnapshotAsync(string snapshotId, string? notes, bool? isProtected, CancellationToken cancellationToken) => CallAsync(_inner.MarkSnapshotAsync(snapshotId, notes, isProtected, cancellationToken));
    public Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken) => CallAsync(_inner.GetStatusAsync(cancellationToken));
    public Task<MaintenanceResult> MaintainAsync(MaintenanceRequest request, CancellationToken cancellationToken) => CallAsync(_inner.MaintainAsync(request, cancellationToken));
    public Task KeepAliveAsync(CancellationToken cancellationToken) => CallAsync(_inner.KeepAliveAsync(cancellationToken));

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _watch;
        _stop.Dispose();
    }
}
