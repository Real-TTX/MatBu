using System.Collections.Concurrent;

namespace MatBu.Services.Repository;

/// <summary>
/// A repository on an SMB share that MatBu reaches itself, without a mount. Operations are repeated on a new connection for about 38 seconds
/// (SmbClientService); whoever needs more patience repeats them.
/// </summary>
public sealed class SmbRepositoryStorage : IRepositoryStorage
{
    private readonly SmbClientService _smb;
    private readonly string _target;
    private readonly string _root;
    private readonly SmbLocation _repository;
    private readonly (string Username, string Password)? _credential;
    private readonly SmbFolderCache _folders;
    /// <summary>Unfinished files that are not needed any more but could not be removed at the time.</summary>
    private readonly ConcurrentQueue<string> _leftovers = new();

    /// <summary>The repository lies in "&lt;location&gt;/MatBu/repository". The service is shared and stays open when the storage is disposed.</summary>
    public SmbRepositoryStorage(SmbClientService smb, string location, (string Username, string Password)? credential)
    {
        _smb = smb;
        _credential = credential;
        _target = SmbPath.Parse(location).UncPath;
        _root = _target + "\\" + LocalRepositoryStorage.RepositoryFolder.Replace('/', '\\');
        _repository = SmbPath.Parse(_root);
        _folders = new SmbFolderCache(_repository.Directory!.Replace('/', '\\'));
    }

    public string Location => _root;
    public long ConnectionLosses => _smb.ConnectionLosses(_repository);

    public Task<bool> TargetExistsAsync(CancellationToken cancellationToken) => _smb.FolderExistsAsync(_target, _credential, cancellationToken);

    public Task<IReadOnlyList<StorageEntry>> ListAsync(string folder, CancellationToken cancellationToken) =>
        _smb.ListFolderAsync(_root, folder.Length == 0 ? "" : Check(folder), _credential, cancellationToken);

    public Task<byte[]?> ReadFileAsync(string path, int maximumLength, CancellationToken cancellationToken) => _smb.ReadFileAsync(_root, Check(path), maximumLength, _credential, cancellationToken);

    public Task ReadRangeAsync(string path, long offset, Memory<byte> buffer, CancellationToken cancellationToken) => _smb.ReadRangeAsync(_root, Check(path), offset, buffer, _credential, cancellationToken);

    public async Task<(long Length, ChunkId Hash)?> HashAsync(string path, CancellationToken cancellationToken)
    {
        using var hash = new FileHash();
        return await ReadThroughAsync(path, hash, cancellationToken) ? (hash.Length, hash.Finish()) : null;
    }

    public Task<bool> ReadThroughAsync(string path, IFileReader reader, CancellationToken cancellationToken) => _smb.ReadThroughAsync(_root, Check(path), reader, _credential, cancellationToken);

    public async Task WriteAsync(string path, IReadOnlyList<ReadOnlyMemory<byte>> content, ChunkId hash, string replacedTo, CancellationToken cancellationToken)
    {
        Check(path);
        Check(replacedTo);
        var losses = ForgetFoldersAfterLoss();
        var unfinished = new List<string>();
        var answers = true;
        try { await _smb.PublishAsync(_root, path, content, hash, replacedTo, unfinished, _folders, _credential, cancellationToken); }
        catch (Exception ex)
        {
            answers = ex is OperationCanceledException ? losses == ConnectionLosses : !IsTransient(ex);
            throw;
        }
        finally
        {
            foreach (var partial in unfinished) _leftovers.Enqueue(partial);
            // Not while the server does not answer: that would only wait once more for the same timeout.
            if (answers && !_leftovers.IsEmpty) await RemoveLeftoversAsync();
        }
    }

    public Task<bool> MoveAsync(string from, string to, CancellationToken cancellationToken)
    {
        ForgetFoldersAfterLoss();
        return _smb.MoveFileAsync(_root, Check(from), Check(to), _folders, _credential, cancellationToken);
    }

    public Task DeleteFileAsync(string path, CancellationToken cancellationToken) => _smb.DeleteFileAsync(_root, Check(path), _credential, cancellationToken);

    public Task DeleteFolderAsync(string folder, CancellationToken cancellationToken) => _smb.DeleteEmptyFolderAsync(_root, Check(folder), _folders, _credential, cancellationToken);

    /// <summary>A server that does not answer counts as one that does not say: the write that follows reports it, and is repeated for longer.</summary>
    public async Task<StorageSpace?> GetSpaceAsync(CancellationToken cancellationToken)
    {
        try { return await _smb.GetSpaceAsync(_root, _credential, cancellationToken); }
        catch (SmbOperationException) { return null; }
    }

    public bool IsTransient(Exception exception) => exception is SmbOperationException { IsTransient: true };
    public bool IsUnreadable(Exception exception) => exception is SmbOperationException { IsUnreadable: true };

    public void Dispose() { }

    private long ForgetFoldersAfterLoss()
    {
        var losses = ConnectionLosses;
        _folders.ForgetAfterLoss(losses);
        return losses;
    }

    /// <summary>What cannot be removed now is tried again after the next write; whatever is left then goes when the repository is opened.</summary>
    private async Task RemoveLeftoversAsync()
    {
        for (var count = _leftovers.Count; count > 0 && _leftovers.TryDequeue(out var partial); count--)
        {
            try { await _smb.DeleteFileAsync(_root, partial, _credential, CancellationToken.None, repeats: 0); }
            catch (SmbOperationException)
            {
                _leftovers.Enqueue(partial);
                return;
            }
        }
    }

    private static string Check(string path) =>
        path.Length > 0 && path.Split('/').All(segment => segment is not ("" or "." or "..") && !segment.Contains('\\'))
            ? path
            : throw new ArgumentException($"Ungültiger Pfad im Repository: '{path}'.", nameof(path));
}
