using MatBu.Models;
using MatBu.Services.Repository;

namespace MatBu.Services;

/// <summary>What a MatBu can do; a Secondary names it with every poll, so the Primary never queues something an older one does not understand.</summary>
public static class MatBuCapabilities
{
    public const string Repository = "repository/1";
    public const string ProxmoxReceiver = "proxmox-receiver/1";
    public const string TimeMachine = "time-machine/1";
    /// <summary>Its repositories keep the blocks of people apart. An older one would ignore the owner of a session and let everybody read everything.</summary>
    public const string RepositoryOwners = "repository-owners/1";
    /// <summary>It can write encrypted repositories, and keeps nothing about them readably on its own disk.</summary>
    public const string RepositoryEncryption = "repository-encryption/1";
    /// <summary>It keeps to the limit of its line itself when it sends (<see cref="SendLimit"/>).</summary>
    public const string EvenSending = "even-sending/1";
    public const string VersionHeader = "X-MatBu-Version";
    public const string CapabilitiesHeader = "X-MatBu-Capabilities";
    public static string All { get; } = string.Join(' ', Repository, ProxmoxReceiver, TimeMachine, RepositoryOwners, RepositoryEncryption, EvenSending);

    public static bool Has(MatBuInstance instance, string capability) =>
        instance.Role == InstanceRole.Primary || instance.Capabilities.Split(' ').Contains(capability, StringComparer.Ordinal);

    /// <summary>A Secondary that was set up here and has not called yet: nothing is known about it, so it is not too old for anything.</summary>
    public static bool IsAwaited(MatBuInstance instance) =>
        instance.Role == InstanceRole.Secondary && instance.LastSeenDate is null && instance.Capabilities.Length == 0;

    /// <summary>What to do so that this instance can do it; null if it can.</summary>
    public static string? FindObstacle(MatBuInstance instance, string capability) =>
        Has(instance, capability) ? null
        : IsAwaited(instance) ? $"Die Secondary „{instance.Name}“ hat sich noch nicht gemeldet. Bitte MatBu dort starten (Instanzen → Setup & Compose)."
        : $"Die Secondary „{instance.Name}“ ist zu alt für {capability switch { ProxmoxReceiver => "Sicherungen direkt von Proxmox", TimeMachine => "Time Machine", RepositoryOwners => "Sicherungen von Computern", RepositoryEncryption => "verschlüsselte Ziele", _ => "deduplizierende Backups" }}. Bitte dort MatBu aktualisieren.";

    public static void Require(MatBuInstance instance, string capability)
    {
        if (FindObstacle(instance, capability) is { } obstacle) throw new RepositoryException(obstacle);
    }
}
