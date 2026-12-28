using System.Collections.Concurrent;
using System.Diagnostics;
using MatBu.Models;

namespace MatBu.Services.Repository;

/// <summary>
/// The way of the Primary to a repository behind a Secondary, which only makes outgoing connections: calls wait here until the Secondary fetches them (a held
/// poll, so without delay), and it brings the answers back (<see cref="RepositoryHostClient"/>, Api/RepositoryApi.cs). Bodies pass through as they are, never
/// through a file, and only so many at a time as fit into the memory set aside for them.
/// <para>A call without an answer or a sign of life is handed out again; the Secondary recognises one it is still working on. If that does not help either, the
/// session is lost and the run has to open a new one: nothing hangs.</para>
/// </summary>
public sealed class RepositoryRelay : IAsyncDisposable, IDisposable
{
    // A delivery that breaks is repeated at once; one that breaks every time does not go on for ever.
    private const int MaximumFailedDeliveries = 20;
    private const string NotConnected = "Die Secondary, bei der das Repository liegt, ist nicht verbunden oder zu alt dafür. Bitte prüfen, ob MatBu dort läuft und auf demselben Stand ist.";
    private const string Gone = "Die Verbindung zu der Secondary, bei der das Repository liegt, ist abgerissen. Der Lauf muss sie neu öffnen.";

    private readonly Lock _gate = new();
    private readonly LinkedList<RelayCall> _queue = [];
    private readonly LinkedList<Poller> _pollers = [];
    private readonly Dictionary<string, RelayCall> _calls = [];
    private readonly HashSet<RelaySession> _sessions = [];
    private readonly Dictionary<(long Instance, string Host), long> _contacts = [];
    /// <summary>The calls that have opened a session, for a while.</summary>
    private readonly Dictionary<string, (long Instance, string Host, long At)> _opened = [];
    private readonly ILogger<RepositoryRelay> _logger;
    private readonly LineLimits? _limits;
    private readonly ConcurrentDictionary<long, LimitedReads> _reads = [];
    private readonly Timer _watch;
    private bool _disposed;

    private sealed record Poller(long InstanceId, string HostId, TaskCompletionSource<RelayCall?> Source);

    public RepositoryRelay(ILogger<RepositoryRelay> logger, RepositoryConnectionOptions? options = null, LineLimits? limits = null)
    {
        _logger = logger;
        _limits = limits;
        Options = options ?? new RepositoryConnectionOptions();
        Requests = new BodyBudget(Options.RelayRequestBytes);
        Answers = new BodyBudget(Options.RelayAnswerBytes);
        var interval = TimeSpan.FromTicks(Math.Min(Math.Min(Options.CallSilence.Ticks, Options.ReplacedAfter.Ticks), Options.OpenPatience.Ticks) / 8);
        _watch = new Timer(_ => Watch(), null, interval, interval);
    }

    internal RepositoryConnectionOptions Options { get; }
    /// <summary>Apart from <see cref="Answers"/>: requests wait until an answer frees their room, so answers must never wait for requests.</summary>
    internal BodyBudget Requests { get; }
    internal BodyBudget Answers { get; }
    internal BodyBudget RequestsTo(long instanceId) => _limits?.MemoryFor(instanceId, LineDirection.ToSite, Requests) ?? Requests;
    internal BodyBudget AnswersFrom(long instanceId) => _limits?.MemoryFor(instanceId, LineDirection.FromSite, Answers) ?? Answers;
    /// <summary>One for all sessions of a site, because they share its line.</summary>
    internal LimitedReads? ReadsFrom(long instanceId) => _limits is null ? null : _reads.GetOrAdd(instanceId, id => new LimitedReads(_limits.Line(id, LineDirection.FromSite), Options.AnswerWithin / 5));
    /// <summary>Changes with every start: a Secondary closes what it opened for an earlier one.</summary>
    internal string StartId { get; } = RepositorySessionRegistry.NewId();

    /// <summary>The memory bodies occupy here at the moment.</summary>
    public long BufferedBytes => Requests.Used + Answers.Used;

    /// <summary>Whether this Secondary asks for work with repositories, i.e. runs and is new enough.</summary>
    public bool IsConnected(long instanceId)
    {
        lock (_gate) return LastContact(instanceId, host: null) is { } last && Stopwatch.GetElapsedTime(last) < Options.PollWait + Options.PollWait;
    }

    /// <summary>Another one each time MatBu starts at the Secondary; null while there is no contact.</summary>
    public string? HostOf(long instanceId)
    {
        lock (_gate)
            return _pollers.LastOrDefault(poller => poller.InstanceId == instanceId)?.HostId ??
                _contacts.Where(item => item.Key.Instance == instanceId).OrderByDescending(item => item.Value).Select(item => item.Key.Host).FirstOrDefault();
    }

    /// <summary>
    /// Opens a session at a repository behind a Secondary. <paramref name="payload"/> tells the program there which one (JSON, also with credentials); it is
    /// handed on unread.
    /// </summary>
    public async Task<IRepositorySession> OpenAsync(long instanceId, SessionRequest request, string payload, CancellationToken cancellationToken)
    {
        var session = new RelaySession(this, instanceId);
        lock (_gate)
        {
            if (_disposed) throw new RepositorySessionLostException("MatBu wird beendet.");
            _sessions.Add(session);
        }
        try
        {
            var info = RepositoryWire.FromJson<SessionInfo>(await session.InvokeAsync(RepositoryWire.Open, RepositoryWire.EncodeOpenRequest(request, payload), cancellationToken));
            return new RemoteRepositorySession(session, info, Options);
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    // ---- From the sessions --------------------------------------------------------------------------------------------------------

    /// <summary>Puts a call in line, or hands it to a poll that is waiting already.</summary>
    internal void Queue(RelayCall call)
    {
        lock (_gate)
        {
            if (_disposed) throw new RepositorySessionLostException("MatBu wird beendet.");
            if (call.Session.Lost is { } reason && call.Operation != RepositoryWire.Close) throw new RepositorySessionLostException(reason);
            _calls.Add(call.Id, call);
            Dispatch(call, first: false);
        }
    }

    /// <summary>The caller does not wait any longer. If the Secondary already works on it, it learns that at its next sign of life.</summary>
    internal void Cancel(RelayCall call, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            // Closing goes on without the one who asked for it, or the session would stay open there for half an hour.
            if (call.Operation == RepositoryWire.Close || !Remove(call)) return;
            call.Source.TrySetCanceled(cancellationToken);
        }
    }

    internal void MarkLost(RelaySession session, string reason)
    {
        lock (_gate) Lose(session, reason);
    }

    // ---- From the Secondary --------------------------------------------------------------------------------------------------------

    /// <summary>The next call for this Secondary, or null when there is none for a while.</summary>
    internal async Task<RelayCall?> NextAsync(long instanceId, string hostId, CancellationToken cancellationToken)
    {
        var poller = new Poller(instanceId, hostId, new TaskCompletionSource<RelayCall?>(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_gate)
        {
            _contacts[(instanceId, hostId)] = Stopwatch.GetTimestamp();
            for (var node = _queue.First; node is not null; node = node.Next)
            {
                if (!IsFor(node.Value.Session, poller)) continue;
                _queue.Remove(node);
                HandOut(node.Value);
                return node.Value;
            }
            if (_disposed) return null;
            _pollers.AddLast(poller);
        }
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Options.PollWait);
            await using var registration = limit.Token.UnsafeRegister(_ => poller.Source.TrySetResult(null), null);
            return await poller.Source.Task;
        }
        finally
        {
            lock (_gate)
            {
                _pollers.Remove(poller);
                _contacts[(instanceId, hostId)] = Stopwatch.GetTimestamp();
            }
        }
    }

    /// <summary>A call that is still open; null when it was answered, given up or never existed.</summary>
    internal RelayCall? Find(string callId)
    {
        lock (_gate) return _calls.GetValueOrDefault(callId);
    }

    /// <summary>The call is on its way to the Secondary. That bytes leave does not say that anyone receives them, so this is no sign of life.</summary>
    internal void Delivering(RelayCall call)
    {
        lock (_gate) call.LastSign = Stopwatch.GetTimestamp();
    }

    /// <summary>A sign of life: a byte of the answer has arrived, or the Secondary says that it is still working on it.</summary>
    internal void Touch(RelayCall call, string? hostId = null)
    {
        lock (_gate)
        {
            call.LastSign = Stopwatch.GetTimestamp();
            call.Silences = 0;
            if (!string.IsNullOrEmpty(hostId)) _contacts[(call.Session.InstanceId, hostId)] = call.LastSign;
        }
    }

    /// <summary>The line broke while the call was being handed out: the next poll gets it.</summary>
    internal void DeliveryFailed(RelayCall call)
    {
        lock (_gate)
        {
            if (call.Queued || !_calls.ContainsKey(call.Id)) return;
            if (++call.FailedDeliveries > MaximumFailedDeliveries) Lose(call.Session, Gone);
            else Dispatch(call, first: true);
        }
    }

    /// <summary>
    /// The first answer counts; false when nobody waits for this one. Whoever takes it gives <paramref name="room"/> back and waits for <paramref name="settle"/>.
    /// </summary>
    internal bool Answer(RelayCall call, string hostId, bool isError, byte[] body, IDisposable? room, Func<CancellationToken, Task> settle)
    {
        lock (_gate)
        {
            if (!Remove(call)) return false;
            // The session lives in the program that opened it; another one with the same token does not know it.
            if (call.Operation == RepositoryWire.Open && !isError)
            {
                call.Session.HostId = hostId;
                _opened[call.Id] = (call.Session.InstanceId, hostId, Stopwatch.GetTimestamp());
            }
            _contacts[(call.Session.InstanceId, hostId)] = Stopwatch.GetTimestamp();
            return call.Source.TrySetResult((isError, body, room, settle));
        }
    }

    /// <summary>
    /// Whether this program has opened a session with this call. When it brings the answer a second time, it has not heard that the first one arrived; told that
    /// nobody waits for it, it would close a session that is in use.
    /// </summary>
    internal bool HasOpened(string callId, long instanceId, string hostId)
    {
        lock (_gate) return _opened.TryGetValue(callId, out var opened) && opened.Instance == instanceId && opened.Host == hostId;
    }

    // ---- Under the lock -----------------------------------------------------------------------------------------------------------

    private void Dispatch(RelayCall call, bool first)
    {
        for (var node = _pollers.First; node is not null; node = node.Next)
        {
            if (!IsFor(call.Session, node.Value)) continue;
            // False: its time was up at this very moment.
            if (!node.Value.Source.TrySetResult(call)) continue;
            _pollers.Remove(node);
            HandOut(call);
            return;
        }
        call.Queued = true;
        call.QueuedAt = Stopwatch.GetTimestamp();
        if (first) _queue.AddFirst(call);
        else _queue.AddLast(call);
    }

    private static bool IsFor(RelaySession session, Poller poller) => session.InstanceId == poller.InstanceId && (session.HostId is null || session.HostId == poller.HostId);

    private static void HandOut(RelayCall call)
    {
        call.Queued = false;
        call.LastSign = Stopwatch.GetTimestamp();
        if (call.HandedOutAt == 0) call.HandedOutAt = call.LastSign;
    }

    private bool Remove(RelayCall call)
    {
        if (!_calls.Remove(call.Id)) return false;
        if (call.Queued) _queue.Remove(call);
        call.Queued = false;
        return true;
    }

    private void Lose(RelaySession session, string reason)
    {
        session.Lost ??= reason;
        _sessions.Remove(session);
        foreach (var call in _calls.Values.Where(call => call.Session == session && call.Operation != RepositoryWire.Close).ToList())
            if (Remove(call)) call.Source.TrySetException(new RepositorySessionLostException(session.Lost));
    }

    private long? LastContact(long instanceId, string? host)
    {
        long? last = null;
        foreach (var (key, at) in _contacts)
            if (key.Instance == instanceId && (host is null || key.Host == host) && (last is null || at > last)) last = at;
        // A poll that is being held is a contact as well.
        return _pollers.Any(poller => poller.InstanceId == instanceId && (host is null || poller.HostId == host)) ? Stopwatch.GetTimestamp() : last;
    }

    private void Watch()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var call in _calls.Values.ToList())
            {
                if (!_calls.ContainsKey(call.Id)) continue;
                if (call.Queued)
                {
                    // Nobody has fetched it: is the Secondary there at all?
                    var since = Math.Max(call.QueuedAt, LastContact(call.Session.InstanceId, call.Session.HostId) ?? 0);
                    if (Stopwatch.GetElapsedTime(since) <= (call.Operation == RepositoryWire.Open ? Options.OpenPatience : Options.Patience)) continue;
                    GiveUp(call, NotConnected);
                }
                else if (Stopwatch.GetElapsedTime(call.LastSign) > Options.CallSilence)
                {
                    if (++call.Silences > Options.Redeliveries) GiveUp(call, Gone);
                    else
                    {
                        _logger.LogWarning("Instance {Instance} has not answered call {Call} ({Operation}) of a repository session; it is handed out again", call.Session.InstanceId, RepositoryHeaders.Short(call.Id), call.Operation);
                        Dispatch(call, first: true);
                    }
                }
            }
            foreach (var session in _sessions.ToList())
            {
                if (session.HostId is { } host && LastContact(session.InstanceId, null) is { } newest && (LastContact(session.InstanceId, host) ?? 0) is var last &&
                    newest > last && Stopwatch.GetElapsedTime(last) > Options.ReplacedAfter)
                    Lose(session, "MatBu wurde bei der Secondary, bei der das Repository liegt, neu gestartet. Der Lauf muss die Verbindung neu öffnen.");
                // The Secondary closes it at the same time (RepositoryHostClient).
                else if (session.IdleTime > Options.SessionIdle && !_calls.Values.Any(call => call.Session == session)) Lose(session, "Die Verbindung zum Repository wurde zu lange nicht benutzt und ist geschlossen.");
            }
            foreach (var (key, at) in _contacts.ToList())
                if (Stopwatch.GetElapsedTime(at) > Options.Patience * 2) _contacts.Remove(key);
            foreach (var (id, opened) in _opened.ToList())
                if (Stopwatch.GetElapsedTime(opened.At) > Options.Patience * 2) _opened.Remove(id);
        }

        void GiveUp(RelayCall call, string reason)
        {
            _logger.LogWarning("The repository session at instance {Instance} is given up: no answer to call {Call} ({Operation})", call.Session.InstanceId, RepositoryHeaders.Short(call.Id), call.Operation);
            Lose(call.Session, reason);
            if (Remove(call)) call.Source.TrySetException(new RepositorySessionLostException(reason));
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var session in _sessions.ToList()) Lose(session, "MatBu wird beendet.");
            foreach (var call in _calls.Values.ToList())
                if (Remove(call)) call.Source.TrySetException(new RepositorySessionLostException("MatBu wird beendet."));
            foreach (var poller in _pollers) poller.Source.TrySetResult(null);
        }
        await _watch.DisposeAsync();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

/// <summary>An operation on its way to a Secondary and back. Everything that changes is guarded by the relay's lock.</summary>
internal sealed class RelayCall(RelaySession session, string operation, ReadOnlyMemory<byte> body)
{
    public string Id { get; } = RepositorySessionRegistry.NewId();
    public RelaySession Session => session;
    public string Operation => operation;
    public ReadOnlyMemory<byte> Body => body;
    public TaskCompletionSource<(bool IsError, byte[] Body, IDisposable? Room, Func<CancellationToken, Task> Settle)> Source { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Queued { get; set; }
    public long QueuedAt { get; set; }
    /// <summary>The first time it was handed out; 0 = not yet.</summary>
    public long HandedOutAt { get; set; }
    public long LastSign { get; set; }
    /// <summary>How often in a row it was handed out without a sign of life.</summary>
    public int Silences { get; set; }
    public int FailedDeliveries { get; set; }
}

/// <summary>
/// Blocks from a repository behind a line with a limit: only so many are asked for at a time as get through within a few seconds. An answer cannot be held back for long,
/// for the Secondary has to get rid of it, and the memory for answers is shared by all sites. Whoever wants more asks again, as with every answer that brings only a part.
/// </summary>
internal sealed class LimitedReads(LineBucket line, TimeSpan within)
{
    private readonly LineLoad _load = new(isRemote: true, known: () => line.BytesIn(within));
    private long _blockLength = FastCdc.Normal;

    public async Task<byte[]> RunAsync(ReadOnlyMemory<byte> body, Func<ReadOnlyMemory<byte>, Task<byte[]>> read, CancellationToken cancellationToken)
    {
        if (!line.IsLimited || RepositoryWire.DecodeIds(body.Span, RepositoryWire.MaximumRead) is not { Length: > 0 } ids) return await read(body);
        var blockLength = Interlocked.Read(ref _blockLength);
        // Two halves: the second is on its way already when the first has arrived.
        var count = (int)Math.Clamp(line.BytesIn(within) / 2 / blockLength, 1, ids.Length);
        var answer = await _load.RunAsync(count * blockLength, () => read(count == ids.Length ? body : RepositoryWire.EncodeIds(ids, 0, count)), cancellationToken);
        var length = Math.Max(answer.Length / count, 1);
        // At once when they are larger than before, for that is what takes too long.
        Interlocked.Exchange(ref _blockLength, length > blockLength ? length : (blockLength + length) / 2);
        return answer;
    }
}

/// <summary>A session behind a Secondary, as the transport of whoever uses it: the Primary itself, or another Secondary through <see cref="RepositorySessionRegistry"/>.</summary>
internal sealed class RelaySession(RepositoryRelay relay, long instanceId) : IBufferedTransport, IPacedTransport
{
    private readonly PutPacer _pacer = new(relay.Options.PutTime);
    private readonly Lock _closeGate = new();
    private Task? _closing;
    private long _lastUse = Stopwatch.GetTimestamp();

    public string Id { get; } = RepositorySessionRegistry.NewId();
    public long InstanceId => instanceId;
    /// <summary>The running program that has the session; null until it is open. Like <see cref="Lost"/> guarded by the relay's lock.</summary>
    public string? HostId { get; set; }
    /// <summary>Why the session can no longer be used.</summary>
    public string? Lost { get; set; }
    public TimeSpan IdleTime => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastUse));
    public BodyBudget Requests => relay.RequestsTo(instanceId);
    public int PreferredPutLength => _pacer.Length;

    public async Task<byte[]> InvokeAsync(string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        using var room = await Requests.ReserveAsync(body.Length, cancellationToken);
        return await InvokeReservedAsync(operation, body, cancellationToken);
    }

    public Task<byte[]> InvokeReservedAsync(string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) => operation == RepositoryWire.Read && relay.ReadsFrom(instanceId) is { } reads
        ? reads.RunAsync(body, ids => CallAsync(operation, ids, cancellationToken), cancellationToken)
        : CallAsync(operation, body, cancellationToken);

    private async Task<byte[]> CallAsync(string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        if (operation == RepositoryWire.Close)
        {
            await CloseAsync().WaitAsync(cancellationToken);
            return [];
        }
        Interlocked.Exchange(ref _lastUse, Stopwatch.GetTimestamp());
        cancellationToken.ThrowIfCancellationRequested();
        var call = new RelayCall(this, operation, body);
        relay.Queue(call);
        await using var registration = cancellationToken.UnsafeRegister(_ => relay.Cancel(call, cancellationToken), null);
        var (isError, answer, room, settle) = await call.Source.Task;
        // From here on it belongs to whoever asked for it, and the next one can arrive.
        room?.Dispose();
        // The Secondary is rid of it. If it was faster than its line may be, whoever asked for it waits here, and does not ask for the next one meanwhile.
        await settle(cancellationToken);
        Interlocked.Exchange(ref _lastUse, Stopwatch.GetTimestamp());
        if (!isError)
        {
            if (operation == RepositoryWire.Put) _pacer.Finished(body.Length, Stopwatch.GetElapsedTime(call.HandedOutAt));
            return answer;
        }
        var error = RepositoryWire.DecodeError(answer);
        // It stays lost, and nobody has to ask the other side again to learn that.
        if (error is RepositorySessionLostException) relay.MarkLost(this, error.Message);
        throw error;
    }

    /// <summary>Once, and also when nobody waits for it: the Secondary closes the session as soon as it can be reached.</summary>
    private Task CloseAsync()
    {
        lock (_closeGate) return _closing ??= CloseOnceAsync();
    }

    private async Task CloseOnceAsync()
    {
        var wasOpen = HostId is not null;
        relay.MarkLost(this, "Die Verbindung zum Repository ist bereits geschlossen.");
        if (!wasOpen) return;
        var call = new RelayCall(this, RepositoryWire.Close, default);
        try
        {
            relay.Queue(call);
            var (_, _, room, _) = await call.Source.Task;
            room?.Dispose();
        }
        catch (RepositorySessionLostException) { /* the other side has forgotten it, or will */ }
    }

    public async ValueTask DisposeAsync()
    {
        try { await CloseAsync().WaitAsync(relay.Options.CloseWithin); }
        catch (TimeoutException) { }
    }
}
