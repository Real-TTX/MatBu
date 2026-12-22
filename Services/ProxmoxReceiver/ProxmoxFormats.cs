using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using MatBu.Services.Repository;
using ZstdSharp;

// The formats are tested on their own; to the rest of MatBu they are nobody's business.
[assembly: InternalsVisibleTo("MatBu.Tests")]

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>The CRC-32 of zlib and Ethernet (polynomial EDB88320), eight bytes at a time.</summary>
internal static class Crc32
{
    private static readonly uint[][] Tables = CreateTables();

    private static uint[][] CreateTables()
    {
        var tables = new uint[8][];
        for (var table = 0; table < 8; table++) tables[table] = new uint[256];
        for (uint value = 0; value < 256; value++)
        {
            var crc = value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            tables[0][value] = crc;
        }
        for (var value = 0; value < 256; value++)
            for (var table = 1; table < 8; table++)
                tables[table][value] = (tables[table - 1][value] >> 8) ^ tables[0][tables[table - 1][value] & 0xFF];
        return tables;
    }

    /// <summary>Continues with the result of the bytes before; 0 at the start.</summary>
    public static uint Append(uint crc, ReadOnlySpan<byte> data)
    {
        crc = ~crc;
        uint[] t0 = Tables[0], t1 = Tables[1], t2 = Tables[2], t3 = Tables[3], t4 = Tables[4], t5 = Tables[5], t6 = Tables[6], t7 = Tables[7];
        while (data.Length >= 8)
        {
            var low = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
            var high = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
            crc = t7[low & 0xFF] ^ t6[(low >> 8) & 0xFF] ^ t5[(low >> 16) & 0xFF] ^ t4[low >> 24] ^ t3[high & 0xFF] ^ t2[(high >> 8) & 0xFF] ^ t1[(high >> 16) & 0xFF] ^ t0[high >> 24];
            data = data[8..];
        }
        foreach (var value in data) crc = t0[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    public static uint Of(ReadOnlySpan<byte> data) => Append(0, data);
}

/// <summary>
/// How a Proxmox client packs a block or a small file: 8 bytes that say what it is, the CRC-32 of the rest (little endian), then the content as it is or as
/// one zstd frame. What was encrypted on the Proxmox host cannot be checked here and is refused.
/// </summary>
internal static class ProxmoxBlob
{
    public const int HeaderLength = 12;
    public const string EncryptedMessage = "Verschlüsselte Proxmox-Sicherungen kann MatBu nicht prüfen. Bitte im Storage den Schlüssel entfernen.";

    private static ReadOnlySpan<byte> Plain => [0x42, 0xab, 0x38, 0x07, 0xbe, 0x83, 0x70, 0xa1];
    private static ReadOnlySpan<byte> Zstd => [0x31, 0xb9, 0x58, 0x42, 0x6f, 0xb6, 0xa3, 0x7f];
    private static ReadOnlySpan<byte> Encrypted => [0x7b, 0x67, 0x85, 0xbe, 0x22, 0x2d, 0x4c, 0xf0];
    private static ReadOnlySpan<byte> EncryptedZstd => [0xe6, 0x59, 0x1b, 0xbf, 0x0b, 0xbf, 0xd8, 0x0b];

    /// <summary>The encoding and the checksum the data must have.</summary>
    public static (ChunkEncoding Encoding, uint Checksum) ReadHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderLength) throw new ReceiverException("Ein Block von Proxmox ist unvollständig.");
        var magic = header[..8];
        if (magic.SequenceEqual(Encrypted) || magic.SequenceEqual(EncryptedZstd)) throw new ReceiverException(EncryptedMessage);
        var encoding = magic.SequenceEqual(Plain) ? ChunkEncoding.Raw
            : magic.SequenceEqual(Zstd) ? ChunkEncoding.Zstd
            : throw new ReceiverException("Der Proxmox-Host hat einen Block in einem unbekannten Format gesendet.");
        return (encoding, BinaryPrimitives.ReadUInt32LittleEndian(header[8..]));
    }

    public static byte[] CreateHeader(ChunkEncoding encoding, ReadOnlySpan<byte> data)
    {
        var header = new byte[HeaderLength];
        (encoding == ChunkEncoding.Zstd ? Zstd : Plain).CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), Crc32.Of(data));
        return header;
    }

    /// <summary>The content of a small file that was delivered in this form; a longer one than <paramref name="maximumLength"/> is refused.</summary>
    public static byte[] Unpack(ReadOnlySpan<byte> blob, int maximumLength)
    {
        var (encoding, checksum) = ReadHeader(blob);
        var data = blob[HeaderLength..];
        if (Crc32.Of(data) != checksum) throw new ReceiverException("Eine Datei von Proxmox kam beschädigt an (Prüfsumme).");
        if (encoding == ChunkEncoding.Raw) return data.Length <= maximumLength ? data.ToArray() : throw new ReceiverException("Eine Datei von Proxmox ist größer als erlaubt.");

        // The frame need not say how long its content is, so it is unpacked piece by piece up to the limit.
        using var input = new MemoryStream(data.ToArray(), writable: false);
        using var output = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            using var unpacker = new DecompressionStream(input);
            for (int read; (read = unpacker.Read(buffer)) > 0;)
            {
                if (output.Length + read > maximumLength) throw new ReceiverException("Eine Datei von Proxmox ist größer als erlaubt.");
                output.Write(buffer, 0, read);
            }
        }
        catch (Exception ex) when (ex is ZstdException or EndOfStreamException) { throw new ReceiverException("Eine Datei von Proxmox lässt sich nicht entpacken.", ex); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        return output.ToArray();
    }

    /// <summary>
    /// Checks a block completely: checksum, one single zstd frame, length and SHA-256 of the plain content. The delivered bytes are stored as they are, so
    /// nothing is compressed a second time.
    /// </summary>
    public static StoredChunk ToChunk(ChunkId id, ChunkEncoding encoding, uint checksum, int rawLength, ReadOnlyMemory<byte> data)
    {
        if (Crc32.Of(data.Span) != checksum) throw new ReceiverException($"Der Block {id} kam beschädigt an (Prüfsumme).");
        if (encoding == ChunkEncoding.Zstd && (!ZstdFrame.TryMeasure(data.Span, out var length, out var contentLength) || length != data.Length || contentLength is { } claimed && claimed != rawLength))
            throw new ReceiverException($"Der Block {id} ist nicht als ein einzelner zstd-Rahmen mit {rawLength} Bytes gepackt.");
        var chunk = new StoredChunk(id, ChunkKind.Data, encoding, rawLength, data);
        Check(chunk);
        return chunk;
    }

    [ThreadStatic] private static Decompressor? _decompressor;

    /// <summary>Length and SHA-256 of the plain content, without a new array for every block (<see cref="ChunkCodec.Decode"/> returns the content and needs one).</summary>
    public static void Check(StoredChunk chunk)
    {
        if (chunk.Encoding == ChunkEncoding.Raw)
        {
            if (chunk.Data.Length != chunk.RawLength || ChunkId.Of(chunk.Data.Span) != chunk.Id) throw Damaged(chunk.Id);
            return;
        }
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, chunk.RawLength));
        try
        {
            int written;
            try { written = (_decompressor ??= new Decompressor()).Unwrap(chunk.Data.Span, buffer.AsSpan(0, chunk.RawLength)); }
            catch (ZstdException ex) { throw new ReceiverException($"Der Block {chunk.Id} lässt sich nicht entpacken: {ex.Message}", ex); }
            if (written != chunk.RawLength || ChunkId.Of(buffer.AsSpan(0, written)) != chunk.Id) throw Damaged(chunk.Id);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static ReceiverException Damaged(ChunkId id) => new($"Der Inhalt des Blocks {id} passt nicht zu seiner Kennung oder Länge.");
}

/// <summary>Walks over the blocks of a zstd frame (RFC 8878) without unpacking it: where it ends and how long it says its content is.</summary>
internal static class ZstdFrame
{
    public static bool TryMeasure(ReadOnlySpan<byte> data, out int length, out long? contentLength)
    {
        length = 0;
        contentLength = null;
        if (data.Length < 6 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0xFD2FB528) return false;
        var descriptor = data[4];
        var isSingleSegment = (descriptor & 0x20) != 0;
        var hasChecksum = (descriptor & 0x04) != 0;
        var position = 5 + (isSingleSegment ? 0 : 1) + (descriptor & 3) switch { 0 => 0, 1 => 1, 2 => 2, _ => 4 };
        var sizeLength = (descriptor >> 6) switch { 0 => isSingleSegment ? 1 : 0, 1 => 2, 2 => 4, _ => 8 };
        if (data.Length < position + sizeLength) return false;
        contentLength = sizeLength switch
        {
            1 => data[position],
            2 => BinaryPrimitives.ReadUInt16LittleEndian(data[position..]) + 256,
            4 => BinaryPrimitives.ReadUInt32LittleEndian(data[position..]),
            8 => BinaryPrimitives.ReadInt64LittleEndian(data[position..]),
            _ => null
        };
        position += sizeLength;
        while (true)
        {
            if (data.Length < position + 3) return false;
            var header = data[position] | data[position + 1] << 8 | data[position + 2] << 16;
            var type = header >> 1 & 3;
            if (type == 3) return false;
            // A repeated byte is one byte long, however often it is repeated.
            position += 3 + (type == 1 ? 1 : header >> 3);
            if (position > data.Length) return false;
            if ((header & 1) != 0) break;
        }
        if (hasChecksum) position += 4;
        if (position > data.Length) return false;
        length = position;
        return true;
    }
}

/// <summary>
/// The index files of a Proxmox client: ".fidx" (disks: blocks of the same length, 32 bytes SHA-256 each) and ".didx" (files: the end of the block and its
/// SHA-256, 40 bytes each) after a head of 4,096 bytes. The repository keeps only lists of blocks; the files are made again from them, byte by byte the same.
/// </summary>
internal static class ProxmoxIndex
{
    public const int HeaderLength = 4096;
    public const string Fixed = "fixed";
    public const string Dynamic = "dynamic";
    public const string Blob = "blob";
    /// <summary>The length of every block of a disk except the last.</summary>
    public const int FixedBlockLength = 4 * 1024 * 1024;

    private static ReadOnlySpan<byte> FixedMagic => [0x2f, 0x7f, 0x41, 0xed, 0x91, 0xfd, 0x0f, 0xcd];
    private static ReadOnlySpan<byte> DynamicMagic => [0x1c, 0x91, 0x4e, 0xa5, 0x19, 0xba, 0xb3, 0xcd];

    public static byte[] CreateHeader(ProxmoxArchive archive)
    {
        var header = new byte[HeaderLength];
        var isFixed = archive.Form == Fixed;
        (isFixed ? FixedMagic : DynamicMagic).CopyTo(header);
        Convert.FromHexString(archive.Uuid).CopyTo(header, 8);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(24), archive.Created);
        Convert.FromHexString(archive.Checksum).CopyTo(header, 32);
        if (!isFixed) return header;
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(64), archive.Size);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(72), archive.ChunkSize);
        return header;
    }

    /// <summary>The entries of some blocks as they stand in the file and as the checksum of the index covers them; <paramref name="offset"/> moves on to their end.</summary>
    public static byte[] CreateEntries(bool isFixed, ReadOnlySpan<ChunkRef> blocks, ref long offset)
    {
        var entryLength = isFixed ? ChunkId.Size : ChunkId.Size + 8;
        var bytes = new byte[blocks.Length * entryLength];
        for (var index = 0; index < blocks.Length; index++)
        {
            var entry = bytes.AsSpan(index * entryLength, entryLength);
            offset += blocks[index].Length;
            if (!isFixed)
            {
                BinaryPrimitives.WriteInt64LittleEndian(entry, offset);
                entry = entry[8..];
            }
            blocks[index].Id.CopyTo(entry);
        }
        return bytes;
    }

    public static string NewUuid()
    {
        // Version 4 in the byte order of the file.
        var bytes = RandomNumberGenerator.GetBytes(16);
        bytes[6] = (byte)(bytes[6] & 0x0F | 0x40);
        bytes[8] = (byte)(bytes[8] & 0x3F | 0x80);
        return Convert.ToHexStringLower(bytes);
    }
}
