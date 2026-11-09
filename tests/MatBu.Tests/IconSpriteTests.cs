using System.Text.RegularExpressions;

namespace MatBu.Tests;

/// <summary>Every icon a page, a control or a script names exists in the sprite (Pages/Shared/_Icons.cshtml); a missing one would render empty.</summary>
public sealed partial class IconSpriteTests
{
    [GeneratedRegex("""<symbol id="icon-([a-z0-9-]+)" """)]
    private static partial Regex SymbolRegex();

    [GeneratedRegex("""<icon name="([a-z0-9-]+)" ?/>|#icon-([a-z0-9-]+)|ActionItem\([^;]*?"([a-z0-9-]+)", ActionKind|new TabItem\("[^"]*", "[^"]*", "([a-z0-9-]+)"\)""")]
    private static partial Regex UsageRegex();

    [Fact]
    public void EveryIconThatIsUsedIsInTheSprite()
    {
        var root = RepositoryRoot();
        var sprite = File.ReadAllText(Path.Combine(root, "Pages", "Shared", "_Icons.cshtml"));
        var available = SymbolRegex().Matches(sprite).Select(match => match.Groups[1].Value).ToHashSet();
        Assert.NotEmpty(available);

        var missing = new List<string>();
        var files = Directory.EnumerateFiles(Path.Combine(root, "Pages"), "*.cs*", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "Controls"), "*.cs"))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "wwwroot"), "*.js"));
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

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MatBu.csproj"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("MatBu.csproj not found above the test output.");
    }
}
