using System.Reflection;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;

// usage: ReceiverHost <folder>        receives backups into <folder>/target until it is stopped
//        ReceiverHost <folder> check  reads every block of every version again
var folder = args[0];
var target = Path.Combine(folder, "target");
Directory.CreateDirectory(target);
var storage = new TestStorage(new LocalRepositoryStorage(target), Path.Combine(folder, "hang"));
if (await RepositoryEngine.DescribeAsync(storage, default) is null) await RepositoryEngine.CreateAsync(storage, "Test", DateTimeOffset.UtcNow, default);
using var logging = LoggerFactory.Create(builder => builder.AddSimpleConsole(console => { console.SingleLine = true; console.TimestampFormat = "HH:mm:ss "; }));
await using var engine = await RepositoryEngine.OpenAsync(storage, (await RepositoryEngine.DescribeAsync(storage, default))!,
    new RepositoryOptions { DataFolder = Path.Combine(folder, "data"), InstanceId = "test", InstanceName = "Test" }, logging.CreateLogger("Repository"), default);

if (args.Length > 1)
{
    await using var session = await engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, default);
    Console.WriteLine(await session.MaintainAsync(new MaintenanceRequest { CheckPart = 1 }, default));
    foreach (var version in await session.ListSnapshotsAsync(null, default)) Console.WriteLine($"{version.Group} {version.BackupTime} {version.State}");
    return;
}

var backend = new Backend(engine);
await using var receiver = new ProxmoxReceiver(backend, new ProxmoxReceiverOptions
{
    Certificate = ProxmoxCertificate.LoadOrCreate(Path.Combine(folder, "receiver.pem"), DateTimeOffset.UtcNow),
    TempFolder = Path.Combine(Path.GetTempPath(), "matbu-pve"), InstanceName = "Test", MatBuVersion = Assembly.GetExecutingAssembly().GetName().Version!.ToString()
}, logging);
await receiver.StartAsync();
// The second way in: MatBu's own web server, without encryption, behind a reverse proxy (as in MatBu's Program.cs).
var web = WebApplication.CreateSlimBuilder();
web.Logging.ClearProviders();
web.WebHost.UseUrls("http://+:9293");
await using var site = web.Build();
site.MapWhen(http => ProxmoxReceiver.IsForReceiver(http.Request.Path), branch => branch.Run(async http => { if (!await receiver.HandleAsync(http)) http.Response.StatusCode = 503; }));
await site.StartAsync();
await File.WriteAllTextAsync(Path.Combine(folder, "fingerprint"), receiver.Fingerprint);
var stopped = new TaskCompletionSource();
using var signal = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, context => { context.Cancel = true; stopped.TrySetResult(); });
await stopped.Task;
receiver.CloseSessions();
await site.StopAsync();
await receiver.StopAsync();

internal sealed class Backend(RepositoryEngine engine) : IProxmoxReceiverBackend
{
    private const string TokenId = "matbu@pbs!pve1";

    public Task<IReadOnlyList<ProxmoxDatastore>> AuthenticateAsync(string tokenId, string secret, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ProxmoxDatastore>>(tokenId == TokenId && secret == Environment.GetEnvironmentVariable("MATBU_TEST_SECRET") ? [new ProxmoxDatastore { Name = "store1", TokenId = TokenId }] : []);

    public Task<IRepositorySession> OpenSessionAsync(string datastore, SessionRequest request, CancellationToken cancellationToken) => engine.OpenSessionAsync(request, cancellationToken);

    public Task ReportAsync(string datastore, string guest, SnapshotInfo? snapshot, string? error, CancellationToken cancellationToken)
    {
        // Peak and current memory of this process, as Linux counts it.
        var memory = File.Exists("/proc/self/status") ? string.Join(' ', File.ReadLines("/proc/self/status").Where(line => line.StartsWith("VmHWM") || line.StartsWith("VmRSS")).Select(line => string.Join(' ', line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))) : "";
        Console.WriteLine($"REPORT {DateTime.UtcNow:HH:mm:ss} {guest} " + (snapshot is null ? $"FAILED: {error}"
            : $"OK size={snapshot.Stats.Bytes} received={snapshot.Stats.ReadBytes} new={snapshot.Stats.NewBytes} stored={snapshot.Stats.StoredBytes}") + $" [{memory}]");
        return Task.CompletedTask;
    }

    public Task StoreLogAsync(string datastore, string snapshotId, string log, CancellationToken cancellationToken)
    {
        Console.WriteLine($"LOG {snapshotId} {log.Length} characters, begins with: {log.Split('\n')[0]}");
        return Task.CompletedTask;
    }
}

/// <summary>
/// The target of the test. While the file "hang" exists it takes nothing, like a NAS that restarts. It calls itself a small disk, because MatBu keeps a twentieth
/// of a disk free, and the computer this runs on has other things to do than to be empty.
/// </summary>
internal sealed class TestStorage(IRepositoryStorage inner, string hangFile) : IRepositoryStorage
{
    public string Location => inner.Location;
    public long ConnectionLosses => inner.ConnectionLosses;
    public async Task WriteAsync(string path, FileContent content, string replacedTo, CancellationToken cancellationToken)
    {
        while (File.Exists(hangFile)) await Task.Delay(200, cancellationToken);
        await inner.WriteAsync(path, content, replacedTo, cancellationToken);
    }
    public async Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken) =>
        await inner.GetSpaceAsync(cancellationToken) is { } space ? space with { TotalBytes = Math.Min(space.TotalBytes, 8L << 30), FreeBytes = Math.Min(space.FreeBytes, 8L << 30) } : null;
    public Task<bool> TargetExistsAsync(CancellationToken cancellationToken) => inner.TargetExistsAsync(cancellationToken);
    public Task<IReadOnlyList<StorageEntry>> ListAsync(string folder, CancellationToken cancellationToken) => inner.ListAsync(folder, cancellationToken);
    public Task<byte[]?> ReadFileAsync(string path, int maximumLength, CancellationToken cancellationToken) => inner.ReadFileAsync(path, maximumLength, cancellationToken);
    public Task ReadRangeAsync(string path, long offset, Memory<byte> buffer, CancellationToken cancellationToken) => inner.ReadRangeAsync(path, offset, buffer, cancellationToken);
    public Task<(long Length, ChunkId Hash)?> HashAsync(string path, CancellationToken cancellationToken) => inner.HashAsync(path, cancellationToken);
    public Task<bool> ReadThroughAsync(string path, IFileReader reader, CancellationToken cancellationToken) => inner.ReadThroughAsync(path, reader, cancellationToken);
    public Task<bool> MoveAsync(string from, string to, CancellationToken cancellationToken) => inner.MoveAsync(from, to, cancellationToken);
    public Task DeleteFileAsync(string path, CancellationToken cancellationToken) => inner.DeleteFileAsync(path, cancellationToken);
    public Task DeleteFolderAsync(string folder, CancellationToken cancellationToken) => inner.DeleteFolderAsync(folder, cancellationToken);
    public bool IsTransient(Exception exception) => inner.IsTransient(exception);
    public bool IsUnreadable(Exception exception) => inner.IsUnreadable(exception);
    public void Dispose() => inner.Dispose();
}
