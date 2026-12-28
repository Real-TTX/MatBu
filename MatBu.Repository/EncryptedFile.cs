using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MatBu.Services.Repository;

/// <summary>
/// A file of an encrypted repository (docs/REPOSITORY-FORMAT.md, little endian): a head of 48 bytes, then the content in segments of 64 KiB, each encrypted with
/// AES-256-GCM and followed by its tag. The number of a segment and whether it is the last one go into the nonce and the whole head is authenticated with every segment,
/// so nothing can be cut off, exchanged or put in another order.
/// </summary>
public static class EncryptedFile
{
    public const int HeaderLength = 48;
    public const int SegmentLength = 64 * 1024;
    public const int TagLength = 16;
    internal const int StoredSegmentLength = SegmentLength + TagLength;
    internal const int SaltLength = 32;
    private const int NonceLength = 12;

    private static ReadOnlySpan<byte> Magic => "MBCRYPT1"u8;

    /// <summary>Whether a file begins like an encrypted one: whoever has no key for it must leave it alone.</summary>
    internal static async Task<bool> IsOneAsync(IRepositoryStorage storage, string path, CancellationToken cancellationToken)
    {
        var begin = new byte[Magic.Length];
        try { await storage.ReadRangeAsync(path, 0, begin, cancellationToken); }
        catch (Exception ex) when (ex is EndOfStreamException or FileNotFoundException) { return false; }
        return begin.AsSpan().SequenceEqual(Magic);
    }

    /// <summary>An empty file has one empty segment, so that it can be recognised as whole as well.</summary>
    internal static long SegmentsOf(long length) => Math.Max(1, (length + SegmentLength - 1) / SegmentLength);

    /// <summary>What a file with this much content takes at the target.</summary>
    public static long StoredLengthOf(long length) => HeaderLength + length + SegmentsOf(length) * TagLength;

    /// <summary>The length of the content of a file that takes this much at the target; null when no encrypted file has this length.</summary>
    public static long? PlainLengthOf(long stored)
    {
        var body = stored - HeaderLength;
        if (body < TagLength) return null;
        var length = body - (body + StoredSegmentLength - 1) / StoredSegmentLength * TagLength;
        return length >= 0 && StoredLengthOf(length) == stored ? length : null;
    }

    internal static byte[] CreateHeader(long length, ReadOnlySpan<byte> salt)
    {
        var header = new byte[HeaderLength];
        Magic.CopyTo(header);
        BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), length);
        salt.CopyTo(header.AsSpan(16));
        return header;
    }

    /// <summary>The length of the content. It is proven only by the first segment that can be decrypted.</summary>
    internal static long ReadHeader(ReadOnlySpan<byte> header, string path)
    {
        if (header.Length < HeaderLength || !header[..8].SequenceEqual(Magic)) throw Damaged(path);
        var length = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
        return length is >= 0 and < long.MaxValue / 2 ? length : throw Damaged(path);
    }

    /// <summary>
    /// The cause in it says that the bytes are there and only nobody can read them: <see cref="RepositoryEngine"/> leaves such a file where it is.
    /// </summary>
    internal static InvalidDataException Damaged(string path, Exception? cause = null) =>
        new($"Die Datei '{path}' lässt sich nicht entschlüsseln. Sie ist beschädigt oder wurde verändert.", cause ?? new CryptographicException("The file does not have the form of an encrypted one."));

    /// <summary>The cipher of one file.</summary>
    internal sealed class Cipher(RepositoryKey key, byte[] header, string path) : IDisposable
    {
        private readonly AesGcm _aes = new(key.FileKeyOf(header.AsSpan(16, SaltLength), NameOf(path)), TagLength);
        private readonly long _segments = SegmentsOf(ReadHeader(header, path));

        /// <summary>Encrypts <paramref name="segment"/> in its place; the tag comes after it.</summary>
        public void Encrypt(long number, Span<byte> segment, Span<byte> tag)
        {
            Span<byte> nonce = stackalloc byte[NonceLength];
            WriteNonce(nonce, number);
            _aes.Encrypt(nonce, segment, segment, tag, header);
        }

        public void Decrypt(long number, ReadOnlySpan<byte> stored, Span<byte> plain)
        {
            if (stored.Length != plain.Length + TagLength) throw Damaged(path);
            Span<byte> nonce = stackalloc byte[NonceLength];
            WriteNonce(nonce, number);
            try { _aes.Decrypt(nonce, stored[..^TagLength], stored[^TagLength..], plain, header); }
            catch (CryptographicException ex) { throw Damaged(path, ex); }
        }

        private void WriteNonce(Span<byte> nonce, long number)
        {
            nonce.Clear();
            BinaryPrimitives.WriteInt64LittleEndian(nonce, number);
            nonce[8] = number == _segments - 1 ? (byte)1 : (byte)0;
        }

        // Without its folder: a file that is moved to the trash can be fetched back from there.
        private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

        public void Dispose() => _aes.Dispose();
    }
}
