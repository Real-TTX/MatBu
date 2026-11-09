using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace MatBu.Controls;

/// <summary>
/// An icon of the sprite in the layout (<c>Pages/Shared/_Icons.cshtml</c>): <c>&lt;icon name="trash" /&gt;</c> becomes
/// <c>&lt;svg class="ui-icon"&gt;&lt;use href="#icon-trash"&gt;</c>. A unit test checks that every name the pages use exists in the sprite.
/// </summary>
[HtmlTargetElement("icon", TagStructure = TagStructure.WithoutEndTag)]
public sealed partial class IconTagHelper : TagHelper
{
    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex NameRegex();

    public string Name { get; set; } = string.Empty;

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (!NameRegex().IsMatch(Name))
        {
            throw new InvalidOperationException($"'{Name}' is not an icon name.");
        }

        output.TagName = "svg";
        output.TagMode = TagMode.StartTagAndEndTag;
        var extraClass = output.Attributes["class"]?.Value?.ToString();
        output.Attributes.SetAttribute("class", string.IsNullOrEmpty(extraClass) ? "ui-icon" : $"ui-icon {extraClass}");
        output.Attributes.SetAttribute("aria-hidden", "true");
        output.Attributes.SetAttribute("focusable", "false");
        output.Content.SetHtmlContent($"<use href=\"#icon-{Name}\"></use>");
    }
}
