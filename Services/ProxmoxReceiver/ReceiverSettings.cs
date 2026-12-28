using System.Security.Cryptography;
using System.Text;
using MatBu.Services.Repository;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>One Proxmox cluster that may send its backups here: its name ("datastore"), its token and the repository behind it. Travels to a Secondary.</summary>
public sealed record ReceiverAccess
{
    public string Name { get; init; } = "";
    public string TokenId { get; init; } = "";
    public string SecretHash { get; init; } = "";
    public RepositoryTarget Target { get; init; } = new();

    /// <summary>The secret is random and as long as a key, so no slow hash is needed: guessing it is hopeless either way, and Proxmox asks every ten seconds.</summary>
    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    public bool Accepts(string tokenId, string secret) =>
        TokenId.Equals(tokenId, StringComparison.Ordinal) &
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(SecretHash), Encoding.ASCII.GetBytes(Hash(secret)));
}

/// <summary>Everything a receiver has to know; without an access it does not listen at all.</summary>
public sealed record ReceiverSettings
{
    public IReadOnlyList<ReceiverAccess> Accesses { get; init; } = [];

    /// <summary>As a Secondary may keep them on its disk: whoever takes the computer with the repository must not find the key beside it.</summary>
    public ReceiverSettings WithoutKeys() => this with { Accesses = [.. Accesses.Select(item => item with { Target = item.Target with { Key = null } })] };

    /// <summary>Changes whenever something in the settings does.</summary>
    public string Fingerprint() => Convert.ToHexStringLower(SHA256.HashData(RepositoryJson.ToBytes(this)));
}

/// <summary>What a person has to enter in Proxmox, or why it does not work.</summary>
public sealed record ReceiverState
{
    public bool IsRunning { get; init; }
    public int Port { get; init; }
    public string Fingerprint { get; init; } = "";
    public string Error { get; init; } = "";
}

/// <summary>A backup that Proxmox has made or tried; from a Secondary it travels to the Primary, which keeps the list of runs.</summary>
public sealed record ReceiverReport
{
    /// <summary>Stays the same when the report is sent again.</summary>
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Datastore { get; init; } = "";
    /// <summary>"vm/100" or "ct/101".</summary>
    public string Guest { get; init; } = "";
    public string RepositoryId { get; init; } = "";
    public SnapshotInfo? Snapshot { get; init; }
    public string Error { get; init; } = "";
    public DateTimeOffset Date { get; init; }
}
