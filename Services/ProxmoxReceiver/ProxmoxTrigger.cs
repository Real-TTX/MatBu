using System.Text.Json;
using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>Asks a Proxmox host to back up guests to the MatBu that runs a receiver.</summary>
public sealed record ProxmoxTriggerRequest
{
    public string Location { get; init; } = "";
    public string? TokenId { get; init; }
    public string? TokenSecret { get; init; }
    /// <summary>"qemu/100", "lxc/101"; empty = every guest of the node.</summary>
    public IReadOnlyList<string> SelectedGuests { get; init; } = [];
    /// <summary>"vm/100": what an earlier attempt of the same run has saved already.</summary>
    public IReadOnlyList<string> SkippedGuests { get; init; } = [];
    /// <summary>The accesses of the target; the storage in Proxmox that belongs to one of them is used.</summary>
    public IReadOnlyList<ProxmoxDatastore> Datastores { get; init; } = [];
}

public sealed record ProxmoxTriggeredGuest
{
    /// <summary>"vm/100" or "ct/101", as the receiver names it.</summary>
    public string Guest { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>Empty: Proxmox reports success.</summary>
    public string Error { get; init; } = "";
}

public sealed record ProxmoxTriggerResult
{
    public string Datastore { get; init; } = "";
    /// <summary>The name of the storage in Proxmox.</summary>
    public string Storage { get; init; } = "";
    public IReadOnlyList<ProxmoxTriggeredGuest> Guests { get; init; } = [];
}
