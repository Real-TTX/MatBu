using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;

namespace MatBu.Services.Repository;

/// <summary>
/// Runs at a Secondary that has a repository: fetches the calls of the Primary (<see cref="RepositoryRelay"/>) with outgoing requests, carries them out on sessions in this
/// process and brings the answers back. One held poll while there is nothing to do, several while a session is open. Whatever happens to the line or the Primary, the loop
/// goes on.
/// </summary>
public sealed class RepositoryHostClient
{
    // Calls that take long leave their place to the next one; this many may be open in all.
    private const int MaximumCalls = 64;

    private readonly PrimaryRepositoryConnection _primary;
    private readonly ILogger _logger;
    private readonly RepositoryConnectionOptions _options;
    private readonly string _hostId = RepositorySessionRegistry.NewId();
    private readonly ConcurrentDictionary<string, HostedSession> _sessions = new();
    /// <summary>The calls in work until their answer has arrived at the Primary.</summary>
    private readonly ConcurrentDictionary<string, byte> _calls = new();
    private readonly Lock _gate = new();
    private TaskCompletionSource _busy = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _isReachable = true;

    public RepositoryHostClient(HttpClient client, string primaryEndpoint, string instanceToken, ILogger logger, RepositoryConnectionOptions? options = null)
    {
        _options = options ?? new RepositoryConnectionOptions();
        _primary = new PrimaryRepositoryConnection(client, primaryEndpoint, instanceToken, _options);
        _logger = logger;
    }

    public int SessionCount => _sessions.Count;

    private sealed record HostedCall(string Id, string SessionId, string Operation, byte[] Body, string PrimaryId);

    /// <summary>
    /// Works until <paramref name="cancellationToken"/> is cancelled and then closes every session. <paramref name="open"/> opens a session at the repository the payload
    /// of the Primary names.
    /// </summary>
    public async Task RunAsync(Func<string, SessionRequest, CancellationToken, Task<IRepositorySession>> open, CancellationToken cancellationToken)
    {
        var loops = Enumerable.Range(0, Math.Max(1, _options.Pollers)).Select(number => Task.Run(() => PollAsync(number, open, cancellationToken), CancellationToken.None)).Append(WatchAsync(cancellationToken));
        await Task.WhenAll(loops);
        foreach (var id in _sessions.Keys) await CloseAsync(id);
        // Everything is cancelled; what does not end now must not hold back the end of the program.
        for (var started = Stopwatch.GetTimestamp(); !_calls.IsEmpty && Stopwatch.GetElapsedTime(started) < _options.CloseWithin;) await Task.Delay(20, CancellationToken.None);
        foreach (var id in _sessions.Keys) await CloseAsync(id);
    }

    private async Task PollAsync(int number, Func<string, SessionRequest, CancellationToken, Task<IRepositorySession>> open, CancellationToken cancellationToken)
    {
        var delay = _options.FirstRetryDelay;
        var unsupported = _options.FirstRetryDelay;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (number > 0) await WaitForWorkAsync(cancellationToken);
                var started = Stopwatch.GetTimestamp();
                var (call, isSupported) = await FetchAsync(cancellationToken);
                delay = _options.FirstRetryDelay;
                if (!isSupported)
                {
                    // An older Primary, which is updated some day; or a proxy whose Primary is just being started, so the first pauses are short.
                    await Task.Delay(unsupported, cancellationToken);
                    unsupported = TimeSpan.FromTicks(Math.Min(unsupported.Ticks * 2, _options.UnsupportedPause.Ticks));
                    continue;
                }
                unsupported = _options.FirstRetryDelay;
                if (call is not null)
                {
                    var work = WorkAsync(call, open, cancellationToken);
                    // Whatever takes long goes on beside the loop: the next call may be the one it waits for.
                    try { await (_calls.Count < MaximumCalls ? work.WaitAsync(_options.AliveInterval, cancellationToken) : work); }
                    catch (TimeoutException) { }
                }
                // The Primary holds a poll without work; one that does not (it is being stopped) is not asked without end.
                else if (Stopwatch.GetElapsedTime(started) < _options.FirstRetryDelay) await Task.Delay(_options.FirstRetryDelay, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception exception)
            {
                ReportUnreachable(exception);
                try { await Task.Delay(delay, cancellationToken); }
                catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.LongestRetryDelay.Ticks));
            }
        }
    }

    /// <summary>The next call, or null when there is none.</summary>
    private async Task<(HostedCall? Call, bool IsSupported)> FetchAsync(CancellationToken cancellationToken)
    {
        using var response = await _primary.SendAsync(HttpMethod.Post, "next", default, [(RepositoryHeaders.Host, _hostId)], cancellationToken);
        switch (response.StatusCode)
        {
            case HttpStatusCode.NoContent or HttpStatusCode.OK:
                var primary = response.Header(RepositoryHeaders.Primary);
                await RecogniseAsync(primary);
                if (response.StatusCode == HttpStatusCode.NoContent) return (null, true);
                var (id, session, operation) = (response.Header(RepositoryHeaders.Call), response.Header(RepositoryHeaders.Session), response.Header(RepositoryHeaders.Operation));
                try
                {
                    // Blocks may take their time over a slow line, also when a proxy has long taken them off the Primary's hands: without a sign of life it would
                    // send them once more.
                    var body = await StayAliveAsync(id, response.ReadAsync, cancellationToken);
                    return (new HostedCall(id, session, operation, body, primary), true);
                }
                // Given up at the Primary while it was on its way.
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return (null, true); }
            case HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed:
                ReportUnreachable(new InvalidOperationException("it does not know them (an older version?)"));
                return (null, false);
            default:
                throw new InvalidOperationException($"HTTP {(int)response.StatusCode}");
        }
    }

    /// <summary>A Primary that was started anew knows none of the sessions it had opened here before; nobody will ever use or close them.</summary>
    private async Task RecogniseAsync(string primaryId)
    {
        lock (_gate)
        {
            if (!_isReachable) _logger.LogInformation("The Primary is reachable again for repositories at this instance");
            _isReachable = true;
        }
        foreach (var (id, session) in _sessions)
        {
            if (session.PrimaryId == primaryId) continue;
            _logger.LogInformation("The Primary was started anew; repository session {Session} is closed", RepositoryHeaders.Short(id));
            await CloseAsync(id);
        }
    }

    private void ReportUnreachable(Exception exception)
    {
        bool wasReachable;
        lock (_gate) (wasReachable, _isReachable) = (_isReachable, false);
        if (wasReachable) _logger.LogWarning("The Primary cannot be asked for work with repositories: {Message}. Trying again until it answers", exception.Message);
        else _logger.LogDebug("The Primary still cannot be asked for work with repositories: {Message}", exception.Message);
    }

    // ---- One call -----------------------------------------------------------------------------------------------------------------

    /// <summary>Carries a call out and brings its answer back, with a sign of life from time to time until that has worked. Never fails.</summary>
    private async Task WorkAsync(HostedCall call, Func<string, SessionRequest, CancellationToken, Task<IRepositorySession>> open, CancellationToken cancellationToken)
    {
        if (!_calls.TryAdd(call.Id, 0))
        {
            // Handed out again although we are still on it: our signs of life were lost.
            await ReportAliveAsync(call.Id, cancellationToken);
            return;
        }
        SignalBusy();
        try
        {
            await StayAliveAsync(call.Id, async wanted =>
            {
                var isError = false;
                byte[] answer;
                try { answer = await CarryOutAsync(call, open, wanted); }
                catch (Exception exception)
                {
                    isError = true;
                    answer = RepositoryWire.EncodeError(exception, _logger, call.Operation);
                }
                var isTaken = await BringBackAsync(call.Id, isError, answer, wanted);
                if (!isTaken && !isError && call.Operation == RepositoryWire.Open)
                {
                    _logger.LogInformation("Nobody waits for repository session {Session} any more; it is closed", RepositoryHeaders.Short(call.SessionId));
                    await CloseAsync(call.SessionId);
                }
                return isTaken;
            }, cancellationToken);
        }
        catch (Exception exception) { _logger.LogWarning(exception, "The answer to call {Call} ({Operation}) of the Primary could not be delivered", RepositoryHeaders.Short(call.Id), call.Operation); }
        finally { _calls.TryRemove(call.Id, out _); }
    }

    private async Task<byte[]> CarryOutAsync(HostedCall call, Func<string, SessionRequest, CancellationToken, Task<IRepositorySession>> open, CancellationToken cancellationToken)
    {
        if (call.Operation == RepositoryWire.Open)
        {
            var (request, payload) = RepositoryWire.DecodeOpenRequest(call.Body);
            var opened = await open(payload, request, cancellationToken);
            _sessions[call.SessionId] = new HostedSession(opened, call.PrimaryId);
            return RepositoryJson.ToBytes(opened.Info);
        }
        if (call.Operation == RepositoryWire.Close)
        {
            await CloseAsync(call.SessionId);
            return [];
        }
        if (_sessions.GetValueOrDefault(call.SessionId) is not { } session || !session.Enter())
            throw new RepositorySessionLostException("Die Secondary, bei der das Repository liegt, kennt diese Verbindung nicht mehr. Der Lauf muss sie neu öffnen.");
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Closing);
            return await RepositoryWire.HandleAsync(session.Session, call.Operation, call.Body, limit.Token);
        }
        finally { session.Leave(); }
    }

    /// <summary>Sends the answer until the Primary has it. False: it does not want it any more.</summary>
    private async Task<bool> BringBackAsync(string callId, bool isError, byte[] answer, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var delay = _options.FirstRetryDelay;
        while (true)
        {
            string problem;
            try
            {
                using var response = await _primary.SendAsync(HttpMethod.Post, "calls/" + callId, answer, [(RepositoryHeaders.Host, _hostId), (RepositoryHeaders.Status, isError ? RepositoryHeaders.Error : RepositoryHeaders.Ok)], cancellationToken);
                if (response.StatusCode == HttpStatusCode.OK) return true;
                if (response.StatusCode is HttpStatusCode.Gone or HttpStatusCode.Forbidden) return false;
                problem = $"HTTP {(int)response.StatusCode}";
            }
            catch (PrimaryUnavailableException exception) { problem = exception.Message; }
            catch (OperationCanceledException) { return false; }
            if (Stopwatch.GetElapsedTime(started) + delay > _options.Patience)
            {
                _logger.LogWarning("The answer to call {Call} of the Primary could not be delivered: {Message}", RepositoryHeaders.Short(callId), problem);
                return false;
            }
            try { await Task.Delay(delay, cancellationToken); }
            catch (OperationCanceledException) { return false; }
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.LongestRetryDelay.Ticks));
        }
    }

    /// <summary>Tells the Primary from time to time that <paramref name="work"/> for this call is going on, and cancels it when nobody waits for it any more.</summary>
    private async Task<T> StayAliveAsync<T>(string callId, Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        using var wanted = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var finished = new CancellationTokenSource();
        var reports = ReportAsync();
        try { return await work(wanted.Token); }
        finally
        {
            await finished.CancelAsync();
            await reports;
        }

        async Task ReportAsync()
        {
            try
            {
                do await Task.Delay(_options.AliveInterval, finished.Token);
                while (await ReportAliveAsync(callId, finished.Token));
                // The run was cancelled or the Primary started anew.
                await wanted.CancelAsync();
            }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>False only when the Primary says that nobody waits for this call any more. A report that gets lost is no reason to stop.</summary>
    private async Task<bool> ReportAliveAsync(string callId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _primary.SendAsync(HttpMethod.Post, $"calls/{callId}/alive", default, [(RepositoryHeaders.Host, _hostId)], cancellationToken);
            return response.StatusCode != HttpStatusCode.Gone;
        }
        catch (Exception exception) when (exception is PrimaryUnavailableException || exception is OperationCanceledException && cancellationToken.IsCancellationRequested) { return true; }
    }

    // ---- Sessions ------------------------------------------------------------------------------------------------------------------

    private async Task CloseAsync(string sessionId)
    {
        if (!_sessions.TryRemove(sessionId, out var session)) return;
        try { await session.CloseAsync(); }
        catch (Exception exception) { _logger.LogWarning(exception, "Repository session {Session} could not be closed properly", RepositoryHeaders.Short(sessionId)); }
    }

    /// <summary>Closes what the Primary has forgotten: an open session holds back cleanup and the next backup of its group.</summary>
    private async Task WatchAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromTicks(Math.Min(_options.SessionIdle.Ticks / 10, TimeSpan.FromSeconds(30).Ticks));
        try
        {
            while (true)
            {
                await Task.Delay(interval, cancellationToken);
                foreach (var (id, session) in _sessions)
                {
                    if (session.IdleTime <= _options.SessionIdle) continue;
                    _logger.LogWarning("The Primary has not used repository session {Session} for {Idle}; it is closed", RepositoryHeaders.Short(id), _options.SessionIdle);
                    await CloseAsync(id);
                }
                lock (_gate)
                    if (_sessions.IsEmpty && _calls.IsEmpty && _busy.Task.IsCompleted) _busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void SignalBusy()
    {
        lock (_gate) _busy.TrySetResult();
    }

    private Task WaitForWorkAsync(CancellationToken cancellationToken)
    {
        lock (_gate) return _busy.Task.WaitAsync(cancellationToken);
    }

    /// <summary>A session the Primary uses. Closing waits for nothing: what still runs is cancelled.</summary>
    private sealed class HostedSession(IRepositorySession session, string primaryId)
    {
        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _closing = new();
        private bool _closed;
        private int _running;
        private long _lastUse = Stopwatch.GetTimestamp();

        public IRepositorySession Session => session;
        public string PrimaryId => primaryId;
        public CancellationToken Closing => _closing.Token;
        public TimeSpan IdleTime { get { lock (_gate) return _running > 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(_lastUse); } }

        public bool Enter()
        {
            lock (_gate)
            {
                if (_closed) return false;
                _running++;
                return true;
            }
        }

        public void Leave()
        {
            lock (_gate)
            {
                _running--;
                _lastUse = Stopwatch.GetTimestamp();
            }
        }

        public async Task CloseAsync()
        {
            lock (_gate)
            {
                if (_closed) return;
                _closed = true;
            }
            await _closing.CancelAsync();
            await session.DisposeAsync();
        }
    }
}
