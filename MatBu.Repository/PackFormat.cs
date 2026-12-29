using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MatBu.Services.Repository;

/// <summary>Where a block lies in a pack; <see cref="Offset"/> is the start of its record (the 48-byte head, then the stored bytes).</summary>
public readonly record struct PackEntry(ChunkId Id, long Offset, int RawLength, int StoredLength, ChunkEncoding Encoding);

/// <summary>
/// The pack file (docs/REPOSITORY-FORMAT.md, little endian): head 16 bytes, records of 48 bytes + data, a table with 52 bytes per record and a
/// trailer of 64 bytes. The table at the end makes the index rebuildable, the head of every record makes even a pack without its end readable.
/// </summary>
public static class PackFormat
{
    public const int HeaderLength = 16;
    public const int RecordHeaderLength = 48;
    public const int TableEntryLength = 52;
    public const int TrailerLength = 64;
    public const int MaximumRecords = 16_384;
    /// <summary>A pack is closed as soon as it has this size; it may be one block larger.</summary>
    public const int TargetLength = 32 * 1024 * 1024;

    private static ReadOnlySpan<byte> HeaderMagic => "MBPACK01"u8;
    private static ReadOnlySpan<byte> RecordMagic => "MBCK"u8;
    private static ReadOnlySpan<byte> TrailerMagic => "MBPEND01"u8;

    public static byte[] CreateHeader(ChunkKind kind)
    {
        var header = new byte[HeaderLength];
        HeaderMagic.CopyTo(header);
        header[8] = (byte)kind;
        return header;
    }

    public static ChunkKind ReadHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderLength || !header[..8].SequenceEqual(HeaderMagic)) throw new InvalidDataException("Das ist keine Blockdatei von MatBu.");
        return header[8] is 1 or 2 ? (ChunkKind)header[8] : throw new InvalidDataException("Unbekannte Art der Blockdatei.");
    }

    public static void WriteRecordHeader(Span<byte> target, StoredChunk chunk)
    {
        target[..RecordHeaderLength].Clear();
        RecordMagic.CopyTo(target);
        target[4] = (byte)chunk.Encoding;
        target[5] = (byte)chunk.Kind;
        BinaryPrimitives.WriteUInt32LittleEndian(target[8..], (uint)chunk.RawLength);
        BinaryPrimitives.WriteUInt32LittleEndian(target[12..], (uint)chunk.Data.Length);
        chunk.Id.CopyTo(target[16..]);
    }

    /// <summary>Reads the head of a record and checks every length before anyone allocates memory for it.</summary>
    public static (ChunkId Id, ChunkKind Kind, ChunkEncoding Encoding, int RawLength, int StoredLength) ReadRecordHeader(ReadOnlySpan<byte> source)
    {
        if (source.Length < RecordHeaderLength || !source[..4].SequenceEqual(RecordMagic)) throw new InvalidDataException("Der Kopf eines Blocks ist beschädigt.");
        var encoding = (ChunkEncoding)source[4];
        if (encoding is not (ChunkEncoding.Raw or ChunkEncoding.Zstd)) throw new InvalidDataException($"Unbekannte Kodierung {source[4]} eines Blocks.");
        var kind = (ChunkKind)source[5];
        if (kind is not (ChunkKind.Data or ChunkKind.Metadata)) throw new InvalidDataException($"Unbekannte Art {source[5]} eines Blocks.");
        var raw = BinaryPrimitives.ReadUInt32LittleEndian(source[8..]);
        var stored = BinaryPrimitives.ReadUInt32LittleEndian(source[12..]);
        if (raw > ChunkCodec.MaximumRawLength || stored > ChunkCodec.MaximumRawLength + 1024 * 1024 || encoding == ChunkEncoding.Raw && raw != stored)
            throw new InvalidDataException("Der Kopf eines Blocks enthält unzulässige Längen.");
        return (new ChunkId(source.Slice(16, ChunkId.Size)), kind, encoding, (int)raw, (int)stored);
    }

    public static byte[] CreateTable(IReadOnlyList<PackEntry> entries, long tableOffset)
    {
        var tableLength = entries.Count * TableEntryLength;
        var result = new byte[tableLength + TrailerLength];
        for (var index = 0; index < entries.Count; index++)
        {
            var row = result.AsSpan(index * TableEntryLength, TableEntryLength);
            var entry = entries[index];
            entry.Id.CopyTo(row);
            BinaryPrimitives.WriteUInt64LittleEndian(row[32..], (ulong)entry.Offset);
            BinaryPrimitives.WriteUInt32LittleEndian(row[40..], (uint)entry.RawLength);
            BinaryPrimitives.WriteUInt32LittleEndian(row[44..], (uint)entry.StoredLength);
            row[48] = (byte)entry.Encoding;
        }
        var trailer = result.AsSpan(tableLength);
        BinaryPrimitives.WriteUInt32LittleEndian(trailer, (uint)entries.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(trailer[4..], (uint)tableLength);
        SHA256.HashData(result.AsSpan(0, tableLength), trailer.Slice(8, 32));
        BinaryPrimitives.WriteUInt64LittleEndian(trailer[40..], (ulong)tableOffset);
        TrailerMagic.CopyTo(trailer[56..]);
        return result;
    }

    /// <summary>Reads the trailer: where the table starts and how long it is.</summary>
    public static (long TableOffset, int TableLength, int Count) ReadTrailer(ReadOnlySpan<byte> trailer, long fileLength)
    {
        if (trailer.Length != TrailerLength || !trailer[56..].SequenceEqual(TrailerMagic)) throw new InvalidDataException("Die Blockdatei ist unvollständig.");
        var count = BinaryPrimitives.ReadUInt32LittleEndian(trailer);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(trailer[4..]);
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(trailer[40..]);
        if (count > MaximumRecords || length != count * TableEntryLength || offset + length + TrailerLength != (ulong)fileLength)
            throw new InvalidDataException("Das Inhaltsverzeichnis der Blockdatei passt nicht zu ihrer Größe.");
        return ((long)offset, (int)length, (int)count);
    }

    public static IReadOnlyList<PackEntry> ReadTable(ReadOnlySpan<byte> table, ReadOnlySpan<byte> trailer)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(table, hash);
        if (!hash.SequenceEqual(trailer.Slice(8, 32))) throw new InvalidDataException("Das Inhaltsverzeichnis der Blockdatei ist beschädigt.");
        var entries = new PackEntry[table.Length / TableEntryLength];
        for (var index = 0; index < entries.Length; index++)
        {
            var row = table.Slice(index * TableEntryLength, TableEntryLength);
            entries[index] = new PackEntry(
                new ChunkId(row[..32]),
                (long)BinaryPrimitives.ReadUInt64LittleEndian(row[32..]),
                (int)BinaryPrimitives.ReadUInt32LittleEndian(row[40..]),
                (int)BinaryPrimitives.ReadUInt32LittleEndian(row[44..]),
                (ChunkEncoding)row[48]);
        }
        return entries;
    }
}

/// <summary>
/// The memory packs take while they are filled and written, those of all repositories in this process together. It follows what the container gets. A repository may always
/// fill one pack while another one is written, whatever the others do, so a slow target slows down nobody else; only what goes beyond needs room below the limit. Where memory
/// is scarce everything does, and packs are half as large. The next pack gets the pieces of the last one.
/// </summary>
internal sealed class PackMemory(long limit, bool isScarce = false)
{
    public static PackMemory Shared { get; } = For(MemoryShare.Available);
    private const int PieceLength = FileContent.PieceLength;
    private readonly Lock _gate = new();
    private readonly Stack<byte[]> _free = [];
    private long _used;

    /// <summary>Half of what the runtime takes at most, less what is needed beside it: a job, and the second copy of another one. Four packs are enough for any target.</summary>
    public static long LimitFor(long available) => Math.Clamp(available / 2 - 3 * MemoryShare.Least, MemoryShare.Least, 4L * PackFormat.TargetLength);

    public static PackMemory For(long available) => new(LimitFor(available), MemoryShare.IsScarce(available));

    /// <summary>A pack is full when it has reached this.</summary>
    public int PackLength => isScarce ? PackFormat.TargetLength / 2 : PackFormat.TargetLength;
    public long Used { get { lock (_gate) return _used; } }
    /// <param name="writing">So many packs of the repository are being written.</param>
    public bool HasRoomFor(long bytes, int writing) => writing == 0 || writing == 1 && !isScarce || Used + bytes <= limit;

    public byte[] Take()
    {
        lock (_gate)
        {
            var piece = _free.TryPop(out var free) ? free : GC.AllocateUninitializedArray<byte>(PieceLength);
            _used += PieceLength;
            return piece;
        }
    }

    public void Give(List<byte[]> pieces)
    {
        lock (_gate)
        {
            _used -= pieces.Count * (long)PieceLength;
            // One pack of them is enough, and once nothing is in work others need the memory.
            foreach (var piece in pieces.TakeWhile(_ => _free.Count < PackLength / PieceLength)) _free.Push(piece);
            if (_used == 0) _free.Clear();
        }
    }
}

/// <summary>
/// A pack that is being filled, in memory: a write that fails half way (a NAS that restarts) is simply repeated from the start, and no unfinished
/// file has to be continued. It lies in pieces that are used again for the next pack. Not thread-safe; the engine guards it.
/// </summary>
internal sealed class PackBuilder : IDisposable
{
    private const int PieceLength = FileContent.PieceLength;
    private readonly PackMemory _memory;
    private readonly List<byte[]> _pieces = [];
    private readonly List<PackEntry> _entries = [];
    private readonly Dictionary<ChunkId, int> _positions = [];

    public PackBuilder(ChunkKind kind, PackMemory memory)
    {
        _memory = memory;
        Kind = kind;
        MakeRoom(PackFormat.HeaderLength);
        Append(PackFormat.CreateHeader(kind));
    }

    public ChunkKind Kind { get; }
    public long Length { get; private set; }
    public int Count => _entries.Count;
    public bool IsFull => Length >= _memory.PackLength || Count >= PackFormat.MaximumRecords;
    public IReadOnlyList<PackEntry> Entries => _entries;
    /// <summary>The sessions whose blocks are in this pack: if it cannot be written, they are the ones that lost something.</summary>
    public HashSet<object> Contributors { get; } = [];

    /// <summary>Takes a copy of the block.</summary>
    public void Add(StoredChunk chunk)
    {
        // Whatever may fail for lack of memory comes first: half a block would make the whole pack useless.
        MakeRoom(PackFormat.RecordHeaderLength + chunk.Data.Length);
        _positions.Add(chunk.Id, _entries.Count);
        _entries.Add(new PackEntry(chunk.Id, Length, chunk.RawLength, chunk.Data.Length, chunk.Encoding));
        Span<byte> header = stackalloc byte[PackFormat.RecordHeaderLength];
        PackFormat.WriteRecordHeader(header, chunk);
        Append(header);
        Append(chunk.Data.Span);
    }

    public bool Contains(ChunkId id) => _positions.ContainsKey(id);

    /// <summary>A copy of a block in it.</summary>
    public StoredChunk Read(ChunkId id)
    {
        var entry = _entries[_positions[id]];
        var data = new byte[entry.StoredLength];
        var offset = entry.Offset + PackFormat.RecordHeaderLength;
        for (var done = 0; done < data.Length;)
        {
            var (piece, from) = Math.DivRem(offset + done, PieceLength);
            var count = Math.Min(data.Length - done, PieceLength - (int)from);
            _pieces[(int)piece].AsSpan((int)from, count).CopyTo(data.AsSpan(done));
            done += count;
        }
        return new StoredChunk(id, Kind, entry.Encoding, entry.RawLength, data);
    }

    /// <summary>The complete file, whose hash is its name. Only until this pack is disposed.</summary>
    public FileContent Finish()
    {
        var parts = new List<ReadOnlyMemory<byte>>();
        for (var index = 0; index * (long)PieceLength < Length; index++) parts.Add(_pieces[index].AsMemory(0, (int)Math.Min(PieceLength, Length - index * (long)PieceLength)));
        parts.Add(PackFormat.CreateTable(_entries, Length));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in parts) hash.AppendData(part.Span);
        return new MemoryContent(parts, new ChunkId(hash.GetHashAndReset()));
    }

    private void MakeRoom(int length)
    {
        while (_pieces.Count * (long)PieceLength < Length + length) _pieces.Add(_memory.Take());
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        while (data.Length > 0)
        {
            var (piece, from) = Math.DivRem(Length, PieceLength);
            var target = _pieces[(int)piece].AsSpan((int)from, Math.Min(data.Length, PieceLength - (int)from));
            data[..target.Length].CopyTo(target);
            data = data[target.Length..];
            Length += target.Length;
        }
    }

    /// <summary>Gives the memory back.</summary>
    public void Dispose()
    {
        _memory.Give(_pieces);
        _pieces.Clear();
    }
}
