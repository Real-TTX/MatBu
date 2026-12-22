using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace MatBu.Services.Repository;

/// <summary>A repository in a folder of this computer (also a NAS share that is mounted there).</summary>
public sealed class LocalRepositoryStorage(string target, string folder = LocalRepositoryStorage.RepositoryFolder) : IRepositoryStorage
{
    public const string RepositoryFolder = "MatBu/repository";
    private const string Incoming = "incoming";
    private readonly string _target = Path.GetFullPath(target);
    private readonly string _root = Path.GetFullPath(Path.Combine(target, folder.Replace('/', Path.DirectorySeparatorChar)));

    public string Location => _root;
    public long ConnectionLosses => 0;

    public Task<bool> TargetExistsAsync(CancellationToken cancellationToken) => Task.FromResult(Directory.Exists(_target));

    public Task<IReadOnlyList<StorageEntry>> ListAsync(string folder, CancellationToken cancellationToken) => Task.Run<IReadOnlyList<StorageEntry>>(() =>
    {
        var directory = new DirectoryInfo(Resolve(folder, allowRoot: true));
        if (!directory.Exists) return [];
        var entries = new List<StorageEntry>();
        foreach (var entry in directory.EnumerateFileSystemInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(entry is FileInfo file ? new StorageEntry(file.Name, file.Length, false) : new StorageEntry(entry.Name, 0, true));
        }
        return entries;
    }, cancellationToken);

    public async Task<byte[]?> ReadFileAsync(string path, int maximumLength, CancellationToken cancellationToken)
    {
        var full = Resolve(path);
        try
        {
            await using var stream = OpenForReading(full);
            if (stream.Length > maximumLength) throw new InvalidDataException($"Die Datei '{path}' ist unerwartet groß.");
            var content = new byte[stream.Length];
            await stream.ReadExactlyAsync(content, cancellationToken);
            return content;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public async Task ReadRangeAsync(string path, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        SafeFileHandle handle;
        try { handle = File.OpenHandle(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
        catch (DirectoryNotFoundException ex) { throw new FileNotFoundException(ex.Message, path, ex); }
        using (handle)
        {
            while (buffer.Length > 0)
            {
                var read = await RandomAccess.ReadAsync(handle, buffer, offset, cancellationToken);
                if (read == 0) throw new EndOfStreamException($"Die Datei '{path}' ist kürzer als erwartet.");
                offset += read;
                buffer = buffer[read..];
            }
        }
    }

    public async Task<(long Length, ChunkId Hash)?> HashAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = OpenForReading(Resolve(path));
            PosixFile.DropFromCache(stream.SafeFileHandle);
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            return (stream.Length, new ChunkId(hash));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    public async Task WriteAsync(string path, IReadOnlyList<ReadOnlyMemory<byte>> content, ChunkId hash, string replacedTo, CancellationToken cancellationToken)
    {
        var final = Resolve(path);
        // Only what lies directly in the repository may create its folder. A share that is no longer mounted leaves the empty folder below it, and what were
        // written there would count as saved although the target does not have it.
        if (path.Contains('/') && !File.Exists(Path.Combine(_root, "repository.json"))) throw new IOException($"Das Repository in '{_root}' ist nicht da. Ist der Datenträger oder die Freigabe eingehängt?");
        if (await HasContentAsync(path, hash, cancellationToken)) return;

        var partialPath = $"{Incoming}/{Guid.NewGuid():N}.partial";
        var partial = Resolve(partialPath);
        Directory.CreateDirectory(Path.GetDirectoryName(partial)!);
        try
        {
            await using (var output = new FileStream(partial, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.Read,
                BufferSize = 0,
                Options = FileOptions.Asynchronous
            }))
            {
                foreach (var part in Coalesce(content)) await output.WriteAsync(part, cancellationToken);
                output.Flush(flushToDisk: true);
            }

            var written = await HashAsync(partialPath, cancellationToken);
            if (written is null || written.Value.Hash != hash)
                throw new IOException($"Die Datei '{path}' kam nicht so am Ziel an, wie sie geschrieben wurde.");
            var folder = Path.GetDirectoryName(final)!;
            Directory.CreateDirectory(folder);
            // Something else has this name: damaged, or just written by someone else. It goes only now that its replacement is complete.
            if (File.Exists(final))
            {
                if (await HasContentAsync(path, hash, cancellationToken))
                {
                    File.Delete(partial);
                    return;
                }
                await MoveAsync(path, replacedTo, cancellationToken);
            }
            File.Move(partial, final, overwrite: false);
            PosixFile.FlushFolder(folder);
        }
        catch
        {
            try { File.Delete(partial); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>A file that cannot be read does not have it: it is replaced like a damaged one.</summary>
    private async Task<bool> HasContentAsync(string path, ChunkId hash, CancellationToken cancellationToken)
    {
        if (!File.Exists(Resolve(path))) return false;
        try { return await HashAsync(path, cancellationToken) is { } present && present.Hash == hash; }
        catch (IOException) { return false; }
    }

    public Task<bool> MoveAsync(string from, string to, CancellationToken cancellationToken)
    {
        var source = Resolve(from);
        var destination = Resolve(to);
        if (!File.Exists(source)) return Task.FromResult(false);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (File.Exists(destination)) destination += "." + Guid.NewGuid().ToString("N")[..8];
        File.Move(source, destination, overwrite: false);
        PosixFile.FlushFolder(Path.GetDirectoryName(destination)!);
        return Task.FromResult(true);
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        try { File.Delete(Resolve(path)); }
        catch (DirectoryNotFoundException) { }
        return Task.CompletedTask;
    }

    public Task DeleteFolderAsync(string folder, CancellationToken cancellationToken)
    {
        try { Directory.Delete(Resolve(folder), recursive: false); }
        catch (IOException) { }
        return Task.CompletedTask;
    }

    public Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        try
        {
            // The mount the folder really lies on: DriveInfo of the path itself, not of its root ("/" for everything on Linux).
            var existing = _root;
            while (!Directory.Exists(existing) && Path.GetDirectoryName(existing) is { } parent) existing = parent;
            var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(existing)! : existing);
            return Task.FromResult<StorageSpace?>(new StorageSpace(drive.AvailableFreeSpace, drive.TotalSize));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return Task.FromResult<StorageSpace?>(null); }
    }

    // A mounted share that hangs or comes back answers with these; a full disk, a missing right or a read-only file system stays as it is.
    public bool IsTransient(Exception exception)
    {
        if (exception is not IOException || exception is RepositoryException or FileNotFoundException or DirectoryNotFoundException or EndOfStreamException) return false;
        var code = exception.HResult & 0xFFFF;
        if (OperatingSystem.IsWindows()) return code is not (0x27 or 0x70 or 0x13 or 0x05);
        return exception.HResult is not (28 or 122 or 30 or 13 or 1);
    }

    public bool IsUnreadable(Exception exception) => false;

    public void Dispose() { }

    private static FileStream OpenForReading(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.Open,
        Access = FileAccess.Read,
        Share = FileShare.ReadWrite | FileShare.Delete,
        BufferSize = 1024 * 1024,
        Options = FileOptions.Asynchronous | FileOptions.SequentialScan
    });

    /// <summary>Joins the many small pieces of a pack (48-byte heads) to writes of about 1 MiB.</summary>
    internal static IEnumerable<ReadOnlyMemory<byte>> Coalesce(IReadOnlyList<ReadOnlyMemory<byte>> content, int size = 1024 * 1024)
    {
        var buffer = new byte[size];
        var used = 0;
        foreach (var part in content)
        {
            var rest = part;
            while (rest.Length > 0)
            {
                if (used == 0 && rest.Length >= size)
                {
                    yield return rest[..size];
                    rest = rest[size..];
                    continue;
                }
                var count = Math.Min(size - used, rest.Length);
                rest[..count].CopyTo(buffer.AsMemory(used));
                used += count;
                rest = rest[count..];
                if (used < size) continue;
                yield return buffer;
                used = 0;
            }
        }
        if (used > 0) yield return buffer.AsMemory(0, used);
    }

    private string Resolve(string path, bool allowRoot = false)
    {
        if (path.Length == 0 && allowRoot) return _root;
        if (path.Length == 0 || path.Split('/').Any(segment => segment is "" or "." or ".." || segment.Contains('\\')))
            throw new ArgumentException($"Ungültiger Pfad im Repository: '{path}'.", nameof(path));
        return Path.Combine(_root, path.Replace('/', Path.DirectorySeparatorChar));
    }
}
