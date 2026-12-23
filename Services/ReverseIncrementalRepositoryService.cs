using System.Buffers;
using System.Formats.Tar;
using System.Security.Cryptography;
using MatBu.Data;
using MatBu.Models;

namespace MatBu.Services;

public sealed class ReverseIncrementalRepositoryService(
    IHostEnvironment environment,
    IncrementalSourceService sources,
    SmbClientService smbClient,
    PersistentStore store,
    ILogger<ReverseIncrementalRepositoryService> logger)
{
    private readonly string _dataPath = Environment.GetEnvironmentVariable("MATBU_DATA_PATH") ?? Path.Combine(environment.ContentRootPath, "data");

    public string BuildRepositoryKey(BackupTask task, BackupObject target, MatBuInstance instance) =>
        $"{task.Token}|{instance.Id}|{target.Id}|{target.Kind}|{target.Location.TrimEnd('\\', '/')}";

    public string RepositoryRelativeBase(BackupTask task) => $"MatBu/task-{task.Id}-{task.Token[..Math.Min(8, task.Token.Length)]}";

    public Task<IncrementalBackupManifest?> LoadPreviousManifestAsync(string taskToken, CancellationToken cancellationToken) =>
        LoadLatestAsync(new BackupTask { Token = taskToken }, null, null, cancellationToken);

    public Task<IncrementalBackupManifest?> LoadPreviousManifestAsync(BackupTask task, BackupObject target, MatBuInstance targetInstance, CancellationToken cancellationToken) =>
        LoadLatestAsync(task, targetInstance.Role == InstanceRole.Primary ? target : null, store.GetSmbCredential(target.Id), cancellationToken);

    /// <summary>The last complete version, or null when there is none.</summary>
    /// <param name="target">When this instance can read it: every version has a copy of its catalogue there, for the case that the own one is unreadable.</param>
    private async Task<IncrementalBackupManifest?> LoadLatestAsync(BackupTask task, BackupObject? target, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var path = CatalogLatestPath(task.Token);
        if (!File.Exists(path)) return null;
        if (await IncrementalManifestJson.TryReadAsync(path, logger, cancellationToken) is { } latest) return latest;

        // Never an older one: the files at the target would look as if somebody else had changed them.
        var snapshots = new DirectoryInfo(Path.GetDirectoryName(CatalogSnapshotPath(task.Token, "any"))!);
        var newest = snapshots.Exists ? snapshots.EnumerateFiles("*.json").MaxBy(file => file.LastWriteTimeUtc) : null;
        var found = newest is null ? null : await FindSnapshotManifestAsync(task, Path.GetFileNameWithoutExtension(newest.Name), target, credential, cancellationToken);
        if (found is null)
        {
            logger.LogError("The catalogue of task {TaskToken} is unreadable and has no copy; everything is transferred again", task.Token);
            return null;
        }
        await IncrementalManifestJson.WriteAsync(newest!.FullName, found, cancellationToken);
        await IncrementalManifestJson.WriteAsync(path, found, cancellationToken);
        return found;
    }

    /// <summary>The version a Differential compares with, or null when there is none.</summary>
    public async Task<IncrementalBackupManifest?> LoadBaselineManifestAsync(BackupTask task, BackupObject target, MatBuInstance targetInstance, CancellationToken cancellationToken)
    {
        var path = CatalogBaselinePath(task.Token);
        if (!File.Exists(path)) return null;
        if (await IncrementalManifestJson.TryReadAsync(path, logger, cancellationToken) is { } baseline) return baseline;

        var token = (await LoadPreviousManifestAsync(task, target, targetInstance, cancellationToken))?.BaselineSnapshotToken;
        var found = string.IsNullOrWhiteSpace(token)
            ? null
            : await FindSnapshotManifestAsync(task, token, targetInstance.Role == InstanceRole.Primary ? target : null, store.GetSmbCredential(target.Id), cancellationToken);
        if (found is not null) await IncrementalManifestJson.WriteAsync(path, found, cancellationToken);
        // The next version becomes the one to compare with.
        else DurableFile.SetAside(path);
        return found;
    }

    /// <summary>The catalogue of a version from here or, when it is missing or unreadable here, its copy at the target; null when neither can be read.</summary>
    private async Task<IncrementalBackupManifest?> FindSnapshotManifestAsync(BackupTask task, string snapshotToken, BackupObject? target, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        if (await IncrementalManifestJson.TryReadAsync(CatalogSnapshotPath(task.Token, snapshotToken), logger, cancellationToken) is { } own) return own;
        if (target is null) return null;
        var copy = $"{RepositoryRelativeBase(task)}/.matbu/manifests/{SafeToken(snapshotToken)}.json";
        if (target.Kind != ObjectKind.Smb) return await IncrementalManifestJson.TryReadAsync(Path.Combine(target.Location, copy.Replace('/', Path.DirectorySeparatorChar)), logger, cancellationToken);
        if (!await smbClient.RelativeFileExistsAsync(target.Location, copy, credential, cancellationToken)) return null;
        var local = Path.Combine(_dataPath, "transfer-cache", $"catalogue-{Guid.NewGuid():N}.json");
        try
        {
            await smbClient.DownloadRelativeFileAsync(target.Location, copy, local, credential, cancellationToken);
            return await IncrementalManifestJson.TryReadAsync(local, logger, cancellationToken);
        }
        finally { TryDelete(local); }
    }

    public async Task<string> CreateSnapshotArchiveAsync(
        BackupTask task,
        BackupObject target,
        string snapshotToken,
        (string Username, string Password)? credential,
        string outputPath,
        CancellationToken cancellationToken)
    {
        var selected = await FindSnapshotManifestAsync(task, snapshotToken, target, credential, cancellationToken)
            ?? throw new InvalidDataException($"Der Katalog der Version '{snapshotToken}' ist nicht lesbar und hat auch am Ziel keine Kopie.");
        var latest = await LoadLatestAsync(task, target, credential, cancellationToken)
            ?? throw new InvalidDataException("Das Latest-Manifest des Reverse-Incremental-Repositories fehlt.");
        if (!selected.RepositoryKey.Equals(latest.RepositoryKey, StringComparison.Ordinal))
            throw new InvalidDataException("Snapshot und aktuelles Repository gehören nicht zum selben Ziel.");

        var workingRoot = Path.Combine(_dataPath, "transfer-cache", "restore-incremental", Guid.NewGuid().ToString("N"));
        var treeRoot = Path.Combine(workingRoot, "tree");
        Directory.CreateDirectory(treeRoot);
        try
        {
            if (target.Kind == ObjectKind.LocalFolder)
                await MaterializeLocalSnapshotAsync(task, target, selected, latest, treeRoot, cancellationToken);
            else if (target.Kind == ObjectKind.Smb)
                await MaterializeSmbSnapshotAsync(task, target, selected, latest, treeRoot, workingRoot, credential, cancellationToken);
            else
                throw new InvalidOperationException($"Reverse-Incremental-Restore aus '{target.Kind}' wird noch nicht unterstützt.");

            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            var partial = outputPath + ".partial";
            TryDelete(partial);
            await Task.Run(() => TarFile.CreateFromDirectory(treeRoot, partial, includeBaseDirectory: false), cancellationToken);
            DurableFile.Flush(partial);
            DurableFile.Rename(partial, outputPath);
            return outputPath;
        }
        finally
        {
            TryDeleteDirectory(workingRoot);
        }
    }

    public async Task<IncrementalApplyResult> ApplyAsync(
        BackupTask task,
        BackupObject target,
        TransferJob job,
        IncrementalBackupManifest manifest,
        IncrementalBackupManifest? previous,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken)
    {
        var result = await ApplyWithoutPrimaryCatalogAsync(task, target, job, manifest, previous, credential, cancellationToken);
        RecordSnapshot(task, job, manifest, result);
        return result;
    }

    public async Task<IncrementalApplyResult> ApplyWithoutPrimaryCatalogAsync(
        BackupTask task,
        BackupObject target,
        TransferJob job,
        IncrementalBackupManifest manifest,
        IncrementalBackupManifest? previous,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken)
    {
        await sources.VerifyChangedChunksAsync(manifest, job.TransferId, cancellationToken);
        previous ??= await LoadLatestAsync(task, target, credential, cancellationToken);
        var result = target.Kind switch
        {
            ObjectKind.LocalFolder => await ApplyLocalAsync(task, target, job, manifest, previous, cancellationToken),
            ObjectKind.Smb => await ApplySmbAsync(task, target, job, manifest, previous, credential, cancellationToken),
            _ => throw new InvalidOperationException($"Reverse Incremental unterstützt das Ziel '{target.Kind}' noch nicht.")
        };
        await SaveCatalogAsync(task.Token, manifest, cancellationToken);
        // Only now: until the catalogue knows this version, the journals are all that says which files in "current" are from MatBu.
        await RemoveStagingAsync(task, target, job, credential);
        return result;
    }

    public async Task SaveCatalogAndRecordAsync(
        BackupTask task,
        TransferJob job,
        IncrementalBackupManifest manifest,
        IncrementalApplyResult result,
        CancellationToken cancellationToken)
    {
        await SaveCatalogAsync(task.Token, manifest, cancellationToken);
        RecordSnapshot(task, job, manifest, result);
    }

    private async Task<IncrementalApplyResult> ApplyLocalAsync(
        BackupTask task,
        BackupObject target,
        TransferJob job,
        IncrementalBackupManifest manifest,
        IncrementalBackupManifest? previous,
        CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(target.Location);
        Directory.CreateDirectory(root);
        var repositoryBase = EnsureWithin(root, Path.Combine(root, RepositoryRelativeBase(task).Replace('/', Path.DirectorySeparatorChar)));
        var currentRoot = Path.Combine(repositoryBase, "current");
        var metadataRoot = Path.Combine(repositoryBase, ".matbu");
        var chunkRoot = Path.Combine(metadataRoot, "chunks");
        var stagingRoot = Path.Combine(metadataRoot, "staging", job.TransferId);
        var manifestPath = Path.Combine(metadataRoot, "manifests", manifest.SnapshotToken + ".json");
        DurableFile.CreateFolder(currentRoot);
        DurableFile.CreateFolder(chunkRoot);
        DurableFile.CreateFolder(stagingRoot);
        var changedFolders = new HashSet<string>(StringComparer.Ordinal);
        var interrupted = await InterruptedRuns.ReadAsync(Path.Combine(metadataRoot, "staging"), logger, cancellationToken);
        await IncrementalManifestJson.WriteAsync(Path.Combine(stagingRoot, InterruptedRuns.JournalName(manifest)), manifest, cancellationToken);

        var oldFiles = ValidPrevious(previous, manifest)
            ? previous!.Files.ToDictionary(file => file.RelativePath, StringComparer.Ordinal)
            : new Dictionary<string, IncrementalFileManifest>(StringComparer.Ordinal);

        foreach (var file in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var destination = EnsureWithin(currentRoot, Path.Combine(currentRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            oldFiles.TryGetValue(file.RelativePath, out var oldFile);
            await using var oldInput = File.Exists(destination)
                ? new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess)
                : null;
            var presentHash = oldInput is null ? null : await HashStreamAsync(oldInput, cancellationToken);
            if (file.ContentHash.Equals(presentHash, StringComparison.OrdinalIgnoreCase)) continue;
            EnsureFromMatBu("", file.RelativePath, presentHash, oldFile, interrupted);
            if (oldFile is not null) await PreserveChangedOldChunksLocalAsync(oldInput, oldFile, file, chunkRoot, cancellationToken);

            var staged = EnsureWithin(stagingRoot, Path.Combine(stagingRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar) + ".partial"));
            Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
            await BuildFileAsync(staged, file, oldInput, hash => Task.FromResult<string?>(Path.Combine(chunkRoot, hash[..2], hash + ".chunk")), job.TransferId, cancellationToken);
            DurableFile.CreateFolder(Path.GetDirectoryName(destination)!);
            // Windows does not replace a file that is open.
            if (oldInput is not null) await oldInput.DisposeAsync();
            File.Move(staged, destination, overwrite: true);
            changedFolders.Add(Path.GetDirectoryName(destination)!);
            File.SetLastWriteTimeUtc(destination, file.LastWriteDate.UtcDateTime);
        }

        var newPaths = manifest.Files.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal);
        foreach (var oldFile in oldFiles.Values.Where(file => !newPaths.Contains(file.RelativePath)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = EnsureWithin(currentRoot, Path.Combine(currentRoot, oldFile.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(path)) continue;
            await using var oldInput = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
            var oldHash = await HashStreamAsync(oldInput, cancellationToken);
            if (!oldHash.Equals(oldFile.ContentHash, StringComparison.OrdinalIgnoreCase) && !interrupted.Published(oldFile.RelativePath, oldHash))
                throw new InvalidDataException($"Die zu löschende Current-Datei '{oldFile.RelativePath}' wurde außerhalb von MatBu verändert.");
            await PreserveAllOldChunksLocalAsync(oldInput, oldFile, chunkRoot, cancellationToken);
            await oldInput.DisposeAsync();
            File.Delete(path);
            changedFolders.Add(Path.GetDirectoryName(path)!);
        }

        // Only an interrupted run knew them: neither the last complete version nor this one has these files.
        foreach (var relativePath in interrupted.Paths.Where(path => !newPaths.Contains(path) && !oldFiles.ContainsKey(path)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = EnsureWithin(currentRoot, Path.Combine(currentRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!File.Exists(path) || !interrupted.Published(relativePath, await HashFileAsync(path, cancellationToken))) continue;
            File.Delete(path);
            changedFolders.Add(Path.GetDirectoryName(path)!);
        }

        // The catalogue must not know more than the disk has; after it the journals go.
        foreach (var folder in changedFolders) DurableFile.FlushFolder(folder);
        await IncrementalManifestJson.WriteAsync(manifestPath, manifest, cancellationToken);
        logger.LogInformation("Reverse incremental snapshot {SnapshotToken} published to {Destination}", manifest.SnapshotToken, currentRoot);
        return new IncrementalApplyResult(currentRoot, manifest.TotalBytes, manifest.StoredBytes, manifest.ReusedBytes, manifest.Files.Count, manifestPath);
    }

    private async Task MaterializeLocalSnapshotAsync(
        BackupTask task,
        BackupObject target,
        IncrementalBackupManifest selected,
        IncrementalBackupManifest latest,
        string treeRoot,
        CancellationToken cancellationToken)
    {
        var targetRoot = Path.GetFullPath(target.Location);
        var repositoryBase = EnsureWithin(targetRoot, Path.Combine(targetRoot, RepositoryRelativeBase(task).Replace('/', Path.DirectorySeparatorChar)));
        var currentRoot = Path.Combine(repositoryBase, "current");
        var chunkRoot = Path.Combine(repositoryBase, ".matbu", "chunks");
        var latestFiles = latest.Files.ToDictionary(file => file.RelativePath, StringComparer.Ordinal);
        foreach (var file in selected.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            latestFiles.TryGetValue(file.RelativePath, out var latestFile);
            var currentPath = EnsureWithin(currentRoot, Path.Combine(currentRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            var destination = EnsureWithin(treeRoot, Path.Combine(treeRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await using var current = File.Exists(currentPath)
                ? new FileStream(currentPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess)
                : null;
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            foreach (var chunk in file.Chunks.OrderBy(item => item.Sequence))
            {
                var stored = Path.Combine(chunkRoot, chunk.Hash[..2], chunk.Hash + ".chunk");
                if (File.Exists(stored))
                {
                    await using var input = new FileStream(stored, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await CopyExactAndVerifyAsync(input, output, chunk.Length, chunk.Hash, cancellationToken);
                    continue;
                }
                var currentChunk = latestFile?.Chunks.FirstOrDefault(item => item.Sequence == chunk.Sequence && item.Hash.Equals(chunk.Hash, StringComparison.OrdinalIgnoreCase));
                if (current is null || currentChunk is null)
                    throw new InvalidDataException($"Snapshot-Chunk {chunk.Hash} für '{file.RelativePath}' ist weder als Reverse-Delta noch in Plain Current verfügbar.");
                current.Position = currentChunk.Offset;
                await CopyExactAndVerifyAsync(current, output, chunk.Length, chunk.Hash, cancellationToken);
            }
            File.SetLastWriteTimeUtc(destination, file.LastWriteDate.UtcDateTime);
        }
    }

    private async Task MaterializeSmbSnapshotAsync(
        BackupTask task,
        BackupObject target,
        IncrementalBackupManifest selected,
        IncrementalBackupManifest latest,
        string treeRoot,
        string workingRoot,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken)
    {
        var relativeBase = RepositoryRelativeBase(task);
        var currentBase = $"{relativeBase}/current";
        var metadataBase = $"{relativeBase}/.matbu";
        var latestFiles = latest.Files.ToDictionary(file => file.RelativePath, StringComparer.Ordinal);
        foreach (var file in selected.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            latestFiles.TryGetValue(file.RelativePath, out var latestFile);
            var chunkAvailability = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var hash in file.Chunks.Select(chunk => chunk.Hash).Distinct(StringComparer.OrdinalIgnoreCase))
                chunkAvailability[hash] = await smbClient.RelativeFileExistsAsync(target.Location, $"{metadataBase}/chunks/{hash[..2]}/{hash}.chunk", credential, cancellationToken);

            FileStream? current = null;
            var needsCurrent = file.Chunks.Any(chunk => !chunkAvailability[chunk.Hash]);
            if (needsCurrent)
            {
                if (latestFile is null) throw new InvalidDataException($"Plain-Current-Manifest für '{file.RelativePath}' fehlt.");
                var localCurrent = Path.Combine(workingRoot, "current", file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(localCurrent)!);
                await smbClient.DownloadRelativeFileAsync(target.Location, $"{currentBase}/{file.RelativePath}", localCurrent, credential, cancellationToken);
                current = new FileStream(localCurrent, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
            }
            try
            {
                var destination = EnsureWithin(treeRoot, Path.Combine(treeRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar)));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                foreach (var chunk in file.Chunks.OrderBy(item => item.Sequence))
                {
                    if (chunkAvailability[chunk.Hash])
                    {
                        var localChunk = Path.Combine(workingRoot, "chunks", chunk.Hash + ".chunk");
                        if (!File.Exists(localChunk))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(localChunk)!);
                            await smbClient.DownloadRelativeFileAsync(target.Location, $"{metadataBase}/chunks/{chunk.Hash[..2]}/{chunk.Hash}.chunk", localChunk, credential, cancellationToken);
                        }
                        await using var input = new FileStream(localChunk, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                        await CopyExactAndVerifyAsync(input, output, chunk.Length, chunk.Hash, cancellationToken);
                        continue;
                    }
                    var currentChunk = latestFile?.Chunks.FirstOrDefault(item => item.Sequence == chunk.Sequence && item.Hash.Equals(chunk.Hash, StringComparison.OrdinalIgnoreCase));
                    if (current is null || currentChunk is null)
                        throw new InvalidDataException($"Snapshot-Chunk {chunk.Hash} für '{file.RelativePath}' ist auf dem SMB-Ziel nicht verfügbar.");
                    current.Position = currentChunk.Offset;
                    await CopyExactAndVerifyAsync(current, output, chunk.Length, chunk.Hash, cancellationToken);
                }
                File.SetLastWriteTimeUtc(destination, file.LastWriteDate.UtcDateTime);
            }
            finally
            {
                if (current is not null) await current.DisposeAsync();
            }
        }
    }

    private async Task<IncrementalApplyResult> ApplySmbAsync(
        BackupTask task,
        BackupObject target,
        TransferJob job,
        IncrementalBackupManifest manifest,
        IncrementalBackupManifest? previous,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken)
    {
        var relativeBase = RepositoryRelativeBase(task);
        var currentBase = $"{relativeBase}/current";
        var metadataBase = $"{relativeBase}/.matbu";
        var stagingRoot = Path.Combine(_dataPath, "transfer-cache", "incremental-target", job.TransferId);
        Directory.CreateDirectory(stagingRoot);
        await smbClient.EnsureDirectoryAsync(target.Location, currentBase, credential, cancellationToken);
        await smbClient.EnsureDirectoryAsync(target.Location, $"{metadataBase}/chunks", credential, cancellationToken);
        await smbClient.EnsureDirectoryAsync(target.Location, $"{metadataBase}/manifests", credential, cancellationToken);

        var interrupted = await ReadInterruptedRunsSmbAsync(target.Location, $"{metadataBase}/staging", Path.Combine(stagingRoot, "interrupted"), credential, cancellationToken);
        var journal = Path.Combine(stagingRoot, InterruptedRuns.JournalName(manifest));
        await IncrementalManifestJson.WriteAsync(journal, manifest, cancellationToken);
        await smbClient.UploadRelativeFileAsync(target.Location, journal, $"{metadataBase}/staging/{job.TransferId}/{InterruptedRuns.JournalName(manifest)}", credential, cancellationToken);

        var oldFiles = ValidPrevious(previous, manifest)
            ? previous!.Files.ToDictionary(file => file.RelativePath, StringComparer.Ordinal)
            : new Dictionary<string, IncrementalFileManifest>(StringComparer.Ordinal);
        var newPaths = manifest.Files.Select(file => file.RelativePath).ToHashSet(StringComparer.Ordinal);

        foreach (var file in manifest.Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            oldFiles.TryGetValue(file.RelativePath, out var oldFile);
            var remoteCurrent = $"{currentBase}/{file.RelativePath}";
            var oldLocal = Path.Combine(stagingRoot, "old", file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var staged = Path.Combine(stagingRoot, "new", file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            var storedChunks = Path.Combine(stagingRoot, "stored-chunks");
            FileStream? oldInput = null;
            try
            {
                // Unchanged, or already published by an interrupted run: checked on the share, without a copy in the cache.
                if ((oldFile is null || oldFile.ContentHash.Equals(file.ContentHash, StringComparison.OrdinalIgnoreCase)) &&
                    await smbClient.RelativeFileMatchesAsync(target.Location, remoteCurrent, file.Length, file.ContentHash, credential, cancellationToken)) continue;
                var isKnown = oldFile is not null || interrupted.EntriesOf(file.RelativePath).Any();
                if (isKnown && MayHavePrevious(file.RelativePath) ? await smbClient.ReplacedFileExistsAsync(target.Location, remoteCurrent, credential, cancellationToken)
                    : await smbClient.RelativeFileExistsAsync(target.Location, remoteCurrent, credential, cancellationToken))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(oldLocal)!);
                    await smbClient.DownloadRelativeFileAsync(target.Location, remoteCurrent, oldLocal, credential, cancellationToken);
                    oldInput = new FileStream(oldLocal, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
                }
                var presentHash = oldInput is null ? null : await HashStreamAsync(oldInput, cancellationToken);
                if (file.ContentHash.Equals(presentHash, StringComparison.OrdinalIgnoreCase)) continue;
                EnsureFromMatBu("SMB-", file.RelativePath, presentHash, oldFile, interrupted);
                if (oldFile is not null) await PreserveChangedOldChunksSmbAsync(oldInput, oldFile, file, target.Location, metadataBase, stagingRoot, credential, cancellationToken);

                Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
                await BuildFileAsync(staged, file, oldInput, hash => DownloadStoredChunkAsync(target.Location, metadataBase, hash, storedChunks, credential, cancellationToken), job.TransferId, cancellationToken);
                await smbClient.UploadRelativeFileAsync(target.Location, staged, remoteCurrent, credential, cancellationToken, file.ContentHash);
            }
            finally
            {
                if (oldInput is not null) await oldInput.DisposeAsync();
                // The cache holds one file at a time, not the whole backup.
                TryDelete(oldLocal);
                TryDelete(staged);
                TryDeleteDirectory(storedChunks);
            }
        }

        foreach (var oldFile in oldFiles.Values.Where(file => !newPaths.Contains(file.RelativePath)))
        {
            var remoteCurrent = $"{currentBase}/{oldFile.RelativePath}";
            if (!(MayHavePrevious(oldFile.RelativePath) ? await smbClient.ReplacedFileExistsAsync(target.Location, remoteCurrent, credential, cancellationToken)
                : await smbClient.RelativeFileExistsAsync(target.Location, remoteCurrent, credential, cancellationToken))) continue;
            var oldLocal = Path.Combine(stagingRoot, "deleted", oldFile.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(oldLocal)!);
            await smbClient.DownloadRelativeFileAsync(target.Location, remoteCurrent, oldLocal, credential, cancellationToken);
            var oldHash = await HashFileAsync(oldLocal, cancellationToken);
            if (!oldHash.Equals(oldFile.ContentHash, StringComparison.OrdinalIgnoreCase) && !interrupted.Published(oldFile.RelativePath, oldHash))
                throw new InvalidDataException($"Die zu löschende SMB-Current-Datei '{oldFile.RelativePath}' wurde außerhalb von MatBu verändert.");
            await using (var input = new FileStream(oldLocal, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess))
                await PreserveAllOldChunksSmbAsync(input, oldFile, target.Location, metadataBase, stagingRoot, credential, cancellationToken);
            await DeleteAsync(oldFile.RelativePath);
            TryDelete(oldLocal);
        }

        // Only an interrupted run knew them: neither the last complete version nor this one has these files.
        foreach (var relativePath in interrupted.Paths.Where(path => !newPaths.Contains(path) && !oldFiles.ContainsKey(path)))
        {
            foreach (var entry in interrupted.EntriesOf(relativePath))
            {
                if (!await smbClient.RelativeFileMatchesAsync(target.Location, $"{currentBase}/{relativePath}", entry.Length, entry.ContentHash, credential, cancellationToken)) continue;
                await DeleteAsync(relativePath);
                break;
            }
        }

        var localManifest = Path.Combine(stagingRoot, manifest.SnapshotToken + ".json");
        await IncrementalManifestJson.WriteAsync(localManifest, manifest, cancellationToken);
        var remoteManifest = $"{metadataBase}/manifests/{manifest.SnapshotToken}.json";
        await smbClient.UploadRelativeFileAsync(target.Location, localManifest, remoteManifest, credential, cancellationToken);
        var destination = target.Location.TrimEnd('\\', '/') + "\\" + currentBase.Replace('/', '\\');
        var manifestDestination = target.Location.TrimEnd('\\', '/') + "\\" + remoteManifest.Replace('/', '\\');
        logger.LogInformation("Reverse incremental snapshot {SnapshotToken} published to {Destination}", manifest.SnapshotToken, destination);
        return new IncrementalApplyResult(destination, manifest.TotalBytes, manifest.StoredBytes, manifest.ReusedBytes, manifest.Files.Count, manifestDestination);

        // The name under which the client keeps a file while it replaces it, unless the backup itself has a file of that name.
        bool MayHavePrevious(string path) => !newPaths.Contains(path + SmbClientService.PreviousSuffix) && !oldFiles.ContainsKey(path + SmbClientService.PreviousSuffix);

        Task DeleteAsync(string path) => MayHavePrevious(path)
            ? smbClient.DeleteReplacedFileAsync(target.Location, $"{currentBase}/{path}", credential, cancellationToken)
            : smbClient.DeleteRelativeFileAsync(target.Location, $"{currentBase}/{path}", credential, cancellationToken);
    }

    /// <summary>
    /// A file in "current" may only be replaced when MatBu wrote it: it is the one of the last complete version, or the one an interrupted run had
    /// already published. Missing is only what an interrupted run had already deleted.
    /// </summary>
    private static void EnsureFromMatBu(string prefix, string relativePath, string? presentHash, IncrementalFileManifest? oldFile, InterruptedRuns interrupted)
    {
        if (presentHash is null)
        {
            if (oldFile is not null && !interrupted.Deleted(relativePath)) throw new InvalidDataException($"Die katalogisierte {prefix}Current-Datei fehlt: {relativePath}");
            return;
        }
        if (presentHash.Equals(oldFile?.ContentHash, StringComparison.OrdinalIgnoreCase) || interrupted.Published(relativePath, presentHash)) return;
        throw new InvalidDataException(oldFile is null
            ? $"Das {prefix}Plain-Current-Ziel enthält eine nicht katalogisierte Datei: {relativePath}"
            : $"Die {prefix}Current-Datei '{relativePath}' wurde außerhalb von MatBu verändert.");
    }

    private async Task<InterruptedRuns> ReadInterruptedRunsSmbAsync(string location, string remoteStaging, string localCopy, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        TryDeleteDirectory(localCopy);
        foreach (var transfer in await smbClient.ListRelativeEntriesAsync(location, remoteStaging, credential, cancellationToken))
        {
            if (!transfer.IsDirectory) continue;
            foreach (var journal in await smbClient.ListRelativeEntriesAsync(location, $"{remoteStaging}/{transfer.Name}", credential, cancellationToken))
                if (!journal.IsDirectory)
                    await smbClient.DownloadRelativeFileAsync(location, $"{remoteStaging}/{transfer.Name}/{journal.Name}", Path.Combine(localCopy, transfer.Name, journal.Name), credential, cancellationToken);
        }
        return await InterruptedRuns.ReadAsync(localCopy, logger, cancellationToken);
    }

    /// <summary>Removes the journals and half-written files of this run and of all interrupted ones before it: a job has one run at a time.</summary>
    private async Task RemoveStagingAsync(BackupTask task, BackupObject target, TransferJob job, (string Username, string Password)? credential)
    {
        var staging = $"{RepositoryRelativeBase(task)}/.matbu/staging";
        try
        {
            if (target.Kind == ObjectKind.LocalFolder)
            {
                foreach (var transfer in Directory.EnumerateDirectories(Path.Combine(target.Location, staging.Replace('/', Path.DirectorySeparatorChar)))) TryDeleteDirectory(transfer);
                return;
            }
            TryDeleteDirectory(Path.Combine(_dataPath, "transfer-cache", "incremental-target", job.TransferId));
            foreach (var transfer in await smbClient.ListRelativeEntriesAsync(target.Location, staging, credential, CancellationToken.None))
            {
                if (transfer.IsDirectory) await smbClient.DeleteRelativeDirectoryAsync(target.Location, $"{staging}/{transfer.Name}", credential, CancellationToken.None);
            }
        }
        // The version is complete; the next run tries again.
        catch (Exception ex) { logger.LogWarning(ex, "Staging folders of {TaskId} could not be removed from {Target}", task.Id, target.Location); }
    }

    private async Task<string?> DownloadStoredChunkAsync(string location, string metadataBase, string hash, string localFolder, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var relative = $"{metadataBase}/chunks/{hash[..2]}/{hash}.chunk";
        if (!await smbClient.RelativeFileExistsAsync(location, relative, credential, cancellationToken)) return null;
        var local = Path.Combine(localFolder, hash + ".chunk");
        await smbClient.DownloadRelativeFileAsync(location, relative, local, credential, cancellationToken);
        return local;
    }

    /// <param name="oldInput">The file in "current" that is about to be replaced; after an interrupted run not the one of the last complete version.</param>
    /// <param name="storedChunk">A local path to a block of the chunk store, or null when the store does not have it.</param>
    private async Task BuildFileAsync(
        string outputPath,
        IncrementalFileManifest file,
        FileStream? oldInput,
        Func<string, Task<string?>> storedChunk,
        string transferId,
        CancellationToken cancellationToken)
    {
        await using var output = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        foreach (var chunk in file.Chunks.OrderBy(item => item.Sequence))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (chunk.Changed)
            {
                var sourcePath = sources.ChunkPath(transferId, chunk.Hash);
                await using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await CopyExactAndVerifyAsync(input, output, chunk.Length, chunk.Hash, cancellationToken);
                continue;
            }

            // Unchanged since the last complete version: in the present file, or in the chunk store when an interrupted run had already replaced the block.
            if (oldInput is not null && await TryCopyAsync(oldInput, chunk.Offset, output, chunk, cancellationToken)) continue;
            if (await storedChunk(chunk.Hash) is { } stored && File.Exists(stored))
            {
                await using var input = new FileStream(stored, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (await TryCopyAsync(input, 0, output, chunk, cancellationToken)) continue;
            }
            throw new InvalidDataException($"Unveränderter Chunk {chunk.Hash} von '{file.RelativePath}' ist weder in Plain Current noch im Chunk-Speicher verfügbar.");
        }
        if (output.Length != file.Length) throw new InvalidDataException($"Die rekonstruierte Datei '{file.RelativePath}' hat eine falsche Länge.");
        await output.FlushAsync(cancellationToken);
        output.Flush(flushToDisk: true);
        output.Position = 0;
        var hash = await HashStreamAsync(output, cancellationToken);
        if (!hash.Equals(file.ContentHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"End-to-End-Prüfsumme für '{file.RelativePath}' stimmt nicht.");
    }

    /// <summary>Copies a block if it is really there; if not, the output stands where it stood before.</summary>
    private static async Task<bool> TryCopyAsync(FileStream input, long offset, FileStream output, IncrementalChunkManifest chunk, CancellationToken cancellationToken)
    {
        if (input.Length < offset + chunk.Length) return false;
        var start = output.Position;
        input.Position = offset;
        try
        {
            await CopyExactAndVerifyAsync(input, output, chunk.Length, chunk.Hash, cancellationToken);
            return true;
        }
        catch (InvalidDataException)
        {
            output.Position = start;
            return false;
        }
    }

    private async Task PreserveChangedOldChunksLocalAsync(FileStream? oldInput, IncrementalFileManifest oldFile, IncrementalFileManifest newFile, string chunkRoot, CancellationToken cancellationToken)
    {
        var newBySequence = newFile.Chunks.ToDictionary(chunk => chunk.Sequence);
        foreach (var oldChunk in oldFile.Chunks.Where(chunk => !newBySequence.TryGetValue(chunk.Sequence, out var next) || !next.Hash.Equals(chunk.Hash, StringComparison.OrdinalIgnoreCase)))
            await PreserveChunkLocalAsync(oldInput, oldFile, oldChunk, chunkRoot, cancellationToken);
    }

    private async Task PreserveAllOldChunksLocalAsync(FileStream oldInput, IncrementalFileManifest oldFile, string chunkRoot, CancellationToken cancellationToken)
    {
        foreach (var chunk in oldFile.Chunks) await PreserveChunkLocalAsync(oldInput, oldFile, chunk, chunkRoot, cancellationToken);
    }

    /// <param name="oldInput">Null when an interrupted run had already deleted the file; it then had stored all its blocks.</param>
    private static async Task PreserveChunkLocalAsync(FileStream? oldInput, IncrementalFileManifest oldFile, IncrementalChunkManifest chunk, string chunkRoot, CancellationToken cancellationToken)
    {
        var destination = Path.Combine(chunkRoot, chunk.Hash[..2], chunk.Hash + ".chunk");
        if (File.Exists(destination)) return;
        if (oldInput is null) throw LostChunk(oldFile, chunk);
        DurableFile.CreateFolder(Path.GetDirectoryName(destination)!);
        var partial = destination + ".partial";
        await using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            oldInput.Position = chunk.Offset;
            await CopyExactAndVerifyAsync(oldInput, output, chunk.Length, chunk.Hash, cancellationToken);
            await output.FlushAsync(cancellationToken);
            DurableFile.Flush(output);
        }
        DurableFile.Rename(partial, destination);
    }

    private static InvalidDataException LostChunk(IncrementalFileManifest oldFile, IncrementalChunkManifest chunk) =>
        new($"Chunk {chunk.Hash} der letzten vollständigen Version von '{oldFile.RelativePath}' fehlt im Repository.");

    private async Task PreserveChangedOldChunksSmbAsync(FileStream? oldInput, IncrementalFileManifest oldFile, IncrementalFileManifest newFile, string location, string metadataBase, string stagingRoot, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var newBySequence = newFile.Chunks.ToDictionary(chunk => chunk.Sequence);
        foreach (var oldChunk in oldFile.Chunks.Where(chunk => !newBySequence.TryGetValue(chunk.Sequence, out var next) || !next.Hash.Equals(chunk.Hash, StringComparison.OrdinalIgnoreCase)))
            await PreserveChunkSmbAsync(oldInput, oldFile, oldChunk, location, metadataBase, stagingRoot, credential, cancellationToken);
    }

    private async Task PreserveAllOldChunksSmbAsync(FileStream oldInput, IncrementalFileManifest oldFile, string location, string metadataBase, string stagingRoot, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        foreach (var chunk in oldFile.Chunks)
            await PreserveChunkSmbAsync(oldInput, oldFile, chunk, location, metadataBase, stagingRoot, credential, cancellationToken);
    }

    private async Task PreserveChunkSmbAsync(FileStream? oldInput, IncrementalFileManifest oldFile, IncrementalChunkManifest chunk, string location, string metadataBase, string stagingRoot, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var relative = $"{metadataBase}/chunks/{chunk.Hash[..2]}/{chunk.Hash}.chunk";
        if (await smbClient.RelativeFileMatchesAsync(location, relative, chunk.Length, chunk.Hash, credential, cancellationToken)) return;
        if (oldInput is null) throw LostChunk(oldFile, chunk);
        var local = Path.Combine(stagingRoot, "reverse-chunks", chunk.Hash + ".chunk");
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        await using (var output = new FileStream(local, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            oldInput.Position = chunk.Offset;
            await CopyExactAndVerifyAsync(oldInput, output, chunk.Length, chunk.Hash, cancellationToken);
        }
        await smbClient.UploadRelativeFileAsync(location, local, relative, credential, cancellationToken, chunk.Hash);
        TryDelete(local);
    }

    private void RecordSnapshot(BackupTask task, TransferJob job, IncrementalBackupManifest manifest, IncrementalApplyResult result)
    {
        store.Update(data =>
        {
            var now = DateTimeOffset.UtcNow;
            // A run that ended between this and "Completed" is repeated under the same job, which has at most one version.
            var snapshot = data.BackupSnapshots.FirstOrDefault(item => item.TransferJobId == job.Id);
            if (snapshot is null)
            {
                snapshot = new BackupSnapshot { Id = store.NextId(data.BackupSnapshots.Select(item => item.Id)), TransferJobId = job.Id, CreateDate = now };
                data.BackupSnapshots.Add(snapshot);
            }
            snapshot.TaskId = task.Id;
            snapshot.Token = manifest.SnapshotToken;
            snapshot.Method = task.Method;
            snapshot.State = "Completed";
            snapshot.RootPath = result.Destination;
            snapshot.ManifestPath = result.RepositoryManifestPath;
            snapshot.FileCount = result.FileCount;
            snapshot.TotalBytes = result.TotalBytes;
            snapshot.StoredBytes = result.StoredBytes;
            snapshot.ReusedBytes = result.ReusedBytes;
            snapshot.UpdateDate = now;
            var currentJob = data.TransferJobs.FirstOrDefault(item => item.Id == job.Id);
            if (currentJob is null) return;
            currentJob.Method = task.Method;
            currentJob.SnapshotId = snapshot.Id;
            currentJob.SourceBytes = result.TotalBytes;
            currentJob.StoredBytes = result.StoredBytes;
            currentJob.ReusedBytes = result.ReusedBytes;
            currentJob.UpdateDate = now;
        });
    }

    public async Task<int> ApplyRetentionAsync(
        BackupTask task,
        BackupObject target,
        IReadOnlyList<string> expiredSnapshotTokens,
        IReadOnlyList<string> retainedSnapshotTokens,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken)
    {
        var expiredManifests = await LoadCatalogManifestsAsync(task, expiredSnapshotTokens, target, credential, cancellationToken);
        var retainedManifests = await LoadCatalogManifestsAsync(task, retainedSnapshotTokens, target, credential, cancellationToken);
        var latest = await LoadLatestAsync(task, target, credential, cancellationToken);
        if (latest is not null) retainedManifests.Add(latest);

        var retainedHashes = retainedManifests
            .SelectMany(manifest => manifest.Files)
            .SelectMany(file => file.Chunks)
            .Select(chunk => chunk.Hash)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deletableHashes = expiredManifests
            .SelectMany(manifest => manifest.Files)
            .SelectMany(file => file.Chunks)
            .Select(chunk => chunk.Hash)
            .Where(hash => !retainedHashes.Contains(hash))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (target.Kind == ObjectKind.LocalFolder)
        {
            var root = Path.GetFullPath(target.Location);
            var repositoryBase = EnsureWithin(root, Path.Combine(root, RepositoryRelativeBase(task).Replace('/', Path.DirectorySeparatorChar)));
            var metadataRoot = Path.Combine(repositoryBase, ".matbu");
            foreach (var token in expiredSnapshotTokens)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TryDelete(EnsureWithin(metadataRoot, Path.Combine(metadataRoot, "manifests", SafeToken(token) + ".json")));
            }
            foreach (var hash in deletableHashes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                TryDelete(EnsureWithin(metadataRoot, Path.Combine(metadataRoot, "chunks", hash[..2], hash + ".chunk")));
            }
        }
        else if (target.Kind == ObjectKind.Smb)
        {
            var metadataBase = $"{RepositoryRelativeBase(task)}/.matbu";
            foreach (var token in expiredSnapshotTokens)
                await smbClient.DeleteRelativeFileAsync(target.Location, $"{metadataBase}/manifests/{SafeToken(token)}.json", credential, cancellationToken);
            foreach (var hash in deletableHashes)
                await smbClient.DeleteRelativeFileAsync(target.Location, $"{metadataBase}/chunks/{hash[..2]}/{hash}.chunk", credential, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException($"Reverse-Incremental-Retention unterstützt das Ziel '{target.Kind}' noch nicht.");
        }

        await DeleteCatalogSnapshotsAsync(task.Token, expiredSnapshotTokens, cancellationToken);
        return deletableHashes.Count;
    }

    public Task DeleteCatalogSnapshotsAsync(string taskToken, IEnumerable<string> snapshotTokens, CancellationToken cancellationToken)
    {
        foreach (var token in snapshotTokens.Where(token => !string.IsNullOrWhiteSpace(token)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryDelete(CatalogSnapshotPath(taskToken, token));
        }
        return Task.CompletedTask;
    }

    private async Task<List<IncrementalBackupManifest>> LoadCatalogManifestsAsync(
        BackupTask task,
        IEnumerable<string> snapshotTokens,
        BackupObject target,
        (string Username, string Password)? credential,
        CancellationToken cancellationToken)
    {
        var result = new List<IncrementalBackupManifest>();
        foreach (var token in snapshotTokens.Where(token => !string.IsNullOrWhiteSpace(token)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (await FindSnapshotManifestAsync(task, token, target, credential, cancellationToken) is { } manifest) result.Add(manifest);
            else logger.LogWarning("Version {SnapshotToken} of task {TaskId} has no readable catalogue, neither here nor at the target", token, task.Id);
        }
        return result;
    }

    private async Task SaveCatalogAsync(string taskToken, IncrementalBackupManifest manifest, CancellationToken cancellationToken)
    {
        var snapshotPath = CatalogSnapshotPath(taskToken, manifest.SnapshotToken);
        await IncrementalManifestJson.WriteAsync(snapshotPath, manifest, cancellationToken);
        await IncrementalManifestJson.WriteAsync(CatalogLatestPath(taskToken), manifest, cancellationToken);
        var baselinePath = CatalogBaselinePath(taskToken);
        if (!File.Exists(baselinePath)) await IncrementalManifestJson.WriteAsync(baselinePath, manifest, cancellationToken);
    }

    private string CatalogLatestPath(string taskToken) => Path.Combine(CatalogRoot(taskToken), "latest.json");
    private string CatalogBaselinePath(string taskToken) => Path.Combine(CatalogRoot(taskToken), "baseline.json");
    private string CatalogSnapshotPath(string taskToken, string snapshotToken) => Path.Combine(CatalogRoot(taskToken), "snapshots", snapshotToken + ".json");
    private string CatalogRoot(string taskToken) => Path.Combine(_dataPath, "repository-catalog", SafeToken(taskToken));

    private static bool ValidPrevious(IncrementalBackupManifest? previous, IncrementalBackupManifest current) =>
        previous is not null &&
        previous.RepositoryKey.Equals(current.RepositoryKey, StringComparison.Ordinal) &&
        previous.ChunkSizeBytes == current.ChunkSizeBytes;

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await HashStreamAsync(input, cancellationToken);
    }

    private static async Task<string> HashStreamAsync(Stream input, CancellationToken cancellationToken)
    {
        input.Position = 0;
        var hash = await SHA256.HashDataAsync(input, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task CopyExactAndVerifyAsync(Stream input, Stream output, int length, string expectedHash, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(1024 * 1024, Math.Max(1, length)));
        try
        {
            var remaining = length;
            while (remaining > 0)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellationToken);
                if (read == 0) throw new EndOfStreamException("Ein Incremental-Chunk endet vor der erwarteten Länge.");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                remaining -= read;
            }
            var actual = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Chunk-Prüfsumme stimmt nicht: erwartet {expectedHash}, gelesen {actual}.");
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static string EnsureWithin(string root, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullCandidate = Path.GetFullPath(candidate);
        if (!fullCandidate.Equals(fullRoot, comparison) && !fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison))
            throw new InvalidDataException("Ein Repository-Pfad verlässt das konfigurierte Ziel.");
        return fullCandidate;
    }

    private static string SafeToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(character => !char.IsLetterOrDigit(character) && character is not '-' and not '_'))
            throw new InvalidDataException("Ungültiges Job-Token für den Repository-Katalog.");
        return value;
    }

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
    private static void TryDeleteDirectory(string path) { try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { } }
}
