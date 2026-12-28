using System.Text.Json;
using System.Text.Json.Serialization;

namespace MatBu.Services.Repository;

public enum ChunkEncoding : byte { Raw = 0, Zstd = 1 }

/// <summary>Data (content of files and disks) and metadata (manifests, lists of blocks) lie in packs of their own: a manifest is read without touching the data.</summary>
public enum ChunkKind : byte { Data = 1, Metadata = 2 }

/// <summary>A block as it is stored and transferred: <see cref="Data"/> is the encoded form, <see cref="RawLength"/> the length of the plain content.</summary>
public sealed record StoredChunk(ChunkId Id, ChunkKind Kind, ChunkEncoding Encoding, int RawLength, ReadOnlyMemory<byte> Data);

/// <summary>A block a version refers to.</summary>
public readonly record struct ChunkRef(ChunkId Id, int Length);

/// <summary>An error of the repository whose message is meant for the user (German).</summary>
public class RepositoryException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>The repository belongs to another MatBu, or a second one has taken it over: nothing may be written until someone decides.</summary>
public sealed class RepositoryOwnershipException(string message) : RepositoryException(message);

/// <summary>MatBu knows a repository at this place, but it is not there: usually a share that is not mounted. Never answered with a new, empty repository.</summary>
public sealed class RepositoryNotFoundException(string message) : RepositoryException(message);

/// <summary>
/// The repository is encrypted and its key is missing or another one, or it is not encrypted although it should be. Nothing was read from it or changed in it.
/// </summary>
public sealed class RepositoryKeyException(string message, string keyId = "") : RepositoryException(message)
{
    /// <summary>The <see cref="RepositoryKey.Id"/> of the key that fits; empty when the repository is not encrypted.</summary>
    public string KeyId { get; } = keyId;
}

/// <summary>Blocks a version needs are missing or damaged.</summary>
public sealed class RepositoryDamagedException(string message, IReadOnlyList<ChunkId>? chunks = null) : RepositoryException(message)
{
    public IReadOnlyList<ChunkId> Chunks { get; } = chunks ?? [];
}

/// <summary>The target has no room left (MatBu keeps a reserve).</summary>
public sealed class RepositoryFullException(string message) : RepositoryException(message);

/// <summary>The owner of the session has used up the space an administrator gave them. Nothing old is deleted for it.</summary>
public sealed class RepositoryLimitException(string message) : RepositoryException(message);

/// <summary>The session is over (timeout, a failed write, a restart of the other side); the run has to open a new one.</summary>
public sealed class RepositorySessionLostException(string message, Exception? inner = null) : RepositoryException(message, inner);

/// <summary>"repository.json": written once, when the repository is created.</summary>
public sealed record RepositoryDescription
{
    public const string FormatName = "matbu-repository";
    public const int CurrentVersion = 1;
    /// <summary>Of a repository with <see cref="Encryption"/>; everybody who does not know it has to refuse.</summary>
    public const int EncryptedVersion = 2;

    public string Format { get; init; } = FormatName;
    public int FormatVersion { get; init; } = CurrentVersion;
    public int MinReaderVersion { get; init; } = CurrentVersion;
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }
    public string Chunker { get; init; } = FastCdc.Name;
    /// <summary>Null: the files of the repository are readable for everybody.</summary>
    public RepositoryEncryption? Encryption { get; init; }
}

/// <summary>How the files of a repository are encrypted, and with which key (<see cref="RepositoryKey.Id"/>).</summary>
public sealed record RepositoryEncryption
{
    public const string AesGcm = "aes-256-gcm-64k-v1";

    public string Method { get; init; } = AesGcm;
    public string KeyId { get; init; } = "";
}

/// <summary>
/// A file in "owner/": every start of the store writes one with the next number. The highest number may write; whoever sees a higher one than its
/// own stops. This also finds a cloned MatBu, whose data folder (and instance id) is an exact copy.
/// </summary>
public sealed record RepositoryOwner
{
    public long Epoch { get; init; }
    public string InstanceId { get; init; } = "";
    public string InstanceName { get; init; } = "";
    public string StartId { get; init; } = "";
    public DateTimeOffset OpenedUtc { get; init; }
}

/// <summary>What a version was made from; shown to people and used when a repository is read in by another MatBu. Never contains credentials.</summary>
public sealed record SnapshotSourceInfo
{
    public string Kind { get; init; } = "";
    public string Name { get; init; } = "";
    public string Location { get; init; } = "";
    public IReadOnlyList<string> Selection { get; init; } = [];
}

public sealed record SnapshotTaskInfo
{
    public string Name { get; init; } = "";
    public string Schedule { get; init; } = "";
    public int RetentionDays { get; init; }
    public int KeepAtLeast { get; init; }
}

public sealed record SnapshotStats
{
    public long Files { get; init; }
    public long Folders { get; init; }
    /// <summary>The size of the complete version.</summary>
    public long Bytes { get; init; }
    /// <summary>What was read from the source in this run.</summary>
    public long ReadBytes { get; init; }
    /// <summary>Plain bytes of the blocks the repository did not have yet.</summary>
    public long NewBytes { get; init; }
    /// <summary>The same blocks as they are stored (compressed).</summary>
    public long StoredBytes { get; init; }
    public long Warnings { get; init; }
}

/// <summary>One block of the manifest; <see cref="Folder"/> and <see cref="Name"/> are those of its first entry, so a folder is found without reading all of them.</summary>
public sealed record ManifestRef
{
    [JsonPropertyName("dir")] public string Folder { get; init; } = "";
    [JsonPropertyName("name")] public string Name { get; init; } = "";
    [JsonPropertyName("hash")] public ChunkId Id { get; init; }
    [JsonPropertyName("raw")] public int Length { get; init; }
}

/// <summary>A disk, a container archive or a small file of a Proxmox backup, under the name the Proxmox client gave it.</summary>
public sealed record ProxmoxArchive
{
    /// <summary>"drive-scsi0.img.fidx", "root.pxar.didx", "qemu-server.conf.blob" …</summary>
    public string Name { get; init; } = "";
    /// <summary>"fixed", "dynamic" or "blob".</summary>
    public string Form { get; init; } = "";
    public long Size { get; init; }
    public long ChunkSize { get; init; }
    public string Uuid { get; init; } = "";
    public long Created { get; init; }
    /// <summary>The checksum of the index as the Proxmox client computes it (hex).</summary>
    public string Checksum { get; init; } = "";
    /// <summary>Lists of blocks (<see cref="ChunkList"/>), in order.</summary>
    public IReadOnlyList<ChunkId> Lists { get; init; } = [];
    /// <summary>The pieces of a "blob", in order: the delivered bytes including their header.</summary>
    public IReadOnlyList<ChunkId> Parts { get; init; } = [];
}

public sealed record ProxmoxSnapshotInfo
{
    /// <summary>"vm", "ct" or "host".</summary>
    public string Type { get; init; } = "";
    public string Id { get; init; } = "";
    /// <summary>The name of the receiver the backup came in through.</summary>
    public string Datastore { get; init; } = "";
    /// <summary>Unix seconds, chosen by the Proxmox host.</summary>
    public long BackupTime { get; init; }
    /// <summary>The access token that wrote the group; another one is refused (two clusters may both have a VM 100).</summary>
    public string TokenId { get; init; } = "";
    public IReadOnlyList<ProxmoxArchive> Archives { get; init; } = [];
}

/// <summary>A version: the only file that makes blocks belong to something. It is written last, after everything it names has been read back.</summary>
public sealed record SnapshotDocument
{
    public const string FilesKind = "files";
    public const string ProxmoxKind = "proxmox";

    public int FormatVersion { get; init; } = RepositoryDescription.CurrentVersion;
    public string Id { get; init; } = "";
    public string RepositoryId { get; init; } = "";
    public string Kind { get; init; } = FilesKind;
    /// <summary>Versions of one group replace each other: "task/&lt;token&gt;" or "pve/&lt;datastore&gt;/vm/100". Retention counts per group, never per run.</summary>
    public string Group { get; init; } = "";
    public string RunId { get; init; } = "";
    public long RunNumber { get; init; }
    /// <summary>Desktop client: whose version this is. Empty for everything MatBu backs up itself.</summary>
    public string Owner { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; }
    public string Parent { get; init; } = "";
    public bool Imported { get; init; }
    public string MatBuVersion { get; init; } = "";
    public string Instance { get; init; } = "";
    public SnapshotSourceInfo Source { get; init; } = new();
    public SnapshotTaskInfo Task { get; init; } = new();
    public SnapshotStats Stats { get; init; } = new();
    /// <summary>
    /// Folders whose content is not in this version because it could not be read, and whose entry in the manifest does not say so: it was written before that turned out.
    /// </summary>
    public IReadOnlyList<string>? UnreadFolders { get; init; }
    public IReadOnlyList<ManifestRef> Manifest { get; init; } = [];
    public ProxmoxSnapshotInfo? Proxmox { get; init; }
}

public enum SnapshotState { Ok = 0, Damaged = 1 }

/// <summary>A version as lists show it: everything except the (long) list of its blocks.</summary>
public sealed record SnapshotInfo
{
    public string Id { get; init; } = "";
    public string Kind { get; init; } = SnapshotDocument.FilesKind;
    public string Group { get; init; } = "";
    public string RunId { get; init; } = "";
    public long RunNumber { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public string Name { get; init; } = "";
    public SnapshotStats Stats { get; init; } = new();
    public SnapshotState State { get; init; }
    /// <summary>Its table of contents cannot be read and never was read here, so nobody knows which blocks it needs. No space is freed as long as it is there.</summary>
    public bool IsUnreadable { get; init; }
    public bool Protected { get; init; }
    public string Notes { get; init; } = "";
    /// <summary>Whose version this is (desktop client), else empty.</summary>
    public string Owner { get; init; } = "";
    public string TokenId { get; init; } = "";
    public long BackupTime { get; init; }

    internal static SnapshotInfo Of(SnapshotDocument snapshot) => new()
    {
        Id = snapshot.Id,
        Kind = snapshot.Kind,
        Group = snapshot.Group,
        RunId = snapshot.RunId,
        RunNumber = snapshot.RunNumber,
        CreatedUtc = snapshot.CreatedUtc,
        Name = snapshot.Proxmox is { } guest ? $"{guest.Type}/{guest.Id}" : snapshot.Task.Name,
        Stats = snapshot.Stats,
        Owner = snapshot.Owner,
        TokenId = snapshot.Proxmox?.TokenId ?? "",
        BackupTime = snapshot.Proxmox?.BackupTime ?? 0
    };
}

/// <summary>How many versions of a group stay.</summary>
public sealed record RetentionRule(int Days, int KeepAtLeast)
{
    /// <summary>Null means: no version of the group may be deleted at the moment (<see cref="Hold"/>).</summary>
    public bool Hold { get; init; }
}

public sealed record RepositoryStatus
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string OwnerName { get; init; } = "";
    public long PackCount { get; init; }
    public long ChunkCount { get; init; }
    /// <summary>What the packs occupy at the target.</summary>
    public long StoredBytes { get; init; }
    /// <summary>The sum of the sizes of all versions, as if each had been copied completely.</summary>
    public long VersionBytes { get; init; }
    public long SnapshotCount { get; init; }
    public long DamagedPacks { get; init; }
    public long DamagedSnapshots { get; init; }
    public long UncheckedPacks { get; init; }
    public long? FreeBytes { get; init; }
    public long? TotalBytes { get; init; }
    public DateTimeOffset? LastCleanupUtc { get; init; }
    public DateTimeOffset? LastCheckUtc { get; init; }
    public DateTimeOffset? LastReconcileUtc { get; init; }
    public int OpenSessions { get; init; }
    /// <summary>What the blocks of each owner occupy (desktop client), each as if they were the only one.</summary>
    public IReadOnlyDictionary<string, long> OwnerBytes { get; init; } = new Dictionary<string, long>();
}

public sealed record MaintenanceRequest
{
    /// <summary>The rule per group; a group without a rule is left alone.</summary>
    public IReadOnlyDictionary<string, RetentionRule> Retention { get; init; } = new Dictionary<string, RetentionRule>();
    public bool Cleanup { get; init; }
    /// <summary>Frees unreferenced packs without waiting 14 days (only when no run is open): the way out of a full target.</summary>
    public bool FreeNow { get; init; }
    /// <summary>Reads packs again and compares them; 0 = no check, 1 = everything, n = a n-th part.</summary>
    public int CheckPart { get; init; }
}

public sealed record MaintenanceResult
{
    public int DeletedVersions { get; init; }
    public IReadOnlyList<string> DeletedVersionIds { get; init; } = [];
    public int RemovedPacks { get; init; }
    public int RewrittenPacks { get; init; }
    public long FreedBytes { get; init; }
    public int CheckedPacks { get; init; }
    public int DamagedPacks { get; init; }
    public IReadOnlyList<string> DamagedVersions { get; init; } = [];
    public IReadOnlyList<string> Messages { get; init; } = [];
}

/// <summary>One set of JSON options for everything the repository writes or sends: camelCase, enums as text, unknown fields ignored.</summary>
public static class RepositoryJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new ChunkIdConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    public static byte[] ToBytes<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Options);

    public static T FromBytes<T>(ReadOnlySpan<byte> json) =>
        JsonSerializer.Deserialize<T>(json, Options) ?? throw new InvalidDataException("Leere Antwort des Repositorys.");

    private sealed class ChunkIdConverter : JsonConverter<ChunkId>
    {
        public override ChunkId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            ChunkId.TryParse(reader.GetString(), out var id) ? id : throw new JsonException("Ungültige Blockkennung.");

        public override void Write(Utf8JsonWriter writer, ChunkId value, JsonSerializerOptions options) => writer.WriteStringValue(value.ToString());
    }
}
