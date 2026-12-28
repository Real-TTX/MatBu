using System.Collections.Concurrent;
using System.Globalization;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Services.Repository;

namespace MatBu.Services;

/// <summary>
/// Keeps what goes between this Primary and a Secondary within the limit that is set for its line (page of the instance). Everything the Primary sends to a site or
/// receives from it goes through one <see cref="LineBucket"/> per direction, so jobs that run at the same time share the limit. Polls, progress and signs of life do not.
/// <para>A line is spared evenly only by the one who sends, so every answer tells a site its limit and it slows itself down (<see cref="SendLimit"/>). What comes from
/// there is counted here all the same: that guarantees the average, and it is all there is for a Secondary that is too old to slow down.</para>
/// <para>A limit must never look like a dead line. What goes to a site leaves in small pieces, so it always moves. What comes from an old Secondary is read more slowly;
/// but it sees nothing of that any more once the rest of a body has left it, and gives up after a while (<see cref="LimitedStream"/>).</para>
/// </summary>
public sealed class LineLimits(PersistentStore store, ILogger<LineLimits> logger, TimeProvider? timeProvider = null)
{
    /// <summary>So quickly a change of the settings, or the beginning and end of the window, takes effect.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RememberFor = TimeSpan.FromHours(1);
    /// <summary>What may be on its way between the sender and here without either side noticing: the buffers of two systems, of a proxy between them and of the web server.</summary>
    private const long Unseen = 4L * 1024 * 1024;
    /// <summary>
    /// So much may arrive at once from a site that sends evenly: the largest body, for a proxy in between may take all of it before it passes it on. If that had to wait
    /// here once more, everything would take twice as long.
    /// </summary>
    private const long AtOnce = RepositoryWire.MaximumBodyLength;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(long Site, LineDirection Direction), LineBucket> _lines = new();
    private readonly ConcurrentDictionary<long, GivenUp> _givenUp = new();
    /// <summary>The bodies that are just being read, by the path of their request.</summary>
    private readonly ConcurrentDictionary<string, (LimitedStream Body, Action Abort)> _blocks = new();
    private readonly Lock _gate = new();
    private volatile IReadOnlyDictionary<(long, LineDirection), long> _rates = new Dictionary<(long, LineDirection), long>();
    /// <summary>The sites that send evenly by themselves.</summary>
    private volatile IReadOnlySet<long> _even = new HashSet<long>();
    private long _readAt;
    private bool _isRead;

    /// <summary>The longest time a piece of the older transfers waits; a Secondary gives a request up after 60 seconds in which nothing moves.</summary>
    internal TimeSpan LongestWait { get; set; } = TimeSpan.FromSeconds(10);
    /// <summary>So long the end of a block may take: the same 60 seconds, less the time to store it.</summary>
    internal TimeSpan BlockPatience { get; set; } = TimeSpan.FromSeconds(40);
    /// <summary>A Secondary gives the whole request with a catalogue ten minutes.</summary>
    internal TimeSpan CataloguePatience { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How often in a row a site has sent a block once more because of the limit, and the one that did not get through last. Only when that comes again was it given up;
    /// of a run that somebody has cancelled nothing comes any more, for the next one has other paths.
    /// </summary>
    private sealed record GivenUp(int Times, long At, string? Path);

    internal LineBucket Line(long instanceId, LineDirection direction) => _lines.GetOrAdd((instanceId, direction), line =>
        new LineBucket(() => RateOf(line), _clock, () => line.Direction == LineDirection.FromSite && _even.Contains(line.Site) ? AtOnce : LineBucket.LeastBurst));

    /// <summary>Tells a site with this answer how fast it may send. Asked only when the answer begins, for one to a poll may have been held for long.</summary>
    public void Announce(HttpResponse response, long instanceId) => response.OnStarting(() =>
    {
        response.Headers[SendLimit.Header] = RateOf((instanceId, LineDirection.FromSite)).ToString(CultureInfo.InvariantCulture);
        return Task.CompletedTask;
    });

    // ---- Repositories --------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A body with blocks from a site. It is read more slowly for a while, and what is left then at once; for that the answer waits
    /// (<see cref="LimitedStream.SettleAsync"/>), which every Secondary knows: until then it is told that the operation is still running. The while is as long as a
    /// usual put takes (<see cref="RepositoryConnectionOptions.PutTime"/>). Even with a proxy in between that takes the whole body at once, and with the time until
    /// the first answer (<see cref="RepositoryConnectionOptions.AnswerWithin"/>), it stays below <see cref="RepositoryConnectionOptions.StallTimeout"/>.
    /// </summary>
    internal LimitedStream Receive(long instanceId, Stream body, RepositoryConnectionOptions options) =>
        new(body, Line(instanceId, LineDirection.FromSite), options.StallTimeout / 4) { AtMost = options.AnswerWithin * 0.75, SettlesLater = true };

    /// <param name="isAnswer">The site has waited for it already, so it begins at once.</param>
    internal LimitedStream Send(long instanceId, Stream output, RepositoryConnectionOptions options, bool isAnswer) =>
        new(output, Line(instanceId, LineDirection.ToSite), options.StallTimeout / 4) { BeginsAtOnce = isAnswer };

    /// <summary>The memory for the bodies of a site: with a limit they take long to pass, and the other sites must not wait for that.</summary>
    internal BodyBudget MemoryFor(long instanceId, LineDirection direction, BodyBudget memory) => Line(instanceId, direction).IsLimited ? memory.ForSlowLine(instanceId) : memory;

    // ---- The older transfers -------------------------------------------------------------------------------------------------------

    /// <param name="moved">With every piece that has left.</param>
    internal LimitedStream Send(long instanceId, Stream output, Action moved) => new(output, Line(instanceId, LineDirection.ToSite), LongestWait) { Moved = moved };

    /// <summary>
    /// A block of an archive. Its answer cannot wait, so it has to be read slowly to the end. Something in between that takes the whole block at once, or ends requests that
    /// take long, would make it fail again and again: after the second time in a row such a site gets its blocks through in the time it has, even if that is faster than
    /// the limit.
    /// </summary>
    /// <param name="path">A site sends one block after the other. If the same comes again, it has given up the first; without this the Primary would learn it only when
    /// everything that is still under way has been read.</param>
    /// <param name="isCatalogue">The list of all files, with a time limit of its own.</param>
    /// <param name="moved">With every piece that has arrived.</param>
    internal LimitedStream ReceiveBlock(long instanceId, Stream body, long? length, string path, Action abort, bool isCatalogue = false, Action? moved = null)
    {
        if (_blocks.TryGetValue(path, out var earlier) && earlier.Body.GiveUp()) earlier.Abort();
        var isHurried = IsHurried(instanceId, path);
        LimitedStream? block = null;
        block = new LimitedStream(body, Line(instanceId, LineDirection.FromSite), LongestWait)
        {
            AtMost = isHurried ? BlockPatience : isCatalogue ? CataloguePatience : null,
            BodyLength = length,
            Unseen = Unseen,
            AtTheEnd = BlockPatience,
            Moved = moved,
            Ended = (isThrough, after) =>
            {
                // Less says nothing: every site waits that long.
                if (after <= BlockPatience) return;
                if (!isThrough) _givenUp[instanceId] = new GivenUp(LastGivenUp(instanceId)?.Times ?? 0, _clock.GetTimestamp(), path);
                else if (!isHurried) _givenUp.TryRemove(instanceId, out _);
            },
            Closed = () =>
            {
                if (_blocks.TryGetValue(path, out var open) && open.Body == block) _blocks.TryRemove(KeyValuePair.Create(path, open));
            }
        };
        _blocks[path] = (block, abort);
        return block;
    }

    private GivenUp? LastGivenUp(long instanceId) => _givenUp.TryGetValue(instanceId, out var known) && _clock.GetElapsedTime(known.At) < RememberFor ? known : null;

    /// <summary>Whether the blocks of this site have to be faster than the limit; <paramref name="path"/> is the one that has just begun.</summary>
    private bool IsHurried(long instanceId, string path)
    {
        if (LastGivenUp(instanceId) is not { } known) return false;
        if (known.Path != path) return known.Times >= 2;
        _givenUp[instanceId] = known = new GivenUp(known.Times + 1, _clock.GetTimestamp(), null);
        if (known.Times == 2) logger.LogWarning("Instance {Instance} gave up a block again because of the limit of its line. Does a proxy in between take whole requests first or end long ones? For an hour its blocks may be faster than the limit", instanceId);
        return known.Times >= 2;
    }

    // ---- The settings --------------------------------------------------------------------------------------------------------------

    /// <summary>Bytes per second; 0 = no limit.</summary>
    private long RateOf((long Site, LineDirection Direction) line)
    {
        if (!Volatile.Read(ref _isRead) || _clock.GetElapsedTime(Volatile.Read(ref _readAt)) >= Fresh) Read();
        return _rates.Count == 0 ? 0 : _rates.GetValueOrDefault(line);
    }

    private void Read()
    {
        lock (_gate)
        {
            if (_isRead && _clock.GetElapsedTime(_readAt) < Fresh) return;
            try
            {
                var now = _clock.GetUtcNow().InAppZone();
                var sites = store.Query(data => data.Instances.ToList());
                _even = sites.Where(site => MatBuCapabilities.Has(site, MatBuCapabilities.EvenSending)).Select(site => site.Id).ToHashSet();
                _rates = sites
                    .SelectMany(site => new[] { LineDirection.FromSite, LineDirection.ToSite }.Select(direction => (Line: (site.Id, direction), Limit: LineLimitRules.At(site, direction, now))))
                    .Where(item => item.Limit is not null)
                    // A line is measured in bits, and a megabit are a million of them.
                    .ToDictionary(item => item.Line, item => item.Limit!.Value * 1_000_000L / 8);
            }
            // The limit of a moment ago stays: a database that is busy must not break what is on its way.
            catch (Exception exception) { logger.LogWarning(exception, "The limits of the lines could not be read"); }
            Volatile.Write(ref _readAt, _clock.GetTimestamp());
            Volatile.Write(ref _isRead, true);
        }
    }
}
