using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MatBu.Services.Repository;

/// <summary>The name of a block: the SHA-256 of its plain content. Two blocks with the same name are the same block, which is what deduplication rests on.</summary>
public readonly struct ChunkId : IEquatable<ChunkId>, IComparable<ChunkId>
{
    public const int Size = 32;
    private readonly ulong _a, _b, _c, _d;

    public ChunkId(ReadOnlySpan<byte> hash)
    {
        if (hash.Length != Size) throw new ArgumentException("A block name has 32 bytes.", nameof(hash));
        _a = BinaryPrimitives.ReadUInt64BigEndian(hash);
        _b = BinaryPrimitives.ReadUInt64BigEndian(hash[8..]);
        _c = BinaryPrimitives.ReadUInt64BigEndian(hash[16..]);
        _d = BinaryPrimitives.ReadUInt64BigEndian(hash[24..]);
    }

    public static ChunkId Of(ReadOnlySpan<byte> content)
    {
        Span<byte> hash = stackalloc byte[Size];
        SHA256.HashData(content, hash);
        return new ChunkId(hash);
    }

    public void CopyTo(Span<byte> target)
    {
        BinaryPrimitives.WriteUInt64BigEndian(target, _a);
        BinaryPrimitives.WriteUInt64BigEndian(target[8..], _b);
        BinaryPrimitives.WriteUInt64BigEndian(target[16..], _c);
        BinaryPrimitives.WriteUInt64BigEndian(target[24..], _d);
    }

    public byte[] ToArray()
    {
        var bytes = new byte[Size];
        CopyTo(bytes);
        return bytes;
    }

    public override string ToString() => Convert.ToHexStringLower(ToArray());

    public static ChunkId Parse(string hex) =>
        TryParse(hex, out var id) ? id : throw new FormatException("Ungültige Blockkennung.");

    public static bool TryParse(string? hex, out ChunkId id)
    {
        id = default;
        if (hex is not { Length: Size * 2 }) return false;
        Span<byte> bytes = stackalloc byte[Size];
        if (Convert.FromHexString(hex, bytes, out _, out var written) != System.Buffers.OperationStatus.Done || written != Size) return false;
        id = new ChunkId(bytes);
        return true;
    }

    public bool Equals(ChunkId other) => _a == other._a && _b == other._b && _c == other._c && _d == other._d;
    public override bool Equals(object? obj) => obj is ChunkId other && Equals(other);
    // The content of a hash is already evenly spread.
    public override int GetHashCode() => (int)_a;
    public static bool operator ==(ChunkId left, ChunkId right) => left.Equals(right);
    public static bool operator !=(ChunkId left, ChunkId right) => !left.Equals(right);

    public int CompareTo(ChunkId other)
    {
        var result = _a.CompareTo(other._a);
        if (result == 0) result = _b.CompareTo(other._b);
        if (result == 0) result = _c.CompareTo(other._c);
        return result == 0 ? _d.CompareTo(other._d) : result;
    }
}
