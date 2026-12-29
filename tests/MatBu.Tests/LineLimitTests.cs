using System.Net;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests;

/// <summary>The limit of the line of a site with a clock that only the test moves: how much passes, who is next, and when the limit holds.</summary>
public sealed class LineLimitTests : IDisposable
{
    private const int Piece = LineBucket.Piece;
    private static readonly TimeSpan Forever = Timeout.InfiniteTimeSpan;

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "matbu-line-tests-" + Guid.NewGuid().ToString("N"));
    private readonly SteppedClock _clock = new();
    private long _rate = 1_000_000;

    private LineBucket Bucket() => new(() => _rate, _clock);

    public void Dispose()
    {
        AppTime.Use(() => TimeZoneInfo.Local);
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    // ---- The bucket ----------------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(1, 64 * 1024), InlineData(8, 250_000), InlineData(10_000, 312_500_000)]
    public async Task What_passes_is_the_limit_and_at_the_beginning_a_quarter_of_a_second_of_it(int megabits, int burst)
    {
        _rate = megabits * 125_000L;
        var bucket = Bucket();
        // Large pieces for a fast line, so that a few hundred of them are enough.
        var piece = Math.Max(Piece, (int)(_rate / 110));
        var pieces = Queue(bucket, 400, piece);
        await PassedAsync(pieces, burst, piece);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await PassedAsync(pieces, burst + _rate, piece);
        _clock.Advance(TimeSpan.FromSeconds(1.5));
        await PassedAsync(pieces, burst + (long)(2.5 * _rate), piece);
    }

    [Fact]
    public async Task A_line_that_was_quiet_for_long_has_saved_no_more_than_the_quarter_of_a_second()
    {
        var bucket = Bucket();
        await PassedAsync(Queue(bucket, 10, Piece), 10 * Piece, Piece);
        _clock.Advance(TimeSpan.FromHours(3));
        await PassedAsync(Queue(bucket, 100, Piece), 250_000, Piece);
    }

    [Fact]
    public async Task Everyone_who_waits_gets_its_turn_and_who_is_in_a_hurry_goes_first()
    {
        var bucket = Bucket();
        await bucket.TakeAsync(250_000 + Piece / 2, Forever);
        var (first, second) = (bucket.TakeAsync(Piece, Forever).AsTask(), bucket.TakeAsync(Piece, Forever).AsTask());
        var urgent = bucket.TakeAsync(Piece, Forever, isUrgent: true).AsTask();
        var alsoUrgent = bucket.TakeAsync(Piece, Forever, isUrgent: true).AsTask();
        foreach (var next in new[] { urgent, alsoUrgent, first, second })
        {
            Assert.False(next.IsCompleted);
            _clock.Advance(TimeSpan.FromSeconds((double)Piece / _rate));
            await DoneAsync(next);
        }
    }

    [Fact]
    public async Task A_change_of_the_limit_counts_for_those_who_wait_already()
    {
        _rate = 125_000;
        var bucket = Bucket();
        // Sixteen seconds of this line are taken.
        await bucket.TakeAsync(2_000_000, Forever);
        var waiting = Queue(bucket, 20, Piece);
        _clock.Advance(TimeSpan.FromSeconds(3));
        await PassedAsync(waiting, 0, Piece);
        _rate = 12_500_000;
        _clock.Advance(TimeSpan.FromSeconds(1.2));
        Assert.All(waiting, task => Assert.True(task.Wait(5000)));

        _rate = 125_000;
        await bucket.TakeAsync(50_000_000, Forever);
        waiting = Queue(bucket, 20, Piece);
        _clock.Advance(TimeSpan.FromSeconds(3));
        await PassedAsync(waiting, 0, Piece);
        // Taken away, for example because the window ends.
        _rate = 0;
        _clock.Advance(TimeSpan.FromSeconds(1.2));
        Assert.All(waiting, task => Assert.True(task.Wait(5000)));

        // And set again: from now on, not for what passed meanwhile.
        _rate = 1_000_000;
        await PassedAsync(Queue(bucket, 100, Piece), 250_000, Piece);
    }

    [Fact]
    public async Task Who_cannot_wait_longer_is_told_and_what_passes_anyway_counts_but_not_for_ever()
    {
        var bucket = Bucket();
        await bucket.TakeAsync(5_250_000, Forever);
        Assert.False(await bucket.TakeAsync(Piece, TimeSpan.Zero));
        var waiting = bucket.TakeAsync(Piece, TimeSpan.FromSeconds(2)).AsTask();
        _clock.Advance(TimeSpan.FromSeconds(1.9));
        Assert.False(waiting.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(0.2));
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(5)));

        bucket.Charge(1_000_000);
        var after = bucket.TakeAsync(Piece, Forever).AsTask();
        _clock.Advance(TimeSpan.FromSeconds(3.8));
        Assert.False(after.IsCompleted);
        _clock.Advance(TimeSpan.FromSeconds(0.2));
        await DoneAsync(after);

        // Whatever came through, nobody waits longer than ten seconds for it.
        bucket.Charge(1_000_000_000);
        after = bucket.TakeAsync(Piece, Forever).AsTask();
        _clock.Advance(TimeSpan.FromSeconds(10.1));
        await DoneAsync(after);
    }

    [Fact]
    public async Task Who_gives_up_waiting_takes_nothing_from_the_others()
    {
        var bucket = Bucket();
        await bucket.TakeAsync(1_250_000, Forever);
        using var stop = new CancellationTokenSource();
        var given = Enumerable.Range(0, 50).Select(_ => bucket.TakeAsync(Piece, Forever, cancellationToken: stop.Token).AsTask()).ToList();
        var next = bucket.TakeAsync(Piece, Forever).AsTask();
        await stop.CancelAsync();
        foreach (var task in given) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
        _clock.Advance(TimeSpan.FromSeconds(1.01));
        await DoneAsync(next);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bucket.TakeAsync(Piece, Forever, cancellationToken: stop.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // ---- How a site sends ----------------------------------------------------------------------------------------------------------

    /// <summary>What was not used is made up for, but not at once: whoever else is on this line would notice a quarter of a second of it.</summary>
    [Fact]
    public async Task A_line_that_is_even_makes_up_for_a_pause_little_by_little()
    {
        var bucket = new LineBucket(() => _rate, _clock, isEven: true);
        var pieces = Queue(bucket, 400, Piece);
        await PassedAsync(pieces, 50_000, Piece);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await PassedAsync(pieces, 1_050_000, Piece);
        _clock.Advance(TimeSpan.FromSeconds(9));
        // Hours without anything.
        await PassedAsync(pieces, 400 * Piece, Piece);
        _clock.Advance(TimeSpan.FromHours(3));
        pieces = Queue(bucket, 400, Piece);
        await PassedAsync(pieces, 50_000, Piece);
        _clock.Advance(TimeSpan.FromSeconds(0.2));
        await PassedAsync(pieces, 350_000, Piece);
        _clock.Advance(TimeSpan.FromSeconds(1.8));
        await PassedAsync(pieces, 2_300_000, Piece);
    }

    [Fact]
    public async Task What_a_site_sends_evenly_does_not_wait_here_again_but_its_average_is_kept()
    {
        var store = Store();
        foreach (var id in new[] { 2, 3 }) store.UpdateInstance(id, site => site.LimitFromSiteMbit = 8);
        store.UpdateInstance(2, site => site.Capabilities = MatBuCapabilities.All);
        var limits = new LineLimits(store, NullLogger<LineLimits>.Instance, _clock);
        const int block = 1024 * 1024;
        var (even, old) = (Queue(limits.Line(2, LineDirection.FromSite), 50, block), Queue(limits.Line(3, LineDirection.FromSite), 50, block));
        await PassedAsync(even, 32 * block, block);
        await PassedAsync(old, 250_000, block);
        _clock.Advance(TimeSpan.FromSeconds(10));
        await PassedAsync(even, 32 * block + 10_000_000, block);
        await PassedAsync(old, 10_250_000, block);
        // The other direction is the Primary's own to slow down.
        await PassedAsync(Queue(limits.Line(2, LineDirection.ToSite), 2, block), 2 * block, block);
        store.UpdateInstance(2, site => site.LimitToSiteMbit = 8);
        _clock.Advance(TimeSpan.FromSeconds(2));
        await PassedAsync(Queue(limits.Line(2, LineDirection.ToSite), 5, block), 250_000, block);
    }

    [Fact]
    public async Task A_site_does_as_its_Primary_says_and_an_older_one_says_nothing()
    {
        var limit = new SendLimit(NullLogger<SendLimit>.Instance, _clock);
        async Task<bool> AfterAsync(HttpStatusCode code, string? header)
        {
            await AnswerAsync(limit, code, header);
            return limit.Line.IsLimited;
        }
        Assert.False(await AfterAsync(HttpStatusCode.OK, null));
        Assert.True(await AfterAsync(HttpStatusCode.Conflict, "1000000"));
        // The page of a proxy while the Primary starts again.
        Assert.True(await AfterAsync(HttpStatusCode.BadGateway, null));
        Assert.True(await AfterAsync(HttpStatusCode.NoContent, "1000000"));
        Assert.False(await AfterAsync(HttpStatusCode.NoContent, "0"));
        Assert.True(await AfterAsync(HttpStatusCode.NoContent, "1000000"));
        Assert.False(await AfterAsync(HttpStatusCode.NoContent, null));
    }

    [Fact]
    public async Task Only_so_many_puts_of_a_site_are_on_their_way_as_its_limit_takes_in_15_seconds()
    {
        var limit = new SendLimit(NullLogger<SendLimit>.Instance, _clock);
        var (started, answer) = (0, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        List<Task> puts = [];
        async Task<int> AfterMoreAsync(int count, string header)
        {
            await AnswerAsync(limit, HttpStatusCode.NoContent, header);
            for (var number = 0; number < count; number++)
                puts.Add(limit.Puts.RunAsync(1_000_000, () =>
                {
                    Interlocked.Increment(ref started);
                    return answer.Task;
                }, default));
            return Volatile.Read(ref started);
        }

        Assert.Equal(20, await AfterMoreAsync(20, "0"));
        // 8 Mbit/s: 15 of these. More are on their way already.
        Assert.Equal(20, await AfterMoreAsync(20, "1000000"));
        var before = answer;
        answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        before.SetResult(true);
        await Task.WhenAll(puts.Take(20)).WaitAsync(TimeSpan.FromSeconds(20));
        for (var wait = 0; Volatile.Read(ref started) < 35 && wait < 500; wait++) await Task.Delay(10);
        await Task.Delay(100);
        Assert.Equal(35, Volatile.Read(ref started));
        // Without the limit the next answer lets all of them go.
        await AnswerAsync(limit, HttpStatusCode.NoContent, "0");
        answer.SetResult(true);
        await Task.WhenAll(puts).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(40, Volatile.Read(ref started));
    }

    [Fact]
    public async Task A_site_whose_long_requests_are_cut_off_sends_them_in_the_time_they_have()
    {
        var limit = new SendLimit(NullLogger<SendLimit>.Instance, _clock);
        await AnswerAsync(limit, HttpStatusCode.NoContent, "125000");
        var block = new byte[16 * 1024 * 1024];
        async Task<double> SendAsync(int? cutOffAfter = null, int? length = null, int atOnce = 1)
        {
            var started = _clock.GetUtcNow();
            var sending = Task.WhenAll(Enumerable.Range(0, atOnce).Select(_ => AnswerAsync(limit, HttpStatusCode.OK, "125000", new MemoryStream(block, 0, length ?? block.Length), cutOffAfter)));
            if (cutOffAfter is null) await _clock.AdvanceUntilAsync(sending);
            else await Assert.ThrowsAsync<HttpRequestException>(() => _clock.AdvanceUntilAsync(sending));
            return (_clock.GetUtcNow() - started).TotalSeconds;
        }

        // Once, or a line that breaks early, or one that is through in between: no reason.
        await SendAsync(cutOffAfter: 60);
        await SendAsync(cutOffAfter: 20);
        await SendAsync(cutOffAfter: 20);
        Assert.InRange(await SendAsync(), 130, 140);
        await SendAsync(cutOffAfter: 60);
        Assert.InRange(await SendAsync(), 130, 140);
        // Several at once are cut off once.
        await SendAsync(cutOffAfter: 60, atOnce: 2);
        Assert.InRange(await SendAsync(), 130, 140);

        await SendAsync(cutOffAfter: 60);
        await SendAsync(cutOffAfter: 60);
        Assert.InRange(await SendAsync(), 38, 42);
        // That counts for whoever comes next, and what has the time keeps to the limit.
        Assert.InRange(await SendAsync(length: 1_000_000), 16, 19);
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.InRange(await SendAsync(), 130, 140);
    }

    /// <summary>One request through the handler of a site. A proxy takes its body and gives it up after so many seconds, or passes it on and brings the answer.</summary>
    private async Task AnswerAsync(SendLimit limit, HttpStatusCode code, string? header, Stream? body = null, int? cutOffAfter = null)
    {
        using var client = new HttpMessageInvoker(new SendLimitHandler(limit) { InnerHandler = new Proxy(async request =>
        {
            var started = _clock.GetTimestamp();
            if (request.Content is { } content) await content.CopyToAsync(new WatchedStream(new CountingStream([]), _ =>
            {
                if (cutOffAfter is { } seconds && _clock.GetElapsedTime(started).TotalSeconds > seconds) throw new HttpRequestException("The proxy has ended the request.");
            }));
            var answer = new HttpResponseMessage(code);
            if (header is not null) answer.Headers.Add(SendLimit.Header, header);
            return answer;
        }) });
        using var request = new HttpRequestMessage(HttpMethod.Put, "http://primary.test/matbu/api/secondary/transfers/1/source") { Content = body is null ? null : new StreamContent(body, Piece) };
        (await client.SendAsync(request, default)).Dispose();
    }

    private sealed class Proxy(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => answer(request);
    }

    // ---- The stream ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_a_limit_nothing_waits_nothing_is_cut_and_the_limit_allocates_nothing()
    {
        _rate = 0;
        var bucket = Bucket();
        var inner = new CountingStream(new byte[1024 * 1024]);
        var stream = new LimitedStream(inner, bucket, TimeSpan.FromSeconds(10));
        var buffer = new byte[1024 * 1024];
        await stream.WriteAsync(buffer);
        Assert.Equal(buffer.Length, await stream.ReadAsync(buffer));
        Assert.Equal((1, 1), (inner.Reads, inner.Writes));

        var before = GC.GetAllocatedBytesForCurrentThread();
        var passed = 0;
        for (var i = 0; i < 100_000; i++)
            if (bucket.TakeAsync(buffer.Length, Forever).IsCompletedSuccessfully) passed++;
        Assert.Equal((100_000, 0), (passed, GC.GetAllocatedBytesForCurrentThread() - before));
    }

    [Fact]
    public async Task A_limit_that_is_set_while_a_body_is_on_its_way_counts_for_the_rest_of_it()
    {
        _rate = 0;
        var inner = new CountingStream(new byte[4_000_000]);
        var stream = new LimitedStream(inner, Bucket(), TimeSpan.FromSeconds(10));
        await stream.ReadExactlyAsync(new byte[1_000_000]);
        _rate = 1_000_000;
        var started = _clock.GetUtcNow();
        await _clock.AdvanceUntilAsync(stream.CopyToAsync(Stream.Null));
        Assert.InRange((_clock.GetUtcNow() - started).TotalSeconds, 2.5, 3.2);
    }

    /// <summary>One block after the other, as an incremental job sends them, beside a job with two puts on their way: three streams that want all they can get.</summary>
    [Theory]
    [InlineData(1), InlineData(5)]
    public async Task An_older_transfer_with_large_blocks_leaves_the_repositories_beside_it_their_share(int megabits)
    {
        var store = Store();
        store.UpdateInstance(2, site => site.LimitFromSiteMbit = megabits);
        var limits = new LineLimits(store, NullLogger<LineLimits>.Instance, _clock);
        const int length = 16 * 1024 * 1024, unseen = 4 * 1024 * 1024;
        var ends = new List<double>();
        using var stop = new CancellationTokenSource();
        var puts = new[] { PutsAsync(limits, stop.Token), PutsAsync(limits, stop.Token) };

        async Task SendBlocksAsync()
        {
            for (var number = 0; number < 2; number++)
            {
                await using var body = limits.ReceiveBlock(2, new CountingStream(new byte[length]), length, $"block-{number}", () => { });
                var buffer = new byte[Piece];
                DateTimeOffset? end = null;
                for (int read, passed = 0; (read = await body.ReadAsync(buffer)) > 0;)
                    if ((passed += read) >= length - unseen) end ??= _clock.GetUtcNow();
                ends.Add((_clock.GetUtcNow() - end!.Value).TotalSeconds);
            }
        }
        var started = _clock.GetUtcNow();
        await _clock.AdvanceUntilAsync(SendBlocksAsync(), whenAllWaitAt: (limits.Line(2, LineDirection.FromSite), 3));
        var taken = (_clock.GetUtcNow() - started).TotalSeconds;
        await stop.CancelAsync();
        var saved = (await Task.WhenAll(puts)).Sum();

        Assert.True(saved > 2 * length, $"{saved} bytes for the repositories beside {2 * length}");
        // The sender hears nothing from here on and would not wait longer.
        Assert.All(ends, seconds => Assert.InRange(seconds, 1, 40.5));
        Assert.InRange((saved + 2 * length) / (megabits * 125_000.0) / taken, 0.95, 1.02);
    }

    [Fact]
    public async Task A_long_list_of_files_takes_turns_until_it_needs_the_whole_line_to_be_through_in_time()
    {
        var store = Store();
        store.UpdateInstance(2, site => site.LimitFromSiteMbit = 1);
        var limits = new LineLimits(store, NullLogger<LineLimits>.Instance, _clock);
        // Four minutes of this line, and its sender waits five.
        const int length = 30_000_000;
        using var stop = new CancellationTokenSource();
        var puts = new[] { PutsAsync(limits, stop.Token), PutsAsync(limits, stop.Token) };
        await using var body = limits.ReceiveBlock(2, new CountingStream(new byte[length]), length, "list", () => { }, isCatalogue: true);
        var started = _clock.GetUtcNow();
        await _clock.AdvanceUntilAsync(body.CopyToAsync(Stream.Null), whenAllWaitAt: (limits.Line(2, LineDirection.FromSite), 3));
        var taken = (_clock.GetUtcNow() - started).TotalSeconds;
        await stop.CancelAsync();
        var saved = (await Task.WhenAll(puts)).Sum();
        Assert.InRange(taken, 285, 301);
        // What it did not need went to the others, and all of it together kept to the limit.
        Assert.InRange((saved + length) / 125_000.0 / taken, 0.95, 1.02);
    }

    /// <summary>Puts of a job with a repository, one after the other; how much of them was let through.</summary>
    private static async Task<long> PutsAsync(LineLimits limits, CancellationToken cancellationToken)
    {
        long passed = 0;
        try
        {
            while (true)
            {
                var content = new CountingStream(new byte[1024 * 1024]);
                await using var body = limits.Receive(2, content, new RepositoryConnectionOptions());
                await body.CopyToAsync(Stream.Null, cancellationToken);
                await body.SettleAsync(cancellationToken);
                passed += content.Length;
            }
        }
        catch (OperationCanceledException) { return passed; }
    }

    [Fact]
    public async Task A_site_that_gives_blocks_up_again_and_again_because_of_the_limit_gets_them_through_in_the_time_it_has()
    {
        var store = Store();
        store.UpdateInstance(2, site => site.LimitFromSiteMbit = 1);
        var limits = new LineLimits(store, NullLogger<LineLimits>.Instance, _clock);
        const int length = 16 * 1024 * 1024;

        async Task<double> SendAsync(TimeSpan? givenUpAfter = null, string path = "block")
        {
            using var line = new CancellationTokenSource();
            var started = _clock.GetUtcNow();
            await using var body = limits.ReceiveBlock(2, new CountingStream(new byte[length]), length, path, () => { });
            var reading = body.CopyToAsync(Stream.Null, line.Token);
            await _clock.AdvanceUntilAsync(reading, () => _clock.GetUtcNow() - started > (givenUpAfter ?? TimeSpan.FromHours(1)));
            // Whoever gives a block up finds it waiting for the limit, and not just passing a piece on.
            while (!reading.IsCompleted && limits.Line(2, LineDirection.FromSite).Waiting == 0) await Task.Yield();
            await line.CancelAsync();
            if (givenUpAfter is null) await reading;
            else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            return (_clock.GetUtcNow() - started).TotalSeconds;
        }

        // A line that breaks now and then is no reason, and neither is somebody who cancels.
        await SendAsync(TimeSpan.FromSeconds(60));
        Assert.InRange(await SendAsync(), 125, 145);
        await SendAsync(TimeSpan.FromSeconds(60));
        await SendAsync(TimeSpan.FromSeconds(5));
        Assert.InRange(await SendAsync(), 125, 145);
        // However often: what was cancelled does not come again, and the next run has paths of its own.
        foreach (var run in new[] { "first", "second", "third" }) await SendAsync(TimeSpan.FromSeconds(60), run);
        Assert.InRange(await SendAsync(path: "fourth"), 125, 145);
        // Twice in a row it is.
        await SendAsync(TimeSpan.FromSeconds(60));
        await SendAsync(TimeSpan.FromSeconds(60));
        Assert.InRange(await SendAsync(), 38, 45);
        Assert.InRange(await SendAsync(path: "next"), 38, 45);
        _clock.Advance(TimeSpan.FromHours(1));
        await SendAsync(TimeSpan.FromSeconds(60), "cancelled");
        Assert.InRange(await SendAsync(), 125, 145);
    }

    [Fact]
    public async Task A_block_that_comes_again_ends_the_one_its_sender_has_given_up()
    {
        var store = Store();
        store.UpdateInstance(2, site => site.LimitFromSiteMbit = 1);
        var limits = new LineLimits(store, NullLogger<LineLimits>.Instance, _clock);
        const int length = 16 * 1024 * 1024;
        var (aborted, sends) = (0, new List<Task>());

        // A proxy has taken all of it, so nothing tells the Primary that the Secondary is not waiting any more.
        async Task SendAsync()
        {
            using var request = new CancellationTokenSource();
            await using var body = limits.ReceiveBlock(2, new CountingStream(new byte[length]), length, "block", () =>
            {
                aborted++;
                request.Cancel();
            });
            await body.CopyToAsync(Stream.Null, request.Token);
        }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            sends.Add(SendAsync());
            var until = _clock.GetUtcNow() + TimeSpan.FromSeconds(60);
            await _clock.AdvanceUntilAsync(sends[^1], () => _clock.GetUtcNow() >= until);
        }
        var started = _clock.GetUtcNow();
        sends.Add(SendAsync());
        await _clock.AdvanceUntilAsync(sends[^1]);
        Assert.InRange((_clock.GetUtcNow() - started).TotalSeconds, 38, 45);
        Assert.Equal(2, aborted);
        foreach (var given in sends[..2]) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given);
        // One that is through is not given up when the next has the same path.
        await _clock.AdvanceUntilAsync(SendAsync());
        Assert.Equal(2, aborted);
    }

    [Fact]
    public async Task A_body_is_held_no_longer_than_it_may_be_and_the_rest_is_paid_afterwards()
    {
        _rate = 125_000;
        var bucket = Bucket();
        // 16 MiB are more than two minutes of this line; the sender would have given up long before.
        var input = new LimitedStream(new CountingStream(new byte[16 * 1024 * 1024]), bucket, TimeSpan.FromSeconds(11)) { AtMost = TimeSpan.FromSeconds(20), SettlesLater = true };
        var reading = input.CopyToAsync(Stream.Null);
        var received = _clock.GetUtcNow();
        await _clock.AdvanceUntilAsync(reading);
        Assert.InRange((_clock.GetUtcNow() - received).TotalSeconds, 19, 21);
        var settling = input.SettleAsync(default);
        await _clock.AdvanceUntilAsync(settling);
        Assert.InRange((_clock.GetUtcNow() - received).TotalSeconds, 130, 140);
    }

    [Fact]
    public async Task The_end_of_a_block_that_cannot_settle_later_comes_through_before_its_sender_gives_up()
    {
        _rate = 125_000;
        var bucket = Bucket();
        var ended = new List<bool>();
        const int length = 16 * 1024 * 1024, unseen = 4 * 1024 * 1024;
        var inner = new CountingStream(new byte[length]);
        var input = new LimitedStream(inner, bucket, TimeSpan.FromSeconds(10)) { BodyLength = length, Unseen = unseen, AtTheEnd = TimeSpan.FromSeconds(40), Ended = (isThrough, _) => ended.Add(isThrough) };
        var started = _clock.GetUtcNow();
        var reading = input.CopyToAsync(Stream.Null);
        await _clock.AdvanceUntilAsync(reading, () => inner.Position >= length - unseen);
        Assert.InRange((_clock.GetUtcNow() - started).TotalSeconds, 95, 105);
        await _clock.AdvanceUntilAsync(reading);
        Assert.InRange((_clock.GetUtcNow() - started).TotalSeconds, 130, 145);
        Assert.Equal([true], ended);
    }

    // ---- When it holds -------------------------------------------------------------------------------------------------------------

    /// <summary>The 28th of December 2026 is a Monday.</summary>
    [Theory]
    [InlineData("", "", true, "2026-12-27 03:00", true)]
    [InlineData("", "", false, "2026-12-27 03:00", false)]
    [InlineData("", "", false, "2026-12-28 00:00", true)]
    [InlineData("07:00", "18:30", false, "2026-12-28 06:59", false)]
    [InlineData("07:00", "18:30", false, "2026-12-28 07:00", true)]
    [InlineData("07:00", "18:30", false, "2026-12-28 18:29", true)]
    [InlineData("07:00", "18:30", false, "2026-12-28 18:30", false)]
    [InlineData("07:00", "18:30", false, "2026-12-26 12:00", false)]
    [InlineData("07:00", "18:30", true, "2026-12-26 12:00", true)]
    // Over midnight: the night belongs to the day on which it begins.
    [InlineData("22:00", "06:00", true, "2026-12-29 23:00", true)]
    [InlineData("22:00", "06:00", true, "2026-12-30 05:59", true)]
    [InlineData("22:00", "06:00", true, "2026-12-30 06:00", false)]
    [InlineData("22:00", "06:00", true, "2026-12-30 21:59", false)]
    [InlineData("22:00", "06:00", false, "2026-12-26 03:00", true)]
    [InlineData("22:00", "06:00", false, "2026-12-26 23:00", false)]
    [InlineData("22:00", "06:00", false, "2026-12-28 03:00", false)]
    [InlineData("22:00", "06:00", false, "2026-12-28 22:00", true)]
    public void The_limit_holds_only_in_its_window(string from, string until, bool onWeekends, string now, bool holds)
    {
        var site = new MatBuInstance { Role = InstanceRole.Secondary, LimitFromSiteMbit = 20, LimitFrom = from, LimitUntil = until, LimitOnWeekends = onWeekends };
        var time = DateTimeOffset.Parse(now + " +01:00", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(holds ? 20 : null, LineLimitRules.At(site, LineDirection.FromSite, time));
        Assert.Null(LineLimitRules.At(site, LineDirection.ToSite, time));
    }

    [Fact]
    public async Task What_is_saved_takes_effect_within_seconds_for_each_site_and_direction_and_in_the_zone_of_the_schedules()
    {
        var store = Store();
        // Two hours ahead of the clock of this test, which stands at 1 o'clock.
        AppTime.Use(() => TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test"));
        var limits = new LineLimits(store, NullLogger<LineLimits>.Instance, _clock);
        var (from, to, other) = (limits.Line(2, LineDirection.FromSite), limits.Line(2, LineDirection.ToSite), limits.Line(3, LineDirection.FromSite));
        Assert.Equal((false, false, false), (from.IsLimited, to.IsLimited, other.IsLimited));

        store.UpdateInstance(2, site => site.LimitFromSiteMbit = 8);
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal((true, false, false), (from.IsLimited, to.IsLimited, other.IsLimited));
        await PassedAsync(Queue(from, 100, Piece), 250_000, Piece);
        // A computer has no line of its own, and the Primary neither.
        Assert.False(limits.Line(-2, LineDirection.FromSite).IsLimited);

        // It is 3 o'clock where the schedules are.
        store.UpdateInstance(2, site => (site.LimitFrom, site.LimitUntil, site.LimitToSiteMbit) = ("02:00", "03:30", 1));
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal((true, true, false), (from.IsLimited, to.IsLimited, other.IsLimited));
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal((false, false, false), (from.IsLimited, to.IsLimited, other.IsLimited));
    }

    // ---- What is saved -------------------------------------------------------------------------------------------------------------

    [Fact]
    public void Only_limits_and_times_that_make_sense_are_saved()
    {
        var store = Store();
        using var services = new ServiceCollection().BuildServiceProvider();
        var biz = new Biz(store, store.Read().Users.Single(user => user.Role == UserRole.Admin), services);
        MatBuInstance Site() => store.Read().Instances.Single(item => item.Id == 2);
        void Save(LineLimitInput? limit) => InstanceLogic.Save(biz, 2, "Standort B", "https://backup.example.de", true, limit);
        string? Refused(LineLimitInput limit) => Assert.Throws<BizException>(() => Save(limit)).Field;

        Save(new LineLimitInput(1, 10_000, "22:00", " 06:00 ", false));
        Assert.Equal((1, 10_000, "22:00", "06:00", false), (Site().LimitFromSiteMbit, Site().LimitToSiteMbit, Site().LimitFrom, Site().LimitUntil, Site().LimitOnWeekends));

        Assert.Equal("Input.LimitFromSiteMbit", Refused(new LineLimitInput(0, null, null, null, true)));
        Assert.Equal("Input.LimitToSiteMbit", Refused(new LineLimitInput(null, 10_001, null, null, true)));
        Assert.Equal("Input.LimitFrom", Refused(new LineLimitInput(5, null, "25:00", "06:00", true)));
        Assert.Equal("Input.LimitUntil", Refused(new LineLimitInput(5, null, "22:00", "6 Uhr", true)));
        Assert.Equal("Input.LimitFrom", Refused(new LineLimitInput(5, null, null, "06:00", true)));
        Assert.Equal("Input.LimitUntil", Refused(new LineLimitInput(5, null, "22:00", null, true)));
        Assert.Equal("Input.LimitUntil", Refused(new LineLimitInput(5, null, "22:00", "22:00", true)));
        // Refused is refused as a whole, and who says nothing about the limit leaves it as it is.
        Save(null);
        Assert.Equal((1, 10_000, "22:00", "06:00", false), (Site().LimitFromSiteMbit, Site().LimitToSiteMbit, Site().LimitFrom, Site().LimitUntil, Site().LimitOnWeekends));

        Save(new LineLimitInput(null, null, null, null, true));
        Assert.Equal((null, null, "", "", true), (Site().LimitFromSiteMbit, Site().LimitToSiteMbit, Site().LimitFrom, Site().LimitUntil, Site().LimitOnWeekends));
        // The Primary has no line to itself.
        InstanceLogic.Save(biz, InstanceLogic.PrimaryId, "Zentrale", null, true, new LineLimitInput(5, 5, null, null, true));
        Assert.Null(store.Read().Instances.Single(item => item.Id == InstanceLogic.PrimaryId).LimitFromSiteMbit);
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------------------

    private PersistentStore Store()
    {
        Directory.CreateDirectory(_directory);
        Environment.SetEnvironmentVariable("MATBU_DATA_PATH", null);
        var store = new PersistentStore(new TestHostEnvironment(_directory));
        store.Update(data =>
        {
            foreach (var id in new[] { 2, 3 }) data.Instances.Add(new MatBuInstance { Id = id, Name = $"Standort {id}", Role = InstanceRole.Secondary, Enabled = true });
        });
        return store;
    }

    private static List<Task<bool>> Queue(LineBucket bucket, int count, int bytes) => [.. Enumerable.Range(0, count).Select(_ => bucket.TakeAsync(bytes, Forever).AsTask())];

    /// <summary>So many bytes have passed, and not one piece more.</summary>
    private static async Task PassedAsync(IReadOnlyList<Task<bool>> pieces, long bytes, int piece)
    {
        var expected = (int)Math.Ceiling((double)bytes / piece);
        for (var waited = 0; waited < 500 && pieces.Count(task => task.IsCompleted) < expected; waited++) await Task.Delay(10);
        await Task.Delay(20);
        Assert.Equal(expected, pieces.Count(task => task.IsCompleted));
    }

    private static async Task DoneAsync(Task<bool> task) => Assert.True(await task.WaitAsync(TimeSpan.FromSeconds(5)));

    /// <summary>A clock with timers that stands still until the test moves it. Every timer rings at its time.</summary>
    private sealed class SteppedClock : TimeProvider
    {
        private static readonly DateTimeOffset Start = new(2026, 12, 22, 1, 0, 0, TimeSpan.Zero);
        private readonly Lock _gate = new();
        private readonly List<Timer> _timers = [];
        private long _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public override DateTimeOffset GetUtcNow() => Start.AddTicks(GetTimestamp());

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, () => callback(state));
            timer.Change(dueTime, period);
            lock (_gate) _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan time)
        {
            var end = GetTimestamp() + time.Ticks;
            while (true)
            {
                Timer? next;
                lock (_gate) next = _timers.Where(timer => timer.Due <= end).MinBy(timer => timer.Due);
                if (next is null) break;
                Interlocked.Exchange(ref _now, Math.Max(next.Due!.Value, GetTimestamp()));
                next.Due = null;
                next.Ring();
            }
            Interlocked.Exchange(ref _now, end);
        }

        /// <summary>Goes on only while the task waits for this clock, so that its own work takes no time.</summary>
        /// <param name="whenAllWaitAt">There are so many streams on this line, and all of them have to wait.</param>
        public async Task AdvanceUntilAsync(Task task, Func<bool>? isEnough = null, (LineBucket Line, int Streams)? whenAllWaitAt = null)
        {
            var end = Environment.TickCount64 + 20_000;
            while (!task.IsCompleted && isEnough?.Invoke() != true && Environment.TickCount64 < end)
            {
                bool isWaiting;
                lock (_gate) isWaiting = _timers.Any(timer => timer.Due is not null);
                if (whenAllWaitAt is { } all) isWaiting &= all.Line.Waiting == all.Streams;
                // With several of them only one piece at a time, or whoever goes first would find its turn taken before it is in line again.
                if (isWaiting) Advance(TimeSpan.FromMilliseconds(whenAllWaitAt is null ? 50 : 10));
                else await Task.Yield();
            }
            if (isEnough is null) await task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        private sealed class Timer(SteppedClock clock, Action ring) : ITimer
        {
            public long? Due { get; set; }
            public void Ring() => ring();

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetTimestamp() + dueTime.Ticks;
                return true;
            }

            public void Dispose() => Due = null;
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class CountingStream(byte[] content) : MemoryStream(content)
    {
        public int Reads { get; private set; }
        public int Writes { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reads++;
            return base.ReadAsync(buffer, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            Position = 0;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MatBu.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);
    }
}
