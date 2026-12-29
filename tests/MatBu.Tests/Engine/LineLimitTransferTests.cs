using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using MatBu.Tests.Platform;
using MatBu.Tests.Repository;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Engine;

/// <summary>
/// The limit of the line of a site at the real endpoints of a Primary: how fast it really is, and that a very low one never looks like a dead line. What a line
/// with 1 Mbit/s would need minutes for runs here in fast motion: the rate and all times that matter by the same factor. Whoever sends without a <see cref="NewSite"/>
/// is a Secondary that does not know the limit of its line, as up to 0.7.48; the others are in LineLimitTransferTests.NewSite.cs.
/// </summary>
public sealed partial class LineLimitTransferTests : IAsyncLifetime
{
    private const int MiB = 1024 * 1024;
    private const long Site = 2;
    private const string Token = "secondary-test-token";
    private const long OtherSite = 3;
    private const string OtherToken = "token-of-another-site";
    /// <summary>A proxy that takes a whole request before it passes it on, and one that ends every request after 60 seconds.</summary>
    private const string ProxiedLine = "proxied", DirectLine = "direct", ImpatientLine = "impatient";

    private readonly string _transferId = Guid.NewGuid().ToString("N");
    private RepositoryFixture _fixture = null!;
    private Host? _primary;

    public async Task InitializeAsync() => _fixture = await RepositoryFixture.CreateAsync();

    public async Task DisposeAsync()
    {
        _primary?.Dispose();
        await _fixture.DisposeAsync();
    }

    // ---- How fast it is ------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Jobs_with_a_repository_here_share_the_limit_of_each_direction_and_small_messages_do_not_wait()
    {
        Start(fromSite: 16, toSite: 32);
        var line = new SiteLine();
        await using var one = await ConnectAsync(Register(await OpenAsync("task/a")), line);
        await using var other = await ConnectAsync(Register(await OpenAsync("task/b")), line);
        var chunks = Chunks(4, 1536 * 1024);

        var sending = MeasureAsync(() => Task.WhenAll(one.PutAsync([chunks[0]], default), other.PutAsync([chunks[1]], default), one.PutAsync([chunks[2]], default), other.PutAsync([chunks[3]], default)));
        using var client = Client();
        await Task.Delay(200);
        var small = await MeasureAsync(async () =>
        {
            await one.KeepAliveAsync(default);
            (await client.PostAsync("/api/secondary/poll", null)).EnsureSuccessStatusCode();
            (await client.GetAsync($"/api/secondary/transfers/{_transferId}/stream-status")).EnsureSuccessStatusCode();
        });
        Assert.False(sending.IsCompleted);
        Assert.InRange(small.TotalSeconds, 0, 1);
        AssertSpeed(4 * 1536 * 1024, 16, await sending);

        IReadOnlyList<StoredChunk> read = [];
        AssertSpeed(4 * 1536 * 1024, 32, await MeasureAsync(async () => read = await one.ReadAsync([.. chunks.Select(chunk => chunk.Id)], default)));
        Assert.Equal(chunks[0].Data.ToArray(), read[0].Data.ToArray());
        Assert.Equal(0, line.Repeated);
    }

    [Fact]
    public async Task A_repository_at_the_site_is_used_within_the_limits_too()
    {
        Start(fromSite: 32, toSite: 16);
        var host = new RepositoryHostClient(new HttpClient(), Address, Token, NullLogger.Instance);
        using var stop = new CancellationTokenSource();
        var running = host.RunAsync((_, request, token) => _fixture.Engine.OpenSessionAsync(request, token), stop.Token);
        await using (var session = await _primary!.Services.GetRequiredService<RepositoryRelay>().OpenAsync(Site, new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "run-1" }, "{}", default))
        {
            var chunks = Chunks(3, MiB);
            AssertSpeed(3 * MiB, 16, await MeasureAsync(() => Task.WhenAll(chunks.Select(chunk => session.PutAsync([chunk], default)))));
            IReadOnlyList<StoredChunk> read = [];
            AssertSpeed(3 * MiB, 32, await MeasureAsync(async () => read = await session.ReadAsync([.. chunks.Select(chunk => chunk.Id)], default)));
            Assert.Equal(chunks[2].Data.ToArray(), read[2].Data.ToArray());
        }
        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task The_older_transfers_keep_to_the_limits()
    {
        Start(fromSite: 16, toSite: 32);
        using var client = Client();
        var transfer = $"/api/secondary/transfers/{_transferId}";
        var block = RepositoryFixture.Random(3 * MiB, 1);

        using var source = new HttpRequestMessage(HttpMethod.Put, $"{transfer}/source") { Content = new ByteArrayContent(block) };
        foreach (var (name, value) in new[] { ("Offset", "0"), ("Job-Id", "0"), ("Total", "-1") }) source.Headers.Add($"X-MatBu-Transfer-{name}", value);
        var chunk = $"{transfer}/incremental-chunks/{Convert.ToHexStringLower(SHA256.HashData(block))}";
        // Both at once: together they are as fast as the limit.
        AssertSpeed(6 * MiB, 16, await MeasureAsync(() => Task.WhenAll(SendAsync(source), SendAsync(new HttpRequestMessage(HttpMethod.Put, chunk) { Content = new ByteArrayContent(block) }))));

        AssertSpeed(3 * MiB, 32, await MeasureAsync(async () => Assert.Equal(block, await client.GetByteArrayAsync($"{transfer}/stream?offset=0&maxBytes={block.Length}"))));
        AssertSpeed(3 * MiB, 32, await MeasureAsync(async () => Assert.Equal(block, await client.GetByteArrayAsync(chunk))));
        await File.WriteAllBytesAsync(_primary!.Services.GetRequiredService<GatewayTransferService>().GetRestorePackagePath(_transferId), block);
        AssertSpeed(3 * MiB, 32, await MeasureAsync(async () => Assert.Equal(block, await client.GetByteArrayAsync($"{transfer}/target?taskId=3&offset=0"))));

        async Task SendAsync(HttpRequestMessage request) => (await client.SendAsync(request)).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task A_change_takes_effect_within_seconds_while_a_block_is_on_its_way(bool isOld)
    {
        // More than a minute.
        Start(fromSite: 4, toSite: null);
        await using var site = isOld ? null : await NewSite.StartAsync(Address);
        using var client = site?.Client() ?? Client();
        var block = RepositoryFixture.Random(32 * MiB, 1);
        var sending = client.PutAsync($"/api/secondary/transfers/{_transferId}/incremental-chunks/{Convert.ToHexStringLower(SHA256.HashData(block))}", new ByteArrayContent(block));
        await Task.Delay(500);
        Assert.False(sending.IsCompleted);
        _primary!.Update(data => data.Instances.Single(item => item.Id == Site).LimitFromSiteMbit = null);
        Assert.Equal(HttpStatusCode.OK, (await sending.WaitAsync(TimeSpan.FromSeconds(10))).StatusCode);
    }

    // ---- 1 Mbit/s in fast motion ---------------------------------------------------------------------------------------------------

    /// <summary>Also behind a proxy that takes a whole request before it passes it on: the Secondary then hears nothing until the answer.</summary>
    [Theory]
    [InlineData(DirectLine, 20, 16, true), InlineData(ProxiedLine, 10, 8, true)]
    [InlineData(DirectLine, 40, 16, false), InlineData(ProxiedLine, 40, 16, false)]
    public async Task A_large_request_gets_through_at_1_Mbit_without_being_repeated(string kind, int faster, int size, bool isOld)
    {
        var options = Faster(faster);
        Start(fromSite: faster, toSite: faster, options);
        var line = new SiteLine(kind);
        await using var site = isOld ? null : await NewSite.StartAsync(Address, line);
        await using var session = await ConnectAsync(Register(await OpenAsync("task/a")), line, options, site: site);
        var chunks = Chunks(size / 4, 4 * MiB);
        var transport = ((RemoteRepositorySession)session).Transport;
        AssertSpeed(size * MiB, faster, await MeasureAsync(() => transport.InvokeAsync(RepositoryWire.Put, RepositoryWire.EncodeRecords(chunks), default)));
        Assert.Equal((1, 0), (line.Sent, line.Repeated));
        // An old one hears again and again that it is still running. A new one has only then sent everything, and it was never quiet for long.
        if (isOld) Assert.True(line.Requests > 2, $"{line.Requests} requests");
        else Assert.InRange(line.LongestPause, TimeSpan.Zero, options.StallTimeout / 3);

        IReadOnlyList<StoredChunk> read = [];
        await MeasureAsync(async () => read = await session.ReadAsync([chunks[0].Id], default));
        Assert.Equal(chunks[0].Data.ToArray(), read[0].Data.ToArray());
        Assert.Equal(0, line.Repeated);
    }

    [Theory]
    [InlineData(true), InlineData(false)]
    public async Task A_low_limit_does_not_make_the_sender_open_more_requests(bool isOld)
    {
        const int faster = 20;
        var options = Faster(faster);
        Start(fromSite: faster, toSite: null, options);
        var line = new SiteLine();
        await using var site = isOld ? null : await NewSite.StartAsync(Address, line);
        await using var session = await ConnectAsync(Register(await OpenAsync("task/a")), line, options, site: site);
        await using (var pipeline = new ChunkPipeline(session, 64 * MiB, senders: 4, default) { Line = new LineLoad(isRemote: true, TimeSpan.FromMinutes(1) / faster) })
        {
            // Four batches of 6 MiB: one is almost a minute of this line.
            for (var number = 0; number < 8; number++) await pipeline.AddAsync(RepositoryFixture.Random(3 * MiB, number), ChunkKind.Data);
            await pipeline.DrainAsync();
        }
        // On a line without a limit three and more are on their way at once.
        Assert.InRange(line.MostAtOnce, 1, 2);
        Assert.Equal(0, line.Repeated);
        // At most what the line takes in the time of a put (15 seconds), and no crumbs either.
        Assert.InRange(session.PreferredPutLength, 0.2 * 15 * 125_000, 1.4 * 15 * 125_000);
    }

    /// <summary>
    /// An incremental job with blocks of 16 MiB. Behind a proxy the first attempts of an old Secondary fail, for it hears nothing for too long; then the Primary takes the
    /// block faster. A new one is through at once, except when long requests are cut off: then it sends the block faster itself.
    /// </summary>
    [Theory]
    [InlineData(DirectLine, 20, true), InlineData(ProxiedLine, 20, true)]
    [InlineData(DirectLine, 40, false), InlineData(ProxiedLine, 40, false), InlineData(ImpatientLine, 20, false)]
    public async Task A_block_of_16_MiB_of_the_older_transfers_gets_through_at_1_Mbit(string kind, int faster, bool isOld)
    {
        var line = new SiteLine(kind, isOld) { CutOffAfter = TimeSpan.FromMinutes(1) / faster };
        using var rig = new SecondaryRig(BackupMethod.ReverseIncremental, targetInstance: 1, network: line);
        rig.Task.ChunkSizeMiB = 16;
        rig.Store.UpdateInstance(Site, site => site.LimitFromSiteMbit = faster);
        var worker = rig.OnSecondary<SecondaryConnectionWorker>();
        worker.BlockSilence /= faster;
        var limits = rig.OnPrimary<LineLimits>();
        (limits.LongestWait, limits.BlockPatience, limits.CataloguePatience) = (limits.LongestWait / faster, limits.BlockPatience / faster, limits.CataloguePatience / faster);
        await File.WriteAllBytesAsync(Path.Combine(rig.Source, "groß.bin"), RepositoryFixture.Random(16 * MiB, 1));
        var own = rig.OnSecondary<SendLimit>();
        own.BlockPatience /= faster;
        if (!isOld) await LoneSecondary.UntilAsync(() => own.Line.IsLimited, "The site does not know its limit.");

        var taken = await MeasureAsync(() => rig.RunSuccessfullyAsync());

        if (kind == DirectLine || kind == ProxiedLine && !isOld)
        {
            Assert.Equal(1, line.Sent);
            Assert.True(taken > TimeSpan.FromSeconds(16 * MiB / (faster * 125_000.0) - 0.5), $"{taken}");
        }
        else Assert.InRange(line.Sent, 3, 4);
        Assert.Equal(!isOld, own.Line.IsLimited);
    }

    /// <summary>A Secondary of an older version says nothing while it fetches a block or a list of files. That it takes them is a sign of life as well.</summary>
    [Fact]
    public async Task What_a_site_is_just_fetching_keeps_its_command_alive()
    {
        // Three seconds, and after one without a sign the command is given up.
        Start(fromSite: null, toSite: 4);
        using var client = Client();
        var block = RepositoryFixture.Random(3 * MiB / 2, 1);
        using var source = new HttpRequestMessage(HttpMethod.Put, $"/api/secondary/transfers/{_transferId}/source") { Content = new ByteArrayContent(block) };
        foreach (var (name, value) in new[] { ("Offset", "0"), ("Job-Id", "0"), ("Total", "-1") }) source.Headers.Add($"X-MatBu-Transfer-{name}", value);
        (await client.SendAsync(source)).EnsureSuccessStatusCode();
        var commands = _primary!.Services.GetRequiredService<SecondaryCommandService>();
        var waiting = commands.WaitForCompletionAsync(commands.LeaseNext(Token)!.Id, TimeSpan.FromSeconds(1), default);

        Assert.Equal(block, await client.GetByteArrayAsync($"/api/secondary/transfers/{_transferId}/stream?offset=0&maxBytes={block.Length}"));

        Assert.False(waiting.IsCompleted);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Contains("keinen Fortschritt", error.Message);
    }

    /// <summary>The list names every file, so with many small ones it is what takes longest.</summary>
    [Fact]
    public async Task A_long_list_of_files_reaches_a_site_at_1_Mbit()
    {
        var line = new SiteLine();
        using var rig = new SecondaryRig(BackupMethod.ReverseIncremental, sourceInstance: 1, settings: new TransferSettings { SecondaryHeartbeatSeconds = 2 }, network: line);
        rig.OnPrimary<TransferSettingsStore>().Save(new TransferSettings { SecondaryIdleTimeoutSeconds = 5 });
        rig.Store.UpdateInstance(Site, site => site.LimitToSiteMbit = 1);
        for (var number = 0; number < 2000; number++) await File.WriteAllTextAsync(Path.Combine(rig.Source, $"{number}-{new string('a', 100)}.txt"), "1");

        var taken = await MeasureAsync(() => rig.RunSuccessfullyAsync());

        Assert.True(taken > TimeSpan.FromSeconds(6), $"{taken}: the list is too short for this test.");
        // The page shows that something moves, although no file has arrived yet.
        Assert.InRange(line.ReportsDuringList, 2, 10);
    }

    /// <summary>
    /// Four requests for 4 MiB each at once are 45 seconds of a line with 3 Mbit/s. The Primary reads an answer slowly for only 15, so most of that would come as fast as the
    /// line can, and it has to have room for each within 20.
    /// </summary>
    [Fact]
    public async Task A_restore_from_a_site_keeps_to_the_limit_brings_nothing_twice_and_holds_up_no_other_site()
    {
        const int faster = 20, megabits = 3 * faster;
        var options = Faster(faster);
        Start(fromSite: megabits, toSite: null, options);
        AddOtherSite();
        var content = RepositoryFixture.Random(32 * MiB, 1);
        var version = await _fixture.SaveAsync(new Dictionary<string, byte[]> { ["groß.bin"] = content });
        var (line, other) = (new SiteLine(), new SiteLine());
        using var stop = new CancellationTokenSource();
        Task[] sites = [HostAsync(line, Token, stop.Token, options), HostAsync(other, OtherToken, stop.Token, options)];
        var relay = Relay;

        var restore = MeasureAsync(() => RestoreAsync(Site, content));
        await Task.Delay(TimeSpan.FromSeconds(1));
        await RestoreAsync(OtherSite, content);
        await RestoreAsync(OtherSite, content);
        Assert.False(restore.IsCompleted, "The other site had to wait.");
        AssertSpeed(content.Length, megabits, await restore);
        Assert.Equal((0, 0), (line.Refused, other.Refused));
        Assert.InRange(line.Answered, content.Length, content.Length * 1.05);
        // One block at a time, the largest there is.
        Assert.InRange(line.MostAnswered, 1, 4.1 * MiB);
        Assert.Equal(0, relay.BufferedBytes);
        await stop.CancelAsync();
        await Task.WhenAll(sites).WaitAsync(TimeSpan.FromSeconds(20));

        async Task RestoreAsync(long site, byte[] expected)
        {
            await using var session = await relay.OpenAsync(site, new SessionRequest { Purpose = SessionPurpose.Read }, "{}", default);
            var reader = new RepositoryReader(session);
            var position = 0;
            await foreach (var entry in reader.EntriesAsync((await session.GetSnapshotAsync(version.Id, default))!.Manifest))
                await foreach (var part in reader.ReadFileAsync(entry))
                {
                    Assert.True(part.Span.SequenceEqual(expected.AsSpan(position, part.Length)));
                    position += part.Length;
                }
            Assert.Equal(expected.Length, position);
        }
    }

    [Fact]
    public async Task A_block_that_came_faster_than_the_limit_makes_only_its_reader_wait()
    {
        const int faster = 20;
        var options = Faster(faster);
        Start(fromSite: faster, toSite: null, options);
        var (chunk, line, relay) = (Chunks(1, 4 * MiB)[0], new SiteLine(), Relay);
        await (await OpenAsync("task/a")).PutAsync([chunk], default);
        using var stop = new CancellationTokenSource();
        var running = HostAsync(line, Token, stop.Token, options);
        await using (var session = await relay.OpenAsync(Site, new SessionRequest { Purpose = SessionPurpose.Read }, "{}", default))
        {
            var reading = MeasureAsync(() => session.ReadAsync([chunk.Id], default));
            while (line.Answered < 4 * MiB) await Task.Delay(10);
            // The site is rid of it after 15 of 33 seconds. From then on it takes up no memory that the answers of other sites need.
            await Task.Delay(50);
            Assert.Equal((false, 0L), (reading.IsCompleted, relay.BufferedBytes));
            AssertSpeed(4 * MiB, faster, await reading);
        }
        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(20));
    }

    /// <summary>What is on its way to or from a slow site fills the memory for it, which all sites share. The next one still gets through before anything of that is, also when it has a higher limit itself.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(1000)]
    public async Task A_site_with_a_low_limit_does_not_fill_the_memory_for_blocks(int? limitOfOther)
    {
        Start(fromSite: 10, toSite: 20);
        AddOtherSite(limitOfOther);
        using var stop = new CancellationTokenSource();
        Task[] sites = [HostAsync(new SiteLine(), Token, stop.Token), HostAsync(new SiteLine(), OtherToken, stop.Token)];
        var chunks = Chunks(8, 4 * MiB);
        var purpose = new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "run-1" };
        await using (var slow = await Relay.OpenAsync(Site, purpose, "{}", default))
        await using (var other = await Relay.OpenAsync(OtherSite, purpose with { Group = "task/b" }, "{}", default))
        {
            var transport = ((RemoteRepositorySession)slow).Transport;
            await BesideAsync(new[] { 0, 4 }.Select(start => (Func<CancellationToken, Task>)(token => transport.InvokeAsync(RepositoryWire.Put, RepositoryWire.EncodeRecords(chunks, start, 4), token))), () => other.PutAsync(chunks, default));
            await using (var here = await ConnectAsync(Register(await OpenAsync("task/c")), new SiteLine()))
            await using (var beside = await ConnectAsync(Register(await OpenAsync("task/d"), OtherSite), new SiteLine(), token: OtherToken))
            {
                var primary = ((RemoteRepositorySession)here).Transport;
                await BesideAsync(Enumerable.Range(0, 3).Select(_ => (Func<CancellationToken, Task>)(token => primary.InvokeAsync(RepositoryWire.Put, RepositoryWire.EncodeRecords(chunks, 0, 4), token))), () => beside.PutAsync(chunks, default));
            }
            await BesideAsync(chunks.Take(4).Select(chunk => (Func<CancellationToken, Task>)(token => slow.ReadAsync([chunk.Id], token))), () => other.ReadAsync([chunks[7].Id], default));
        }
        await stop.CancelAsync();
        await Task.WhenAll(sites).WaitAsync(TimeSpan.FromSeconds(20));

        // One of the slow ones takes at least three seconds. Together they would fill the memory, for no less than nine.
        static async Task BesideAsync(IEnumerable<Func<CancellationToken, Task>> slowly, Func<Task> quickly)
        {
            using var enough = new CancellationTokenSource();
            var running = slowly.Select(work => work(enough.Token)).ToList();
            await Task.Delay(300);
            await quickly().WaitAsync(TimeSpan.FromSeconds(8));
            Assert.All(running, work => Assert.False(work.IsCompleted));
            await enough.CancelAsync();
            foreach (var work in running) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        }
    }

    // ---- What the pages say --------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_page_of_the_site_saves_the_limit_and_the_run_says_it()
    {
        Start(null, null, isOnPort: false);
        using var browser = await _primary!.AdminAsync();
        var page = await browser.GetStringAsync($"/Instances/Edit?id={Site}");
        Assert.Contains("Bandbreite begrenzen", page);
        Assert.DoesNotContain("Bandbreite begrenzen", await browser.GetStringAsync("/Instances/Edit?id=1"));

        async Task<HttpResponseMessage> PostAsync(params (string Name, string Value)[] values) => await browser.PostAsync($"/Instances/Edit?id={Site}", new FormUrlEncodedContent(
            [new("__RequestVerificationToken", SignIn.AntiforgeryToken(page)), new("Input.Name", "Standort B"), new("Input.Endpoint", "https://backup.example.de"), new("Input.Enabled", "true"),
                .. values.Select(item => KeyValuePair.Create("Input." + item.Name, item.Value))]));
        MatBuInstance Saved() => _primary.Services.GetRequiredService<PersistentStore>().Read().Instances.Single(item => item.Id == Site);

        foreach (var (name, value, message) in new[] { ("LimitFromSiteMbit", "0", "Bitte 1 bis 10000 Mbit/s eingeben."), ("LimitToSiteMbit", "10001", "Bitte 1 bis 10000 Mbit/s eingeben."), ("LimitFrom", "07:00", "Bitte beide Uhrzeiten eingeben") })
        {
            var refused = await PostAsync((name, value));
            Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
            Assert.Contains(message, WebUtility.HtmlDecode(await refused.Content.ReadAsStringAsync()));
        }
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(("LimitToSiteMbit", "viel"))).StatusCode);
        Assert.Null(Saved().LimitToSiteMbit);

        // Without a check mark the browser sends only the hidden field.
        Assert.Contains("<input name=\"Input.LimitOnWeekends\" type=\"hidden\" value=\"false\"", page);
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(("LimitFromSiteMbit", "20"), ("LimitToSiteMbit", ""), ("LimitFrom", "22:00"), ("LimitUntil", "06:00"), ("LimitOnWeekends", "false"))).StatusCode);
        var site = Saved();
        Assert.Equal((20, null, "22:00", "06:00", false), (site.LimitFromSiteMbit, site.LimitToSiteMbit, site.LimitFrom, site.LimitUntil, site.LimitOnWeekends));
        page = await browser.GetStringAsync($"/Instances/Edit?id={Site}");
        Assert.Contains("value=\"22:00\"", page);
        Assert.Equal(HttpStatusCode.Redirect, (await PostAsync(("LimitFromSiteMbit", "20"), ("LimitToSiteMbit", "5"), ("LimitOnWeekends", "true"))).StatusCode);

        // From the site to here; from here to the site; and a run that has ended.
        Assert.Equal(20, await LimitOfAsync(7));
        Assert.Equal(5, await LimitOfAsync(8));
        Assert.Null(await LimitOfAsync(9));
        // Proxmox sends to the receiver of the site itself.
        Assert.Null(await LimitOfAsync(10));
        Assert.Contains("begrenzt auf 20 Mbit/s", WebUtility.HtmlDecode(await browser.GetStringAsync("/Jobs/Details?id=7")));

        async Task<int?> LimitOfAsync(long run)
        {
            var limit = (await browser.GetFromJsonAsync<JsonElement>($"/api/transfer-jobs/{run}")).GetProperty("limit");
            return limit.ValueKind == JsonValueKind.Null ? null : limit.GetInt32();
        }
    }

    // ---- Helpers -------------------------------------------------------------------------------------------------------------------

    private string Address => _primary!.ClientOptions.BaseAddress.ToString();

    private void Start(int? fromSite, int? toSite, RepositoryConnectionOptions? options = null, bool isOnPort = true)
    {
        _primary = new Host(options ?? new RepositoryConnectionOptions());
        if (isOnPort)
        {
            _primary.UseKestrel(0);
            _primary.StartServer();
        }
        var store = _primary.Services.GetRequiredService<PersistentStore>();
        store.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = Site, Name = "Standort B", Role = InstanceRole.Secondary, Enabled = true, LimitFromSiteMbit = fromSite, LimitToSiteMbit = toSite });
            store.SetInstanceToken(data, Site, Token);
            data.TransferJobs.Add(new TransferJob { Id = 7, TransferId = _transferId, State = TransferJobLogic.Running, SourceInstanceId = Site, TargetInstanceId = 1 });
            data.TransferJobs.Add(new TransferJob { Id = 8, TransferId = "8", State = TransferJobLogic.Running, SourceInstanceId = 1, TargetInstanceId = Site });
            data.TransferJobs.Add(new TransferJob { Id = 9, TransferId = "9", State = TransferJobLogic.Completed, SourceInstanceId = Site, TargetInstanceId = 1 });
            data.TransferJobs.Add(new TransferJob { Id = 10, TransferId = "10", State = TransferJobLogic.Running, SourceInstanceId = 1, TargetInstanceId = Site, Method = BackupMethod.Deduplicated, SourceObjectKind = nameof(ObjectKind.Proxmox) });
        });
        _primary.Services.GetRequiredService<SecondaryCommandService>().Queue(Site, SecondaryCommandKind.ExportSource, _transferId, new { });
    }

    private HttpClient Client() => new() { BaseAddress = new Uri(Address), DefaultRequestHeaders = { { "X-MatBu-Instance-Token", Token } } };

    private RepositoryRelay Relay => _primary!.Services.GetRequiredService<RepositoryRelay>();

    private void AddOtherSite(int? limit = null)
    {
        var store = _primary!.Services.GetRequiredService<PersistentStore>();
        store.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = OtherSite, Name = "Standort C", Role = InstanceRole.Secondary, Enabled = true, LimitFromSiteMbit = limit, LimitToSiteMbit = limit });
            store.SetInstanceToken(data, OtherSite, OtherToken);
        });
    }

    /// <summary>A Secondary that has the repository.</summary>
    private Task HostAsync(SiteLine line, string token, CancellationToken cancellationToken, RepositoryConnectionOptions? options = null) =>
        new RepositoryHostClient(new HttpClient(line) { Timeout = Timeout.InfiniteTimeSpan }, Address, token, NullLogger.Instance, options)
            .RunAsync((_, request, token) => _fixture.Engine.OpenSessionAsync(request, token), cancellationToken);

    private Task<IRepositorySession> OpenAsync(string group) => _fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = "run-1" }, default);
    private string Register(IRepositorySession session, long site = Site) => _primary!.Services.GetRequiredService<RepositorySessionRegistry>().Register(session, site);

    private Task<IRepositorySession> ConnectAsync(string id, SiteLine line, RepositoryConnectionOptions? options = null, string token = Token, NewSite? site = null) =>
        PrimaryRepositoryTransport.OpenAsync(site?.Client() ?? new HttpClient(line, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }, Address, token, id, NullLogger.Instance, default, site?.Sharing(options) ?? options);

    private static RepositoryConnectionOptions Faster(int factor)
    {
        var usual = new RepositoryConnectionOptions();
        return usual with
        {
            AnswerWithin = usual.AnswerWithin / factor,
            PollWait = usual.PollWait / factor,
            AliveInterval = usual.AliveInterval / factor,
            CallSilence = usual.CallSilence / factor,
            StallTimeout = usual.StallTimeout / factor,
            PutTime = usual.PutTime / factor,
            FirstRetryDelay = usual.FirstRetryDelay / factor,
            LongestRetryDelay = usual.LongestRetryDelay / factor
        };
    }

    private static List<StoredChunk> Chunks(int count, int length) => [.. Enumerable.Range(0, count).Select(number => ChunkCodec.Encode(ChunkKind.Data, RepositoryFixture.Random(length, number)))];

    private static async Task<TimeSpan> MeasureAsync(Func<Task> work)
    {
        var started = Stopwatch.GetTimestamp();
        await work().WaitAsync(TimeSpan.FromSeconds(60));
        return Stopwatch.GetElapsedTime(started);
    }

    /// <summary>Roughly: never faster than allowed, apart from the quarter of a second at the beginning, and not much slower either.</summary>
    private static void AssertSpeed(long bytes, int megabits, TimeSpan taken)
    {
        var expected = bytes / (megabits * 125_000.0);
        Assert.InRange(taken.TotalSeconds, 0.95 * expected - 0.3, 1.5 * expected + 1);
    }

    private sealed class Host(RepositoryConnectionOptions options) : MatBuFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services => services.AddSingleton(options));
        }
    }

    /// <summary>What a site sends: counts the requests with blocks, and measures how evenly the data leave it.</summary>
    /// <param name="isOld">The Secondary behind it neither says that it sends evenly nor understands the limit.</param>
    private sealed class SiteLine(string kind = DirectLine, bool isOld = false) : DelegatingHandler(new SocketsHttpHandler())
    {
        private readonly Lock _gate = new();
        private readonly List<(TimeSpan At, int Bytes)> _pieces = [];
        private readonly long _started = Stopwatch.GetTimestamp();
        public TimeSpan CutOffAfter { get; init; }
        public long Bytes { get { lock (_gate) return _pieces.Sum(piece => (long)piece.Bytes); } }
        public double BytesPerSecond { get { lock (_gate) return _pieces.Skip(1).Sum(piece => (long)piece.Bytes) / (_pieces[^1].At - _pieces[0].At).TotalSeconds; } }
        public TimeSpan LongestPause { get { lock (_gate) return _pieces.Zip(_pieces.Skip(1), (one, next) => next.At - one.At).Max(); } }

        /// <summary>As much left the site in the time in which it was most.</summary>
        public long MostWithin(TimeSpan time)
        {
            lock (_gate)
            {
                long most = 0, sum = 0;
                for (int first = 0, last = 0; last < _pieces.Count; last++)
                {
                    sum += _pieces[last].Bytes;
                    while (_pieces[last].At - _pieces[first].At > time) sum -= _pieces[first++].Bytes;
                    most = Math.Max(most, sum);
                }
                return most;
            }
        }

        private void Left(int bytes)
        {
            lock (_gate) _pieces.Add((Stopwatch.GetElapsedTime(_started), bytes));
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (isOld && request.Headers.Remove(MatBuCapabilities.CapabilitiesHeader)) request.Headers.Add(MatBuCapabilities.CapabilitiesHeader, MatBuCapabilities.All.Replace(" " + MatBuCapabilities.EvenSending, ""));
            var path = request.RequestUri!.AbsolutePath;
            if (request.Content is { } content && (path.Contains("/transfers/") || path.Contains("/repository/"))) request.Content = new ThroughContent(content, connection => new WatchedStream(connection, Left));
            var answer = await CountAsync(request, cancellationToken);
            if (isOld) answer.Headers.Remove(SendLimit.Header);
            return answer;
        }

        private readonly HashSet<string> _known = [];
        private int _atOnce;

        /// <summary>With their blocks.</summary>
        public int Sent { get; private set; }
        /// <summary>The blocks had to travel again.</summary>
        public int Repeated { get; private set; }
        /// <summary>Also those that only ask for the answer.</summary>
        public int Requests { get; private set; }
        public int MostAtOnce { get; private set; }
        /// <summary>The bytes of the answers from a repository at the site, and how often the Primary had no room for one.</summary>
        public long Answered { get; private set; }
        public int Refused { get; private set; }
        /// <summary>The bytes of the answers that were on their way at once.</summary>
        public long MostAnswered { get; private set; }
        private long _answering;
        /// <summary>How often the list of all files left the site.</summary>
        public int Lists { get; private set; }
        /// <summary>What the Secondary says about a command while it fetches the list of all files.</summary>
        public int ReportsDuringList { get; private set; }
        private bool _isFetchingList;

        private async Task<HttpResponseMessage> CountAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (_gate)
            {
                if (request.Method == HttpMethod.Post && path.EndsWith("/incremental-manifest", StringComparison.Ordinal)) Lists++;
                if (request.Method == HttpMethod.Get && path.Contains("/incremental-")) _isFetchingList = path.EndsWith("/incremental-manifest", StringComparison.Ordinal);
                if (_isFetchingList && path.EndsWith("/progress", StringComparison.Ordinal)) ReportsDuringList++;
            }
            if (path.Contains("/repository/v1/calls/", StringComparison.Ordinal))
            {
                var bytes = request.Content?.Headers.ContentLength ?? 0;
                lock (_gate) MostAnswered = Math.Max(MostAnswered, _answering += bytes);
                try
                {
                    var answer = await base.SendAsync(request, cancellationToken);
                    if (answer.StatusCode == HttpStatusCode.ServiceUnavailable) lock (_gate) Refused++;
                    return answer;
                }
                finally
                {
                    lock (_gate)
                    {
                        Answered += bytes;
                        _answering -= bytes;
                    }
                }
            }
            if (!path.EndsWith("/put", StringComparison.Ordinal) && !path.Contains("/incremental-chunks/")) return await base.SendAsync(request, cancellationToken);
            var hasBlocks = request.Content?.Headers.ContentLength > 0;
            lock (_gate)
            {
                Requests++;
                if (hasBlocks) Sent++;
                if (hasBlocks && request.Headers.TryGetValues("X-MatBu-Request", out var id) && !_known.Add(id.Single())) Repeated++;
                MostAtOnce = Math.Max(MostAtOnce, ++_atOnce);
            }
            try
            {
                if (kind == ProxiedLine && hasBlocks)
                {
                    var taken = new ByteArrayContent(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
                    foreach (var (name, values) in request.Content.Headers) taken.Headers.TryAddWithoutValidation(name, values);
                    request.Content = taken;
                }
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (kind == ImpatientLine) limit.CancelAfter(CutOffAfter);
                try { return await base.SendAsync(request, limit.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { throw new HttpRequestException("The proxy has ended the request."); }
            }
            finally { lock (_gate) _atOnce--; }
        }
    }
}
