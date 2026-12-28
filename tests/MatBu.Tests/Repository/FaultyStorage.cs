using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

/// <summary>A target that fails: from the n-th change on (a crash, a power failure) or for a while (a NAS that restarts).</summary>
internal sealed class FaultyStorage(IRepositoryStorage inner) : IRepositoryStorage
{
    private int _changes;
    /// <summary>The change with this number and all later ones fail for good; half of the content of a write may have arrived.</summary>
    public int? FailFrom { get; set; }
    /// <summary>So many changes fail, then the target is back.</summary>
    public int TransientFailures { get; set; }
    public StorageSpace? Space { get; set; }
    public int Changes => _changes;
    public Func<string, Task>? BeforeMove { get; set; }
    public Func<string, Task>? BeforeWrite { get; set; }
    public Action<string>? AfterWrite { get; set; }
    /// <summary>Called with every file that is read as a whole.</summary>
    public Func<string, Task>? BeforeRead { get; set; }
    public Action<string>? BeforeList { get; set; }
    /// <summary>A file with a bad sector: the target is there, but it cannot be read.</summary>
    public string? Unreadable { get; set; }
    /// <summary>What was read from within files.</summary>
    public long ReadBytes { get; set; }

    private void EnsureReadable(string path)
    {
        if (Unreadable is { } bad && path.EndsWith(bad, StringComparison.Ordinal)) throw new IOException("E/A-Fehler");
    }

    private void Change()
    {
        if (TransientFailures > 0)
        {
            TransientFailures--;
            throw new IOException("NAS antwortet nicht");
        }
        if (FailFrom is { } limit && Interlocked.Increment(ref _changes) > limit) throw new UnauthorizedAccessException("Stromausfall");
        if (FailFrom is null) Interlocked.Increment(ref _changes);
    }

    public string Location => inner.Location;
    public long ConnectionLosses { get; set; }
    public Task<bool> TargetExistsAsync(CancellationToken cancellationToken) => inner.TargetExistsAsync(cancellationToken);
    public Task<IReadOnlyList<StorageEntry>> ListAsync(string folder, CancellationToken cancellationToken)
    {
        BeforeList?.Invoke(folder);
        return inner.ListAsync(folder, cancellationToken);
    }

    public async Task<byte[]?> ReadFileAsync(string path, int maximumLength, CancellationToken cancellationToken)
    {
        if (BeforeRead is not null) await BeforeRead(path);
        EnsureReadable(path);
        return await inner.ReadFileAsync(path, maximumLength, cancellationToken);
    }

    public async Task ReadRangeAsync(string path, long offset, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        EnsureReadable(path);
        ReadBytes += buffer.Length;
        await inner.ReadRangeAsync(path, offset, buffer, cancellationToken);
    }

    public async Task<(long Length, ChunkId Hash)?> HashAsync(string path, CancellationToken cancellationToken)
    {
        EnsureReadable(path);
        return await inner.HashAsync(path, cancellationToken);
    }

    public async Task<bool> ReadThroughAsync(string path, IFileReader reader, CancellationToken cancellationToken)
    {
        EnsureReadable(path);
        return await inner.ReadThroughAsync(path, reader, cancellationToken);
    }

    public async Task WriteAsync(string path, FileContent content, string replacedTo, CancellationToken cancellationToken)
    {
        if (BeforeWrite is not null) await BeforeWrite(path);
        try { Change(); }
        catch (UnauthorizedAccessException)
        {
            // What a crash leaves behind: an unfinished file.
            var folder = Path.Combine(inner.Location, "incoming");
            Directory.CreateDirectory(folder);
            var part = new byte[Math.Min(16, content.Length)];
            content.Read(0, part);
            await File.WriteAllBytesAsync(Path.Combine(folder, Guid.NewGuid().ToString("N") + ".partial"), part, cancellationToken);
            throw;
        }
        await inner.WriteAsync(path, content, replacedTo, cancellationToken);
        AfterWrite?.Invoke(path);
    }

    public async Task<bool> MoveAsync(string from, string to, CancellationToken cancellationToken)
    {
        if (BeforeMove is not null) await BeforeMove(from);
        Change();
        return await inner.MoveAsync(from, to, cancellationToken);
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken)
    {
        Change();
        return inner.DeleteFileAsync(path, cancellationToken);
    }

    public Task DeleteFolderAsync(string folder, CancellationToken cancellationToken) => inner.DeleteFolderAsync(folder, cancellationToken);
    public Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken) => Space is null ? inner.GetSpaceAsync(cancellationToken) : Task.FromResult(Space);
    public bool IsTransient(Exception exception) => exception.Message == "NAS antwortet nicht" || inner.IsTransient(exception);
    public bool IsUnreadable(Exception exception) => inner.IsUnreadable(exception);
    public void Dispose() => inner.Dispose();
}
