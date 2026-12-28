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
/// with 1 Mbit/s would need minutes for runs here in fast motion: the rate and all times that matter by the same factor.
/// </summary>
public sealed class LineLimitTransferTests : IAsyncLifetime
{
    private const int MiB = 1024 * 1024;
    private const long Site = 2;
    private const string Token = "secondary-test-token";
    private const string ProxiedLine = "proxied", DirectLine = "direct";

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

    [Fact]
    public async Task A_change_takes_effect_within_seconds_while_a_block_is_on_its_way()
    {
        // More than a minute.
        Start(fromSite: 4, toSite: null);
        using var client = Client();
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
    [InlineData(DirectLine, 20, 16), InlineData(ProxiedLine, 10, 8)]
    public async Task A_large_request_gets_through_at_1_Mbit_without_being_repeated(string kind, int faster, int size)
    {
        var options = Faster(faster);
        Start(fromSite: faster, toSite: faster, options);
        var line = new SiteLine(kind == ProxiedLine);
        await using var session = await ConnectAsync(Register(await OpenAsync("task/a")), line, options);
        var chunks = Chunks(size / 4, 4 * MiB);
        var transport = ((RemoteRepositorySession)session).Transport;
        AssertSpeed(size * MiB, faster, await MeasureAsync(() => transport.InvokeAsync(RepositoryWire.Put, RepositoryWire.EncodeRecords(chunks), default)));
        Assert.Equal((1, 0), (line.Sent, line.Repeated));
        // It was not one request that lasted the whole time.
        Assert.True(line.Requests > 2, $"{line.Requests} requests");

        IReadOnlyList<StoredChunk> read = [];
        await MeasureAsync(async () => read = await session.ReadAsync([chunks[0].Id], default));
        Assert.Equal(chunks[0].Data.ToArray(), read[0].Data.ToArray());
        Assert.Equal(0, line.Repeated);
    }

    [Fact]
    public async Task A_low_limit_does_not_make_the_sender_open_more_requests()
    {
        const int faster = 20;
        var options = Faster(faster);
        Start(fromSite: faster, toSite: null, options);
        var line = new SiteLine();
        await using var session = await ConnectAsync(Register(await OpenAsync("task/a")), line, options);
        await using (var pipeline = new ChunkPipeline(session, 64 * MiB, senders: 4, default) { Line = new LineLoad(isRemote: true, TimeSpan.FromMinutes(1) / faster) })
        {
            // Four batches of 6 MiB: one is almost a minute of this line.
            for (var number = 0; number < 8; number++) await pipeline.AddAsync(RepositoryFixture.Random(3 * MiB, number), ChunkKind.Data);
            await pipeline.DrainAsync();
        }
        // On a line without a limit three and more are on their way at once.
        Assert.InRange(line.MostAtOnce, 1, 2);
        Assert.Equal(0, line.Repeated);
    }

    /// <summary>An incremental job with blocks of 16 MiB. Behind the proxy the first attempts fail, for the Secondary hears nothing for too long; then the Primary takes the block faster.</summary>
    [Theory]
    [InlineData(DirectLine), InlineData(ProxiedLine)]
    public async Task A_block_of_16_MiB_of_the_older_transfers_gets_through_at_1_Mbit(string kind)
    {
        const int faster = 20;
        var line = new SiteLine(kind == ProxiedLine);
        using var rig = new SecondaryRig(BackupMethod.ReverseIncremental, targetInstance: 1, network: line);
        rig.Task.ChunkSizeMiB = 16;
        rig.Store.UpdateInstance(Site, site => site.LimitFromSiteMbit = faster);
        var worker = rig.OnSecondary<SecondaryConnectionWorker>();
        worker.BlockSilence /= faster;
        var limits = rig.OnPrimary<LineLimits>();
        (limits.LongestWait, limits.BlockPatience, limits.CataloguePatience) = (limits.LongestWait / faster, limits.BlockPatience / faster, limits.CataloguePatience / faster);
        await File.WriteAllBytesAsync(Path.Combine(rig.Source, "groß.bin"), RepositoryFixture.Random(16 * MiB, 1));

        var taken = await MeasureAsync(() => rig.RunSuccessfullyAsync());

        if (kind == DirectLine)
        {
            Assert.Equal(1, line.Sent);
            Assert.True(taken > TimeSpan.FromSeconds(16 * MiB / (faster * 125_000.0) - 0.5), $"{taken}");
        }
        else Assert.InRange(line.Sent, 3, 5);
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
        });
        _primary.Services.GetRequiredService<SecondaryCommandService>().Queue(Site, SecondaryCommandKind.ExportSource, _transferId, new { });
    }

    private HttpClient Client() => new() { BaseAddress = new Uri(Address), DefaultRequestHeaders = { { "X-MatBu-Instance-Token", Token } } };

    private Task<IRepositorySession> OpenAsync(string group) => _fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = "run-1" }, default);
    private string Register(IRepositorySession session) => _primary!.Services.GetRequiredService<RepositorySessionRegistry>().Register(session, Site);

    private Task<IRepositorySession> ConnectAsync(string id, SiteLine line, RepositoryConnectionOptions? options = null) =>
        PrimaryRepositoryTransport.OpenAsync(new HttpClient(line, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan }, Address, Token, id, NullLogger.Instance, default, options);

    private static RepositoryConnectionOptions Faster(int factor)
    {
        var usual = new RepositoryConnectionOptions();
        return usual with
        {
            AnswerWithin = usual.AnswerWithin / factor,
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

    /// <summary>What a site sends: counts the requests with blocks. A proxy in between takes all of one before it passes it on.</summary>
    private sealed class SiteLine(bool isProxied = false) : DelegatingHandler(new SocketsHttpHandler())
    {
        private readonly Lock _gate = new();
        private readonly HashSet<string> _known = [];
        private int _atOnce;

        /// <summary>With their blocks.</summary>
        public int Sent { get; private set; }
        /// <summary>The blocks had to travel again.</summary>
        public int Repeated { get; private set; }
        /// <summary>Also those that only ask for the answer.</summary>
        public int Requests { get; private set; }
        public int MostAtOnce { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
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
                if (isProxied && hasBlocks)
                {
                    var taken = new ByteArrayContent(await request.Content!.ReadAsByteArrayAsync(cancellationToken));
                    foreach (var (name, values) in request.Content.Headers) taken.Headers.TryAddWithoutValidation(name, values);
                    request.Content = taken;
                }
                return await base.SendAsync(request, cancellationToken);
            }
            finally { lock (_gate) _atOnce--; }
        }
    }
}
