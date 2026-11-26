using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Html;

namespace MatBu.Controls;

/// <summary>Small helpers for the markup of the MatUi toolkit: icons of the sprite, the logo, initials, how the registry of MatDesign knows MatBu.</summary>
public static partial class Ui
{
    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex NameRegex();

    /// <summary>An icon of the page's inline sprite (<c>matui-icons.svg</c>); a test checks that every name the pages use is in it.</summary>
    public static IHtmlContent Icon(string name, string? extraClass = null)
    {
        if (!NameRegex().IsMatch(name))
        {
            throw new ArgumentException($"'{name}' is not an icon name.", nameof(name));
        }

        var classes = string.IsNullOrEmpty(extraClass) ? "mat-icon" : $"mat-icon {extraClass}";
        return new HtmlString($"<svg class=\"{classes}\" aria-hidden=\"true\" focusable=\"false\"><use href=\"#mat-i-{name}\"></use></svg>");
    }

    /// <summary>The logo tile of the toolkit with MatBu's mark in it (the mark brings its own tile).</summary>
    public static IHtmlContent Logo(string size = "md") =>
        new HtmlString($"<span class=\"mat-logo mat-logo--{size}\" role=\"img\" aria-label=\"{App.Name}\"><img src=\"/img/logo/matbu-mark.svg\" alt=\"\" /></span>");

    /// <summary>
    /// <c>is-invalid</c> when the form has an error for the field <paramref name="key"/> (the server's answer to a post), for its
    /// <c>mat-field</c>: <c>class="mat-field @Ui.Invalid(ViewData, "Input.Name")"</c>. The message itself is the <c>mat-error</c> span with
    /// <c>asp-validation-for</c>.
    /// </summary>
    public static string Invalid(Microsoft.AspNetCore.Mvc.ViewFeatures.ViewDataDictionary viewData, string key) =>
        viewData.ModelState.TryGetValue(key, out var entry) && entry.Errors.Count > 0 ? "is-invalid" : string.Empty;

    /// <summary>The first letters of a name, for an avatar.</summary>
    public static string Initials(string name)
    {
        var initials = string.Concat(name.Split([' ', '-', '_', '.', '@'], StringSplitOptions.RemoveEmptyEntries).Take(2).Select(part => char.ToUpperInvariant(part[0])));
        return initials.Length == 0 ? "?" : initials;
    }

    /// <summary>How the registry of MatDesign (AppRegistry) knows MatBu; the accent itself comes from <c>data-app</c> in <c>matui.css</c>.</summary>
    public static class App
    {
        public const string Id = "matbu";
        public const string Name = "MatBu";
        public const string Tagline = "Backup & Sync";

        /// <summary>The accent of the registry; it colours the bar of the browser and the installed app. A test compares it with <c>matui.css</c>.</summary>
        public const string Accent = "#0b7f8a";
    }
}
