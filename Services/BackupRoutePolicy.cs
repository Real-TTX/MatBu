using MatBu.Models;

namespace MatBu.Services;

public static class BackupRoutePolicy
{
    public static string? Validate(BackupTask task, BackupObject source, BackupObject target)
    {
        var nativeRoute = source.Kind == ObjectKind.Proxmox && target.Kind == ObjectKind.ProxmoxBackupServer;
        if (source.Kind == ObjectKind.Mac != (task.Method == BackupMethod.TimeMachine))
            return source.Kind == ObjectKind.Mac ? "Ein Mac sichert nur mit Time Machine." : "Mit Time Machine sichert nur ein Mac.";
        if (source.Kind == ObjectKind.Mac && target.Kind != ObjectKind.LocalFolder)
            return "Ein Mac kann nur in einen lokalen Ordner sichern.";
        if (task.Method == BackupMethod.ProxmoxNative && !nativeRoute)
            return "Proxmox Native benötigt Proxmox VE als Quelle und Proxmox Backup Server als Ziel.";
        if (target.Kind == ObjectKind.ProxmoxBackupServer && task.Method != BackupMethod.ProxmoxNative)
            return "Ein PBS-Ziel muss mit Proxmox Native verwendet werden.";
        if (task.Method == BackupMethod.Deduplicated && !CanHoldRepository(target))
            return RepositoryTargetNeeded;
        if (task.Method == BackupMethod.Deduplicated && source.Kind == ObjectKind.ProxmoxBackupServer)
            return "Ein Proxmox Backup Server kann nicht die Quelle eines deduplizierenden Backups sein.";
        if (nativeRoute && source.InstanceId != target.InstanceId)
            return "PVE und PBS müssen derselben MatBu-Instanz zugeordnet sein.";
        if (source.InstanceId == target.InstanceId && IsSameStorage(source, target))
            return "Quelle und Ziel liegen im selben Speicherbereich. Das würde das Backup in seine eigene Quelle schreiben.";
        return null;
    }

    /// <summary>The method a route calls for; where it leaves a choice, the chosen one stays.</summary>
    public static BackupMethod MethodFor(BackupMethod chosen, bool startsAtSource, ObjectKind source, ObjectKind target) => source switch
    {
        ObjectKind.Mac => BackupMethod.TimeMachine,
        ObjectKind.Proxmox when target == ObjectKind.ProxmoxBackupServer => BackupMethod.ProxmoxNative,
        ObjectKind.Proxmox when startsAtSource => BackupMethod.Deduplicated,
        _ => chosen is BackupMethod.TimeMachine or BackupMethod.ProxmoxNative ? BackupMethod.Deduplicated : chosen
    };

    public const string ProxmoxOverTheLine = "Reißt die Leitung zum anderen Standort ab, beginnt Proxmox von vorn. Besser ein Ziel im Netz von Proxmox wählen und dieses hier als zweites Ziel eintragen.";

    /// <summary>
    /// What is allowed but does not work well. Proxmox sends to the receiver itself, and its protocol offers only the blocks of the last complete version: a first
    /// backup that takes longer than the line holds never ends. The copy to a second target finds its blocks again.
    /// </summary>
    public static string? Warn(BackupTask task, BackupObject? source, BackupObject? target) =>
        task.Method == BackupMethod.Deduplicated && source?.Kind == ObjectKind.Proxmox && target is not null && CanHoldRepository(target) && source.InstanceId != target.InstanceId && source.Location.Length > 0 ? ProxmoxOverTheLine : null;

    private const string RepositoryTargetNeeded = "Deduplizierende Backups brauchen als Ziel einen Ordner oder eine SMB-Freigabe.";

    private static bool CanHoldRepository(BackupObject target) => target.Kind is ObjectKind.LocalFolder or ObjectKind.Smb;

    /// <summary>The second target of a deduplicated job.</summary>
    public static string? ValidateCopy(BackupObject? source, BackupObject target, BackupObject copy)
    {
        if (!CanHoldRepository(copy)) return RepositoryTargetNeeded;
        if (copy.Id == target.Id || copy.InstanceId == target.InstanceId && (IsSameStorage(target, copy) || IsSameStorage(copy, target)))
            return "Das zweite Ziel liegt im selben Speicherbereich wie das erste. Eine Kopie hilft nur auf einem anderen Speicher.";
        if (source is not null && copy.InstanceId == source.InstanceId && IsSameStorage(source, copy))
            return "Das zweite Ziel liegt in der Quelle. Das würde das Backup in seine eigene Quelle schreiben.";
        return null;
    }

    private static bool IsSameStorage(BackupObject source, BackupObject target)
    {
        if (source.Kind == ObjectKind.DockerVolume && target.Kind == ObjectKind.DockerVolume)
            return source.Location.Trim().Equals(target.Location.Trim(), StringComparison.OrdinalIgnoreCase);

        if (source.Kind == ObjectKind.LocalFolder && target.Kind == ObjectKind.LocalFolder)
        {
            var sourcePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source.Location));
            var targetPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.Location));
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return targetPath.Equals(sourcePath, comparison) || targetPath.StartsWith(sourcePath + Path.DirectorySeparatorChar, comparison);
        }

        if (source.Kind == ObjectKind.Smb && target.Kind == ObjectKind.Smb)
        {
            var sourcePath = source.Location.Replace('/', '\\').TrimEnd('\\');
            var targetPath = target.Location.Replace('/', '\\').TrimEnd('\\');
            return targetPath.Equals(sourcePath, StringComparison.OrdinalIgnoreCase) ||
                   targetPath.StartsWith(sourcePath + "\\", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
