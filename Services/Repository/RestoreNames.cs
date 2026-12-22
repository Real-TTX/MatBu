using System.Collections.Concurrent;

namespace MatBu.Services.Repository;

/// <summary>
/// For a target that takes "Bild.jpg" and "bild.jpg" for the same name: the second must not replace the first, and nothing may go into a folder that has no place of its
/// own. Which one is the first follows from the order of the version, so it is the same one when a restore is repeated.
/// </summary>
internal sealed class RestoreNames
{
    // The names of the current folder, and the paths whose name was taken there already (with the one that has it).
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _taken = new(StringComparer.Ordinal);
    private string? _folder;

    /// <summary>Every entry that needs a place, in the order of the version (<see cref="IRestoreTargetDetails.Starting"/>).</summary>
    public void Add(ManifestEntry entry)
    {
        // The entries come folder by folder.
        if (_folder != entry.Folder)
        {
            _names.Clear();
            _folder = entry.Folder;
        }
        if (!_names.TryAdd(entry.Name, entry.Name) && _names[entry.Name] != entry.Name) _taken[entry.Path] = _names[entry.Name];
    }

    public void EnsureFree(ManifestEntry entry)
    {
        if (_taken.IsEmpty) return;
        for (var path = entry.Path; path.Length > 0; path = ManifestOrder.Split(path).Folder)
            if (_taken.TryGetValue(path, out var first))
                throw new IOException($"Neben „{first}“ ist am Ziel kein Platz für „{ManifestOrder.Split(path).Name}“, weil es Groß- und Kleinschreibung nicht unterscheidet");
    }
}
