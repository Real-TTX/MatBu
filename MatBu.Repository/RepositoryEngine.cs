using System.Security.Cryptography;
using System.Text;

namespace MatBu.Services.Repository;

public sealed record RepositoryOptions
{
    /// <summary>The folder of this repository on this computer (index, cache of manifests). Everything in it can be rebuilt.</summary>
    public required string DataFolder { get; init; }
    /// <summary>The MatBu that works on the repository; stays the same over restarts.</summary>
    public required string InstanceId { get; init; }
    public string InstanceName { get; init; } = "";
    /// <summary>The name a new repository gets.</summary>
    public string Name { get; init; } = "";
    /// <summary>Another MatBu has worked here last: take the repository over instead of refusing.</summary>
    public bool TakeOver { get; init; }
    /// <summary>Only look (command line, reading in): nothing is written to the target.</summary>
    public bool ReadOnly { get; init; }
    /// <summary>False when a repository is known to have been here: a missing one is then an error, never an empty new one.</summary>
    public bool AllowCreate { get; init; } = true;
    /// <summary>The key of an encrypted repository; null for one that is not.</summary>
    public RepositoryKey? Key { get; init; }
    /// <summary>How long a write to a target that does not answer is repeated.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromMinutes(10);
    public TimeSpan FirstRetryDelay { get; init; } = TimeSpan.FromSeconds(2);
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    internal PackMemory PackMemory { get; init; } = PackMemory.Shared;
}

/// <summary>
/// The store of one repository: exactly one per repository and process, shared by every session. It collects blocks in packs, writes them, remembers where
/// they lie and makes versions out of them.
/// <para>The order that keeps data safe: pack written → read back and compared → named → index; only when every block a version names lies in such a pack
/// is the version file written, by the same rule. A crash at any point leaves at most packs nobody needs. No finished file is ever changed.</para>
/// <para>Two locks: <c>_gate</c> (short, in memory) decides whether a block is there, <c>_exclusive</c> (long) lets only one of commit, deletion, cleanup and
/// comparison with the target run at a time, so nothing disappears between the check of a version and its file.</para>
/// </summary>
public sealed partial class RepositoryEngine : IAsyncDisposable
{
    private const int PacksInWriting = 2;
    private static readonly int ReadAnswerLimit = (int)Math.Min(8L * 1024 * 1024, MemoryShare.Available / 32);
    private const int MaximumSnapshotFile = 256 * 1024 * 1024;
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromHours(1);

    private readonly IRepositoryStorage _storage;
    private readonly RepositoryOptions _options;
    private readonly ILogger _logger;
    private readonly RepositoryIndex _index;
    private readonly MetadataCache _cache;
    private readonly FileStream _dataLock;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _exclusive = new(1, 1);
    private readonly SemaphoreSlim _writerSlots = new(PacksInWriting, PacksInWriting);
    private readonly Dictionary<ChunkKind, PackBuilder> _open = [];
    private readonly Dictionary<PackBuilder, Task> _writing = [];
    private readonly HashSet<Session> _sessions = [];
    private readonly CancellationTokenSource _closing = new();
    private readonly string _startId = Guid.NewGuid().ToString("N");
    private RepositoryDescription _description = new();
    private RepositoryOwner? _owner;
    private DateTimeOffset _lastReconcile = DateTimeOffset.MinValue;
    private long _reconciledAtLoss;
    private long _survivedErrors;
    // Under _gate: packs whose file is being written (how often), and packs whose old file is being taken away.
    private readonly Dictionary<ChunkId, int> _storing = [];
    private readonly Dictionary<ChunkId, TaskCompletionSource> _removing = [];
    // Packs of which nothing can be read, not even what they hold. They stay where they are, and the next check asks for them again.
    private readonly HashSet<ChunkId> _unreadablePacks = [];
    // Notes at the target that cannot be read: nobody waits for them a second time.
    private readonly HashSet<string> _unreadableMarks = [];
    // Notes that are on their way to the target.
    private readonly HashSet<string> _marksInWork = [];
    private volatile bool _disposed;
    private volatile bool _isIndexLost;
    private (DateTimeOffset At, StorageSpace? Space) _space;

    private RepositoryEngine(IRepositoryStorage storage, RepositoryOptions options, ILogger logger, RepositoryIndex index, FileStream dataLock)
    {
        _storage = storage;
        _options = options;
        _logger = logger;
        _index = index;
        _dataLock = dataLock;
        _cache = new MetadataCache(Path.Combine(options.DataFolder, "metadata"), seal: options.Key is { } key ? new LocalSeal(key) : null);
    }

    public string RepositoryId => _description.Id;
    public bool IsEncrypted => _description.Encryption is not null;
    public RepositoryDescription Description => _description;
    public string Location => _storage.Location;
    public int SessionCount { get { lock (_gate) return _sessions.Count; } }
    /// <summary>The index turned out to be damaged: this engine is of no use any more, and opening the repository again builds a new one from the target.</summary>
    public bool IsIndexLost => _isIndexLost;
    /// <summary>
    /// Somebody works with the repository. The session the questions of Proxmox hosts are answered through does not count: they ask every few seconds, so it is almost
    /// always there, and it is opened again when it is lost.
    /// </summary>
    public bool IsBusy { get { lock (_gate) return _sessions.Any(session => session.Request is not { Purpose: SessionPurpose.Manage, Quick: true }); } }

    // ---- Opening ------------------------------------------------------------------------------------------------------------------

    /// <summary>Reads "repository.json" without opening the repository; null when there is none.</summary>
    public static async Task<RepositoryDescription?> DescribeAsync(IRepositoryStorage storage, CancellationToken cancellationToken)
    {
        var file = await storage.ReadFileAsync("repository.json", 64 * 1024, cancellationToken);
        if (file is null) return null;
        RepositoryDescription description;
        try { description = RepositoryJson.FromBytes<RepositoryDescription>(file); }
        catch (System.Text.Json.JsonException ex) { throw new RepositoryException($"'{storage.Location}/repository.json' ist beschädigt.", ex); }
        if (description.Format != RepositoryDescription.FormatName || description.Id.Length != 32) throw new RepositoryException($"In '{storage.Location}' liegt kein Repository von MatBu.");
        if (description.MinReaderVersion > (description.Encryption is null ? RepositoryDescription.CurrentVersion : RepositoryDescription.EncryptedVersion) ||
            description.Chunker != FastCdc.Name || description.Encryption is { Method: not RepositoryEncryption.AesGcm })
            throw new RepositoryException("Dieses Repository wurde von einer neueren MatBu-Version angelegt. Bitte MatBu aktualisieren.");
        return description;
    }

    /// <summary>Creates "repository.json" and the note for people who find the folder one day. With a key everything else in the repository is encrypted.</summary>
    public static async Task<RepositoryDescription> CreateAsync(IRepositoryStorage storage, string name, DateTimeOffset now, CancellationToken cancellationToken, RepositoryKey? key = null)
    {
        await RequireNothingForeignAsync(storage, key, cancellationToken);
        var description = new RepositoryDescription { Id = Guid.NewGuid().ToString("N"), Name = name, CreatedUtc = now };
        if (key is not null)
            description = description with { FormatVersion = RepositoryDescription.EncryptedVersion, MinReaderVersion = RepositoryDescription.EncryptedVersion, Encryption = new RepositoryEncryption { KeyId = key.Id } };
        await WriteSmallAsync(storage, "LIESMICH.txt", Encoding.UTF8.GetBytes(key is null ? ReadMe : ReadMe + ReadMeEncrypted), cancellationToken);
        await WriteSmallAsync(storage, "repository.json", RepositoryJson.ToBytes(description), cancellationToken);
        return description;
    }

    /// <summary>
    /// "repository.json" may be gone while everything else is still there. A new one beside encrypted files would say nothing of the key they need, or name another one, and
    /// without a key they would look damaged. Those the key opens are taken in like readable ones. A few files are enough to know.
    /// </summary>
    private static async Task RequireNothingForeignAsync(IRepositoryStorage storage, RepositoryKey? key, CancellationToken cancellationToken)
    {
        const int enough = 8;
        var samples = (await storage.ListAsync("snapshots", cancellationToken)).Where(file => !file.IsFolder && SnapshotName().IsMatch(file.Name)).Take(enough / 2).Select(file => "snapshots/" + file.Name).ToList();
        foreach (var folder in (await storage.ListAsync("packs", cancellationToken)).Where(folder => folder.IsFolder && folder.Name.Length == 2))
        {
            if (samples.Count >= enough) break;
            samples.AddRange((await storage.ListAsync("packs/" + folder.Name, cancellationToken)).Where(file => !file.IsFolder && PackName().IsMatch(file.Name)).Take(enough - samples.Count).Select(file => $"packs/{folder.Name}/{file.Name}"));
        }

        var isEncrypted = false;
        foreach (var path in samples)
        {
            if (!await EncryptedFile.IsOneAsync(storage, path, cancellationToken)) continue;
            isEncrypted = true;
            if (key is null) break;
            // One of them may be damaged.
            try { await new EncryptedRepositoryStorage(storage, key).ReadRangeAsync(path, 0, new byte[1], cancellationToken); return; }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FileNotFoundException) { }
        }
        if (isEncrypted) throw new RepositoryException($"In '{storage.Location}' liegen verschlüsselte Sicherungen, aber die Datei „repository.json“ fehlt. Es wurde nichts verändert. Bitte diese Datei wiederherstellen.");
        if (key is not null && samples.Count > 0) throw PlainInstead(storage.Location);
    }

    private static RepositoryKeyException PlainInstead(string location) =>
        new($"In '{location}' liegt ein Repository ohne Verschlüsselung, das Ziel soll aber verschlüsselt sein. Es wurde nichts geschrieben. Bitte einen leeren Ordner als Ziel nehmen.");

    public static async Task<RepositoryEngine> OpenAsync(IRepositoryStorage storage, RepositoryDescription description, RepositoryOptions options, ILogger logger, CancellationToken cancellationToken)
    {
        RequireKey(description, options.Key, storage.Location);
        if (options.Key is { } key) storage = new EncryptedRepositoryStorage(storage, key);
        Directory.CreateDirectory(options.DataFolder);
        try { return await OpenOnceAsync(storage, description, options, logger, cancellationToken); }
        catch (Exception ex) when (RepositoryIndex.IsDamage(ex))
        {
            logger.LogWarning(ex, "The index of repository {Repository} is damaged and is built again from the target", description.Id);
            RepositoryIndex.MarkDamaged(IndexPathOf(options));
            return await OpenOnceAsync(storage, description, options, logger, cancellationToken);
        }
    }

    /// <summary>
    /// Whether this is the key of the repository, before anything in it is looked at: with another one every file would look damaged. No key for a repository that is
    /// not encrypted, so nobody writes readable data to a place that is meant to be secret.
    /// </summary>
    public static void RequireKey(RepositoryDescription description, RepositoryKey? key, string location)
    {
        if (description.Encryption is not { } encryption)
        {
            if (key is not null) throw PlainInstead(location);
            return;
        }
        if (key is null) throw new RepositoryKeyException($"Das Repository in '{location}' ist verschlüsselt. Bitte auf seiner Seite den Wiederherstellungsschlüssel eingeben.", encryption.KeyId);
        if (key.Id != encryption.KeyId) throw new RepositoryKeyException($"Der Schlüssel passt nicht zum Repository in '{location}'. Es wurde nichts verändert.", encryption.KeyId);
    }

    private static string IndexPathOf(RepositoryOptions options) => Path.Combine(options.DataFolder, "index.db");

    private static async Task<RepositoryEngine> OpenOnceAsync(IRepositoryStorage storage, RepositoryDescription description, RepositoryOptions options, ILogger logger, CancellationToken cancellationToken)
    {
        FileStream dataLock;
        try { dataLock = new FileStream(Path.Combine(options.DataFolder, "engine.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new RepositoryException("Dieses Repository ist bereits in einem anderen MatBu-Prozess auf diesem Computer geöffnet.", ex); }

        RepositoryIndex index;
        try { index = RepositoryIndex.Open(IndexPathOf(options), options.Key is { } key ? new LocalSeal(key) : null); }
        catch
        {
            dataLock.Dispose();
            throw;
        }

        var engine = new RepositoryEngine(storage, options, logger, index, dataLock) { _description = description };
        try
        {
            if (index.GetMeta("repository") is { } known && known != description.Id) throw new RepositoryException("Der lokale Index gehört zu einem anderen Repository.");
            index.SetMeta("repository", description.Id);
            await engine.BecomeOwnerAsync(cancellationToken);
            if (!options.ReadOnly) await engine.RemoveUnfinishedFilesAsync(cancellationToken);
            await engine.ReconcileAsync(cancellationToken);
            return engine;
        }
        catch (Exception ex)
        {
            // With a damaged index it is tried once more, with the same storage.
            await engine.CloseAsync(withStorage: !RepositoryIndex.IsDamage(ex));
            throw;
        }
    }

    /// <summary>
    /// SQLite notices a damaged page only when it is read, maybe in the middle of a backup. Then everything that is open ends, and the next one who opens the
    /// repository builds the index again; otherwise every run would fail at the same place.
    /// </summary>
    private async Task<T> WatchIndexAsync<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (Exception ex) when (RepositoryIndex.IsDamage(ex)) { throw LoseIndex(ex); }
        // Closed while this was at work: what a closed index answers says nothing to anybody.
        catch (Exception ex) when (_disposed && ex is not (OperationCanceledException or RepositoryException)) { throw Closed(ex); }
    }

    private RepositorySessionLostException Closed(Exception? exception = null) =>
        new(_isIndexLost ? "Der Index des Repositorys ist beschädigt und wird jetzt neu aufgebaut. Bitte noch einmal versuchen." : "MatBu wird beendet.", exception);

    /// <summary>
    /// Waits for <c>_exclusive</c>. An engine whose index is lost is closed while others still work with it; whoever waits here then, for example between two parts of the
    /// cleanup, must not wait for ever.
    /// </summary>
    private async Task EnterAsync(CancellationToken cancellationToken)
    {
        await _exclusive.WaitAsync(cancellationToken);
        if (!_disposed) return;
        _exclusive.Release();
        throw Closed();
    }

    private RepositorySessionLostException LoseIndex(Exception exception)
    {
        RepositorySessionLostException lost;
        lock (_gate)
        {
            if (!_isIndexLost)
            {
                _logger.LogError(exception, "The index of repository {Repository} is damaged; it is built again when the repository is opened the next time", Location);
                _isIndexLost = true;
                try { RepositoryIndex.MarkDamaged(IndexPathOf(_options)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _logger.LogWarning(ex, "The damaged index of repository {Repository} could not be marked", Location); }
            }
            lost = Closed(exception);
            foreach (var session in _sessions) session.Fail(lost);
        }
        return lost;
    }

    private async Task BecomeOwnerAsync(CancellationToken cancellationToken)
    {
        if (_options.ReadOnly) return;
        var latest = await FindOwnerAsync(cancellationToken);
        if (latest is not null && latest.InstanceId != _options.InstanceId && !_options.TakeOver)
            throw new RepositoryOwnershipException(
                $"Dieses Repository gehört zu MatBu „{latest.InstanceName}“ (zuletzt geöffnet {latest.OpenedUtc:dd.MM.yyyy HH:mm} UTC). Zwei MatBu dürfen nicht gleichzeitig hineinschreiben. Wenn das andere nicht mehr läuft, das Repository übernehmen.");
        _owner = new RepositoryOwner
        {
            Epoch = (latest?.Epoch ?? 0) + 1,
            InstanceId = _options.InstanceId,
            InstanceName = _options.InstanceName,
            StartId = _startId,
            OpenedUtc = Now
        };
        // Written down first: whoever is interrupted here is the owner the next time and would not know any more.
        if (latest is not null && latest.InstanceId != _options.InstanceId) _index.SetMeta(TakenOver, "yes");
        await WriteSmallAsync(_storage, $"owner/{_owner.Epoch:D8}-{_startId}.json", RepositoryJson.ToBytes(_owner), cancellationToken);
        await EnsureOwnerAsync(cancellationToken);
        foreach (var entry in await _storage.ListAsync("owner", cancellationToken))
            if (EpochOf(entry.Name) is { } epoch && epoch < _owner.Epoch - 5) await _storage.DeleteFileAsync("owner/" + entry.Name, cancellationToken);
    }

    /// <summary>Before every version, deletion and cleanup: nobody else may have opened the repository since.</summary>
    private async Task EnsureOwnerAsync(CancellationToken cancellationToken)
    {
        if (_options.ReadOnly || _owner is null) throw new RepositoryException("Das Repository ist nur zum Lesen geöffnet.");
        var latest = await FindOwnerAsync(cancellationToken) ?? throw new RepositoryNotFoundException($"Das Repository in '{Location}' ist nicht mehr da. Ist die Freigabe eingehängt?");
        if (latest.StartId == _startId) return;
        throw new RepositoryOwnershipException(latest.InstanceId == _options.InstanceId
            ? "Eine zweite Kopie dieses MatBu (gleiche Kennung, z. B. eine geklonte VM) hat das Repository geöffnet. Diese hier schreibt nicht mehr hinein. Bitte eine der beiden beenden und die andere neu starten."
            : $"MatBu „{latest.InstanceName}“ hat dieses Repository übernommen. Diese Instanz schreibt nicht mehr hinein.");
    }

    private async Task<RepositoryOwner?> FindOwnerAsync(CancellationToken cancellationToken)
    {
        var files = (await _storage.ListAsync("owner", cancellationToken)).Where(entry => EpochOf(entry.Name) is not null).OrderByDescending(entry => entry.Name, StringComparer.Ordinal);
        foreach (var entry in files)
        {
            try { if (await _storage.ReadFileAsync("owner/" + entry.Name, 64 * 1024, cancellationToken) is { } content) return RepositoryJson.FromBytes<RepositoryOwner>(content); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidDataException { InnerException: not null }) { _logger.LogWarning("Unreadable owner file {File} in {Repository}", entry.Name, Location); }
        }
        return null;
    }

    private static long? EpochOf(string name) =>
        name.Length > 9 && name[8] == '-' && name.EndsWith(".json", StringComparison.Ordinal) && long.TryParse(name.AsSpan(0, 8), out var epoch) ? epoch : null;

    private async Task RemoveUnfinishedFilesAsync(CancellationToken cancellationToken)
    {
        // Nobody else writes here (BecomeOwnerAsync), so whatever lies in "incoming" is left over from a crash.
        foreach (var entry in await _storage.ListAsync("incoming", cancellationToken))
            if (!entry.IsFolder && entry.Name.EndsWith(".partial", StringComparison.Ordinal)) await _storage.DeleteFileAsync("incoming/" + entry.Name, cancellationToken);
    }

    // ---- Blocks -------------------------------------------------------------------------------------------------------------------

    private bool[] FindMissing(Session session, IReadOnlyList<ChunkId> ids)
    {
        var missing = new bool[ids.Count];
        var today = Today;
        lock (_gate)
        {
            session.ThrowIfUnusable();
            session.RememberRun();
            var owned = FindOwned(session, ids);
            for (var index = 0; index < ids.Count; index++) missing[index] = owned is { } mine && !mine[index] || !IsPresent(session, ids[index], today);
        }
        return missing;
    }

    /// <summary>Under <c>_gate</c>. Whoever hears "present" relies on it: the pack is touched, or the session waits for it with the others.</summary>
    private bool IsPresent(Session session, ChunkId id, int today)
    {
        if (FindPending(id) is { } pending)
        {
            pending.Contributors.Add(session);
            // Just finished: it stands in the index since an earlier moment already.
            if (_index.Find(id) is { } finished) _index.Touch(finished.Pack.No, today);
            return true;
        }
        if (_index.Find(id) is not { } found || found.Pack.State != PackState.Ok) return false;
        _index.Touch(found.Pack.No, today);
        return true;
    }

    private PackBuilder? FindPending(ChunkId id) => _open.Values.FirstOrDefault(pack => pack.Contains(id)) ?? _writing.Keys.FirstOrDefault(pack => pack.Contains(id));

    private async Task<long> PutAsync(Session session, IReadOnlyList<StoredChunk> chunks, bool verify, CancellationToken cancellationToken)
    {
        if (_options.ReadOnly) throw new RepositoryException("Das Repository ist nur zum Lesen geöffnet.");
        if (session.Request.Owner.Length > 0) return await PutOwnedAsync(session, chunks, cancellationToken);
        long added = 0;
        var today = Today;
        foreach (var chunk in chunks)
        {
            if (verify) ChunkCodec.Verify(chunk);
            if (await StoreAsync(session, chunk, today, cancellationToken)) added += chunk.Data.Length;
        }
        return added;
    }

    /// <summary>
    /// False when the block is there already. As long as packs are being written, a block waits until there is memory for it, so a slow target never fills it. When none is, it is
    /// taken in any case: only a full pack gives memory back.
    /// </summary>
    private async Task<bool> StoreAsync(Session session, StoredChunk chunk, int today, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task[] writing;
            lock (_gate)
            {
                session.ThrowIfUnusable();
                session.RememberRun();
                if (IsPresent(session, chunk.Id, today)) return false;
                if (_options.PackMemory.HasRoomFor(chunk.Data.Length, _writing.Count))
                {
                    if (!_open.TryGetValue(chunk.Kind, out var pack)) _open.Add(chunk.Kind, pack = new PackBuilder(chunk.Kind, _options.PackMemory));
                    pack.Add(chunk);
                    pack.Contributors.Add(session);
                    if (pack.IsFull) Seal(pack);
                    return true;
                }
                writing = [.. _writing.Values];
            }
            await Task.WhenAny(writing).WaitAsync(cancellationToken);
        }
    }

    /// <summary>Under <c>_gate</c>: nothing more goes into the pack, and it is written in the background.</summary>
    private void Seal(PackBuilder pack)
    {
        _open.Remove(pack.Kind);
        _writing.Add(pack, Task.Run(() => WritePackAsync(pack)));
    }

    /// <summary>
    /// Under <c>_gate</c>, after a session has ended. What a run that was cancelled leaves half filled is written like any other pack: the next attempt finds its blocks, and
    /// the memory is free again.
    /// </summary>
    private void SealAbandoned()
    {
        if (_disposed) return;
        foreach (var pack in _open.Values.Where(pack => !_sessions.Overlaps(pack.Contributors.OfType<Session>())).ToList()) Seal(pack);
    }

    /// <summary>Under <c>_gate</c>: nobody looks for a block in this pack any more.</summary>
    private void Release(PackBuilder pack)
    {
        _writing.Remove(pack);
        pack.Dispose();
    }

    private async Task WritePackAsync(PackBuilder pack)
    {
        try
        {
            await _writerSlots.WaitAsync(_closing.Token);
            try
            {
                var content = pack.Finish();
                await BeginStoringAsync(content.Hash, _closing.Token);
                try
                {
                    await StorePackAsync(content, _closing.Token);
                    _index.AddPack(content.Hash, pack.Kind, content.Length, pack.Entries, Now);
                }
                finally { EndStoring(content.Hash); }
            }
            finally { _writerSlots.Release(); }
            lock (_gate) Release(pack);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "A pack of repository {Repository} could not be written", Location);
            if (RepositoryIndex.IsDamage(exception)) LoseIndex(exception);
            lock (_gate)
            {
                Release(pack);
                foreach (var session in pack.Contributors.OfType<Session>()) session.Fail(exception);
            }
        }
    }

    /// <summary>
    /// The name of a pack is its content, so a backup may write the very file that cleanup is just taking away. Either it waits until the old file is gone, or
    /// cleanup sees that the pack is being written and leaves it alone.
    /// </summary>
    private async Task BeginStoringAsync(ChunkId id, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task removed;
            lock (_gate)
            {
                if (!_removing.TryGetValue(id, out var removing))
                {
                    _storing[id] = _storing.GetValueOrDefault(id) + 1;
                    return;
                }
                removed = removing.Task;
            }
            await removed.WaitAsync(cancellationToken);
        }
    }

    private void EndStoring(ChunkId id)
    {
        lock (_gate)
            if (--_storing[id] == 0) _storing.Remove(id);
    }

    private async Task StorePackAsync(FileContent content, CancellationToken cancellationToken, bool mayUseReserve = false)
    {
        await EnsureSpaceAsync(content.Length, mayUseReserve, cancellationToken);
        await RetryAsync(() => _storage.WriteAsync(PackInfo.PathOf(content.Hash), content, TrashPath($"{content.Hash}.damaged"), cancellationToken), cancellationToken);
    }

    /// <summary>The session's blocks are at the target, or the session has failed.</summary>
    private async Task FlushAsync(Session session, CancellationToken cancellationToken)
    {
        Task[] writing;
        lock (_gate)
        {
            session.ThrowIfUnusable();
            foreach (var pack in _open.Values.Where(pack => pack.Contributors.Contains(session)).ToList()) Seal(pack);
            writing = [.. _writing.Where(pair => pair.Key.Contributors.Contains(session)).Select(pair => pair.Value)];
        }
        await Task.WhenAll(writing).WaitAsync(cancellationToken);
        lock (_gate) session.ThrowIfUnusable();
        _index.SaveTouches();
    }

    private async Task<IReadOnlyList<StoredChunk>> ReadAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return await ReadOnceAsync(ids, cancellationToken); }
            // Cleanup has written the pack anew between the look into the index and the read; the index now names the new place.
            catch (PackReplacedException) when (attempt < 5) { }
        }
    }

    private sealed class PackReplacedException() : IOException("Der Block wurde gerade umgelagert.");

    private async Task<IReadOnlyList<StoredChunk>> ReadOnceAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken)
    {
        // As many of the blocks, in their order, as fit in one answer.
        var result = new List<StoredChunk?>();
        var wanted = new List<(int Position, ChunkId Id, ChunkLocation Location, PackInfo Pack)>();
        long bytes = 0;
        foreach (var id in ids)
        {
            StoredChunk? chunk;
            (ChunkLocation Location, PackInfo Pack)? found = null;
            lock (_gate)
            {
                chunk = FindPending(id)?.Read(id);
                if (chunk is null) found = _index.Find(id);
            }
            chunk ??= found is { Pack.Kind: ChunkKind.Metadata } ? _cache.TryGet(id) : null;
            if (chunk is null && found is null) throw new RepositoryDamagedException($"Im Repository fehlt der Block {id}.", [id]);
            var length = chunk?.Data.Length ?? found!.Value.Location.StoredLength;
            if (result.Count > 0 && bytes + length > ReadAnswerLimit) break;
            bytes += length;
            if (chunk is null) wanted.Add((result.Count, id, found!.Value.Location, found.Value.Pack));
            result.Add(chunk);
        }

        foreach (var pack in wanted.GroupBy(item => item.Pack.No))
        {
            var items = pack.OrderBy(item => item.Location.Offset).ToList();
            var isOneByOne = false;
            for (var start = 0; start < items.Count;)
            {
                // Neighbours are read in one go.
                var end = start;
                var from = items[start].Location.Offset;
                var to = End(items[start].Location);
                while (!isOneByOne && end + 1 < items.Count && items[end + 1].Location.Offset - to <= 64 * 1024 && End(items[end + 1].Location) - from <= 2 * ReadAnswerLimit) to = Math.Max(to, End(items[++end].Location));
                var buffer = new byte[to - from];
                try { await ReadPackAsync(items[start].Pack, from, buffer, items[start].Id, cancellationToken); }
                catch (RepositoryDamagedException) when (end > start)
                {
                    // Which of them it is, and whether it is one of them at all and not a gap between them.
                    isOneByOne = true;
                    continue;
                }
                for (; start <= end; start++)
                {
                    var (position, id, location, packInfo) = items[start];
                    var record = buffer.AsMemory((int)(location.Offset - from), PackFormat.RecordHeaderLength + location.StoredLength);
                    StoredChunk chunk;
                    try
                    {
                        var header = PackFormat.ReadRecordHeader(record.Span);
                        if (header.Id != id || header.StoredLength != location.StoredLength) throw new InvalidDataException("Der Block liegt nicht dort, wo er liegen soll.");
                        chunk = new StoredChunk(id, header.Kind, header.Encoding, header.RawLength, record[PackFormat.RecordHeaderLength..]);
                    }
                    catch (InvalidDataException ex)
                    {
                        MarkPack(packInfo, PackState.Damaged);
                        throw new RepositoryDamagedException($"Der Block {id} ist im Repository beschädigt: {ex.Message}", [id]);
                    }
                    if (chunk.Kind == ChunkKind.Metadata) _cache.Add(chunk);
                    result[position] = chunk;
                }
            }
        }
        return result!;

        static long End(ChunkLocation location) => location.Offset + PackFormat.RecordHeaderLength + location.StoredLength;
    }

    private async Task ReadPackAsync(PackInfo pack, long offset, Memory<byte> buffer, ChunkId id, CancellationToken cancellationToken)
    {
        try { await ReadTargetFileAsync(async () => { await _storage.ReadRangeAsync(pack.Path, offset, buffer, cancellationToken); return true; }, pack.State != PackState.Ok, cancellationToken); }
        catch (Exception ex) when (ex is FileNotFoundException or EndOfStreamException or InvalidDataException)
        {
            if (_index.FindPack(pack.No) is null) throw new PackReplacedException();
            // Everything looks missing when the share is not mounted; that is no damage.
            await EnsurePresentAsync(cancellationToken);
            MarkPack(pack, ex is FileNotFoundException ? PackState.Missing : PackState.Damaged);
            throw new RepositoryDamagedException($"Der Block {id} {(ex is FileNotFoundException ? "fehlt im Repository" : "ist im Repository nicht lesbar")}: {ex.Message}", [id]);
        }
    }

    /// <summary>
    /// Reads a file at the target. One that does not answer is waited for. When it does answer and still this one file cannot be read (a bad sector), an
    /// <see cref="InvalidDataException"/> with the reason in it says so after about a minute: only that file is damaged, and neither a restore nor a check may end because of it.
    /// </summary>
    private async Task<T> ReadTargetFileAsync<T>(Func<Task<T>> read, bool isKnownAsDamaged, CancellationToken cancellationToken)
    {
        var delay = _options.FirstRetryDelay;
        var hasFailed = false;
        for (var left = isKnownAsDamaged ? 0 : 5; ; left--)
        {
            var isAnswered = true;
            try { return await read(); }
            catch (Exception ex) when ((_storage.IsTransient(ex) || _storage.IsUnreadable(ex)) && !cancellationToken.IsCancellationRequested)
            {
                isAnswered = false;
                hasFailed |= _storage.IsTransient(ex);
                await RetryAsync(() => EnsurePresentAsync(cancellationToken), cancellationToken);
                if (left == 0) throw new InvalidDataException($"Die Datei lässt sich nicht lesen ({ex.Message})", ex);
                _logger.LogWarning("A file of repository {Repository} cannot be read, next try in {Delay}: {Message}", Location, delay, ex.Message);
                await Task.Delay(delay, _options.Clock, cancellationToken);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));
            }
            // One that never goes away says something about this file and nothing about the target; it must not lead to a comparison every time somebody opens the repository.
            finally { if (hasFailed && isAnswered) Interlocked.Increment(ref _survivedErrors); }
        }
    }

    private async Task EnsurePresentAsync(CancellationToken cancellationToken)
    {
        if (await DescribeAsync(_storage, cancellationToken) is not { } description || description.Id != RepositoryId || description.Encryption != _description.Encryption)
            throw new RepositoryNotFoundException($"Das Repository in '{Location}' ist nicht da. Ist die Freigabe eingehängt?");
    }

    /// <summary>The plain content of metadata blocks for the store itself.</summary>
    private async Task<ReadOnlyMemory<byte>> ReadMetadataAsync(ChunkId id, CancellationToken cancellationToken)
    {
        var chunk = (await ReadAsync([id], cancellationToken))[0];
        try { return ChunkCodec.Decode(chunk); }
        catch (InvalidDataException)
        {
            // The copy in the cache may be the damaged one.
            _cache.Remove(id);
            chunk = (await ReadAsync([id], cancellationToken))[0];
            try { return ChunkCodec.Decode(chunk); }
            catch (InvalidDataException ex)
            {
                if (_index.Find(id) is { } found) MarkPack(found.Pack, PackState.Damaged);
                throw new RepositoryDamagedException(ex.Message, [id]);
            }
        }
    }

    private void MarkPack(PackInfo pack, PackState state)
    {
        // Said once and not for every block somebody wants from it.
        if (_index.FindPack(pack.No)?.State != state) _logger.LogError("Pack {Pack} of repository {Repository} is {State}", pack.Id, Location, state);
        lock (_gate) _index.SetPackState(pack.No, state);
    }

    // ---- Versions -----------------------------------------------------------------------------------------------------------------

    private async Task<SnapshotInfo> CommitAsync(Session session, SnapshotDocument snapshot, CancellationToken cancellationToken)
    {
        if (snapshot.Group.Length == 0 || snapshot.Group != session.Request.Group) throw new RepositoryException("Die Version gehört nicht zu dieser Sicherung.");
        snapshot = snapshot with { RunId = session.Request.RunId };
        if (!session.Request.IsCopy) snapshot = snapshot with { Id = "", Imported = false, Owner = session.Request.Owner };
        await FlushAsync(session, cancellationToken);
        await EnterAsync(cancellationToken);
        try
        {
            if (_index.FindSnapshotOfRun(snapshot.Group, snapshot.RunId) is { } completed)
                return _index.Snapshots(snapshot.Group).First(item => item.Info.Id == completed).Info;

            // What the index says may be old: a share that was rolled back or exchanged must not turn into a version that lacks its blocks.
            await ReconcileIfOldAsync(cancellationToken);
            await EnsureOwnerAsync(cancellationToken);

            // One whose file nobody could read here is only a name, and may be sent again.
            if (snapshot.Id.Length > 0 && (!SnapshotId().IsMatch(snapshot.Id) || _index.SnapshotFile(snapshot.Id) is { Length: > 0 }))
                throw new RepositoryException("Die Kennung der kopierten Version ist ungültig oder schon vergeben.");
            var newest = _index.Snapshots(snapshot.Group).FirstOrDefault()?.Info.CreatedUtc;
            // In whole seconds, and never the same one twice in a group: the time says which version is the newest.
            var created = DateTimeOffset.FromUnixTimeSeconds(Now.ToUnixTimeSeconds());
            if (newest >= created) created = newest.Value.AddSeconds(1);
            snapshot = snapshot with
            {
                Id = snapshot.Id.Length > 0 ? snapshot.Id : Guid.NewGuid().ToString("N"),
                RepositoryId = RepositoryId,
                CreatedUtc = snapshot.Imported ? snapshot.CreatedUtc : created
            };
            // A computer may name any block it knows the hash of; in its version count only those it has sent itself.
            var claim = snapshot.Owner.Length == 0 ? null : new OwnerClaim(_index, snapshot.Owner, isProven: session.Request.Owner.Length == 0, Today);
            var packs = await FindPacksAsync(snapshot, seen: null, cancellationToken, claim);
            claim?.Save();
            var file = EncodeSnapshot(snapshot);
            var fileName = FileNameOf(snapshot);
            await RetryAsync(() => WriteSmallAsync(_storage, "snapshots/" + fileName, file, cancellationToken), cancellationToken);
            var info = SnapshotInfo.Of(snapshot);
            _index.AddSnapshot(info, fileName, file, packs, SnapshotState.Ok);
            ForgetRun(snapshot.Group);
            return info;
        }
        finally { _exclusive.Release(); }
    }

    /// <summary>
    /// Every pack the version needs. Throws <see cref="RepositoryDamagedException"/> when one of its blocks is not in an intact pack: such a version must not
    /// be called complete.
    /// </summary>
    private async Task<int[]> FindPacksAsync(SnapshotDocument snapshot, Func<ChunkLocation, bool>? seen, CancellationToken cancellationToken, OwnerClaim? claim = null)
    {
        var (packs, missing, _) = await WalkAsync(snapshot, seen, cancellationToken, claim);
        return missing.Count == 0 ? packs : throw new RepositoryDamagedException($"Der Version fehlen {missing.Count} Blöcke im Repository.", missing);
    }

    /// <summary>
    /// Goes through everything a version names. <paramref name="seen"/> says whether a block was already met: cleanup walks through what versions share only once.
    /// Blocks that are not in an intact pack are reported (the first 10,000). Parts of the manifest and lists are read all the same if anything is left of them;
    /// where that fails nobody knows what lies behind them, and the walk is incomplete.
    /// </summary>
    private async Task<(int[] Packs, IReadOnlyList<ChunkId> Missing, bool IsIncomplete)> WalkAsync(
        SnapshotDocument snapshot, Func<ChunkLocation, bool>? seen, CancellationToken cancellationToken, OwnerClaim? claim = null)
    {
        var packs = new HashSet<int>();
        var missing = new List<ChunkId>();
        var today = Today;
        var content = new List<ChunkId>();
        var lists = new List<ChunkId>();
        var isIncomplete = false;

        void Miss(ChunkId id)
        {
            if (missing.Count < 10_000) missing.Add(id);
        }

        // IsNew: not met before in this walk (without "seen" every block is).
        (PackState? State, bool IsNew) Use(ChunkId id)
        {
            lock (_gate)
            {
                // A block of somebody else is as good as none, and nothing else is said about it.
                if (_index.Find(id) is not { } found || claim?.Accepts(id, found.Location) == false)
                {
                    Miss(id);
                    return (null, true);
                }
                // A damaged pack still counts as used: whatever can be read in it is all that is left.
                packs.Add(found.Pack.No);
                if (found.Pack.State != PackState.Ok) Miss(id);
                else if (seen is null) _index.Touch(found.Pack.No, today);
                return (found.Pack.State, seen is null || !seen(found.Location));
            }
        }

        // Null when there is nothing (more) to follow.
        async Task<ReadOnlyMemory<byte>?> OpenAsync(ChunkId id)
        {
            var (state, isNew) = Use(id);
            if (!isNew) return null;
            if (state is PackState.Ok or PackState.Damaged || state is not null && _cache.TryGet(id) is not null)
                try { return await ReadMetadataAsync(id, cancellationToken); }
                catch (RepositoryDamagedException) { if (state == PackState.Ok) Miss(id); }
            isIncomplete = true;
            return null;
        }

        async Task UseListsAsync()
        {
            foreach (var list in lists)
            {
                if (await OpenAsync(list) is not { } bytes) continue;
                foreach (var chunk in ChunkList.Decode(bytes.Span)) Use(chunk.Id);
            }
            lists.Clear();
        }

        foreach (var part in snapshot.Manifest)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await OpenAsync(part.Id) is not { } bytes) continue;
            content.Clear();
            ManifestCodec.ReadReferences(bytes.Span, content, lists);
            foreach (var id in content) Use(id);
            await UseListsAsync();
        }
        foreach (var archive in snapshot.Proxmox?.Archives ?? [])
        {
            foreach (var id in archive.Parts) Use(id);
            lists.AddRange(archive.Lists);
            await UseListsAsync();
        }
        return ([.. packs.Order()], missing, isIncomplete);
    }

    internal static string FileNameOf(SnapshotDocument snapshot) => $"{snapshot.CreatedUtc.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}-{snapshot.Id}.json";

    /// <summary>Line 1 is the version, line 2 its SHA-256: a damaged file is recognised and never half believed.</summary>
    internal static byte[] EncodeSnapshot(SnapshotDocument snapshot)
    {
        var json = RepositoryJson.ToBytes(snapshot);
        return [.. json, (byte)'\n', .. Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(json))), (byte)'\n'];
    }

    internal static SnapshotDocument DecodeSnapshot(ReadOnlySpan<byte> file)
    {
        if (!IsWhole(file)) throw new InvalidDataException("Die Datei der Version ist beschädigt.");
        var snapshot = RepositoryJson.FromBytes<SnapshotDocument>(file[..file.IndexOf((byte)'\n')]);
        return snapshot.FormatVersion <= RepositoryDescription.CurrentVersion ? snapshot : throw new InvalidDataException("Die Version stammt von einer neueren MatBu-Version.");
    }

    private static bool IsWhole(ReadOnlySpan<byte> file)
    {
        var end = file.IndexOf((byte)'\n');
        return end > 0 && Encoding.ASCII.GetString(file[(end + 1)..]).Trim().Equals(Convert.ToHexStringLower(SHA256.HashData(file[..end])), StringComparison.OrdinalIgnoreCase);
    }

    private SnapshotDocument? LoadSnapshot(string id)
    {
        if (CopyOf(id) is not { } file) return null;
        try { return DecodeSnapshot(file); }
        catch (InvalidDataException ex) { throw new RepositoryDamagedException(ex.Message); }
    }

    /// <summary>The version file as the index holds it; null when nobody could ever read it. Only whole ones are put in, so a broken one says that the index is damaged.</summary>
    private byte[]? CopyOf(string id) =>
        _index.SnapshotFile(id) is not { Length: > 0 } file ? null : IsWhole(file) ? file : throw new IndexDamagedException($"The copy of version {id} is damaged.");

    // ---- Sessions -----------------------------------------------------------------------------------------------------------------

    public Task<IRepositorySession> OpenSessionAsync(SessionRequest request, CancellationToken cancellationToken) => WatchIndexAsync(() => OpenOneSessionAsync(request, cancellationToken));

    private async Task<IRepositorySession> OpenOneSessionAsync(SessionRequest request, CancellationToken cancellationToken)
    {
        if (request.Purpose == SessionPurpose.Backup)
        {
            if (request.Group.Length == 0 || request.RunId.Length == 0) throw new ArgumentException("A backup needs a group and a run.", nameof(request));
            if (_options.ReadOnly) throw new RepositoryException("Das Repository ist nur zum Lesen geöffnet.");
        }
        else if (request.Purpose == SessionPurpose.Manage && request.Owner.Length > 0) throw new ArgumentException("An owner only backs up and reads.", nameof(request));
        if (!request.Quick)
        {
            await EnterAsync(cancellationToken);
            try { await ReconcileIfOldAsync(cancellationToken); }
            finally { _exclusive.Release(); }
        }

        var info = new SessionInfo { RepositoryId = RepositoryId, OwnerBytes = _index.OwnerBytes(request.Owner), OwnerLimit = request.OwnerLimit };
        var session = new Session(this, request) { OpenedDay = Today };
        lock (_gate)
        {
            if (request.Purpose == SessionPurpose.Backup)
            {
                var other = _sessions.FirstOrDefault(item => item.Request.Purpose == SessionPurpose.Backup && item.Request.Group == request.Group);
                if (other is not null)
                {
                    if (other.Request.RunId != request.RunId) throw new RepositoryException("Für diese Quelle läuft bereits eine Sicherung in dieses Repository.");
                    // The same run comes back after a lost connection; the old session can no longer be used.
                    other.Fail(new RepositorySessionLostException("Der Lauf hat eine neue Verbindung geöffnet."));
                    _sessions.Remove(other);
                }
                var newest = _index.Snapshots(request.Group);
                if (!request.IsCopy && newest.Any(item => item.Info.Owner != request.Owner)) throw new RepositoryException("Diese Sicherungen gehören jemand anderem.");
                if (_index.FindSnapshotOfRun(request.Group, request.RunId) is { } completed) info = info with { Completed = LoadSnapshot(completed) };
                if (newest.FirstOrDefault(item => item.State == SnapshotState.Ok) is { } parent)
                {
                    info = info with { Parent = LoadSnapshot(parent.Info.Id), ParentIntact = parent.Packs.All(no => _index.FindPack(no) is { State: PackState.Ok }) };
                    session.ParentId = parent.Info.Id;
                    // The packs of the parent are relied on from the first moment, not only when its blocks are asked for.
                    foreach (var no in parent.Packs) _index.Touch(no, Today);
                }
            }
            session.Info = info;
            _sessions.Add(session);
        }
        return session;
    }

    // An interrupted run may come back after weeks (a first backup over a slow line): cleanup leaves its packs alone since its start.
    private void RememberRun(string group, string runId)
    {
        var key = "run/" + group;
        var known = _index.GetMeta(key)?.Split('|');
        var started = known is { Length: 3 } && known[0] == runId ? known[1] : Now.ToUnixTimeSeconds().ToString();
        _index.SetMeta(key, $"{runId}|{started}|{Now.ToUnixTimeSeconds()}");
    }

    private void RememberEnd(string group, string runId)
    {
        if (_index.GetMeta("run/" + group)?.StartsWith(runId + "|", StringComparison.Ordinal) == true) RememberRun(group, runId);
    }

    private void ForgetRun(string group) => _index.SetMeta("run/" + group, "");

    /// <summary>One user of the repository. Its state is guarded by the engine's <c>_gate</c>.</summary>
    private sealed class Session(RepositoryEngine engine, SessionRequest request) : IRepositorySession
    {
        private Exception? _failure;
        private bool _closed;
        private bool _isRemembered;

        public SessionRequest Request => request;
        public SessionInfo Info { get; set; } = new();
        public string ParentId { get; set; } = "";
        public int OpenedDay { get; init; }

        public void Fail(Exception exception) => _failure ??= exception;

        /// <summary>
        /// Only from the first block on: a session that just looks (whether there is something to copy) relies on nothing, and must not hold back cleanup every day
        /// anew. A backup of Proxmox cannot be continued, so nothing has to be kept for it once it has ended.
        /// </summary>
        public void RememberRun()
        {
            if (_isRemembered || request.Purpose != SessionPurpose.Backup || request.Quick) return;
            _isRemembered = true;
            engine.RememberRun(request.Group, request.RunId);
            if (request.Owner.Length > 0) engine._index.SetMeta(OwnerOfRun + request.Group, request.Owner);
        }

        /// <summary>Whoever backs up or restores sees only what belongs to that: such a session may be in the hands of another computer.</summary>
        private bool MaySee(string id, string group, string owner) => (request.Owner.Length == 0 || owner == request.Owner) && request.Purpose switch
        {
            SessionPurpose.Backup => group == request.Group,
            SessionPurpose.Read => request.SnapshotId.Length == 0 || id == request.SnapshotId,
            _ => true
        };

        public void ThrowIfUnusable()
        {
            if (_closed) throw new RepositorySessionLostException("Die Verbindung zum Repository ist bereits geschlossen.");
            if (_failure is RepositoryException known) throw known;
            if (_failure is not null) throw new RepositorySessionLostException($"Ins Repository konnte nicht geschrieben werden: {_failure.Message}", _failure);
        }

        /// <summary>What says something about the whole repository, or changes it, is not for the computer of a person.</summary>
        private void RequireNoOwner()
        {
            if (request.Owner.Length > 0) throw new RepositoryException("Über diese Verbindung ist das im Repository nicht erlaubt.");
        }

        private Task<T> RunWithoutOwnerAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken) => RunAsync(() => { RequireNoOwner(); return action(); }, cancellationToken);
        private Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken) => Task.Run(() => engine.WatchIndexAsync(action), cancellationToken);
        private Task<T> RunAsync<T>(Func<T> action, CancellationToken cancellationToken) => RunAsync(() => Task.FromResult(action()), cancellationToken);

        public Task<bool[]> MissingAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) => RunAsync(() => engine.FindMissing(this, ids), cancellationToken);
        public Task<long> PutAsync(IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken) => RunAsync(() => engine.PutAsync(this, chunks, verify: true, cancellationToken), cancellationToken);
        public Task FlushAsync(CancellationToken cancellationToken) => engine.WatchIndexAsync(async () => { await engine.FlushAsync(this, cancellationToken); return true; });
        public Task<SnapshotInfo> CommitAsync(SnapshotDocument snapshot, CancellationToken cancellationToken) => RunAsync(() => engine.CommitAsync(this, snapshot, cancellationToken), cancellationToken);
        public Task<IReadOnlyList<StoredChunk>> ReadAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken) => RunAsync(() => { engine.RequireOwned(this, ids); return engine.ReadAsync(ids, cancellationToken); }, cancellationToken);
        public Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string? group, CancellationToken cancellationToken) =>
            RunAsync<IReadOnlyList<SnapshotInfo>>(() => [.. engine._index.Snapshots(group).Select(item => item.Info).Where(item => MaySee(item.Id, item.Group, item.Owner))], cancellationToken);
        public Task<IReadOnlyList<string>> ListDeletedSnapshotsAsync(CancellationToken cancellationToken) => RunWithoutOwnerAsync(() => Task.FromResult(engine._index.DeletedSnapshots()), cancellationToken);
        public Task<SnapshotDocument?> GetSnapshotAsync(string snapshotId, CancellationToken cancellationToken) => 
            RunAsync(() => engine.LoadSnapshot(snapshotId) is { } snapshot && MaySee(snapshotId, snapshot.Group, snapshot.Owner) ? snapshot : null, cancellationToken);
        public Task<int> DeleteSnapshotsAsync(IReadOnlyList<string> snapshotIds, CancellationToken cancellationToken) => RunWithoutOwnerAsync(() => engine.DeleteByHandAsync(snapshotIds, cancellationToken), cancellationToken);
        public Task MarkSnapshotAsync(string snapshotId, string? notes, bool? isProtected, CancellationToken cancellationToken) => RunAsync(() => { RequireNoOwner(); engine.MarkSnapshot(snapshotId, notes, isProtected); return true; }, cancellationToken);
        public Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken) => RunWithoutOwnerAsync(() => engine.GetStatusAsync(cancellationToken), cancellationToken);
        public Task<MaintenanceResult> MaintainAsync(MaintenanceRequest maintenance, CancellationToken cancellationToken) => RunWithoutOwnerAsync(() => engine.MaintainAsync(maintenance, cancellationToken), cancellationToken);

        public Task KeepAliveAsync(CancellationToken cancellationToken)
        {
            lock (engine._gate) ThrowIfUnusable();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            lock (engine._gate)
            {
                // The time for which an interrupted run keeps its blocks counts from its end.
                try { if (engine._sessions.Remove(this) && !_closed && request.Purpose == SessionPurpose.Backup) engine.RememberEnd(request.Group, request.RunId); }
                catch (Exception ex) when (RepositoryIndex.IsDamage(ex)) { engine.LoseIndex(ex); }
                _closed = true;
                engine.SealAbandoned();
            }
            return ValueTask.CompletedTask;
        }
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------------------------

    private DateTimeOffset Now => _options.Clock.GetUtcNow();
    private int Today => RepositoryIndex.DayOf(Now);
    private string TrashPath(string name) => $"trash/{Now.UtcDateTime:yyyyMMdd}/{name}";

    private static Task WriteSmallAsync(IRepositoryStorage storage, string path, byte[] content, CancellationToken cancellationToken) =>
        storage.WriteAsync(path, [content], ChunkId.Of(content), $"trash/{DateTime.UtcNow:yyyyMMdd}/{path.Replace('/', '-')}.replaced", cancellationToken);

    /// <summary>A target that is gone for a while (a NAS that restarts) does not end a backup of hours.</summary>
    private async Task RetryAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        var started = _options.Clock.GetTimestamp();
        var delay = _options.FirstRetryDelay;
        while (true)
        {
            try
            {
                await action();
                return;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested && _storage.IsTransient(exception) && _options.Clock.GetElapsedTime(started) + delay < _options.Patience)
            {
                Interlocked.Increment(ref _survivedErrors);
                _logger.LogWarning("Repository {Repository} does not answer, next try in {Delay}: {Message}", Location, delay, exception.Message);
                await Task.Delay(delay, _options.Clock, cancellationToken);
                delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, TimeSpan.FromSeconds(30).Ticks));
            }
        }
    }

    private async Task EnsureSpaceAsync(long length, bool mayUseReserve, CancellationToken cancellationToken)
    {
        if (Now - _space.At > TimeSpan.FromSeconds(30)) _space = (Now, await _storage.GetSpaceAsync(cancellationToken));
        if (_space.Space is not { } space) return;
        // Enough is left for cleanup (which writes before it deletes, and may use most of it) and for whatever else lies on the disk.
        var reserve = Math.Clamp(space.TotalBytes / 20, 512L * 1024 * 1024, 5L * 1024 * 1024 * 1024);
        reserve = Math.Min(reserve, space.TotalBytes / 4);
        if (mayUseReserve) reserve = Math.Min(reserve, 128L * 1024 * 1024);
        if (space.FreeBytes - length >= reserve)
        {
            _space = (_space.At, space with { FreeBytes = space.FreeBytes - length });
            return;
        }
        _space = default;
        throw new RepositoryFullException($"Das Ziel ist voll: noch {ByteSize(space.FreeBytes)} frei, {ByteSize(reserve)} hält MatBu als Reserve. Unter „Repository“ lassen sich alte Versionen löschen und Speicher freigeben.");
    }

    private static string ByteSize(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";

    public ValueTask DisposeAsync() => new(CloseAsync(withStorage: true));

    private async Task CloseAsync(bool withStorage)
    {
        Task[] writing;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var session in _sessions) session.Fail(new RepositorySessionLostException("MatBu wird beendet."));
            _sessions.Clear();
            writing = [.. _writing.Values];
        }
        await _closing.CancelAsync();
        try { await Task.WhenAll(writing); } catch { /* reported by WritePackAsync */ }
        lock (_gate)
        {
            foreach (var pack in _open.Values) pack.Dispose();
            _open.Clear();
        }
        await _exclusive.WaitAsync();
        try { _index.SaveTouches(); } catch (Microsoft.Data.Sqlite.SqliteException) { }
        _index.Dispose();
        _dataLock.Dispose();
        if (withStorage) _storage.Dispose();
        _closing.Dispose();
        _exclusive.Release();
    }

    private const string ReadMe = """
        Dies ist ein Repository von MatBu (https://github.com/Real-TTX/MatBu).

        Es enthält Sicherungen: jeder Datenblock liegt nur einmal hier, egal wie oft er in Dateien, Versionen oder virtuellen Maschinen vorkommt.
        Bitte nichts von Hand ändern, umbenennen oder löschen. Alte Versionen löscht MatBu.

          repository.json   Kennung des Repositorys
          snapshots/        eine Datei je Version (JSON): was gesichert wurde und aus welchen Blöcken es besteht
          packs/            die Blöcke, komprimiert, in Dateien von 16 bis 32 MB
          owner/            welches MatBu hier zuletzt geschrieben hat
          marks/            Notizen und Schutz einzelner Versionen
          trash/            Gelöschtes, bleibt noch drei Tage („Speicher freigeben“ leert den Ordner sofort)

        Wiederherstellen auch ohne den bisherigen Server:
          - ein neues MatBu installieren, dieses Ziel anlegen und auf der Seite seines Repositorys „Repository übernehmen“ wählen, oder
          - docker run --rm -v <Ordner mit MatBu>:/ziel:ro ghcr.io/real-ttx/matbu repository ls /ziel
            docker run --rm -v <Ordner mit MatBu>:/ziel:ro -v <Ausgabe>:/ausgabe ghcr.io/real-ttx/matbu repository restore /ziel --version <Kennung> --to /ausgabe

        Der Aufbau aller Dateien ist beschrieben in docs/REPOSITORY-FORMAT.md im Quelltext von MatBu.
        """;

    private const string ReadMeEncrypted = """


        Dieses Repository ist verschlüsselt. Zum Lesen braucht es den Wiederherstellungsschlüssel, den MatBu beim Anlegen gezeigt hat. Ohne ihn kommt niemand an die Daten.
        MatBu fragt auf der Seite des Repositorys danach. Auf der Kommandozeile steht er in einer Datei:
            docker run --rm -v <Ordner mit MatBu>:/ziel:ro -v <Datei mit dem Schlüssel>:/schluessel:ro ghcr.io/real-ttx/matbu repository ls /ziel --key-file /schluessel
        """;
}
