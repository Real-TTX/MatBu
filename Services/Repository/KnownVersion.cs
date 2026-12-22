using System.Runtime.CompilerServices;

namespace MatBu.Services.Repository;

/// <summary>Finds out which blocks of known entries the repository lacks, thousands per question. Whatever it has is kept from cleanup from then on.</summary>
internal sealed class BlockCheck(IRepositorySession session, RepositoryReader reader)
{
    private const int BatchSize = 4096;
    private readonly HashSet<ChunkId> _missing = [];
    private readonly List<ChunkId> _open = [];

    public int MissingCount => _missing.Count;

    public void Clear() => _missing.Clear();

    /// <summary>Asks for every block the entries in this part of a manifest name.</summary>
    public async Task AddPartAsync(ReadOnlyMemory<byte> part, CancellationToken cancellationToken)
    {
        List<ChunkId> content = [], lists = [];
        ManifestCodec.ReadReferences(part.Span, content, lists);
        await AddAsync(content, lists, cancellationToken);
    }

    public async Task AddAsync(IEnumerable<ChunkId> content, IEnumerable<ChunkId> lists, CancellationToken cancellationToken)
    {
        foreach (var id in content) await AskAsync(id, cancellationToken);
        foreach (var list in lists)
        {
            await AskAsync(list, cancellationToken);
            // A list counts as missing as soon as one of its blocks is.
            try
            {
                var ids = ChunkList.Decode((await reader.ReadOneAsync(list, isMetadata: true, cancellationToken)).Span).Select(chunk => chunk.Id).ToList();
                if ((await session.MissingAsync(ids, cancellationToken)).Contains(true)) _missing.Add(list);
            }
            catch (RepositoryDamagedException) { _missing.Add(list); }
        }
        if (_open.Count > 0) await FlushAsync(cancellationToken);
    }

    /// <summary>After everything about the entry was asked: whether all of its blocks are there.</summary>
    public bool IsComplete(ManifestEntry entry) => _missing.Count == 0 || !entry.Content.Any(chunk => _missing.Contains(chunk.Id)) && !entry.Lists.Any(_missing.Contains);
    public bool IsMissing(ChunkId id) => _missing.Contains(id);

    private async Task AskAsync(ChunkId id, CancellationToken cancellationToken)
    {
        _open.Add(id);
        if (_open.Count == BatchSize) await FlushAsync(cancellationToken);
    }

    private async Task FlushAsync(CancellationToken cancellationToken)
    {
        var missing = await session.MissingAsync(_open, cancellationToken);
        for (var index = 0; index < missing.Length; index++)
            if (missing[index]) _missing.Add(_open[index]);
        _open.Clear();
    }
}

/// <summary>An entry of an earlier version or of an interrupted run. <see cref="IsComplete"/>: all of its blocks are there.</summary>
internal sealed record KnownEntry(ManifestEntry Entry, bool IsComplete, ScanWindow Scan, long RunNumber);

/// <summary>
/// The entries of the last version, or those an interrupted run had finished, read alongside the scan of the source: both have the same order, and only one
/// part of the manifest is in memory at a time.
/// </summary>
internal sealed class KnownVersion : IAsyncDisposable
{
    private readonly RepositoryReader _reader;
    private readonly IReadOnlyList<CheckpointPiece> _pieces;
    private readonly BlockCheck? _check;
    private readonly bool _isChecked;
    private readonly Action<ManifestRef> _damaged;
    private readonly IAsyncEnumerator<KnownEntry> _entries;
    private int _piece, _part;

    /// <param name="reader">Reads the parts of the manifest.</param>
    /// <param name="pieces">What the entries come from; of a later piece only what lies behind the end of the earlier ones counts.</param>
    /// <param name="check">Null = every block is known to be there.</param>
    /// <param name="isChecked">True: <paramref name="check"/> has already asked for everything; false: it asks part by part, just before the entries are used.</param>
    /// <param name="damaged">Called for a part that cannot be read; its entries are left out.</param>
    public KnownVersion(RepositoryReader reader, IReadOnlyList<CheckpointPiece> pieces, BlockCheck? check, bool isChecked, Action<ManifestRef> damaged, CancellationToken cancellationToken)
    {
        _reader = reader;
        _pieces = pieces;
        _check = check;
        _isChecked = isChecked;
        _damaged = damaged;
        _entries = ReadAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
    }

    /// <summary>The entry that comes next; null at the end. Valid after the first <see cref="MoveNextAsync"/>.</summary>
    public KnownEntry? Current { get; private set; }

    public async ValueTask MoveNextAsync() => Current = await _entries.MoveNextAsync() ? _entries.Current : null;

    /// <summary>Moves to this place and past it; returns the entry that stands exactly there.</summary>
    public async ValueTask<KnownEntry?> TakeAsync(ManifestEntry place)
    {
        while (Current is { } known)
        {
            var order = ManifestOrder.Compare(known.Entry, place);
            if (order > 0) return null;
            await MoveNextAsync();
            if (order == 0) return known;
        }
        return null;
    }

    /// <summary>What has not been passed yet, in the form of a checkpoint. It may reach back a little, which does not matter to whoever reads it.</summary>
    public IReadOnlyList<CheckpointPiece> Remaining =>
        Current is null || _piece >= _pieces.Count ? [] : [_pieces[_piece] with { Manifest = [.. _pieces[_piece].Manifest.Skip(_part)] }, .. _pieces.Skip(_piece + 1)];

    private async IAsyncEnumerable<KnownEntry> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ManifestEntry? last = null;
        for (_piece = 0; _piece < _pieces.Count; _piece++)
        {
            var piece = _pieces[_piece];
            _part = 0;
            await foreach (var (index, part) in ReadPartsAsync(_reader, piece.Manifest, 0, _damaged, cancellationToken))
            {
                _part = index;
                if (_check is not null && !_isChecked)
                {
                    _check.Clear();
                    await _check.AddPartAsync(part, cancellationToken);
                }
                foreach (var entry in ManifestCodec.Read(part.Span))
                    if (IsNew(entry)) yield return Known(entry);
            }
            _part = piece.Manifest.Count;
            foreach (var entry in ManifestCodec.Read(piece.Lines))
                if (IsNew(entry)) yield return Known(entry);

            bool IsNew(ManifestEntry entry)
            {
                if (last is not null && ManifestOrder.Compare(entry, last) <= 0) return false;
                last = entry;
                return true;
            }

            KnownEntry Known(ManifestEntry entry) => new(entry, _check?.IsComplete(entry) ?? true, piece.Scan, piece.RunNumber);
        }
    }

    /// <summary>The parts of a manifest from this one on. A part that is damaged or missing is reported and left out; the others are still good.</summary>
    public static async IAsyncEnumerable<(int Index, ReadOnlyMemory<byte> Content)> ReadPartsAsync(RepositoryReader reader, IReadOnlyList<ManifestRef> manifest, int from, Action<ManifestRef> damaged,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // A damaged block spoils the answer for all that were asked for together: then one at a time until the bad one is found.
        var single = false;
        for (var index = from; index < manifest.Count;)
        {
            var ids = manifest.Skip(index).Take(single ? 1 : int.MaxValue).Select(part => part.Id).ToList();
            await using var parts = reader.ReadAsync(ids, isMetadata: true, cancellationToken).GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool isThere;
                try { isThere = await parts.MoveNextAsync(); }
                catch (RepositoryDamagedException)
                {
                    if (single) damaged(manifest[index++]);
                    single = !single;
                    break;
                }
                if (!isThere) break;
                yield return (index++, parts.Current);
            }
        }
    }

    public ValueTask DisposeAsync() => _entries.DisposeAsync();
}
