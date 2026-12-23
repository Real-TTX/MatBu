using System.Runtime.ExceptionServices;

namespace MatBu.Services.Repository;

/// <summary>
/// Brings blocks to the repository while the source is being read: asks for many at once which ones are missing, compresses those and hands them over, a few
/// batches at a time. Plain and compressed data together never need more than <paramref name="memoryLimit"/>; whoever adds blocks waits as long as
/// necessary. Blocks are added by one caller only; the first error ends everything and is thrown at the next call.
/// </summary>
public sealed class ChunkPipeline(IRepositorySession session, long memoryLimit, int senders, CancellationToken cancellationToken) : IAsyncDisposable
{
    private const int BatchCount = 256;
    // Plus one block of up to 4 MiB: the largest batch still goes over in one piece.
    private const int BatchBytes = 4 * 1024 * 1024;
    private const int RememberedBlocks = 200_000;

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _slots = new(senders, senders);

    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    private readonly Dictionary<List<Item>, Task> _running = [];
    private readonly HashSet<ChunkId> _handled = [];
    private List<Item> _batch = [];
    private long _batchBytes;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ExceptionDispatchInfo? _failure;
    private long _used, _peak, _newBytes, _sentBytes, _storedBytes;

    /// <summary>The caller has asked already, and adds only what is missing.</summary>
    public bool IsAsked { get; init; }
    /// <summary>Called by whoever adds blocks before it waits, and again each time some have arrived: over a slow line that takes minutes, and whoever watches the run must see that it moves.</summary>
    public Action? Moved { get; init; }
    internal LineLoad Line { get; init; } = new(session.IsRemote);

    /// <summary>One block on its way; either still plain or already in its stored form. <see cref="Reserved"/> is the memory counted for it.</summary>
    private readonly record struct Item(ChunkId Id, ChunkKind Kind, byte[]? Plain, StoredChunk? Stored, long Reserved);

    /// <summary>Plain bytes of the blocks the repository did not have.</summary>
    public long NewBytes => Interlocked.Read(ref _newBytes);
    /// <summary>What was handed over (compressed).</summary>
    public long SentBytes => Interlocked.Read(ref _sentBytes);
    /// <summary>What the repository stored of it.</summary>
    public long StoredBytes => Interlocked.Read(ref _storedBytes);
    /// <summary>The most memory that was ever in use for blocks.</summary>
    public long PeakBytes { get { lock (_gate) return _peak; } }

    /// <summary>Blocks that are known to be in the repository and safe from cleanup (those of an intact parent): nobody has to ask for them.</summary>
    public void Trust(IEnumerable<ChunkId> ids)
    {
        foreach (var id in ids) _handled.Add(id);
    }

    /// <summary>Takes a copy of <paramref name="plain"/>. The block is in the repository only after <see cref="DrainAsync"/> and a flush of the session.</summary>
    public async ValueTask<ChunkRef> AddAsync(ReadOnlyMemory<byte> plain, ChunkKind kind)
    {
        var id = ChunkId.Of(plain.Span);
        if (Remember(id))
        {
            // Twice the length: while it is being compressed both forms exist.
            await ReserveAsync(2L * plain.Length);
            Enqueue(new Item(id, kind, plain.ToArray(), null, 2L * plain.Length), plain.Length);
        }
        return new ChunkRef(id, plain.Length);
    }

    public async ValueTask AddAsync(StoredChunk chunk)
    {
        if (!Remember(chunk.Id)) return;
        await ReserveAsync(chunk.Data.Length);
        Enqueue(new Item(chunk.Id, chunk.Kind, null, chunk, chunk.Data.Length), chunk.Data.Length);
    }

    /// <summary>Everything added so far was accepted by the repository.</summary>
    public async Task DrainAsync()
    {
        Dispatch();
        while (true)
        {
            Task[] running;
            lock (_gate)
            {
                _failure?.Throw();
                if (_running.Count == 0) return;
                running = [.. _running.Values, _changed.Task];
            }
            Moved?.Invoke();
            await Task.WhenAny(running);
        }
    }

    /// <summary>False when the block was met before in this run: it is there or on its way, and if it does not arrive the run fails.</summary>
    private bool Remember(ChunkId id)
    {
        lock (_gate) _failure?.Throw();
        if (_handled.Count >= RememberedBlocks) _handled.Clear();
        return _handled.Add(id);
    }

    private async ValueTask ReserveAsync(long bytes)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                _failure?.Throw();
                if (_used == 0 || _used + bytes <= memoryLimit)
                {
                    _used += bytes;
                    _peak = Math.Max(_peak, _used);
                    return;
                }
                changed = _changed.Task;
            }
            // What waits for a full batch holds memory too and must get going.
            Dispatch();
            Moved?.Invoke();
            await changed.WaitAsync(cancellationToken);
        }
    }

    private void Release(long bytes)
    {
        TaskCompletionSource changed;
        lock (_gate)
        {
            _used -= bytes;
            changed = _changed;
            _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    private void Enqueue(Item item, int length)
    {
        _batch.Add(item);
        _batchBytes += length;
        if (_batch.Count >= BatchCount || _batchBytes >= BatchBytes) Dispatch();
    }

    private void Dispatch()
    {
        if (_batch.Count == 0) return;
        var batch = _batch;
        _batch = [];
        _batchBytes = 0;
        lock (_gate) _running.Add(batch, Task.Run(() => SendAsync(batch), CancellationToken.None));
    }

    private async Task SendAsync(List<Item> batch)
    {
        try
        {
            await _slots.WaitAsync(_stop.Token);
            try
            {
                var missing = IsAsked ? null : await session.MissingAsync([.. batch.Select(item => item.Id)], _stop.Token);
                if (missing is not null && missing.Length != batch.Count) throw new RepositoryException("Das Repository hat auf eine Frage nach Blöcken unvollständig geantwortet.");
                var chunks = new Queue<StoredChunk>();
                for (var index = 0; index < batch.Count; index++)
                {
                    var item = batch[index];
                    // The list must not hold on to what is no longer needed.
                    batch[index] = default;
                    if (missing?[index] == false)
                    {
                        Release(item.Reserved);
                        continue;
                    }
                    var chunk = item.Stored ?? ChunkCodec.Encode(item.Id, item.Kind, item.Plain);
                    if (item.Reserved > chunk.Data.Length) Release(item.Reserved - chunk.Data.Length);
                    chunks.Enqueue(chunk);
                }
                while (chunks.Count > 0) await PutAsync(chunks);
            }
            finally { _slots.Release(); }
        }
        catch (Exception exception)
        {
            lock (_gate) _failure ??= ExceptionDispatchInfo.Capture(exception);
            await _stop.CancelAsync();
            Release(0);
        }
        finally
        {
            lock (_gate) _running.Remove(batch);
        }
    }

    /// <summary>As many of them as go over in one request, so that what has arrived counts and frees its memory.</summary>
    private async Task PutAsync(Queue<StoredChunk> chunks)
    {
        var piece = new List<StoredChunk>();
        long bytes = 0;
        var limit = session.PreferredPutLength;
        do
        {
            piece.Add(chunks.Dequeue());
            bytes += piece[^1].Data.Length;
        }
        while (chunks.Count > 0 && bytes < limit);
        Interlocked.Add(ref _storedBytes, await Line.RunAsync(bytes, () => session.PutAsync(piece, _stop.Token), _stop.Token));
        Interlocked.Add(ref _sentBytes, bytes);
        Interlocked.Add(ref _newBytes, piece.Sum(chunk => (long)chunk.RawLength));
        Release(bytes);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        Task[] running;
        lock (_gate) running = [.. _running.Values];
        await Task.WhenAll(running);
        _stop.Dispose();
        _slots.Dispose();
    }
}
