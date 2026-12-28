using Microsoft.EntityFrameworkCore;

namespace MatBu.Data;

/// <summary>Where <see cref="Models.AppData"/> gets a table from when someone first asks for it.</summary>
public interface IAppTables
{
    List<T> Load<T>() where T : class;
}

/// <summary>Rows to look at: loaded without tracking.</summary>
internal sealed class ReadOnlyTables(MatBuDbContext db) : IAppTables
{
    public List<T> Load<T>() where T : class => db.Set<T>().AsNoTracking().ToList();
}

/// <summary>
/// Rows to change. EF Core compares them with what was loaded, so saving writes only the rows (and columns) that really changed; a table nobody
/// asked for is neither read nor written.
/// </summary>
internal sealed class TrackedTables(MatBuDbContext db) : IAppTables
{
    private readonly List<Action> _apply = [];
    private readonly HashSet<Type> _loaded = [];

    /// <summary>Whether somebody has asked for this table; only then something in it can have changed.</summary>
    public bool IsLoaded<T>() => _loaded.Contains(typeof(T));

    public List<T> Load<T>() where T : class
    {
        _loaded.Add(typeof(T));
        var rows = db.Set<T>().ToList();
        var original = new HashSet<T>(rows, ReferenceEqualityComparer.Instance);
        _apply.Add(() =>
        {
            var current = new HashSet<T>(rows, ReferenceEqualityComparer.Instance);
            foreach (var removed in original.Where(row => !current.Contains(row))) db.Remove(removed);
            foreach (var added in rows.Where(row => !original.Contains(row))) db.Add(added);
        });
        return rows;
    }

    /// <summary>Hands the rows that were added to or removed from the lists over to EF Core.</summary>
    public void Apply()
    {
        foreach (var apply in _apply) apply();
    }
}
