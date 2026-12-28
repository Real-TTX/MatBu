using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;

namespace MatBu.Logic;

/// <summary>A backup version of the timeline.</summary>
public sealed record RestoreVersion(long Id, DateTimeOffset CreateDate, string TargetInstanceName, string Destination, long SizeBytes);

/// <summary>An object a restore can write into (a local folder or a Docker volume on an enabled instance, from a repository also a share).</summary>
public sealed record RestoreTarget(long Id, string Name, ObjectKind Kind, string Location, string InstanceName);

/// <summary>A folder of the path above the list ("Backup › daten › 2026").</summary>
public sealed record RestoreBreadcrumb(string Label, string Folder);

/// <summary>A restore that was started. <see cref="Result"/> is null while it goes on in the background (<see cref="TransferJobLogic"/> shows how far it is).</summary>
public sealed record RestoreStart(long RestoreJobId, RestoreExecutionResult? Result);

/// <summary>
/// What the restore explorer shows: the job, the chosen version (null when the job has none yet), the timeline of its versions, the
/// restore targets and the entries of one folder of the archive. <see cref="Error"/> says why the archive could not be read.
/// </summary>
public sealed record RestoreExplorer(
    BackupTask Task,
    TransferJob? Version,
    IReadOnlyList<RestoreVersion> Versions,
    IReadOnlyList<RestoreTarget> Targets,
    BackupStorageMetrics Storage,
    long VersionBytes,
    string DefaultFolderName,
    string Folder,
    string ParentFolder,
    IReadOnlyList<RestoreBreadcrumb> Breadcrumbs,
    IReadOnlyList<RestoreBrowserEntry> Entries,
    string? Error);

/// <summary>
/// The files of the backup versions: browsing a version, downloading one file and restoring a selection into a target. The files of a computer are
/// for its owner alone, all others for administrators and operators (a download is recorded in the protocol of the run). The archive work itself is
/// done by <see cref="RestoreArchiveService"/> and <see cref="RestoreExecutionService"/>.
/// </summary>
public static class RestoreLogic
{
    public const string SortByName = "name";
    public const string SortBySize = "size";
    public const string SortByModified = "modified";

    /// <summary>
    /// The explorer for the version <paramref name="versionId"/>, or, without one, for the newest version of the job <paramref name="taskId"/>;
    /// null when there is neither.
    /// </summary>
    public static async Task<RestoreExplorer?> OpenAsync(
        Biz biz,
        long versionId,
        long? taskId,
        string? folder,
        string? search,
        string? sort,
        CancellationToken cancellationToken)
    {
        biz.RequireSignedIn();
        var data = biz.Store.ReadOverview();
        var version = FindVersion(data, versionId, taskId);
        if (version is null) biz.RequireEditor();
        else biz.RequireFiles(version);
        var task = FindTask(data, taskId, version);
        if (task is null && version is null)
        {
            return null;
        }

        task ??= new BackupTask { Id = version!.TaskId, Token = version.TaskToken, Name = version.TaskName };
        var storage = BackupStorageMetricsCalculator.Calculate(data, task.Id, task.Token);
        var targets = Targets(data, version);
        if (version is null)
        {
            return new RestoreExplorer(task, null, [], targets, storage, 0, "", "", "", [], [], null);
        }

        var versions = VersionsOf(data, version)
            .Select(item => new RestoreVersion(item.Id, item.CreateDate, item.TargetInstanceName, item.ResolvedDestination, BackupStorageMetricsCalculator.VersionSize(data, item)))
            .ToList();
        var currentFolder = "";
        IReadOnlyList<RestoreBreadcrumb> breadcrumbs = [];
        IReadOnlyList<RestoreBrowserEntry> entries = [];
        string? error = null;
        try
        {
            // The names in a repository are exact: a backslash or a space at the end belongs to them.
            currentFolder = IsInRepository(version) ? (folder ?? "").Trim('/') : RestoreArchiveService.NormalizeFolder(folder);
            breadcrumbs = Breadcrumbs(currentFolder);
            var all = IsInRepository(version)
                ? await biz.Service<RepositoryRestoreService>().BrowseAsync(version, currentFolder, cancellationToken)
                : await biz.Service<RestoreArchiveService>().BrowseAsync(version, currentFolder, cancellationToken);
            entries = Sort(Search(all, search), sort);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            error = exception.Message;
        }

        return new RestoreExplorer(
            task,
            version,
            versions,
            targets,
            storage,
            BackupStorageMetricsCalculator.VersionSize(data, version),
            RestoreExecutionService.BuildDefaultFolderName(version),
            currentFolder,
            ParentOf(currentFolder),
            breadcrumbs,
            entries,
            error);
    }

    /// <summary>Opens one file of a version for download; null when the version or the file does not exist.</summary>
    public static async Task<RestoreFileHandle?> OpenFileAsync(Biz biz, long versionId, string? entryPath, CancellationToken cancellationToken)
    {
        biz.RequireSignedIn();
        var version = biz.Store.ReadOverview().TransferJobs.FirstOrDefault(item => item.Id == versionId && !item.RetentionExpired);
        if (version is null)
        {
            return null;
        }

        biz.RequireFiles(version);
        try
        {
            return IsInRepository(version)
                ? await biz.Service<RepositoryRestoreService>().OpenFileAsync(version, entryPath ?? "", biz.UserId, cancellationToken)
                : await biz.Service<RestoreArchiveService>().OpenFileAsync(version, entryPath ?? "", biz.UserId, cancellationToken);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            throw new BizException(exception.Message);
        }
    }

    /// <summary>
    /// Restores the <paramref name="paths"/> of a version into a new folder <paramref name="folderName"/> of the target; with <paramref name="isWholeVersion"/> everything (only
    /// from a repository, where nothing has to be packed first).
    /// </summary>
    public static async Task<RestoreStart> RestoreAsync(
        Biz biz,
        long versionId,
        long targetId,
        IReadOnlyCollection<string> paths,
        string? folderName,
        CancellationToken cancellationToken,
        bool isWholeVersion = false)
    {
        biz.RequireEditor();
        var data = biz.Store.ReadOverview();
        var version = data.TransferJobs.FirstOrDefault(item => item.Id == versionId)
            ?? throw new BizException("Die Backupversion wurde nicht gefunden.");
        biz.RequireFiles(version);
        if (version.RetentionExpired)
        {
            throw new BizException("Diese Backupversion wurde durch die Retention entfernt und kann nicht mehr wiederhergestellt werden.");
        }

        if (Targets(data, version).All(target => target.Id != targetId))
        {
            throw new BizException("Das ausgewählte Restore-Ziel wurde nicht gefunden.", "RestoreTargetId");
        }

        isWholeVersion &= IsInRepository(version);
        if (!isWholeVersion && paths.All(string.IsNullOrWhiteSpace))
        {
            throw new BizException("Wähle mindestens eine Datei oder einen Ordner für den Restore aus.");
        }

        var targetObject = data.Objects.First(item => item.Id == targetId);
        try
        {
            if (IsInRepository(version))
            {
                if (!TransferJobLogic.IsRestorable(version)) throw new InvalidOperationException("Nur eine erfolgreich abgeschlossene Backupversion kann wiederhergestellt werden.");
                var selection = isWholeVersion ? [] : paths.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.Ordinal).ToList();
                return new RestoreStart(biz.Service<RepositoryRestoreService>().Start(version, targetObject, selection, RestoreExecutionService.NormalizeRestoreFolderName(folderName, version), biz.UserId), null);
            }
            var result = await biz.Service<RestoreExecutionService>().ExecuteAsync(version, targetObject, paths, folderName, biz.UserId, cancellationToken);
            return new RestoreStart(result.RestoreJobId, result);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The engine says in its message what went wrong (path, target, instance); the person sees it at the form.
            throw new BizException(exception.Message);
        }
    }

    /// <summary>The version lies in a deduplicating repository, not in an archive or in the folders of the older methods.</summary>
    public static bool IsInRepository(TransferJob version) => version.Method == BackupMethod.Deduplicated;

    /// <summary>The objects a restore can write into: folders, Docker volumes and (from a repository) shares that are not only a source, on an enabled instance.</summary>
    private static IReadOnlyList<RestoreTarget> Targets(AppData data, TransferJob? version) => data.Objects
        .Where(item => item.Direction != ObjectDirection.Source && !RepositoryRules.IsEncrypted(data, item) &&
            (item.Kind is ObjectKind.LocalFolder or ObjectKind.DockerVolume || item.Kind == ObjectKind.Smb && version is not null && IsInRepository(version)))
        .Select(item => new { Object = item, Instance = data.Instances.FirstOrDefault(instance => instance.Id == item.InstanceId) })
        .Where(item => item.Instance is { Enabled: true })
        .OrderBy(item => item.Object.Name, StringComparer.OrdinalIgnoreCase)
        .Select(item => new RestoreTarget(item.Object.Id, item.Object.Name, item.Object.Kind, item.Object.Location, item.Instance!.Name))
        .ToList();

    /// <summary>The entries whose name contains <paramref name="search"/>.</summary>
    public static IReadOnlyList<RestoreBrowserEntry> Search(IReadOnlyList<RestoreBrowserEntry> entries, string? search) =>
        string.IsNullOrWhiteSpace(search)
            ? entries
            : entries.Where(item => item.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Folders first, then by name, by size (largest first) or by date of change (newest first).</summary>
    public static IReadOnlyList<RestoreBrowserEntry> Sort(IReadOnlyList<RestoreBrowserEntry> entries, string? sort)
    {
        var folders = entries.OrderByDescending(item => item.IsDirectory);
        return (sort switch
        {
            SortBySize => folders.ThenByDescending(item => item.Size).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            SortByModified => folders.ThenByDescending(item => item.ModifiedDate).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
            _ => folders.ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase),
        }).ToList();
    }

    public static IReadOnlyList<RestoreBreadcrumb> Breadcrumbs(string folder)
    {
        var items = new List<RestoreBreadcrumb> { new("Backup", "") };
        var current = "";
        foreach (var segment in folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Length == 0 ? segment : $"{current}/{segment}";
            items.Add(new RestoreBreadcrumb(segment, current));
        }

        return items;
    }

    private static string ParentOf(string folder) => folder.Contains('/') ? folder[..folder.LastIndexOf('/')] : "";

    private static TransferJob? FindVersion(AppData data, long versionId, long? taskId)
    {
        if (versionId > 0)
        {
            return data.TransferJobs.FirstOrDefault(item => item.Id == versionId && TransferJobLogic.IsRestorable(item));
        }

        return taskId is > 0
            ? data.TransferJobs.Where(item => item.TaskId == taskId && TransferJobLogic.IsRestorable(item)).MaxBy(item => item.CreateDate)
            : null;
    }

    private static BackupTask? FindTask(AppData data, long? taskId, TransferJob? version)
    {
        var id = taskId is > 0 ? taskId.Value : version?.TaskId ?? 0;
        var task = id > 0 ? data.Tasks.FirstOrDefault(item => item.Id == id) : null;
        if (task is not null || version is null || string.IsNullOrWhiteSpace(version.TaskToken))
        {
            return task;
        }

        return data.Tasks.FirstOrDefault(item => item.Token == version.TaskToken);
    }

    /// <summary>The versions of the job of <paramref name="version"/>, newest first (by the job's token, which survives a renumbering).</summary>
    private static IEnumerable<TransferJob> VersionsOf(AppData data, TransferJob version)
    {
        var versions = data.TransferJobs.Where(TransferJobLogic.IsRestorable);
        versions = !string.IsNullOrWhiteSpace(version.TaskToken)
            ? versions.Where(item => item.TaskToken == version.TaskToken)
            : versions.Where(item => item.TaskId == version.TaskId && item.TaskName.Equals(version.TaskName, StringComparison.OrdinalIgnoreCase));
        return versions.OrderByDescending(item => item.CreateDate);
    }
}
