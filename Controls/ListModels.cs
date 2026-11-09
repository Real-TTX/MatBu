using System.Text.Encodings.Web;

namespace MatBu.Controls;

public sealed record ToolbarOption(string Value, string Label);

/// <summary>One filter of a list toolbar: a select whose first option ("Alle …") shows everything.</summary>
public sealed record ToolbarFilter(string Name, string AllLabel, IReadOnlyList<ToolbarOption> Options, string? Selected);

/// <summary>
/// The toolbar above every list (<c>_Toolbar</c>): search, filters and sort in ONE GET form, so each change sends the whole state. The query names
/// are the page's own (<c>Search</c>, <c>KindFilter</c>, <c>Sort</c> ...); <see cref="Keep"/> carries values that are none of them. A page may
/// show several lists; the toolbar has no ids of its own.
/// </summary>
public sealed class ToolbarModel
{
    /// <summary>The address of the list (the form is sent there).</summary>
    public required string Action { get; init; }

    /// <summary>Names the list for screen readers ("Jobs").</summary>
    public string Label { get; init; } = "Liste";

    public string SearchName { get; init; } = "Search";

    public string? Search { get; init; }

    public string SearchPlaceholder { get; init; } = "Suchen …";

    public IReadOnlyList<ToolbarFilter> Filters { get; init; } = [];

    public string SortName { get; init; } = "Sort";

    public IReadOnlyList<ToolbarOption> SortOptions { get; init; } = [];

    public string? Sort { get; init; }

    public IReadOnlyDictionary<string, string?> Keep { get; init; } = new Dictionary<string, string?>();
}

/// <summary>The rows of one page of a list and where that page is.</summary>
public sealed class PagedList<T>
{
    public required IReadOnlyList<T> Items { get; init; }

    public required int PageNumber { get; init; }

    public required int TotalPages { get; init; }

    public required int TotalItems { get; init; }

    public required int PageSize { get; init; }

    /// <summary>Cuts <paramref name="all"/> into pages of <paramref name="pageSize"/>; a page number out of range shows the nearest page.</summary>
    public static PagedList<T> Create(IEnumerable<T> all, int pageNumber, int pageSize = 10)
    {
        var rows = all as IReadOnlyList<T> ?? all.ToList();
        var totalPages = Math.Max(1, (int)Math.Ceiling(rows.Count / (double)pageSize));
        var page = Math.Clamp(pageNumber, 1, totalPages);
        return new PagedList<T>
        {
            Items = rows.Skip((page - 1) * pageSize).Take(pageSize).ToList(),
            PageNumber = page,
            TotalPages = totalPages,
            TotalItems = rows.Count,
            PageSize = pageSize,
        };
    }
}

/// <summary>The pagination right below a list (<c>_Pager</c>): first, last and two pages around the current one.</summary>
public sealed class PagerModel
{
    public required string Action { get; init; }

    public required int PageNumber { get; init; }

    public required int TotalPages { get; init; }

    public int TotalItems { get; init; }

    public string PageName { get; init; } = "PageNumber";

    /// <summary>The query of the list (search, filters, sort), so a page keeps them.</summary>
    public IReadOnlyDictionary<string, string?> Query { get; init; } = new Dictionary<string, string?>();

    public static PagerModel For<T>(PagedList<T> list, string action, IReadOnlyDictionary<string, string?> query) => new()
    {
        Action = action,
        PageNumber = list.PageNumber,
        TotalPages = list.TotalPages,
        TotalItems = list.TotalItems,
        Query = query,
    };

    public string Url(int page)
    {
        var pairs = Query.Where(pair => !string.IsNullOrEmpty(pair.Value) && pair.Key != PageName)
            .Select(pair => $"{UrlEncoder.Default.Encode(pair.Key)}={UrlEncoder.Default.Encode(pair.Value!)}")
            .ToList();
        if (page > 1)
        {
            pairs.Add($"{PageName}={page}");
        }

        return pairs.Count == 0 ? Action : $"{Action}?{string.Join("&", pairs)}";
    }

    /// <summary>The page numbers to show; 0 stands for a gap.</summary>
    public IReadOnlyList<int> Window()
    {
        var shown = new SortedSet<int> { 1, TotalPages };
        for (var page = PageNumber - 2; page <= PageNumber + 2; page++)
        {
            if (page >= 1 && page <= TotalPages)
            {
                shown.Add(page);
            }
        }

        var result = new List<int>();
        var previous = 0;
        foreach (var page in shown)
        {
            if (previous != 0 && page - previous > 1)
            {
                result.Add(0);
            }

            result.Add(page);
            previous = page;
        }

        return result;
    }
}
