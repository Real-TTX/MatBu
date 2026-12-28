using MatBu.Services.Repository;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>A clock the test moves.</summary>
internal sealed class TestClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 22, 1, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan time) => _now += time;
}

/// <summary>A repository in a temporary folder with helpers to write versions of a few files and to read them back completely.</summary>
internal sealed class RepositoryFixture : IAsyncDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "matbu-repository-" + Guid.NewGuid().ToString("N"));
    public string Target => Path.Combine(Root, "target");
    public string Folder => Path.Combine(Target, "MatBu", "repository");
    public string DataFolder { get; set; }
    public TestClock Clock { get; } = new();
    public RepositoryEngine Engine { get; private set; } = null!;
    public Func<IRepositoryStorage, IRepositoryStorage> Wrap { get; set; } = storage => storage;
    public PackMemory PackMemory { get; set; } = PackMemory.Shared;
    /// <summary>Makes the repository an encrypted one.</summary>
    public RepositoryKey? Key { get; set; }
    public LocalSeal? Seal => Key is null ? null : new LocalSeal(Key);
    /// <summary>MATBU_TEST_ENCRYPTED=1 runs every test with an encrypted repository; only those that look into the files of the target fail then.</summary>
    private static readonly bool IsAlwaysEncrypted = Environment.GetEnvironmentVariable("MATBU_TEST_ENCRYPTED") == "1";

    private RepositoryFixture() => DataFolder = Path.Combine(Root, "data");

    public static async Task<RepositoryFixture> CreateAsync(Func<IRepositoryStorage, IRepositoryStorage>? wrap = null, RepositoryKey? key = null)
    {
        var fixture = new RepositoryFixture { Wrap = wrap ?? (storage => storage), Key = key ?? (IsAlwaysEncrypted ? RepositoryKey.Create() : null) };
        Directory.CreateDirectory(fixture.Target);
        await RepositoryEngine.CreateAsync(new LocalRepositoryStorage(fixture.Target), "Test", fixture.Clock.GetUtcNow(), CancellationToken.None, fixture.Key);
        await fixture.OpenAsync();
        return fixture;
    }

    public async Task<RepositoryEngine> OpenAsync(string instance = "instance-a", bool takeOver = false, string? dataFolder = null)
    {
        var storage = Wrap(new LocalRepositoryStorage(Target));
        var description = await RepositoryEngine.DescribeAsync(storage, CancellationToken.None);
        return Engine = await RepositoryEngine.OpenAsync(storage, description!, new RepositoryOptions
        {
            DataFolder = dataFolder ?? DataFolder,
            InstanceId = instance,
            InstanceName = instance,
            TakeOver = takeOver,
            Key = Key,
            Clock = Clock,
            PackMemory = PackMemory,
            FirstRetryDelay = TimeSpan.FromMilliseconds(1),
            Patience = TimeSpan.FromSeconds(1)
        }, NullLogger.Instance, CancellationToken.None);
    }

    public async Task ReopenAsync()
    {
        await Engine.DisposeAsync();
        await OpenAsync();
    }

    public Task<SnapshotInfo> SaveAsync(IReadOnlyDictionary<string, byte[]> files, string group = "task/a", string? run = null) => SaveAsync(Engine, files, group, run);

    /// <summary>Writes a version with these files, in the way a backup does: ask, send what is missing, commit.</summary>
    public static async Task<SnapshotInfo> SaveAsync(RepositoryEngine engine, IReadOnlyDictionary<string, byte[]> files, string group = "task/a", string? run = null)
    {
        run ??= Guid.NewGuid().ToString("N");
        await using var session = await engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = run }, CancellationToken.None);
        return await SaveAsync(session, files, group, run);
    }

    public static async Task<SnapshotInfo> SaveAsync(IRepositorySession session, IReadOnlyDictionary<string, byte[]> files, string group, string run)
    {
        var writer = new ManifestWriter(async (chunk, token) => await session.PutAsync([chunk], token));
        foreach (var (path, content) in files.OrderBy(file => ManifestOrder.Split(file.Key).Folder, Comparer<string>.Create(ManifestOrder.CompareFolders)).ThenBy(file => ManifestOrder.Split(file.Key).Name, StringComparer.Ordinal))
        {
            var refs = new List<ChunkRef>();
            foreach (var part in Cut(content))
            {
                var id = ChunkId.Of(part.Span);
                if ((await session.MissingAsync([id], CancellationToken.None))[0]) await session.PutAsync([ChunkCodec.Encode(id, ChunkKind.Data, part)], CancellationToken.None);
                refs.Add(new ChunkRef(id, part.Length));
            }
            var (folder, name) = ManifestOrder.Split(path);
            await writer.AddAsync(new ManifestEntry { Folder = folder, Name = name, Size = content.Length, Content = refs }, CancellationToken.None);
        }
        await writer.FinishAsync(CancellationToken.None);
        return await session.CommitAsync(new SnapshotDocument
        {
            Group = group,
            RunId = run,
            Manifest = writer.Finished,
            Stats = new SnapshotStats { Files = files.Count, Bytes = files.Values.Sum(content => (long)content.Length) }
        }, CancellationToken.None);
    }

    public static IEnumerable<ReadOnlyMemory<byte>> Cut(byte[] content)
    {
        for (var start = 0; start < content.Length;)
        {
            var length = FastCdc.FindCut(content.AsSpan(start), isEnd: true);
            yield return content.AsMemory(start, length);
            start += length;
        }
    }

    public Task<Dictionary<string, byte[]>> ReadAsync(string snapshotId) => ReadAsync(Engine, snapshotId);

    /// <summary>Reads every file of a version and checks every block.</summary>
    public static async Task<Dictionary<string, byte[]>> ReadAsync(RepositoryEngine engine, string snapshotId)
    {
        await using var session = await engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = snapshotId }, CancellationToken.None);
        var snapshot = await session.GetSnapshotAsync(snapshotId, CancellationToken.None) ?? throw new InvalidOperationException("No such version.");
        var files = new Dictionary<string, byte[]>();
        foreach (var part in snapshot.Manifest)
        {
            var manifest = ChunkCodec.Decode((await session.ReadAsync([part.Id], CancellationToken.None))[0]);
            foreach (var entry in ManifestCodec.Read(manifest.Span))
            {
                using var content = new MemoryStream();
                var ids = entry.Content.Select(chunk => chunk.Id).ToList();
                while (ids.Count > 0)
                {
                    var chunks = await session.ReadAsync(ids, CancellationToken.None);
                    foreach (var chunk in chunks) content.Write(ChunkCodec.Decode(chunk).Span);
                    ids.RemoveRange(0, chunks.Count);
                }
                files[entry.Path] = content.ToArray();
            }
        }
        return files;
    }

    public static byte[] Random(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    public string[] PackFiles() => Directory.Exists(Path.Combine(Folder, "packs")) ? Directory.GetFiles(Path.Combine(Folder, "packs"), "*.pack", SearchOption.AllDirectories) : [];
    public string[] SnapshotFiles() => Directory.GetFiles(Path.Combine(Folder, "snapshots"), "*.json");

    public async Task<MaintenanceResult> MaintainAsync(MaintenanceRequest request)
    {
        await using var session = await Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, CancellationToken.None);
        return await session.MaintainAsync(request, CancellationToken.None);
    }

    public async Task<IReadOnlyList<SnapshotInfo>> VersionsAsync(string? group = null)
    {
        await using var session = await Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Manage }, CancellationToken.None);
        return await session.ListSnapshotsAsync(group, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
