namespace MatBu.Services;

/// <summary>
/// What runs that never ended had begun to publish to "current". Each writes its journal (the manifest of the version it is making) below
/// ".matbu/staging/&lt;transferId&gt;" before it touches the first file, so afterwards the journals tell the own files from those of others.
/// </summary>
internal sealed class InterruptedRuns
{
    private readonly List<Dictionary<string, IncrementalFileManifest>> _journals = [];

    /// <summary>One name per version: a repeated transfer that scanned the source again must not overwrite the journal of its first attempt.</summary>
    public static string JournalName(IncrementalBackupManifest manifest) => $"journal-{manifest.SnapshotToken}.json";

    /// <summary>Reads all journals below the staging folder; "journal.json" is what earlier versions of MatBu named them.</summary>
    public static async Task<InterruptedRuns> ReadAsync(string stagingFolder, ILogger logger, CancellationToken cancellationToken)
    {
        var runs = new InterruptedRuns();
        if (!Directory.Exists(stagingFolder)) return runs;
        foreach (var path in Directory.EnumerateDirectories(stagingFolder).SelectMany(transfer => Directory.EnumerateFiles(transfer, "journal*.json")))
        {
            try { runs._journals.Add((await IncrementalManifestJson.ReadAsync(path, cancellationToken)).Files.ToDictionary(file => file.RelativePath, StringComparer.Ordinal)); }
            // Without it a file of that run counts as changed by others and ends the backup, as before; it never gets replaced by mistake.
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException or ArgumentException) { logger.LogWarning(ex, "Journal {Path} of an interrupted run is unreadable", path); }
        }
        return runs;
    }

    public IEnumerable<string> Paths => _journals.SelectMany(journal => journal.Keys).Distinct(StringComparer.Ordinal);
    public IEnumerable<IncrementalFileManifest> EntriesOf(string relativePath) => _journals.Where(journal => journal.ContainsKey(relativePath)).Select(journal => journal[relativePath]);
    public bool Published(string relativePath, string contentHash) => EntriesOf(relativePath).Any(entry => entry.ContentHash.Equals(contentHash, StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether one of the versions did not have the file: that run may have deleted it from "current".</summary>
    public bool Deleted(string relativePath) => _journals.Any(journal => !journal.ContainsKey(relativePath));
}
