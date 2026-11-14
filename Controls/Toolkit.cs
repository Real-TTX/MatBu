using System.Text.RegularExpressions;

namespace MatBu.Controls;

/// <summary>
/// What the pages need of the MatUi toolkit (MatDesign) as text: the icon sprite, which every page inlines once (rule ICON-01), and the names in it.
/// The files themselves (<c>wwwroot/matui</c>) are a copy of the toolkit (rule CODE-03); <c>scripts/update-matui.ps1</c> brings a newer one.
/// </summary>
public sealed partial class Toolkit
{
    public Toolkit(IWebHostEnvironment environment)
    {
        Sprite = Read(environment, "matui/matui-icons.svg") ?? string.Empty;
        MatUiVersion = VersionRegex().Match(Read(environment, "matui/matui.css", firstLineOnly: true) ?? string.Empty) is { Success: true } match
            ? match.Groups[1].Value
            : "unbekannt";
        IconNames = SymbolRegex().Matches(Sprite).Select(item => item.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The sprite as markup: a hidden <c>svg</c> with one <c>symbol</c> per icon (<c>mat-i-NAME</c>).</summary>
    public string Sprite { get; }

    /// <summary>The version of the MatUi copy in <c>wwwroot/matui</c> (the first line of <c>matui.css</c> says it).</summary>
    public string MatUiVersion { get; }

    public IReadOnlySet<string> IconNames { get; }

    private static string? Read(IWebHostEnvironment environment, string path, bool firstLineOnly = false)
    {
        var file = environment.WebRootFileProvider.GetFileInfo(path);
        if (!file.Exists)
        {
            return null;
        }

        using var reader = new StreamReader(file.CreateReadStream());
        return firstLineOnly ? reader.ReadLine() : reader.ReadToEnd();
    }

    [GeneratedRegex(@"MatUi (\d+\.\d+\.\d+)")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"<symbol id=""mat-i-([a-z0-9-]+)""")]
    private static partial Regex SymbolRegex();
}
