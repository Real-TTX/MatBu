using System.IO.Enumeration;

namespace MatBu.Services.Repository;

/// <summary>
/// A folder of this computer. On Linux every entry comes with rights, owner, inode, change time and extended attributes; on Windows with what .NET knows.
/// <para>Two things are passed on in <see cref="ManifestEntry.Device"/> that a manifest does not have a field for: a <b>folder</b> on another device than the folder it
/// lies in (a mount point) carries that device's number and keeps it in the manifest, so a later run notices when nothing is mounted there any more. A <b>file</b> with
/// more than one name (hard links) carries its device, which together with the inode tells <see cref="SnapshotBuilder"/> which names belong together; it is not saved.
/// A device file carries its own number, and its kind in the type bits of <see cref="ManifestEntry.Mode"/>.</para>
/// </summary>
public sealed class LocalFolderSource(string root, IReadOnlyList<string> selection, SnapshotSourceInfo info) : FolderTreeSource(selection, info), IFolderProbe
{
    private const FileAttributes SavedAttributes = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive;
    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false, RecurseSubdirectories = false };

    private readonly string _root = Literal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)));
    // The mounts the current folder lies in, from the source itself downwards (Linux), and the ones that were seen but not entered yet.
    private readonly Stack<Mount> _mounts = [];
    private readonly Dictionary<string, long> _mountsAhead = [];
    private long _device;

    private sealed record Mount(string Folder, long Device, ulong Inode);

    protected override Task ConnectAsync(CancellationToken cancellationToken) => Task.Run(() =>
    {
        _mounts.Clear();
        _mountsAhead.Clear();
        if (!OperatingSystem.IsLinux())
        {
            if (!Directory.Exists(_root)) throw Missing();
            return;
        }
        LinuxFileStatus? status;
        try { status = LinuxFile.GetStatus(_root, follow: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new SnapshotSourceException($"Die Quelle „{root}“ kann nicht gelesen werden: {FileErrors.Explain(ex)}.", ex); }
        if (status is not { Type: LinuxFileStatus.Folder } found) throw Missing();
        _mounts.Push(new Mount("", found.Device, found.Inode));
    }, cancellationToken);

    /// <summary>Windows cuts dots and blanks off the end of a name and then takes the file beside it, unless a path begins like this.</summary>
    private static string Literal(string path) =>
        !OperatingSystem.IsWindows() || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path :
        path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    private SnapshotSourceException Missing() => new($"Die Quelle „{root}“ ist nicht da. Ist der Datenträger oder die Freigabe eingehängt?");

    /// <summary>
    /// Called whenever something is missing or cannot be read: an unmounted disk or a NAS that went away looks like deleted files, and that must end the run
    /// instead of becoming a version without them.
    /// </summary>
    private void EnsurePresent(string folder)
    {
        SnapshotSourceException Gone(string place, Exception? inner = null) =>
            new($"Die Quelle „{place}“ ist während der Sicherung verschwunden. Ist der Datenträger oder die Freigabe noch eingehängt?", inner);

        if (!OperatingSystem.IsLinux())
        {
            if (!Directory.Exists(_root)) throw Gone(root);
            return;
        }
        foreach (var mount in _mounts.Where(mount => ManifestOrder.IsWithin(folder, mount.Folder)))
        {
            var path = FullPath(mount.Folder);
            LinuxFileStatus? status;
            try { status = LinuxFile.GetStatus(path, follow: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw Gone(path, ex); }
            if (status is not { } found || found.Device != mount.Device || found.Inode != mount.Inode) throw Gone(path);
        }
    }

    protected override Task<List<ListedEntry>> ListAsync(string folder, CancellationToken cancellationToken) => Task.Run(() =>
    {
        var path = FullPath(folder);
        if (OperatingSystem.IsLinux()) Enter(folder, path);
        var names = new List<ListedEntry>();
        try
        {
            foreach (var name in new FileSystemEnumerable<string>(path, (ref FileSystemEntry entry) => entry.FileName.ToString(), Everything))
            {
                cancellationToken.ThrowIfCancellationRequested();
                names.Add(new ListedEntry(name));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EnsurePresent(folder);
            throw;
        }
        // An empty listing may also mean that the disk was taken away just before it.
        EnsurePresent(folder);
        return names;
    }, cancellationToken);

    /// <summary>Remembers which device the folder lies on: its entries are compared with it.</summary>
    private void Enter(string folder, string path)
    {
        while (_mounts.Count > 1 && !ManifestOrder.IsWithin(folder, _mounts.Peek().Folder)) _mounts.Pop();
        LinuxFileStatus? status;
        try { status = LinuxFile.GetStatus(path, follow: folder.Length == 0); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            EnsurePresent(folder);
            throw;
        }
        if (status is not { Type: LinuxFileStatus.Folder } found)
        {
            EnsurePresent(folder);
            throw new DirectoryNotFoundException(folder);
        }
        if (_mountsAhead.Remove(folder, out var expected) && expected != found.Device)
            throw new SnapshotSourceException($"„{path}“ war beim Lesen des Ordners darüber noch eingehängt und ist es jetzt nicht mehr. Es wurde keine neue Version angelegt.");
        _device = found.Device;
        if (found.Device != _mounts.Peek().Device) _mounts.Push(new Mount(folder, found.Device, found.Inode));
    }

    protected override ValueTask<SourceEntry?> DescribeAsync(string folder, string name, CancellationToken cancellationToken) => ValueTask.FromResult(Describe(folder, name, isScan: true));

    public override Task<ManifestEntry?> GetAsync(ManifestEntry entry, CancellationToken cancellationToken) => Task.Run(() =>
        Describe(entry.Folder, entry.Name, isScan: false) switch
        {
            null => null,
            { Error: { } error } => throw new IOException(error),
            var item => item.Entry
        }, cancellationToken);

    private SourceEntry? Describe(string folder, string name, bool isScan)
    {
        var path = FullPath(Join(folder, name));
        try
        {
            var item = OperatingSystem.IsLinux() ? DescribeOnLinux(folder, name, path, isScan) : DescribeByDotNet(folder, name, path, isScan);
            if (item is not null) return item;
            EnsurePresent(folder);
            // .NET replaces what is not valid text, and with the replaced name the file cannot be found.
            return IsText(name) ? null : new SourceEntry(new ManifestEntry { Folder = folder, Name = name }, "Der Name ist kein gültiger Text (UTF-8) und muss geändert werden");
        }
        catch (Exception ex) when (ex is not SnapshotSourceException and (IOException or UnauthorizedAccessException))
        {
            if (ex is not UnauthorizedAccessException) EnsurePresent(folder);
            return new SourceEntry(new ManifestEntry { Folder = folder, Name = name }, FileErrors.Explain(ex));
        }
    }

    private static bool IsText(string name)
    {
        if (name.Contains('\uFFFD')) return false;
        for (var index = 0; index < name.Length; index++)
        {
            if (!char.IsSurrogate(name[index])) continue;
            if (index + 1 == name.Length || !char.IsSurrogatePair(name[index], name[index + 1])) return false;
            index++;
        }
        return true;
    }

    private SourceEntry? DescribeOnLinux(string folder, string name, string path, bool isScan)
    {
        if (LinuxFile.GetStatus(path) is not { } status) return null;
        var type = status.Type switch
        {
            LinuxFileStatus.Folder => EntryType.Folder,
            LinuxFileStatus.RegularFile => EntryType.File,
            LinuxFileStatus.SymbolicLink => EntryType.SymbolicLink,
            LinuxFileStatus.Pipe => EntryType.Pipe,
            LinuxFileStatus.BlockDevice or LinuxFileStatus.CharacterDevice => EntryType.Device,
            _ => (EntryType?)null
        };
        // A socket only means something to the program that has it open.
        if (type is null) return null;
        var entry = new ManifestEntry
        {
            Folder = folder,
            Name = name,
            Type = type.Value,
            Size = type == EntryType.File ? status.Size : 0,
            Modified = status.Modified,
            Changed = status.Changed,
            FileId = status.Inode,
            Mode = type == EntryType.Device ? status.Mode : status.Permissions,
            UserId = status.UserId,
            GroupId = status.GroupId,
            Device = type switch
            {
                EntryType.Device => status.SpecialDevice,
                EntryType.File when status.LinkCount > 1 => status.Device,
                EntryType.Folder when isScan && status.Device != _device => status.Device,
                _ => null
            }
        };
        if (type == EntryType.Folder && isScan && status.Device != _device) _mountsAhead[entry.Path] = status.Device;
        try
        {
            if (type == EntryType.SymbolicLink)
            {
                if (LinuxFile.ReadLink(path) is not { } target) return null;
                return new SourceEntry(entry with { Link = target });
            }
            if (type == EntryType.Folder && isScan) LinuxFile.EnsureFolderReadable(path);
        }
        catch (FileNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex is not UnauthorizedAccessException) EnsurePresent(folder);
            return new SourceEntry(entry with { Device = type == EntryType.Folder ? entry.Device : null }, FileErrors.Explain(ex));
        }
        if (type is not (EntryType.File or EntryType.Folder)) return new SourceEntry(entry);
        try { return new SourceEntry(entry with { ExtendedAttributes = LinuxFile.GetAttributes(path) }); }
        // The content can still be saved.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new SourceEntry(entry with { Warning = $"Erweiterte Attribute nicht lesbar ({FileErrors.Explain(ex)})" }); }
    }

    private static SourceEntry? DescribeByDotNet(string folder, string name, string path, bool isScan)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception ex) when (FileErrors.IsNotFound(ex)) { return null; }
        var isFolder = attributes.HasFlag(FileAttributes.Directory);
        FileSystemInfo item = isFolder ? new DirectoryInfo(path) : new FileInfo(path);
        // Only links are links: files that a cloud service or deduplication moved elsewhere are reparse points as well, and are read like any other.
        var target = attributes.HasFlag(FileAttributes.ReparsePoint) ? item.LinkTarget : null;
        var entry = new ManifestEntry
        {
            Folder = folder,
            Name = name,
            Type = target is not null ? EntryType.SymbolicLink : isFolder ? EntryType.Folder : EntryType.File,
            Size = target is null && item is FileInfo file ? file.Length : 0,
            Modified = FileTimes.From(item.LastWriteTimeUtc),
            // Windows has two kinds of links, for files and for folders: the attribute tells which one it was.
            Attributes = OperatingSystem.IsWindows() ? (int)(attributes & (target is null ? SavedAttributes : SavedAttributes | FileAttributes.Directory)) : null,
            // Without them a program that comes back does not start any more. Those of a link would be those of the file behind it.
            Mode = OperatingSystem.IsWindows() || target is not null ? null : (int)item.UnixFileMode,
            Link = target
        };
        if (!isScan || entry.Type != EntryType.Folder) return new SourceEntry(entry);
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(path, "*", Everything).GetEnumerator();
            entries.MoveNext();
            return new SourceEntry(entry);
        }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new SourceEntry(entry, FileErrors.Explain(ex)); }
    }

    public override Task<Stream> OpenReadAsync(ManifestEntry entry, CancellationToken cancellationToken) => Task.Run<Stream>(() =>
    {
        var path = FullPath(entry.Path);
        try
        {
            // Without a buffer of its own: whoever reads asks for large pieces.
            return OperatingSystem.IsLinux()
                ? new FileStream(LinuxFile.OpenForReading(path), FileAccess.Read, bufferSize: 0)
                : new FileStream(path, new FileStreamOptions { Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.ReadWrite | FileShare.Delete, BufferSize = 0, Options = FileOptions.SequentialScan });
        }
        catch (IOException)
        {
            EnsurePresent(entry.Folder);
            throw;
        }
    }, cancellationToken);

    public Task<bool> IsEmptyAsync(ManifestEntry folder, CancellationToken cancellationToken) => Task.Run(() =>
    {
        try { return !Directory.EnumerateFileSystemEntries(FullPath(folder.Path), "*", Everything).Any(); }
        // Whatever is wrong with it shows when it is listed.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }, cancellationToken);

    protected override Task<bool> IsRepositoryAsync(string path, CancellationToken cancellationToken) => Task.Run(() => File.Exists(Path.Combine(FullPath(path), "repository.json")), cancellationToken);

    private string FullPath(string path) => path.Length == 0 ? _root : Path.Join(_root, OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path);
}
