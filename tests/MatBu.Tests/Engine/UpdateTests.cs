using System.IO.Compression;
using System.Text.Json.Nodes;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MatBu.Tests.Engine;

/// <summary>
/// The new version starts on what MatBu 0.7.48 has left: its database, what it kept about its repository, and the repository. There are two runs of a deduplicating job, a job
/// with an older method that has a version at "/srv/archiv", and an access for a Mac there.
/// </summary>
public sealed class UpdateTests : IDisposable
{
    private const long Source = 1, Target = 2, Job = 3;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-update-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;

    public UpdateTests()
    {
        ZipFile.ExtractToDirectory(Path.Combine(AppContext.BaseDirectory, "Engine", "Fixtures", "matbu-0.7.48.zip"), _root);
        Write("brief.txt", "Hallo aus 0.7.48"u8.ToArray());
        Write("Ordner/zahlen.bin", [.. Enumerable.Range(0, 60000).Select(value => (byte)(value * 7 + (value >> 8)))]);
        Write("neu.txt", "zweite Fassung"u8.ToArray());
        // The folders of this test are elsewhere.
        var places = Path.Combine(_root, "data", "repositories", "places.json");
        var known = JsonNode.Parse(File.ReadAllText(places))!.AsObject().Single().Value!.DeepClone();
        known["location"] = Path.Combine(_root, "target");
        File.WriteAllText(places, new JsonObject { [RepositoryHost.KeyOf(new RepositoryTarget { Kind = ObjectKind.LocalFolder, Location = Path.Combine(_root, "target") })] = known }.ToJsonString());
        _services = MatBuHost.Create(Path.Combine(_root, "data"));
    }

    private PersistentStore Store => _services.GetRequiredService<PersistentStore>();
    private Biz Admin => new(Store, Store.Read().Users.First(user => user.Role == UserRole.Admin), _services);

    private void Write(string path, byte[] content)
    {
        var file = Path.Combine(_root, "source", path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
    }

    private async Task<TransferJob> RunAsync(long jobId)
    {
        await _services.GetRequiredService<BackupTaskExecutor>().ExecuteAsync(Store.Query(data => data.Tasks.First(item => item.Id == jobId)), CancellationToken.None);
        var job = Store.ReadOverview().TransferJobs.Where(item => item.TaskId == jobId).MaxBy(item => item.Id)!;
        Assert.True(job.State == "Completed", $"{job.State}: {job.Error}");
        return job;
    }

    [Fact]
    public async Task What_0_7_48_has_left_goes_on_and_a_target_beside_it_can_be_encrypted()
    {
        var data = Store.Read();
        // The access of the Mac has become an object with a job, and the Mac signs in as before.
        Assert.Equal(["Prüfjob", "Archivieren", "lisa"], data.Tasks.OrderBy(item => item.Id).Select(item => item.Name));
        var mac = data.Tasks.Single(item => item.Name == "lisa");
        Assert.Equal((true, BackupMethod.TimeMachine, data.TimeMachineAccesses.Single().SourceObjectId, data.TimeMachineAccesses.Single().LimitBytes), (mac.StartsAtSource, mac.Method, mac.SourceId, mac.LimitBytes));
        Assert.Equal(ObjectKind.Mac, data.Objects.Single(item => item.Id == mac.SourceId).Kind);
        Assert.Equal((3, 2, "lisa"), (data.TransferJobs.Count, data.BackupSnapshots.Count, Assert.Single(data.TimeMachineAccesses).Name));
        Assert.Empty(data.TargetKeys);
        // The sites got columns for their limits, so the database was copied before; and nothing is limited.
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "data", "db-backups"), "*.db"));
        Assert.All(data.Instances, item => Assert.Equal((null, null), (item.LimitFromSiteMbit, item.LimitToSiteMbit)));
        // Where there is something it stays as it is.
        Assert.All(BackupObjectLogic.List(Admin), row => Assert.False(row.Object.IsEncrypted));
        var archive = data.Objects.First(item => item.Name == "Archiv");
        foreach (var id in new[] { Target, archive.Id }) Assert.False(BackupObjectLogic.Get(Admin, id)!.CanChangeEncryption);
        Assert.Contains("Hier liegen schon Sicherungen", Assert.Throws<BizException>(() => BackupObjectLogic.Save(Admin, archive.Id, new BackupObjectInput("Archiv", ObjectKind.LocalFolder, ObjectDirection.Target, archive.Location, "", 1, null, null, true))).Message);
        BackupObjectLogic.Save(Admin, archive.Id, new BackupObjectInput("Archiv 2", ObjectKind.LocalFolder, ObjectDirection.Target, archive.Location, "", 1, null, null));

        Store.Update(current =>
        {
            current.Objects.First(item => item.Id == Source).Location = Path.Combine(_root, "source");
            current.Objects.First(item => item.Id == Target).Location = Path.Combine(_root, "target");
        });
        var first = Store.ReadOverview().TransferJobs.Where(item => item.TaskId == Job).MinBy(item => item.Id)!;
        var restores = _services.GetRequiredService<RepositoryRestoreService>();
        var file = await restores.OpenFileAsync(first, "brief.txt", 0, default);
        using (var reader = new StreamReader(file.Stream)) Assert.Equal("Hallo aus 0.7.48", await reader.ReadToEndAsync());

        // Nothing has changed, so nothing is written but the version.
        var third = await RunAsync(Job);
        Assert.InRange(third.StoredBytes, 0, 2000);
        Assert.Equal(3, Store.Read().BackupSnapshots.Count(item => item.Method == BackupMethod.Deduplicated));
        Assert.Single(Directory.GetDirectories(Path.Combine(_root, "data", "repositories")));

        // A new target for the same source, encrypted from the start.
        var encrypted = BackupObjectLogic.Save(Admin, null, new BackupObjectInput("Außer Haus", ObjectKind.LocalFolder, ObjectDirection.Target, Directory.CreateDirectory(Path.Combine(_root, "außer Haus")).FullName, "", 1, null, null, true));
        RepositoryLogic.ConfirmKey(Admin, encrypted, RepositoryLogic.ReadKey(Admin, encrypted).Id, isKept: true);
        Store.Update(current => current.Tasks.Add(new BackupTask { Id = 200, Name = "Außer Haus", SourceId = Source, TargetId = encrypted, Method = BackupMethod.Deduplicated, ChunkSizeMiB = 4 }));
        var version = await RunAsync(200);
        file = await restores.OpenFileAsync(version, "neu.txt", 0, default);
        using (var reader = new StreamReader(file.Stream)) Assert.Equal("zweite Fassung", await reader.ReadToEndAsync());
        await RunAsync(Job);
    }

    public void Dispose()
    {
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
