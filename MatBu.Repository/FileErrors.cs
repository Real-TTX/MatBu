namespace MatBu.Services.Repository;

/// <summary>
/// The source as a whole is not there (any more): not mounted, unplugged, a server that does not answer. The run ends with this message (German) instead of
/// a version in which everything seems to be deleted.
/// </summary>
public sealed class SnapshotSourceException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>The place files are restored to cannot take any more (full, gone, a broken stream): going on with the next file makes no sense.</summary>
public sealed class RestoreTargetException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>What went wrong with a file, in the words a user reads.</summary>
public static class FileErrors
{
    public static string Explain(Exception exception) => exception switch
    {
        SnapshotSourceException or RestoreTargetException or RepositoryException => exception.Message,
        UnauthorizedAccessException => "Zugriff verweigert",
        FileNotFoundException or DirectoryNotFoundException => "nicht vorhanden",
        PathTooLongException => "Der Pfad ist zu lang",
        IOException when IsFull(exception) => "kein Platz mehr",
        IOException when OperatingSystem.IsWindows() && (exception.HResult & 0xFFFF) is 0x20 or 0x21 => "von einem anderen Programm gesperrt",
        IOException when OperatingSystem.IsLinux() && exception.HResult == LinuxFile.InputOutput => "Lesefehler des Datenträgers",
        _ => exception.Message
    };

    public static bool IsFull(Exception exception) => exception is IOException &&
        (OperatingSystem.IsWindows() ? (exception.HResult & 0xFFFF) is 0x70 or 0x27 : exception.HResult is LinuxFile.NoSpace or LinuxFile.QuotaExceeded);

    public static bool IsNotFound(Exception exception) => exception is FileNotFoundException or DirectoryNotFoundException;
}

/// <summary>The notes a backup leaves at an entry it could not save as it should (<see cref="ManifestEntry.Warning"/>).</summary>
public static class EntryWarnings
{
    public const string Changed = "Während der Sicherung geändert";
    private const string Lost = "Inhalt fehlt in dieser Version";

    /// <summary>The entry holds what the last version had.</summary>
    public static string Kept(string reason) => $"{reason} – Stand der letzten Version";
    /// <summary>The entry is only a name.</summary>
    public static string WithoutContent(string reason) => $"{reason} – {Lost}";

    /// <summary>A file or folder whose content this version does not have; it must not be restored as an empty one. See <see cref="SnapshotDocument.UnreadFolders"/> as well.</summary>
    public static bool IsWithoutContent(ManifestEntry entry)
    {
        var isLost = entry.Warning?.EndsWith(Lost, StringComparison.Ordinal) == true;
        return entry.Type == EntryType.Folder ? isLost : entry is { Type: EntryType.File, HasContent: false } && (entry.Size > 0 || isLost);
    }
}
