using System.Diagnostics;

namespace MatBu.Services.Repository;

/// <summary>What a target may tell and allow beyond <see cref="IRestoreTarget"/>.</summary>
public interface IRestoreTargetDetails
{
    /// <summary>So many small files may be written at the same time; each waits for the repository, not for the processor.</summary>
    int Parallelism { get; }
    /// <summary>Called with the place in a file up to which it was compared or written, so a long file shows progress.</summary>
    Action<ManifestEntry, long>? Advanced { get; set; }
    /// <summary>What could not be restored for many entries in the same way (owner, attributes): one text for all of them (German).</summary>
    IReadOnlyList<string> Notes { get; }
    /// <summary>The next entry, in the order of the version: files are written side by side, so what depends on the order is decided here.</summary>
    void Starting(ManifestEntry entry) { }
}

/// <summary>
/// Brings a version, or a part of it, back to a target. A damaged block only costs the file it belongs to; that file is not written, keeps what the target had
/// and is named in the report. Only a repository or a target that is gone altogether ends the run with an exception. May simply be repeated.
/// <para><see cref="IRestoreTarget.WriteLinkAsync"/> also gets pipes and devices: everything that is neither a folder nor has content.</para>
/// </summary>
public sealed class VersionRestorer(ILogger<VersionRestorer> logger)
{
    private const int ErrorsInReport = 100;
    /// <summary>A longer file is written alone, so the memory for blocks stays that of one file.</summary>
    private const long SmallFile = 4 * 1024 * 1024;
    /// <summary>So much of the content of small files may be on its way at once.</summary>
    private const long SmallFilesBytes = 16 * 1024 * 1024;
    private const int RememberedLinks = 100_000;
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// <paramref name="selection"/>: paths as they stand in the version, empty = everything. The folders above a selected path are restored as well (only
    /// themselves). While files are being compared the repository may hear nothing for a long time: <see cref="RestoreRunner"/> keeps the session alive.
    /// </summary>
    public async Task<RestoreReport> RunAsync(SnapshotDocument snapshot, RepositoryReader reader, IReadOnlyList<string> selection, IRestoreTarget target, IProgress<RestoreProgress>? progress, CancellationToken cancellationToken)
    {
        var run = new Run(snapshot, reader, [.. selection.Where(path => path.Length > 0).Distinct(StringComparer.Ordinal)], target, progress, cancellationToken);
        var report = await run.ExecuteAsync();
        logger.LogInformation("Restored {Files} files ({Unchanged} unchanged) of version {Snapshot}, {Errors} errors", report.Files, report.UnchangedFiles, snapshot.Id, report.ErrorCount);
        return report;
    }

    private sealed class Run(SnapshotDocument snapshot, RepositoryReader reader, IReadOnlyList<string> selection, IRestoreTarget target, IProgress<RestoreProgress>? progress, CancellationToken cancellationToken)
    {
        private readonly IRestoreTargetDetails? _details = target as IRestoreTargetDetails;
        private readonly Lock _gate = new();
        private readonly List<string> _errors = [];
        private readonly HashSet<Task> _running = [];
        private readonly HashSet<string> _unreadFolders = [.. snapshot.UnreadFolders ?? []];
        // Files a hard link must not be made to: what lies at the target under their name is not the content of this version.
        private readonly HashSet<string> _failed = new(StringComparer.Ordinal);
        // Where the first copy of a file lies whose own name is not restored: its other names become links to that copy.
        private readonly Dictionary<string, string> _copies = new(StringComparer.Ordinal);
        private readonly SmallFilesAhead _ahead = new(reader, SmallFile, cancellationToken);
        private Exception? _fatal;
        private long _files, _folders, _bytes, _unchanged, _written, _position, _errorCount, _totalBytes, _lastReport, _runningBytes;

        public async Task<RestoreReport> ExecuteAsync()
        {
            if (_details is not null) _details.Advanced = Advance;
            try
            {
                _totalBytes = snapshot.Stats.Bytes;
                if (selection.Count > 0)
                {
                    _totalBytes = 0;
                    await foreach (var entry in SelectAsync(isCounting: true)) _totalBytes += entry.Type == EntryType.File ? entry.Size : 0;
                }
                await foreach (var (entry, ahead, group) in _ahead.RunAsync(SelectAsync(isCounting: false)))
                {
                    await RestoreAsync(entry, ahead, group);
                    Report(entry.Path);
                }
                await WaitAsync();
                await target.FinishAsync(cancellationToken);
            }
            finally
            {
                // Nothing may still be writing when the caller goes on.
                await Task.WhenAll(Running());
                if (_details is not null) _details.Advanced = null;
            }
            Report("", isLast: true);
            return new RestoreReport
            {
                Files = _files,
                Folders = _folders,
                Bytes = _bytes,
                UnchangedFiles = _unchanged,
                ErrorCount = _errorCount,
                Errors = [.. _errors, .. (_details?.Notes ?? []).Select(note => "Hinweis: " + note)]
            };
        }

        // ---- What is restored -----------------------------------------------------------------------------------------------------

        /// <summary>
        /// In the order of the manifest over all selected paths together: a folder comes before what lies in it, and the first name of a file before the links to it.
        /// </summary>
        private async IAsyncEnumerable<ManifestEntry> SelectAsync(bool isCounting)
        {
            if (selection.Count == 0)
            {
                await foreach (var entry in RangeAsync("", isCounting)) yield return entry;
                yield break;
            }
            // Two steps for each path: its own entry, which stands with those of the folder above, and what lies below it, which stands further down.
            var chosen = selection.ToHashSet(StringComparer.Ordinal);
            var steps = new List<(string Folder, string Name, string Path, bool IsRange)>();
            var above = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in selection)
            {
                var isCovered = false;
                for (var end = path.IndexOf('/'); end >= 0; end = path.IndexOf('/', end + 1))
                {
                    if (chosen.Contains(path[..end])) isCovered = true;
                    else if (!isCovered) above.Add(path[..end]);
                }
                if (isCovered) continue;
                steps.Add((ManifestOrder.Split(path).Folder, ManifestOrder.Split(path).Name, path, false));
                steps.Add((path, "", path, true));
            }
            steps.AddRange(above.Select(path => (ManifestOrder.Split(path).Folder, ManifestOrder.Split(path).Name, path, false)));
            steps.Sort((left, right) => ManifestOrder.CompareFolders(left.Folder, right.Folder) is var order and not 0 ? order : string.CompareOrdinal(left.Name, right.Name));
            var folders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var step in steps)
            {
                if (step.IsRange)
                {
                    if (!folders.Contains(step.Path)) continue;
                    await foreach (var entry in RangeAsync(step.Path, isCounting)) yield return entry;
                    continue;
                }
                ManifestEntry? found = null;
                string? error = null;
                try { found = await reader.FindAsync(snapshot.Manifest, step.Path, cancellationToken); }
                catch (RepositoryDamagedException) { error = "Das Inhaltsverzeichnis der Version ist an dieser Stelle beschädigt"; }
                if (found is null)
                {
                    if (!isCounting && chosen.Contains(step.Path)) Fail(step.Path, error ?? "gibt es in dieser Version nicht");
                    continue;
                }
                if (found.Type == EntryType.Folder) folders.Add(step.Path);
                yield return found;
            }
        }

        /// <summary>Everything below a folder. A damaged part of the manifest costs the entries in it, not those behind it.</summary>
        private async IAsyncEnumerable<ManifestEntry> RangeAsync(string folder, bool isCounting)
        {
            var from = Math.Max(0, snapshot.Manifest.TakeWhile(part => ManifestOrder.CompareFolders(part.Folder, folder) < 0).Count() - 1);
            void Damaged(ManifestRef part)
            {
                if (!isCounting) Fail(part.Folder.Length == 0 ? part.Name : part.Folder + "/" + part.Name, "Ab hier ist ein Teil des Inhaltsverzeichnisses beschädigt; was darin steht, fehlt");
            }
            await foreach (var (_, part) in KnownVersion.ReadPartsAsync(reader, snapshot.Manifest, from, Damaged, cancellationToken))
                foreach (var entry in ManifestCodec.Read(part.Span))
                {
                    if (ManifestOrder.IsWithin(entry.Folder, folder)) yield return entry;
                    else if (ManifestOrder.CompareFolders(entry.Folder, folder) > 0) yield break;
                }
        }

        // ---- Entries --------------------------------------------------------------------------------------------------------------

        private async Task RestoreAsync(ManifestEntry entry, RepositoryReader ahead, SmallFilesAhead.Group? group)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfFatal();
            _details?.Starting(entry);
            switch (entry.Type)
            {
                case EntryType.Folder:
                    if (!await TryAsync(entry, () => target.WriteFolderAsync(entry, cancellationToken))) break;
                    _folders++;
                    if (EntryWarnings.IsWithoutContent(entry)) Fail(entry.Path, entry.Warning!);
                    else if (_unreadFolders.Contains(entry.Path)) Fail(entry.Path, EntryWarnings.WithoutContent("Der Ordner konnte nicht gelesen werden"));
                    break;
                case EntryType.File:
                    await StartAsync(entry, ahead, group);
                    break;
                case EntryType.HardLink:
                    // The file it belongs to may still be on its way.
                    await WaitAsync();
                    await RestoreHardLinkAsync(entry);
                    break;
                default:
                    await TryAsync(entry, () => target.WriteLinkAsync(entry, cancellationToken));
                    break;
            }
        }

        private async Task StartAsync(ManifestEntry entry, RepositoryReader ahead, SmallFilesAhead.Group? group)
        {
            var parallelism = _details?.Parallelism ?? 1;
            if (parallelism <= 1 || entry.Size > SmallFile)
            {
                await WaitAsync();
                try { await RestoreFileAsync(entry, ahead, group); }
                finally { _position = 0; }
                return;
            }
            Task[] running;
            while ((running = Running()).Length >= parallelism || running.Length > 0 && Interlocked.Read(ref _runningBytes) + entry.Size > SmallFilesBytes) await Task.WhenAny(running);
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _running.Add(completion.Task);
            Interlocked.Add(ref _runningBytes, entry.Size);
            _ = Task.Run(async () =>
            {
                try { await RestoreFileAsync(entry, ahead, group); }
                // Whatever ends the run ends it at the next entry.
                catch (Exception ex) { _fatal ??= ex; }
                finally
                {
                    Interlocked.Add(ref _runningBytes, -entry.Size);
                    lock (_gate) _running.Remove(completion.Task);
                    completion.SetResult();
                }
            }, CancellationToken.None);
        }

        private Task[] Running() { lock (_gate) return [.. _running]; }

        private async Task WaitAsync()
        {
            await Task.WhenAll(Running());
            ThrowIfFatal();
        }

        private void ThrowIfFatal()
        {
            if (_fatal is { } fatal) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(fatal);
        }

        private async Task<bool> RestoreFileAsync(ManifestEntry entry, RepositoryReader ahead, SmallFilesAhead.Group? group)
        {
            bool? isUnchanged = null;
            try
            {
                if (EntryWarnings.IsWithoutContent(entry))
                {
                    Fail(entry.Path, entry.Warning ?? "Der Inhalt fehlt in dieser Version", isFile: true);
                    return false;
                }
                if (!await TryAsync(entry, async () => isUnchanged = await target.WriteFileAsync(entry, ahead, cancellationToken))) return false;
            }
            finally { if (entry.Size > 0 || group is not null) _ahead.Finished(group, isUnchanged); }
            Interlocked.Increment(ref _files);
            Interlocked.Add(ref _bytes, entry.Size);
            if (isUnchanged == true) Interlocked.Increment(ref _unchanged);
            else Interlocked.Add(ref _written, entry.Size);
            return true;
        }

        /// <summary>A link within what is restored stays one; otherwise its first name becomes a file with the content, and the others links to that.</summary>
        private async Task RestoreHardLinkAsync(ManifestEntry entry)
        {
            var original = entry.Link ?? "";
            bool isFailed;
            lock (_gate) isFailed = _failed.Contains(original);
            var isRestored = selection.Count == 0 || selection.Any(path => original == path || original.StartsWith(path + "/", StringComparison.Ordinal));
            var existing = isRestored ? original : _copies.GetValueOrDefault(original);
            if (existing is not null && !isFailed)
            {
                try
                {
                    await target.WriteLinkAsync(entry with { Link = existing }, cancellationToken);
                    _files++;
                    return;
                }
                // Not every file system has hard links, and some limit how many: then a copy.
                catch (Exception ex) when (IsLocal(ex)) { }
            }
            ManifestEntry? file = null;
            if (!await TryAsync(entry, async () => file = await reader.FindAsync(snapshot.Manifest, original, cancellationToken))) return;
            if (file is not { Type: EntryType.File })
            {
                Fail(entry.Path, $"Harter Link auf „{original}“, das in dieser Version fehlt", isFile: true);
                return;
            }
            if (await RestoreFileAsync(file with { Folder = entry.Folder, Name = entry.Name }, reader, group: null) && !isRestored && _copies.Count < RememberedLinks) _copies.TryAdd(original, entry.Path);
        }

        private async Task<bool> TryAsync(ManifestEntry entry, Func<Task> action)
        {
            try
            {
                await action();
                return true;
            }
            catch (RepositoryDamagedException) { Fail(entry.Path, "Ein Block fehlt im Repository oder ist beschädigt", entry.Type == EntryType.File); }
            catch (Exception ex) when (IsLocal(ex)) { Fail(entry.Path, FileErrors.Explain(ex), entry.Type == EntryType.File); }
            return false;
        }

        private static bool IsLocal(Exception exception) => exception is (IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException) and not (RepositoryException or RestoreTargetException);

        private void Fail(string path, string text, bool isFile = false)
        {
            lock (_gate)
            {
                _errorCount++;
                if (_errors.Count < ErrorsInReport) _errors.Add($"„{path}“: {text}");
                if (isFile) _failed.Add(path);
            }
        }

        // Only a long file is written alone, so there is one position at a time.
        private void Advance(ManifestEntry entry, long position)
        {
            if (entry.Size <= SmallFile) return;
            _position = position;
            Report(entry.Path);
        }

        private void Report(string current, bool isLast = false)
        {
            if (progress is null || !isLast && _lastReport != 0 && Stopwatch.GetElapsedTime(_lastReport) < ReportInterval) return;
            _lastReport = Stopwatch.GetTimestamp();
            var done = Interlocked.Read(ref _bytes) + _position;
            progress.Report(new RestoreProgress(Interlocked.Read(ref _files), done, _totalBytes, Interlocked.Read(ref _written), current));
        }
    }
}
