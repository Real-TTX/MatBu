using System.Collections.Concurrent;

namespace MatBu.Services.Repository;

/// <summary>
/// Metadata blocks that were seen lately, on this computer: the manifest of the last version is needed at every run and must not come over the line (or from
/// a sleeping NAS) every time. A block in the cache is checked like any other, so a damaged file only costs a new read. Those of an encrypted repository are sealed:
/// they hold the names of files.
/// </summary>
public sealed class MetadataCache(string folder, long limitBytes = 512L * 1024 * 1024, LocalSeal? seal = null)
{
    private readonly Lock _gate = new();
    private long _size = -1;

    public StoredChunk? TryGet(ChunkId id)
    {
        var path = PathOf(id);
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (seal is not null) bytes = seal.Open(bytes, id.ToString());
            var header = PackFormat.ReadRecordHeader(bytes);
            if (header.Id != id || bytes.Length != PackFormat.RecordHeaderLength + header.StoredLength) throw new InvalidDataException();
            var chunk = new StoredChunk(id, ChunkKind.Metadata, header.Encoding, header.RawLength, bytes.AsMemory(PackFormat.RecordHeaderLength));
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
            return chunk;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (InvalidDataException)
        {
            Remove(id);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Add(StoredChunk chunk)
    {
        var path = PathOf(chunk.Id);
        try
        {
            if (File.Exists(path)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var partial = $"{path}.{Guid.NewGuid():N}.tmp";
            var record = new byte[PackFormat.RecordHeaderLength + chunk.Data.Length];
            PackFormat.WriteRecordHeader(record, chunk);
            chunk.Data.Span.CopyTo(record.AsSpan(PackFormat.RecordHeaderLength));
            if (seal is not null) record = seal.Seal(record, chunk.Id.ToString());
            File.WriteAllBytes(partial, record);
            File.Move(partial, path, overwrite: true);
            Grow(record.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a cache that cannot be written is only slower */ }
    }

    public void Remove(ChunkId id)
    {
        try { File.Delete(PathOf(id)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Grow(long bytes)
    {
        lock (_gate)
        {
            if (_size < 0) _size = Files().Sum(file => file.Length);
            else _size += bytes;
            if (_size <= limitBytes) return;
            // Down to 80 %, so that this does not happen again with the next block.
            foreach (var file in Files().OrderBy(file => file.LastAccessTimeUtc))
            {
                if (_size <= limitBytes / 5 * 4) break;
                var length = file.Length;
                try
                {
                    file.Delete();
                    _size -= length;
                }
                catch (IOException) { }
            }
        }
    }

    private IReadOnlyList<FileInfo> Files() =>
        Directory.Exists(folder) ? [.. new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories)] : [];

    private string PathOf(ChunkId id)
    {
        var name = id.ToString();
        return Path.Combine(folder, name[..2], name);
    }
}

/// <summary>One cache for everything that may lie on this computer readably, and one per key for the rest.</summary>
public sealed class MetadataCaches(string folder)
{
    private readonly ConcurrentDictionary<string, MetadataCache> _caches = new();

    public MetadataCache For(LocalSeal? seal) => seal is null
        ? _caches.GetOrAdd("", _ => new MetadataCache(folder))
        : _caches.GetOrAdd(seal.KeyId, id =>
        {
            // What was kept here before there was an encrypted target may name the same files. The next run that may use it reads it again.
            try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use; at the next start */ }
            return new MetadataCache($"{folder}-{id[..16]}", seal: seal);
        });
}
