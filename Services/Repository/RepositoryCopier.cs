namespace MatBu.Services.Repository;

public sealed record CopyProgress(int Version, int Versions, long SentBytes, string Name);

/// <param name="Copied">The number of versions that are in the second repository now.</param>
/// <param name="Problem">What was wrong with the others, for the user; empty when there were none.</param>
public sealed record CopyResult(int Copied, string Problem = "");

/// <summary>
/// Brings versions into a second repository: only blocks that are missing there, in the form they are stored in, with the same version id and date. A run
/// that was interrupted finds its blocks again, because it asks for each of them.
/// </summary>
public sealed class RepositoryCopier(ILogger<RepositoryCopier> logger)
{
    private const int Batch = 256;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMinutes(1);

    /// <param name="open">Opens a session on the source or on the second repository.</param>
    public async Task<CopyResult> RunAsync(
        string group, RetentionRule rule, Func<SessionRequest, Task<IRepositorySession>> openSource, Func<SessionRequest, Task<IRepositorySession>> openTarget,
        IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        IReadOnlyList<SnapshotInfo> wanted;
        await using (var source = await openSource(new SessionRequest { Purpose = SessionPurpose.Manage }))
        {
            var versions = await source.ListSnapshotsAsync(group, cancellationToken);
            if (versions.Count == 0) return new CopyResult(0);
            // The first copy creates the second repository, so it is opened like a backup.
            await using var target = await openTarget(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = "copy", IsCopy = true });
            if (target.Info.RepositoryId == source.Info.RepositoryId) throw new RepositoryException("Quelle und Ziel der Kopie sind dasselbe Repository.");
            wanted = Select(versions, await target.ListSnapshotsAsync(group, cancellationToken), await target.ListDeletedSnapshotsAsync(cancellationToken), rule, DateTimeOffset.UtcNow);
        }

        var copied = 0;
        long sent = 0;
        var failed = new List<string>();
        foreach (var version in wanted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var source = await openSource(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = version.Id });
            if (await source.GetSnapshotAsync(version.Id, cancellationToken) is not { } document) continue; // deleted meanwhile
            await using var target = await openTarget(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = document.RunId, IsCopy = true });
            try
            {
                await CopyBlocksAsync(document, source, target, bytes =>
                {
                    sent += bytes;
                    progress?.Report(new CopyProgress(copied + 1, wanted.Count, sent, version.Name));
                }, cancellationToken);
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
        return new CopyResult(copied, failed.Count == 0 ? "" : $"{failed.Count} von {wanted.Count} Versionen nicht kopiert, zuerst {failed[0]}");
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

    private static async Task CopyBlocksAsync(SnapshotDocument document, IRepositorySession source, IRepositorySession target, Action<long> copied, CancellationToken cancellationToken)
    {
        var lastFlush = DateTimeOffset.UtcNow;
        var waiting = new List<ChunkId>(Batch);

        async Task SendAsync(IReadOnlyList<ChunkId> ids, Func<StoredChunk, Task>? read = null)
        {
            var distinct = ids.Distinct().ToList();
            var missing = await target.MissingAsync(distinct, cancellationToken);
            // Metadata is read in any case, because it names the blocks behind it.
            var wanted = distinct.Where((_, index) => read is not null || missing[index]).ToList();
            var absent = distinct.Where((_, index) => missing[index]).ToHashSet();
            for (var position = 0; position < wanted.Count;)
            {
                var chunks = await source.ReadAsync(wanted.GetRange(position, Math.Min(32, wanted.Count - position)), cancellationToken);
                if (chunks.Count == 0) throw new RepositoryException("Das Repository hat keinen Block geliefert.");
                for (var index = 0; index < chunks.Count; index++)
                {
                    if (chunks[index].Id != wanted[position + index]) throw new RepositoryException("Das Repository hat einen anderen Block geliefert als verlangt.");
                    // Here and not only by the receiver: it is this version that is damaged, not the way to the second repository.
                    try { ChunkCodec.Verify(chunks[index]); }
                    catch (InvalidDataException ex) { throw new RepositoryDamagedException(ex.Message, [chunks[index].Id]); }
                }
                var news = chunks.Where(chunk => absent.Contains(chunk.Id)).ToList();
                if (news.Count > 0) await target.PutAsync(news, cancellationToken);
                copied(news.Sum(chunk => (long)chunk.Data.Length));
                if (read is not null)
                    foreach (var chunk in chunks) await read(chunk);
                position += chunks.Count;
            }
            if (DateTimeOffset.UtcNow - lastFlush < FlushInterval) return;
            await target.FlushAsync(cancellationToken);
            await source.KeepAliveAsync(cancellationToken);
            lastFlush = DateTimeOffset.UtcNow;
        }

        async Task AddAsync(ChunkId id)
        {
            waiting.Add(id);
            if (waiting.Count < Batch) return;
            var batch = waiting.ToArray();
            waiting.Clear();
            await SendAsync(batch);
        }

        async Task AddListAsync(StoredChunk list)
        {
            foreach (var chunk in ChunkList.Decode(ChunkCodec.Decode(list).Span)) await AddAsync(chunk.Id);
        }

        foreach (var part in document.Manifest)
            await SendAsync([part.Id], async chunk =>
            {
                foreach (var entry in ManifestCodec.Read(ChunkCodec.Decode(chunk).Span).ToList())
                {
                    foreach (var content in entry.Content) await AddAsync(content.Id);
                    foreach (var list in entry.Lists) await SendAsync([list], AddListAsync);
                }
            });
        foreach (var archive in document.Proxmox?.Archives ?? [])
        {
            foreach (var part in archive.Parts) await AddAsync(part);
            foreach (var list in archive.Lists) await SendAsync([list], AddListAsync);
        }
        await SendAsync(waiting);
    }
}
