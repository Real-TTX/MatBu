using MatBu.Models;

namespace MatBu.Services.Repository;

/// <summary>One backup of files as the computer with the source gets it (the Primary itself, or a Secondary as the payload of a command).</summary>
public sealed record SnapshotOrder
{
    public GatewaySourceRequest Source { get; init; } = new("", ObjectKind.LocalFolder, "", null, null);
    public string SourceName { get; init; } = "";
    public string Group { get; init; } = "";
    public string RunId { get; init; } = "";
    public SnapshotTaskInfo Task { get; init; } = new();
    /// <summary>The repository is elsewhere: the session the Primary has opened for this run.</summary>
    public string SessionId { get; init; } = "";
    /// <summary>The repository is at the same computer as the source: nothing but progress and result goes over the line.</summary>
    public RepositoryTarget? Target { get; init; }
    /// <summary>For what the computer with the source keeps, when an encrypted target has to do with it (<see cref="RepositoryAccess.StateKeyFor"/>); null = readable.</summary>
    public string? StateKey { get; init; }

    public override string ToString() => $"SnapshotOrder {RunId}";
}

/// <summary>
/// Runs a backup of files where the source is, against a repository that may be anywhere. It only adds: old versions are deleted by the Primary alone, because the
/// computer with the source may be the infected one.
/// </summary>
public sealed class SnapshotRunner(SnapshotSourceFactory sources, SnapshotBuilder builder, RepositoryHost host, string dataPath, string instanceName)
{
    private readonly SourceBackup _backup = new(builder, dataPath, instanceName, MatBuVersion.Current);

    /// <summary>The repository is here as well.</summary>
    public async Task<SnapshotRunResult> RunLocalAsync(SnapshotOrder order, IProgress<SnapshotProgress>? progress, CancellationToken cancellationToken)
    {
        var target = order.Target ?? throw new InvalidOperationException("Der Auftrag nennt kein Repository.");
        await using var session = await host.OpenSessionAsync(target, new SessionRequest { Purpose = SessionPurpose.Backup, Group = order.Group, RunId = order.RunId }, cancellationToken);
        return await RunAsync(order, session, progress, cancellationToken);
    }

    public Task<SnapshotRunResult> RunAsync(SnapshotOrder order, IRepositorySession session, IProgress<SnapshotProgress>? progress, CancellationToken cancellationToken) =>
        _backup.RunAsync(() => sources.Create(order.Source, order.SourceName), order.Group, order.RunId, order.Task, session, progress, cancellationToken,
            order.Target?.ReadKey() ?? (order.StateKey is { Length: > 0 } key ? RepositoryKey.Parse(key) : null));
}

/// <summary>Turns the source object of a job into something <see cref="SnapshotBuilder"/> can read.</summary>
public sealed class SnapshotSourceFactory(DockerVolumes volumes, SmbClientService smb)
{
    public ISnapshotSource Create(GatewaySourceRequest source, string name)
    {
        var selection = SourceSelection.Normalize(source.IncludedPaths ?? []);
        var info = new SnapshotSourceInfo { Kind = source.Kind.ToString(), Name = name, Location = source.Location, Selection = selection };
        return source.Kind switch
        {
            ObjectKind.LocalFolder => new LocalFolderSource(source.Location, selection, info),
            ObjectKind.Smb => new SmbFolderSource(smb, source.Location, string.IsNullOrWhiteSpace(source.SmbUsername) ? null : (source.SmbUsername, source.SmbPassword ?? ""), selection, info),
            ObjectKind.DockerVolume => new DockerVolumeSource(volumes, source.Location, selection, info),
            _ => throw new RepositoryException($"Quellen vom Typ {source.Kind} können nicht dateiweise dedupliziert gesichert werden.")
        };
    }
}
