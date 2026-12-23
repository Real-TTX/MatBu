using System.Buffers;
using ZstdSharp;

namespace MatBu.Services.Repository;

/// <summary>Compresses blocks and unpacks them again. Whatever comes back is compared with the name of the block, so a damaged one is never passed on.</summary>
public static class ChunkCodec
{
    /// <summary>The largest plain block. Proxmox containers send blocks of up to 16 MiB; everything MatBu cuts itself is smaller.</summary>
    public const int MaximumRawLength = 16 * 1024 * 1024;
    private const int Level = 1;
    [ThreadStatic] private static Compressor? _compressor;
    [ThreadStatic] private static Decompressor? _decompressor;

    public static StoredChunk Encode(ChunkKind kind, ReadOnlyMemory<byte> plain) => Encode(ChunkId.Of(plain.Span), kind, plain);

    /// <summary>Compressed only if that saves at least 3 %; <paramref name="plain"/> is used as it is otherwise and must not change afterwards.</summary>
    public static StoredChunk Encode(ChunkId id, ChunkKind kind, ReadOnlyMemory<byte> plain)
    {
        if (plain.Length > MaximumRawLength) throw new ArgumentOutOfRangeException(nameof(plain), "The block is larger than 16 MiB.");
        if (plain.Length < 64) return new StoredChunk(id, kind, ChunkEncoding.Raw, plain.Length, plain);
        var compressor = _compressor ??= new Compressor(Level);
        var packed = compressor.Wrap(plain.Span);
        return packed.Length < plain.Length - plain.Length / 32
            ? new StoredChunk(id, kind, ChunkEncoding.Zstd, plain.Length, packed.ToArray())
            : new StoredChunk(id, kind, ChunkEncoding.Raw, plain.Length, plain);
    }

    /// <summary>The plain content, compared with length and name of the block. <see cref="InvalidDataException"/> if anything is wrong.</summary>
    public static ReadOnlyMemory<byte> Decode(StoredChunk chunk)
    {
        EnsureForm(chunk);
        // The buffer is as long as the block says it is, so a hostile frame cannot make it grow.
        var plain = chunk.Encoding == ChunkEncoding.Raw ? chunk.Data : Unpack(chunk, new byte[chunk.RawLength]);
        EnsureContent(chunk, plain.Span);
        return plain;
    }

    /// <summary>The same check for whoever does not need the content: no new array for every block that passes through.</summary>
    public static void Verify(StoredChunk chunk)
    {
        EnsureForm(chunk);
        if (chunk.Encoding == ChunkEncoding.Raw)
        {
            EnsureContent(chunk, chunk.Data.Span);
            return;
        }
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, chunk.RawLength));
        try { EnsureContent(chunk, Unpack(chunk, buffer.AsMemory(0, chunk.RawLength)).Span); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void EnsureForm(StoredChunk chunk)
    {
        if (chunk.RawLength is < 0 or > MaximumRawLength) throw new InvalidDataException($"Block {chunk.Id}: unzulässige Länge {chunk.RawLength}.");
        if (chunk.Encoding is not (ChunkEncoding.Raw or ChunkEncoding.Zstd)) throw new InvalidDataException($"Block {chunk.Id}: unbekannte Kodierung {(byte)chunk.Encoding}.");
    }

    private static ReadOnlyMemory<byte> Unpack(StoredChunk chunk, Memory<byte> buffer)
    {
        try { return buffer[..(_decompressor ??= new Decompressor()).Unwrap(chunk.Data.Span, buffer.Span)]; }
        catch (ZstdException ex) { throw new InvalidDataException($"Block {chunk.Id} lässt sich nicht entpacken: {ex.Message}", ex); }
    }

    private static void EnsureContent(StoredChunk chunk, ReadOnlySpan<byte> plain)
    {
        if (plain.Length != chunk.RawLength || ChunkId.Of(plain) != chunk.Id) throw new InvalidDataException($"Block {chunk.Id} ist beschädigt.");
    }
}
