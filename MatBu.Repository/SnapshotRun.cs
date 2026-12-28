using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace MatBu.Services.Repository;

/// <summary>One run of <see cref="SnapshotBuilder"/>: the entries. How a file is read is in SnapshotRun.Files.cs.</summary>
internal sealed partial class SnapshotRun : IAsyncDisposable
{
    private const int WarningsForLog = 100;
    private const int CheckpointPieces = 16;
    // If the repository lost that much, reading again costs less than keeping the list of it.
    private const int MissingBlocksLimit = 100_000;
    private const int UnreadFoldersLimit = 10_000;
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(500);

    private readonly ISnapshotSource _source;
    private readonly WatchedSession _session;
    private readonly MetadataCache _cache;
    private readonly SnapshotBuildRequest _request;
    private readonly SnapshotBuilderLimits _limits;
    private readonly IProgress<SnapshotProgress>? _progress;
    private readonly ILogger _logger;
    private readonly CancellationToken _cancellationToken;
    private readonly RepositoryReader _reader;
    private readonly ChunkPipeline _blocks;
    private readonly ManifestWriter _manifest;
    private readonly HardLinkTable _links;
    private readonly ArrayBufferWriter<byte> _lines = new(64 * 1024);
    private readonly Dictionary<string, CheckpointFile> _openFiles = [];
    private readonly HashSet<string> _keptFolders = [];
    private readonly List<string> _warnings = [], _unreadFolders = [];
    private readonly RenamedFiles _renamed = new();
    private KnownVersion? _parent, _interrupted;
    private BuildCheckpoint? _checkpoint;
    private ManifestEntry? _last;
    private long _started;
    private int _finishedParts;
    private bool _isScanned, _hasFound;
    private string? _firstError;
    private long _lastCheckpoint = Stopwatch.GetTimestamp(), _lastReport;
    private string? _current;
    private long _files, _folders, _bytes, _readBytes, _warningCount, _parentFiles, _goneFiles;

    public SnapshotRun(ISnapshotSource source, IRepositorySession session, MetadataCache cache, SnapshotBuildRequest request, SnapshotBuilderLimits limits, IProgress<SnapshotProgress>? progress, ILogger logger,
        CancellationToken cancellationToken)
    {
        _source = source;
        _session = new WatchedSession(session, limits.KeepAlive);
        _cache = cache;
        _request = request;
        _limits = limits;
        _progress = progress;
        _logger = logger;
        _cancellationToken = cancellationToken;
        _reader = new RepositoryReader(_session, cache);
        _blocks = new ChunkPipeline(_session, limits.MemoryBytes - _buffer.Length, limits.Senders, cancellationToken) { Moved = ReportMoved };
        _manifest = new ManifestWriter(StoreMetadataAsync);
        _links = new HardLinkTable(request.StateFolder, request.Seal);
    }

    private SnapshotDocument? Parent => _session.Info.Parent;
    /// <summary>Counts the versions of the group, so every part of the files has its turn. Another attempt of a run has the same number.</summary>
    private long RunNumber => (Parent?.RunNumber ?? 0) + 1;
    private long Now => FileTimes.From(_limits.Clock.GetUtcNow());

    // The next run reads the manifest of this one, and should not have to fetch it.
    private Task StoreMetadataAsync(StoredChunk chunk, CancellationToken cancellationToken)
    {
        _cache.Add(chunk);
        return _blocks.AddAsync(chunk).AsTask();
    }

    public async Task<SnapshotBuildResult> ExecuteAsync()
    {
        _started = Now;
        await OpenInterruptedAsync();
        await OpenParentAsync();

        await foreach (var item in _source.ScanAsync(_cancellationToken).WithCancellation(_cancellationToken))
        {
            _session.ThrowIfLost();
            await ProcessAsync(item);
            await SaveCheckpointIfDueAsync(null);
            Report(item.Entry.Path);
        }
        await PassParentAsync(null);

        var parentFiles = Math.Max(_parentFiles, Parent?.Stats.Files ?? 0);
        if (_files == 0 && parentFiles > 0)
            throw new SnapshotSourceException($"Die Quelle ist leer, aber die letzte Version enthielt {parentFiles} Dateien. Ist der Datenträger oder die Freigabe eingehängt? Es wurde keine neue Version angelegt.");
        // What the last version had is kept, so without this a renamed folder would be "saved" every night.
        if (!_hasFound && _source.Info.Selection.Count > 0)
            throw new SnapshotSourceException($"{SourceSelection.NothingFound(_source.Info.Selection).Message} {_firstError}".TrimEnd());

        await _manifest.FinishAsync(_cancellationToken);
        await _blocks.DrainAsync();
        _isScanned = true;
        var goneFiles = _goneFiles - _renamed.Count();
        var outcome = new CheckpointOutcome
        {
            Scan = new ScanWindow(_started, Now),
            SourceShrank = SnapshotBuilder.HasShrunk(goneFiles, _files, parentFiles),
            ParentFiles = parentFiles,
            GoneFiles = goneFiles,
            WarningCount = _warningCount,
            Warnings = _warnings
        };
        await SaveCheckpointAsync(null, outcome);
        Report("", isForced: true);
        var info = await _session.CommitAsync(CreateDocument(), _cancellationToken);
        Finish(info.Id, outcome.Scan);
        _logger.LogInformation("Version {Snapshot} of {Group}: {Files} files, {Bytes} bytes, {Read} read, {New} new, {Warnings} warnings", info.Id, _request.Group, _files, _bytes, info.Stats.ReadBytes, info.Stats.NewBytes, _warningCount);
        return new SnapshotBuildResult { Snapshot = info, Warnings = _warnings, WarningCount = _warningCount, SourceShrank = outcome.SourceShrank, ParentFiles = parentFiles, GoneFiles = goneFiles };
    }

    private SnapshotDocument CreateDocument() => new()
    {
        Group = _request.Group,
        RunId = _request.RunId,
        RunNumber = RunNumber,
        Parent = Parent?.Id ?? "",
        MatBuVersion = _request.MatBuVersion,
        Instance = _request.InstanceName,
        Source = _source.Info,
        Task = _request.Task,
        Stats = new SnapshotStats
        {
            Files = _files,
            Folders = _folders,
            Bytes = _bytes,
            ReadBytes = Earlier(checkpoint => checkpoint.ReadBytes) + _readBytes,
            NewBytes = Earlier(checkpoint => checkpoint.NewBytes) + _blocks.NewBytes,
            StoredBytes = Earlier(checkpoint => checkpoint.StoredBytes) + _blocks.StoredBytes,
            Warnings = _warningCount
        },
        UnreadFolders = _unreadFolders.Count == 0 ? null : _unreadFolders,
        Manifest = _manifest.Finished
    };

    // The version is there: what fails from here on must not turn it into a failed run.
    private void Finish(string snapshotId, ScanWindow scan)
    {
        try
        {
            new LastRun(snapshotId, scan).Save(_request.StateFolder);
            BuildCheckpoint.Delete(_request.StateFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogWarning(ex, "The state of the finished run in {Folder} could not be updated", _request.StateFolder); }
    }

    // ---- What is known already ----------------------------------------------------------------------------------------------------

    private async Task OpenParentAsync()
    {
        if (Parent is not { } parent) return;
        var isIntact = _session.Info.ParentIntact;
        if (isIntact) _blocks.Trust(parent.Manifest.Select(part => part.Id));
        // When the notes of that run are lost, everything that was changed on the day before it was finished is read again.
        var scan = LastRun.Load(_request.StateFolder) is { } run && run.SnapshotId == parent.Id
            ? run.Scan
            : new ScanWindow(FileTimes.From(parent.CreatedUtc.AddDays(-1)), FileTimes.From(parent.CreatedUtc));
        _parent = new KnownVersion(_reader, [new CheckpointPiece { RunNumber = parent.RunNumber, Scan = scan, Manifest = parent.Manifest }], isIntact ? null : new BlockCheck(_session, _reader), isChecked: false,
            _ => Warn("", "Ein Teil des Inhaltsverzeichnisses der letzten Version ist beschädigt; seine Dateien wurden neu gelesen."), _cancellationToken);
        await _parent.MoveNextAsync();
    }

    /// <summary>
    /// The work of an interrupted run, if it still fits. Every block of it is asked for before the source is looked at: that alone may take hours, and until
    /// it was asked for, cleanup does not know that a block is still needed.
    /// </summary>
    private async Task OpenInterruptedAsync()
    {
        if (BuildCheckpoint.Load(_request.StateFolder, _request.Seal) is not { } checkpoint) return;
        var started = checkpoint.Pieces.Select(piece => piece.Scan.From).DefaultIfEmpty(long.MinValue).Min();
        if (checkpoint.Group != _request.Group || checkpoint.RepositoryId != _session.Info.RepositoryId ||
            // A version that was made since has seen everything anew; what the older run found may be outdated.
            Parent is { } parent && checkpoint.ParentId != parent.Id && FileTimes.From(parent.CreatedUtc) >= started) return;

        var check = new BlockCheck(_session, _reader);
        try
        {
            foreach (var piece in checkpoint.Pieces)
            {
                await check.AddAsync(piece.Manifest.Select(part => part.Id), [], _cancellationToken);
                await foreach (var (index, part) in KnownVersion.ReadPartsAsync(_reader, piece.Manifest, 0, _ => { }, _cancellationToken))
                {
                    await check.AddPartAsync(part, _cancellationToken);
                    // Millions of blocks are asked for over a line; whoever watches the run must see that it moves.
                    var place = piece.Manifest[index];
                    Report(place.Folder.Length == 0 ? place.Name : place.Folder + "/" + place.Name);
                }
                await check.AddPartAsync(piece.Lines, _cancellationToken);
                if (check.MissingCount > MissingBlocksLimit) return;
            }
            foreach (var file in checkpoint.Files) await check.AddAsync(file.Rest.Select(chunk => chunk.Id), file.Lists, _cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            _logger.LogWarning(ex, "The state of an interrupted run of {Group} is not usable", _request.Group);
            return;
        }

        foreach (var file in checkpoint.Files)
            if (!file.Rest.Any(chunk => check.IsMissing(chunk.Id)) && !file.Lists.Any(check.IsMissing)) _openFiles.TryAdd(file.Path, file);
        _checkpoint = checkpoint;
        _interrupted = new KnownVersion(_reader, checkpoint.Pieces, check, isChecked: true, _ => { }, _cancellationToken);
        await _interrupted.MoveNextAsync();
        _logger.LogInformation("Run {Run} of {Group} continues an interrupted one ({Parts} finished parts, {Missing} blocks are missing)", _request.RunId, _request.Group, checkpoint.Pieces.Sum(piece => piece.Manifest.Count), check.MissingCount);
    }

    /// <summary>What the same run had counted before it was interrupted.</summary>
    private long Earlier(Func<BuildCheckpoint, long> value) => _checkpoint is { } checkpoint && checkpoint.RunId == _request.RunId ? value(checkpoint) : 0;

    // ---- Entries ------------------------------------------------------------------------------------------------------------------

    private async Task ProcessAsync(SourceEntry item)
    {
        var entry = item.Entry;
        if (item.Error is { } reason) _firstError ??= $"„{entry.Path}“: {reason}.";
        else if (entry.Type != EntryType.Folder) _hasFound = true;
        if (_last is not null && ManifestOrder.Compare(entry, _last) <= 0)
        {
            if (item.Error is null || entry.Type != EntryType.Folder) throw new InvalidOperationException($"The source is not in order: '{entry.Path}' after '{_last.Path}'.");
            // The folder itself was passed on long ago; that it cannot be listed turned out only now.
            await KeepFolderAsync(entry.Path, item.Error);
            return;
        }
        var previous = await PassParentAsync(entry);
        var interrupted = _interrupted is null ? null : await _interrupted.TakeAsync(entry);
        _last = entry;

        ManifestEntry? result;
        if (item.Error is { } error) result = await ProcessUnreadableAsync(entry, error, previous, interrupted);
        else if (entry.Type == EntryType.Folder) result = await ProcessFolderAsync(entry, previous?.Entry);
        else if (entry.Type == EntryType.File) result = await ProcessFileAsync(entry, previous, interrupted);
        else result = entry;
        if (result is null) return;
        if (previous is null && Parent is not null && result.Type is EntryType.File or EntryType.HardLink) _renamed.AddNew(result);
        await WriteAsync(result);
        if (result.Warning is { } warning) Warn(result.Path, warning);
    }

    /// <summary>
    /// Goes through the last version up to this place (null = to its end) and returns the entry that stands exactly there. What is skipped is gone from the source,
    /// unless it lies in a folder that could not be looked into.
    /// </summary>
    private async Task<KnownEntry?> PassParentAsync(ManifestEntry? place)
    {
        while (_parent?.Current is { } known)
        {
            var order = place is null ? -1 : ManifestOrder.Compare(known.Entry, place);
            if (order > 0) return null;
            await _parent.MoveNextAsync();
            var isFile = known.Entry.Type is EntryType.File or EntryType.HardLink;
            if (isFile) _parentFiles++;
            if (order == 0) return known;
            if (IsKept(known.Entry.Folder))
            {
                await WriteAsync(await RescueAsync(known));
                if (IsUnreadInParent(known.Entry.Path)) AddUnread(known.Entry.Path);
            }
            // What is no longer selected is not missing.
            else if (isFile && SourceSelection.Includes(known.Entry.Path, _source.Info.Selection)) MarkGone(known.Entry);
        }
        return null;
    }

    private void MarkGone(ManifestEntry entry)
    {
        _goneFiles++;
        _renamed.AddGone(entry);
    }

    private bool IsKept(string folder)
    {
        if (_keptFolders.Count == 0) return false;
        for (var length = folder.Length; length > 0; length = folder.LastIndexOf('/', length - 1))
            if (_keptFolders.Contains(folder[..length])) return true;
        return false;
    }

    /// <summary>An entry of the last version for this one, without a look at the source. Its blocks may be lost, and the file its link belongs to may have changed since.</summary>
    private async Task<ManifestEntry> RescueAsync(KnownEntry known)
    {
        var entry = known.Entry;
        if (entry.Type == EntryType.HardLink)
        {
            var target = entry.Link ?? "";
            // Both names are kept together: the link stays one.
            if (IsKept(ManifestOrder.Split(target).Folder)) return entry;
            var file = await FindInParentAsync(target);
            if (file is not { Type: EntryType.File }) return entry with { Type = EntryType.File, Link = null, Warning = EntryWarnings.WithoutContent("Die letzte Version ist beschädigt") };
            entry = file with { Folder = entry.Folder, Name = entry.Name };
            known = known with { Entry = entry, IsComplete = known.IsComplete && await IsThereAsync(entry) };
        }
        return known.IsComplete ? entry : entry with { Content = [], Lists = [], Warning = EntryWarnings.WithoutContent("Die letzte Version ist beschädigt") };
    }

    private async Task<ManifestEntry?> FindInParentAsync(string path)
    {
        try { return Parent is { } parent ? await _reader.FindAsync(parent.Manifest, path, _cancellationToken) : null; }
        // This part of the manifest is lost; that is said when the run gets there.
        catch (RepositoryDamagedException) { return null; }
    }

    private async Task<bool> IsThereAsync(ManifestEntry entry)
    {
        if (_session.Info.ParentIntact) return true;
        var check = new BlockCheck(_session, _reader);
        await check.AddAsync(entry.Content.Select(chunk => chunk.Id), entry.Lists, _cancellationToken);
        return check.IsComplete(entry);
    }

    private async Task KeepFolderAsync(string path, string error)
    {
        var isKnown = await FindInParentAsync(path) is { Type: EntryType.Folder } folder && !IsUnread(folder);
        _keptFolders.Add(path);
        if (!isKnown) AddUnread(path);
        Warn(path, isKnown ? EntryWarnings.Kept(error) : EntryWarnings.WithoutContent(error));
    }

    private bool IsUnreadInParent(string path) => Parent?.UnreadFolders?.Contains(path) == true;
    private bool IsUnread(ManifestEntry folderOfParent) => EntryWarnings.IsWithoutContent(folderOfParent) || IsUnreadInParent(folderOfParent.Path);

    private void AddUnread(string path)
    {
        if (_unreadFolders.Count < UnreadFoldersLimit) _unreadFolders.Add(path);
    }

    private async Task<ManifestEntry> ProcessUnreadableAsync(ManifestEntry entry, string error, KnownEntry? previous, KnownEntry? interrupted)
    {
        if (previous?.Entry is { Type: EntryType.Folder } folder)
        {
            _keptFolders.Add(folder.Path);
            return folder with { Warning = IsUnread(folder) ? EntryWarnings.WithoutContent(error) : EntryWarnings.Kept(error) };
        }
        // What the interrupted run could still read is newer than the last version.
        foreach (var known in new[] { interrupted, previous })
        {
            if (known is null || known.Entry.Type == EntryType.Folder) continue;
            var rescued = ReferenceEquals(known, interrupted) && known.Entry.Type != EntryType.File ? null : await RescueAsync(known);
            if (rescued is not null && !EntryWarnings.IsWithoutContent(rescued)) return rescued with { Warning = EntryWarnings.Kept(error) };
        }
        return entry with { Device = null, Content = [], Lists = [], Warning = EntryWarnings.WithoutContent(error) };
    }

    private async Task<ManifestEntry> ProcessFolderAsync(ManifestEntry entry, ManifestEntry? previous)
    {
        // A disk that is no longer mounted leaves an empty folder behind. The number of its device stays in the manifest, so the next run knows it as well.
        if (previous is not { Type: EntryType.Folder, Device: { } device } || entry.Device is not null || _source is not IFolderProbe probe || !await probe.IsEmptyAsync(entry, _cancellationToken)) return entry;
        _keptFolders.Add(entry.Path);
        return entry with { Device = device, Warning = EntryWarnings.Kept("Hier war ein Datenträger eingehängt, jetzt ist der Ordner leer (wenn das gewollt ist, bitte den leeren Ordner löschen)") };
    }

    private async Task<ManifestEntry?> ProcessFileAsync(ManifestEntry entry, KnownEntry? previous, KnownEntry? interrupted)
    {
        var isLinked = entry is { Device: not null, FileId: not 0 };
        var device = entry.Device ?? 0;
        entry = entry with { Device = null };
        if (isLinked && _links.Find(device, entry.FileId) is { } first) return entry with { Type = EntryType.HardLink, Link = first, Warning = null };

        var isDue = IsDueForReading(entry.Path);
        ManifestEntry? result;
        // What the interrupted run has read or checked in the same turn does not have to be read once more.
        if (IsUnchanged(interrupted, entry) && (!isDue || interrupted!.RunNumber == RunNumber)) result = TakeOver(interrupted!.Entry);
        else if (IsUnchanged(previous, entry) && !isDue) result = TakeOver(previous!.Entry);
        else result = await ReadFileAsync(entry, previous, interrupted);
        // Only a name that is really in this version can be the one the others refer to.
        if (isLinked && result is not null) _links.Add(device, entry.FileId, result.Path);
        return result;

        ManifestEntry TakeOver(ManifestEntry known) => entry with { Content = known.Content, Lists = known.Lists };
    }

    private static bool IsUnchanged(KnownEntry? known, ManifestEntry entry) =>
        known is { IsComplete: true, Entry: { Type: EntryType.File } old } && IsSameState(old, entry) && !EntryWarnings.IsWithoutContent(old) &&
        // A warning says that something was wrong with the content; the warning of this scan is one about details.
        (old.Warning is null || old.Warning == entry.Warning) && !known.Scan.Contains(entry);

    private static bool IsSameState(ManifestEntry left, ManifestEntry right) =>
        left.Size == right.Size && left.Modified == right.Modified && (left.Changed == right.Changed || left.Changed == 0 || right.Changed == 0) && (left.FileId == right.FileId || left.FileId == 0 || right.FileId == 0);

    private bool IsDueForReading(string path)
    {
        if (_request.FullReadRuns <= 0) return false;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(path), hash);
        return BinaryPrimitives.ReadUInt32BigEndian(hash) % _request.FullReadRuns == Math.Abs(RunNumber) % _request.FullReadRuns;
    }

    private async Task WriteAsync(ManifestEntry entry)
    {
        if (entry.Type is EntryType.File or EntryType.HardLink) _files++;
        if (entry.Type == EntryType.File) _bytes += entry.Size;
        if (entry.Type == EntryType.Folder) _folders++;
        await _manifest.AddAsync(entry, _cancellationToken);
        if (_manifest.Finished.Count == _finishedParts) ManifestCodec.Write(_lines, entry);
        else
        {
            _finishedParts = _manifest.Finished.Count;
            _lines.ResetWrittenCount();
        }
    }

    private void Warn(string path, string text)
    {
        _warningCount++;
        if (_warnings.Count < WarningsForLog) _warnings.Add(path.Length == 0 ? text : $"„{path}“: {text}");
    }

    // ---- How far the run is -------------------------------------------------------------------------------------------------------

    private async Task SaveCheckpointIfDueAsync(Func<CheckpointFile>? file)
    {
        if (Stopwatch.GetElapsedTime(_lastCheckpoint) >= _request.CheckpointInterval) await SaveCheckpointAsync(file?.Invoke(), null);
    }

    /// <summary>First everything has to be safe in the repository, then the file says so.</summary>
    private async Task SaveCheckpointAsync(CheckpointFile? file, CheckpointOutcome? outcome)
    {
        await _blocks.DrainAsync();
        await _session.FlushAsync(_cancellationToken);
        var scan = new ScanWindow(_started, Now);
        // The part of an interrupted run this one has not reached yet still counts: a second interruption must not throw it away.
        var ahead = _openFiles.Values.Where(open => file is null || open.Path != file.Path).Where(open => _last is null || IsAhead(open.Path));
        var checkpoint = new BuildCheckpoint
        {
            RepositoryId = _session.Info.RepositoryId,
            Group = _request.Group,
            RunId = _request.RunId,
            ParentId = Parent?.Id ?? "",
            ReadBytes = Earlier(earlier => earlier.ReadBytes) + _readBytes,
            NewBytes = Earlier(earlier => earlier.NewBytes) + _blocks.NewBytes,
            StoredBytes = Earlier(earlier => earlier.StoredBytes) + _blocks.StoredBytes,
            Pieces = [.. new[] { new CheckpointPiece { RunNumber = RunNumber, Scan = scan, Manifest = _manifest.Finished, Lines = _lines.WrittenSpan.ToArray() } }.Concat(_interrupted?.Remaining ?? []).Take(CheckpointPieces)],
            Files = [.. (file is null ? [] : new[] { file with { Scan = scan } }).Concat(ahead).Take(CheckpointPieces)],
            Outcome = outcome
        };
        try { checkpoint.Save(_request.StateFolder, _request.Seal); }
        // Without it an interruption costs more time, nothing else.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogWarning(ex, "The state of the run could not be written to {Folder}", _request.StateFolder); }
        _lastCheckpoint = Stopwatch.GetTimestamp();

        bool IsAhead(string path)
        {
            var (folder, name) = ManifestOrder.Split(path);
            return _last!.CompareTo(folder, name) < 0;
        }
    }

    private void ReportMoved()
    {
        if (_current is not null) Report(_current, isForced: true);
    }

    private void Report(string current, bool isForced = false)
    {
        _current = current;
        if (_progress is null || !isForced && _lastReport != 0 && Stopwatch.GetElapsedTime(_lastReport) < ReportInterval) return;
        _lastReport = Stopwatch.GetTimestamp();
        var done = _bytes + _readingBytes;
        var expected = _isScanned ? _bytes : Parent?.Stats.Bytes ?? _request.SourceBytes?.Invoke() ?? 0;
        _progress.Report(new SnapshotProgress(_files, done, expected == 0 ? 0 : Math.Max(expected, done), _readBytes, _blocks.SentBytes, _blocks.StoredBytes, current));
    }

    public async ValueTask DisposeAsync()
    {
        await _blocks.DisposeAsync();
        if (_parent is not null) await _parent.DisposeAsync();
        if (_interrupted is not null) await _interrupted.DisposeAsync();
        _links.Dispose();
        await _session.DisposeAsync();
    }
}
