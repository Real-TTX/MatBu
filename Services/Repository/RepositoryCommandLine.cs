using MatBu.Logic;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Services.Repository;

/// <summary>
/// "MatBu.dll repository …": looks into a repository and restores from it without a running MatBu, for the day on which nothing but the target is left. It never
/// writes to the repository, so the folder may be mounted read-only and another MatBu may be using it.
/// </summary>
public static class RepositoryCommandLine
{
    public const string Command = "repository";
    public const string KeyVariable = "MATBU_REPOSITORY_KEY";

    private const int Done = 0, Incomplete = 1, WrongUse = 2;
    private const string Usage = """
        MatBu liest ein Repository, ohne darin etwas zu ändern:

          repository ls <Ziel>                                               alle Versionen
          repository ls <Ziel> --version <Kennung> [--path <Ordner>]         was in einer Version liegt
          repository verify <Ziel>                                           alle Blöcke lesen und prüfen
          repository restore <Ziel> --version <Kennung> --to <Ordner> [--path <Datei oder Ordner>]…

        <Ziel>       der Ordner, in dem „MatBu“ liegt
        --version    die Kennung aus „ls“; ihr Anfang genügt, wenn er eindeutig ist
        --to         der Ordner, in den wiederhergestellt wird. Was dort schon richtig liegt, bleibt; gelöscht wird nichts.
        --path       nur diese Datei oder diesen Ordner (mehrfach möglich). Ohne Angabe die ganze Version.
        --work       Ordner für das Inhaltsverzeichnis, das MatBu dafür anlegt und am Ende löscht (sonst der temporäre Ordner)
        --key-file   die Datei mit dem Wiederherstellungsschlüssel eines verschlüsselten Repositorys (oder der Schlüssel in der Variable MATBU_REPOSITORY_KEY)

        Aus der Version einer VM werden ihre Festplatten als Rohabbilder geschrieben (für „qm importdisk“) und ihre Konfiguration.
        Ein Abbild, das dort schon liegt, bleibt ungeprüft, wie es ist, und zählt als Fehler: vor einer Wiederholung bitte wegräumen
        oder mit --path nur die fehlenden wählen.
        """;

    private sealed class UsageException(string message) : Exception(message);

    private sealed record Options(string Verb, string Target)
    {
        public string Version { get; init; } = "";
        public string To { get; init; } = "";
        public string Work { get; init; } = "";
        public string KeyFile { get; init; } = "";
        public IReadOnlyList<string> Paths { get; init; } = [];
    }

    /// <summary>Returns the exit code: 0 done, 1 something is missing or damaged, 2 wrong use.</summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> arguments, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var work = "";
        try
        {
            var options = Parse(arguments);
            work = Path.Combine(options.Work.Length > 0 ? options.Work : Path.GetTempPath(), "matbu-index-" + Guid.NewGuid().ToString("N"));
            await using var engine = await OpenAsync(options, work, cancellationToken);
            return options.Verb switch
            {
                "ls" when options.Version.Length == 0 => await ListVersionsAsync(engine, output, cancellationToken),
                "ls" => await ListContentAsync(engine, options, output, cancellationToken),
                "verify" => await VerifyAsync(engine, output, cancellationToken),
                _ => await RestoreAsync(engine, options, output, error, cancellationToken)
            };
        }
        catch (UsageException ex)
        {
            await error.WriteLineAsync(ex.Message + Environment.NewLine + Environment.NewLine + Usage);
            return WrongUse;
        }
        catch (OperationCanceledException)
        {
            await error.WriteLineAsync("Abgebrochen.");
            return Incomplete;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            await error.WriteLineAsync(ex.Message);
            return Incomplete;
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await error.WriteLineAsync($"Der Ordner '{work}' ließ sich nicht löschen: {ex.Message}"); }
        }
    }

    private static Options Parse(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) throw new UsageException("Es fehlt, was zu tun ist.");
        var verb = arguments[0];
        if (verb is not ("ls" or "verify" or "restore")) throw new UsageException($"„{verb}“ kennt MatBu nicht.");
        var options = new Options(verb, "");
        var paths = new List<string>();
        for (var index = 1; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                if (options.Target.Length > 0) throw new UsageException($"„{argument}“ ist zu viel.");
                options = options with { Target = argument };
                continue;
            }
            if (index + 1 == arguments.Count) throw new UsageException($"Nach „{argument}“ fehlt der Wert.");
            var value = arguments[++index];
            switch (argument)
            {
                case "--version": options = options with { Version = value.ToLowerInvariant() }; break;
                case "--to": options = options with { To = value }; break;
                case "--work": options = options with { Work = value }; break;
                case "--key-file": options = options with { KeyFile = value }; break;
                case "--path": paths.Add(value.Trim('/')); break;
                default: throw new UsageException($"„{argument}“ kennt MatBu nicht.");
            }
        }
        if (options.Target.Length == 0) throw new UsageException("Es fehlt der Ordner des Ziels.");
        if (verb == "restore" && options.Version.Length == 0) throw new UsageException("Es fehlt die Version (--version).");
        if (verb == "restore" && options.To.Length == 0) throw new UsageException("Es fehlt der Ordner, in den wiederhergestellt wird (--to).");
        return options with { Paths = [.. paths.Where(path => path.Length > 0)] };
    }

    /// <summary>People also name the folder "MatBu" or the repository itself.</summary>
    private static async Task<RepositoryEngine> OpenAsync(Options options, string work, CancellationToken cancellationToken)
    {
        var target = options.Target;
        if (!Directory.Exists(target)) throw new RepositoryException($"Den Ordner '{target}' gibt es nicht.");
        var place = new[] { LocalRepositoryStorage.RepositoryFolder, "repository", "" }.FirstOrDefault(place => File.Exists(Path.Combine(target, place, "repository.json")))
            ?? throw new RepositoryException($"In '{target}' liegt kein Repository von MatBu. Gemeint ist der Ordner, in dem „MatBu“ liegt.");
        var storage = new LocalRepositoryStorage(target, place);
        var description = await RepositoryEngine.DescribeAsync(storage, cancellationToken) ?? throw new RepositoryException($"In '{target}' liegt kein Repository von MatBu.");
        var key = description.Encryption is null ? null : await ReadKeyAsync(options.KeyFile, cancellationToken);
        return await RepositoryEngine.OpenAsync(storage, description, new RepositoryOptions { DataFolder = work, InstanceId = "", ReadOnly = true, AllowCreate = false, Key = key }, NullLogger.Instance, cancellationToken);
    }

    private static async Task<RepositoryKey> ReadKeyAsync(string file, CancellationToken cancellationToken)
    {
        var text = file.Length > 0 ? await File.ReadAllTextAsync(file, cancellationToken) : Environment.GetEnvironmentVariable(KeyVariable);
        if (string.IsNullOrWhiteSpace(text)) throw new RepositoryException($"Dieses Repository ist verschlüsselt. Bitte den Wiederherstellungsschlüssel angeben: --key-file <Datei> oder die Variable {KeyVariable}.");
        try { return RepositoryKey.Parse(text); }
        catch (FormatException ex) { throw new RepositoryException(ex.Message); }
    }

    // ---- Looking ------------------------------------------------------------------------------------------------------------------

    private static async Task<int> ListVersionsAsync(RepositoryEngine engine, TextWriter output, CancellationToken cancellationToken)
    {
        await using var session = await engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, cancellationToken);
        var versions = await session.ListSnapshotsAsync(null, cancellationToken);
        foreach (var group in versions.GroupBy(version => version.Group).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            await output.WriteLineAsync($"{group.First().Name}  ({group.Key})");
            foreach (var version in group)
                await output.WriteLineAsync($"  {version.Id}  {version.CreatedUtc:yyyy-MM-dd HH:mm} UTC  {RunFormat.Bytes(version.Stats.Bytes),10}" +
                    (version.Kind == SnapshotDocument.FilesKind ? $"  {RunFormat.Count(version.Stats.Files)} Datei(en)" : "") + (version.Protected ? "  geschützt" : "") + (version.State == SnapshotState.Ok ? "" : "  BESCHÄDIGT"));
        }
        if (versions.Count == 0) await output.WriteLineAsync("Das Repository enthält keine Version.");
        return Done;
    }

    private static async Task<int> ListContentAsync(RepositoryEngine engine, Options options, TextWriter output, CancellationToken cancellationToken)
    {
        var (session, snapshot) = await OpenVersionAsync(engine, options.Version, cancellationToken);
        await using var _ = session;
        if (snapshot.Proxmox is { } proxmox)
        {
            foreach (var archive in proxmox.Archives) await output.WriteLineAsync($"{RunFormat.Bytes(archive.Size),10}  {ProxmoxExport.NameOf(archive)}  ({ProxmoxExport.Describe(archive)})");
            return Done;
        }
        var reader = new RepositoryReader(session);
        foreach (var folder in options.Paths.DefaultIfEmpty(""))
        {
            if (folder.Length > 0 && await reader.FindAsync(snapshot.Manifest, folder, cancellationToken) is not { Type: EntryType.Folder }) throw new RepositoryException($"Den Ordner '{folder}' gibt es in dieser Version nicht.");
            foreach (var entry in await reader.ListFolderAsync(snapshot.Manifest, folder, cancellationToken))
                await output.WriteLineAsync($"{(entry.Type == EntryType.File ? RunFormat.Bytes(entry.Size) : ""),10}  {entry.Path}{(entry.Type == EntryType.Folder ? "/" : entry.Link is { } link ? " -> " + link : "")}{(entry.Warning is { } warning ? "  – " + warning : "")}");
        }
        return Done;
    }

    private static async Task<int> VerifyAsync(RepositoryEngine engine, TextWriter output, CancellationToken cancellationToken)
    {
        await using var session = await engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, cancellationToken);
        await session.MaintainAsync(new MaintenanceRequest { CheckPart = 1 }, cancellationToken);
        var status = await session.GetStatusAsync(cancellationToken);
        var damaged = (await session.ListSnapshotsAsync(null, cancellationToken)).Where(version => version.State != SnapshotState.Ok).ToList();
        await output.WriteLineAsync($"{RunFormat.Count(status.PackCount)} Blockdatei(en) mit {RunFormat.Bytes(status.StoredBytes)} gelesen, {RunFormat.Count(status.DamagedPacks)} davon beschädigt oder nicht da. {RunFormat.Count(status.SnapshotCount)} Version(en), {RunFormat.Count(damaged.Count)} davon beschädigt.");
        foreach (var version in damaged) await output.WriteLineAsync($"  {version.Id}  {version.CreatedUtc:yyyy-MM-dd HH:mm} UTC  {version.Name}");
        return status.DamagedPacks == 0 && damaged.Count == 0 ? Done : Incomplete;
    }

    private static async Task<(IRepositorySession Session, SnapshotDocument Snapshot)> OpenVersionAsync(RepositoryEngine engine, string start, CancellationToken cancellationToken)
    {
        await using var all = await engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, cancellationToken);
        var found = (await all.ListSnapshotsAsync(null, cancellationToken)).Where(version => version.Id.StartsWith(start, StringComparison.Ordinal)).Take(2).ToList();
        if (found.Count == 0) throw new RepositoryException($"Eine Version „{start}“ gibt es in diesem Repository nicht. „repository ls“ zeigt alle.");
        if (found.Count > 1) throw new RepositoryException($"Mehrere Versionen beginnen mit „{start}“. Bitte mehr Zeichen der Kennung angeben.");
        var snapshot = await all.GetSnapshotAsync(found[0].Id, cancellationToken) ?? throw new RepositoryException("Diese Version gibt es nicht mehr.");
        return (await engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = snapshot.Id }, cancellationToken), snapshot);
    }

    // ---- Restoring ----------------------------------------------------------------------------------------------------------------

    private static async Task<int> RestoreAsync(RepositoryEngine engine, Options options, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var (session, snapshot) = await OpenVersionAsync(engine, options.Version, cancellationToken);
        await using var _ = session;
        var reader = new RepositoryReader(session);
        Directory.CreateDirectory(options.To);
        if (snapshot.Proxmox is { } proxmox) return await ExportAsync(proxmox, reader, options, output, error, cancellationToken);

        foreach (var path in options.Paths)
            if (await reader.FindAsync(snapshot.Manifest, path, cancellationToken) is null) throw new RepositoryException($"'{path}' gibt es in dieser Version nicht.");
        await using var target = new LocalRestoreTarget(options.To);
        var report = await new VersionRestorer(NullLogger<VersionRestorer>.Instance).RunAsync(snapshot, reader, options.Paths, target, new Progress(error), cancellationToken);
        foreach (var message in report.Errors) await error.WriteLineAsync(message);
        await output.WriteLineAsync($"{RunFormat.Count(report.Files)} Datei(en) mit {RunFormat.Bytes(report.Bytes)} nach '{options.To}' wiederhergestellt" + (report.UnchangedFiles > 0 ? $", {RunFormat.Count(report.UnchangedFiles)} davon lagen schon dort." : "."));
        if (report.ErrorCount == 0) return Done;
        await error.WriteLineAsync($"{RunFormat.Count(report.ErrorCount)} Eintrag/Einträge konnten nicht wiederhergestellt werden.");
        return Incomplete;
    }

    /// <summary>The disks and small files of a guest. An existing file is never overwritten: it may be the disk of a guest that is running again.</summary>
    private static async Task<int> ExportAsync(ProxmoxSnapshotInfo proxmox, RepositoryReader reader, Options options, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var archives = proxmox.Archives.Where(archive => options.Paths.Count == 0 || options.Paths.Contains(archive.Name) || options.Paths.Contains(ProxmoxExport.NameOf(archive))).ToList();
        if (archives.Count == 0) throw new RepositoryException("Das gibt es in dieser Version nicht. „repository ls“ mit „--version“ zeigt den Inhalt.");
        var progress = new Progress(error);
        var failed = 0;
        foreach (var archive in archives)
        {
            try
            {
                var (content, length, name) = await ProxmoxExport.OpenAsync(archive, reader, cancellationToken);
                if (name.Length == 0 || name.StartsWith('.') || name.AsSpan().IndexOfAny('/', '\\', ':') >= 0) throw new RepositoryException($"Der Name '{name}' ist nicht erlaubt.");
                var path = Path.Combine(options.To, name);
                if (Path.Exists(path)) throw new RepositoryException($"'{path}' gibt es schon und bleibt, wie es ist.");
                await WriteAsync(path, content, length, position => progress.Report(new RestoreProgress(0, position, length, position, name)), cancellationToken);
                await output.WriteLineAsync($"{RunFormat.Bytes(length),10}  {path}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                failed++;
                await error.WriteLineAsync($"{ProxmoxExport.NameOf(archive)}: {ex.Message}");
            }
        }
        return failed == 0 ? Done : Incomplete;
    }

    /// <summary>Empty areas of a disk stay holes where the file system can do that. The file gets its name when it is complete.</summary>
    private static async Task WriteAsync(string path, IAsyncEnumerable<ReadOnlyMemory<byte>> content, long length, Action<long> advanced, CancellationToken cancellationToken)
    {
        var unfinished = path + ".unvollständig";
        try
        {
            await using (var file = new FileStream(unfinished, FileMode.Create, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
            {
                long position = 0;
                await foreach (var block in content.WithCancellation(cancellationToken))
                {
                    if (block.Span.ContainsAnyExcept((byte)0)) await RandomAccess.WriteAsync(file.SafeFileHandle, block, position, cancellationToken);
                    position += block.Length;
                    advanced(position);
                }
                if (position != length) throw new RepositoryDamagedException($"Es fehlt ein Teil des Inhalts ({RunFormat.Count(position)} von {RunFormat.Count(length)} Byte).");
                file.SetLength(length);
                file.Flush(flushToDisk: true);
            }
            File.Move(unfinished, path);
        }
        catch
        {
            try { File.Delete(unfinished); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the first error counts */ }
            throw;
        }
    }

    /// <summary>A line every ten seconds, apart from the result.</summary>
    private sealed class Progress(TextWriter error) : IProgress<RestoreProgress>
    {
        private long _reported = Environment.TickCount64;

        public void Report(RestoreProgress value)
        {
            if (Environment.TickCount64 - _reported < 10_000) return;
            _reported = Environment.TickCount64;
            error.WriteLine($"… {RunFormat.Bytes(value.Bytes)} von {RunFormat.Bytes(value.TotalBytes)}  {value.Current}");
        }
    }
}
