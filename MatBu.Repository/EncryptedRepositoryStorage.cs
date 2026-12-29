using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace MatBu.Services.Repository;

/// <summary>
/// Encrypts the files of a repository on their way to any other storage. Whoever uses it sees plain content, plain lengths and plain hashes; the target gets files in the
/// form of <see cref="EncryptedFile"/>. Only "repository.json" and the note for people stay readable. The same content under the same name always gives the same bytes, so
/// the storage behind it still recognises a file that is there already.
/// <para>A file that cannot be decrypted is an <see cref="InvalidDataException"/> with a cause, never a missing one and never worth another try. That the key is the right
/// one was checked before (<see cref="RepositoryEngine.OpenAsync"/>).</para>
/// </summary>
public sealed class EncryptedRepositoryStorage(IRepositoryStorage inner, RepositoryKey key) : IRepositoryStorage
{
    // With their tags they fit into 4 MiB or 1 MiB, sizes the pool keeps without waste.
    private static readonly int SegmentsPerRead = MemoryShare.IsScarce(MemoryShare.Available) ? 15 : 63;
    private const int MaximumHeads = 4096;
    /// <summary>The heads of the files that were read last: a restore reads every pack in many parts.</summary>
    private readonly ConcurrentDictionary<string, byte[]> _heads = new(StringComparer.Ordinal);

    private static bool IsReadable(string path) => path is "repository.json" or "LIESMICH.txt";

    public string Location => inner.Location;
    public long ConnectionLosses => inner.ConnectionLosses;
    public Task<bool> TargetExistsAsync(CancellationToken cancellationToken) => inner.TargetExistsAsync(cancellationToken);
    public Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken) => inner.GetSpaceAsync(cancellationToken);
    public bool IsTransient(Exception exception) => inner.IsTransient(exception);
    public bool IsUnreadable(Exception exception) => inner.IsUnreadable(exception);
    public void Dispose() => inner.Dispose();

    /// <summary>A file no encrypted one can be as long as has the length -1, so it never passes for a whole one.</summary>
    public async Task<IReadOnlyList<StorageEntry>> ListAsync(string folder, CancellationToken cancellationToken)
    {
        var entries = await inner.ListAsync(folder, cancellationToken);
        return folder.Length == 0 ? entries : [.. entries.Select(entry => entry.IsFolder ? entry : entry with { Length = EncryptedFile.PlainLengthOf(entry.Length) ?? -1 })];
    }

    // ---- Reading ------------------------------------------------------------------------------------------------------------------

    public async Task<byte[]?> ReadFileAsync(string path, int maximumLength, CancellationToken cancellationToken)
    {
        if (IsReadable(path)) return await inner.ReadFileAsync(path, maximumLength, cancellationToken);
        var stored = await inner.ReadFileAsync(path, (int)Math.Min(int.MaxValue, EncryptedFile.StoredLengthOf(maximumLength)), cancellationToken);
        if (stored is null) return null;
        var length = EncryptedFile.ReadHeader(stored, path);
        if (stored.Length != EncryptedFile.StoredLengthOf(length)) throw EncryptedFile.Damaged(path);
        if (length > maximumLength) throw new InvalidDataException($"Die Datei '{path}' ist unerwartet groß.");
        var plain = new byte[length];
        using var cipher = new EncryptedFile.Cipher(key, stored[..EncryptedFile.HeaderLength], path);
        for (long number = 0; number < EncryptedFile.SegmentsOf(length); number++)
        {
            var target = plain.AsSpan((int)(number * EncryptedFile.SegmentLength));
            if (target.Length > EncryptedFile.SegmentLength) target = target[..EncryptedFile.SegmentLength];
            cipher.Decrypt(number, stored.AsSpan((int)(EncryptedFile.HeaderLength + number * EncryptedFile.StoredSegmentLength), target.Length + EncryptedFile.TagLength), target);
        }
        return plain;
    }

    public async Task ReadRangeAsync(string path, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (IsReadable(path))
        {
            await inner.ReadRangeAsync(path, offset, buffer, cancellationToken);
            return;
        }
        if (_heads.TryGetValue(path, out var known))
        {
            try
            {
                await ReadRangeAsync(path, known, offset, buffer, cancellationToken);
                return;
            }
            // Perhaps the damaged file that was here has been replaced meanwhile.
            catch (InvalidDataException) { _heads.TryRemove(path, out _); }
        }
        var header = new byte[EncryptedFile.HeaderLength];
        try { await inner.ReadRangeAsync(path, 0, header, cancellationToken); }
        catch (EndOfStreamException ex) { throw EncryptedFile.Damaged(path, ex); }
        await ReadRangeAsync(path, header, offset, buffer, cancellationToken);
        // Remembered only now that a segment has proven it.
        if (_heads.Count >= MaximumHeads) _heads.Clear();
        _heads[path] = header;
    }

    private async Task ReadRangeAsync(string path, byte[] header, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var length = EncryptedFile.ReadHeader(header, path);
        if (offset + buffer.Length > length)
        {
            // Only what the head says so far; perhaps it was changed.
            if (length > 0) await ReadRangeAsync(path, header, length - 1, new byte[1], cancellationToken);
            throw new EndOfStreamException($"Die Datei '{path}' ist kürzer als erwartet.");
        }
        if (buffer.Length == 0) return;
        using var cipher = new EncryptedFile.Cipher(key, header, path);
        var (first, last) = (offset / EncryptedFile.SegmentLength, (offset + buffer.Length - 1) / EncryptedFile.SegmentLength);
        var stored = ArrayPool<byte>.Shared.Rent((int)Math.Min(SegmentsPerRead, last - first + 1) * EncryptedFile.StoredSegmentLength);
        try
        {
            for (var start = first; start <= last; start += SegmentsPerRead)
            {
                var from = EncryptedFile.HeaderLength + start * EncryptedFile.StoredSegmentLength;
                var to = Math.Min(from + Math.Min(SegmentsPerRead, last - start + 1) * EncryptedFile.StoredSegmentLength, EncryptedFile.StoredLengthOf(length));
                var part = stored.AsMemory(0, (int)(to - from));
                try { await inner.ReadRangeAsync(path, from, part, cancellationToken); }
                // The head, which every segment proves, says that there is more.
                catch (EndOfStreamException ex) { throw EncryptedFile.Damaged(path, ex); }
                Decrypt(cipher, start, part.Span, offset, buffer.Span);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(stored); }
    }

    /// <summary>Decrypts neighbouring segments and copies out of them what lies in the wanted range.</summary>
    private static void Decrypt(EncryptedFile.Cipher cipher, long number, ReadOnlySpan<byte> stored, long offset, Span<byte> buffer)
    {
        byte[]? whole = null;
        try
        {
            for (; stored.Length > 0; number++)
            {
                var segment = stored[..Math.Min(stored.Length, EncryptedFile.StoredSegmentLength)];
                stored = stored[segment.Length..];
                var length = segment.Length - EncryptedFile.TagLength;
                var position = number * EncryptedFile.SegmentLength - offset;
                if (position >= 0 && position + length <= buffer.Length)
                {
                    cipher.Decrypt(number, segment, buffer.Slice((int)position, length));
                    continue;
                }
                // Only a part of it is wanted, but only all of it can be checked.
                whole ??= ArrayPool<byte>.Shared.Rent(EncryptedFile.SegmentLength);
                cipher.Decrypt(number, segment, whole.AsSpan(0, length));
                var skip = (int)Math.Max(0, -position);
                var target = buffer[(int)Math.Max(0, position)..];
                whole.AsSpan(skip, Math.Min(length - skip, target.Length)).CopyTo(target);
            }
        }
        finally { if (whole is not null) ArrayPool<byte>.Shared.Return(whole); }
    }

    public async Task<(long Length, ChunkId Hash)?> HashAsync(string path, CancellationToken cancellationToken)
    {
        if (IsReadable(path)) return await inner.HashAsync(path, cancellationToken);
        using var hash = new FileHash();
        return await ReadThroughAsync(path, hash, cancellationToken) ? (hash.Length, hash.Finish()) : null;
    }

    public async Task<bool> ReadThroughAsync(string path, IFileReader reader, CancellationToken cancellationToken)
    {
        if (IsReadable(path)) return await inner.ReadThroughAsync(path, reader, cancellationToken);
        using var decrypting = new DecryptingReader(key, path, reader);
        if (!await inner.ReadThroughAsync(path, decrypting, cancellationToken)) return false;
        return decrypting.IsComplete ? true : throw EncryptedFile.Damaged(path);
    }

    /// <summary>Takes in an encrypted file and hands its plain content on.</summary>
    private sealed class DecryptingReader(RepositoryKey key, string path, IFileReader reader) : IFileReader, IDisposable
    {
        private readonly byte[] _waiting = new byte[EncryptedFile.StoredSegmentLength];
        private readonly byte[] _plain = new byte[EncryptedFile.SegmentLength];
        private EncryptedFile.Cipher? _cipher;
        private int _used;
        private long _stored, _left, _number;

        public bool IsComplete => _cipher is not null && _left == 0;

        public void Start(long length)
        {
            _cipher?.Dispose();
            _cipher = null;
            (_used, _number, _stored, _left) = (0, 0, length, length);
            if (EncryptedFile.PlainLengthOf(length) is null) throw EncryptedFile.Damaged(path);
        }

        public void Add(ReadOnlySpan<byte> piece)
        {
            while (piece.Length > 0)
            {
                // The next thing that can be worked on: the head, a segment, or the shorter one at the end.
                var wanted = (int)Math.Min(_cipher is null ? EncryptedFile.HeaderLength : EncryptedFile.StoredSegmentLength, _left);
                if (wanted == 0) throw EncryptedFile.Damaged(path);
                if (_used == 0 && piece.Length >= wanted)
                {
                    Take(piece[..wanted]);
                    piece = piece[wanted..];
                    continue;
                }
                var count = Math.Min(wanted - _used, piece.Length);
                piece[..count].CopyTo(_waiting.AsSpan(_used));
                piece = piece[count..];
                _used += count;
                if (_used < wanted) return;
                _used = 0;
                Take(_waiting.AsSpan(0, wanted));
            }
        }

        private void Take(ReadOnlySpan<byte> part)
        {
            _left -= part.Length;
            if (_cipher is null)
            {
                var length = EncryptedFile.ReadHeader(part, path);
                if (EncryptedFile.StoredLengthOf(length) != _stored) throw EncryptedFile.Damaged(path);
                _cipher = new EncryptedFile.Cipher(key, part.ToArray(), path);
                reader.Start(length);
                return;
            }
            var plain = _plain.AsSpan(0, part.Length - EncryptedFile.TagLength);
            _cipher.Decrypt(_number++, part, plain);
            reader.Add(plain);
        }

        public void Dispose() => _cipher?.Dispose();
    }

    // ---- Writing ------------------------------------------------------------------------------------------------------------------

    public async Task WriteAsync(string path, FileContent content, string replacedTo, CancellationToken cancellationToken)
    {
        if (IsReadable(path))
        {
            await inner.WriteAsync(path, content, replacedTo, cancellationToken);
            return;
        }
        // The salt comes from the hash: other content must never leave with it.
        content.EnsureUnchanged(path);
        using var encrypted = new EncryptedContent(key, path, content);
        await inner.WriteAsync(path, encrypted, replacedTo, cancellationToken);
        _heads.TryRemove(path, out _);
    }

    /// <summary>
    /// A file as it lies at the target, encrypted only while somebody reads it: one segment is all it keeps. Its hash is known as soon as it was read once from the start to the
    /// end, as every write does; whoever wants it before has it encrypted once more.
    /// </summary>
    private sealed class EncryptedContent : FileContent, IDisposable
    {
        private readonly FileContent _plain;
        private readonly string _path;
        private readonly byte[] _header;
        private readonly EncryptedFile.Cipher _cipher;
        private readonly long _segments;
        private readonly IncrementalHash _plainHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly IncrementalHash _storedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        /// <summary>The segment a piece ends in: the next piece begins with the rest of it.</summary>
        private readonly byte[] _kept = new byte[EncryptedFile.StoredSegmentLength];
        private long _keptNumber = -1;
        private long _nextToHash;
        private ChunkId? _hash;

        public EncryptedContent(RepositoryKey key, string path, FileContent plain)
        {
            _plain = plain;
            _path = path;
            _header = EncryptedFile.CreateHeader(plain.Length, key.SaltOf(plain.Hash));
            _cipher = new EncryptedFile.Cipher(key, _header, path);
            _segments = EncryptedFile.SegmentsOf(plain.Length);
            Length = EncryptedFile.StoredLengthOf(plain.Length);
        }

        public override long Length { get; }

        public override ChunkId Hash
        {
            get
            {
                while (_hash is null)
                {
                    _keptNumber = -1;
                    Keep(_nextToHash);
                }
                return _hash.Value;
            }
        }

        public override void Read(long offset, Span<byte> target)
        {
            if (offset < _header.Length)
            {
                var head = _header.AsSpan((int)offset);
                if (head.Length > target.Length) head = head[..target.Length];
                head.CopyTo(target);
                target = target[head.Length..];
                offset += head.Length;
            }
            while (target.Length > 0)
            {
                var (number, skip) = Math.DivRem(offset - _header.Length, EncryptedFile.StoredSegmentLength);
                var length = StoredLengthOf(number);
                if (skip == 0 && target.Length >= length && number != _keptNumber) Encrypt(number, target[..length]);
                else
                {
                    Keep(number);
                    length = Math.Min(length - (int)skip, target.Length);
                    _kept.AsSpan((int)skip, length).CopyTo(target);
                }
                target = target[length..];
                offset += length;
            }
        }

        private int StoredLengthOf(long number) => (int)Math.Min(EncryptedFile.StoredSegmentLength, Length - _header.Length - number * EncryptedFile.StoredSegmentLength);

        private void Keep(long number)
        {
            if (number == _keptNumber) return;
            _keptNumber = -1;
            Encrypt(number, _kept.AsSpan(0, StoredLengthOf(number)));
            _keptNumber = number;
        }

        private void Encrypt(long number, Span<byte> stored)
        {
            var segment = stored[..^EncryptedFile.TagLength];
            _plain.Read(number * EncryptedFile.SegmentLength, segment);
            if (number == 0 && _hash is null)
            {
                _plainHash.GetHashAndReset();
                _storedHash.GetHashAndReset();
                _storedHash.AppendData(_header);
                _nextToHash = 0;
            }
            // After a lost connection a part of the file may be read for a second time.
            var isNext = _hash is null && number == _nextToHash;
            if (isNext) _plainHash.AppendData(segment);
            _cipher.Encrypt(number, segment, stored[^EncryptedFile.TagLength..]);
            if (!isNext) return;
            _storedHash.AppendData(stored);
            if (++_nextToHash < _segments) return;
            // The storage behind this one compares only what was encrypted.
            _nextToHash = 0;
            if (new ChunkId(_plainHash.GetHashAndReset()) != _plain.Hash) throw Changed(_path);
            _hash = new ChunkId(_storedHash.GetHashAndReset());
        }

        public void Dispose()
        {
            _cipher.Dispose();
            _plainHash.Dispose();
            _storedHash.Dispose();
        }
    }

    // ---- Everything else ----------------------------------------------------------------------------------------------------------

    public async Task<bool> MoveAsync(string from, string to, CancellationToken cancellationToken)
    {
        _heads.TryRemove(from, out _);
        return await inner.MoveAsync(from, to, cancellationToken);
    }

    public async Task DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        _heads.TryRemove(path, out _);
        await inner.DeleteFileAsync(path, cancellationToken);
    }

    public Task DeleteFolderAsync(string folder, CancellationToken cancellationToken) => inner.DeleteFolderAsync(folder, cancellationToken);
}
