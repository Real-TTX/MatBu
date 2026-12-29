using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace MatBu.Services.Repository;

/// <summary>
/// Runs at a Secondary: the operations of a session that the Primary has opened for it (<see cref="RepositorySessionRegistry"/>), over outgoing HTTPS requests. A
/// request is repeated with the same id until its answer has arrived, so an operation is carried out once, however often the line breaks. Before a repeated
/// request sends its content again it asks whether the Primary already has it: over a slow line this is most of the time.
/// </summary>
public sealed class PrimaryRepositoryTransport : IPacedTransport
{
    /// <summary>The name of the HttpClient (<see cref="RepositoryConnectionServices.AddRepositoryConnection"/>): it has no limit for the total time of a request.</summary>
    public const string ClientName = "PrimaryRepository";

    /// <summary>A smaller request is simply sent again; the Primary recognises it by its id.</summary>
    private const int AskFirstLength = 64 * 1024;
    /// <summary>So often an operation may end with an unexpected error of the Primary until that error counts.</summary>
    private const int MaximumFailures = 4;
    private static readonly TimeSpan WaitsForRoomFor = TimeSpan.FromMinutes(10);

    private readonly PrimaryRepositoryConnection _primary;
    private readonly string _sessionId;
    private readonly ILogger _logger;
    private readonly RepositoryConnectionOptions _options;
    private readonly PutPacer _pacer;
    /// <summary>When the Primary had no room for a body the last time; 0 = never.</summary>
    private long _fullAt;

    public PrimaryRepositoryTransport(HttpClient client, string primaryEndpoint, string instanceToken, string sessionId, ILogger logger, RepositoryConnectionOptions? options = null, bool isComputer = false)
    {
        _options = options ?? new RepositoryConnectionOptions();
        _primary = new PrimaryRepositoryConnection(client, primaryEndpoint, instanceToken, _options, isComputer);
        _sessionId = sessionId;
        _logger = logger;
        _pacer = new PutPacer(_options.PutTime);
    }

    /// <summary>Uses the session with this id: asks the Primary for its <see cref="SessionInfo"/> and returns it ready for a run.</summary>
    /// <param name="isComputer">Not a Secondary but the computer of a person, with the token it got when it was connected (<c>Api/DesktopApi.cs</c>).</param>
    public static async Task<IRepositorySession> OpenAsync(HttpClient client, string primaryEndpoint, string instanceToken, string sessionId, ILogger logger, CancellationToken cancellationToken, RepositoryConnectionOptions? options = null, bool isComputer = false)
    {
        var transport = new PrimaryRepositoryTransport(client, primaryEndpoint, instanceToken, sessionId, logger, options, isComputer);
        return new RemoteRepositorySession(transport, RepositoryWire.FromJson<SessionInfo>(await transport.RepeatAsync(HttpMethod.Get, "", default, cancellationToken)), options);
    }

    public int PreferredPutLength => _pacer.Length;

    /// <summary>
    /// A Primary that passes blocks on to another site with a slow line often has no room, and says so only when a body has travelled in vain. After the first time each one
    /// waits until the Primary begins to read it.
    /// </summary>
    private bool WaitsForRoom => Volatile.Read(ref _fullAt) is not 0 and var at && Stopwatch.GetElapsedTime(at) < WaitsForRoomFor;

    public Task<byte[]> InvokeAsync(string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) => RepeatAsync(HttpMethod.Post, operation, body, cancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<byte[]> RepeatAsync(HttpMethod method, string operation, ReadOnlyMemory<byte> body, CancellationToken cancellationToken)
    {
        var path = operation.Length == 0 ? $"sessions/{_sessionId}" : $"sessions/{_sessionId}/{operation}";
        var requestId = Guid.NewGuid().ToString("N");
        var reached = Stopwatch.GetTimestamp();
        // When the content was sent last; null when it had arrived before and this answer says nothing about the line.
        long? sent = null;
        var delay = _options.FirstRetryDelay;
        // The Primary has the request, or may have it: ask for the answer without sending everything again.
        var isSent = false;
        var failures = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = Stopwatch.GetTimestamp();
            if (!isSent) sent = attempt;
            PrimaryUnavailableException problem;
            try
            {
                (string, string)[] headers = isSent ? [(RepositoryHeaders.Request, requestId), (RepositoryHeaders.Repeat, "1")] : [(RepositoryHeaders.Request, requestId)];
                using var response = await _primary.SendAsync(method, path, isSent ? default : body, headers, cancellationToken, waitsForRoom: !isSent && body.Length > AskFirstLength && WaitsForRoom);
                switch (response.StatusCode)
                {
                    case HttpStatusCode.OK when response.State == RepositoryHeaders.Ok:
                        var answer = await response.ReadAsync(cancellationToken);
                        if (operation == RepositoryWire.Put && sent is { } since) _pacer.Finished(body.Length, Stopwatch.GetElapsedTime(since));
                        return answer;
                    case HttpStatusCode.OK when response.State == RepositoryHeaders.Error:
                        throw new AnsweredException(RepositoryWire.DecodeError(await response.ReadAsync(cancellationToken)));
                    case HttpStatusCode.Accepted when response.State == RepositoryHeaders.Pending:
                        isSent = true;
                        reached = Stopwatch.GetTimestamp();
                        delay = _options.FirstRetryDelay;
                        // The Primary has waited already; only one that does not is asked at intervals.
                        if (Stopwatch.GetElapsedTime(attempt) < _options.FirstRetryDelay) await Task.Delay(_options.FirstRetryDelay, cancellationToken);
                        continue;
                    case HttpStatusCode.Conflict when response.State == RepositoryHeaders.Unknown && isSent:
                        // Our earlier attempt never arrived completely. This is no progress, so the patience does not start anew.
                        isSent = false;
                        continue;
                    // Something went wrong over there that has nothing to do with this request, or it will go wrong every time.
                    case HttpStatusCode.InternalServerError when ++failures < MaximumFailures:
                        throw new PrimaryUnavailableException("HTTP 500");
                    default:
                        throw Refused(response);
                }
            }
            catch (PrimaryUnavailableException exception)
            {
                problem = exception;
                // Any other problem may come from something in between that cannot wait like this.
                Volatile.Write(ref _fullAt, exception.IsFull ? Stopwatch.GetTimestamp() : 0);
            }
            // Kept apart from the exceptions of the line: an error of the repository is an IOException too, and must not be repeated.
            catch (AnsweredException exception) { throw exception.InnerException!; }

            if (operation == RepositoryWire.Put) _pacer.Failed();
            sent = null;
            if (Stopwatch.GetElapsedTime(reached) + delay > _options.Patience) throw new RepositoryException($"Die Verbindung zur Primary ist unterbrochen: {problem.Message}", problem);
            _logger.LogWarning("The Primary did not answer an operation of repository session {Session} ({Operation}): {Message}. Next attempt in {Delay}",
                RepositoryHeaders.Short(_sessionId), operation, problem.Message, delay);
            await Task.Delay(delay, cancellationToken);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, _options.LongestRetryDelay.Ticks));
            isSent = body.Length > AskFirstLength;
        }
    }

    private static AnsweredException Refused(PrimaryResponse response) => new(response.StatusCode switch
    {
        HttpStatusCode.NotFound or HttpStatusCode.Gone => new RepositorySessionLostException("Die Primary kennt diese Verbindung zum Repository nicht mehr, wahrscheinlich wurde sie neu gestartet. Der Lauf muss sie neu öffnen."),
        HttpStatusCode.Forbidden => new RepositoryException("Die Primary lehnt den Zugriff ab: Diese Verbindung zum Repository gehört zu einer anderen Secondary."),
        HttpStatusCode.Unauthorized => new RepositoryException("Die Primary nimmt die Anmeldung dieser Secondary nicht an. Ist sie dort noch eingetragen und aktiv?"),
        HttpStatusCode.RequestEntityTooLarge => new RepositoryException("Die Primary oder ein Reverse-Proxy davor lehnt große Anfragen ab. Der Proxy muss Anfragen bis 33 MiB durchlassen."),
        >= HttpStatusCode.MovedPermanently and <= HttpStatusCode.PermanentRedirect => new RepositoryException("Die Adresse der Primary leitet auf eine andere weiter. Bitte die endgültige Adresse (meist mit https://) eintragen."),
        var status => new RepositoryException($"Die Primary hat unerwartet geantwortet (HTTP {(int)status}).")
    });

    /// <summary>The Primary has answered, and the answer is an error.</summary>
    private sealed class AnsweredException(Exception error) : Exception(error.Message, error);
}

/// <summary>The headers between a Secondary and its Primary for repositories (/api/secondary/repository/v1).</summary>
internal static class RepositoryHeaders
{
    public const string Token = "X-MatBu-Instance-Token";
    /// <summary>The id of a request; a repeated one has the same.</summary>
    public const string Request = "X-MatBu-Request";
    /// <summary>The request is sent again, without its content.</summary>
    public const string Repeat = "X-MatBu-Repeat";
    /// <summary>On every answer of MatBu: an error page of a proxy must never be taken for one.</summary>
    public const string Status = "X-MatBu-Status";
    public const string Call = "X-MatBu-Call";
    public const string Session = "X-MatBu-Session";
    public const string Operation = "X-MatBu-Operation";
    /// <summary>The running program at the Secondary; a new start has none of the sessions of the one before.</summary>
    public const string Host = "X-MatBu-Host";
    /// <summary>The same for the Primary.</summary>
    public const string Primary = "X-MatBu-Primary";

    public const string Ok = "ok";
    public const string Error = "error";
    public const string Pending = "pending";
    public const string Unknown = "unknown";
    public const string Lost = "lost";
    public const string Busy = "busy";

    /// <summary>Enough of an id to find it again in the log.</summary>
    public static string Short(string id) => id.Length > 8 ? id[..8] : id;
}

/// <summary>The Primary cannot be reached at the moment, or something in between has answered; the same request may succeed a little later.</summary>
internal sealed class PrimaryUnavailableException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The Primary itself has answered: it has no memory for the body at the moment.</summary>
    public bool IsFull { get; init; }
}

/// <summary>Single requests to the Primary, with the token of this Secondary, that end only when nothing moves any more.</summary>
internal sealed class PrimaryRepositoryConnection(HttpClient client, string endpoint, string token, RepositoryConnectionOptions options, bool isComputer = false)
{
    private readonly string _base = endpoint.TrimEnd('/') + (isComputer ? "/api/desktop/v1/" : "/api/secondary/repository/v1/");

    /// <summary><see cref="PrimaryUnavailableException"/> for everything that may be over in a moment. Every other answer is the caller's to judge.</summary>
    /// <param name="waitsForRoom">The body leaves only when the Primary begins to read it (100-continue).</param>
    public async Task<PrimaryResponse> SendAsync(HttpMethod method, string path, ReadOnlyMemory<byte> body, IEnumerable<(string Name, string Value)> headers, CancellationToken cancellationToken, bool waitsForRoom = false)
    {
        StallGuard? guard = new StallGuard(options.StallTimeout, cancellationToken);
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(method, _base + path);
            if (isComputer) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            else request.Headers.TryAddWithoutValidation(RepositoryHeaders.Token, token);
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
            if (method != HttpMethod.Get) request.Content = new PacedContent(body, guard.Moved);
            if (waitsForRoom) request.Headers.ExpectContinue = true;
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, guard.Token);
            guard.Moved();
            if (IsUnavailable(response)) throw new PrimaryUnavailableException($"HTTP {(int)response.StatusCode}") { IsFull = response.Headers.TryGetValues(RepositoryHeaders.Status, out var status) && status.Contains(RepositoryHeaders.Busy) };
            var result = new PrimaryResponse(response, guard, options);
            (response, guard) = (null, null);
            return result;
        }
        catch (Exception exception) when (PrimaryResponse.Translate(exception, options, cancellationToken) is { } unavailable) { throw unavailable; }
        finally
        {
            response?.Dispose();
            guard?.Dispose();
        }
    }

    // An answer that MatBu did not give comes from something in between. A missing path is the exception: that is also how an older Primary answers.
    private static bool IsUnavailable(HttpResponseMessage response) => response.StatusCode switch
    {
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout or HttpStatusCode.ExpectationFailed => true,
        // Cloudflare: 520 to 527 mean that it does not reach the server behind it.
        >= (HttpStatusCode)520 and <= (HttpStatusCode)527 => true,
        HttpStatusCode.OK or HttpStatusCode.Accepted or HttpStatusCode.NoContent or HttpStatusCode.Conflict => !response.Headers.Contains(RepositoryHeaders.Status),
        _ => false
    };

    /// <summary>A body that reports every piece the line has taken.</summary>
    private sealed class PacedContent : HttpContent
    {
        private readonly ReadOnlyMemory<byte> _body;
        private readonly Action _moved;

        public PacedContent(ReadOnlyMemory<byte> body, Action moved)
        {
            _body = body;
            _moved = moved;
            Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => RepositoryWire.SendAsync(stream, _body, _moved, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) => RepositoryWire.SendAsync(stream, _body, _moved, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = _body.Length;
            return true;
        }
    }
}

/// <summary>An answer whose body has not been read yet.</summary>
internal sealed class PrimaryResponse(HttpResponseMessage response, StallGuard guard, RepositoryConnectionOptions options) : IDisposable
{
    public HttpStatusCode StatusCode => response.StatusCode;
    public string State => Header(RepositoryHeaders.Status);
    public string Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() ?? "" : "";

    public async Task<byte[]> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var input = await response.Content.ReadAsStreamAsync(guard.Token);
            return await RepositoryWire.ReceiveAsync(input, response.Content.Headers.ContentLength, guard.Moved, guard.Token);
        }
        catch (Exception exception) when (Translate(exception, options, cancellationToken) is { } unavailable) { throw unavailable; }
    }

    /// <summary>What a broken line looks like; null for everything else. Messages of the network name the address, never a header.</summary>
    public static PrimaryUnavailableException? Translate(Exception exception, RepositoryConnectionOptions options, CancellationToken cancellationToken) => exception switch
    {
        _ when cancellationToken.IsCancellationRequested => null,
        PrimaryUnavailableException or RepositoryException => null,
        OperationCanceledException => new PrimaryUnavailableException($"Seit {options.StallTimeout.TotalSeconds:0} Sekunden hat sich nichts mehr bewegt", exception),
        HttpRequestException or IOException => new PrimaryUnavailableException(exception.Message, exception),
        _ => null
    };

    public void Dispose()
    {
        response.Dispose();
        guard.Dispose();
    }
}
