using System.Globalization;
using System.Reflection;

namespace MatBu.Services;

/// <summary>
/// The build of MatBu (MatBu.csproj): <c>0.7.42-20261109</c> (release, branch main), <c>nightly-42-20261109</c> (development, branch dev)
/// or <c>local-20261109</c> (a local build). The channel and the build date come from the same build.
/// </summary>
public static class MatBuVersion
{
    private static readonly Assembly Assembly = typeof(MatBuVersion).Assembly;

    /// <summary>The version as it is shown and reported (<c>/api</c>), without the build metadata after <c>+</c>.</summary>
    public static string Current { get; } = ReadVersion();

    /// <summary><c>release</c>, <c>nightly</c> or <c>local</c>.</summary>
    public static string Channel { get; } = ReadMetadata("MatBuChannel") ?? "local";

    /// <summary>The day of the build (UTC), or null when the build did not record it.</summary>
    public static DateOnly? BuildDate { get; } =
        DateOnly.TryParseExact(ReadMetadata("MatBuBuildDate"), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string ReadVersion()
    {
        var informational = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var version = string.IsNullOrWhiteSpace(informational)
            ? Assembly.GetName().Version?.ToString(3) ?? "local"
            : informational;
        var plus = version.IndexOf('+');
        return plus >= 0 ? version[..plus] : version;
    }

    private static string? ReadMetadata(string key) =>
        Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(attribute => attribute.Key == key)?.Value;
}
