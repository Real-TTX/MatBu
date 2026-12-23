namespace MatBu.Services.Repository;

public sealed record CopyProgress(int Version, int Versions, long SentBytes, string Name);

/// <param name="Copied">The number of versions that are in the second repository now.</param>
/// <param name="Problem">What was wrong with the others, for the user; empty when there were none.</param>
/// <param name="Marked">Copies that got a note or a protection the original has received since.</param>
public sealed record CopyResult(int Copied, string Problem = "", int Marked = 0);

/// <summary>
/// Brings versions into a second repository: only blocks that are missing there, in the form they are stored in, with the same version id and date. A run
/// that was interrupted finds its blocks again, because it asks for each of them.
/// </summary>
public sealed class RepositoryCopier(ILogger<RepositoryCopier> logger)
{
    private const int Senders = 4;
    private const long MemoryBytes = 32L * 1024 * 1024;
    private const int RememberedBlocks = 200_000;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan KeepAlive = TimeSpan.FromMinutes(1);

    /// <param name="open">Opens a session on the source or on the second repository.</param>
    public async Task<CopyResult> RunAsync(
        string group, RetentionRule rule, Func<SessionRequest, Task<IRepositorySession>> openSource, Func<SessionRequest, Task<IRepositorySession>> openTarget,
        IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        IReadOnlyList<SnapshotInfo> wanted;
        var marked = 0;
        await using (var source = await openSource(new SessionRequest { Purpose = SessionPurpose.Manage }))
        {
            var versions = await source.ListSnapshotsAsync(group, cancellationToken);
            if (versions.Count == 0) return new CopyResult(0);
            // The first copy creates the second repository, so it is opened like a backup.
            await using var target = await openTarget(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = "copy", IsCopy = true });
            if (target.Info.RepositoryId == source.Info.RepositoryId) throw new RepositoryException("Quelle und Ziel der Kopie sind dasselbe Repository.");
            var present = await target.ListSnapshotsAsync(group, cancellationToken);
            foreach (var (id, notes, isProtected) in CompareMarks(versions, present))
            {
                await target.MarkSnapshotAsync(id, notes, isProtected, cancellationToken);
                marked++;
            }
            wanted = Select(versions, present, await target.ListDeletedSnapshotsAsync(cancellationToken), rule, DateTimeOffset.UtcNow);
        }

        var copied = 0;
        long sent = 0;
        var failed = new List<string>();
        foreach (var version in wanted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var openedSource = await openSource(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = version.Id });
            // One side may have nothing to do for a long time while the other one is slow.
            await using var source = new WatchedSession(openedSource, KeepAlive);
            if (await source.GetSnapshotAsync(version.Id, cancellationToken) is not { } document) continue; // deleted meanwhile
            await using var openedTarget = await openTarget(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = document.RunId, IsCopy = true });
            await using var target = new WatchedSession(openedTarget, KeepAlive);
            try
            {
                sent += await CopyBlocksAsync(document, source, target, bytes => progress?.Report(new CopyProgress(copied + 1, wanted.Count, sent + bytes, version.Name)), cancellationToken);
                await target.CommitAsync(document with { Imported = true, Parent = "" }, cancellationToken);
            }
            catch (RepositoryDamagedException ex)
            {
                // The versions after it may be fine, and they must not wait for this one.
                logger.LogError("Version {Version} of {Group} cannot be copied to a second repository: {Message}", version.Id, group, ex.Message);
                failed.Add($"„{version.Name}“ vom {version.CreatedUtc:dd.MM.yyyy HH:mm} UTC: {ex.Message}");
                continue;
            }
            if (version.Protected || version.Notes.Length > 0) await target.MarkSnapshotAsync(version.Id, version.Notes, version.Protected, cancellationToken);
            copied++;
            logger.LogInformation("Copied version {Version} of {Group} to a second repository", version.Id, group);
        }
        return new CopyResult(copied, failed.Count == 0 ? "" : $"{failed.Count} von {wanted.Count} Versionen nicht kopiert, zuerst {failed[0]}", marked);
    }

    /// <summary>
    /// What an original has got and its copy lacks: a note or the protection that was set after the copy, or that did not arrive because the run broke off. Nothing is taken
    /// away or replaced, because somebody may have set it at the second repository itself.
    /// </summary>
    private static IEnumerable<(string Id, string? Notes, bool? IsProtected)> CompareMarks(IReadOnlyList<SnapshotInfo> source, IReadOnlyList<SnapshotInfo> target)
    {
        var copies = target.ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var version in source)
        {
            if (!copies.TryGetValue(version.Id, out var copy)) continue;
            string? notes = version.Notes.Length > 0 && copy.Notes.Length == 0 ? version.Notes : null;
            bool? isProtected = version.Protected && !copy.Protected ? true : null;
            if (notes is not null || isProtected is not null) yield return (version.Id, notes, isProtected);
        }
    }

    /// <summary>
    /// Oldest first: what the second repository lacks, except what its own rule would delete at once and what somebody deleted there on purpose.
    /// </summary>
    internal static IReadOnlyList<SnapshotInfo> Select(IReadOnlyList<SnapshotInfo> source, IReadOnlyList<SnapshotInfo> target, IReadOnlyList<string> deleted, RetentionRule rule, DateTimeOffset now)
    {
        // One that is damaged there is sent again: the blocks it lacks are still here.
        var present = target.Where(item => item.State == SnapshotState.Ok).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var gone = deleted.ToHashSet(StringComparer.Ordinal);
        var candidates = source.Where(item => item.State == SnapshotState.Ok && !gone.Contains(item.Id)).ToList();
        var newest = candidates.Concat(target.Where(item => candidates.All(candidate => candidate.Id != item.Id)))
            .OrderByDescending(item => item.CreatedUtc).Take(Math.Max(1, rule.KeepAtLeast)).Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        return [.. candidates
            .Where(item => !present.Contains(item.Id) && (item.Protected || newest.Contains(item.Id) || now - item.CreatedUtc <= TimeSpan.FromDays(rule.Days)))
            .OrderBy(item => item.CreatedUtc)];
    }

    /// <summary>Reads from the source and sends to the target at the same time. Returns the bytes that were sent.</summary>
    private static async Task<long> CopyBlocksAsync(SnapshotDocument document, IRepositorySession source, IRepositorySession target, Action<long> sent, CancellationToken cancellationToken)
    {
        var reader = new RepositoryReader(source);
        await using var pipeline = new ChunkPipeline(target, MemoryShare.Of(MemoryBytes), Senders, cancellationToken) { IsAsked = true };
        var parent = target.Info.ParentIntact ? target.Info.Parent : null;
        // Parts and lists the last version there has as well: so is everything they name.
        HashSet<ChunkId> there = [.. parent?.Manifest.Select(part => part.Id) ?? [], .. parent?.Proxmox?.Archives.SelectMany(archive => archive.Lists.Concat(archive.Parts)) ?? []];
        var known = new HashSet<ChunkId>();
        var lastFlush = DateTimeOffset.UtcNow;

        await foreach (var (chunk, stored) in reader.ReadStoredAsync(MissingAsync(), item => item, cancellationToken)) await SendAsync(Checked(chunk.Id, stored));
        await pipeline.DrainAsync();
        sent(pipeline.SentBytes);
        return pipeline.SentBytes;

        async Task SendAsync(StoredChunk chunk)
        {
            await pipeline.AddAsync(chunk);
            sent(pipeline.SentBytes);
            if (DateTimeOffset.UtcNow - lastFlush < FlushInterval) return;
            await target.FlushAsync(cancellationToken);
            lastFlush = DateTimeOffset.UtcNow;
        }

        // Here and not only by the receiver: it is this version that is damaged, not the way to the second repository.
        static StoredChunk Checked(ChunkId id, StoredChunk? chunk)
        {
            try { ChunkCodec.Verify(chunk ?? throw new RepositoryDamagedException($"Im Repository fehlt der Block {id}.", [id])); }
            catch (InvalidDataException ex) { throw new RepositoryDamagedException(ex.Message, [id]); }
            return chunk;
        }

        // False for a block that is there, or was asked for already.
        bool IsNew(ChunkId id)
        {
            if (known.Count >= RememberedBlocks) known.Clear();
            return !there.Contains(id) && known.Add(id);
        }

        async Task<List<ChunkRef>> AskAsync(List<ChunkRef> blocks)
        {
            var missing = await target.MissingAsync([.. blocks.Select(block => block.Id)], cancellationToken);
            return [.. blocks.Where((_, index) => missing[index])];
        }

        async IAsyncEnumerable<ChunkRef> MissingAsync()
        {
            var open = new List<ChunkRef>();
            await foreach (var block in NamedAsync())
            {
                if (!IsNew(block.Id)) continue;
                open.Add(block);
                if (open.Count < RepositoryWire.MaximumMissing) continue;
                foreach (var missing in await AskAsync(open)) yield return missing;
                open.Clear();
            }
            if (open.Count == 0) yield break;
            foreach (var missing in await AskAsync(open)) yield return missing;
        }

        async IAsyncEnumerable<ChunkRef> NamedAsync()
        {
            var places = document.Manifest.Select((part, index) => (part.Id, Next: index + 1)).GroupBy(item => item.Id).ToDictionary(item => item.Key, item => item.First().Next);
            await using var last = new LastManifest(target.IsRemote ? parent : null, document, reader, cancellationToken);
            await foreach (var (id, part) in MetadataAsync(document.Manifest.Select(item => new ChunkRef(item.Id, item.Length))))
            {
                known.UnionWith(await last.ReadToAsync(places[id]));
                var lists = new List<ChunkRef>();
                foreach (var entry in ManifestCodec.Read(part.Span).ToList())
                {
                    foreach (var block in entry.Content) yield return block;
                    lists.AddRange(entry.Lists.Select(list => new ChunkRef(list, 0)));
                }
                await foreach (var (_, list) in MetadataAsync(lists))
                    foreach (var block in ChunkList.Decode(list.Span)) yield return block;
            }
            foreach (var archive in document.Proxmox?.Archives ?? [])
            {
                foreach (var part in archive.Parts) yield return new ChunkRef(part, FastCdc.Normal);
                await foreach (var (_, list) in MetadataAsync(archive.Lists.Select(list => new ChunkRef(list, 0))))
                    foreach (var block in ChunkList.Decode(list.Span)) yield return block;
            }
        }

        // Read in any case, also when the target has it, because it names the blocks behind it.
        async IAsyncEnumerable<(ChunkId Id, ReadOnlyMemory<byte> Content)> MetadataAsync(IEnumerable<ChunkRef> all)
        {
            foreach (var blocks in all.Where(block => IsNew(block.Id)).Chunk(RepositoryWire.MaximumMissing))
            {
                var missing = (await AskAsync([.. blocks])).Select(block => block.Id).ToHashSet();
                await foreach (var (block, stored) in reader.ReadStoredAsync(blocks.ToAsyncEnumerable(), item => item, cancellationToken))
                {
                    var chunk = Checked(block.Id, stored);
                    if (missing.Contains(chunk.Id)) await SendAsync(chunk);
                    yield return (chunk.Id, ChunkCodec.Decode(chunk));
                }
            }
        }
    }

    /// <summary>
    /// The blocks the last version at the target names in those parts of its manifest that are different now. Read here, where the original is, they need not be asked for over the line.
    /// </summary>
    private sealed class LastManifest : IAsyncDisposable
    {
        private readonly SnapshotDocument _document;
        private readonly List<ManifestRef> _parts;
        private readonly IAsyncEnumerator<(int Index, ReadOnlyMemory<byte> Content)> _content;
        private int _next;

        public LastManifest(SnapshotDocument? last, SnapshotDocument document, RepositoryReader reader, CancellationToken cancellationToken)
        {
            _document = document;
            var same = document.Manifest.Select(part => part.Id).ToHashSet();
            _parts = [.. (last?.Manifest ?? []).Where(part => !same.Contains(part.Id))];
            // The source may have deleted it, or parts of it may be damaged: then the target is asked.
            _content = KnownVersion.ReadPartsAsync(reader, _parts, 0, _ => { }, cancellationToken).GetAsyncEnumerator(cancellationToken);
        }

        /// <summary>Up to where this part of the document begins.</summary>
        public async Task<List<ChunkId>> ReadToAsync(int part)
        {
            var ids = new List<ChunkId>();
            while (_next < _parts.Count && (part >= _document.Manifest.Count || Compare(_parts[_next], _document.Manifest[part]) < 0) && await _content.MoveNextAsync())
            {
                _next = _content.Current.Index + 1;
                ManifestCodec.ReadReferences(_content.Current.Content.Span, ids, ids);
            }
            return ids;
        }

        private static int Compare(ManifestRef left, ManifestRef right) => ManifestOrder.CompareFolders(left.Folder, right.Folder) is var order and not 0 ? order : string.CompareOrdinal(left.Name, right.Name);

        public ValueTask DisposeAsync() => _content.DisposeAsync();
    }
}
