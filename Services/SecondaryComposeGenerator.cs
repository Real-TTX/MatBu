using System.Security.Cryptography;
using System.Text.Json;
using MatBu.Services.ProxmoxReceiver;

namespace MatBu.Services;

public static class SecondaryComposeGenerator
{
    public static string GenerateToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .Replace("+", "-", StringComparison.Ordinal)
        .Replace("/", "_", StringComparison.Ordinal)
        .TrimEnd('=');

    /// <summary>
    /// The compose of a remote Secondary with its values filled in (no placeholders, nothing to edit). The Secondary runs the same channel
    /// as its Primary (<c>:nightly</c> for a nightly Primary, else <c>:latest</c>), so both speak the same protocol. The volume keeps its
    /// first name: renaming it would leave the data of an existing Secondary behind when its compose is downloaded again.
    /// <paramref name="receivesProxmox"/>: a Proxmox VE backs up to a repository of this Secondary, so the port of the receiver is opened (only then: it may
    /// be taken by a Proxmox Backup Server on the same host).
    /// </summary>
    public static string Generate(string primaryEndpoint, string instanceToken, string channel = "release", bool receivesProxmox = false)
    {
        var endpoint = primaryEndpoint.Trim().TrimEnd('/');
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) ||
            !IsHttpScheme(uri.Scheme))
            throw new ArgumentException("Die Primary-Adresse muss eine absolute HTTP- oder HTTPS-URL sein.", nameof(primaryEndpoint));
        if (string.IsNullOrWhiteSpace(instanceToken))
            throw new ArgumentException("Das Instance-Token fehlt.", nameof(instanceToken));

        var yamlEndpoint = JsonSerializer.Serialize(endpoint);
        var yamlToken = JsonSerializer.Serialize(instanceToken);
        var tag = string.Equals(channel, "nightly", StringComparison.OrdinalIgnoreCase) ? "nightly" : "latest";
        var ports = receivesProxmox ? $"    ports:\n      # Hierher sichert Proxmox.\n      - \"{ProxmoxReceiverOptions.DefaultPort}:{ProxmoxReceiverOptions.DefaultPort}\"\n" : "";
        return $$"""
            name: matbu-remote-secondary

            services:
              secondary:
                image: ghcr.io/real-ttx/matbu:{{tag}}
                pull_policy: always
                restart: unless-stopped
                network_mode: bridge
                extra_hosts:
                  - "host.docker.internal:host-gateway"
            {{ports}}    environment:
                  MATBU_INSTANCE_ROLE: Secondary
                  MATBU_PRIMARY_ENDPOINT: {{yamlEndpoint}}
                  MATBU_INSTANCE_TOKEN: {{yamlToken}}
                volumes:
                  - matbu-remote-data:/data
                  - /var/run/docker.sock:/var/run/docker.sock:ro

            volumes:
              matbu-remote-data:
            """;
    }

    private static bool IsHttpScheme(string scheme) =>
        scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
        scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
}
