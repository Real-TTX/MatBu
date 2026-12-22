using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;
using MatBu.Tests.Repository;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Receiver = MatBu.Services.ProxmoxReceiver.ProxmoxReceiver;

namespace MatBu.Tests.ProxmoxReceiver;

/// <summary>What the receiver was told and what it reported.</summary>
internal sealed record Report(string Datastore, string Guest, SnapshotInfo? Snapshot, string? Error);

/// <summary>A receiver on a free port of this computer in front of a repository in a temporary folder.</summary>
internal sealed class ReceiverFixture : IProxmoxReceiverBackend, IAsyncDisposable
{
    public const string TokenId = "matbu@pbs!pve1";
    public const string OtherTokenId = "matbu@pbs!pve2";
    public const string Token = TokenId + ":geheim-1";
    public const string OtherToken = OtherTokenId + ":geheim-2";
    private static readonly X509Certificate2 Certificate = ProxmoxCertificate.Create(DateTimeOffset.UtcNow);

    public RepositoryFixture Repository { get; private init; } = null!;
    public Receiver Receiver { get; private set; } = null!;
    public ConcurrentQueue<Report> Reports { get; } = [];
    public ConcurrentDictionary<string, string> Logs { get; } = [];
    public ConcurrentQueue<SessionRequest> Opened { get; } = [];
    /// <summary>Puts something between the receiver and the session of the repository.</summary>
    public Func<IRepositorySession, SessionRequest, IRepositorySession> Wrap { get; set; } = (session, _) => session;
    /// <summary>Opening a session waits for it, whatever the caller wants.</summary>
    public Task Asleep { get; set; } = Task.CompletedTask;
    /// <summary>The administrator has renewed the token.</summary>
    public bool IsRevoked { get; set; }
    public long Now => Repository.Clock.GetUtcNow().ToUnixTimeSeconds();
    /// <summary>Short, because a socket allows only about 100 characters.</summary>
    public string TempFolder { get; } = Path.Combine(Path.GetTempPath(), "mbpve-" + Guid.NewGuid().ToString("N")[..12]);

    public static async Task<ReceiverFixture> CreateAsync(Func<ProxmoxReceiverOptions, ProxmoxReceiverOptions>? configure = null, Func<IRepositoryStorage, IRepositoryStorage>? storage = null)
    {
        var fixture = new ReceiverFixture { Repository = await RepositoryFixture.CreateAsync(storage) };
        var options = new ProxmoxReceiverOptions
        {
            Port = 0, Address = IPAddress.Loopback, Certificate = Certificate, TempFolder = fixture.TempFolder, Clock = fixture.Repository.Clock, InstanceName = "Test", WrongTokenDelay = TimeSpan.FromMilliseconds(100)
        };
        fixture.Receiver = new Receiver(fixture, configure?.Invoke(options) ?? options, NullLoggerFactory.Instance);
        await fixture.Receiver.StartAsync();
        return fixture;
    }

    public Task<IReadOnlyList<ProxmoxDatastore>> AuthenticateAsync(string tokenId, string secret, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ProxmoxDatastore>>($"{tokenId}:{secret}" switch
    {
        Token when !IsRevoked => [new ProxmoxDatastore { Name = "store1", TokenId = TokenId, Comment = "Büro" }, new ProxmoxDatastore { Name = "store2", TokenId = TokenId }],
        OtherToken => [new ProxmoxDatastore { Name = "store1", TokenId = OtherTokenId }],
        _ => []
    });

    public async Task<IRepositorySession> OpenSessionAsync(string datastore, SessionRequest request, CancellationToken cancellationToken)
    {
        Opened.Enqueue(request);
        await Asleep;
        return Wrap(await Repository.Engine.OpenSessionAsync(request, CancellationToken.None), request);
    }

    public Task ReportAsync(string datastore, string guest, SnapshotInfo? snapshot, string? error, CancellationToken cancellationToken)
    {
        Reports.Enqueue(new Report(datastore, guest, snapshot, error));
        return Task.CompletedTask;
    }

    public Task StoreLogAsync(string datastore, string snapshotId, string log, CancellationToken cancellationToken)
    {
        Logs[snapshotId] = log;
        return Task.CompletedTask;
    }

    public Task<ProxmoxTestClient> BackupAsync(string id = "100", string type = "vm", long? time = null, string? token = null, string store = "store1", string more = "") =>
        ProxmoxTestClient.OpenAsync(this, "backup", type, id, time ?? Now, token, store, more);

    public Task<ProxmoxTestClient> ReadAsync(long time, string id = "100", string type = "vm") => ProxmoxTestClient.OpenAsync(this, "reader", type, id, time);

    /// <summary>A complete backup of one disk and its configuration; later ones build on the last. Returns its time and the bytes of blocks that were sent.</summary>
    public async Task<(long Time, long Sent)> SaveDiskAsync(byte[] disk, string id = "100", bool reuse = false)
    {
        Repository.Clock.Advance(TimeSpan.FromMinutes(10));
        var time = Now;
        await using var client = await BackupAsync(id, time: time);
        byte[]? previous = null;
        if (await client.PreviousTimeAsync() is not null) previous = await client.PreviousAsync("drive-scsi0.img.fidx");
        await client.SendFileAsync("qemu-server.conf.blob", System.Text.Encoding.UTF8.GetBytes($"name: vm{id}\n"));
        var sent = await client.SendDiskAsync("drive-scsi0.img.fidx", disk, previous, reuse && previous is not null);
        await client.FinishAsync();
        return (time, sent);
    }

    /// <summary>The report of a session arrives a moment after its connection has ended.</summary>
    public async Task<Report> NextReportAsync()
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (Reports.TryDequeue(out var report)) return report;
            await Task.Delay(20);
        }
        throw new TimeoutException("No report came.");
    }

    public async Task WaitForEndAsync()
    {
        for (var attempt = 0; attempt < 500 && Receiver.SessionCount > 0; attempt++) await Task.Delay(20);
        Assert.Equal(0, Receiver.SessionCount);
    }

    public HttpClient Api(string? token = Token, char separator = '=')
    {
        var http = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) => ProxmoxCertificate.Fingerprint(certificate!) == Receiver.Fingerprint
        }) { BaseAddress = new Uri($"https://127.0.0.1:{Receiver.Port}/api2/json/") };
        if (token is not null) http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"PBSAPIToken{separator}{token}");
        return http;
    }

    public async ValueTask DisposeAsync()
    {
        await Receiver.DisposeAsync();
        await Repository.DisposeAsync();
        if (Directory.Exists(TempFolder)) Directory.Delete(TempFolder, true);
    }
}

/// <summary>Passes everything on; a test changes what it needs.</summary>
internal class ForwardingSession(IRepositorySession inner) : IRepositorySession
{
    public virtual SessionInfo Info => inner.Info;
    public Task<bool[]> MissingAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) => inner.MissingAsync(ids, cancellationToken);
    public virtual Task<long> PutAsync(IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken) => inner.PutAsync(chunks, cancellationToken);
    public Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public virtual Task<SnapshotInfo> CommitAsync(SnapshotDocument snapshot, CancellationToken cancellationToken) => inner.CommitAsync(snapshot, cancellationToken);
    public virtual Task<IReadOnlyList<StoredChunk>> ReadAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) => inner.ReadAsync(ids, cancellationToken);
    public virtual Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string? group, CancellationToken cancellationToken) => inner.ListSnapshotsAsync(group, cancellationToken);
    public Task<IReadOnlyList<string>> ListDeletedSnapshotsAsync(CancellationToken cancellationToken) => inner.ListDeletedSnapshotsAsync(cancellationToken);
    public Task<SnapshotDocument?> GetSnapshotAsync(string snapshotId, CancellationToken cancellationToken) => inner.GetSnapshotAsync(snapshotId, cancellationToken);
    public Task<int> DeleteSnapshotsAsync(IReadOnlyList<string> snapshotIds, CancellationToken cancellationToken) => inner.DeleteSnapshotsAsync(snapshotIds, cancellationToken);
    public Task MarkSnapshotAsync(string snapshotId, string? notes, bool? isProtected, CancellationToken cancellationToken) => inner.MarkSnapshotAsync(snapshotId, notes, isProtected, cancellationToken);
    public virtual Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken) => inner.GetStatusAsync(cancellationToken);
    public Task<MaintenanceResult> MaintainAsync(MaintenanceRequest request, CancellationToken cancellationToken) => inner.MaintainAsync(request, cancellationToken);
    public Task KeepAliveAsync(CancellationToken cancellationToken) => inner.KeepAliveAsync(cancellationToken);
    public virtual ValueTask DisposeAsync() => inner.DisposeAsync();
}
