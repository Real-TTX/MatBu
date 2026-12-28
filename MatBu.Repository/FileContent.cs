using System.Buffers;
using System.Security.Cryptography;

namespace MatBu.Services.Repository;

/// <summary>
/// What a file at the target is to contain. A storage asks for it piece by piece while it writes, and after a lost connection again from the start or somewhere in the
/// middle; the same place always gives the same bytes. Only for one write at a time.
/// </summary>
public abstract class FileContent
{
    /// <summary>Enough for a target to be fast, and all a write needs beside the content itself.</summary>
    internal const int PieceLength = 1024 * 1024;

    public abstract long Length { get; }

    /// <summary>The SHA-256 of all of it.</summary>
    public abstract ChunkId Hash { get; }

    /// <summary>Fills <paramref name="target"/> with what stands from <paramref name="offset"/> on.</summary>
    public abstract void Read(long offset, Span<byte> target);

    /// <summary>What the memory holds now is still what <see cref="Hash"/> says; otherwise the memory of this computer has changed it.</summary>
    public void EnsureUnchanged(string path)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var piece = ArrayPool<byte>.Shared.Rent(PieceLength);
        try
        {
            for (long offset = 0; offset < Length; offset += PieceLength)
            {
                var part = piece.AsSpan(0, (int)Math.Min(PieceLength, Length - offset));
                Read(offset, part);
                hash.AppendData(part);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(piece); }
        if (new ChunkId(hash.GetHashAndReset()) != Hash) throw Changed(path);
    }

    internal static InvalidDataException Changed(string path) => new($"Der Inhalt von '{path}' hat sich im Arbeitsspeicher dieses Computers verändert.");
}

/// <summary>Content that lies in memory, in pieces of any length.</summary>
public sealed class MemoryContent(IReadOnlyList<ReadOnlyMemory<byte>> parts, ChunkId hash) : FileContent
{
    // Where the piece "_part" starts: the content is read from the start to the end, so nothing has to be searched.
    private int _part;
    private long _partStart;

    public override long Length { get; } = parts.Sum(part => (long)part.Length);
    public override ChunkId Hash => hash;

    public override void Read(long offset, Span<byte> target)
    {
        if (offset < _partStart) (_part, _partStart) = (0, 0);
        while (target.Length > 0)
        {
            var part = parts[_part].Span;
            var from = offset - _partStart;
            if (from >= part.Length)
            {
                _partStart += part.Length;
                _part++;
                continue;
            }
            var count = Math.Min(target.Length, part.Length - (int)from);
            part.Slice((int)from, count).CopyTo(target);
            target = target[count..];
            offset += count;
        }
    }
}

public static class RepositoryStorageExtensions
{
    /// <summary>For content that lies in memory; <paramref name="hash"/> is its SHA-256.</summary>
    public static Task WriteAsync(this IRepositoryStorage storage, string path, IReadOnlyList<ReadOnlyMemory<byte>> content, ChunkId hash, string replacedTo, CancellationToken cancellationToken) =>
        storage.WriteAsync(path, new MemoryContent(content, hash), replacedTo, cancellationToken);
}
