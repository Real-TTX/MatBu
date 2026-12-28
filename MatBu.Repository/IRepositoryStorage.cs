using System.Security.Cryptography;

namespace MatBu.Services.Repository;

/// <summary>A file or folder at the target.</summary>
public readonly record struct StorageEntry(string Name, long Length, bool IsFolder);

public readonly record struct StorageSpace(long FreeBytes, long TotalBytes);

/// <summary>Takes in a file piece by piece.</summary>
public interface IFileReader
{
    /// <summary>The file begins. Called once more when it has to be read again from its start, because the connection was lost and another file has its place now.</summary>
    void Start(long length);
    void Add(ReadOnlySpan<byte> piece);
}

/// <summary>Length and SHA-256 of a file.</summary>
internal sealed class FileHash : IFileReader, IDisposable
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private bool _isStarted;

    public long Length { get; private set; }

    public void Start(long length)
    {
        Length = length;
        if (_isStarted) _hash.GetHashAndReset();
        _isStarted = true;
    }

    public void Add(ReadOnlySpan<byte> piece) => _hash.AppendData(piece);
    public ChunkId Finish() => new(_hash.GetHashAndReset());
    public void Dispose() => _hash.Dispose();
}

/// <summary>
/// The few file operations a repository needs at its target. Paths are relative to the folder of the repository, with "/". Two rules hold for every
/// implementation: a file gets its name only after it was written, flushed and read back with the right SHA-256, and a finished file is never
/// changed. Every operation may be repeated; a lost connection is repaired inside (for a short time) and otherwise reported as an error for which
/// <see cref="IsTransient"/> is true.
/// </summary>
public interface IRepositoryStorage : IDisposable
{
    /// <summary>For messages and the log; without credentials.</summary>
    string Location { get; }

    /// <summary>Grows with every connection that was lost: whoever remembers what lies at the target has to look again.</summary>
    long ConnectionLosses { get; }

    /// <summary>Whether the folder in which the repository lies can be reached at all (the target itself, not the folder "repository").</summary>
    Task<bool> TargetExistsAsync(CancellationToken cancellationToken);

    /// <summary>The content of a folder, in any order; empty when there is none.</summary>
    Task<IReadOnlyList<StorageEntry>> ListAsync(string folder, CancellationToken cancellationToken);

    /// <summary>A complete small file; null when it does not exist. A longer one than <paramref name="maximumLength"/> is an <see cref="InvalidDataException"/>.</summary>
    Task<byte[]?> ReadFileAsync(string path, int maximumLength, CancellationToken cancellationToken);

    /// <summary>Fills the whole buffer. <see cref="FileNotFoundException"/> without the file, <see cref="EndOfStreamException"/> when it is too short.</summary>
    Task ReadRangeAsync(string path, long offset, Memory<byte> buffer, CancellationToken cancellationToken);

    /// <summary>Length and SHA-256 of what really lies at the target (past the cache of this computer where that is possible); null when it does not exist.</summary>
    Task<(long Length, ChunkId Hash)?> HashAsync(string path, CancellationToken cancellationToken);

    /// <summary>
    /// Hands over a file from its start to its end, read as for <see cref="HashAsync"/>: for whoever has to do more with it than adding up its hash. False when it does
    /// not exist. What <paramref name="reader"/> throws comes through unchanged.
    /// </summary>
    Task<bool> ReadThroughAsync(string path, IFileReader reader, CancellationToken cancellationToken);

    /// <summary>
    /// Writes "incoming/&lt;guid&gt;.partial", flushes, reads it back, compares it with <paramref name="hash"/> and gives it its name. If the name
    /// is taken, the file there is read: the same content is accepted, other content (a damaged file) is moved to <paramref name="replacedTo"/> first.
    /// </summary>
    Task WriteAsync(string path, IReadOnlyList<ReadOnlyMemory<byte>> content, ChunkId hash, string replacedTo, CancellationToken cancellationToken);

    /// <summary>Renames within the repository and creates the folder of the new name; false when there is nothing to move. An existing file is not replaced.</summary>
    Task<bool> MoveAsync(string from, string to, CancellationToken cancellationToken);

    Task DeleteFileAsync(string path, CancellationToken cancellationToken);

    /// <summary>Removes an empty folder; one that is not empty or does not exist is left as it is.</summary>
    Task DeleteFolderAsync(string folder, CancellationToken cancellationToken);

    /// <summary>Null when the target does not say.</summary>
    Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken);

    /// <summary>Whether the same operation may succeed a little later (connection, server), unlike a full disk or a missing right.</summary>
    bool IsTransient(Exception exception);

    /// <summary>
    /// Whether the target answers but its disk cannot read this one file (a bad sector). Only a server says that; at a local path it looks like any other
    /// error of the disk, for which <see cref="IsTransient"/> is true.
    /// </summary>
    bool IsUnreadable(Exception exception);
}
