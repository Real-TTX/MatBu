using MatBu.Services.Repository;
using SMBLibrary;
using SMBLibrary.Client;
using SmbFileAttributes = SMBLibrary.FileAttributes;

namespace MatBu.Services;

/// <summary>What restoring to a share needs (<see cref="SmbRestoreTarget"/>); every operation may run twice, because a lost connection repeats it.</summary>
public sealed partial class SmbClientService
{
    internal static SmbFolderCache FoldersOf(string location) => new((SmbPath.Parse(location).Directory ?? "").Replace('/', '\\').Trim('\\'));

    internal Task<bool> EnsureTargetFolderAsync(string location, string path, SmbFolderCache folders, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share =>
        {
            share.EnsureFolder(share.FullPath(path), folders, mayCreateRoot: true);
            return true;
        }, cancellationToken);

    /// <summary>Writes these pieces one after the other from <paramref name="offset"/> on; the last ones are flushed.</summary>
    internal Task<bool> WriteTargetAsync(
        string location, string path, long offset, IReadOnlyList<ReadOnlyMemory<byte>> pieces, bool isLast, SmbFolderCache folders, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        long done = 0;
        return RunAsync(location, credential, share =>
        {
            using var file = share.OpenPartial(share.FullPath(path), folders, mayCreateRoot: true);
            long start = 0;
            foreach (var piece in pieces)
            {
                // What the server confirmed over the connection before does not have to go again.
                for (var from = (int)Math.Max(0, Math.Min(piece.Length, done - start)); from < piece.Length;)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var count = Math.Min(share.WriteSlice, piece.Length - from);
                    file.Write(offset + start + from, piece.Slice(from, count).ToArray());
                    from += count;
                    done = start + from;
                }
                start += piece.Length;
            }
            if (isLast) file.Flush();
            return true;
        }, cancellationToken, () => done);
    }

    /// <summary>Gives the finished file its name, in place of one that may be there, with its time and attributes.</summary>
    internal Task<bool> FinishTargetAsync(string location, string partial, string path, long modified, int attributes, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share =>
        {
            // Without the partial file the answer to an earlier rename was lost.
            if (share.Find(share.FullPath(partial), partial) is not null)
            {
                share.SetState(share.FullPath(partial), isFolder: false, modified, attributes & ~(int)SmbFileAttributes.ReadOnly);
                share.Replace(share.FullPath(partial), share.FullPath(path), flushes: false);
            }
            share.SetState(share.FullPath(path), isFolder: false, modified, attributes);
            return true;
        }, cancellationToken);

    internal Task<bool> SetTargetStateAsync(string location, string path, bool isFolder, long modified, int attributes, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share =>
        {
            share.SetState(share.FullPath(path), isFolder, modified, attributes);
            return true;
        }, cancellationToken);

    private sealed partial class SmbShare
    {
        public void SetState(string path, bool isFolder, long modified, int attributes)
        {
            const AccessMask Access = (AccessMask)(FileAccessMask.FILE_READ_ATTRIBUTES | FileAccessMask.FILE_WRITE_ATTRIBUTES) | AccessMask.SYNCHRONIZE;
            var kind = isFolder ? CreateOptions.FILE_DIRECTORY_FILE : CreateOptions.FILE_NON_DIRECTORY_FILE;
            var status = store.CreateFile(out var handle, out _, path, Access, 0, ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete, CreateDisposition.FILE_OPEN, kind | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null);
            if (status != NTStatus.STATUS_SUCCESS) throw Failure("Setzen der Zeit", status);
            try
            {
                var state = new FileBasicInformation
                {
                    // Zero would mean "leave it as it is".
                    FileAttributes = (SmbFileAttributes)attributes | (isFolder ? SmbFileAttributes.Directory : attributes == 0 ? SmbFileAttributes.Normal : 0)
                };
                if (modified != 0) state.LastWriteTime = FileTimes.ToUtc(modified);
                status = store.SetFileInformation(handle, state);
                // Some servers do not take attributes; the time and the content count.
                if (status != NTStatus.STATUS_SUCCESS && SmbStatus.IsTransient(status)) throw Failure("Setzen der Zeit", status);
            }
            finally { Close(handle); }
        }
    }
}
