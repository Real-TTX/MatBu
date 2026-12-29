namespace MatBu.Services.Repository;

/// <summary>
/// A session whose repository is not in this process. Everything is split into pieces the line can take; what comes back is compared with what was asked for,
/// but the blocks themselves are checked by whoever uses them (<see cref="RepositoryReader"/>).
/// </summary>
public sealed class RemoteRepositorySession(IRepositoryTransport transport, SessionInfo info, RepositoryConnectionOptions? options = null) : IRepositorySession
{
    private readonly RepositoryConnectionOptions _options = options ?? new RepositoryConnectionOptions();
    private int _closed;

    public SessionInfo Info => info;
    public bool IsRemote => true;
    public int PreferredPutLength => Math.Min(RepositoryWire.MaximumPutLength, (transport as IPacedTransport)?.PreferredPutLength ?? RepositoryWire.MaximumPutLength);

    /// <summary>The way to the repository, to hand the session on to another MatBu without unpacking anything in between.</summary>
    public IRepositoryTransport Transport => transport;

    public async Task<bool[]> MissingAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken)
    {
        var missing = new bool[ids.Count];
        for (var start = 0; start < ids.Count; start += RepositoryWire.MaximumMissing)
        {
            var count = Math.Min(RepositoryWire.MaximumMissing, ids.Count - start);
            var answer = await transport.InvokeAsync(RepositoryWire.Missing, RepositoryWire.EncodeIds(ids, start, count), cancellationToken);
            RepositoryWire.DecodeBits(answer, count).CopyTo(missing, start);
        }
        return missing;
    }

    public async Task<long> PutAsync(IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken)
    {
        long stored = 0;
        for (var start = 0; start < chunks.Count;)
        {
            var limit = PreferredPutLength;
            var end = start;
            var length = 0;
            do length += PackFormat.RecordHeaderLength + chunks[end++].Data.Length;
            while (end < chunks.Count && end - start < RepositoryWire.MaximumRecords && length < limit);
            stored += RepositoryWire.DecodePutAnswer(await PutAsync(chunks, start, end - start, length, cancellationToken));
            start = end;
        }
        return stored;
    }

    private Task<byte[]> PutAsync(IReadOnlyList<StoredChunk> chunks, int start, int count, int length, CancellationToken cancellationToken) => _options.Puts is { } line
        ? line.RunAsync(length, () => SendAsync(chunks, start, count, length, cancellationToken), cancellationToken)
        : SendAsync(chunks, start, count, length, cancellationToken);

    private async Task<byte[]> SendAsync(IReadOnlyList<StoredChunk> chunks, int start, int count, int length, CancellationToken cancellationToken)
    {
        if (transport is not IBufferedTransport buffered) return await transport.InvokeAsync(RepositoryWire.Put, RepositoryWire.EncodeRecords(chunks, start, count), cancellationToken);
        // The blocks are copied into one body only when there is memory for it.
        using var room = await buffered.Requests.ReserveAsync(length, cancellationToken);
        return await buffered.InvokeReservedAsync(RepositoryWire.Put, RepositoryWire.EncodeRecords(chunks, start, count), cancellationToken);
    }

    public Task FlushAsync(CancellationToken cancellationToken) => transport.InvokeAsync(RepositoryWire.Flush, default, cancellationToken);

    public async Task<SnapshotInfo> CommitAsync(SnapshotDocument snapshot, CancellationToken cancellationToken)
    {
        var body = RepositoryWire.EncodeSnapshotRequest(snapshot);
        if (body.Length > RepositoryWire.MaximumBodyLength) throw new RepositoryException("Die Version enthält zu viele Einträge für die Verbindung zwischen zwei MatBu. Bitte die Quelle auf mehrere Aufträge verteilen.");
        var committed = RepositoryWire.FromJson<SnapshotInfo>(await transport.InvokeAsync(RepositoryWire.Commit, body, cancellationToken));
        // Whatever else may answer here: only a version with a name is a completed version.
        return committed is { Id.Length: > 0 } ? committed : throw new RepositoryException("Das Repository hat die Version nicht bestätigt.");
    }

    public async Task<IReadOnlyList<StoredChunk>> ReadAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return [];
        var count = Math.Min(RepositoryWire.MaximumRead, ids.Count);
        var chunks = RepositoryWire.DecodeRecords(await transport.InvokeAsync(RepositoryWire.Read, RepositoryWire.EncodeIds(ids, 0, count), cancellationToken));
        if (chunks.Count == 0 || chunks.Count > count) throw new RepositoryException("Das Repository hat nicht die verlangten Blöcke geliefert.");
        for (var index = 0; index < chunks.Count; index++)
            if (chunks[index].Id != ids[index]) throw new RepositoryException("Das Repository hat einen anderen Block geliefert als verlangt.");
        return chunks;
    }

    public async Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string? group, CancellationToken cancellationToken) =>
        RepositoryWire.FromJson<List<SnapshotInfo>>(await transport.InvokeAsync(RepositoryWire.List, RepositoryWire.EncodeListRequest(group), cancellationToken));

    public async Task<IReadOnlyList<string>> ListDeletedSnapshotsAsync(CancellationToken cancellationToken) =>
        RepositoryWire.FromJson<List<string>>(await transport.InvokeAsync(RepositoryWire.Deleted, default, cancellationToken));

    public async Task<SnapshotDocument?> GetSnapshotAsync(string snapshotId, CancellationToken cancellationToken) =>
        await transport.InvokeAsync(RepositoryWire.Get, RepositoryWire.EncodeGetRequest(snapshotId), cancellationToken) is { Length: > 0 } answer ? RepositoryWire.FromJson<SnapshotDocument>(answer) : null;

    public async Task<int> DeleteSnapshotsAsync(IReadOnlyList<string> snapshotIds, CancellationToken cancellationToken) =>
        RepositoryWire.DecodeDeleteAnswer(await transport.InvokeAsync(RepositoryWire.Delete, RepositoryWire.EncodeDeleteRequest(snapshotIds), cancellationToken));

    public Task MarkSnapshotAsync(string snapshotId, string? notes, bool? isProtected, CancellationToken cancellationToken) =>
        transport.InvokeAsync(RepositoryWire.Mark, RepositoryWire.EncodeMarkRequest(snapshotId, notes, isProtected), cancellationToken);

    public async Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken) =>
        RepositoryWire.FromJson<RepositoryStatus>(await transport.InvokeAsync(RepositoryWire.Status, default, cancellationToken));

    public async Task<MaintenanceResult> MaintainAsync(MaintenanceRequest request, CancellationToken cancellationToken) =>
        RepositoryWire.FromJson<MaintenanceResult>(await transport.InvokeAsync(RepositoryWire.Maintain, RepositoryJson.ToBytes(request), cancellationToken));

    public Task KeepAliveAsync(CancellationToken cancellationToken) => transport.InvokeAsync(RepositoryWire.KeepAlive, default, cancellationToken);

    /// <summary>Tells the other side, but does not wait for one that is gone: it closes a session nobody uses by itself.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        using var limit = new CancellationTokenSource(_options.CloseWithin);
        try { await transport.InvokeAsync(RepositoryWire.Close, default, limit.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidDataException) { }
        await transport.DisposeAsync();
    }
}

/// <summary>A way to a repository that knows how much of it fits through in a sensible time.</summary>
internal interface IPacedTransport : IRepositoryTransport
{
    int PreferredPutLength { get; }
}

/// <summary>Brings the operations to a session in this process.</summary>
public sealed class LocalRepositoryTransport(IRepositorySession session) : IRepositoryTransport
{
    public Task<byte[]> InvokeAsync(string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) => RepositoryWire.HandleAsync(session, operation, body, cancellationToken);
    public ValueTask DisposeAsync() => session.DisposeAsync();
}

/// <summary>
/// Finds the size of a put that takes about as long as it should. Several at a time share the line, so each one measures its own share, and what the target
/// needs for writing counts as well: a slow place anywhere on the way makes the pieces smaller, never the time longer.
/// </summary>
internal sealed class PutPacer(TimeSpan time)
{
    private const int Smallest = 64 * 1024;
    private const int First = 1024 * 1024;
    private readonly Lock _gate = new();
    private int _length = First;

    public int Length { get { lock (_gate) return _length; } }

    public void Finished(int length, TimeSpan elapsed)
    {
        lock (_gate)
        {
            var fitting = length * (time / (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.FromTicks(1)));
            if (elapsed > time * 1.33) _length = (int)Math.Clamp(fitting, Smallest, _length);
            // A small one was quick because it was small; it says nothing about the line.
            else if (elapsed < time * 0.67 && length >= _length / 2) _length = (int)Math.Clamp(Math.Min(fitting, _length * 4.0), _length, RepositoryWire.MaximumPutLength);
        }
    }

    /// <summary>It did not get through at all.</summary>
    public void Failed()
    {
        lock (_gate) _length = Math.Max(Smallest, _length / 2);
    }
}
