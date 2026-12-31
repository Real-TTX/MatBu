namespace MatBu.Models;

using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

/// <summary><see cref="MatBuSlave"/> never had a function; it stays only because old databases may hold such an object. <see cref="Mac"/> backs up with Time Machine.</summary>
public enum ObjectKind { Smb, LocalFolder, MatBuSlave, DockerVolume, Proxmox, ProxmoxBackupServer, DesktopClient, Mac }
public enum ObjectDirection { Source, Target, Both }
public enum ObjectStatus { Healthy, Warning, Offline }
public enum UserRole { Admin, User, Operator }
public enum InstanceRole { Primary, Secondary }
public enum InstanceStatus { Unknown, Online, Offline }
public enum SecondaryCommandKind
{
    ObjectTest,
    ExportSource,
    ImportTarget,
    ImportStreamingTarget,
    StreamSourceToTarget,
    ExportArchive,
    ApplyRestore,
    PrepareIncrementalSource,
    ApplyIncrementalTarget,
    ExportIncrementalSnapshot,
    ApplyRetention,
    BrowseSource,
    CreateProxmoxNativeBackup,
    CreateRepositorySnapshot,
    RestoreRepositorySnapshot,
    ConfigureProxmoxReceiver,
    TriggerProxmoxBackup,
    ConfigureTimeMachine
}
public enum BackupMethod { Full, ForwardIncremental, Differential, ReverseIncremental, ProxmoxNative, Deduplicated, TimeMachine }
public enum BackupCompression { None, Fast, Balanced, Maximum }
public enum BackupConsistencyMode { None, DockerPause, DockerExec }

public abstract class AuditedEntity
{
    public long Id { get; set; }
    public DateTimeOffset CreateDate { get; set; }
    public long CreateUserId { get; set; }
    public DateTimeOffset UpdateDate { get; set; }
    public long UpdateUserId { get; set; }
}

public sealed class BackupObject : AuditedEntity
{
    public string Name { get; set; } = "";
    public ObjectKind Kind { get; set; }
    public ObjectDirection Direction { get; set; }
    public string Location { get; set; } = "";
    public ObjectStatus Status { get; set; }
    public string Detail { get; set; } = "";
    public DateTimeOffset? LastTestDate { get; set; }
    public string LastTestMessage { get; set; } = "";
    public long InstanceId { get; set; } = 1;
    /// <summary>The person whose computer this is (<see cref="ObjectKind.DesktopClient"/>), else 0.</summary>
    public long OwnerUserId { get; set; }
    [NotMapped] public string? SmbUsername { get; set; }
    [NotMapped] public string? SmbPassword { get; set; }
    /// <summary>For the pages and the API only (BackupObjectLogic fills it in); everything else asks for the <see cref="TargetKey"/>.</summary>
    [NotMapped] public bool IsEncrypted { get; set; }
}

public sealed class MatBuInstance : AuditedEntity
{
    public string Name { get; set; } = "";
    public InstanceRole Role { get; set; }
    public string Endpoint { get; set; } = "";
    public string ProtectedToken { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public InstanceStatus Status { get; set; } = InstanceStatus.Unknown;
    public DateTimeOffset? LastSeenDate { get; set; }
    public string LastMessage { get; set; } = "";
    /// <summary>What a Secondary said about itself at its last poll; empty for one that is older than this information.</summary>
    public string Version { get; set; } = "";
    public string Capabilities { get; set; } = "";
    /// <summary>The port of its Time Machine server. A NAS needs 445 for itself.</summary>
    public int TimeMachinePort { get; set; } = 445;
    /// <summary>How much of its line the backups may use in each direction (Mbit/s); null = no limit. When that holds is in <c>LineLimitRules</c>.</summary>
    public int? LimitFromSiteMbit { get; set; }
    public int? LimitToSiteMbit { get; set; }
    /// <summary>The limit holds only between these times of day (HH:mm, also over midnight); both empty = all day.</summary>
    public string LimitFrom { get; set; } = "";
    public string LimitUntil { get; set; } = "";
    public bool LimitOnWeekends { get; set; } = true;
}

public sealed class SmbCredential : AuditedEntity
{
    public long ObjectId { get; set; }
    public string Username { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
}

/// <summary>
/// The key of an encrypted target. It belongs to the place, not to the object: another object for the same folder uses it as well (RepositoryRules.FindKey). Until
/// <see cref="ConfirmedDate"/> nothing is written there: whoever loses the server without having kept the recovery key loses the backups as well. A confirmed one never
/// leaves the database (PersistentStore.KeepConfirmedKeys).
/// </summary>
public sealed class TargetKey : AuditedEntity
{
    /// <summary>0 = no target uses it any more; it is kept for the day its repository is met again.</summary>
    public long ObjectId { get; set; }
    /// <summary>Which key it is, as "repository.json" names it.</summary>
    public string KeyId { get; set; } = "";
    /// <summary>The recovery key, protected like the password of a target. Empty: an encrypted repository was found there, and its key is still missing.</summary>
    public string ProtectedKey { get; set; } = "";
    /// <summary>When somebody said that the recovery key is kept safely.</summary>
    public DateTimeOffset? ConfirmedDate { get; set; }
    /// <summary>The key of the repository MatBu has met there, so one lies there; empty as long as it has met none.</summary>
    public string FoundKeyId { get; set; } = "";
    [NotMapped] public bool HasKey => ProtectedKey.Length > 0;
    /// <summary>The repository there needs another key than this one, and a person has to enter it.</summary>
    [NotMapped] public bool IsKeyMissing => !HasKey || FoundKeyId.Length > 0 && FoundKeyId != KeyId;
}

public sealed class TransferJob : AuditedEntity
{
    public long TaskId { get; set; }
    public string TaskToken { get; set; } = "";
    public string TaskName { get; set; } = "";
    public string LabelSnapshotJson { get; set; } = "[]";
    /// <summary>The person whose computer was backed up, else 0. Only this person opens the files.</summary>
    public long OwnerUserId { get; set; }
    public string TransferId { get; set; } = "";
    public int Attempt { get; set; } = 1;
    public string State { get; set; } = "Running";
    public string Phase { get; set; } = "";
    public long BytesRead { get; set; }
    public long BytesTransferred { get; set; }
    public long BytesWritten { get; set; }
    public long TotalBytes { get; set; }
    public long ReadSpeedBytesPerSecond { get; set; }
    public long SpeedBytesPerSecond { get; set; }
    public long WriteSpeedBytesPerSecond { get; set; }
    public BackupMethod Method { get; set; } = BackupMethod.Full;
    public BackupCompression Compression { get; set; } = BackupCompression.None;
    public BackupConsistencyMode ConsistencyMode { get; set; }
    public string ConsistencyContainerNames { get; set; } = "";
    public int ConsistencyTimeoutSeconds { get; set; } = 60;
    public long EstimatedStoredBytes { get; set; }
    public long EstimatedSourceBytes { get; set; }
    public string SourceSelectionJson { get; set; } = "[]";
    public long SnapshotId { get; set; }
    public long SourceBytes { get; set; }
    public long StoredBytes { get; set; }
    public long ReusedBytes { get; set; }
    public string CheckpointPath { get; set; } = "";
    public long SourceObjectId { get; set; }
    public string SourceObjectName { get; set; } = "";
    public string SourceObjectKind { get; set; } = "";
    public string SourceLocation { get; set; } = "";
    public long SourceInstanceId { get; set; }
    public string SourceInstanceName { get; set; } = "";
    public long TargetObjectId { get; set; }
    public string TargetObjectName { get; set; } = "";
    public string TargetObjectKind { get; set; } = "";
    public string TargetLocation { get; set; } = "";
    public long TargetInstanceId { get; set; }
    public string TargetInstanceName { get; set; } = "";
    public string ResolvedDestination { get; set; } = "";
    public string ArchiveSha256 { get; set; } = "";
    public bool RetentionExpired { get; set; }
    /// <summary>Files or folders the run could not save as they are; the protocol of the run names them.</summary>
    public long WarningCount { get; set; }
    public string Error { get; set; } = "";
    public bool CancelRequested { get; set; }
}

public sealed class JobStep : AuditedEntity
{
    public long TransferJobId { get; set; }
    public int Sequence { get; set; }
    public string Stage { get; set; } = "";
    public string State { get; set; } = "Info";
    public string Message { get; set; } = "";
    public string InstanceName { get; set; } = "";
    public string Location { get; set; } = "";
    public long BytesTransferred { get; set; }
    public long TotalBytes { get; set; }
}

public sealed class SecondaryCommand : AuditedEntity
{
    public long InstanceId { get; set; }
    public SecondaryCommandKind Kind { get; set; }
    public string TransferId { get; set; } = "";
    public string PayloadJson { get; set; } = "";
    public string State { get; set; } = "Queued";
    public long BytesTransferred { get; set; }
    public long TotalBytes { get; set; }
    public long SpeedBytesPerSecond { get; set; }
    public string ResultJson { get; set; } = "";
    public string Error { get; set; } = "";
    public bool CancelRequested { get; set; }
}

public sealed class BackupTask : AuditedEntity
{
    public string Token { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>The person whose computer this job backs up, else 0.</summary>
    public long OwnerUserId { get; set; }
    /// <summary>The source has the schedule and sends by itself (Proxmox, a Mac, a computer); MatBu never starts such a job.</summary>
    public bool StartsAtSource { get; set; }
    /// <summary><see cref="StartsAtSource"/>: after so many days without a backup MatBu raises an alarm; 0 = never.</summary>
    public int WarnAfterDays { get; set; } = 2;
    /// <summary><see cref="StartsAtSource"/>: the last backup, or since when MatBu has been waiting for the first one.</summary>
    public DateTimeOffset? QuietSinceDate { get; set; }
    /// <summary><see cref="StartsAtSource"/>: when the alarm was raised; null once something has arrived again.</summary>
    public DateTimeOffset? OverdueDate { get; set; }
    /// <summary>Time Machine: the space the Mac gets to see. macOS deletes its oldest states itself, so such a job has no retention.</summary>
    public long LimitBytes { get; set; }
    public long SourceId { get; set; }
    public long TargetId { get; set; }
    public BackupMethod Method { get; set; } = BackupMethod.Full;
    public BackupCompression Compression { get; set; } = BackupCompression.Fast;
    public BackupConsistencyMode ConsistencyMode { get; set; }
    public string ConsistencyContainerNames { get; set; } = "";
    public string PreBackupCommand { get; set; } = "";
    public string PostBackupCommand { get; set; } = "";
    public int ConsistencyTimeoutSeconds { get; set; } = 60;
    public string SourceSelectionJson { get; set; } = "[]";
    public int ChunkSizeMiB { get; set; } = 8;
    public string Schedule { get; set; } = "Täglich · 02:00";
    public string Retention { get; set; } = "30 Tage";
    /// <summary>Deduplicated: so many versions stay, however old they are.</summary>
    public int KeepAtLeast { get; set; } = 1;
    /// <summary>Deduplicated: a source lost a large part of its files, so nothing is deleted until somebody has looked.</summary>
    public bool RetentionHold { get; set; }
    /// <summary>Deduplicated: every version also goes to the repository of this object (0 = no second copy).</summary>
    public long CopyTargetId { get; set; }
    /// <summary>How long the second copy keeps versions; empty = like <see cref="Retention"/>.</summary>
    public string CopyRetention { get; set; } = "";
    public int MaxRetryAttempts { get; set; } = 5;
    public int RetryDelayMinutes { get; set; } = 2;
    public bool Enabled { get; set; } = true;
    public DateTimeOffset? LastRun { get; set; }
    public DateTimeOffset? NextRunDate { get; set; }
    public DateTimeOffset? NextRetryDate { get; set; }
    public string State { get; set; } = "Bereit";
    [NotMapped] public List<long> LabelIds { get; set; } = [];
    /// <summary>The token or password of the source, only in the answer to the request that made it; it is not kept.</summary>
    [NotMapped, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? NewSecret { get; set; }
    /// <summary><see cref="LimitBytes"/> as the Mac counts it: 1000 GB are 1 TB.</summary>
    [NotMapped, JsonIgnore] public long LimitGigabytes { get => LimitBytes / 1_000_000_000; set => LimitBytes = Math.Clamp(value, 0, long.MaxValue / 1_000_000_000) * 1_000_000_000; }
}

public sealed class JobLabel : AuditedEntity
{
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#0b7f8a";
}

public sealed class BackupTaskLabel : AuditedEntity
{
    public long BackupTaskId { get; set; }
    public long JobLabelId { get; set; }
}

public sealed class BackupSnapshot : AuditedEntity
{
    public long TaskId { get; set; }
    public long TransferJobId { get; set; }
    public string Token { get; set; } = Guid.NewGuid().ToString("N");
    public BackupMethod Method { get; set; } = BackupMethod.Full;
    public string State { get; set; } = "Creating";
    public string RootPath { get; set; } = "";
    public string ManifestPath { get; set; } = "";
    public long FileCount { get; set; }
    public long TotalBytes { get; set; }
    public long StoredBytes { get; set; }
    public long ReusedBytes { get; set; }
}

public sealed class BackupFile : AuditedEntity
{
    public long SnapshotId { get; set; }
    public string RelativePath { get; set; } = "";
    public long Length { get; set; }
    public DateTimeOffset LastWriteDate { get; set; }
    public string ContentHash { get; set; } = "";
}

public sealed class BackupFileChunk : AuditedEntity
{
    public long BackupFileId { get; set; }
    public int Sequence { get; set; }
    public long Offset { get; set; }
    public long Length { get; set; }
    public string Hash { get; set; } = "";
}

public sealed class BackupChunk : AuditedEntity
{
    public string Hash { get; set; } = "";
    public long Length { get; set; }
    public string RelativePath { get; set; } = "";
    public long RefCount { get; set; }
}

public sealed class TransferChunk : AuditedEntity
{
    public string TransferId { get; set; } = "";
    public int Sequence { get; set; }
    public long Offset { get; set; }
    public long Length { get; set; }
    public string Hash { get; set; } = "";
    public string State { get; set; } = "Pending";
}

public sealed class NotificationDelivery : AuditedEntity
{
    public long TransferJobId { get; set; }
    public string Event { get; set; } = "";
    public string Channel { get; set; } = "";
    public string State { get; set; } = "Pending";
    public int Attempt { get; set; }
    public DateTimeOffset? NextAttemptDate { get; set; }
    public DateTimeOffset? SentDate { get; set; }
    public string Error { get; set; } = "";
}

public sealed class AppUser : AuditedEntity
{
    public string UserName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public UserRole Role { get; set; }
    /// <summary>The claim <c>sub</c> of MatIdentity once the user signed in through it; null for a purely local user.</summary>
    public string? ExternalSubject { get; set; }
}

public sealed class UserSession : AuditedEntity
{
    public string Token { get; set; } = "";
    public long UserId { get; set; }
    public DateTimeOffset ExpiresDate { get; set; }
    /// <summary>The ID token of a sign-in through MatIdentity (the id_token_hint of the sign-out there); null for a local sign-in.</summary>
    public string? IdToken { get; set; }
    /// <summary>The claim <c>sid</c> of a sign-in through MatIdentity (its session there): a back-channel logout that names it ends this session; else null.</summary>
    public string? SessionId { get; set; }
}

/// <summary>
/// The tables as lists. From the store each table is loaded when it is first asked for; without a store (tests, the JSON import) the lists
/// start empty.
/// </summary>
public sealed class AppData
{
    private readonly Data.IAppTables? _tables;
    private List<MatBuInstance>? _instances;
    private List<BackupObject>? _objects;
    private List<BackupTask>? _tasks;
    private List<JobLabel>? _jobLabels;
    private List<BackupTaskLabel>? _backupTaskLabels;
    private List<AppUser>? _users;
    private List<UserSession>? _userSessions;
    private List<SmbCredential>? _smbCredentials;
    private List<TargetKey>? _targetKeys;
    private List<TransferJob>? _transferJobs;
    private List<JobStep>? _jobSteps;
    private List<SecondaryCommand>? _secondaryCommands;
    private List<BackupSnapshot>? _backupSnapshots;
    private List<BackupFile>? _backupFiles;
    private List<BackupFileChunk>? _backupFileChunks;
    private List<BackupChunk>? _backupChunks;
    private List<TransferChunk>? _transferChunks;
    private List<NotificationDelivery>? _notificationDeliveries;
    private List<RepositoryRecord>? _repositories;
    private List<ProxmoxAccess>? _proxmoxAccesses;
    private List<TimeMachineAccess>? _timeMachineAccesses;
    private List<DesktopProfile>? _desktopProfiles;
    private List<DesktopDevice>? _desktopDevices;

    public AppData() { }
    internal AppData(Data.IAppTables tables) => _tables = tables;

    public List<MatBuInstance> Instances { get => Get(ref _instances); set => Set(ref _instances, value); }
    public List<BackupObject> Objects { get => Get(ref _objects); set => Set(ref _objects, value); }
    public List<BackupTask> Tasks { get => Get(ref _tasks); set => Set(ref _tasks, value); }
    public List<JobLabel> JobLabels { get => Get(ref _jobLabels); set => Set(ref _jobLabels, value); }
    public List<BackupTaskLabel> BackupTaskLabels { get => Get(ref _backupTaskLabels); set => Set(ref _backupTaskLabels, value); }
    public List<AppUser> Users { get => Get(ref _users); set => Set(ref _users, value); }
    public List<UserSession> UserSessions { get => Get(ref _userSessions); set => Set(ref _userSessions, value); }
    public List<SmbCredential> SmbCredentials { get => Get(ref _smbCredentials); set => Set(ref _smbCredentials, value); }
    public List<TargetKey> TargetKeys { get => Get(ref _targetKeys); set => Set(ref _targetKeys, value); }
    public List<TransferJob> TransferJobs { get => Get(ref _transferJobs); set => Set(ref _transferJobs, value); }
    public List<JobStep> JobSteps { get => Get(ref _jobSteps); set => Set(ref _jobSteps, value); }
    public List<SecondaryCommand> SecondaryCommands { get => Get(ref _secondaryCommands); set => Set(ref _secondaryCommands, value); }
    public List<BackupSnapshot> BackupSnapshots { get => Get(ref _backupSnapshots); set => Set(ref _backupSnapshots, value); }
    public List<BackupFile> BackupFiles { get => Get(ref _backupFiles); set => Set(ref _backupFiles, value); }
    public List<BackupFileChunk> BackupFileChunks { get => Get(ref _backupFileChunks); set => Set(ref _backupFileChunks, value); }
    public List<BackupChunk> BackupChunks { get => Get(ref _backupChunks); set => Set(ref _backupChunks, value); }
    public List<TransferChunk> TransferChunks { get => Get(ref _transferChunks); set => Set(ref _transferChunks, value); }
    public List<NotificationDelivery> NotificationDeliveries { get => Get(ref _notificationDeliveries); set => Set(ref _notificationDeliveries, value); }
    public List<RepositoryRecord> Repositories { get => Get(ref _repositories); set => Set(ref _repositories, value); }
    public List<ProxmoxAccess> ProxmoxAccesses { get => Get(ref _proxmoxAccesses); set => Set(ref _proxmoxAccesses, value); }
    public List<TimeMachineAccess> TimeMachineAccesses { get => Get(ref _timeMachineAccesses); set => Set(ref _timeMachineAccesses, value); }
    public List<DesktopProfile> DesktopProfiles { get => Get(ref _desktopProfiles); set => Set(ref _desktopProfiles, value); }
    public List<DesktopDevice> DesktopDevices { get => Get(ref _desktopDevices); set => Set(ref _desktopDevices, value); }

    private List<T> Get<T>(ref List<T>? list) where T : class => list ??= _tables?.Load<T>() ?? [];

    private void Set<T>(ref List<T>? list, List<T> value) where T : class
    {
        if (_tables is null) { list = value; return; }
        // The store compares the list it handed out, so a new list replaces its content.
        var rows = value.ToList();
        var loaded = Get(ref list);
        loaded.Clear();
        loaded.AddRange(rows);
    }
}

/// <summary>What MatBu knows about the repository in a target object, for lists and warnings; the repository itself is the truth.</summary>
public sealed class RepositoryRecord : AuditedEntity
{
    public long ObjectId { get; set; }
    public string RepositoryId { get; set; } = "";
    /// <summary>"Ok", "Fehler" or "Beschädigt".</summary>
    public string State { get; set; } = "Ok";
    public string Message { get; set; } = "";
    public long StoredBytes { get; set; }
    /// <summary>The sum of the sizes of all versions, as if each had been copied completely.</summary>
    public long VersionBytes { get; set; }
    public long VersionCount { get; set; }
    public long DamagedVersions { get; set; }
    public long DamagedPacks { get; set; }
    public long UncheckedPacks { get; set; }
    public long FreeBytes { get; set; }
    public long TotalBytes { get; set; }
    public DateTimeOffset? LastCleanupDate { get; set; }
    public DateTimeOffset? LastCheckDate { get; set; }
    /// <summary>The last time the keeper went through everything (retention, cleanup, check).</summary>
    public DateTimeOffset? LastCareDate { get; set; }
    /// <summary>Why versions do not get to the second target, and how many attempts in a row have failed.</summary>
    public string CopyError { get; set; } = "";
    public long CopyFailures { get; set; }
}

/// <summary>
/// One Proxmox cluster that backs up straight into the repository of a target object: a name ("datastore" for Proxmox) and a token of its own, so that
/// VM 100 of two clusters are never taken for the same one. It comes and goes with the jobs from this Proxmox to this target, and what they say about the
/// retention and the second copy is brought here (<see cref="MatBu.Services.SourceJobs"/>).
/// </summary>
public sealed class ProxmoxAccess : AuditedEntity
{
    /// <summary>The Proxmox object it belongs to.</summary>
    public long SourceObjectId { get; set; }
    /// <summary>The target object whose repository it writes into.</summary>
    public long ObjectId { get; set; }
    public string Name { get; set; } = "";
    public string TokenId { get; set; } = "";
    /// <summary>The token itself is shown once and not kept.</summary>
    public string SecretHash { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Retention { get; set; } = "30 Tage";
    public int KeepAtLeast { get; set; } = 3;
    /// <summary>What the receiver said last: the port and the certificate Proxmox needs, or why it does not run ("" = it does).</summary>
    public int ReceiverPort { get; set; }
    public string ReceiverFingerprint { get; set; } = "";
    public string ReceiverMessage { get; set; } = "";
    public DateTimeOffset? ReceiverDate { get; set; }
    public long CopyTargetId { get; set; }
    public string CopyRetention { get; set; } = "";
}

/// <summary>
/// One Mac (or one person) that backs up with Time Machine into a folder of a target: a name to sign in with, a password and the space it gets to see.
/// It comes and goes with the job from this Mac to this target.
/// </summary>
public sealed class TimeMachineAccess : AuditedEntity
{
    /// <summary>The object of the Mac it belongs to.</summary>
    public long SourceObjectId { get; set; }
    /// <summary>The target object, a local folder, below which its folder lies.</summary>
    public long ObjectId { get; set; }
    /// <summary>What the person enters on the Mac; also the name of the folder.</summary>
    public string Name { get; set; } = "";
    /// <summary>The NT hash of the password, encrypted: whoever has the hash gets in as with the password. The password itself is shown once and not kept.</summary>
    public string ProtectedHash { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public long LimitBytes { get; set; }
    /// <summary>The folder has been there once. When it is missing later the disk is not mounted, and nothing new is begun in its place.</summary>
    public bool HasFolder { get; set; }
    /// <summary>What the server said last (<see cref="ServerDate"/>): the space, the Mac, and why the access does not work ("" = it does).</summary>
    public long UsedBytes { get; set; }
    public long DiskFreeBytes { get; set; }
    public long DiskTotalBytes { get; set; }
    public DateTimeOffset? LastBackupDate { get; set; }
    public DateTimeOffset? LastWriteDate { get; set; }
    public bool IsConnected { get; set; }
    public bool IsReady { get; set; }
    public string ServerMessage { get; set; } = "";
    public DateTimeOffset? ServerDate { get; set; }
}
