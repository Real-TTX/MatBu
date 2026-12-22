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
}

public sealed record SnapshotRunResult
{
    public SnapshotInfo Snapshot { get; init; } = new();
    public string RepositoryId { get; init; } = "";
    public bool WasCompletedBefore { get; init; }
    public bool SourceShrank { get; init; }
    public long ParentFiles { get; init; }
    /// <summary>0 with <see cref="SourceShrank"/>: a Secondary that does not count them yet.</summary>
    public long GoneFiles { get; init; }
    public long WarningCount { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Runs a backup of files where the source is, against a repository that may be anywhere. It only adds: old versions are deleted by the Primary alone, because the
/// computer with the source may be the infected one.
/// </summary>
public sealed class SnapshotRunner(SnapshotSourceFactory sources, SnapshotBuilder builder, RepositoryHost host, string dataPath, string instanceName)
{
    private readonly string _stateFolder = Path.Combine(dataPath, "source-state");
    private readonly MetadataCache _cache = new(Path.Combine(dataPath, "source-state", "metadata"));

    /// <summary>The repository is here as well.</summary>
    public async Task<SnapshotRunResult> RunLocalAsync(SnapshotOrder order, IProgress<SnapshotProgress>? progress, CancellationToken cancellationToken)
    {
        var target = order.Target ?? throw new InvalidOperationException("Der Auftrag nennt kein Repository.");
        await using var session = await host.OpenSessionAsync(target, new SessionRequest { Purpose = SessionPurpose.Backup, Group = order.Group, RunId = order.RunId }, cancellationToken);
        return await RunAsync(order, session, progress, cancellationToken);
    }

    public async Task<SnapshotRunResult> RunAsync(SnapshotOrder order, IRepositorySession session, IProgress<SnapshotProgress>? progress, CancellationToken cancellationToken)
    {
        // Not connected yet: when an earlier attempt has completed the version and only its answer was lost, the source is not needed any more (it may even be gone).
        await using var source = sources.Create(order.Source, order.SourceName);
        // The first version has none before it that tells how much there is, and it is the one that takes days over a slow line.
        await using var size = progress is not null && session.Info is { Parent: null, Completed: null } ? new SourceSize(sources.Create(order.Source, order.SourceName), cancellationToken) : null;
        var result = await builder.RunAsync(source, session, _cache, new SnapshotBuildRequest
        {
            Group = order.Group,
            RunId = order.RunId,
            Task = order.Task,
            InstanceName = instanceName,
            MatBuVersion = MatBuVersion.Current,
            StateFolder = Path.Combine(_stateFolder, FolderOf(order.Group)),
            SourceBytes = size is null ? null : () => size.Bytes
        }, progress, cancellationToken);
        return new SnapshotRunResult
        {
            Snapshot = result.Snapshot,
            RepositoryId = session.Info.RepositoryId,
            WasCompletedBefore = result.WasCompletedBefore,
            SourceShrank = result.SourceShrank,
            ParentFiles = result.ParentFiles,
            GoneFiles = result.GoneFiles,
            WarningCount = result.WarningCount,
            Warnings = result.Warnings
        };
    }

    private static string FolderOf(string group) => string.Concat(group.Select(character => char.IsAsciiLetterOrDigit(character) ? character : '-'));
}

/// <summary>Adds up a source beside the run that reads it. Whatever is wrong with the source, the run finds and reports it.</summary>
internal sealed class SourceSize : IAsyncDisposable
{
    private readonly ISnapshotSource _source;
    private readonly CancellationTokenSource _stop;
    private readonly Task _work;
    private long _bytes;

    public SourceSize(ISnapshotSource source, CancellationToken cancellationToken)
    {
        _source = source;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _work = Task.Run(CountAsync, CancellationToken.None);
    }

    /// <summary>0 until everything was counted: part of it would be no measure.</summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    private async Task CountAsync()
    {
        try
        {
            long bytes = 0;
            await foreach (var item in _source.ScanAsync(_stop.Token))
                if (item.Entry.Type == EntryType.File) bytes += item.Entry.Size;
            Interlocked.Exchange(ref _bytes, bytes);
        }
        catch (Exception) { /* then the progress has no end to count to */ }
    }

    /// <summary>A source that hangs in the kernel cannot be stopped; the run that is through does not wait for it.</summary>
    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Task.WhenAny(CloseAsync(), Task.Delay(TimeSpan.FromSeconds(10)));
    }

    private async Task CloseAsync()
    {
        await _work;
        try { await _source.DisposeAsync(); }
        catch (Exception ex) when (ex is IOException or HttpRequestException) { }
        _stop.Dispose();
    }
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
