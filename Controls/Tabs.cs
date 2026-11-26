namespace MatBu.Controls;

/// <summary>A tab: a link to a page of its own (<see cref="Url"/>) or a panel on the same page (<see cref="PanelId"/>).</summary>
public sealed record TabItem(string Key, string Label, string Icon)
{
    public string? Url { get; init; }

    public string? PanelId { get; init; }
}

/// <summary>
/// The tabs of a page with several areas (<c>_Tabs</c>). Link tabs switch between pages (Jobs / Historie, the areas of the settings); panel tabs
/// show one <c>&lt;section data-tab-panel&gt;</c> of the same page at a time (tabs.js, scoped to its own <see cref="Id"/>, so a page may hold
/// several tab controls). A panel with a validation error opens by itself.
/// </summary>
public sealed class TabsModel
{
    /// <summary>Unique on the page; the panels name it in <c>data-tabs-for</c>.</summary>
    public required string Id { get; init; }

    public required string Label { get; init; }

    public required IReadOnlyList<TabItem> Items { get; init; }

    public string? Active { get; init; }

    public bool IsActive(TabItem item) => item.Key == (Active ?? Items.FirstOrDefault()?.Key);
}
