namespace MatBu.Services.ProxmoxReceiver;

/// <summary>
/// Where a Proxmox host reaches this MatBu. As a rule at the address of MatBu itself, over HTTPS and through its reverse proxy; or directly at the port of the
/// receiver, whose own certificate Proxmox then recognizes by its fingerprint.
/// </summary>
public sealed record ProxmoxAddress(string Server, int Port, bool IsHttps)
{
    /// <summary>"https://host", "https://host:port" (through the proxy), "host" or "host:port" (directly); null when it is none of them.</summary>
    /// <param name="receiverPort">For a direct address without a port.</param>
    public static ProxmoxAddress? Parse(string? text, int receiverPort = ProxmoxReceiverOptions.DefaultPort)
    {
        text = (text ?? "").Trim();
        const string https = "https://";
        var isHttps = text.StartsWith(https, StringComparison.OrdinalIgnoreCase);
        // The storage of Proxmox knows a server and a port, but no path; and no password may hide in here.
        if (!Uri.TryCreate(isHttps ? text : https + text, UriKind.Absolute, out var uri) || uri.Host.Length == 0 || uri.PathAndQuery != "/" || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0) return null;
        // It stands in a command for a shell.
        var server = uri.HostNameType == UriHostNameType.IPv6 ? uri.Host.Trim('[', ']') : uri.IdnHost;
        if (!server.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '.' or '-' or ':')) return null;
        var hasPort = text[(isHttps ? https.Length : 0)..].TrimEnd('/') is var rest && rest.LastIndexOf(':') > rest.LastIndexOf(']') && rest.Contains(':');
        return uri.Port is < 1 or > 65535 ? null : new ProxmoxAddress(server, hasPort || isHttps ? uri.Port : receiverPort, isHttps);
    }

    /// <summary>The address of the settings; without one the public address of MatBu, then the one the page was opened at, if they are HTTPS; else the port of the receiver.</summary>
    public static ProxmoxAddress Resolve(string? setting, string? publicUrl, bool isHttpsRequest, HostString host, int receiverPort) =>
        Parse(setting, receiverPort)
        ?? (Parse(publicUrl) is { IsHttps: true } known ? known : null)
        ?? (isHttpsRequest ? Parse("https://" + host.Value) : null)
        ?? new ProxmoxAddress(host.Host.Trim('[', ']'), receiverPort, IsHttps: false);
}
