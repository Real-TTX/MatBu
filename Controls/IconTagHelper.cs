using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace MatBu.Controls;

/// <summary>
/// An icon of the MatUi sprite that the layout inlines (<c>wwwroot/matui/matui-icons.svg</c>): <c>&lt;icon name="trash" /&gt;</c> becomes
/// <c>&lt;svg class="mat-icon"&gt;&lt;use href="#mat-i-trash"&gt;</c>. A unit test checks that every name the pages use exists in the sprite.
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
        output.Attributes.SetAttribute("class", string.IsNullOrEmpty(extraClass) ? "mat-icon" : $"mat-icon {extraClass}");
        output.Attributes.SetAttribute("aria-hidden", "true");
        output.Attributes.SetAttribute("focusable", "false");
        output.Content.SetHtmlContent($"<use href=\"#mat-i-{Name}\"></use>");
    }
}
