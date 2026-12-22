using System.Collections.Concurrent;
using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>What all parts of a receiver share.</summary>
internal sealed record ReceiverContext(IProxmoxReceiverBackend Backend, ProxmoxReceiverOptions Options, ILogger Logger)
{
    /// <summary>For repositories that do not lie in this process (see <see cref="ProxmoxReceiverOptions.CacheFolder"/>).</summary>
    public MetadataCache? Cache { get; } = Options.CacheFolder.Length > 0 ? new MetadataCache(Options.CacheFolder) : null;
    public MemoryBudget Memory { get; } = new(Options.MemoryLimit);
    /// <summary>Whether a repository takes anything at the moment, over all sessions that write into it.</summary>
    public ConcurrentDictionary<string, StallWatch> Targets { get; } = [];
}

/// <summary>Notices when things that were begun do not come to an end any more.</summary>
internal sealed class StallWatch(TimeProvider clock)
{
    private readonly Lock _gate = new();
    private int _open;
    private long _lastProgress;

    public void Begin()
    {
        lock (_gate)
            if (_open++ == 0) _lastProgress = clock.GetTimestamp();
    }

    public void End(bool succeeded)
    {
        lock (_gate)
        {
            _open--;
            if (succeeded) _lastProgress = clock.GetTimestamp();
        }
    }

    /// <summary>Something is open, and for this long nothing has succeeded.</summary>
    public bool IsStalled(TimeSpan patience)
    {
        lock (_gate) return _open > 0 && clock.GetElapsedTime(_lastProgress) > patience;
    }
}

/// <summary>
/// A connection of a Proxmox client after it was switched to HTTP/2. Everything a client may do in it was decided before: which group it writes, which version
/// it reads. Requests come in parallel.
/// </summary>
internal abstract class ReceiverSession(ReceiverContext context) : IAsyncDisposable
{
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(30);
    /// <summary>After an error the client gets this long to read the reason and to end the connection itself.</summary>
    private static readonly TimeSpan Farewell = TimeSpan.FromSeconds(2);

    private readonly CancellationTokenSource _work = new();
    private readonly CancellationTokenSource _connection = new();
    private readonly Lock _state = new();
    private Task _watch = Task.CompletedTask;
    private string? _error;
    private string? _abortReason;
    private readonly StallWatch _storing = new(context.Options.Clock);
    private readonly StallWatch _waiting = new(context.Options.Clock);
    private volatile bool _isDone;

    protected ReceiverContext Context { get; } = context;
    /// <summary>Ends when the session does; for everything done at the repository.</summary>
    protected CancellationToken Work => _work.Token;
    /// <summary>Ends when the connection has to be closed from this side.</summary>
    public CancellationToken Connection => _connection.Token;
    /// <summary>The first thing that went wrong (German).</summary>
    public string? Error { get { lock (_state) return _error; } }
    /// <summary>Set when this side ended the session: running requests are answered with it.</summary>
    public string? AbortReason { get { lock (_state) return _abortReason; } }
    /// <summary>The other side has ended the connection: what was still running is stopped, and that is no error of its own.</summary>
    public bool IsLeft => _work.IsCancellationRequested && AbortReason is null;

    public abstract Task HandleAsync(ReceiverRequest request);

    protected virtual Task KeepAliveAsync() => Task.CompletedTask;

    /// <summary>Starts to watch the target and to keep the session at the repository alive.</summary>
    public void Start() => _watch = WatchAsync();

    /// <summary>The version is written: from here on it does not matter any more what becomes of the target or the client.</summary>
    protected void EndWatch() => _isDone = true;

    /// <summary>True for the first error; everything after it is only a consequence.</summary>
    public bool NoteError(string message)
    {
        lock (_state)
        {
            if (_error is not null) return false;
            _error = message;
            return true;
        }
    }

    /// <summary>Ends all work at once, answers what is still open with the reason and closes the connection a moment later.</summary>
    public void Abort(string reason, bool atOnce = false)
    {
        lock (_state)
        {
            _error ??= reason;
            _abortReason ??= reason;
        }
        _work.Cancel();
        if (atOnce) _connection.Cancel();
        else _connection.CancelAfter(Farewell);
    }

    /// <summary>What this session writes into; null if it writes nothing.</summary>
    protected virtual StallWatch? Target => null;

    /// <summary>Gives a block to the target.</summary>
    protected async Task<T> StoreAsync<T>(Func<Task<T>> action)
    {
        _storing.Begin();
        Target?.Begin();
        var succeeded = false;
        try
        {
            var result = await action();
            succeeded = true;
            return result;
        }
        finally
        {
            _storing.End(succeeded);
            Target?.End(succeeded);
        }
    }

    /// <summary>Waits until the next block may be received; a share of the memory for one repository, and most of that for one session.</summary>
    protected async Task<IDisposable> AcquireMemoryAsync(string owner, long bytes, long ownerLimit, CancellationToken cancellationToken)
    {
        _waiting.Begin();
        IDisposable? memory = null;
        // A client that dies in the middle of its blocks holds their memory for a while. The rest of the share is for the others.
        try { return memory = await Context.Memory.AcquireAsync(this, owner, bytes, ownerLimit * 3 / 4, ownerLimit, cancellationToken); }
        finally { _waiting.End(memory is not null); }
    }

    /// <summary>
    /// Nothing of this session gets through to its target. The connection is given up then: on the other side a running guest waits until its old blocks are
    /// safe, and a failed backup is better than a frozen guest. Waiting for memory alone is not enough; it may also be held by clients on slow lines.
    /// </summary>
    private bool IsStalled(TimeSpan patience) => _storing.IsStalled(patience) || _waiting.IsStalled(patience) && Target?.IsStalled(patience) == true;

    private async Task WatchAsync()
    {
        var patience = Context.Options.StallTimeout;
        var pause = TimeSpan.FromTicks(Math.Clamp(patience.Ticks / 6, TimeSpan.FromMilliseconds(20).Ticks, TimeSpan.FromSeconds(10).Ticks));
        var lastKeepAlive = Context.Options.Clock.GetTimestamp();
        var keepAlive = Task.CompletedTask;
        try
        {
            while (true)
            {
                await Task.Delay(pause, Context.Options.Clock, Work);
                if (_isDone) return;
                if (IsStalled(patience))
                {
                    Context.Logger.LogWarning("A Proxmox session is given up: its target has not taken anything for {Time}", patience);
                    Abort($"Das Ziel der Sicherung hat seit {patience.TotalSeconds:0} Sekunden nichts mehr angenommen. Die Sicherung wurde beendet, damit der Gast nicht stehen bleibt.");
                    return;
                }
                if (!keepAlive.IsCompleted) continue;
                await keepAlive;
                if (Context.Options.Clock.GetElapsedTime(lastKeepAlive) < KeepAliveInterval) continue;
                lastKeepAlive = Context.Options.Clock.GetTimestamp();
                keepAlive = KeepAliveAsync();
            }
        }
        catch (Exception) when (Work.IsCancellationRequested || _isDone) { }
        catch (Exception ex)
        {
            Context.Logger.LogWarning(ex, "The repository session of a Proxmox client is lost");
            Abort(ex is RepositoryException ? ex.Message : $"Die Verbindung zum Repository ist verloren gegangen: {ex.Message}");
        }
    }

    /// <summary>Fills the buffer from the body of a request. A client that stops in the middle of a block must not hold its memory forever.</summary>
    protected async Task ReadExactlyAsync(ReceiverRequest request, Memory<byte> buffer)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Aborted, Work);
        while (buffer.Length > 0)
        {
            timeout.CancelAfter(Context.Options.ReceiveTimeout);
            int read;
            try { read = await request.ReadAsync(buffer, timeout.Token); }
            catch (OperationCanceledException) when (!request.Aborted.IsCancellationRequested && !Work.IsCancellationRequested)
            {
                Abort("Der Proxmox-Host hat mitten in einem Block aufgehört zu senden.");
                throw;
            }
            if (read == 0) throw new ReceiverException("Ein Block von Proxmox ist kürzer als angekündigt.");
            buffer = buffer[read..];
        }
    }

    protected static async Task EnsureEndAsync(ReceiverRequest request)
    {
        if (await request.ReadAsync(new byte[1], request.Aborted) != 0) throw new ReceiverException("Ein Block von Proxmox ist länger als angekündigt.");
    }

    protected static async Task DiscardBodyAsync(ReceiverRequest request)
    {
        await request.Context.Request.Body.CopyToAsync(Stream.Null, request.Aborted);
        await request.AnswerAsync(null);
    }

    public virtual async ValueTask DisposeAsync()
    {
        await _work.CancelAsync();
        await _connection.CancelAsync();
        await _watch;
    }
}

/// <summary>A session that works on a repository.</summary>
internal abstract class RepositoryClientSession(ReceiverContext context, IRepositorySession repository) : ReceiverSession(context)
{
    protected IRepositorySession Repository { get; } = repository;
    protected RepositoryReader Reader { get; } = new(repository, context.Cache);

    protected override Task KeepAliveAsync() => Repository.KeepAliveAsync(Work);

    // ---- Files of a version -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Sends an index or a small file exactly as the client once delivered it. <paramref name="use"/> sees every list of blocks before it goes out. If something
    /// cannot be read in between, the answer is cut off, never ended as if it were complete.
    /// </summary>
    protected async Task SendArchiveAsync(ReceiverRequest request, ProxmoxArchive archive, Action<ChunkRef[]> use, CancellationToken cancellationToken)
    {
        var response = request.Context.Response;
        response.ContentType = "application/octet-stream";
        if (archive.Form == ProxmoxIndex.Blob)
        {
            response.ContentLength = archive.Size;
            await foreach (var part in Reader.ReadAsync(archive.Parts, ProxmoxBackupSession.IsSmallBlob(archive.Size), cancellationToken)) await response.Body.WriteAsync(part, cancellationToken);
            return;
        }
        long offset = 0;
        var isFirst = true;
        await foreach (var blocks in ReadListsAsync(archive, cancellationToken))
        {
            // The head goes out only when the first list is there: until then an error can still be answered with its reason.
            if (isFirst) await response.Body.WriteAsync(ProxmoxIndex.CreateHeader(archive), cancellationToken);
            isFirst = false;
            use(blocks);
            await response.Body.WriteAsync(ProxmoxIndex.CreateEntries(archive.Form == ProxmoxIndex.Fixed, blocks, ref offset), cancellationToken);
        }
        if (isFirst) await response.Body.WriteAsync(ProxmoxIndex.CreateHeader(archive), cancellationToken);
    }

    protected async IAsyncEnumerable<ChunkRef[]> ReadListsAsync(ProxmoxArchive archive, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var list in Reader.ReadAsync(archive.Lists, isMetadata: true, cancellationToken)) yield return ChunkList.Decode(list.Span);
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await Repository.DisposeAsync();
    }
}
