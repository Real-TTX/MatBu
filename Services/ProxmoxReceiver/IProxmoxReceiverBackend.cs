using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>What a Proxmox host sees as a "datastore": a name, one access token and the repository behind it.</summary>
public sealed record ProxmoxDatastore
{
    public required string Name { get; init; }
    /// <summary>The complete id of the token, e.g. "matbu@pbs!pve1".</summary>
    public required string TokenId { get; init; }
    public string Comment { get; init; } = "";
}

/// <summary>What the receiver needs from MatBu: who may come in, and the repository behind a datastore.</summary>
public interface IProxmoxReceiverBackend
{
    /// <summary>The datastores this token may use; empty = unknown token or wrong secret.</summary>
    Task<IReadOnlyList<ProxmoxDatastore>> AuthenticateAsync(string tokenId, string secret, CancellationToken cancellationToken);

    /// <summary>
    /// Opens a session on the repository of the datastore. With <see cref="SessionRequest.Quick"/> it must answer at once, without touching the target, because a
    /// guest stands still during that time.
    /// </summary>
    Task<IRepositorySession> OpenSessionAsync(string datastore, SessionRequest request, CancellationToken cancellationToken);

    /// <summary>A backup came in (or failed), for the list of runs and for notifications.</summary>
    Task ReportAsync(string datastore, string guest, SnapshotInfo? snapshot, string? error, CancellationToken cancellationToken);

    /// <summary>
    /// The log of the backup job at the Proxmox host (up to about 1 MiB of text). It arrives after the version is complete, which is why it cannot be part of
    /// it: it belongs to the run <see cref="ReportAsync"/> has announced. Without an own implementation it is dropped.
    /// </summary>
    Task StoreLogAsync(string datastore, string snapshotId, string log, CancellationToken cancellationToken) => Task.CompletedTask;
}
