// MatPlatform 2.6.0 – a copy from MatDesign, do not edit here
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.Extensions.Configuration;

namespace MatPlatform;

/// <summary>
/// The shells a page's menus are given to (docs/PLATFORM.md "The menus of the window in front"): on every <c>&lt;template data-app-menu&gt;</c> of the app it writes
/// <c>data-app-shell</c> with the origins of <c>MAT_FRAME_ANCESTORS</c> (<see cref="MatFrameAncestors.From"/>), the same list that may show the app in a frame.
/// matui.js then answers the hello of those shells (MatOS) with the menus, besides the app's own origin. Nothing changes without origins, and an attribute the page
/// wrote itself stays as it is. The app needs <c>@addTagHelper *, &lt;its assembly&gt;</c> in <c>_ViewImports.cshtml</c>, as for <c>&lt;mat-connections /&gt;</c>.
/// </summary>
[HtmlTargetElement("template", Attributes = MenuAttribute)]
public sealed class MatAppMenuTagHelper(IConfiguration configuration) : TagHelper
{
    public const string MenuAttribute = "data-app-menu";

    public const string ShellAttribute = "data-app-shell";

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Attributes.ContainsName(ShellAttribute))
        {
            return;
        }

        var origins = MatFrameAncestors.From(configuration);
        if (origins.Count > 0)
        {
            output.Attributes.SetAttribute(ShellAttribute, string.Join(' ', origins));
        }
    }
}
