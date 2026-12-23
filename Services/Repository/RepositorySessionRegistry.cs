using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;

namespace MatBu.Services.Repository;

/// <summary>
/// The sessions at the Primary that a Secondary may use over HTTP (Api/RepositoryApi.cs). Each belongs to one Secondary; the repository behind it lies at the
/// Primary (<see cref="LocalRepositoryTransport"/>) or behind another Secondary (<see cref="RepositoryRelay"/>). They live in memory only: after a restart they are
/// gone, the Secondary learns that and the run opens a new one.
/// </summary>
public sealed class RepositorySessionRegistry : IAsyncDisposable, IDisposable
{
    private readonly ConcurrentDictionary<string, RegisteredSession> _sessions = new();
    private readonly ILogger<RepositorySessionRegistry> _logger;
    private readonly Timer _watch;

    public RepositorySessionRegistry(ILogger<RepositorySessionRegistry> logger, RepositoryConnectionOptions? options = null)
    {
        _logger = logger;
        Options = options ?? new RepositoryConnectionOptions();
        Requests = new BodyBudget(Options.RequestBytes);
        var interval = TimeSpan.FromTicks(Math.Min(Options.SessionIdle.Ticks, Options.LargeAnswerLifetime.Ticks) / 4);
        _watch = new Timer(_ => Watch(), null, interval, interval);
    }

    internal RepositoryConnectionOptions Options { get; }
    /// <summary>The memory for requests to repositories of the Primary itself.</summary>
    internal BodyBudget Requests { get; }
    public int Count => _sessions.Count;

    /// <summary>
    /// Lets a Secondary use this way to a repository and returns the id of the session it has to name. The registry owns the transport from now on.
    /// <paramref name="purpose"/> decides what the Secondary may do: one that writes backups must not be able to delete old ones (it may be the infected computer).
    /// </summary>
    public string Register(IRepositoryTransport transport, long instanceId, SessionInfo info, SessionPurpose purpose = SessionPurpose.Backup)
    {
        var session = new RegisteredSession(this, NewId(), instanceId, transport, info, purpose, _logger);
        _sessions[session.Id] = session;
        return session.Id;
    }

    /// <summary>The same for a session that is already open. One behind another Secondary is handed on without unpacking its blocks here.</summary>
    public string Register(IRepositorySession session, long instanceId, SessionPurpose purpose = SessionPurpose.Backup) =>
        Register(session is RemoteRepositorySession remote ? remote.Transport : new LocalRepositoryTransport(session), instanceId, session.Info, purpose);

    /// <summary>Closes the session, also when the Secondary has done so before.</summary>
    public async Task ReleaseAsync(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out var session)) await session.CloseAsync();
    }

    /// <summary>Closes all sessions of one Secondary or computer, or only those for one <paramref name="purpose"/>.</summary>
    public Task ReleaseAllAsync(long instanceId, SessionPurpose? purpose = null) =>
        Task.WhenAll(_sessions.Values.Where(session => session.InstanceId == instanceId && (purpose is null || session.Purpose == purpose)).Select(session => ReleaseAsync(session.Id)));

    internal RegisteredSession? Find(string sessionId) => _sessions.GetValueOrDefault(sessionId);

    internal static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    private void Watch()
    {
        foreach (var session in _sessions.Values)
        {
            session.Forget();
            if (session.IdleTime <= Options.SessionIdle) continue;
            _logger.LogWarning("Repository session {Session} of instance {Instance} was not used for {Idle} and is closed", RepositoryHeaders.Short(session.Id), session.InstanceId, Options.SessionIdle);
            _ = ReleaseAsync(session.Id);
        }
        LimitAnswers();
    }

    /// <summary>Answers nobody has fetched must not fill the memory. A forgotten one costs the Secondary a new request with the same result.</summary>
    internal void LimitAnswers()
    {
        var waiting = _sessions.Values.SelectMany(session => session.LargeAnswers()).OrderByDescending(item => item.FinishedAt).ToList();
        long bytes = 0;
        foreach (var (session, operation, _, length) in waiting)
        {
            bytes += length;
            if (bytes > Options.AnswerBytes) session.Forget(operation);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _watch.DisposeAsync();
        await Task.WhenAll(_sessions.Keys.Select(ReleaseAsync));
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

internal enum OperationState { Finished, Pending, Unknown, Busy }

internal readonly record struct RepositoryAnswer(bool IsError, byte[] Body);

/// <summary>An operation a Secondary has asked for; <see cref="Work"/> never fails, an error is an answer too.</summary>
internal sealed class RegisteredOperation(Guid id, string name)
{
    public Guid Id => id;
    public string Name => name;
    public Task<RepositoryAnswer> Work { get; set; } = null!;
    /// <summary>0 = still running.</summary>
    public long FinishedAt { get; set; }
    public int Length { get; set; }
}

/// <summary>One session and what was asked of it lately, so that a request that arrives twice is carried out once.</summary>
internal sealed class RegisteredSession(RepositorySessionRegistry registry, string id, long instanceId, IRepositoryTransport transport, SessionInfo info, SessionPurpose purpose, ILogger logger)
{
    /// <summary>Larger answers (blocks, long lists) are kept only until they were delivered.</summary>
    private const int SmallAnswer = 64 * 1024;
    private const int MaximumFinished = 1024;
    private const int MaximumRunning = 64;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, RegisteredOperation> _operations = [];
    private readonly LinkedList<RegisteredOperation> _finished = [];
    private readonly CancellationTokenSource _closing = new();
    private bool _closed;
    private int _requests;
    private long _lastUse = Stopwatch.GetTimestamp();

    public string Id => id;
    public long InstanceId => instanceId;
    public SessionPurpose Purpose => purpose;
    public SessionInfo Info => info;
    /// <summary>How long nobody has asked for anything, not even for the answer of an operation that is still running.</summary>
    public TimeSpan IdleTime { get { lock (_gate) return _requests > 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_lastUse); } }

    public void Enter()
    {
        lock (_gate) _requests++;
    }

    public void Leave()
    {
        lock (_gate)
        {
            _requests--;
            _lastUse = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// Carries out an operation, or waits for the one with this id when it is known already. The work goes on when the request that asked for it ends.
    /// <paramref name="receive"/> reads the body; that happens only when there is memory for it.
    /// </summary>
    public async Task<(OperationState State, RegisteredOperation? Operation, RepositoryAnswer Answer)> InvokeAsync(
        Guid requestId, string name, bool isRepeat, long? length, Func<CancellationToken, Task<byte[]>> receive, CancellationToken cancellationToken)
    {
        RegisteredOperation? operation;
        lock (_gate) operation = _operations.GetValueOrDefault(requestId);
        if (operation is not null && operation.Name != name) return Refuse(new InvalidDataException("Die Kennung dieser Anfrage gehört zu einer anderen Operation."), name);
        if (operation is null)
        {
            if (!IsAllowed(name)) return Refuse(new RepositoryException("Über diese Verbindung ist das im Repository nicht erlaubt."), name);
            if (isRepeat) return (OperationState.Unknown, null, default);
            var room = await ((transport as IBufferedTransport)?.Requests ?? registry.Requests).TryReserveAsync(length ?? RepositoryWire.MaximumBodyLength, registry.Options.AnswerWithin, cancellationToken);
            if (room is null) return (OperationState.Busy, null, default);
            try
            {
                var body = await receive(cancellationToken);
                operation = Start(requestId, name, body, ref room);
            }
            // Whoever sends it waits a moment and sends it again; meanwhile what is running gives its memory back.
            catch (OutOfMemoryException) { return (OperationState.Busy, null, default); }
            finally { room?.Dispose(); }
            if (operation is null) return (OperationState.Busy, null, default);
        }
        try { return (OperationState.Finished, operation, await operation.Work.WaitAsync(registry.Options.AnswerWithin, cancellationToken)); }
        catch (TimeoutException) { return (OperationState.Pending, operation, default); }
    }

    private bool IsAllowed(string name) => name switch
    {
        RepositoryWire.Read or RepositoryWire.List or RepositoryWire.Deleted or RepositoryWire.Get or RepositoryWire.Status or RepositoryWire.KeepAlive => true,
        RepositoryWire.Missing or RepositoryWire.Put or RepositoryWire.Flush or RepositoryWire.Commit => purpose != SessionPurpose.Read,
        RepositoryWire.Delete or RepositoryWire.Mark or RepositoryWire.Maintain => purpose == SessionPurpose.Manage,
        // Above all "open": a relayed session passes everything on, and only the Primary decides what another Secondary opens.
        _ => false
    };

    private (OperationState, RegisteredOperation?, RepositoryAnswer) Refuse(Exception reason, string name) =>
        (OperationState.Finished, null, new RepositoryAnswer(true, RepositoryWire.EncodeError(reason, logger, name)));

    /// <summary>Takes the room for the body over, until the operation is through; null when too much is running.</summary>
    private RegisteredOperation? Start(Guid requestId, string name, byte[] body, ref IDisposable? room)
    {
        lock (_gate)
        {
            // The same request over two connections, the older one of which the Secondary has given up.
            if (_operations.TryGetValue(requestId, out var known)) return known;
            if (_operations.Count - _finished.Count >= MaximumRunning) return null;
            var operation = new RegisteredOperation(requestId, name);
            var taken = room!;
            room = null;
            operation.Work = Task.Run(() => RunAsync(operation, body, taken));
            _operations.Add(requestId, operation);
            return operation;
        }
    }

    private async Task<RepositoryAnswer> RunAsync(RegisteredOperation operation, byte[] body, IDisposable room)
    {
        RepositoryAnswer answer;
        try
        {
            _closing.Token.ThrowIfCancellationRequested();
            answer = new RepositoryAnswer(false, transport is IBufferedTransport buffered
                ? await buffered.InvokeReservedAsync(operation.Name, body, _closing.Token)
                : await transport.InvokeAsync(operation.Name, body, _closing.Token));
        }
        catch (Exception exception) { answer = new RepositoryAnswer(true, RepositoryWire.EncodeError(exception, logger, operation.Name)); }
        finally { room.Dispose(); }
        lock (_gate)
        {
            operation.FinishedAt = Stopwatch.GetTimestamp();
            operation.Length = answer.Body.Length;
            _finished.AddLast(operation);
        }
        if (answer.Body.Length > SmallAnswer) registry.LimitAnswers();
        return answer;
    }

    /// <summary>The answer was written to the line. A small one stays for a while, in case it did not arrive.</summary>
    public void Delivered(RegisteredOperation operation)
    {
        if (operation.Length > SmallAnswer) Forget(operation);
    }

    public void Forget(RegisteredOperation operation)
    {
        lock (_gate)
            if (_finished.Remove(operation)) _operations.Remove(operation.Id);
    }

    public void Forget()
    {
        lock (_gate)
        {
            for (var node = _finished.First; node is not null;)
            {
                var next = node.Next;
                var age = Stopwatch.GetElapsedTime(node.Value.FinishedAt);
                if (_finished.Count > MaximumFinished || age > (node.Value.Length > SmallAnswer ? registry.Options.LargeAnswerLifetime : registry.Options.AnswerLifetime))
                {
                    _finished.Remove(node);
                    _operations.Remove(node.Value.Id);
                }
                node = next;
            }
        }
    }

    public IReadOnlyList<(RegisteredSession Session, RegisteredOperation Operation, long FinishedAt, int Length)> LargeAnswers()
    {
        lock (_gate) return [.. _finished.Where(item => item.Length > SmallAnswer).Select(item => (this, item, item.FinishedAt, item.Length))];
    }

    public async Task CloseAsync()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
        }
        await _closing.CancelAsync();
        try { await transport.DisposeAsync(); }
        catch (Exception exception) { logger.LogWarning(exception, "Repository session {Session} could not be closed properly", RepositoryHeaders.Short(id)); }
    }
}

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

public static class RepositoryConnectionServices
{
    /// <summary>What a repository in another MatBu needs, on both sides: the registry and the relay of a Primary, the HTTP client of a Secondary.</summary>
    public static IServiceCollection AddRepositoryConnection(this IServiceCollection services)
    {
        services.AddSingleton<RepositorySessionRegistry>();
        services.AddSingleton<RepositoryRelay>();
        // No limit for the total time: a slow line takes as long as it takes. No log of single requests: a backup makes thousands of them, and their headers carry
        // the token; for the same reason no redirect is followed to somewhere else.
        services.AddHttpClient(PrimaryRepositoryTransport.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                var handler = MatBuLine.CreateHandler();
                handler.AllowAutoRedirect = false;
                return handler;
            })
            .RemoveAllLoggers();
        return services;
    }
}
