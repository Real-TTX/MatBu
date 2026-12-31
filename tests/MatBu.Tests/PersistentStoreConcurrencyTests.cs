using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace MatBu.Tests;

public sealed class PersistentStoreConcurrencyTests
{
    [Fact]
    public void NextId_DoesNotReuseDeletedHighestId()
    {
        var directory = Path.Combine(Path.GetTempPath(), "matbu-id-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new PersistentStore(new TestHostEnvironment(directory));
            var first = store.NextId([1, 2]);
            var afterDeletion = store.NextId([1]);

            Assert.True(afterDeletion > first);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SecondaryCommandPayload_IsProtectedAtRestAndCanBeUnprotected()
    {
        var directory = Path.Combine(Path.GetTempPath(), "matbu-command-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new PersistentStore(new TestHostEnvironment(directory));
            var json = "{\"secret\":\"sensitive-token\"}";
            var protectedValue = store.ProtectSecondaryCommandPayload(json);

            Assert.StartsWith("protected:v1:", protectedValue);
            Assert.DoesNotContain("sensitive-token", protectedValue);
            Assert.Equal(json, store.UnprotectSecondaryCommandPayload(protectedValue));
            Assert.Equal(json, store.UnprotectSecondaryCommandPayload(json));

            var commands = new SecondaryCommandService(store);
            var commandId = commands.Queue(1, SecondaryCommandKind.ObjectTest, "transfer-1", new { Secret = "queued-sensitive-token" });
            var storedPayload = store.Read().SecondaryCommands.Single(command => command.Id == commandId).PayloadJson;
            Assert.StartsWith("protected:v1:", storedPayload);
            Assert.DoesNotContain("queued-sensitive-token", storedPayload);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SecondaryInstanceToken_IsProtectedAtRestAndCanBeRecoveredForCompose()
    {
        var directory = Path.Combine(Path.GetTempPath(), "matbu-instance-token-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new PersistentStore(new TestHostEnvironment(directory));
            const string token = "secondary-sensitive-token";
            store.Update(data =>
            {
                data.Instances.Add(new MatBuInstance
                {
                    Id = 2,
                    Name = "Remote",
                    Role = InstanceRole.Secondary,
                    Endpoint = "https://backup.example.de",
                    CreateDate = DateTimeOffset.UtcNow,
                    UpdateDate = DateTimeOffset.UtcNow
                });
                store.SetInstanceToken(data, 2, token);
            });

            var stored = store.Read().Instances.Single(instance => instance.Id == 2).ProtectedToken;
            Assert.NotEqual(token, stored);
            Assert.DoesNotContain(token, stored);
            Assert.Equal(token, store.GetInstanceToken(2));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void SecondaryProgress_StoresIndependentPipelineCounters()
    {
        var directory = Path.Combine(Path.GetTempPath(), "matbu-pipeline-progress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = new PersistentStore(new TestHostEnvironment(directory));
            const string token = "pipeline-secondary-token";
            const string transferId = "pipeline-transfer";
            store.Update(data =>
            {
                data.Instances.Add(new MatBuInstance
                {
                    Id = 2,
                    Name = "Secondary",
                    Role = InstanceRole.Secondary,
                    Enabled = true,
                    CreateDate = DateTimeOffset.UtcNow,
                    UpdateDate = DateTimeOffset.UtcNow
                });
                store.SetInstanceToken(data, 2, token);
                data.TransferJobs.Add(new TransferJob
                {
                    Id = 77,
                    TaskId = 1,
                    TransferId = transferId,
                    State = "Running",
                    CreateDate = DateTimeOffset.UtcNow,
                    UpdateDate = DateTimeOffset.UtcNow
                });
            });

            var commands = new SecondaryCommandService(store);
            var commandId = commands.Queue(2, SecondaryCommandKind.ExportSource, transferId, new { });
            var changed = commands.UpdateProgress(token, commandId, new SecondaryCommandProgress(
                8_000,
                12_000,
                800,
                "pipeline",
                BytesRead: 10_000,
                BytesWritten: 6_000,
                ReadSpeedBytesPerSecond: 1_000,
                WriteSpeedBytesPerSecond: 600));

            Assert.True(changed);
            var job = store.Read().TransferJobs.Single(item => item.Id == 77);
            Assert.Equal(10_000, job.BytesRead);
            Assert.Equal(8_000, job.BytesTransferred);
            Assert.Equal(6_000, job.BytesWritten);
            Assert.Equal(1_000, job.ReadSpeedBytesPerSecond);
            Assert.Equal(800, job.SpeedBytesPerSecond);
            Assert.Equal(600, job.WriteSpeedBytesPerSecond);

            // Progress is contact: a Secondary busy with a long command does not poll, and must not look disconnected meanwhile.
            var secondary = store.Read().Instances.Single(item => item.Id == 2);
            Assert.Equal(InstanceStatus.Online, secondary.Status);
            Assert.NotNull(secondary.LastSeenDate);
            Assert.True(DateTimeOffset.UtcNow - secondary.LastSeenDate!.Value < TimeSpan.FromMinutes(1));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentFirstStartSeedsDatabaseOnlyOnce()
    {
        var directory = Path.Combine(Path.GetTempPath(), "matbu-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var previous = Environment.GetEnvironmentVariable("MATBU_DATA_PATH");
        Environment.SetEnvironmentVariable("MATBU_DATA_PATH", null);
        try
        {
            var environment = new TestHostEnvironment(directory);
            var stores = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => new PersistentStore(environment))));
            var data = stores[0].Read();
            Assert.Single(data.Instances, item => item.Id == 1 && item.Name == "Primary");
            Assert.Single(data.Users, item => item.UserName == "admin");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MATBU_DATA_PATH", previous);
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>What the tables of an earlier release do not have yet, newest first: every release that changes them gets a line here.</summary>
    private const string Before31December = "ALTER TABLE BackupTask DROP COLUMN StartsAtSource; ALTER TABLE BackupTask DROP COLUMN WarnAfterDays; ALTER TABLE BackupTask DROP COLUMN QuietSinceDate; ALTER TABLE BackupTask DROP COLUMN OverdueDate; ALTER TABLE BackupTask DROP COLUMN LimitBytes; ALTER TABLE ProxmoxAccess DROP COLUMN SourceObjectId; ALTER TABLE TimeMachineAccess DROP COLUMN SourceObjectId;";
    private const string Before28December = Before31December + "ALTER TABLE MatBuInstance DROP COLUMN LimitFromSiteMbit; ALTER TABLE MatBuInstance DROP COLUMN LimitToSiteMbit; ALTER TABLE MatBuInstance DROP COLUMN LimitFrom; ALTER TABLE MatBuInstance DROP COLUMN LimitUntil; ALTER TABLE MatBuInstance DROP COLUMN LimitOnWeekends;";
    private const string Before23December = Before28December + "ALTER TABLE BackupObject DROP COLUMN OwnerUserId; ALTER TABLE BackupTask DROP COLUMN OwnerUserId; ALTER TABLE TransferJob DROP COLUMN OwnerUserId; DROP TABLE DesktopProfile; DROP TABLE DesktopDevice;";
    private const string Before22December = Before23December + "ALTER TABLE BackupTask DROP COLUMN KeepAtLeast; ALTER TABLE BackupTask DROP COLUMN RetentionHold; ALTER TABLE BackupTask DROP COLUMN CopyTargetId; ALTER TABLE BackupTask DROP COLUMN CopyRetention; ALTER TABLE TransferJob DROP COLUMN WarningCount; ALTER TABLE MatBuInstance DROP COLUMN Version; ALTER TABLE MatBuInstance DROP COLUMN Capabilities; ALTER TABLE MatBuInstance DROP COLUMN TimeMachinePort; DROP TABLE Repository; DROP TABLE ProxmoxAccess; DROP TABLE TimeMachineAccess;";

    [Theory]
    [InlineData(Before31December), InlineData(Before28December), InlineData(Before23December), InlineData(Before22December)]
    public void AnOlderDatabaseIsCopiedOnceBeforeItsTablesChange(string without)
    {
        var directory = Path.Combine(Path.GetTempPath(), "matbu-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var previous = Environment.GetEnvironmentVariable("MATBU_DATA_PATH");
        Environment.SetEnvironmentVariable("MATBU_DATA_PATH", null);
        try
        {
            var environment = new TestHostEnvironment(directory);
            new PersistentStore(environment).Update(data => data.Tasks.Add(new BackupTask { Id = 77, Name = "Alt", Method = BackupMethod.ReverseIncremental }));
            SqliteConnection.ClearAllPools();
            var file = Assert.Single(Directory.GetFiles(directory, "*.db", SearchOption.AllDirectories));
            using (var connection = new SqliteConnection("Data Source=" + file))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = without + "DROP TABLE TargetKey;";
                command.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            for (var start = 0; start < 2; start++)
            {
                var data = new PersistentStore(environment).Read();
                var task = Assert.Single(data.Tasks, item => item.Id == 77);
                Assert.Equal((1, false, BackupMethod.ReverseIncremental, false), (task.KeepAtLeast, task.RetentionHold, task.Method, task.StartsAtSource));
                Assert.Empty(data.Repositories);
                Assert.Empty(data.ProxmoxAccesses);
                Assert.Empty(data.TimeMachineAccesses);
                Assert.Empty(data.DesktopProfiles);
                Assert.Empty(data.DesktopDevices);
                Assert.Empty(data.TargetKeys);
                Assert.All(data.Objects, item => Assert.Equal(0, item.OwnerUserId));
                Assert.All(data.Instances, item => Assert.Equal(445, item.TimeMachinePort));
                Assert.All(data.Instances, item => Assert.Equal((null, null, "", "", true), (item.LimitFromSiteMbit, item.LimitToSiteMbit, item.LimitFrom, item.LimitUntil, item.LimitOnWeekends)));
                Assert.Single(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(file)!, "db-backups"), "*.db"));
            }

            // The table made just now takes what one of a new database takes: any number of kept keys that belong to no object.
            var store = new PersistentStore(environment);
            RepositoryKey[] keys = [RepositoryKey.Create(), RepositoryKey.Create()];
            store.Update(data => { for (var i = 0; i < keys.Length; i++) store.SetTargetKey(data, i + 1, keys[i], isConfirmed: true, userId: 0); });
            store.Update(data => data.TargetKeys.Clear());
            Assert.Equal(keys.Select(key => key.Id).Order(), store.Read().TargetKeys.Where(item => item.ObjectId == 0).Select(item => item.KeyId).Order());
        }
        finally
        {
            Environment.SetEnvironmentVariable("MATBU_DATA_PATH", previous);
            SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "MatBu.Tests";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);
    }
}
