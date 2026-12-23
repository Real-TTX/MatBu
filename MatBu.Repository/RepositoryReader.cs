using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace MatBu.Services.Repository;

/// <summary>
/// Reads versions through a session, wherever the repository is: entries of a manifest, one folder of it, the content of a file. Every block is checked here
/// again, on the computer that uses it. Manifests go through a cache on this computer, data does not.
/// </summary>
public sealed class RepositoryReader(IRepositorySession session, MetadataCache? cache = null)
{
    // Asked for at once; the answer brings about 8 MiB of it and the rest is asked for again.
    private const int DataBatch = 32;
    private const long DataBytes = 8L * 1024 * 1024;
    private const int MetadataBatch = 16;
    /// <summary>So many requests of this size are on their way over a line: one alone waits a round trip for every answer, and gets only a part of a line that loses packets.</summary>
    internal const int RemoteRequests = 4;
    internal const long RemoteBytes = 4L * 1024 * 1024;

    /// <summary>Blocks that were fetched before anyone asked for them, or null when that did not work.</summary>
    private Task<Dictionary<ChunkId, StoredChunk>?>? Fetched { get; init; }
    private LineLoad Line { get; init; } = new(session.IsRemote);

    public bool IsRemote => session.IsRemote;

    /// <summary>The plain content of these blocks, in their order. <see cref="RepositoryDamagedException"/> names a block that is missing or damaged.</summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync(IReadOnlyList<ChunkId> ids, bool isMetadata, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var position = 0;
        while (position < ids.Count)
        {
            if (isMetadata && cache?.TryGet(ids[position]) is { } cached && TryDecode(cached, out var known))
            {
                position++;
                yield return known;
                continue;
            }
            var batch = ids.Skip(position).Take(isMetadata ? MetadataBatch : DataBatch).ToList();
            var chunks = await session.ReadAsync(batch, cancellationToken);
            if (chunks.Count == 0) throw new RepositoryException("Das Repository hat keinen Block geliefert.");
            foreach (var chunk in chunks)
            {
                if (chunk.Id != ids[position]) throw new RepositoryException("Das Repository hat einen anderen Block geliefert als verlangt.");
                if (!TryDecode(chunk, out var plain)) throw new RepositoryDamagedException($"Der Block {chunk.Id} ist beschädigt.", [chunk.Id]);
                if (isMetadata) cache?.Add(chunk);
                position++;
                yield return plain;
            }
        }
    }

    public async Task<ReadOnlyMemory<byte>> ReadOneAsync(ChunkId id, bool isMetadata, CancellationToken cancellationToken)
    {
        await foreach (var content in ReadAsync([id], isMetadata, cancellationToken)) return content;
        throw new RepositoryException("Das Repository hat keinen Block geliefert.");
    }

    /// <summary>
    /// The content of these blocks with their places in a file, in their order; null for one that is missing or damaged. Over a line the next ones are fetched while the first
    /// are being used.
    /// </summary>
    public async IAsyncEnumerable<(long Place, ChunkRef Chunk, ReadOnlyMemory<byte>? Content)> ReadPlacesAsync(IAsyncEnumerable<(long Place, ChunkRef Chunk)> wanted, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var ((place, chunk), stored) in ReadStoredAsync(wanted, item => item.Chunk, cancellationToken))
            yield return (place, chunk, stored is not null && TryDecode(stored, out var plain) ? plain : null);
    }

    /// <summary>The same in the stored form, unchecked; null for a block that is missing.</summary>
    internal async IAsyncEnumerable<(T Item, StoredChunk? Chunk)> ReadStoredAsync<T>(IAsyncEnumerable<T> wanted, Func<T, ChunkRef> chunkOf, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var (mostRequests, mostBytes) = session.IsRemote ? (RemoteRequests, RemoteBytes) : (1, DataBytes);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var requests = new Queue<(List<T> Items, Task<IReadOnlyList<StoredChunk>?> Answer)>();
        try
        {
            await using var source = wanted.GetAsyncEnumerator(cancellationToken);
            ExceptionDispatchInfo? error = null;
            var isEnd = false;
            while (true)
            {
                while (!isEnd && requests.Count < mostRequests)
                {
                    var items = new List<T>();
                    long bytes = 0;
                    try
                    {
                        while (items.Count < DataBatch && bytes < mostBytes && !(isEnd = !await source.MoveNextAsync()))
                        {
                            items.Add(source.Current);
                            bytes += chunkOf(source.Current).Length;
                        }
                    }
                    // A list of blocks is lost: what stands before it is still wanted.
                    catch (Exception ex) when (ex is RepositoryDamagedException or InvalidDataException) { (error, isEnd) = (ExceptionDispatchInfo.Capture(ex), true); }
                    if (items.Count > 0) requests.Enqueue((items, FetchAsync([.. items.Select(item => chunkOf(item).Id)], bytes, stop.Token)));
                }
                if (!requests.TryPeek(out var request)) break;
                var answer = await request.Answer;
                for (var index = 0; index < request.Items.Count; index++)
                {
                    var item = request.Items[index];
                    yield return (item, answer is null ? await FetchOneAsync(chunkOf(item), stop.Token) : answer[index]);
                }
                requests.Dequeue();
            }
            error?.Throw();
        }
        finally { await stop.CancelAsync(); }
    }

    /// <summary>These blocks in their order; null when one of them is missing, which spoils the answer for all.</summary>
    private async Task<IReadOnlyList<StoredChunk>?> FetchAsync(IReadOnlyList<ChunkId> ids, long bytes, CancellationToken cancellationToken)
    {
        if (Fetched is not null && await Fetched.WaitAsync(cancellationToken) is { } fetched && ids.All(fetched.ContainsKey)) return [.. ids.Select(id => fetched[id])];
        var chunks = new List<StoredChunk>(ids.Count);
        try
        {
            while (chunks.Count < ids.Count)
            {
                var answer = await Line.RunAsync(bytes, () => session.ReadAsync([.. ids.Skip(chunks.Count)], cancellationToken), cancellationToken);
                if (answer.Count == 0) throw new RepositoryException("Das Repository hat keinen Block geliefert.");
                foreach (var chunk in answer)
                {
                    if (chunk.Id != ids[chunks.Count]) throw new RepositoryException("Das Repository hat einen anderen Block geliefert als verlangt.");
                    chunks.Add(chunk);
                }
            }
        }
        catch (RepositoryDamagedException) { return null; }
        return chunks;
    }

    private async Task<StoredChunk?> FetchOneAsync(ChunkRef block, CancellationToken cancellationToken) => await FetchAsync([block.Id], block.Length, cancellationToken) is [var chunk] ? chunk : null;

    /// <summary>A reader for files with these blocks, which are fetched at once and together. Whatever goes wrong with that, each file asks for its own ones then.</summary>
    internal RepositoryReader FetchAhead(IReadOnlyCollection<ChunkId> ids, long bytes, CancellationToken cancellationToken)
    {
        return new RepositoryReader(session, cache) { Fetched = FetchAllAsync(), Line = Line };

        async Task<Dictionary<ChunkId, StoredChunk>?> FetchAllAsync()
        {
            try { return (await FetchAsync([.. ids], bytes, cancellationToken))?.ToDictionary(chunk => chunk.Id); }
            catch (Exception ex) when (ex is not RepositorySessionLostException && !cancellationToken.IsCancellationRequested) { return null; }
        }
    }

    /// <summary>All entries in the order of the manifest, from the part with this index on.</summary>
    public async IAsyncEnumerable<ManifestEntry> EntriesAsync(IReadOnlyList<ManifestRef> manifest, int fromPart = 0, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var ids = manifest.Skip(fromPart).Select(part => part.Id).ToList();
        await foreach (var part in ReadAsync(ids, isMetadata: true, cancellationToken))
            foreach (var entry in ManifestCodec.Read(part.Span))
                yield return entry;
    }

    /// <summary>What lies directly in this folder ("" = top), sorted by name; only the parts of the manifest that can contain it are read.</summary>
    public async Task<IReadOnlyList<ManifestEntry>> ListFolderAsync(IReadOnlyList<ManifestRef> manifest, string folder, CancellationToken cancellationToken)
    {
        var result = new List<ManifestEntry>();
        await foreach (var entry in EntriesAsync(manifest, FindPart(manifest, folder, ""), cancellationToken))
        {
            var order = ManifestOrder.CompareFolders(entry.Folder, folder);
            if (order > 0) break;
            if (order == 0) result.Add(entry);
        }
        return result;
    }

    /// <summary>One entry by its path; null when the version does not have it.</summary>
    public async Task<ManifestEntry?> FindAsync(IReadOnlyList<ManifestRef> manifest, string path, CancellationToken cancellationToken)
    {
        var (folder, name) = ManifestOrder.Split(path);
        await foreach (var entry in EntriesAsync(manifest, FindPart(manifest, folder, name), cancellationToken))
        {
            var order = entry.CompareTo(folder, name);
            if (order == 0) return entry;
            if (order > 0) return null;
        }
        return null;
    }

    /// <summary>The entry itself (unless it is the top) and everything below it, in the order of the manifest.</summary>
    public async IAsyncEnumerable<ManifestEntry> SubtreeAsync(IReadOnlyList<ManifestRef> manifest, string path, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (path.Length > 0)
        {
            if (await FindAsync(manifest, path, cancellationToken) is not { } root) yield break;
            yield return root;
            if (root.Type != EntryType.Folder) yield break;
        }
        await foreach (var entry in EntriesAsync(manifest, FindPart(manifest, path, ""), cancellationToken))
        {
            if (ManifestOrder.IsWithin(entry.Folder, path)) yield return entry;
            else if (ManifestOrder.CompareFolders(entry.Folder, path) > 0) yield break;
        }
    }

    /// <summary>The blocks of a file, in order, also when they lie in lists.</summary>
    public async IAsyncEnumerable<ChunkRef> ContentAsync(ManifestEntry entry, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var chunk in entry.Content) yield return chunk;
        await foreach (var list in ReadAsync(entry.Lists, isMetadata: true, cancellationToken))
            foreach (var chunk in ChunkList.Decode(list.Span))
                yield return chunk;
    }

    /// <summary>The content of a file block by block; together they are exactly <see cref="ManifestEntry.Size"/> bytes.</summary>
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFileAsync(ManifestEntry entry, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var (_, chunk, content) in ReadPlacesAsync(PlacesAsync(), cancellationToken)) yield return content ?? throw Damaged(chunk.Id);

        async IAsyncEnumerable<(long, ChunkRef)> PlacesAsync()
        {
            await foreach (var chunk in ContentAsync(entry, cancellationToken)) yield return (0, chunk);
        }
    }

    internal static RepositoryDamagedException Damaged(ChunkId id) => new($"Der Block {id} fehlt oder ist beschädigt.", [id]);

    /// <summary>The last part whose first entry does not come after this place.</summary>
    private static int FindPart(IReadOnlyList<ManifestRef> manifest, string folder, string name)
    {
        int low = 0, high = manifest.Count - 1, found = 0;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var order = ManifestOrder.CompareFolders(manifest[middle].Folder, folder);
            if (order == 0) order = string.CompareOrdinal(manifest[middle].Name, name);
            if (order <= 0)
            {
                found = middle;
                low = middle + 1;
            }
            else high = middle - 1;
        }
        return found;
    }

    private static bool TryDecode(StoredChunk chunk, out ReadOnlyMemory<byte> plain)
    {
        try
        {
            plain = ChunkCodec.Decode(chunk);
            return true;
        }
        catch (InvalidDataException)
        {
            plain = default;
            return false;
        }
    }
}
