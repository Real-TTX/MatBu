using System.Text.RegularExpressions;

namespace MatBu.Tests;

/// <summary>
/// Every icon a page, a control or a script of MatBu names exists in the MatUi sprite (wwwroot/matui/matui-icons.svg); a missing one would render
/// empty. And the accent MatBu gives the browser bar is the one MatDesign registered for it.
/// </summary>
public sealed partial class IconSpriteTests
{
    [GeneratedRegex("""<symbol id="mat-i-([a-z0-9-]+)" """)]
    private static partial Regex SymbolRegex();

    [GeneratedRegex("""<icon name="([a-z0-9-]+)"[^>]*/>|#mat-i-([a-z0-9-]+)|Ui\.Icon\("([a-z0-9-]+)"|ActionItem\("[^"]*", "([a-z0-9-]+)"|new TabItem\("[^"]*", "[^"]*", "([a-z0-9-]+)"\)|=> new\(label, "([a-z0-9-]+)"|Icon = "([a-z0-9-]+)"|data-icon="([a-z0-9-]+)"|MatUi\.icon\('([a-z0-9-]+)'""")]
    private static partial Regex UsageRegex();

    [GeneratedRegex("""\[data-app="matbu"\]\s*\{\s*--mat-app-accent:\s*(#[0-9a-fA-F]{6})""")]
    private static partial Regex AccentRegex();

    [Fact]
    public void EveryIconThatIsUsedIsInTheSprite()
    {
        var root = RepositoryRoot();
        var sprite = File.ReadAllText(Path.Combine(root, "wwwroot", "matui", "matui-icons.svg"));
        var available = SymbolRegex().Matches(sprite).Select(match => match.Groups[1].Value).ToHashSet();
        Assert.NotEmpty(available);

        var missing = new List<string>();
        var files = Directory.EnumerateFiles(Path.Combine(root, "Pages"), "*.cs*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "Controls"), "*.cs"))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "Logic"), "*.cs"))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "wwwroot"), "*.js", SearchOption.AllDirectories).Where(file => !file.Contains($"{Path.DirectorySeparatorChar}matui{Path.DirectorySeparatorChar}")));
        foreach (var file in files)
        {
            foreach (Match match in UsageRegex().Matches(File.ReadAllText(file)))
            {
                var name = match.Groups.Values.Skip(1).First(group => group.Success).Value;
                if (!available.Contains(name)) missing.Add($"{Path.GetRelativePath(root, file)}: {name}");
            }
        }

        Assert.Empty(missing);
    }

    [Fact]
    public void TheAccentIsTheOneOfTheToolkit()
    {
        var css = File.ReadAllText(Path.Combine(RepositoryRoot(), "wwwroot", "matui", "matui.css"));
        var accent = AccentRegex().Match(css);
        Assert.True(accent.Success, "matui.css has no accent for data-app=\"matbu\".");
        Assert.Equal(MatBu.Controls.Ui.App.Accent, accent.Groups[1].Value, ignoreCase: true);
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MatBu.csproj"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("MatBu.csproj not found above the test output.");
    }
}
