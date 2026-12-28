namespace MatBu.Services.Repository;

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
/// Backs up one source into a session, wherever the repository behind it is. What makes the next run fast (what the files looked like, how far an interrupted run
/// came) lies in the data folder of the program that reads the source: a Primary, a Secondary or the desktop client. It holds names of files; for an encrypted repository
/// it is encrypted as well, because that may lie on the same computer.
/// </summary>
public sealed class SourceBackup(SnapshotBuilder builder, string dataPath, string instanceName, string version)
{
    private readonly string _stateFolder = Path.Combine(dataPath, "source-state");
    private readonly MetadataCaches _caches = new(Path.Combine(dataPath, "source-state", "metadata"));

    /// <param name="key">Encrypts what is kept: that of the repository when it lies on this computer, else <see cref="RepositoryKey.ForState"/>.</param>
    public async Task<SnapshotRunResult> RunAsync(Func<ISnapshotSource> open, string group, string runId, SnapshotTaskInfo task, IRepositorySession session,
        IProgress<SnapshotProgress>? progress, CancellationToken cancellationToken, RepositoryKey? key = null)
    {
        var seal = key is null ? null : new LocalSeal(key);
        // Not connected yet: when an earlier attempt has completed the version and only its answer was lost, the source is not needed any more (it may even be gone).
        await using var source = open();
        // The first version has none before it that tells how much there is, and it is the one that takes days over a slow line.
        await using var size = progress is not null && session.Info is { Parent: null, Completed: null } ? new SourceSize(open(), cancellationToken) : null;
        var result = await builder.RunAsync(source, session, _caches.For(seal), new SnapshotBuildRequest
        {
            Group = group,
            RunId = runId,
            Task = task,
            InstanceName = instanceName,
            MatBuVersion = version,
            StateFolder = Path.Combine(_stateFolder, FolderOf(group)),
            Seal = seal,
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
