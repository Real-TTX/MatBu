using System.Collections.Concurrent;
using System.Text.Json;
using MatBu.Models;

namespace MatBu.Services.Repository;

/// <summary>Where a repository lies, as the computer that has direct access to it sees it. Travels to a Secondary; password and key are never logged.</summary>
public sealed record RepositoryTarget
{
    public ObjectKind Kind { get; init; }
    public string Location { get; init; } = "";
    public string? Username { get; init; }
    public string? Password { get; init; }
    /// <summary>The name a new repository gets.</summary>
    public string Name { get; init; } = "";
    /// <summary>Everything there is encrypted: what is readable there is refused, and without the key nothing happens at all.</summary>
    public bool Encrypted { get; init; }
    /// <summary>The recovery key of an encrypted repository. A Secondary has it only in its memory: often it runs on the very computer the repository must be safe from.</summary>
    public string? Key { get; init; }

    /// <summary>Null when the repository is not encrypted.</summary>
    public RepositoryKey? ReadKey()
    {
        if (string.IsNullOrEmpty(Key)) return Encrypted ? throw new RepositoryKeyException($"Der Schlüssel zum verschlüsselten Repository in '{Location}' fehlt.") : null;
        try { return RepositoryKey.Parse(Key); }
        catch (FormatException) { throw new RepositoryKeyException($"Der Schlüssel zum Repository in '{Location}' ist unvollständig angekommen."); }
    }

    public override string ToString() => $"{Kind} {Location}";
}

public enum RepositoryOpenMode
{
    /// <summary>Only a repository that is already there.</summary>
    Existing,
    /// <summary>A backup: the first one creates the repository.</summary>
    CreateIfNew,
    /// <summary>Somebody decided that this MatBu works here from now on (another one did before, or the repository was moved).</summary>
    TakeOver
}

/// <summary>
/// All repositories this process works on: one engine per place, opened at the first use and kept. It remembers which repository lies where
/// ("places.json"), so a share that is not mounted is an error and never a new, empty repository, and so a copy of a repository is not mistaken for the original.
/// </summary>
public sealed class RepositoryHost(string dataPath, string instanceName, Func<RepositoryTarget, IRepositoryStorage> createStorage, ILoggerFactory loggers, Func<RepositoryOptions, RepositoryOptions>? adjust = null) : IAsyncDisposable, IDisposable
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly string _folder = Path.Combine(dataPath, "repositories");
    private readonly ConcurrentDictionary<string, Place> _places = new();
    private readonly Lock _file = new();
    private readonly ILogger _logger = loggers.CreateLogger<RepositoryHost>();
    private volatile bool _disposed;

    private sealed class Place
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public volatile RepositoryEngine? Engine;
        public string Credential = "";
    }

    private sealed record KnownPlace
    {
        public string RepositoryId { get; init; } = "";
        public string Location { get; init; } = "";
    }

    /// <summary>The engine of the repository at this place, opened if necessary.</summary>
    public async Task<RepositoryEngine> OpenAsync(RepositoryTarget target, RepositoryOpenMode mode, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = KeyOf(target);
        var place = _places.GetOrAdd(key, _ => new Place());
        var credential = target.Username + "\n" + target.Password;
        // Also for one that is open already: whoever asks without the key gets nothing.
        var repositoryKey = target.ReadKey();
        if (mode != RepositoryOpenMode.TakeOver && place.Engine is { IsIndexLost: false } open && place.Credential == credential) return Checked(open);

        await place.Gate.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (place.Engine is { } engine)
            {
                // New credentials take effect once no run uses the old ones any more. Without its index nobody can work with the engine, so there is nobody to wait for.
                if (!engine.IsIndexLost)
                {
                    if (mode != RepositoryOpenMode.TakeOver && (place.Credential == credential || engine.IsBusy)) return Checked(engine);
                    if (engine.IsBusy) throw new RepositoryException("Das Repository wird gerade benutzt. Bitte warten, bis der laufende Job fertig ist.");
                }
                place.Engine = null;
                await engine.DisposeAsync();
            }
            place.Engine = await OpenEngineAsync(key, target, repositoryKey, mode, cancellationToken);
            place.Credential = credential;
            return place.Engine;
        }
        finally { place.Gate.Release(); }

        RepositoryEngine Checked(RepositoryEngine engine)
        {
            RepositoryEngine.RequireKey(engine.Description, repositoryKey, target.Location);
            return engine;
        }
    }

    public async Task<IRepositorySession> OpenSessionAsync(RepositoryTarget target, SessionRequest request, CancellationToken cancellationToken)
    {
        var mode = request.Purpose == SessionPurpose.Backup ? RepositoryOpenMode.CreateIfNew : RepositoryOpenMode.Existing;
        var engine = await OpenAsync(target, mode, cancellationToken);
        try { return await engine.OpenSessionAsync(request, cancellationToken); }
        catch (RepositorySessionLostException) when (engine.IsIndexLost) { return await (await OpenAsync(target, mode, cancellationToken)).OpenSessionAsync(request, cancellationToken); }
    }

    /// <summary>The place no longer has a repository, and that is intended: the next backup there starts a new one.</summary>
    public async Task ForgetAsync(RepositoryTarget target, CancellationToken cancellationToken)
    {
        var key = KeyOf(target);
        var place = _places.GetOrAdd(key, _ => new Place());
        await place.Gate.WaitAsync(cancellationToken);
        try
        {
            if (place.Engine is { IsBusy: true }) throw new RepositoryException("Das Repository wird gerade benutzt. Bitte warten, bis der laufende Job fertig ist.");
            if (place.Engine is { } engine) await engine.DisposeAsync();
            place.Engine = null;
            Change(known => known.Remove(key));
        }
        finally { place.Gate.Release(); }
    }

    private async Task<RepositoryEngine> OpenEngineAsync(string key, RepositoryTarget target, RepositoryKey? repositoryKey, RepositoryOpenMode mode, CancellationToken cancellationToken)
    {
        var storage = createStorage(target);
        var known = ReadPlaces();
        var knownHere = known.GetValueOrDefault(key);
        if (!await storage.TargetExistsAsync(cancellationToken))
            throw new RepositoryNotFoundException($"Das Ziel '{target.Location}' ist nicht erreichbar oder der Ordner fehlt. Ist die Freigabe eingehängt?");

        var description = await RepositoryEngine.DescribeAsync(storage, cancellationToken);
        // Before anything else about it is said: only with the right key does the rest matter.
        if (description is not null) RepositoryEngine.RequireKey(description, repositoryKey, target.Location);
        if (description is null)
        {
            if (knownHere is not null)
                throw new RepositoryNotFoundException($"In '{target.Location}' lag ein Repository, jetzt fehlt es. Ist die richtige Freigabe eingehängt? Wenn es absichtlich gelöscht wurde, auf der Seite des Repositorys neu anfangen.");
            if (mode != RepositoryOpenMode.CreateIfNew) throw new RepositoryNotFoundException($"In '{target.Location}' liegt noch kein Repository.");
            description = await RepositoryEngine.CreateAsync(storage, target.Name, DateTimeOffset.UtcNow, cancellationToken, repositoryKey);
            _logger.LogInformation("Created repository {Repository} in {Location}", description.Id, target.Location);
        }
        else if (knownHere is not null && knownHere.RepositoryId != description.Id && mode != RepositoryOpenMode.TakeOver)
        {
            throw new RepositoryOwnershipException($"In '{target.Location}' liegt jetzt ein anderes Repository als bisher. Wenn das so gewollt ist, das Repository übernehmen.");
        }

        // The index says which blocks lie at the target, so two places must never share one: what is at one of them may be missing at the other.
        foreach (var (otherKey, other) in known.Where(item => item.Key != key && item.Value.RepositoryId == description.Id))
        {
            if (_places.TryGetValue(otherKey, out var open) && open.Engine is not null)
                throw new RepositoryOwnershipException($"Dieses Repository ist bereits unter '{other.Location}' geöffnet. Ist es derselbe Speicher, bitte überall denselben Pfad verwenden; ist es eine Kopie, darf nur eines von beiden benutzt werden.");
            if (mode != RepositoryOpenMode.TakeOver)
                throw new RepositoryOwnershipException($"Dieses Repository lag bisher unter '{other.Location}'. Wurde es hierher verschoben, das Repository übernehmen; eine Kopie darf nicht neben dem Original benutzt werden.");
        }

        var options = new RepositoryOptions
        {
            DataFolder = Path.Combine(_folder, description.Id),
            InstanceId = ReadInstanceId(),
            InstanceName = instanceName,
            Name = target.Name,
            TakeOver = mode == RepositoryOpenMode.TakeOver,
            Key = repositoryKey
        };
        var engine = await RepositoryEngine.OpenAsync(storage, description, adjust?.Invoke(options) ?? options, loggers.CreateLogger<RepositoryEngine>(), cancellationToken);
        Change(places =>
        {
            foreach (var moved in places.Where(item => item.Key != key && item.Value.RepositoryId == description.Id).Select(item => item.Key).ToList()) places.Remove(moved);
            places[key] = new KnownPlace { RepositoryId = description.Id, Location = target.Location };
        });
        return engine;
    }

    /// <summary>The same place written differently must give the same key, or two engines would work on one repository.</summary>
    internal static string KeyOf(RepositoryTarget target)
    {
        switch (target.Kind)
        {
            case ObjectKind.LocalFolder:
                var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.Location));
                return "local:" + (PathComparison == StringComparison.OrdinalIgnoreCase ? path.ToLowerInvariant() : path);
            case ObjectKind.Smb:
                var parts = target.Location.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                return "smb:" + string.Join('/', parts).ToLowerInvariant();
            default:
                throw new RepositoryException("Ein Repository kann in einem lokalen Ordner oder auf einer SMB-Freigabe liegen.");
        }
    }

    /// <summary>Made once per data folder. A cloned data folder has the same one; the engine finds that by its start id.</summary>
    private string ReadInstanceId()
    {
        lock (_file)
        {
            Directory.CreateDirectory(_folder);
            var path = Path.Combine(_folder, "instance-id");
            if (File.Exists(path) && File.ReadAllText(path).Trim() is { Length: 32 } id) return id;
            id = Guid.NewGuid().ToString("N");
            DurableFile.Write(path, id);
            return id;
        }
    }

    private Dictionary<string, KnownPlace> ReadPlaces()
    {
        lock (_file)
        {
            var path = Path.Combine(_folder, "places.json");
            if (!File.Exists(path)) return [];
            try { return RepositoryJson.FromBytes<Dictionary<string, KnownPlace>>(File.ReadAllBytes(path)); }
            catch (JsonException ex) { throw new RepositoryException($"Die Datei '{path}' ist beschädigt. Darin steht, welches Repository wo liegt; bitte aus der Sicherung von MatBu wiederherstellen oder löschen.", ex); }
        }
    }

    private void Change(Action<Dictionary<string, KnownPlace>> change)
    {
        lock (_file)
        {
            var places = ReadPlaces();
            change(places);
            Directory.CreateDirectory(_folder);
            DurableFile.Write(Path.Combine(_folder, "places.json"), RepositoryJson.ToBytes(places));
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        foreach (var place in _places.Values)
        {
            await place.Gate.WaitAsync();
            try { if (place.Engine is { } engine) await engine.DisposeAsync(); }
            catch (Exception ex) { _logger.LogWarning(ex, "A repository could not be closed cleanly"); }
            finally { place.Engine = null; place.Gate.Release(); }
        }
    }
}
