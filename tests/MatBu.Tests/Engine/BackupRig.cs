using System.Formats.Tar;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MatBu.Tests.Engine;

/// <summary>
/// One backup job on a Primary, run by the real executor: a source folder, a target (a folder or a share) and what the tests ask about them.
/// </summary>
internal sealed class BackupRig : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matbu-engine-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _services;

    public BackupRig(BackupMethod method, ObjectKind targetKind = ObjectKind.LocalFolder, BackupObject? source = null, (string Username, string Password)? sourceCredential = null)
    {
        Source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        _services = MatBuHost.Create(DataPath);
        Store = _services.GetRequiredService<PersistentStore>();
        Target = targetKind == ObjectKind.Smb
            ? new SmbRepository(_services.GetRequiredService<SmbClientService>(), Path.Combine(_root, "share"))
            : new FolderRepository(Path.Combine(_root, "target"));
        Task = new BackupTask { Id = 3, Name = "Prüfjob", SourceId = 1, TargetId = 2, Method = method, ChunkSizeMiB = 4, MaxRetryAttempts = 20 };
        Store.Update(data =>
        {
            var from = source ?? new BackupObject { Kind = ObjectKind.LocalFolder, Location = Source };
            from.Id = 1;
            from.InstanceId = 1;
            from.Name = "Quelle";
            data.Objects.Add(from);
            data.Objects.Add(new BackupObject { Id = 2, InstanceId = 1, Name = "Ziel", Kind = targetKind, Direction = ObjectDirection.Target, Location = Target.Location });
            data.Tasks.Add(Task);
            if (sourceCredential is { } credential) Store.SetSmbCredential(data, 1, credential.Username, credential.Password);
            if (Target.Credential is { } targetCredential) Store.SetSmbCredential(data, 2, targetCredential.Username, targetCredential.Password);
        });
    }

    public string DataPath => Path.Combine(_root, "data");
    public string Source { get; }
    public RepositoryUnderTest Target { get; }
    public PersistentStore Store { get; }
    public BackupTask Task { get; }
    public T Get<T>() where T : notnull => _services.GetRequiredService<T>();
    public string CatalogPath => Path.Combine(DataPath, "repository-catalog", Task.Token);

    /// <summary>The folder of the job on the target, as <see cref="ReverseIncrementalRepositoryService"/> names it.</summary>
    public string RepositoryBase => Get<ReverseIncrementalRepositoryService>().RepositoryRelativeBase(Task);

    public async Task<TransferJob> RunAsync()
    {
        Get<ProxmoxService>().TaskPollInterval = TimeSpan.FromMilliseconds(20);
        await Get<BackupTaskExecutor>().ExecuteAsync(Task, CancellationToken.None);
        return Store.ReadOverview().TransferJobs.OrderByDescending(job => job.Id).First();
    }

    public async Task<TransferJob> RunSuccessfullyAsync()
    {
        var job = await RunAsync();
        Assert.True(job.State == "Completed", $"{job.State}: {job.Error}");
        return job;
    }

    /// <summary>A run that ends with an error; the next one scans the source again (as after a cancel, or when the cache was cleared).</summary>
    public async Task<TransferJob> RunIntoErrorAsync(string expectedError, bool continueSameTransfer)
    {
        var job = await RunAsync();
        Assert.Equal("Fehler", job.State);
        Assert.Contains(expectedError, job.Error);
        Directory.Delete(Path.Combine(DataPath, "transfer-cache", "incremental", job.TransferId), recursive: true);
        if (!continueSameTransfer) Store.UpdateJob(job.Id, current => current.State = "Abgebrochen");
        return job;
    }

    public void Write(string relativePath, byte[] content)
    {
        var path = Path.Combine(Source, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    public void Remove(string relativePath) => File.Delete(Path.Combine(Source, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>What the source holds now, to be compared with a restored version later.</summary>
    public SortedDictionary<string, byte[]> SourceContent() => ReadFolder(Source);

    /// <summary>All files of a version, through the archive a restore works with; never an archive of an earlier call.</summary>
    public async Task<SortedDictionary<string, byte[]>> RestoreAsync(TransferJob job)
    {
        var cache = Path.Combine(DataPath, "transfer-cache", "restore");
        if (Directory.Exists(cache)) Directory.Delete(cache, recursive: true);
        return ReadArchive(await Get<RestoreArchiveService>().EnsureArchiveAvailableAsync(Store.FindJob(job.Id)!, CancellationToken.None));
    }

    public static SortedDictionary<string, byte[]> ReadArchive(string archive)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        using var input = File.OpenRead(archive);
        using var reader = new TarReader(input);
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
            using var content = new MemoryStream();
            entry.DataStream?.CopyTo(content);
            files.Add(entry.Name, content.ToArray());
        }
        return files;
    }

    /// <summary>Compares every file byte for byte and names the first difference.</summary>
    public static void AssertSame(SortedDictionary<string, byte[]> expected, SortedDictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys, actual.Keys);
        foreach (var (path, content) in expected) Assert.True(content.AsSpan().SequenceEqual(actual[path]), $"'{path}' differs");
    }

    public static SortedDictionary<string, byte[]> ReadFolder(string folder)
    {
        var files = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        if (!Directory.Exists(folder)) return files;
        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            files.Add(Path.GetRelativePath(folder, path).Replace('\\', '/'), File.ReadAllBytes(path));
        return files;
    }

    public void Dispose()
    {
        Target.Dispose();
        _services.Dispose();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }
}

/// <summary>The target of a job, for the tests that look into it or change it behind the back of MatBu.</summary>
internal abstract class RepositoryUnderTest : IDisposable
{
    public abstract string Location { get; }
    public virtual (string Username, string Password)? Credential => null;
    public abstract Task WriteAsync(string relativePath, byte[] content);
    public abstract Task DeleteAsync(string relativePath);
    public abstract Task<byte[]?> ReadAsync(string relativePath);
    public abstract Task<IReadOnlyList<(string Name, bool IsDirectory)>> ListAsync(string relativeFolder);

    /// <summary>All files below a folder, relative to it.</summary>
    public async Task<List<string>> FilesBelowAsync(string relativeFolder)
    {
        var files = new List<string>();
        foreach (var (name, isDirectory) in await ListAsync(relativeFolder))
        {
            if (!isDirectory) files.Add(name);
            else files.AddRange((await FilesBelowAsync($"{relativeFolder}/{name}")).Select(file => $"{name}/{file}"));
        }
        return [.. files.Order(StringComparer.Ordinal)];
    }

    public virtual void Dispose() { }
}

internal sealed class FolderRepository(string root) : RepositoryUnderTest
{
    public override string Location => root;
    private string PathOf(string relativePath) => Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));

    public override Task WriteAsync(string relativePath, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(relativePath))!);
        File.WriteAllBytes(PathOf(relativePath), content);
        return Task.CompletedTask;
    }

    public override Task DeleteAsync(string relativePath) { File.Delete(PathOf(relativePath)); return Task.CompletedTask; }
    public override Task<byte[]?> ReadAsync(string relativePath) => Task.FromResult(File.Exists(PathOf(relativePath)) ? File.ReadAllBytes(PathOf(relativePath)) : null);
    public override Task<IReadOnlyList<(string Name, bool IsDirectory)>> ListAsync(string relativeFolder) => Task.FromResult<IReadOnlyList<(string, bool)>>(
        Directory.Exists(PathOf(relativeFolder)) ? Directory.EnumerateFileSystemEntries(PathOf(relativeFolder)).Select(path => (Path.GetFileName(path), Directory.Exists(path))).ToList() : []);
}
