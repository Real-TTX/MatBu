using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using MatBu.Tests.Repository;
using Microsoft.Extensions.DependencyInjection;

namespace MatBu.Tests.Engine;

/// <summary>What a site sends that knows the limit of its line: not only its average is right, the line also stays free for everybody else there.</summary>
public sealed partial class LineLimitTransferTests
{
    /// <summary>A repository here with two puts on their way, a complete copy and an incremental job, all at once.</summary>
    [Theory]
    [InlineData(DirectLine), InlineData(ProxiedLine)]
    public async Task All_jobs_of_a_site_together_send_evenly_and_as_fast_as_the_limit(string kind)
    {
        const double rate = 32 * 125_000;
        Start(fromSite: 32, toSite: null);
        await using var site = await NewSite.StartAsync(Address, new SiteLine(kind));
        using var client = site.Client();
        await using var session = await ConnectAsync(Register(await OpenAsync("task/a")), site.Line, site: site);
        var (chunks, block) = (Chunks(2, 3 * MiB), RepositoryFixture.Random(3 * MiB, 9));
        using var source = new HttpRequestMessage(HttpMethod.Put, $"/api/secondary/transfers/{_transferId}/source") { Content = new ByteArrayContent(block) };
        foreach (var (name, value) in new[] { ("Offset", "0"), ("Job-Id", "0"), ("Total", "-1") }) source.Headers.Add($"X-MatBu-Transfer-{name}", value);
        var before = site.Line.Bytes;

        var sending = MeasureAsync(() => Task.WhenAll(session.PutAsync([chunks[0]], default), session.PutAsync([chunks[1]], default), SendAsync(client.SendAsync(source)), SendAsync(client.PutAsync(ChunkPath(block), new ByteArrayContent(block)))));
        await Task.Delay(300);
        // A sign of life has nothing to wait for.
        Assert.InRange((await MeasureAsync(() => session.KeepAliveAsync(default))).TotalSeconds, 0, 0.5);
        var taken = await sending;

        var sent = site.Line.Bytes - before;
        Assert.InRange(sent, 12 * MiB, 12.1 * MiB);
        Assert.InRange(site.Line.BytesPerSecond, 0.95 * rate, 1.05 * rate);
        Assert.InRange(sent / taken.TotalSeconds, 0.9 * rate, 1.05 * rate);
        // After a pause a little faster, so that nothing is lost.
        Assert.InRange(site.Line.MostWithin(TimeSpan.FromSeconds(0.25)), 0, 1.8 * rate / 4);
        Assert.InRange(site.Line.LongestPause, TimeSpan.Zero, TimeSpan.FromSeconds(0.5));

        static async Task SendAsync(Task<HttpResponseMessage> sending) => (await sending).EnsureSuccessStatusCode();
    }

    /// <summary>As behind a target at another site with a slow line: for a while the Primary has no room. Only the first body travels in vain, the next ones wait at the site.</summary>
    [Fact]
    public async Task A_block_the_Primary_has_no_room_for_leaves_the_site_only_once_more()
    {
        var options = new RepositoryConnectionOptions { AnswerWithin = TimeSpan.FromSeconds(0.3), FirstRetryDelay = TimeSpan.FromSeconds(0.05), LongestRetryDelay = TimeSpan.FromSeconds(0.1) };
        Start(fromSite: null, toSite: null, options);
        var line = new SiteLine();
        await using var session = await ConnectAsync(Register(await OpenAsync("task/a")), line, options);
        var (chunks, before) = (Chunks(2, 3 * MiB), line.Bytes);
        var requests = _primary!.Services.GetRequiredService<RepositorySessionRegistry>().Requests;
        Task<long> sending;
        using (await requests.ReserveAsync(options.RequestBytes, default))
        {
            sending = session.PutAsync([chunks[0]], default);
            await LoneSecondary.UntilAsync(() => line.Requests >= 9, "The Primary was not asked again");
            Assert.False(sending.IsCompleted);
            Assert.InRange(line.Bytes - before, 0, 3.1 * MiB);
        }
        await sending;
        await session.PutAsync([chunks[1]], default);
        // The first one twice, the second one once.
        Assert.InRange(line.Bytes - before, 6 * MiB, 9.1 * MiB);
        using var handler = MatBuLine.CreateHandler();
        Assert.True(handler.Expect100ContinueTimeout > new RepositoryConnectionOptions().AnswerWithin);
    }

    /// <summary>Each of them would fill the memory the Primary has for one slow site. What it has no room for would come again and again.</summary>
    [Fact]
    public async Task Four_jobs_of_a_site_at_once_send_every_block_only_once()
    {
        const int faster = 40;
        var options = Faster(faster) with { RequestBytes = 24 * MiB };
        Start(fromSite: faster, toSite: null, options);
        var line = new SiteLine();
        await using var site = await NewSite.StartAsync(Address, line);
        var taken = await MeasureAsync(() => Task.WhenAll(Enumerable.Range(0, 4).Select(async job =>
        {
            await using var session = await ConnectAsync(Register(await OpenAsync($"task/{job}")), line, options, site: site);
            await using var pipeline = new ChunkPipeline(session, 64 * MiB, senders: 4, default);
            for (var number = 0; number < 4; number++) await pipeline.AddAsync(RepositoryFixture.Random(3 * MiB / 2, 10 * job + number), ChunkKind.Data);
            await pipeline.DrainAsync();
        })));
        Assert.Equal(0, line.Repeated);
        AssertSpeed(24 * MiB, faster, taken);
    }

    [Fact]
    public async Task All_jobs_of_the_program_share_its_line()
    {
        var line = new SiteLine();
        using var rig = new SecondaryRig(BackupMethod.Deduplicated, targetInstance: 1, network: line);
        Directory.CreateDirectory(rig.TargetFolder);
        await File.WriteAllBytesAsync(Path.Combine(rig.Source, "groß.bin"), RepositoryFixture.Random(MiB, 1));
        var others = new TaskCompletionSource<bool>();
        var busy = rig.OnSecondary<SendLimit>().Puts.RunAsync(long.MaxValue / 4, () => others.Task, default);

        var running = rig.RunSuccessfullyAsync();
        await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(3)));
        Assert.Equal((false, 0), (running.IsCompleted, line.Sent));
        others.SetResult(true);
        await busy;
        await running;
        Assert.True(line.Sent > 0);
    }

    [Fact]
    public async Task A_lower_limit_slows_a_block_that_is_on_its_way()
    {
        Start(fromSite: 50, toSite: null);
        await using var site = await NewSite.StartAsync(Address);
        using var client = site.Client();
        using var stop = new CancellationTokenSource();
        var block = RepositoryFixture.Random(32 * MiB, 1);
        var sending = client.PutAsync(ChunkPath(block), new ByteArrayContent(block), stop.Token);
        await Task.Delay(500);
        Limit(8);
        // Until the Primary has looked, the site has asked, and a piece has its turn.
        await Task.Delay(3500);
        var (before, started) = (site.Line.Bytes, Stopwatch.GetTimestamp());
        await Task.Delay(1000);
        var speed = (site.Line.Bytes - before) / Stopwatch.GetElapsedTime(started).TotalSeconds;
        Assert.False(sending.IsCompleted);
        Assert.InRange(speed, 0.85 * 1_000_000, 1.15 * 1_000_000);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
    }

    /// <summary>
    /// One that is here already, and one of a command that was cancelled. The web server waits only five seconds for the rest of a body nobody reads; then the site would find
    /// a broken line and send it again and again.
    /// </summary>
    [Fact]
    public async Task A_block_that_is_not_needed_gets_its_answer_too()
    {
        Start(fromSite: 4, toSite: null);
        await using var site = await NewSite.StartAsync(Address);
        using var client = site.Client();
        var (known, cancelled) = (RepositoryFixture.Random(3 * MiB / 2, 1), RepositoryFixture.Random(3 * MiB / 2, 2));
        await _primary!.Services.GetRequiredService<IncrementalSourceService>().ReceiveChunkAsync(_transferId, Hash(known), new MemoryStream(known), default);
        HttpResponseMessage[] answers = [];
        var taken = await MeasureAsync(async () => answers = await Task.WhenAll(
            client.PutAsync(ChunkPath(known), new ByteArrayContent(known)),
            client.PutAsync(ChunkPath(cancelled, Guid.NewGuid().ToString("N")), new ByteArrayContent(cancelled))));
        Assert.True(taken > TimeSpan.FromSeconds(5.5), $"{taken}: too fast for this test.");
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.NotFound], answers.Select(answer => answer.StatusCode));
    }

    /// <summary>With many small files it is the list of them that takes long. As long as it moves nobody gives it up.</summary>
    [Fact]
    public async Task A_long_list_of_files_leaves_a_site_once_at_1_Mbit()
    {
        var line = new SiteLine();
        using var rig = new SecondaryRig(BackupMethod.ReverseIncremental, targetInstance: 1, network: line);
        rig.Store.UpdateInstance(Site, site => site.LimitFromSiteMbit = 1);
        rig.OnSecondary<SecondaryConnectionWorker>().CatalogueSilence = TimeSpan.FromSeconds(2);
        for (var number = 0; number < 1000; number++) await File.WriteAllTextAsync(Path.Combine(rig.Source, $"{number}-{new string('a', 100)}.txt"), "1");
        await LoneSecondary.UntilAsync(() => rig.OnSecondary<SendLimit>().Line.IsLimited, "The site does not know its limit.");

        var taken = await MeasureAsync(() => rig.RunSuccessfullyAsync());

        Assert.True(taken > TimeSpan.FromSeconds(2.5), $"{taken}: the list is too short for this test.");
        Assert.Equal(1, line.Lists);
    }

    [Fact]
    public async Task Every_answer_tells_a_site_its_limit_and_nobody_else()
    {
        Start(fromSite: 16, toSite: 4, new RepositoryConnectionOptions { PollWait = TimeSpan.FromSeconds(1) });
        AddOtherSite();
        using var client = new HttpClient { BaseAddress = new Uri(Address) };
        async Task<(HttpStatusCode, string?)> AskAsync(HttpMethod method, string path, string token)
        {
            using var request = new HttpRequestMessage(method, path) { Headers = { { "X-MatBu-Instance-Token", token }, { "X-MatBu-Host", "host-1" } } };
            using var answer = await client.SendAsync(request);
            return (answer.StatusCode, answer.Headers.TryGetValues(SendLimit.Header, out var values) ? values.Single() : null);
        }

        // One without a limit is told so, for there may have been one before.
        Assert.Equal((HttpStatusCode.NoContent, "0"), await AskAsync(HttpMethod.Post, "/api/secondary/poll", OtherToken));
        Assert.Equal((HttpStatusCode.OK, "2000000"), await AskAsync(HttpMethod.Post, "/api/secondary/poll", Token));
        Assert.Equal((HttpStatusCode.NotFound, "2000000"), await AskAsync(HttpMethod.Get, "/api/secondary/transfers/unknown/source-status", Token));
        Assert.Equal((HttpStatusCode.Unauthorized, null), await AskAsync(HttpMethod.Post, "/api/secondary/poll", "wrong"));
        Assert.Null((await AskAsync(HttpMethod.Get, "/api/desktop/v1/tasks", Token)).Item2);
        await Task.Delay(1500);
        // This one is held for a second. What it says is what holds when it is answered.
        var held = AskAsync(HttpMethod.Post, "/api/secondary/repository/v1/next", Token);
        await Task.Delay(100);
        Limit(8);
        Assert.Equal("1000000", (await held).Item2);
    }

    /// <summary>As Program.cs makes them, for the worker and for the repositories.</summary>
    [Theory]
    [InlineData("PrimaryConnection"), InlineData(PrimaryRepositoryTransport.ClientName)]
    public async Task The_program_sends_to_its_Primary_only_within_the_limit(string name)
    {
        Start(fromSite: 8, toSite: null);
        using var client = _primary!.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);
        client.BaseAddress = new Uri(Address);
        client.DefaultRequestHeaders.Add("X-MatBu-Instance-Token", Token);
        (await client.PostAsync("/api/secondary/poll", null)).EnsureSuccessStatusCode();
        var block = RepositoryFixture.Random(MiB, 1);
        // The buffers in between would take all of it at once.
        long started = 0, read = 0;
        var content = new StreamContent(new WatchedStream(new MemoryStream(block), _ => (started, read) = (started == 0 ? Stopwatch.GetTimestamp() : started, Stopwatch.GetTimestamp())), 16 * 1024);
        (await client.PutAsync(ChunkPath(block), content)).EnsureSuccessStatusCode();
        Assert.InRange(Stopwatch.GetElapsedTime(started, read).TotalSeconds, 0.9, 2);
    }

    private void Limit(int? megabits) => _primary!.Services.GetRequiredService<PersistentStore>().UpdateInstance(Site, site => site.LimitFromSiteMbit = megabits);

    private string ChunkPath(byte[] block, string? transferId = null) => $"/api/secondary/transfers/{transferId ?? _transferId}/incremental-chunks/{Hash(block)}";
    private static string Hash(byte[] block) => Convert.ToHexStringLower(SHA256.HashData(block));

    /// <summary>A Secondary as it is now: the HTTP client of the program, which learns the limit from the answers, and the question for commands every second.</summary>
    private sealed class NewSite : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly CancellationTokenSource _stop = new();
        private readonly string _address;
        private Task _polling = Task.CompletedTask;

        private NewSite(string address, SiteLine line)
        {
            (_address, Line) = (address, line);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddRepositoryConnection();
            services.AddHttpClient(PrimaryRepositoryTransport.ClientName).ConfigurePrimaryHttpMessageHandler(() => line);
            _services = services.BuildServiceProvider();
        }

        public SiteLine Line { get; }

        /// <summary>As the worker opens its sessions.</summary>
        public RepositoryConnectionOptions Sharing(RepositoryConnectionOptions? options)
        {
            options ??= new RepositoryConnectionOptions();
            var limit = _services.GetRequiredService<SendLimit>();
            limit.PutTime = options.PutTime;
            return options with { Puts = limit.Puts };
        }

        public static async Task<NewSite> StartAsync(string address, SiteLine? line = null)
        {
            var site = new NewSite(address, line ?? new SiteLine());
            await site.PollAsync();
            Assert.True(site._services.GetRequiredService<SendLimit>().Line.IsLimited);
            site._polling = Task.Run(async () =>
            {
                using var pause = new PeriodicTimer(TimeSpan.FromSeconds(1));
                try { while (await pause.WaitForNextTickAsync(site._stop.Token)) await site.PollAsync(); }
                catch (OperationCanceledException) { }
            });
            return site;
        }

        public HttpClient Client()
        {
            var client = _services.GetRequiredService<IHttpClientFactory>().CreateClient(PrimaryRepositoryTransport.ClientName);
            client.BaseAddress = new Uri(_address);
            client.DefaultRequestHeaders.Add("X-MatBu-Instance-Token", Token);
            return client;
        }

        private async Task PollAsync()
        {
            using var client = Client();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/secondary/poll") { Headers = { { MatBuCapabilities.CapabilitiesHeader, MatBuCapabilities.All } } };
            (await client.SendAsync(request, _stop.Token)).Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _polling;
            await _services.DisposeAsync();
        }
    }
}
