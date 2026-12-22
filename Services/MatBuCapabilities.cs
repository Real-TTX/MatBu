using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services;

/// <summary>What a MatBu can do; a Secondary names it with every poll, so the Primary never queues something an older one does not understand.</summary>
public static class MatBuCapabilities
{
    public const string Repository = "repository/1";
    public const string ProxmoxReceiver = "proxmox-receiver/1";
    public const string VersionHeader = "X-MatBu-Version";
    public const string CapabilitiesHeader = "X-MatBu-Capabilities";
    public static string All { get; } = string.Join(' ', Repository, ProxmoxReceiver);

    public static bool Has(MatBuInstance instance, string capability) =>
        instance.Role == InstanceRole.Primary || instance.Capabilities.Split(' ').Contains(capability, StringComparer.Ordinal);

    public static void Require(MatBuInstance instance, string capability)
    {
        if (!Has(instance, capability))
            throw new RepositoryException($"Die Secondary „{instance.Name}“ ist zu alt für {(capability == ProxmoxReceiver ? "Sicherungen direkt von Proxmox" : "deduplizierende Backups")}. Bitte dort MatBu aktualisieren.");
    }
}
