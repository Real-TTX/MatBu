using System.Runtime.CompilerServices;

namespace MatBu.Services.Repository;

/// <summary>Can say whether a folder has anything in it; asked only when something that was mounted there may be missing.</summary>
public interface IFolderProbe
{
    Task<bool> IsEmptyAsync(ManifestEntry folder, CancellationToken cancellationToken);
}

/// <summary>A name in a folder. <see cref="Entry"/> stays null when the details have to be asked for one by one; then only the names of a folder are in memory.</summary>
public readonly record struct ListedEntry(string Name, SourceEntry? Entry = null);

/// <summary>
/// A source that is listed folder by folder (a local folder, an SMB share). This class brings the order of a manifest, the selection and what never belongs
/// into a backup: the repository itself and the ".matbu" folders of the older methods. What a derived class has to know:
/// <list type="bullet">
/// <item>A folder that turns out to be unreadable only when its turn comes is delivered a second time, now with its error: its entry was passed on long before.</item>
/// <item>A <see cref="SnapshotSourceException"/> from any call ends the run; everything else counts for the one entry or folder only.</item>
/// <item>A selected path that does not exist is delivered with an error, so the last version of it is kept and someone hears about it.</item>
/// </list>
/// </summary>
public abstract class FolderTreeSource(IReadOnlyList<string> selection, SnapshotSourceInfo info) : ISnapshotSource
{
    private const string OldMethodFolder = ".matbu";

    /// <summary>Always with the real selection: what is not in it does not count as gone.</summary>
    public SnapshotSourceInfo Info { get; } = info with { Selection = selection };

    /// <summary>What is left out besides, by its path; a folder with everything in it, without looking into it.</summary>
    public Func<string, bool>? IsExcluded { get; init; }

    /// <summary>Checks that the source is there; otherwise a <see cref="SnapshotSourceException"/>.</summary>
    protected abstract Task ConnectAsync(CancellationToken cancellationToken);

    /// <summary>What lies in this folder ("" = top), in any order. <see cref="DirectoryNotFoundException"/> only when the folder is really gone while the source is still there.</summary>
    protected abstract Task<List<ListedEntry>> ListAsync(string folder, CancellationToken cancellationToken);

    /// <summary>The details of a name that was listed without them; null when it is gone or not to be saved (a socket).</summary>
    protected virtual ValueTask<SourceEntry?> DescribeAsync(string folder, string name, CancellationToken cancellationToken) => throw new NotSupportedException();

    /// <summary>Whether the folder "MatBu/repository" at this path really is a repository.</summary>
    protected abstract Task<bool> IsRepositoryAsync(string path, CancellationToken cancellationToken);

    public abstract Task<Stream> OpenReadAsync(ManifestEntry entry, CancellationToken cancellationToken);
    public abstract Task<ManifestEntry?> GetAsync(ManifestEntry entry, CancellationToken cancellationToken);
    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public async IAsyncEnumerable<SourceEntry> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await ConnectAsync(cancellationToken);
        // Of the folders above the current one only the names of their subfolders are kept.
        var open = new Stack<Level>();
        var folder = "";
        while (true)
        {
            var listing = new List<ListedEntry>();
            string? error = null;
            try { listing = await ListAsync(folder, cancellationToken); }
            catch (Exception ex) when (FileErrors.IsNotFound(ex) && folder.Length > 0) { /* deleted since the folder above was listed */ }
            catch (Exception ex) when (IsLocal(ex, cancellationToken)) { error = FileErrors.Explain(ex); }
            if (error is not null)
            {
                if (folder.Length == 0) throw new SnapshotSourceException($"Die Quelle kann nicht gelesen werden: {error}.");
                var (parent, name) = ManifestOrder.Split(folder);
                yield return new SourceEntry(new ManifestEntry { Folder = parent, Name = name, Type = EntryType.Folder }, error);
            }

            var isWhole = SourceSelection.Includes(folder, selection);
            if (!isWhole) listing = Narrow(folder, listing);
            listing.Sort((left, right) => string.CompareOrdinal(left.Name, right.Name));

            var subfolders = new List<string>();
            for (var index = 0; index < listing.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (name, item) = listing[index];
                // Two names that are not valid text can look the same here; one of them carries the warning for both.
                if (index > 0 && listing[index - 1].Name == name) continue;
                if (IsExcluded?.Invoke(Join(folder, name)) == true) continue;
                item ??= await DescribeAsync(folder, name, cancellationToken);
                if (item is null) continue;
                var path = item.Entry.Path;
                if (item.Entry.Type == EntryType.Folder)
                {
                    if (name.Equals(OldMethodFolder, StringComparison.OrdinalIgnoreCase) || await IsOwnRepositoryAsync(path, cancellationToken)) continue;
                    if (item.Error is null) subfolders.Add(name);
                }
                else if (!isWhole && item.Error is null && !SourceSelection.Includes(path, selection)) item = item with { Error = MissingSelection };
                yield return item;
            }

            open.Push(new Level(folder, subfolders));
            while (open.TryPeek(out var level) && level.Next == level.Subfolders.Count) open.Pop();
            if (!open.TryPeek(out var next)) yield break;
            folder = Join(next.Folder, next.Subfolders[next.Next++]);
        }
    }

    protected static string Join(string folder, string name) => folder.Length == 0 ? name : folder + "/" + name;

    /// <summary>An error of one entry or folder, not of the whole source and not the end of the run.</summary>
    protected static bool IsLocal(Exception exception, CancellationToken cancellationToken) =>
        exception is not (SnapshotSourceException or OutOfMemoryException) && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private const string MissingSelection = "Der ausgewählte Pfad ist nicht da";

    /// <summary>Of a folder that is not selected itself: what is selected in it, and what leads there. What should be there and is not is added with an error.</summary>
    private List<ListedEntry> Narrow(string folder, List<ListedEntry> listing)
    {
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var wanted = selection.Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(path => path[prefix.Length..].Split('/')[0]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = listing.Where(item => wanted.Contains(item.Name)).ToList();
        wanted.ExceptWith(result.Select(item => item.Name));
        result.AddRange(wanted.Select(name => new ListedEntry(name, new SourceEntry(new ManifestEntry { Folder = folder, Name = name }, MissingSelection))));
        return result;
    }

    // At any depth: a source that contains its own target would otherwise save each version again with the next one, and double every time.
    private async Task<bool> IsOwnRepositoryAsync(string path, CancellationToken cancellationToken) =>
        ("/" + path).EndsWith("/" + LocalRepositoryStorage.RepositoryFolder, StringComparison.OrdinalIgnoreCase) && await IsRepositoryAsync(path, cancellationToken);

    private sealed class Level(string folder, List<string> subfolders)
    {
        public string Folder => folder;
        public List<string> Subfolders => subfolders;
        public int Next { get; set; }
    }
}
