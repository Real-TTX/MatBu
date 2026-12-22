using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MatBu.Tests.Platform;

/// <summary>
/// A Primary on a real port and the worker of a Secondary with its own data folder: a Full backup from a folder of the Secondary to a folder of
/// the Primary, above all what happens when a run was interrupted before.
/// </summary>
public sealed class SecondaryTransferTests : IDisposable
{
    private const string Token = "secondary-test-token";
    private const int MiB = 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-secondary-" + Guid.NewGuid().ToString("N"));
    private readonly string _source;
    private readonly string _target;
    private readonly string _transferId = Guid.NewGuid().ToString("N");
    private readonly MatBuFactory _primary = new();
    private readonly PersistentStore _store;
    private readonly SecondaryCommandService _commands;
    private readonly CountingHandler _network = new();

    public SecondaryTransferTests()
    {
        _source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        _target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        for (var i = 0; i < 4; i++) File.WriteAllBytes(Path.Combine(_source, $"file-{i}.bin"), RandomNumberGenerator.GetBytes(16 * MiB));

        _primary.UseKestrel(0);
        _primary.StartServer();
        _store = _primary.Services.GetRequiredService<PersistentStore>();
        _commands = _primary.Services.GetRequiredService<SecondaryCommandService>();
        _store.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = 2, Name = "Standort B", Role = InstanceRole.Secondary, Enabled = true });
            _store.SetInstanceToken(data, 2, Token);
            data.Objects.Add(new BackupObject { Id = 1, InstanceId = 2, Name = "Quelle", Kind = ObjectKind.LocalFolder, Location = _source });
            data.Objects.Add(new BackupObject { Id = 2, InstanceId = 1, Name = "Ziel", Kind = ObjectKind.LocalFolder, Location = _target });
            data.TransferJobs.Add(new TransferJob { Id = 7, TaskId = 3, TransferId = _transferId, State = "Running", Method = BackupMethod.Full, SourceObjectId = 1, TargetObjectId = 2 });
        });
    }

    private string Destination => Path.Combine(_target, "task-3-7.tar");

    [Fact]
    public async Task A_backup_arrives_complete_and_checked()
    {
        var command = await RunSecondaryAsync();

        Assert.True(command.State == "Completed", command.Error);
        await AssertTargetAsync(command);
        Assert.False(File.Exists(Destination + ".partial"));
    }

    [Fact]
    public async Task An_interrupted_backup_continues_behind_what_already_arrived()
    {
        // More than the backlog limit (16 MiB) has arrived: here the archive build used to wait forever for a transfer that waited for the archive.
        const int received = 40 * MiB;
        await WriteReceivedAsync(received);

        var command = await RunSecondaryAsync();

        Assert.True(command.State == "Completed", command.Error);
        await AssertTargetAsync(command);
        Assert.Equal(new FileInfo(Destination).Length - received, _network.BlockBytes);
    }

    [Fact]
    public async Task A_backup_whose_source_changed_starts_again()
    {
        await WriteReceivedAsync(40 * MiB);
        // All of them: the order in the archive is the one of the file system, and a change behind the received part is no reason to start again.
        foreach (var changed in Directory.GetFiles(_source))
        {
            var written = File.GetLastWriteTimeUtc(changed);
            File.WriteAllBytes(changed, RandomNumberGenerator.GetBytes(16 * MiB));
            File.SetLastWriteTimeUtc(changed, written);
        }

        var command = await RunSecondaryAsync();

        Assert.True(command.State == "Completed", command.Error);
        await AssertTargetAsync(command);
        Assert.Equal(new FileInfo(Destination).Length, _network.BlockBytes);
        Assert.Contains(_store.Read().JobSteps, step => step.TransferJobId == 7 && step.Stage == "Fortsetzen");
    }

    [Fact]
    public async Task A_line_that_breaks_costs_only_the_block_it_broke_in()
    {
        _network.FailEvery = 5;

        var command = await RunSecondaryAsync();

        Assert.True(command.State == "Completed", command.Error);
        await AssertTargetAsync(command);
        Assert.True(_network.Failures > 1);
    }

    [Fact]
    public async Task A_target_that_differs_at_the_end_is_not_published()
    {
        var transfers = _primary.Services.GetRequiredService<GatewayTransferService>();
        var content = RandomNumberGenerator.GetBytes(MiB);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        await transfers.ReceiveSourceChunkAsync(_transferId, 0, false, 7, -1, "", new MemoryStream(content), CancellationToken.None);
        await using (var damaged = new FileStream(Destination + ".partial", FileMode.Open)) { damaged.Position = 5; damaged.WriteByte((byte)~content[5]); }

        var result = await transfers.ReceiveSourceChunkAsync(_transferId, content.Length, true, 7, content.Length, sha256, Stream.Null, CancellationToken.None, mayPend: true);

        Assert.False(result.Success);
        Assert.Equal(0, result.Offset);
        Assert.Empty(Directory.GetFiles(_target));
    }

    [Fact]
    public async Task Blocks_of_32_MiB_are_accepted()
    {
        using var client = new HttpClient { BaseAddress = _primary.ClientOptions.BaseAddress };
        client.DefaultRequestHeaders.Add("X-MatBu-Instance-Token", Token);
        var block = RandomNumberGenerator.GetBytes(32 * MiB);
        var hash = Convert.ToHexStringLower(SHA256.HashData(block));

        var response = await client.PutAsync($"/api/secondary/transfers/{_transferId}/incremental-chunks/{hash}", new ByteArrayContent(block));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_catalogue_over_the_usual_body_limit_is_accepted()
    {
        using var client = new HttpClient { BaseAddress = _primary.ClientOptions.BaseAddress };
        client.DefaultRequestHeaders.Add("X-MatBu-Instance-Token", Token);
        var body = JsonSerializer.SerializeToUtf8Bytes(new { transferId = Guid.NewGuid().ToString("N"), taskToken = new string('x', 40 * MiB) });
        var content = new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };

        var response = await client.PostAsync($"/api/secondary/transfers/{_transferId}/incremental-manifest", content);

        // Read completely and refused for what it says, not for its size (413).
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Transfer-ID", await response.Content.ReadAsStringAsync());
    }

    /// <summary>What an interrupted run left on the target: the first bytes of the archive of the current source.</summary>
    private async Task WriteReceivedAsync(int length)
    {
        using var services = SecondaryServices();
        var archive = Path.Combine(_root, "earlier.tar");
        await services.GetRequiredService<ArchiveService>().CreateAsync(new BackupObject { Kind = ObjectKind.LocalFolder, Location = _source }, null, archive, CancellationToken.None);
        await using var input = File.OpenRead(archive);
        var received = new byte[length];
        await input.ReadExactlyAsync(received);
        await File.WriteAllBytesAsync(Destination + ".partial", received);
    }

    private async Task<SecondaryCommand> RunSecondaryAsync()
    {
        var request = new GatewaySourceRequest(_transferId, ObjectKind.LocalFolder, _source, null, null);
        var id = _commands.Queue(2, SecondaryCommandKind.ExportSource, _transferId, new SecondaryExportPayload(request, 7, new BackupConsistencySettings(BackupConsistencyMode.None, "", "", "", 60)));
        using var services = SecondaryServices();
        var worker = services.GetRequiredService<SecondaryConnectionWorker>();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            for (var waited = 0; waited < 600; waited++)
            {
                if (_commands.Get(id) is { State: "Completed" or "Failed" or "Cancelled" } finished) return finished;
                await Task.Delay(100);
            }
            throw new TimeoutException("The Secondary did not finish: " + JsonSerializer.Serialize(_commands.Get(id)));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    private async Task AssertTargetAsync(SecondaryCommand command)
    {
        var metrics = JsonSerializer.Deserialize<GatewayArchiveMetrics>(command.ResultJson)!;
        Assert.Equal(metrics.StoredBytes, new FileInfo(Destination).Length);
        Assert.Equal(metrics.Sha256, await ArchiveIntegrity.ComputeSha256Async(Destination, CancellationToken.None));
    }

    private ServiceProvider SecondaryServices()
    {
        var data = Directory.CreateDirectory(Path.Combine(_root, "secondary")).FullName;
        var previous = Environment.GetEnvironmentVariable("MATBU_DATA_PATH");
        var variables = new Dictionary<string, string?>
        {
            ["MATBU_DATA_PATH"] = data,
            ["MATBU_INSTANCE_ROLE"] = "Secondary",
            ["MATBU_PRIMARY_ENDPOINT"] = _primary.ClientOptions.BaseAddress.ToString(),
            ["MATBU_INSTANCE_TOKEN"] = Token
        };
        foreach (var (name, value) in variables) Environment.SetEnvironmentVariable(name, value);
        try
        {
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.AddDebug());
            services.AddDataProtection();
            services.AddSingleton<IHostEnvironment>(new SecondaryEnvironment(data));
            services.AddSingleton<IHttpClientFactory>(new Clients(_network));
            foreach (var type in new[]
            {
                typeof(PersistentStore), typeof(TransferSettingsStore), typeof(SmbClientService), typeof(ProxmoxService), typeof(ProxmoxBackupServerService),
                typeof(ProxmoxNativeBackupService), typeof(ObjectConnectivityTester), typeof(SecondaryCommandService), typeof(ArchiveService),
                typeof(SourceBrowserService), typeof(GatewayTransferService), typeof(IncrementalSourceService), typeof(ReverseIncrementalRepositoryService),
                typeof(BackupRetentionService), typeof(RestoreArchiveService), typeof(DockerConsistencyService), typeof(SecondaryConnectionWorker)
            }) services.AddSingleton(type);
            var provider = services.BuildServiceProvider();
            provider.GetRequiredService<TransferSettingsStore>().Save(new TransferSettings { BacklogHighMiB = 16, BacklogLowMiB = 8 });
            _ = provider.GetRequiredService<SecondaryConnectionWorker>();
            return provider;
        }
        finally
        {
            Environment.SetEnvironmentVariable("MATBU_DATA_PATH", previous);
            Environment.SetEnvironmentVariable("MATBU_PRIMARY_ENDPOINT", null);
            Environment.SetEnvironmentVariable("MATBU_INSTANCE_TOKEN", null);
        }
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("MATBU_INSTANCE_ROLE", null);
        _primary.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>Counts the bytes of the source blocks and lets requests fail like a broken line: before or after the Primary worked on them.</summary>
    private sealed class CountingHandler() : DelegatingHandler(new SocketsHttpHandler())
    {
        private int _requests;
        public int FailEvery { get; set; }
        public int Failures { get; private set; }
        public long BlockBytes { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/source", StringComparison.Ordinal)) return await base.SendAsync(request, cancellationToken);
            var count = Interlocked.Increment(ref _requests);
            var fails = FailEvery > 0 && count % FailEvery == 0;
            if (fails) Failures++;
            if (fails && Failures % 2 == 1) throw new HttpRequestException("line is down");
            BlockBytes += request.Content?.Headers.ContentLength ?? 0;
            var response = await base.SendAsync(request, cancellationToken);
            if (!fails) return response;
            response.Dispose();
            throw new HttpRequestException("the answer got lost");
        }
    }

    private sealed class SecondaryEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MatBu.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
