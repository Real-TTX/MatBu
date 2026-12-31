namespace MatBu.Services;

/// <summary>An address of a server with its options, kept as one text ("https://pve.lan:8006/?node=pve"): older versions of MatBu and the API read it that way.</summary>
public static class AddressText
{
    /// <summary>"pve.lan" and "pve.lan:8006" are enough; what cannot be an address stays as it was entered, so that the check can say so.</summary>
    public static string Compose(string? address, int defaultPort, params (string Name, string? Value)[] options)
    {
        var text = (address ?? "").Trim();
        if (text.Length == 0) return "";
        var hasScheme = text.Contains("://", StringComparison.Ordinal);
        if (!Uri.TryCreate(hasScheme ? text : "https://" + text, UriKind.Absolute, out var uri) || uri.Host.Length == 0) return text;
        var server = hasScheme || !uri.IsDefaultPort || text.TrimEnd('/').EndsWith(":443", StringComparison.Ordinal) ? uri.GetLeftPart(UriPartial.Authority) : $"https://{(uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost)}:{defaultPort}";
        var query = string.Join('&', options.Where(item => !string.IsNullOrWhiteSpace(item.Value)).Select(item => $"{item.Name}={Uri.EscapeDataString(item.Value!.Trim()).Replace("%2F", "/")}"));
        return $"{server.TrimEnd('/')}/{(query.Length > 0 ? "?" + query : "")}";
    }
}
