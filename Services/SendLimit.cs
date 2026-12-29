using System.Globalization;
using System.Net;
using MatBu.Services.Repository;

namespace MatBu.Services;

/// <summary>
/// At a Secondary: how fast it may send to its Primary, which says so with every answer (<see cref="LineLimits.Announce"/>). There is one line for everything it sends, so
/// all jobs share the limit, and a change counts for what is on its way already. If only the Primary read more slowly, a whole block would leave the site as fast as its
/// line can, into the buffers in between.
/// </summary>
public sealed class SendLimit
{
    /// <summary>Bytes per second; 0 = no limit.</summary>
    public const string Header = "X-MatBu-Send-Limit";
    private static readonly TimeSpan RememberFor = TimeSpan.FromHours(1);

    private readonly ILogger<SendLimit> _logger;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private long _bytesPerSecond;
    /// <summary>How often in a row something in between has ended a request because it took long, and when it did last.</summary>
    private (int Times, long At) _cutOff;

    public SendLimit(ILogger<SendLimit> logger, TimeProvider? timeProvider = null)
    {
        (_logger, _clock) = (logger, timeProvider ?? TimeProvider.System);
        Line = new LineBucket(() => Volatile.Read(ref _bytesPerSecond), _clock, isEven: true);
        Puts = new LineLoad(isRemote: true, known: () => Line.BytesIn(PutTime));
    }

    internal LineBucket Line { get; }
    /// <summary>
    /// For the blocks of all jobs whose repository the Primary has. Each job by itself would send as much as if it were alone; the Primary would have no room for that, and
    /// what it turns away has come for nothing. Without a limit nothing waits here.
    /// </summary>
    internal LineLoad Puts { get; }
    /// <summary>What is on its way arrives in this time, so what waits at the Primary for room gets it before it is turned away (<see cref="RepositoryConnectionOptions.AnswerWithin"/>).</summary>
    internal TimeSpan PutTime { get; set; } = new RepositoryConnectionOptions().PutTime;
    /// <summary>So long a body may take when requests that take longer do not get through; a usual proxy ends them after 60 seconds.</summary>
    internal TimeSpan BlockPatience { get; set; } = TimeSpan.FromSeconds(40);

    /// <summary>
    /// A body on its way to the Primary. It waits for its turn as long as it has to, for whoever sends it sees that it moves. Only when long requests are cut off again and
    /// again it is through in the time it has, even if that is faster than the limit; otherwise it would never arrive.
    /// </summary>
    internal LimitedStream Slow(Stream connection, long? length) =>
        new(connection, Line, TimeSpan.FromHours(1)) { AtMost = IsHurried ? BlockPatience : null, BodyLength = length };

    /// <summary>False when the answer names no limit.</summary>
    internal bool Learn(HttpResponseMessage answer)
    {
        if (answer.Headers.TryGetValues(Header, out var values) && long.TryParse(values.First(), NumberStyles.None, CultureInfo.InvariantCulture, out var limit))
        {
            Volatile.Write(ref _bytesPerSecond, limit);
            return true;
        }
        // An older Primary knows of none. The error page of a proxy says nothing about it.
        if (answer.IsSuccessStatusCode) Volatile.Write(ref _bytesPerSecond, 0);
        return false;
    }

    /// <param name="startedAt">When the request began.</param>
    /// <param name="isThrough">False: it was cut off while it was mainly waiting for the limit.</param>
    internal void Ended(long startedAt, bool isThrough)
    {
        lock (_gate)
        {
            // Less says nothing: that is what a line does that breaks. And those that were on their way together were cut off once.
            if (_clock.GetElapsedTime(startedAt) <= BlockPatience || startedAt < _cutOff.At) return;
            if (isThrough)
            {
                if (!IsHurried) _cutOff.Times = 0;
                return;
            }
            _cutOff = (_clock.GetElapsedTime(_cutOff.At) < RememberFor ? _cutOff.Times + 1 : 1, _clock.GetTimestamp());
            if (_cutOff.Times == 2) _logger.LogWarning("Requests that take long because of the limit of the line do not get through to the Primary. Does a proxy in between end them? For an hour blocks may be faster than the limit");
        }
    }

    private bool IsHurried { get { lock (_gate) return _cutOff.Times >= 2 && _clock.GetElapsedTime(_cutOff.At) < RememberFor; } }
}

/// <summary>In the HTTP clients of a Secondary for its Primary: what they send with data keeps to the limit, and every answer may change it.</summary>
internal sealed class SendLimitHandler(SendLimit limit) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        LimitedStream? body = null;
        // Also without a limit, for it may begin while a block is on its way.
        if (request.Content is { } content && IsData(request.RequestUri!.AbsolutePath)) request.Content = new ThroughContent(content, connection => body = limit.Slow(connection, content.Headers.ContentLength));
        var startedAt = limit.Line.Clock.GetTimestamp();
        HttpResponseMessage answer;
        try { answer = await base.SendAsync(request, cancellationToken); }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            if (body?.GiveUp() == true) limit.Ended(startedAt, isThrough: false);
            throw;
        }
        var isFromPrimary = limit.Learn(answer);
        if (body is not null && (isFromPrimary || body.GiveUp())) limit.Ended(startedAt, isFromPrimary);
        return answer;
    }

    /// <summary>The same as at the Primary: polls, progress and reports do not wait and do not count.</summary>
    private static bool IsData(string path) => path.Contains("/api/secondary/transfers/", StringComparison.Ordinal) || path.Contains("/api/secondary/repository/", StringComparison.Ordinal);
}

/// <summary>The content of a request that goes to the connection through another stream.</summary>
internal sealed class ThroughContent : HttpContent
{
    private readonly HttpContent _content;
    private readonly Func<Stream, Stream> _through;

    public ThroughContent(HttpContent content, Func<Stream, Stream> through)
    {
        (_content, _through) = (content, through);
        foreach (var (name, values) in content.Headers) Headers.TryAddWithoutValidation(name, values);
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) => _content.CopyToAsync(_through(stream), context, cancellationToken);
    /// <summary>Whoever reads it instead of sending it gets it as it is.</summary>
    protected override Task<Stream> CreateContentReadStreamAsync() => _content.ReadAsStreamAsync();

    protected override bool TryComputeLength(out long length)
    {
        length = _content.Headers.ContentLength ?? 0;
        return _content.Headers.ContentLength is not null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _content.Dispose();
        base.Dispose(disposing);
    }
}
