using System.Diagnostics;
using MatBu.Services.Repository;
using SMBLibrary;
using SMBLibrary.Client;
using SmbFileAttributes = SMBLibrary.FileAttributes;

namespace MatBu.Services;

/// <summary>An entry of a folder on a share. <see cref="Id"/> is 0 when the server does not name one.</summary>
internal readonly record struct SmbEntry(string Name, bool IsFolder, long Size, long Modified, long Changed, long Created, ulong Id, int Attributes, uint ReparseTag);

/// <summary>What reading a share as a source needs (<see cref="SmbFolderSource"/>). "location" is the folder of the source, paths in it are written with "/".</summary>
public sealed partial class SmbClientService
{
    /// <summary>Null when there is no such folder. The listing is complete, or there is an error.</summary>
    internal Task<List<SmbEntry>?> ListSourceAsync(string location, string folder, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync(location, credential, share => share.ListEntries(share.FullPath(folder)), cancellationToken);

    /// <summary>A single entry as it is now; null when it is gone. Works for a file that somebody has locked, too.</summary>
    internal Task<SmbEntry?> FindSourceAsync(string location, string path, (string Username, string Password)? credential, CancellationToken cancellationToken) =>
        RunAsync<SmbEntry?>(location, credential, share => share.Find(share.FullPath(path), path), cancellationToken);

    /// <summary>Whether the server says that it is Samba. One that does not even understand the question is not: that is no reason to wait and ask again.</summary>
    internal async Task<bool> IsSambaAsync(string location, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        try { return await RunAsync(location, credential, share => share.IsSamba(), cancellationToken, repeats: 0); }
        catch (SmbOperationException) { return false; }
    }

    /// <summary>
    /// Reads from <paramref name="offset"/> on until the buffer is full or the file ends, and returns how much there was. With <paramref name="isLast"/> the state of the
    /// file after the last byte is returned as well: it is asked on the same handle, which saves the two requests of opening it again.
    /// </summary>
    internal async Task<(int Count, SmbEntry? State)> ReadSourceAsync(
        string location, string path, long offset, Memory<byte> buffer, bool isLast, (string Username, string Password)? credential, CancellationToken cancellationToken)
    {
        var done = 0;
        return await RunAsync<(int, SmbEntry?)>(location, credential, share =>
        {
            using var file = share.OpenSource(share.FullPath(path), path);
            while (done < buffer.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = file.ReadUpTo(offset + done, buffer[done..]);
                if (count == 0) break;
                done += count;
            }
            return (done, isLast ? file.State(path) : null);
        }, cancellationToken, () => done);
    }

    private sealed partial class SmbShare
    {
        private static readonly FileInformationClass[] Listings = [FileInformationClass.FileIdBothDirectoryInformation, FileInformationClass.FileDirectoryInformation];

        public List<SmbEntry>? ListEntries(string path)
        {
            // Every server knows the last kind; the first one also names the file ids and what a link is.
            foreach (var kind in Listings)
            {
                // Opened for each kind: a handle goes on where its last question ended.
                var status = OpenFolder(path, AccessMask.GENERIC_READ, CreateDisposition.FILE_OPEN, out var handle);
                if (SmbStatus.IsNotFound(status)) return null;
                if (status != NTStatus.STATUS_SUCCESS) throw Refused(status) ?? Failure("Ordnerauflistung", status);
                try
                {
                    status = store.QueryDirectory(out var found, handle, "*", kind);
                    if (status is NTStatus.STATUS_NOT_SUPPORTED or NTStatus.STATUS_INVALID_INFO_CLASS or NTStatus.STATUS_INVALID_PARAMETER && kind != Listings[^1]) continue;
                    // SMBLibrary asks until the server has no more names. Any other end means that names are missing, and they would count as deleted.
                    if (status != NTStatus.STATUS_NO_MORE_FILES && !(status == NTStatus.STATUS_NO_SUCH_FILE && found.Count == 0)) throw Refused(status) ?? Failure("Ordnerauflistung", status);
                    return found.Select(Describe).Where(entry => entry.Name is not ("." or "..")).ToList();
                }
                finally { Close(handle); }
            }
            throw new UnreachableException();
        }

        private static SmbEntry Describe(QueryDirectoryFileInformation item) => item switch
        {
            // For a reparse point the field of the extended attributes holds its kind.
            FileIdBothDirectoryInformation full => Create(full.FileName, full.FileAttributes, full.EndOfFile, full.LastWriteTime, full.ChangeTime, full.CreationTime, full.FileId,
                full.FileAttributes.HasFlag(SmbFileAttributes.ReparsePoint) ? full.EaSize : 0),
            FileDirectoryInformation plain => Create(plain.FileName, plain.FileAttributes, plain.EndOfFile, plain.LastWriteTime, plain.ChangeTime, plain.CreationTime, 0, 0),
            _ => throw new InvalidDataException("Der SMB-Server hat die Ordnerauflistung in einer unbekannten Form beantwortet.")
        };

        internal static SmbEntry Create(string name, SmbFileAttributes attributes, long size, DateTime? modified, DateTime? changed, DateTime? created, ulong id, uint tag)
        {
            var isFolder = attributes.HasFlag(SmbFileAttributes.Directory);
            return new SmbEntry(name, isFolder, isFolder ? 0 : size, Time(modified), Time(changed), Time(created), id, (int)attributes, tag);
        }

        private static long Time(DateTime? value) => value is { } time ? FileTimes.From(time) : 0;

        public SmbEntry? Find(string path, string name)
        {
            var status = store.CreateFile(out var handle, out _, path, AccessMask.SYNCHRONIZE | (AccessMask)FileAccessMask.FILE_READ_ATTRIBUTES, 0,
                ShareAccess.Read | ShareAccess.Write | ShareAccess.Delete, CreateDisposition.FILE_OPEN, CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null);
            if (SmbStatus.IsNotFound(status)) return null;
            if (status != NTStatus.STATUS_SUCCESS) throw Refused(status) ?? Failure("Lesen", status);
            using var file = new SmbFile(this, handle);
            return file.State(name);
        }

        public bool IsSamba()
        {
            var status = store.GetFileSystemInformation(out var info, FileSystemInformationClass.FileFsObjectIdInformation);
            if (SmbStatus.IsTransient(status)) throw Failure("Abfrage des Servers", status);
            // Its mark (0x536D4261, "SmBa") stands behind the id of the volume, where Windows has zeros.
            return status == NTStatus.STATUS_SUCCESS && info is FileFsObjectIdInformation { ExtendedInfo: [0x61, 0x42, 0x6D, 0x53, ..] };
        }

        public SmbFile OpenSource(string path, string name)
        {
            var status = Open(path, AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, CreateDisposition.FILE_OPEN, out var file);
            if (SmbStatus.IsNotFound(status)) throw new FileNotFoundException($"Die Datei '{name}' gibt es auf der Freigabe nicht mehr.", name);
            return file ?? throw Refused(status) ?? Failure("Lesen", status);
        }

        /// <summary>
        /// What concerns this one entry only and will be the same in a minute. Everywhere else in this class a locked file is worth waiting for, because MatBu itself
        /// may have locked it over a connection that broke; the files of a source belong to others.
        /// </summary>
        internal static SmbOperationException? Refused(NTStatus status) => status switch
        {
            NTStatus.STATUS_ACCESS_DENIED => new("Zugriff verweigert", isTransient: false),
            NTStatus.STATUS_SHARING_VIOLATION or NTStatus.STATUS_FILE_LOCK_CONFLICT => new("von einem anderen Programm gesperrt", isTransient: false),
            NTStatus.STATUS_DELETE_PENDING => new("wird gerade gelöscht", isTransient: false),
            _ => null
        };
    }

    private sealed partial class SmbFile
    {
        /// <summary>0 at the end of the file.</summary>
        public int ReadUpTo(long offset, Memory<byte> buffer)
        {
            var status = share.Store.ReadFile(out var data, handle, offset, Math.Min(ReadSlice, buffer.Length));
            if (status == NTStatus.STATUS_END_OF_FILE || status == NTStatus.STATUS_SUCCESS && data is not { Length: > 0 }) return 0;
            if (status != NTStatus.STATUS_SUCCESS) throw SmbShare.Refused(status) ?? share.Failure("Lesen", status);
            data.CopyTo(buffer);
            return data.Length;
        }

        public SmbEntry State(string path)
        {
            var status = share.Store.GetFileInformation(out var info, handle, FileInformationClass.FileNetworkOpenInformation);
            if (status != NTStatus.STATUS_SUCCESS || info is not FileNetworkOpenInformation state) throw SmbShare.Refused(status) ?? share.Failure("Lesen der Dateigröße", status);
            return SmbShare.Create(path[(path.LastIndexOf('/') + 1)..], state.FileAttributes, state.EndOfFile, state.LastWriteTime, state.ChangeTime, state.CreationTime, 0, 0);
        }
    }
}
