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
/// A pack that is being filled, in memory: a write that fails half way (a NAS that restarts) is simply repeated from the start, and no unfinished
/// file has to be continued. Not thread-safe; the engine guards it.
/// </summary>
internal sealed class PackBuilder
{
    private readonly List<ReadOnlyMemory<byte>> _parts = [];
    private readonly List<PackEntry> _entries = [];
    private readonly Dictionary<ChunkId, int> _positions = [];
    private readonly List<StoredChunk> _chunks = [];

    public PackBuilder(ChunkKind kind)
    {
        Kind = kind;
        var header = PackFormat.CreateHeader(kind);
        _parts.Add(header);
        Length = header.Length;
    }

    public ChunkKind Kind { get; }
    public long Length { get; private set; }
    public int Count => _entries.Count;
    public bool IsFull => Length >= PackFormat.TargetLength || Count >= PackFormat.MaximumRecords;
    public IReadOnlyList<PackEntry> Entries => _entries;
    /// <summary>The sessions whose blocks are in this pack: if it cannot be written, they are the ones that lost something.</summary>
    public HashSet<object> Contributors { get; } = [];

    /// <summary>The block's data must not change after this call; it is not copied.</summary>
    public void Add(StoredChunk chunk)
    {
        var header = new byte[PackFormat.RecordHeaderLength];
        PackFormat.WriteRecordHeader(header, chunk);
        _positions.Add(chunk.Id, _entries.Count);
        _entries.Add(new PackEntry(chunk.Id, Length, chunk.RawLength, chunk.Data.Length, chunk.Encoding));
        _chunks.Add(chunk);
        _parts.Add(header);
        _parts.Add(chunk.Data);
        Length += header.Length + chunk.Data.Length;
    }

    public StoredChunk? Find(ChunkId id) => _positions.TryGetValue(id, out var index) ? _chunks[index] : null;

    /// <summary>The complete file in pieces, and its name: the SHA-256 of all of it.</summary>
    public (IReadOnlyList<ReadOnlyMemory<byte>> Content, ChunkId Id, long Length) Finish()
    {
        var content = new List<ReadOnlyMemory<byte>>(_parts) { PackFormat.CreateTable(_entries, Length) };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long length = 0;
        foreach (var part in content)
        {
            hash.AppendData(part.Span);
            length += part.Length;
        }
        return (content, new ChunkId(hash.GetHashAndReset()), length);
    }
}
