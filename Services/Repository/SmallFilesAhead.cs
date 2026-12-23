using System.Runtime.CompilerServices;

namespace MatBu.Services.Repository;

/// <summary>
/// The entries of a version in their order. Over a line the blocks of the small files among them are fetched before their turn, those of many files in one request: asking for
/// each file alone takes a round trip per file, however fast the line is.
/// <para>Never for more files than were written in a row before. What lies at the target already is only compared, so of what is fetched at most half is in vain.</para>
/// </summary>
internal sealed class SmallFilesAhead(RepositoryReader reader, long smallFile, CancellationToken cancellationToken)
{
    // Of the 256 blocks a request may name; one file has up to 17.
    private const int MostBlocks = 240;
    private const int MostEntries = 4096;
    private int _written, _ahead, _groups;
    private bool _isLongNext;

    /// <summary>Files whose blocks come in the same answer. Its memory is free when the last of them is written.</summary>
    internal sealed class Group
    {
        public int Files;
    }

    public async IAsyncEnumerable<(ManifestEntry Entry, RepositoryReader Reader, Group? Group)> RunAsync(IAsyncEnumerable<ManifestEntry> entries, [EnumeratorCancellation] CancellationToken enumeratorToken = default)
    {
        if (!reader.IsRemote)
        {
            await foreach (var entry in entries) yield return (entry, reader, null);
            yield break;
        }
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var source = entries.GetAsyncEnumerator(enumeratorToken);
        var next = new Queue<(ManifestEntry Entry, RepositoryReader Reader, Group? Group)>();
        var (isEnd, isDone) = (false, false);
        try
        {
            while (true)
            {
                while (!isEnd && !_isLongNext && next.Count < MostEntries && Volatile.Read(ref _groups) < RepositoryReader.RemoteRequests && Volatile.Read(ref _written) - Volatile.Read(ref _ahead) is > 0 and var files)
                    isEnd = !await FillAsync(source, next, files, stop.Token);
                if (next.Count == 0 && !isEnd)
                {
                    if (await source.MoveNextAsync()) next.Enqueue((source.Current, reader, null));
                    else isEnd = true;
                }
                if (!next.TryDequeue(out var item)) break;
                yield return item;
                if (IsLong(item.Entry)) _isLongNext = false;
            }
            isDone = true;
        }
        // At the end the last files are still being written.
        finally { if (!isDone) await stop.CancelAsync(); }
    }

    private bool IsLong(ManifestEntry entry) => entry.Type == EntryType.File && entry.Size > smallFile;

    /// <summary>Another request, and the entries up to the last file in it. A long file ends it: that one is written alone and needs the memory. False: there are no more entries.</summary>
    private async Task<bool> FillAsync(IAsyncEnumerator<ManifestEntry> source, Queue<(ManifestEntry, RepositoryReader, Group?)> next, int mostFiles, CancellationToken stop)
    {
        var entries = new List<ManifestEntry>();
        var ids = new HashSet<ChunkId>();
        var files = 0;
        long bytes = 0;
        var isEnd = false;
        while (files < mostFiles && ids.Count < MostBlocks && bytes < RepositoryReader.RemoteBytes && next.Count + entries.Count < MostEntries && !(isEnd = !await source.MoveNextAsync()))
        {
            var entry = source.Current;
            entries.Add(entry);
            if (_isLongNext = IsLong(entry)) break;
            if (!IsFetched(entry)) continue;
            files++;
            foreach (var chunk in entry.Content)
                if (ids.Add(chunk.Id)) bytes += chunk.Length;
        }
        var group = files == 0 ? null : new Group { Files = files };
        if (group is not null)
        {
            Interlocked.Increment(ref _groups);
            Interlocked.Add(ref _ahead, files);
        }
        var ahead = group is null ? reader : reader.FetchAhead(ids, bytes, stop);
        foreach (var entry in entries) next.Enqueue(IsFetched(entry) ? (entry, ahead, group) : (entry, reader, null));
        return !isEnd;
    }

    private bool IsFetched(ManifestEntry entry) => entry.Type == EntryType.File && entry.Content.Count > 0 && !IsLong(entry);

    /// <summary>A file with content is done. <paramref name="isUnchanged"/>: null when it could not be written.</summary>
    public void Finished(Group? group, bool? isUnchanged)
    {
        if (isUnchanged == true) Interlocked.Exchange(ref _written, 0);
        else if (isUnchanged == false) Interlocked.Increment(ref _written);
        if (group is null) return;
        Interlocked.Decrement(ref _ahead);
        if (Interlocked.Decrement(ref group.Files) == 0) Interlocked.Decrement(ref _groups);
    }
}
