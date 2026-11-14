namespace MatBu.Controls;

public enum ActionKind
{
    /// <summary>The main action (Speichern, Erstellen): first and filled.</summary>
    Primary,

    /// <summary>Everything else (Zurück, Testen ...).</summary>
    Default,

    /// <summary>Delete and the like: always last, with space before it.</summary>
    Danger,
}

/// <summary>
/// One button of an action bar. A link when <see cref="Url"/> is set; otherwise a submit button of the form around the bar, sent to
/// <see cref="FormAction"/> when that is set (for example the Delete handler of an edit page).
/// </summary>
public sealed record ActionItem(string Label, string Icon, ActionKind Kind = ActionKind.Default)
{
    public string? Url { get; init; }

    public string? FormAction { get; init; }

    /// <summary>Asked before the button acts ("Job wirklich löschen?").</summary>
    public string? Confirm { get; init; }

    /// <summary>Skips the browser's validation of the form (Delete and Back must work with an invalid form).</summary>
    public bool NoValidate { get; init; }

    public static ActionItem Save(string label = "Speichern") => new(label, "save", ActionKind.Primary);

    public static ActionItem Back(string url, string label = "Zurück") => new(label, "back") { Url = url };

    public static ActionItem Create(string label, string url) => new(label, "plus", ActionKind.Primary) { Url = url };

    public static ActionItem Delete(string formAction, string confirm, string label = "Löschen") =>
        new(label, "trash", ActionKind.Danger) { FormAction = formAction, Confirm = confirm, NoValidate = true };
}

/// <summary>
/// The row of buttons below a list or a form (<c>_ActionBar</c>): left-aligned, from positive to negative (Speichern, Zurück, …) and the
/// dangerous ones last with space before them, whatever order they are given in.
/// </summary>
public sealed class ActionBarModel(IEnumerable<ActionItem?> items)
{
    /// <summary>The actions below a list (MatUi <c>mat-actions</c>, left-aligned, no line above); without it the button row of a form.</summary>
    public bool UnderList { get; init; }

    public IReadOnlyList<ActionItem> Items { get; } = items.OfType<ActionItem>().OrderBy(item => item.Kind).ToList();

    public IEnumerable<ActionItem> Main => Items.Where(item => item.Kind != ActionKind.Danger);

    public IEnumerable<ActionItem> Dangerous => Items.Where(item => item.Kind == ActionKind.Danger);
}
