using System.Buffers.Binary;
using System.Text;

namespace MatBu.Services.Repository;

/// <summary>
/// How many of the files that are gone from the source are there under another name, with exactly the content they had. Only those are no loss: what malware has
/// encrypted and renamed has another content, and its messages in every folder were in no version before. Eight bytes per file are kept.
/// </summary>
internal sealed class RenamedFiles
{
    // Beyond that the rest counts as gone.
    private const int Limit = 2_000_000;
    private readonly List<ulong> _gone = [], _added = [];

    public void AddGone(ManifestEntry entry) => Add(_gone, entry);
    public void AddNew(ManifestEntry entry) => Add(_added, entry);

    private static void Add(List<ulong> list, ManifestEntry entry)
    {
        if (list.Count < Limit && !EntryWarnings.IsWithoutContent(entry)) list.Add(KeyOf(entry));
    }

    /// <summary>At the end of the run. A content that was there twice may come back twice.</summary>
    public long Count()
    {
        _gone.Sort();
        _added.Sort();
        long count = 0;
        for (int gone = 0, added = 0; gone < _gone.Count && added < _added.Count;)
        {
            if (_gone[gone] == _added[added]) (count, gone, added) = (count + 1, gone + 1, added + 1);
            else if (_gone[gone] < _added[added]) gone++;
            else added++;
        }
        return count;
    }

    private static ulong KeyOf(ManifestEntry entry)
    {
        // A second name of a file has no content of its own, but it keeps its name when only the folder is renamed.
        if (entry.Type == EntryType.HardLink) return Mix(1, ChunkId.Of(Encoding.UTF8.GetBytes(entry.Name)));
        var key = (ulong)entry.Size;
        foreach (var chunk in entry.Content) key = Mix(key, chunk.Id);
        foreach (var list in entry.Lists) key = Mix(key, list);
        return key;
    }

    private static ulong Mix(ulong key, ChunkId id)
    {
        Span<byte> bytes = stackalloc byte[ChunkId.Size];
        id.CopyTo(bytes);
        return (key ^ BinaryPrimitives.ReadUInt64LittleEndian(bytes)) * 0x9E3779B97F4A7C15;
    }
}
