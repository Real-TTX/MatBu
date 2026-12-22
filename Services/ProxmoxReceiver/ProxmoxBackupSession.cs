using System.Security.Cryptography;
using System.Text.Json;
using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>What a backup session may write: one version of one guest, chosen when the connection was opened.</summary>
internal sealed record BackupTarget(string Datastore, string TokenId, string Type, string Id, long Time)
{
    public string Guest => $"{Type}/{Id}";
    public string Group => GroupOf(Datastore, Type, Id);
    public static string GroupOf(string datastore, string type, string id) => $"pve/{datastore}/{type}/{id}";
}

/// <summary>
/// Takes one backup. The client sends blocks and tells in which order they form its disks and archives; blocks it knows from the last version (it asked for the
/// index of it) are only named. Nothing the client says about an index is believed: number, size and checksum are computed again when it is closed, and the
/// commit of the repository checks that every block is there. Without "finish" there is no version.
/// </summary>
internal sealed class ProxmoxBackupSession(ReceiverContext context, IRepositorySession repository, BackupTarget target) : RepositoryClientSession(context, repository)
{
    private const string Manifest = "index.json.blob";
    private const int MaximumBlob = 128 * 1024 * 1024 + ProxmoxBlob.HeaderLength;
    private const int BlobPart = 4 * 1024 * 1024;
    private const int SmallBlob = 1024 * 1024;
    /// <summary>A disk of 256 TB; more is a mistake or an attack on the memory.</summary>
    private const long MaximumDisk = 256L << 40;
    /// <summary>
    /// The file system of the guest stands still until the first block of every disk and its configuration have been answered. These therefore neither wait for
    /// memory nor for the target; they are checked at once and stored in the background, and "finish" waits for them.
    /// </summary>
    private const int BlocksAtStart = 4;
    private const int MaximumInBackground = 16;
    /// <summary>Blocks of zeros and the like do not count: with one per disk a guest with many disks would wait otherwise.</summary>
    private const int TinyBlock = 16 * 1024;

    private readonly Lock _gate = new();
    /// <summary>Every block an index may name, with its plain length: uploaded here or part of the last version. About 50 bytes per 4 MiB of a disk.</summary>
    private readonly Dictionary<ChunkId, int> _known = [];
    /// <summary>The digests of the disks of the last version the client has asked for, until it says whether it builds on them; in pages as a writer keeps them.</summary>
    private readonly Dictionary<string, List<ChunkId[]?>> _previous = [];
    private readonly Dictionary<long, IndexWriter> _writers = [];
    private readonly Dictionary<string, ProxmoxArchive> _archives = [];
    private readonly HashSet<string> _names = [];
    private readonly List<Task> _background = [];
    private IReadOnlyList<(string Name, string Checksum)>? _manifest;
    private long _lastWriter;
    private int _blocks;
    private long _readBytes, _newBytes, _storedBytes;
    private Task<SnapshotInfo>? _finish;

    protected override StallWatch Target { get; } = context.Targets.GetOrAdd(target.Datastore, _ => new StallWatch(context.Options.Clock));

    public SnapshotInfo? Completed { get; private set; }

    /// <summary>Configurations and "index.json" are read back when the next backup starts, while its guest stands still: as metadata they stay on this computer.</summary>
    public static bool IsSmallBlob(long size) => size <= SmallBlob;

    public override Task HandleAsync(ReceiverRequest request)
    {
        request.RefuseEncryption();
        lock (_gate)
            if (_finish is not null) throw new ReceiverException("Diese Sicherung ist bereits abgeschlossen.");
        var http = request.Context.Request;
        return (http.Method, http.Path.Value) switch
        {
            ("GET", "/previous_backup_time") => request.AnswerAsync(Previous?.BackupTime),
            ("GET", "/previous") => SendPreviousAsync(request),
            ("POST", "/fixed_index") => CreateFixedAsync(request),
            ("POST", "/dynamic_index") => CreateDynamicAsync(request),
            ("POST", "/fixed_chunk") => ReceiveBlockAsync(request, isFixed: true),
            ("POST", "/dynamic_chunk") => ReceiveBlockAsync(request, isFixed: false),
            ("PUT", "/fixed_index") => AppendAsync(request, isFixed: true),
            ("PUT", "/dynamic_index") => AppendAsync(request, isFixed: false),
            ("POST", "/fixed_close") => CloseIndexAsync(request, isFixed: true),
            ("POST", "/dynamic_close") => CloseIndexAsync(request, isFixed: false),
            ("POST", "/blob") => ReceiveBlobAsync(request),
            ("POST", "/finish") => FinishAsync(request),
            ("POST", "/speedtest") => DiscardBodyAsync(request),
            _ => throw new ReceiverException("Diese Funktion kennt MatBu nicht.", status: StatusCodes.Status404NotFound)
        };
    }

    // ---- The last version ---------------------------------------------------------------------------------------------------------

    /// <summary>Only an intact version may be built upon; without one Proxmox reads everything, and the missing blocks come back by themselves.</summary>
    private ProxmoxSnapshotInfo? Previous => Repository.Info is { ParentIntact: true, Parent: { } parent } ? parent.Proxmox : null;

    private async Task SendPreviousAsync(ReceiverRequest request)
    {
        var name = request.ArchiveName("archive-name");
        if (Previous?.Archives.FirstOrDefault(item => item.Name == name) is not { } archive) throw new ReceiverException("Es gibt keine unbeschädigte vorige Sicherung, auf der diese aufbauen kann.");
        // The guest stands still here. If the lists are not on this computer and the target sleeps, a complete backup is better than a long wait.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Work, request.Aborted);
        timeout.CancelAfter(Context.Options.StartTimeout);
        var pages = new List<ChunkId[]?>();
        try { await SendArchiveAsync(request, archive, Remember, timeout.Token); }
        catch (OperationCanceledException) when (!Work.IsCancellationRequested && !request.Aborted.IsCancellationRequested) { throw new ReceiverException("Die vorige Sicherung ist am Ziel gerade nicht lesbar."); }
        if (archive.Form == ProxmoxIndex.Fixed)
            lock (_gate) _previous[name] = pages;

        void Remember(ChunkRef[] blocks)
        {
            Learn(blocks, archive.Lists.Count * ChunkList.MaximumCount);
            if (archive.Form == ProxmoxIndex.Fixed) pages.Add(FixedWriter.CreatePage(blocks));
        }
    }

    private void Learn(ReadOnlySpan<ChunkRef> blocks, int expected)
    {
        lock (_gate)
        {
            // Not more often than necessary: a table that grows step by step needs twice the memory in between.
            if (_known.Count == 0) _known.EnsureCapacity(Math.Min(expected, 1_000_000));
            foreach (var block in blocks) _known.TryAdd(block.Id, block.Length);
        }
    }

    // ---- Indexes ------------------------------------------------------------------------------------------------------------------

    private abstract class IndexWriter(string name)
    {
        public string Name { get; } = name;
        /// <summary>One request at a time changes an index.</summary>
        public SemaphoreSlim Turn { get; } = new(1, 1);
        public long Appended { get; set; }
        public bool IsClosed { get; set; }
    }

    /// <summary>A disk: blocks of 4 MiB, named in any order. Only their digests are kept, in pages as long as a list of the repository.</summary>
    private sealed class FixedWriter(string name, long? size, List<ChunkId[]?>? previous = null) : IndexWriter(name)
    {
        private readonly List<ChunkId[]?> _pages = previous ?? [];
        public long? Size => size;
        /// <summary>Starts as the disk of the last version; the client names only what has changed since.</summary>
        public bool IsContinued => previous is not null;

        public static long CountOf(long size) => (size + ProxmoxIndex.FixedBlockLength - 1) / ProxmoxIndex.FixedBlockLength;

        public static ChunkId[] CreatePage(ChunkRef[] blocks)
        {
            var page = new ChunkId[ChunkList.MaximumCount];
            for (var index = 0; index < blocks.Length; index++) page[index] = blocks[index].Id;
            return page;
        }

        public void Set(long offset, ChunkId id)
        {
            var slot = offset / ProxmoxIndex.FixedBlockLength;
            if (offset < 0 || offset % ProxmoxIndex.FixedBlockLength != 0 || slot >= CountOf(size ?? MaximumDisk)) throw new ReceiverException($"Der Block bei {offset} liegt nicht in '{Name}'.");
            var page = (int)(slot / ChunkList.MaximumCount);
            while (_pages.Count <= page) _pages.Add(null);
            (_pages[page] ??= new ChunkId[ChunkList.MaximumCount])[slot % ChunkList.MaximumCount] = id;
        }

        /// <summary>The blocks of a page as they must be for a disk of this size; a gap or a block of another length is an error.</summary>
        public ChunkRef[] Page(int page, long total, Func<ChunkId, int> lengthOf)
        {
            var first = (long)page * ChunkList.MaximumCount;
            var blocks = new ChunkRef[(int)Math.Min(ChunkList.MaximumCount, CountOf(total) - first)];
            for (var index = 0; index < blocks.Length; index++)
            {
                var id = page < _pages.Count && _pages[page] is { } digests ? digests[index] : default;
                var offset = (first + index) * ProxmoxIndex.FixedBlockLength;
                if (id == default) throw new ReceiverException($"'{Name}' ist unvollständig: der Block bei {offset} fehlt.");
                var length = (int)Math.Min(ProxmoxIndex.FixedBlockLength, total - offset);
                if (lengthOf(id) != length) throw new ReceiverException($"In '{Name}' hat der Block bei {offset} die falsche Länge.");
                blocks[index] = new ChunkRef(id, length);
            }
            return blocks;
        }
    }

    /// <summary>An archive of files: blocks of any length, one after the other. Full lists go to the repository at once, so its length does not matter.</summary>
    private sealed class DynamicWriter(string name) : IndexWriter(name)
    {
        public long Offset { get; set; }
        public IncrementalHash Checksum { get; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        public List<ChunkRef> Open { get; } = [];
        public List<ChunkId> Lists { get; } = [];
    }

    private async Task CreateFixedAsync(ReceiverRequest request)
    {
        await request.ReadBodyParametersAsync();
        request.RefuseEncryption();
        var name = NameWithEnd(request.ArchiveName("archive-name"), ".fidx");
        var size = request.Number("size");
        if (size is < 1 or > MaximumDisk) throw new ReceiverException($"'{name}' hat eine unzulässige Größe.");
        List<ChunkId[]?>? pages = null;
        if (request.Text("reuse-csum") is { } checksum)
        {
            if (Previous?.Archives.FirstOrDefault(item => item.Name == name) is not { Form: ProxmoxIndex.Fixed } archive) throw new ReceiverException($"Es gibt keine unbeschädigte vorige Sicherung von '{name}', auf der diese aufbauen kann.");
            if (!archive.Checksum.Equals(checksum, StringComparison.OrdinalIgnoreCase)) throw new ReceiverException($"Die vorige Sicherung von '{name}' ist nicht die, auf der diese aufbauen soll.");
            if (archive.Size != size) throw new ReceiverException($"'{name}' hat eine andere Größe als in der vorigen Sicherung.");
            lock (_gate) _previous.Remove(name, out pages);
            if (pages is null)
            {
                pages = [];
                await foreach (var blocks in ReadListsAsync(archive, Work))
                {
                    Learn(blocks, archive.Lists.Count * ChunkList.MaximumCount);
                    pages.Add(FixedWriter.CreatePage(blocks));
                }
            }
        }
        await request.AnswerAsync(Register(new FixedWriter(name, size, pages)));
    }

    private async Task CreateDynamicAsync(ReceiverRequest request)
    {
        await request.ReadBodyParametersAsync();
        request.RefuseEncryption();
        await request.AnswerAsync(Register(new DynamicWriter(NameWithEnd(request.ArchiveName("archive-name"), ".didx"))));
    }

    private static string NameWithEnd(string name, string end) => name.EndsWith(end, StringComparison.Ordinal) ? name : throw new ReceiverException($"Der Name '{name}' muss auf {end} enden.");

    private void Reserve(string name)
    {
        lock (_gate)
            if (!_names.Add(name)) throw new ReceiverException($"'{name}' gibt es in dieser Sicherung schon.");
    }

    private long Register(IndexWriter writer)
    {
        Reserve(writer.Name);
        lock (_gate)
        {
            if (_writers.Count >= 256) throw new ReceiverException("Zu viele Archive sind gleichzeitig offen.");
            _writers.Add(++_lastWriter, writer);
            return _lastWriter;
        }
    }

    private IndexWriter FindWriter(ReceiverRequest request, bool isFixed)
    {
        var id = request.RequiredNumber("wid");
        lock (_gate)
            return _writers.TryGetValue(id, out var writer) && writer is FixedWriter == isFixed ? writer : throw new ReceiverException($"Ein offenes Archiv mit der Nummer {id} gibt es nicht.");
    }

    private int LengthOf(ChunkId id)
    {
        lock (_gate)
            return _known.TryGetValue(id, out var length) ? length : throw new ReceiverException($"Der Block {id} wurde in dieser Sicherung weder übertragen noch aus der vorigen übernommen.");
    }

    private async Task AppendAsync(ReceiverRequest request, bool isFixed)
    {
        await request.ReadBodyParametersAsync();
        var writer = FindWriter(request, isFixed);
        var digests = request.List("digest-list");
        var offsets = request.List("offset-list");
        if (digests.Length != offsets.Length) throw new ReceiverException("Die Listen der Blöcke und ihrer Orte sind verschieden lang.");
        var blocks = new (ChunkRef Block, long Offset)[digests.Length];
        for (var index = 0; index < blocks.Length; index++)
        {
            if (digests[index].ValueKind != JsonValueKind.String || !ChunkId.TryParse(digests[index].GetString(), out var id) || offsets[index].ValueKind != JsonValueKind.Number || !offsets[index].TryGetInt64(out var offset))
                throw new ReceiverException("Die Liste der Blöcke ist ungültig.");
            blocks[index] = (new ChunkRef(id, LengthOf(id)), offset);
        }

        await writer.Turn.WaitAsync(request.Aborted);
        try
        {
            if (writer.IsClosed) throw new ReceiverException($"'{writer.Name}' ist bereits abgeschlossen.");
            foreach (var (block, offset) in blocks)
            {
                if (writer is DynamicWriter archive)
                {
                    if (offset != archive.Offset) throw new ReceiverException($"In '{writer.Name}' folgt der Block bei {offset} nicht auf den letzten (Ende {archive.Offset}).");
                    archive.Checksum.AppendData(CreateEntry(archive, block));
                    archive.Open.Add(block);
                    if (archive.Open.Count == ChunkList.MaximumCount) await StoreOpenListAsync(archive);
                }
                else ((FixedWriter)writer).Set(offset, block.Id);
                writer.Appended++;
            }
        }
        finally { writer.Turn.Release(); }
        await request.AnswerAsync(null);
    }

    private static byte[] CreateEntry(DynamicWriter archive, ChunkRef block)
    {
        var offset = archive.Offset;
        var entry = ProxmoxIndex.CreateEntries(isFixed: false, [block], ref offset);
        archive.Offset = offset;
        return entry;
    }

    private async Task StoreOpenListAsync(DynamicWriter archive)
    {
        if (archive.Open.Count == 0) return;
        archive.Lists.Add(await StoreListAsync(archive.Open));
        archive.Open.Clear();
    }

    private async Task<ChunkId> StoreListAsync(IReadOnlyList<ChunkRef> blocks)
    {
        var chunk = ChunkCodec.Encode(ChunkKind.Metadata, ChunkList.Encode(blocks));
        await StoreAsync(chunk);
        Context.Cache?.Add(chunk);
        return chunk.Id;
    }

    /// <summary>The client says how many blocks, how many bytes and which checksum its index has; all three are computed here and must be the same.</summary>
    private async Task CloseIndexAsync(ReceiverRequest request, bool isFixed)
    {
        await request.ReadBodyParametersAsync();
        var writer = FindWriter(request, isFixed);
        var count = request.RequiredNumber("chunk-count");
        var size = request.RequiredNumber("size");
        var checksum = request.Required("csum").ToLowerInvariant();

        ProxmoxArchive archive;
        await writer.Turn.WaitAsync(request.Aborted);
        try
        {
            if (writer.IsClosed) throw new ReceiverException($"'{writer.Name}' ist bereits abgeschlossen.");
            if (writer.Appended != count) throw new ReceiverException($"'{writer.Name}' hat {writer.Appended} Blöcke, der Proxmox-Host nennt {count}.");
            archive = writer is FixedWriter disk ? await CloseFixedAsync(disk, size, checksum) : await CloseDynamicAsync((DynamicWriter)writer, size, checksum);
            writer.IsClosed = true;
            (writer as DynamicWriter)?.Checksum.Dispose();
        }
        finally { writer.Turn.Release(); }
        lock (_gate)
        {
            _archives.Add(archive.Name, archive);
            _writers.Remove(request.RequiredNumber("wid"));
        }
        await request.AnswerAsync(null);
    }

    private async Task<ProxmoxArchive> CloseFixedAsync(FixedWriter writer, long size, string checksum)
    {
        // Built on the last version, the client counts only what it has sent now; the size is the one it named at the start.
        if (writer.Size is { } announced && !writer.IsContinued && size != announced) throw new ReceiverException($"'{writer.Name}' hat {announced} Bytes, der Proxmox-Host nennt am Ende {size}.");
        var total = writer.Size ?? size;
        if (total is < 1 or > MaximumDisk) throw new ReceiverException($"'{writer.Name}' hat eine unzulässige Größe.");
        var pages = (int)((FixedWriter.CountOf(total) + ChunkList.MaximumCount - 1) / ChunkList.MaximumCount);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long offset = 0;
        for (var page = 0; page < pages; page++) hash.AppendData(ProxmoxIndex.CreateEntries(isFixed: true, writer.Page(page, total, LengthOf), ref offset));
        CompareChecksum(writer.Name, checksum, hash);

        var lists = new List<ChunkId>();
        for (var page = 0; page < pages; page++) lists.Add(await StoreListAsync(writer.Page(page, total, LengthOf)));
        return CreateArchive(writer.Name, ProxmoxIndex.Fixed, total, checksum) with { ChunkSize = ProxmoxIndex.FixedBlockLength, Lists = lists };
    }

    private async Task<ProxmoxArchive> CloseDynamicAsync(DynamicWriter writer, long size, string checksum)
    {
        if (writer.Offset != size) throw new ReceiverException($"'{writer.Name}' hat {writer.Offset} Bytes, der Proxmox-Host nennt {size}.");
        CompareChecksum(writer.Name, checksum, writer.Checksum);
        await StoreOpenListAsync(writer);
        return CreateArchive(writer.Name, ProxmoxIndex.Dynamic, size, checksum) with { Lists = writer.Lists };
    }

    private static void CompareChecksum(string name, string expected, IncrementalHash hash)
    {
        if (Convert.ToHexStringLower(hash.GetCurrentHash()) != expected) throw new ReceiverException($"Die Prüfsumme von '{name}' stimmt nicht.");
    }

    private ProxmoxArchive CreateArchive(string name, string form, long size, string checksum) => new()
    {
        Name = name,
        Form = form,
        Size = size,
        Uuid = ProxmoxIndex.NewUuid(),
        Created = Context.Options.Clock.GetUtcNow().ToUnixTimeSeconds(),
        Checksum = checksum
    };

    // ---- Blocks -------------------------------------------------------------------------------------------------------------------

    private async Task ReceiveBlockAsync(ReceiverRequest request, bool isFixed)
    {
        FindWriter(request, isFixed);
        if (!ChunkId.TryParse(request.Required("digest"), out var id)) throw new ReceiverException("Die Kennung des Blocks ist ungültig.");
        var size = request.RequiredNumber("size");
        var encodedSize = request.RequiredNumber("encoded-size");
        if (size < 1 || size > (isFixed ? ProxmoxIndex.FixedBlockLength : ChunkCodec.MaximumRawLength)) throw new ReceiverException($"Der Block {id} hat eine unzulässige Größe.");
        if (encodedSize <= ProxmoxBlob.HeaderLength || encodedSize > ProxmoxBlob.HeaderLength + size + size / 128 + 1024) throw new ReceiverException($"Der Block {id} hat gepackt eine unzulässige Größe.");

        var isAtStart = Interlocked.Increment(ref _blocks) <= BlocksAtStart;
        // Memory first, then the content: what waits in the meantime waits at the client.
        using var memory = isAtStart || encodedSize <= TinyBlock ? null
            : await AcquireMemoryAsync(target.Datastore, encodedSize, Context.Options.MemoryLimit / 2, Work);
        var header = new byte[ProxmoxBlob.HeaderLength];
        await ReadExactlyAsync(request, header);
        var (encoding, checksum) = ProxmoxBlob.ReadHeader(header);
        var data = GC.AllocateUninitializedArray<byte>((int)encodedSize - header.Length);
        await ReadExactlyAsync(request, data);
        await EnsureEndAsync(request);
        var chunk = ProxmoxBlob.ToChunk(id, encoding, checksum, (int)size, data);
        Interlocked.Add(ref _readBytes, encodedSize);
        if (isAtStart) await StoreInBackgroundAsync(chunk);
        else await StoreAsync(chunk);
        lock (_gate) _known[id] = (int)size;
        await request.AnswerAsync(null);
    }

    private Task StoreAsync(StoredChunk chunk) => StoreAsync(async () =>
    {
        var added = await Repository.PutAsync([chunk], Work);
        if (added <= 0) return added;
        Interlocked.Add(ref _newBytes, chunk.RawLength);
        Interlocked.Add(ref _storedBytes, added);
        return added;
    });

    private Task StoreInBackgroundAsync(StoredChunk chunk)
    {
        Task task;
        lock (_gate)
        {
            _background.RemoveAll(item => item.IsCompletedSuccessfully);
            if (_background.Count >= MaximumInBackground) return StoreAsync(chunk);
            _background.Add(task = Task.Run(() => StoreAsync(chunk)));
        }
        _ = task.ContinueWith(failed =>
        {
            Context.Logger.LogWarning(failed.Exception!.GetBaseException(), "A block of {Guest} could not be stored", target.Guest);
            Abort(DescribeError(failed.Exception!.GetBaseException()));
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return Task.CompletedTask;
    }

    private static string DescribeError(Exception exception) => exception is RepositoryException or ReceiverException ? exception.Message : $"Ein Block konnte nicht gespeichert werden: {exception.Message}";

    // ---- Small files --------------------------------------------------------------------------------------------------------------

    private async Task ReceiveBlobAsync(ReceiverRequest request)
    {
        var name = NameWithEnd(request.ArchiveName("file-name"), ".blob");
        var size = request.RequiredNumber("encoded-size");
        if (size is < ProxmoxBlob.HeaderLength or > MaximumBlob) throw new ReceiverException($"'{name}' hat eine unzulässige Größe.");
        if (name == Manifest && size > BlobPart) throw new ReceiverException("Das Verzeichnis der Sicherung (index.json) ist zu groß.");
        Reserve(name);
        var isStored = false;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var parts = new List<ChunkId>();
            uint checksum = 0, computed = 0;
            for (long position = 0; position < size;)
            {
                var part = GC.AllocateUninitializedArray<byte>((int)Math.Min(BlobPart, size - position));
                await ReadExactlyAsync(request, part);
                if (position == 0) checksum = ProxmoxBlob.ReadHeader(part).Checksum;
                computed = Crc32.Append(computed, position == 0 ? part.AsSpan(ProxmoxBlob.HeaderLength) : part);
                hash.AppendData(part);
                position += part.Length;
                if (position == size)
                {
                    await EnsureEndAsync(request);
                    if (computed != checksum) throw new ReceiverException($"'{name}' kam beschädigt an (Prüfsumme).");
                    if (name == Manifest) ReadManifest(part);
                }
                var chunk = ChunkCodec.Encode(IsSmallBlob(size) ? ChunkKind.Metadata : ChunkKind.Data, part);
                if (chunk.Kind == ChunkKind.Metadata)
                {
                    await StoreInBackgroundAsync(chunk);
                    Context.Cache?.Add(chunk);
                }
                else await StoreAsync(chunk);
                parts.Add(chunk.Id);
            }
            var archive = CreateArchive(name, ProxmoxIndex.Blob, size, Convert.ToHexStringLower(hash.GetHashAndReset())) with { Parts = parts };
            Interlocked.Add(ref _readBytes, size);
            lock (_gate) _archives.Add(name, archive);
            isStored = true;
        }
        finally
        {
            if (!isStored)
                lock (_gate) _names.Remove(name);
        }
        await request.AnswerAsync(null);
    }

    /// <summary>"index.json": the client's own list of what it has sent.</summary>
    private void ReadManifest(ReadOnlySpan<byte> blob)
    {
        var files = new List<(string, string)>();
        try
        {
            using var document = JsonDocument.Parse(ProxmoxBlob.Unpack(blob, 16 * 1024 * 1024));
            var root = document.RootElement;
            if (root.GetProperty("backup-type").GetString() != target.Type || root.GetProperty("backup-id").GetString() != target.Id || root.GetProperty("backup-time").GetInt64() != target.Time)
                throw new ReceiverException("Das Verzeichnis der Sicherung (index.json) gehört zu einer anderen Sicherung.");
            foreach (var file in root.GetProperty("files").EnumerateArray())
            {
                if (file.TryGetProperty("crypt-mode", out var mode) && mode.GetString() == "encrypt") throw new ReceiverException(ProxmoxBlob.EncryptedMessage);
                files.Add((file.GetProperty("filename").GetString() ?? "", file.GetProperty("csum").GetString() ?? ""));
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { throw new ReceiverException("Das Verzeichnis der Sicherung (index.json) ist ungültig.", ex); }
        lock (_gate) _manifest = files;
    }

    // ---- The end ------------------------------------------------------------------------------------------------------------------

    /// <summary>The answer comes only when every block has been read back at the target and the version is written: "OK" at the Proxmox host means exactly that.</summary>
    private async Task FinishAsync(ReceiverRequest request)
    {
        Task<SnapshotInfo> finish;
        lock (_gate)
        {
            if (_finish is not null) throw new ReceiverException("Diese Sicherung ist bereits abgeschlossen.");
            if (_writers.Count > 0) throw new ReceiverException($"'{_writers.Values.First().Name}' wurde nicht abgeschlossen.");
            if (_manifest is null) throw new ReceiverException("Das Verzeichnis der Sicherung (index.json) fehlt.");
            if (_archives.Keys.All(name => name == Manifest)) throw new ReceiverException("Die Sicherung enthält kein Archiv.");
            foreach (var (name, checksum) in _manifest)
                if (!_archives.TryGetValue(name, out var archive) || !archive.Checksum.Equals(checksum, StringComparison.OrdinalIgnoreCase))
                    throw new ReceiverException($"Das Verzeichnis der Sicherung (index.json) nennt '{name}', das so nicht übertragen wurde.");
            Task[] background = [.. _background];
            _finish = finish = Task.Run(() => CommitAsync(background));
        }
        await finish;
        await request.AnswerAsync(null);
    }

    /// <summary>Not bound to the connection: a version that is about to be written is complete, whether or not the client still hears of it.</summary>
    private async Task<SnapshotInfo> CommitAsync(Task[] background)
    {
        await Task.WhenAll(background);
        SnapshotDocument snapshot;
        lock (_gate) snapshot = CreateSnapshot();
        Completed = await Repository.CommitAsync(snapshot, Work);
        EndWatch();
        // The guest may be backed up again at once.
        try { await Repository.DisposeAsync(); }
        catch (Exception ex) { Context.Logger.LogWarning(ex, "The repository session of {Guest} could not be closed", target.Guest); }
        return Completed;
    }

    private SnapshotDocument CreateSnapshot() => new()
    {
        Kind = SnapshotDocument.ProxmoxKind,
        Group = target.Group,
        Parent = Repository.Info.Parent?.Id ?? "",
        MatBuVersion = Context.Options.MatBuVersion,
        Instance = Context.Options.InstanceName,
        Source = new SnapshotSourceInfo { Kind = SnapshotDocument.ProxmoxKind, Name = target.Guest, Location = target.Datastore },
        Task = new SnapshotTaskInfo { Name = target.Guest },
        Stats = new SnapshotStats { Files = _archives.Count, Bytes = _archives.Values.Sum(archive => archive.Size), ReadBytes = _readBytes, NewBytes = _newBytes, StoredBytes = _storedBytes },
        Proxmox = new ProxmoxSnapshotInfo
        {
            Type = target.Type,
            Id = target.Id,
            Datastore = target.Datastore,
            BackupTime = target.Time,
            TokenId = target.TokenId,
            Archives = [.. _archives.Values.OrderBy(archive => archive.Name, StringComparer.Ordinal)]
        }
    };

    /// <summary>After the connection has ended. A commit that has begun is waited for, everything else is dropped.</summary>
    public override async ValueTask DisposeAsync()
    {
        Task? finish;
        lock (_gate) finish = _finish;
        if (finish is not null)
            try { await finish; } catch (Exception ex) { NoteError(DescribeError(ex)); }
        await base.DisposeAsync();
    }
}
