using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Data.Sqlite;

namespace MatBu.Data;

public sealed class PersistentStore
{
    private readonly DbContextOptions<MatBuDbContext> _options;
    private readonly object _gate = new();
    private readonly string _legacyPath;
    private readonly string _monitoringTokenPath;
    private readonly string _writeLockPath;
    private readonly string _connectionString;
    private readonly IDataProtectionProvider _dataProtectionProvider;
    private readonly IDataProtector _credentialProtector;
    private readonly IDataProtector _instanceTokenProtector;
    private readonly IDataProtector _secondaryCommandProtector;
    private readonly IDataProtector _timeMachineProtector;
    private readonly IDataProtector _repositoryKeyProtector;
    private readonly ILogger? _logger;

    public PersistentStore(IHostEnvironment environment, ILogger<PersistentStore>? logger = null)
    {
        _logger = logger;
        var directory = Environment.GetEnvironmentVariable("MATBU_DATA_PATH") ?? Path.Combine(environment.ContentRootPath, "data");
        Directory.CreateDirectory(directory);
        var keysDirectory = Path.Combine(directory, "keys");
        DurableFile.CreateFolder(keysDirectory);
        _legacyPath = Path.Combine(directory, "matbu.json");
        _monitoringTokenPath = Path.Combine(directory, "monitoring.token");
        _writeLockPath = Path.Combine(directory, "matbu.write.lock");
        _dataProtectionProvider = DataProtectionProvider.Create(new DirectoryInfo(keysDirectory),
            protection => protection.Services.Configure<KeyManagementOptions>(options => options.XmlRepository = new EncryptionKeys(keysDirectory, logger)));
        _credentialProtector = _dataProtectionProvider.CreateProtector("MatBu.SmbCredential.v1");
        _instanceTokenProtector = _dataProtectionProvider.CreateProtector("MatBu.InstanceToken.v1");
        _secondaryCommandProtector = _dataProtectionProvider.CreateProtector("MatBu.SecondaryCommand.v1");
        _timeMachineProtector = _dataProtectionProvider.CreateProtector("MatBu.TimeMachineAccess.v1");
        _repositoryKeyProtector = _dataProtectionProvider.CreateProtector("MatBu.RepositoryKey.v1");
        _connectionString = $"Data Source={Path.Combine(directory, "matbu.db")};Default Timeout=30";
        var builder = new DbContextOptionsBuilder<MatBuDbContext>().UseSqlite(_connectionString);
        _options = builder.Options;
        using var initializationLock = AcquireProcessLock();
        using var db = new MatBuDbContext(_options);
        db.Database.EnsureCreated();
        KeepCopyBeforeChange(db, Path.Combine(directory, "db-backups"));
        // Migrate the short-lived AUTOINCREMENT sequence implementation without
        // losing its high-water mark, then keep only one durable sequence row.
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS GlobalIdSequence (Id INTEGER NOT NULL CONSTRAINT PK_GlobalIdSequence PRIMARY KEY AUTOINCREMENT)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS IdSequence (Id INTEGER NOT NULL CONSTRAINT PK_IdSequence PRIMARY KEY CHECK (Id = 1), Value INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("INSERT OR IGNORE INTO IdSequence (Id, Value) SELECT 1, COALESCE(MAX(Id), 0) FROM GlobalIdSequence");
        db.Database.ExecuteSqlRaw("DROP TABLE GlobalIdSequence");
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupObject ADD COLUMN InstanceId INTEGER NOT NULL DEFAULT 1"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupObject ADD COLUMN LastTestDate TEXT NULL"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupObject ADD COLUMN LastTestMessage TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SpeedBytesPerSecond INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN TransferId TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN TaskToken TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN TaskName TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN Attempt INTEGER NOT NULL DEFAULT 1"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SourceObjectId INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SourceObjectName TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SourceObjectKind TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SourceLocation TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SourceInstanceId INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SourceInstanceName TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN TargetObjectId INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN TargetObjectName TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN TargetObjectKind TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN TargetLocation TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN TargetInstanceId INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN TargetInstanceName TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN ResolvedDestination TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN ArchiveSha256 TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN Token TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN Method TEXT NOT NULL DEFAULT 'Full'"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN ChunkSizeMiB INTEGER NOT NULL DEFAULT 8"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN Compression TEXT NOT NULL DEFAULT 'Fast'"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN SourceSelectionJson TEXT NOT NULL DEFAULT '[]'"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN NextRunDate TEXT NULL"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN MaxRetryAttempts INTEGER NOT NULL DEFAULT 5"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN RetryDelayMinutes INTEGER NOT NULL DEFAULT 2"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN NextRetryDate TEXT NULL"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN ConsistencyMode TEXT NOT NULL DEFAULT 'None'"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN ConsistencyContainerNames TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN PreBackupCommand TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN PostBackupCommand TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE BackupTask ADD COLUMN ConsistencyTimeoutSeconds INTEGER NOT NULL DEFAULT 60"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN LabelSnapshotJson TEXT NOT NULL DEFAULT '[]'"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN RetentionExpired INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN Compression TEXT NOT NULL DEFAULT 'None'"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN EstimatedStoredBytes INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN BytesRead INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN BytesWritten INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN ReadSpeedBytesPerSecond INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN WriteSpeedBytesPerSecond INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN Phase TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN EstimatedSourceBytes INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN CancelRequested INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE SecondaryCommand ADD COLUMN CancelRequested INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SourceSelectionJson TEXT NOT NULL DEFAULT '[]'"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN ConsistencyMode TEXT NOT NULL DEFAULT 'None'"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN ConsistencyContainerNames TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN ConsistencyTimeoutSeconds INTEGER NOT NULL DEFAULT 60"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE \"User\" ADD COLUMN ExternalSubject TEXT NULL"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE UserSession ADD COLUMN IdToken TEXT NULL"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE UserSession ADD COLUMN SessionId TEXT NULL"); } catch (SqliteException) { }
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS JobLabel (Id INTEGER NOT NULL CONSTRAINT PK_JobLabel PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, Color TEXT NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_JobLabel_Name ON JobLabel (Name COLLATE NOCASE)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS BackupTaskLabel (Id INTEGER NOT NULL CONSTRAINT PK_BackupTaskLabel PRIMARY KEY AUTOINCREMENT, BackupTaskId INTEGER NOT NULL, JobLabelId INTEGER NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_BackupTaskLabel_BackupTaskId_JobLabelId ON BackupTaskLabel (BackupTaskId, JobLabelId)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS MatBuInstance (Id INTEGER NOT NULL CONSTRAINT PK_MatBuInstance PRIMARY KEY AUTOINCREMENT, Name TEXT NOT NULL, Role TEXT NOT NULL, Endpoint TEXT NOT NULL, ProtectedToken TEXT NOT NULL, Enabled INTEGER NOT NULL, Status TEXT NOT NULL, LastSeenDate TEXT NULL, LastMessage TEXT NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS SmbCredential (Id INTEGER NOT NULL CONSTRAINT PK_SmbCredential PRIMARY KEY AUTOINCREMENT, ObjectId INTEGER NOT NULL, Username TEXT NOT NULL, ProtectedPassword TEXT NOT NULL, UpdateDate TEXT NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS NotificationDelivery (Id INTEGER NOT NULL CONSTRAINT PK_NotificationDelivery PRIMARY KEY AUTOINCREMENT, TransferJobId INTEGER NOT NULL, Event TEXT NOT NULL, Channel TEXT NOT NULL, State TEXT NOT NULL, Attempt INTEGER NOT NULL, NextAttemptDate TEXT NULL, SentDate TEXT NULL, Error TEXT NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_NotificationDelivery_TransferJobId_Event_Channel ON NotificationDelivery (TransferJobId, Event, Channel)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_NotificationDelivery_State_NextAttemptDate ON NotificationDelivery (State, NextAttemptDate)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS TransferJob (Id INTEGER NOT NULL CONSTRAINT PK_TransferJob PRIMARY KEY AUTOINCREMENT, TaskId INTEGER NOT NULL, State TEXT NOT NULL, BytesTransferred INTEGER NOT NULL, TotalBytes INTEGER NOT NULL, CheckpointPath TEXT NOT NULL, Error TEXT NOT NULL, CreateDate TEXT NOT NULL, UpdateDate TEXT NOT NULL)");
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN Method TEXT NOT NULL DEFAULT 'Full'"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SnapshotId INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN SourceBytes INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN StoredBytes INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN ReusedBytes INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        db.Database.ExecuteSqlRaw("UPDATE BackupTask SET Method = 'Full' WHERE Method IS NULL OR TRIM(Method) = ''");
        db.Database.ExecuteSqlRaw("UPDATE BackupTask SET Compression = 'Fast' WHERE Compression IS NULL OR TRIM(Compression) = ''");
        db.Database.ExecuteSqlRaw("UPDATE BackupTask SET Compression = 'None' WHERE Method = 'ReverseIncremental'");
        db.Database.ExecuteSqlRaw("UPDATE BackupTask SET ChunkSizeMiB = 8 WHERE ChunkSizeMiB <= 0");
        db.Database.ExecuteSqlRaw("UPDATE BackupTask SET MaxRetryAttempts = 5 WHERE MaxRetryAttempts <= 0");
        db.Database.ExecuteSqlRaw("UPDATE BackupTask SET RetryDelayMinutes = 2 WHERE RetryDelayMinutes <= 0");
        db.Database.ExecuteSqlRaw("UPDATE TransferJob SET Method = 'Full' WHERE Method IS NULL OR TRIM(Method) = ''");
        db.Database.ExecuteSqlRaw("UPDATE TransferJob SET Compression = 'None' WHERE Compression IS NULL OR TRIM(Compression) = ''");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS JobStep (Id INTEGER NOT NULL CONSTRAINT PK_JobStep PRIMARY KEY AUTOINCREMENT, TransferJobId INTEGER NOT NULL, Sequence INTEGER NOT NULL, Stage TEXT NOT NULL, State TEXT NOT NULL, Message TEXT NOT NULL, InstanceName TEXT NOT NULL, Location TEXT NOT NULL, BytesTransferred INTEGER NOT NULL, TotalBytes INTEGER NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_JobStep_TransferJobId_Sequence ON JobStep (TransferJobId, Sequence)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS SecondaryCommand (Id INTEGER NOT NULL CONSTRAINT PK_SecondaryCommand PRIMARY KEY AUTOINCREMENT, InstanceId INTEGER NOT NULL, Kind TEXT NOT NULL, TransferId TEXT NOT NULL, PayloadJson TEXT NOT NULL, State TEXT NOT NULL, BytesTransferred INTEGER NOT NULL, TotalBytes INTEGER NOT NULL, SpeedBytesPerSecond INTEGER NOT NULL, ResultJson TEXT NOT NULL, Error TEXT NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS BackupSnapshot (Id INTEGER NOT NULL CONSTRAINT PK_BackupSnapshot PRIMARY KEY AUTOINCREMENT, TaskId INTEGER NOT NULL, TransferJobId INTEGER NOT NULL, Token TEXT NOT NULL, Method TEXT NOT NULL, State TEXT NOT NULL, RootPath TEXT NOT NULL, ManifestPath TEXT NOT NULL, FileCount INTEGER NOT NULL, TotalBytes INTEGER NOT NULL, StoredBytes INTEGER NOT NULL, ReusedBytes INTEGER NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS BackupFile (Id INTEGER NOT NULL CONSTRAINT PK_BackupFile PRIMARY KEY AUTOINCREMENT, SnapshotId INTEGER NOT NULL, RelativePath TEXT NOT NULL, Length INTEGER NOT NULL, LastWriteDate TEXT NOT NULL, ContentHash TEXT NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS BackupFileChunk (Id INTEGER NOT NULL CONSTRAINT PK_BackupFileChunk PRIMARY KEY AUTOINCREMENT, BackupFileId INTEGER NOT NULL, Sequence INTEGER NOT NULL, Offset INTEGER NOT NULL, Length INTEGER NOT NULL, Hash TEXT NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS BackupChunk (Id INTEGER NOT NULL CONSTRAINT PK_BackupChunk PRIMARY KEY AUTOINCREMENT, Hash TEXT NOT NULL, Length INTEGER NOT NULL, RelativePath TEXT NOT NULL, RefCount INTEGER NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS TransferChunk (Id INTEGER NOT NULL CONSTRAINT PK_TransferChunk PRIMARY KEY AUTOINCREMENT, TransferId TEXT NOT NULL, Sequence INTEGER NOT NULL, Offset INTEGER NOT NULL, Length INTEGER NOT NULL, Hash TEXT NOT NULL, State TEXT NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_TransferJob_SnapshotId ON TransferJob (SnapshotId)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_BackupSnapshot_Token ON BackupSnapshot (Token)");
        // One run saves several guests of a Proxmox host, each with a version of its own. The name stays: an older MatBu then does not try to make a unique one again.
        if (db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sqlite_master WHERE name = 'IX_BackupSnapshot_TransferJobId' AND sql LIKE 'CREATE UNIQUE%'").Single() > 0)
            db.Database.ExecuteSqlRaw("DROP INDEX IX_BackupSnapshot_TransferJobId");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_BackupSnapshot_TransferJobId ON BackupSnapshot (TransferJobId)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_BackupSnapshot_TaskId_CreateDate ON BackupSnapshot (TaskId, CreateDate)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_BackupFile_SnapshotId_RelativePath ON BackupFile (SnapshotId, RelativePath)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_BackupFileChunk_BackupFileId_Sequence ON BackupFileChunk (BackupFileId, Sequence)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_BackupFileChunk_Hash ON BackupFileChunk (Hash)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_BackupChunk_Hash ON BackupChunk (Hash)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_TransferChunk_TransferId_Sequence ON TransferChunk (TransferId, Sequence)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_TransferChunk_TransferId_State ON TransferChunk (TransferId, State)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_TransferChunk_Hash ON TransferChunk (Hash)");
        // Every table carries CreateDate, CreateUserId, UpdateDate and UpdateUserId (0 = MatBu itself); these two had only some of them.
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN CreateUserId INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE TransferJob ADD COLUMN UpdateUserId INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE SmbCredential ADD COLUMN CreateDate TEXT NOT NULL DEFAULT ''"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE SmbCredential ADD COLUMN CreateUserId INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        try { db.Database.ExecuteSqlRaw("ALTER TABLE SmbCredential ADD COLUMN UpdateUserId INTEGER NOT NULL DEFAULT 0"); } catch (SqliteException) { }
        db.Database.ExecuteSqlRaw("UPDATE SmbCredential SET CreateDate = UpdateDate WHERE CreateDate = ''");
        // Deduplicated backups (22.12.2026).
        AddColumn(db, "BackupTask", "KeepAtLeast INTEGER NOT NULL DEFAULT 1");
        AddColumn(db, "BackupTask", "RetentionHold INTEGER NOT NULL DEFAULT 0");
        AddColumn(db, "BackupTask", "CopyTargetId INTEGER NOT NULL DEFAULT 0");
        AddColumn(db, "BackupTask", "CopyRetention TEXT NOT NULL DEFAULT ''");
        AddColumn(db, "TransferJob", "WarningCount INTEGER NOT NULL DEFAULT 0");
        AddColumn(db, "MatBuInstance", "Version TEXT NOT NULL DEFAULT ''");
        AddColumn(db, "MatBuInstance", "Capabilities TEXT NOT NULL DEFAULT ''");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS Repository (Id INTEGER NOT NULL CONSTRAINT PK_Repository PRIMARY KEY AUTOINCREMENT, ObjectId INTEGER NOT NULL, RepositoryId TEXT NOT NULL, State TEXT NOT NULL, Message TEXT NOT NULL, StoredBytes INTEGER NOT NULL, VersionBytes INTEGER NOT NULL, VersionCount INTEGER NOT NULL, DamagedVersions INTEGER NOT NULL, DamagedPacks INTEGER NOT NULL, UncheckedPacks INTEGER NOT NULL, FreeBytes INTEGER NOT NULL, TotalBytes INTEGER NOT NULL, LastCleanupDate TEXT NULL, LastCheckDate TEXT NULL, LastCareDate TEXT NULL, CopyError TEXT NOT NULL, CopyFailures INTEGER NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_Repository_ObjectId ON Repository (ObjectId)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS ProxmoxAccess (Id INTEGER NOT NULL CONSTRAINT PK_ProxmoxAccess PRIMARY KEY AUTOINCREMENT, ObjectId INTEGER NOT NULL, Name TEXT NOT NULL, TokenId TEXT NOT NULL, SecretHash TEXT NOT NULL, Enabled INTEGER NOT NULL, Retention TEXT NOT NULL, KeepAtLeast INTEGER NOT NULL, CopyTargetId INTEGER NOT NULL, CopyRetention TEXT NOT NULL, ReceiverPort INTEGER NOT NULL, ReceiverFingerprint TEXT NOT NULL, ReceiverMessage TEXT NOT NULL, ReceiverDate TEXT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_ProxmoxAccess_Name ON ProxmoxAccess (Name)");
        // Encrypted targets (28.12.2026).
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS TargetKey (Id INTEGER NOT NULL CONSTRAINT PK_TargetKey PRIMARY KEY AUTOINCREMENT, ObjectId INTEGER NOT NULL, KeyId TEXT NOT NULL, ProtectedKey TEXT NOT NULL, ConfirmedDate TEXT NULL, FoundKeyId TEXT NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_TargetKey_ObjectId ON TargetKey (ObjectId) WHERE ObjectId > 0");
        // Time Machine (22.12.2026).
        AddColumn(db, "MatBuInstance", "TimeMachinePort INTEGER NOT NULL DEFAULT 445");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS TimeMachineAccess (Id INTEGER NOT NULL CONSTRAINT PK_TimeMachineAccess PRIMARY KEY AUTOINCREMENT, ObjectId INTEGER NOT NULL, Name TEXT NOT NULL, ProtectedHash TEXT NOT NULL, Enabled INTEGER NOT NULL, LimitBytes INTEGER NOT NULL, HasFolder INTEGER NOT NULL, UsedBytes INTEGER NOT NULL, DiskFreeBytes INTEGER NOT NULL, DiskTotalBytes INTEGER NOT NULL, LastBackupDate TEXT NULL, LastWriteDate TEXT NULL, IsConnected INTEGER NOT NULL, IsReady INTEGER NOT NULL, ServerMessage TEXT NOT NULL, ServerDate TEXT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_TimeMachineAccess_Name ON TimeMachineAccess (Name)");
        // People who back up their own computer (23.12.2026).
        AddColumn(db, "BackupObject", "OwnerUserId INTEGER NOT NULL DEFAULT 0");
        AddColumn(db, "BackupTask", "OwnerUserId INTEGER NOT NULL DEFAULT 0");
        AddColumn(db, "TransferJob", "OwnerUserId INTEGER NOT NULL DEFAULT 0");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS DesktopProfile (Id INTEGER NOT NULL CONSTRAINT PK_DesktopProfile PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL, Token TEXT NOT NULL, Enabled INTEGER NOT NULL, TargetId INTEGER NOT NULL, LimitBytes INTEGER NOT NULL, UsedBytes INTEGER NOT NULL, Retention TEXT NOT NULL, KeepAtLeast INTEGER NOT NULL, CopyTargetId INTEGER NOT NULL, CopyRetention TEXT NOT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_DesktopProfile_UserId ON DesktopProfile (UserId)");
        db.Database.ExecuteSqlRaw("CREATE TABLE IF NOT EXISTS DesktopDevice (Id INTEGER NOT NULL CONSTRAINT PK_DesktopDevice PRIMARY KEY AUTOINCREMENT, UserId INTEGER NOT NULL, ObjectId INTEGER NOT NULL, TaskId INTEGER NOT NULL, Name TEXT NOT NULL, Platform TEXT NOT NULL, SystemVersion TEXT NOT NULL, AppVersion TEXT NOT NULL, TokenHash TEXT NOT NULL, LastSeenDate TEXT NULL, DisconnectedDate TEXT NULL, CreateDate TEXT NOT NULL, CreateUserId INTEGER NOT NULL, UpdateDate TEXT NOT NULL, UpdateUserId INTEGER NOT NULL)");
        db.Database.ExecuteSqlRaw("CREATE INDEX IF NOT EXISTS IX_DesktopDevice_UserId ON DesktopDevice (UserId)");
        // How much of the line of a site the backups may use (28.12.2026).
        AddColumn(db, "MatBuInstance", "LimitFromSiteMbit INTEGER NULL");
        AddColumn(db, "MatBuInstance", "LimitToSiteMbit INTEGER NULL");
        AddColumn(db, "MatBuInstance", "LimitFrom TEXT NOT NULL DEFAULT ''");
        AddColumn(db, "MatBuInstance", "LimitUntil TEXT NOT NULL DEFAULT ''");
        AddColumn(db, "MatBuInstance", "LimitOnWeekends INTEGER NOT NULL DEFAULT 1");
        // Proxmox, Macs and computers are objects with jobs like everything else (31.12.2026).
        AddColumn(db, "ProxmoxAccess", "SourceObjectId INTEGER NOT NULL DEFAULT 0");
        AddColumn(db, "TimeMachineAccess", "SourceObjectId INTEGER NOT NULL DEFAULT 0");
        AddColumn(db, "BackupTask", "StartsAtSource INTEGER NOT NULL DEFAULT 0");
        AddColumn(db, "BackupTask", "WarnAfterDays INTEGER NOT NULL DEFAULT 2");
        AddColumn(db, "BackupTask", "QuietSinceDate TEXT NULL");
        AddColumn(db, "BackupTask", "OverdueDate TEXT NULL");
        AddColumn(db, "BackupTask", "LimitBytes INTEGER NOT NULL DEFAULT 0");
        // Only from here on all columns are there: what reads whole rows comes after every change of a table.
        var staleTestDetails = db.Objects.AsEnumerable().Where(x => x.Detail.StartsWith("SMB-Verbindung fehlgeschlagen", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var item in staleTestDetails) { item.LastTestMessage = item.Detail; item.LastTestDate ??= item.UpdateDate; item.Detail = ""; }
        if (staleTestDetails.Count > 0) db.SaveChanges();
        if (!db.Users.Any()) ImportOrSeed(db);
        if (!db.Instances.Any())
        {
            var now = DateTimeOffset.UtcNow;
            db.Instances.Add(new MatBuInstance { Id = 1, Name = "Primary", Role = InstanceRole.Primary, Status = InstanceStatus.Online, CreateDate = now, UpdateDate = now });
            db.SaveChanges();
        }
        BackfillTaskTokens(db);
        BackfillLegacyJobRoutes(db);
        DisableLegacySeedTasks(db);
        TakeOverAccesses(db);
    }

    private static void AddColumn(MatBuDbContext db, string table, string definition)
    {
        var name = definition[..definition.IndexOf(' ')];
        if (HasColumn(db, table, name)) return;
#pragma warning disable EF1003 // names and types from this file, never input
        db.Database.ExecuteSqlRaw("ALTER TABLE " + table + " ADD COLUMN " + definition);
#pragma warning restore EF1003
    }

    private static bool HasColumn(MatBuDbContext db, string table, string column) =>
        db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM pragma_table_info({0}) WHERE name = {1}", table, column).AsEnumerable().First() > 0;

    /// <summary>
    /// A copy of the database before its tables change for a new version of MatBu: with it the older version works again. The last three are kept.
    /// </summary>
    private static void KeepCopyBeforeChange(MatBuDbContext db, string folder)
    {
        if (!HasColumn(db, "BackupTask", "Token") || HasColumn(db, "BackupTask", "KeepAtLeast") && HasColumn(db, "BackupObject", "OwnerUserId") && HasColumn(db, "MatBuInstance", "LimitOnWeekends") && HasColumn(db, "BackupTask", "StartsAtSource")) return;
        Directory.CreateDirectory(folder);
        db.Database.ExecuteSqlRaw("VACUUM INTO {0}", Path.Combine(folder, $"matbu-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.db"));
        foreach (var old in Directory.EnumerateFiles(folder, "matbu-*.db").OrderDescending(StringComparer.Ordinal).Skip(3)) File.Delete(old);
    }

    /// <summary>All tables. For a screen or a one-off question; code that runs often asks with <see cref="Query"/> or for a single row.</summary>
    public AppData Read()
    {
        lock (_gate)
        {
            using var db = new MatBuDbContext(_options);
            var tables = new ReadOnlyTables(db);
            return new AppData
            {
                Instances = tables.Load<MatBuInstance>(),
                Objects = tables.Load<BackupObject>(),
                Tasks = tables.Load<BackupTask>(),
                JobLabels = tables.Load<JobLabel>(),
                BackupTaskLabels = tables.Load<BackupTaskLabel>(),
                Users = tables.Load<AppUser>(),
                UserSessions = tables.Load<UserSession>(),
                SmbCredentials = tables.Load<SmbCredential>(),
                TargetKeys = tables.Load<TargetKey>(),
                TransferJobs = tables.Load<TransferJob>(),
                JobSteps = tables.Load<JobStep>(),
                SecondaryCommands = tables.Load<SecondaryCommand>(),
                BackupSnapshots = tables.Load<BackupSnapshot>(),
                BackupFiles = tables.Load<BackupFile>(),
                BackupFileChunks = tables.Load<BackupFileChunk>(),
                BackupChunks = tables.Load<BackupChunk>(),
                TransferChunks = tables.Load<TransferChunk>(),
                NotificationDeliveries = tables.Load<NotificationDelivery>(),
                Repositories = tables.Load<RepositoryRecord>(),
                ProxmoxAccesses = tables.Load<ProxmoxAccess>(),
                TimeMachineAccesses = tables.Load<TimeMachineAccess>(),
                DesktopProfiles = tables.Load<DesktopProfile>(),
                DesktopDevices = tables.Load<DesktopDevice>()
            };
        }
    }

    /// <summary>
    /// Reads only the tables the question touches. The answer must be complete when it returns (a list, not a lazy sequence): the tables are
    /// gone afterwards.
    /// </summary>
    public T Query<T>(Func<AppData, T> query) => WithDatabase(db => query(new AppData(new ReadOnlyTables(db))));

    public TransferJob? FindJob(long id) => WithDatabase(db => db.TransferJobs.AsNoTracking().FirstOrDefault(job => job.Id == id));

    public TransferJob? FindJobByTransferId(string transferId) => WithDatabase(db => db.TransferJobs.AsNoTracking()
        .Where(job => EF.Functions.Collate(job.TransferId, "NOCASE") == transferId).OrderByDescending(job => job.Id).FirstOrDefault());

    /// <summary>Whether someone asked to cancel the running job of this task.</summary>
    public bool IsCancelRequested(long taskId) => WithDatabase(db => db.TransferJobs.Any(job => job.TaskId == taskId && job.State == "Running" && job.CancelRequested));

    public SecondaryCommand? FindCommand(long id) => WithDatabase(db => db.SecondaryCommands.AsNoTracking().FirstOrDefault(command => command.Id == id));

    public bool HasCommand(long instanceId, string transferId) => WithDatabase(db => db.SecondaryCommands.Any(command => command.InstanceId == instanceId && command.TransferId == transferId));

    public List<JobStep> FindSteps(long jobId, string stage) => WithDatabase(db => db.JobSteps.AsNoTracking().Where(step => step.TransferJobId == jobId && step.Stage == stage).ToList());

    public List<TransferJob> FindJobs(string state) => WithDatabase(db => db.TransferJobs.AsNoTracking().Where(job => job.State == state).ToList());

    /// <summary>The commands that wait for a Secondary or run on one.</summary>
    public List<SecondaryCommand> OpenCommands() => WithDatabase(db => db.SecondaryCommands.AsNoTracking().Where(command => command.State == "Queued" || command.State == "Running").ToList());

    private T WithDatabase<T>(Func<MatBuDbContext, T> read)
    {
        lock (_gate)
        {
            using var db = new MatBuDbContext(_options);
            return read(db);
        }
    }

    /// <summary>
    /// The tables an overview needs (instances, objects, tasks, runs, snapshots, tags) without the large chunk and file catalogs that
    /// <see cref="Read"/> also loads: cheap enough for the health and state endpoints of the platform contract.
    /// </summary>
    public AppData ReadOverview()
    {
        lock (_gate)
        {
            using var db = new MatBuDbContext(_options);
            return new AppData
            {
                Instances = db.Instances.AsNoTracking().ToList(),
                Objects = db.Objects.AsNoTracking().ToList(),
                Tasks = db.Tasks.AsNoTracking().ToList(),
                TransferJobs = db.TransferJobs.AsNoTracking().ToList(),
                BackupSnapshots = db.BackupSnapshots.AsNoTracking().ToList(),
                JobLabels = db.JobLabels.AsNoTracking().ToList(),
                BackupTaskLabels = db.BackupTaskLabels.AsNoTracking().ToList(),
                Repositories = db.Repositories.AsNoTracking().ToList(),
                TargetKeys = db.TargetKeys.AsNoTracking().ToList(),
                ProxmoxAccesses = db.ProxmoxAccesses.AsNoTracking().ToList(),
                TimeMachineAccesses = db.TimeMachineAccesses.AsNoTracking().ToList(),
                DesktopProfiles = db.DesktopProfiles.AsNoTracking().ToList(),
                DesktopDevices = db.DesktopDevices.AsNoTracking().ToList()
            };
        }
    }

    /// <summary>
    /// One run with its steps and the instances, objects and jobs its route names: what the run page polls every second while the run is
    /// active, without the steps of all other runs and the chunk catalogs.
    /// </summary>
    public AppData ReadRun(long transferJobId)
    {
        lock (_gate)
        {
            using var db = new MatBuDbContext(_options);
            return new AppData
            {
                Instances = db.Instances.AsNoTracking().ToList(),
                Objects = db.Objects.AsNoTracking().ToList(),
                Tasks = db.Tasks.AsNoTracking().ToList(),
                TransferJobs = db.TransferJobs.AsNoTracking().Where(x => x.Id == transferJobId).ToList(),
                JobSteps = db.JobSteps.AsNoTracking().Where(x => x.TransferJobId == transferJobId).ToList()
            };
        }
    }

    private static void BackfillLegacyJobRoutes(MatBuDbContext db)
    {
        var jobs = db.TransferJobs.Where(x => x.TaskName == "").ToList();
        if (jobs.Count == 0) return;

        var tasks = db.Tasks.AsNoTracking().ToDictionary(x => x.Id);
        var objects = db.Objects.AsNoTracking().ToDictionary(x => x.Id);
        var instances = db.Instances.AsNoTracking().ToDictionary(x => x.Id);
        foreach (var job in jobs)
        {
            if (!tasks.TryGetValue(job.TaskId, out var task)) continue;
            job.TaskName = task.Name;

            if (objects.TryGetValue(task.SourceId, out var source))
            {
                job.SourceObjectId = source.Id;
                job.SourceObjectName = source.Name;
                job.SourceObjectKind = source.Kind.ToString();
                job.SourceLocation = source.Location;
                job.SourceInstanceId = source.InstanceId;
                job.SourceInstanceName = instances.GetValueOrDefault(source.InstanceId)?.Name ?? $"Instance #{source.InstanceId}";
            }

            if (objects.TryGetValue(task.TargetId, out var target))
            {
                job.TargetObjectId = target.Id;
                job.TargetObjectName = target.Name;
                job.TargetObjectKind = target.Kind.ToString();
                job.TargetLocation = target.Location;
                job.TargetInstanceId = target.InstanceId;
                job.TargetInstanceName = instances.GetValueOrDefault(target.InstanceId)?.Name ?? $"Instance #{target.InstanceId}";
            }
        }

        db.SaveChanges();
    }

    private static void DisableLegacySeedTasks(MatBuDbContext db)
    {
        var objects = db.Objects.AsNoTracking().Where(item => item.Id >= 1 && item.Id <= 3).ToDictionary(item => item.Id);
        var isLegacyTopology =
            objects.TryGetValue(1, out var first) && first.Kind == ObjectKind.Smb && first.Location == "\\\\nas-kunde\\daten" &&
            objects.TryGetValue(2, out var second) && second.Kind == ObjectKind.MatBuSlave && second.Location == "master.matbu.local" &&
            objects.TryGetValue(3, out var third) && third.Kind == ObjectKind.LocalFolder && third.Location == "/data/archive";
        if (!isLegacyTopology) return;

        var legacyRoutes = new HashSet<(long Id, long SourceId, long TargetId)>
        {
            (1, 1, 2),
            (2, 2, 3),
            (3, 3, 2)
        };
        var tasks = db.Tasks.Where(item => item.Id >= 1 && item.Id <= 3).ToList();
        var changed = false;
        foreach (var task in tasks.Where(task => legacyRoutes.Contains((task.Id, task.SourceId, task.TargetId))))
        {
            if (!task.Enabled) continue;
            task.Enabled = false;
            task.State = "Deaktiviert";
            task.UpdateDate = DateTimeOffset.UtcNow;
            changed = true;
        }

        if (changed) db.SaveChanges();
    }

    /// <summary>
    /// Accesses from before they belonged to an object and a job get both. Their name and their token stay, so nothing has to be changed in Proxmox or at a Mac. Does nothing
    /// when all of them have an object already.
    /// </summary>
    private void TakeOverAccesses(MatBuDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var computers = db.Tasks.Where(item => item.OwnerUserId > 0 && !item.StartsAtSource).ToList();
        foreach (var task in computers) (task.StartsAtSource, task.WarnAfterDays, task.QuietSinceDate) = (true, SourceJobs.ComputerPatience, now);
        var proxmox = db.ProxmoxAccesses.Where(item => item.SourceObjectId == 0).ToList();
        var macs = db.TimeMachineAccesses.Where(item => item.SourceObjectId == 0).ToList();
        if (proxmox.Count + macs.Count > 0)
        {
            var objects = db.Objects.ToDictionary(item => item.Id);
            var tasks = db.Tasks.ToList();
            foreach (var group in proxmox.GroupBy(item => item.ObjectId).Where(group => objects.ContainsKey(group.Key)))
            {
                var pulling = tasks.Where(item => item.OwnerUserId == 0 && item.TargetId == group.Key && item.Method == BackupMethod.Deduplicated && objects.GetValueOrDefault(item.SourceId)?.Kind == ObjectKind.Proxmox).ToList();
                // With several of them nobody knows which one belongs to which Proxmox; the jobs of MatBu then go on with whichever is set up there.
                var known = group.Count() == 1 && pulling.Select(item => item.SourceId).Distinct().Count() == 1 ? objects[pulling[0].SourceId] : null;
                foreach (var access in group)
                {
                    var prefix = Services.Repository.RepositoryRules.PrefixOf(access);
                    var runs = db.TransferJobs.Where(item => item.TaskId == 0 && item.TaskToken.StartsWith(prefix)).ToList();
                    var source = known ?? NewSource(access.Name, ObjectKind.Proxmox, objects[access.ObjectId].InstanceId);
                    access.SourceObjectId = source.Id;
                    // Until now the access alone said how long the versions of these jobs stay.
                    if (known is not null)
                        foreach (var task in pulling) (task.Retention, task.KeepAtLeast, task.CopyTargetId, task.CopyRetention) = (access.Retention, access.KeepAtLeast, access.CopyTargetId, access.CopyRetention);
                    if (known is not null && runs.All(item => now - item.CreateDate > TimeSpan.FromDays(60))) continue;
                    var job = NewJob(known is null ? access.Name : $"{access.Name} (Proxmox startet)", source, access.ObjectId, BackupMethod.Deduplicated, access.Enabled);
                    (job.Retention, job.KeepAtLeast, job.CopyTargetId, job.CopyRetention) = (access.Retention, access.KeepAtLeast, access.CopyTargetId, access.CopyRetention);
                    job.WarnAfterDays = SourceJobs.PatienceFor([.. runs.Where(item => item.State == Logic.TransferJobLogic.Completed).Select(item => item.CreateDate)], now);
                    if (runs.Count > 0) (job.LastRun, job.State) = (runs.Max(item => item.CreateDate), "Gesichert");
                    var ids = runs.Select(item => item.Id).ToHashSet();
                    foreach (var run in runs) (run.TaskId, run.SourceObjectId) = (job.Id, source.Id);
                    foreach (var version in db.BackupSnapshots.Where(item => item.TaskId == 0).ToList().Where(item => ids.Contains(item.TransferJobId))) version.TaskId = job.Id;
                }
            }
            foreach (var access in macs.Where(item => objects.ContainsKey(item.ObjectId)))
            {
                var source = NewSource(access.Name, ObjectKind.Mac, objects[access.ObjectId].InstanceId);
                access.SourceObjectId = source.Id;
                var job = NewJob(access.Name, source, access.ObjectId, BackupMethod.TimeMachine, access.Enabled);
                (job.LimitBytes, job.LastRun, job.State) = (access.LimitBytes, access.LastBackupDate, access.LastBackupDate is null ? "Bereit" : "Gesichert");
                // One that was never set up at a Mac is not missed either.
                job.WarnAfterDays = access.LastBackupDate is null ? 0 : SourceJobs.MacPatience;
            }
        }
        if (db.ChangeTracker.HasChanges()) db.SaveChanges();

        BackupObject NewSource(string name, ObjectKind kind, long instanceId)
        {
            var source = new BackupObject
            {
                Id = NextId(db.Objects.Local.Select(item => item.Id)), Name = name, Kind = kind, Direction = ObjectDirection.Source, Status = ObjectStatus.Healthy, InstanceId = instanceId, CreateDate = now, UpdateDate = now
            };
            db.Objects.Add(source);
            return source;
        }

        BackupTask NewJob(string name, BackupObject source, long targetId, BackupMethod method, bool isEnabled)
        {
            var job = new BackupTask
            {
                Id = NextId(db.Tasks.Local.Select(item => item.Id)), Name = name, SourceId = source.Id, TargetId = targetId, Method = method, Compression = BackupCompression.None, ChunkSizeMiB = 0,
                StartsAtSource = true, Enabled = isEnabled, QuietSinceDate = now, CreateDate = now, UpdateDate = now
            };
            db.Tasks.Add(job);
            return job;
        }
    }

    private static void BackfillTaskTokens(MatBuDbContext db)
    {
        var tasks = db.Tasks.ToList();
        var changed = false;
        foreach (var task in tasks.Where(item => string.IsNullOrWhiteSpace(item.Token)))
        {
            var identity = $"{task.Id}|{task.CreateDate:O}|{task.Name}";
            task.Token = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity))).ToLowerInvariant()[..32];
            changed = true;
        }

        if (changed) db.SaveChanges();

        var taskById = tasks.ToDictionary(item => item.Id);
        var jobs = db.TransferJobs.ToList();
        foreach (var job in jobs)
        {
            if (!taskById.TryGetValue(job.TaskId, out var task)) continue;
            if (!string.IsNullOrWhiteSpace(job.TaskName) && !job.TaskName.Equals(task.Name, StringComparison.OrdinalIgnoreCase)) continue;
            if (job.CreateDate < task.CreateDate.AddSeconds(-1)) continue;
            if (job.TaskToken == task.Token || SourceJobs.IsFromSource(job)) continue;
            job.TaskToken = task.Token;
            changed = true;
        }

        if (changed) db.SaveChanges();
    }

    public string GetMonitoringToken()
    {
        lock (_gate)
        {
            if (File.Exists(_monitoringTokenPath))
            {
                // Empty or full of zeros is what a power failure leaves of a file.
                if (File.ReadAllText(_monitoringTokenPath).Trim('\0', ' ', '\r', '\n', '\t') is { Length: > 0 } token) return token;
                _logger?.LogWarning("The monitoring token is unreadable; there is a new one under Einstellungen, Monitoring");
            }
            return RegenerateMonitoringTokenLocked();
        }
    }

    public string RegenerateMonitoringToken()
    {
        lock (_gate) return RegenerateMonitoringTokenLocked();
    }

    public bool IsMonitoringTokenValid(string? token) => !string.IsNullOrWhiteSpace(token) && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(token), System.Text.Encoding.UTF8.GetBytes(GetMonitoringToken()));

    public bool IsInstanceTokenValid(string? token)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MATBU_INSTANCE_ROLE"), "Secondary", StringComparison.OrdinalIgnoreCase)) return false;
        var expected = Environment.GetEnvironmentVariable("MATBU_INSTANCE_TOKEN");
        return !string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(expected) && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(token), System.Text.Encoding.UTF8.GetBytes(expected));
    }

    /// <summary>The enabled Secondary that signs in with this token, or null.</summary>
    public MatBuInstance? FindSecondary(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var given = System.Text.Encoding.UTF8.GetBytes(token);
        foreach (var instance in Query(data => data.Instances).Where(x => x.Role == InstanceRole.Secondary && x.Enabled))
        {
            var registered = UnprotectInstanceToken(instance);
            if (!string.IsNullOrWhiteSpace(registered) && CryptographicOperations.FixedTimeEquals(given, System.Text.Encoding.UTF8.GetBytes(registered))) return instance;
        }
        return null;
    }

    private string RegenerateMonitoringTokenLocked()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).Replace("+", "-").Replace("/", "_").TrimEnd('=');
        DurableFile.Write(_monitoringTokenPath, token);
        return token;
    }

    /// <summary>
    /// Changes tables in one transaction, one process at a time. Only the tables the change touches are loaded, and only rows that differ are
    /// written; a single row that changes often goes through <see cref="UpdateJob"/> or <see cref="UpdateCommand"/>.
    /// </summary>
    public void Update(Action<AppData> change) => Write(db =>
    {
        var tables = new TrackedTables(db);
        var data = new AppData(tables);
        change(data);
        if (tables.IsLoaded<TargetKey>()) KeepConfirmedKeys(db, data.TargetKeys);
        tables.Apply();
        return true;
    });

    /// <summary>
    /// Whatever becomes of a target, the key somebody has confirmed stays: old backups may still need it. Every change of the table comes through here, so nobody who
    /// removes or replaces a key has to think of it. A kept one belongs to no object, and goes as soon as an object has it again.
    /// </summary>
    private void KeepConfirmedKeys(MatBuDbContext db, List<TargetKey> rows)
    {
        var used = rows.Where(item => item is { ObjectId: > 0, HasKey: true, ConfirmedDate: not null }).Select(item => item.KeyId).ToHashSet();
        rows.RemoveAll(item => item.ObjectId == 0 && used.Contains(item.KeyId));
        foreach (var stored in db.TargetKeys.AsNoTracking().Where(item => item.ConfirmedDate != null && item.ProtectedKey != "").ToList())
        {
            if (used.Contains(stored.KeyId) || rows.Any(item => item.ObjectId == 0 && item.KeyId == stored.KeyId)) continue;
            (stored.Id, stored.ObjectId, stored.FoundKeyId, stored.UpdateDate) = (NextId(rows.Select(item => item.Id)), 0, "", DateTimeOffset.UtcNow);
            rows.Add(stored);
        }
    }

    /// <summary>Changes one job; false when it does not exist.</summary>
    public bool UpdateJob(long id, Action<TransferJob> change) => UpdateRow(id, change);

    /// <summary>Changes a run and its job in one step: with two, an end in between leaves a job that is "Läuft" for ever. False when the run does not exist.</summary>
    public bool UpdateRun(long jobId, Action<TransferJob, BackupTask?> change) => Write(db =>
    {
        var job = db.TransferJobs.FirstOrDefault(item => item.Id == jobId);
        if (job is null) return false;
        change(job, db.Tasks.FirstOrDefault(item => item.Id == job.TaskId));
        return true;
    });

    /// <summary>Changes one command; false when it does not exist.</summary>
    public bool UpdateCommand(long id, Action<SecondaryCommand> change) => UpdateRow(id, change);

    public bool UpdateInstance(long id, Action<MatBuInstance> change) => UpdateRow(id, change);

    public bool UpdateTask(long id, Action<BackupTask> change) => UpdateRow(id, change);

    private bool UpdateRow<T>(long id, Action<T> change) where T : AuditedEntity => Write(db =>
    {
        var row = db.Set<T>().FirstOrDefault(item => item.Id == id);
        if (row is null) return false;
        change(row);
        return true;
    });

    /// <summary>Adds one row under the next free id and returns that id.</summary>
    public long Add<T>(Func<long, T> create) where T : AuditedEntity => Write(db =>
    {
        var id = NextId([db.Set<T>().Max(row => (long?)row.Id) ?? 0]);
        db.Add(create(id));
        return id;
    });

    /// <summary>Adds an entry to the protocol of a run.</summary>
    public void AppendStep(long jobId, string stage, string state, string message, string instanceName, string location, long bytesTransferred = 0, long totalBytes = 0, long userId = 0) => Write(db =>
    {
        var now = DateTimeOffset.UtcNow;
        db.Add(new JobStep
        {
            Id = NextId([db.JobSteps.Max(step => (long?)step.Id) ?? 0]),
            TransferJobId = jobId,
            Sequence = (db.JobSteps.Where(step => step.TransferJobId == jobId).Max(step => (int?)step.Sequence) ?? 0) + 1,
            Stage = stage,
            State = state,
            Message = message,
            InstanceName = instanceName,
            Location = location,
            BytesTransferred = bytesTransferred,
            TotalBytes = totalBytes,
            CreateDate = now,
            CreateUserId = userId,
            UpdateDate = now,
            UpdateUserId = userId
        });
        return true;
    });

    /// <summary>
    /// Deletes protocol entries before <paramref name="stepsBefore"/> and finished Secondary commands before <paramref name="commandsBefore"/>.
    /// The runs themselves stay: they are the history and the list of versions to restore.
    /// </summary>
    public (int Steps, int Commands) TrimHistory(DateTimeOffset stepsBefore, DateTimeOffset commandsBefore) => Write(db =>
    {
        // SQLite keeps the dates as text in UTC, so they compare like text.
        static string Text(DateTimeOffset date) => date.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        var steps = db.Database.ExecuteSql($"DELETE FROM JobStep WHERE CreateDate < {Text(stepsBefore)} AND TransferJobId NOT IN (SELECT Id FROM TransferJob WHERE State IN ('Running', 'Queued'))");
        var commands = db.Database.ExecuteSql($"DELETE FROM SecondaryCommand WHERE UpdateDate < {Text(commandsBefore)} AND State NOT IN ('Queued', 'Running')");
        return (steps, commands);
    });

    private T Write<T>(Func<MatBuDbContext, T> change)
    {
        lock (_gate)
        {
            using var processLock = AcquireProcessLock();
            using var db = new MatBuDbContext(_options);
            var result = change(db);
            db.SaveChanges();
            return result;
        }
    }

    private FileStream AcquireProcessLock()
    {
        for (var attempt = 0; attempt < 400; attempt++)
        {
            try
            {
                return new FileStream(_writeLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 399)
            {
                Thread.Sleep(25);
            }
        }

        throw new IOException("Die MatBu-Datensperre konnte nicht erworben werden.");
    }

    public long NextId(IEnumerable<long> ids)
    {
        var floor = ids.DefaultIfEmpty().Max();
        using var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE IdSequence SET Value = MAX(Value, $floor) + 1 WHERE Id = 1 RETURNING Value;";
        command.Parameters.AddWithValue("$floor", floor);
        var id = Convert.ToInt64(command.ExecuteScalar());
        transaction.Commit();
        return id;
    }

    public bool IsSessionValid(string? token) => FindSessionUser(token) is not null;

    /// <summary>
    /// The user of a session cookie that has not expired, or null. Reads only the session and its user (every request asks this; <see cref="Read"/>
    /// would load all tables). SQLite cannot compare DateTimeOffset in a query, so the expiry is checked here.
    /// </summary>
    public AppUser? FindSessionUser(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        lock (_gate)
        {
            using var db = new MatBuDbContext(_options);
            var session = db.UserSessions.AsNoTracking().FirstOrDefault(x => x.Token == token);
            if (session is null || session.ExpiresDate <= DateTimeOffset.UtcNow) return null;
            return db.Users.AsNoTracking().FirstOrDefault(x => x.Id == session.UserId);
        }
    }

    /// <summary>Stores the credential of an object encrypted; <paramref name="userId"/> is who set it (0 = MatBu itself).</summary>
    public void SetSmbCredential(AppData data, long objectId, string username, string password, long userId = 0)
    {
        var now = DateTimeOffset.UtcNow;
        var credential = data.SmbCredentials.FirstOrDefault(x => x.ObjectId == objectId);
        if (credential is null)
        {
            credential = new SmbCredential { Id = NextId(data.SmbCredentials.Select(x => x.Id)), ObjectId = objectId, CreateDate = now, CreateUserId = userId };
            data.SmbCredentials.Add(credential);
        }

        credential.Username = username;
        credential.ProtectedPassword = _credentialProtector.Protect(password);
        credential.UpdateDate = now;
        credential.UpdateUserId = userId;
    }

    public string ProtectSecondaryCommandPayload(string json) => "protected:v1:" + _secondaryCommandProtector.Protect(json);

    public string UnprotectSecondaryCommandPayload(string value)
    {
        const string prefix = "protected:v1:";
        if (!value.StartsWith(prefix, StringComparison.Ordinal)) return value;
        try { return _secondaryCommandProtector.Unprotect(value[prefix.Length..]); }
        // Its key is lost. Without a payload the command fails at the Secondary; an error here would come back at every poll and hold up all commands behind it.
        catch (CryptographicException) { return ""; }
    }

    /// <summary>Gives a target its key. <paramref name="isConfirmed"/>: whoever typed it in has it.</summary>
    public void SetTargetKey(AppData data, long objectId, RepositoryKey key, bool isConfirmed, long userId)
    {
        var now = DateTimeOffset.UtcNow;
        if (data.TargetKeys.All(item => item.ObjectId != objectId)) data.TargetKeys.Add(new TargetKey { Id = NextId(data.TargetKeys.Select(item => item.Id)), ObjectId = objectId, CreateDate = now, CreateUserId = userId });
        // Also where a copy of the same repository waits for it, or where it cannot be read any more.
        foreach (var stored in data.TargetKeys.Where(item => item.ObjectId == objectId || item.KeyId == key.Id || item.FoundKeyId == key.Id))
        {
            (stored.KeyId, stored.ProtectedKey, stored.ConfirmedDate) = (key.Id, _repositoryKeyProtector.Protect(key.ToRecoveryText()), isConfirmed ? now : null);
            (stored.UpdateDate, stored.UpdateUserId) = (now, userId);
        }
    }

    /// <summary>A confirmed key MatBu has, whether a target uses it or it was kept from one that is gone; null when it has none with this id.</summary>
    public RepositoryKey? FindConfirmedKey(AppData data, string keyId) =>
        data.TargetKeys.Where(item => item.KeyId == keyId && item.ConfirmedDate is not null).Select(UnprotectTargetKey).FirstOrDefault(key => key is not null);

    /// <summary>Null when MatBu has none, or when the keys of this MatBu are not the ones it was written with (a database that was moved without them).</summary>
    public RepositoryKey? UnprotectTargetKey(TargetKey stored)
    {
        if (!stored.HasKey) return null;
        try { return RepositoryKey.Parse(_repositoryKeyProtector.Unprotect(stored.ProtectedKey)); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }

    public string ProtectTimeMachineHash(string hash) => _timeMachineProtector.Protect(hash);

    /// <summary>Null when the keys of this MatBu are not the ones it was written with (a database that was moved without them).</summary>
    public string? UnprotectTimeMachineHash(string value)
    {
        try { return _timeMachineProtector.Unprotect(value); }
        catch (CryptographicException) { return null; }
    }

    public void SetInstanceToken(AppData data, long instanceId, string token)
    {
        var instance = data.Instances.FirstOrDefault(x => x.Id == instanceId);
        if (instance is not null) instance.ProtectedToken = string.IsNullOrWhiteSpace(token) ? "" : _instanceTokenProtector.Protect(token);
    }

    public string? GetInstanceToken(long instanceId)
    {
        var instance = WithDatabase(db => db.Instances.AsNoTracking().FirstOrDefault(x => x.Id == instanceId));
        return instance is null ? null : UnprotectInstanceToken(instance);
    }

    private string? UnprotectInstanceToken(MatBuInstance instance)
    {
        if (string.IsNullOrWhiteSpace(instance.ProtectedToken)) return null;
        try { return _instanceTokenProtector.Unprotect(instance.ProtectedToken); }
        catch (CryptographicException) { return null; }
    }

    public (string Username, string Password)? GetSmbCredential(long objectId)
    {
        var credential = WithDatabase(db => db.SmbCredentials.AsNoTracking().FirstOrDefault(x => x.ObjectId == objectId));
        if (credential is null) return null;
        try { return (credential.Username, _credentialProtector.Unprotect(credential.ProtectedPassword)); }
        catch (CryptographicException) { return null; }
    }

    /// <summary>The names of the objects whose password and of the Secondaries whose token cannot be decrypted any more, because the key is lost.</summary>
    public (IReadOnlyList<string> Objects, IReadOnlyList<string> Secondaries) UnreadableSecrets()
    {
        var (credentials, objects, secondaries) = Query(data => (data.SmbCredentials.ToList(), data.Objects.ToList(), data.Instances.Where(item => item.Role == InstanceRole.Secondary).ToList()));
        var lost = credentials.Where(item => GetSmbCredential(item.ObjectId) is null).Select(item => item.ObjectId).ToHashSet();
        return ([.. objects.Where(item => lost.Contains(item.Id)).Select(item => item.Name)],
            [.. secondaries.Where(item => !string.IsNullOrWhiteSpace(item.ProtectedToken) && UnprotectInstanceToken(item) is null).Select(item => item.Name)]);
    }

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 120_000, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256$120000${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string encoded)
    {
        var parts = encoded.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations)) return false;
        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    private void ImportOrSeed(MatBuDbContext db)
    {
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        jsonOptions.Converters.Add(new JsonStringEnumConverter());
        var data = File.Exists(_legacyPath)
            ? JsonSerializer.Deserialize<AppData>(File.ReadAllText(_legacyPath), jsonOptions)
            : null;
        if (data is null)
            data = Seed();
        else if (data.Users.Count == 0)
            data.Users.Add(Seed().Users[0]);
        else if (data.Users[0].PasswordHash == "local")
            data.Users[0].PasswordHash = HashPassword("admin");
        if (data.Instances.Count == 0) data.Instances.Add(new MatBuInstance { Id = 1, Name = "Primary", Role = InstanceRole.Primary, Status = InstanceStatus.Online, CreateDate = DateTimeOffset.UtcNow, UpdateDate = DateTimeOffset.UtcNow });
        db.Instances.AddRange(data.Instances);
        db.Objects.AddRange(data.Objects);
        db.Tasks.AddRange(data.Tasks);
        db.JobLabels.AddRange(data.JobLabels);
        db.BackupTaskLabels.AddRange(data.BackupTaskLabels);
        db.Users.AddRange(data.Users);
        db.UserSessions.AddRange(data.UserSessions);
        db.SmbCredentials.AddRange(data.SmbCredentials);
        db.TransferJobs.AddRange(data.TransferJobs);
        db.JobSteps.AddRange(data.JobSteps);
        db.SecondaryCommands.AddRange(data.SecondaryCommands);
        db.BackupSnapshots.AddRange(data.BackupSnapshots);
        db.BackupFiles.AddRange(data.BackupFiles);
        db.BackupFileChunks.AddRange(data.BackupFileChunks);
        db.BackupChunks.AddRange(data.BackupChunks);
        db.TransferChunks.AddRange(data.TransferChunks);
        db.SaveChanges();
    }

    /// <summary>The test account of every Mat app on a developer machine.</summary>
    public const string TestAccountUserName = "admin@example.com";
    public const string TestAccountPassword = "Start12345";

    /// <summary>
    /// Adds the test account (an administrator) when it does not exist yet; an existing one keeps its password and role. Only a local build or
    /// Development calls this, never a release or nightly image.
    /// </summary>
    public void EnsureTestAccount() => Update(data =>
    {
        if (data.Users.Any(user => user.UserName.Equals(TestAccountUserName, StringComparison.OrdinalIgnoreCase))) return;
        var now = DateTimeOffset.UtcNow;
        data.Users.Add(new AppUser
        {
            Id = NextId(data.Users.Select(user => user.Id)),
            UserName = TestAccountUserName,
            PasswordHash = HashPassword(TestAccountPassword),
            Role = UserRole.Admin,
            CreateDate = now,
            UpdateDate = now,
        });
    });

    /// <summary>The variable whose value is the password of the seeded administrator <c>admin</c> (a headless install: Mattiverse sets a generated value).</summary>
    public const string AdminPasswordVariable = "MATBU_ADMIN_PASSWORD";

    /// <summary>
    /// The password the administrator of a fresh installation gets: the value of <c>MATBU_ADMIN_PASSWORD</c>, else <c>admin</c> as before.
    /// It is used only while there is no user; the password of an existing account is never changed from here.
    /// </summary>
    public static string SeedAdminPassword()
        => Environment.GetEnvironmentVariable(AdminPasswordVariable) is { } value && !string.IsNullOrWhiteSpace(value) ? value : "admin";

    private static AppData Seed()
    {
        var now = DateTimeOffset.UtcNow;
        return new AppData
        {
            Instances = [new MatBuInstance { Id = 1, Name = "Primary", Role = InstanceRole.Primary, Status = InstanceStatus.Online, CreateDate = now, UpdateDate = now }],
            Users = [new AppUser { Id = 1, UserName = "admin", PasswordHash = HashPassword(SeedAdminPassword()), Role = UserRole.Admin, CreateDate = now, UpdateDate = now }]
        };
    }
}
