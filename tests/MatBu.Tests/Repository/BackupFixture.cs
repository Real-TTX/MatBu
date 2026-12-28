using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using MatBu.Services.Repository;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatBu.Tests.Repository;

/// <summary>The clock of this computer, shifted. On Linux nobody can set the change time of a file back, so files a test has just written look as if they were changed during the run; with a run that seems to happen later they do not.</summary>
internal sealed class ShiftedClock(TimeSpan shift) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + shift;
}

/// <summary>A repository, a folder to back up and one to restore to, and what a job needs to do both.</summary>
internal sealed class BackupFixture : IAsyncDisposable
{
    public RepositoryFixture Repository { get; private init; } = null!;
    public string Source => Path.Combine(Repository.Root, "source");
    public string Restored => Path.Combine(Repository.Root, "restored");
    public string State => Path.Combine(Repository.Root, "state");
    public string Work => Path.Combine(Repository.Root, "work");
    public MetadataCache Cache { get; set; } = null!;
    public SnapshotBuilderLimits Limits { get; set; } = new() { Clock = new ShiftedClock(TimeSpan.FromHours(1)) };
    public int FullReadRuns { get; set; }
    public TimeSpan CheckpointInterval { get; set; } = TimeSpan.FromMinutes(1);
    public TestSession LastSession { get; private set; } = null!;

    public static async Task<BackupFixture> CreateAsync(RepositoryKey? key = null)
    {
        var repository = await RepositoryFixture.CreateAsync(key: key);
        var fixture = new BackupFixture { Repository = repository, Cache = new MetadataCaches(Path.Combine(repository.Root, "cache")).For(repository.Seal) };
        Directory.CreateDirectory(fixture.Source);
        Directory.CreateDirectory(fixture.Work);
        return fixture;
    }

    public LocalFolderSource LocalSource(params string[] selection) => new(Source, selection, new SnapshotSourceInfo { Kind = "local", Location = Source, Selection = selection });

    /// <summary>One attempt of a run: a session of its own, like after a restart of MatBu.</summary>
    public async Task<SnapshotBuildResult> BackupAsync(ISnapshotSource? source = null, string? run = null, Action<TestSession>? setUp = null, string group = "task/a", IProgress<SnapshotProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        run ??= Guid.NewGuid().ToString("N");
        await using var ownSource = source is null ? LocalSource() : null;
        await using var session = LastSession = new TestSession(await Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = run }, cancellationToken));
        setUp?.Invoke(session);
        var builder = new SnapshotBuilder(NullLogger<SnapshotBuilder>.Instance) { Limits = Limits };
        return await builder.RunAsync(source ?? ownSource!, session, Cache, new SnapshotBuildRequest
        {
            Group = group, RunId = run, StateFolder = State, FullReadRuns = FullReadRuns, CheckpointInterval = CheckpointInterval, Seal = Repository.Seal
        }, progress, cancellationToken);
    }

    public async Task<T> ReadAsync<T>(string snapshotId, Func<SnapshotDocument, RepositoryReader, Task<T>> action, Action<TestSession>? setUp = null)
    {
        await using var session = new TestSession(await Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = snapshotId }, CancellationToken.None));
        setUp?.Invoke(session);
        LastSession = session;
        return await action((await session.GetSnapshotAsync(snapshotId, CancellationToken.None))!, new RepositoryReader(session, Cache));
    }

    public Task<RestoreReport> RestoreAsync(string snapshotId, IRestoreTarget target, IReadOnlyList<string>? selection = null, Action<TestSession>? setUp = null, IProgress<RestoreProgress>? progress = null) => ReadAsync(snapshotId, async (snapshot, reader) =>
    {
        await using (target) return await new VersionRestorer(NullLogger<VersionRestorer>.Instance).RunAsync(snapshot, reader, selection ?? [], target, progress, CancellationToken.None);
    }, setUp);

    public Task<List<ManifestEntry>> EntriesAsync(string snapshotId) => ReadAsync(snapshotId, async (snapshot, reader) =>
    {
        var entries = new List<ManifestEntry>();
        await foreach (var entry in reader.EntriesAsync(snapshot.Manifest)) entries.Add(entry);
        return entries;
    });

    public async Task<ManifestEntry> EntryAsync(string snapshotId, string path) => (await EntriesAsync(snapshotId)).Single(entry => entry.Path == path);
    public async Task<string[]> PathsAsync(string snapshotId) => [.. (await EntriesAsync(snapshotId)).Select(entry => entry.Path)];

    public Task<byte[]> ContentAsync(string snapshotId, string path) => ReadAsync(snapshotId, async (snapshot, reader) =>
    {
        var entry = await reader.FindAsync(snapshot.Manifest, path, CancellationToken.None) ?? throw new InvalidOperationException($"'{path}' is not in the version.");
        using var content = new MemoryStream();
        await foreach (var part in reader.ReadFileAsync(entry)) content.Write(part.Span);
        Assert.Equal(entry.Size, content.Length);
        return content.ToArray();
    });

    /// <summary>A version made of exactly these entries, also ones no source would deliver.</summary>
    public async Task<SnapshotInfo> CommitAsync(params (ManifestEntry Entry, byte[]? Content)[] entries)
    {
        const string group = "task/crafted";
        var run = Guid.NewGuid().ToString("N");
        await using var session = await Repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = group, RunId = run }, CancellationToken.None);
        var writer = new ManifestWriter(async (chunk, token) => await session.PutAsync([chunk], token));
        foreach (var (entry, content) in entries)
        {
            var chunks = new List<ChunkRef>();
            foreach (var part in RepositoryFixture.Cut(content ?? []))
            {
                var id = ChunkId.Of(part.Span);
                if ((await session.MissingAsync([id], CancellationToken.None))[0]) await session.PutAsync([ChunkCodec.Encode(id, ChunkKind.Data, part)], CancellationToken.None);
                chunks.Add(new ChunkRef(id, part.Length));
            }
            await writer.AddAsync(entry with { Size = content?.Length ?? entry.Size, Content = chunks }, CancellationToken.None);
        }
        await writer.FinishAsync(CancellationToken.None);
        return await session.CommitAsync(new SnapshotDocument { Group = group, RunId = run, Manifest = writer.Finished }, CancellationToken.None);
    }

    // ---- Files of this computer ---------------------------------------------------------------------------------------------------

    public static readonly DateTime OldTime = new(2024, 5, 17, 9, 30, 11, DateTimeKind.Utc);

    public string Write(string path, byte[] content, DateTime? time = null) => WriteBelow(Source, path, content, time);
    public string Write(string path, string content) => Write(path, System.Text.Encoding.UTF8.GetBytes(content));

    public static string WriteBelow(string root, string path, byte[] content, DateTime? time = null)
    {
        var file = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
        File.SetLastWriteTimeUtc(file, time ?? OldTime);
        return file;
    }

    public byte[] ReadRestored(string path) => File.ReadAllBytes(Path.Combine(Restored, path));

    public async ValueTask DisposeAsync() => await Repository.DisposeAsync();
}

/// <summary>Counts what a run asks and sends, and can be slow, fail or lie.</summary>
internal sealed class TestSession(IRepositorySession inner) : IRepositorySession
{
    private readonly Lock _gate = new();
    private long _inFlight;
    private int _reads;

    public int Puts { get; private set; }
    public int PutChunks { get; private set; }
    public long PeakInFlight { get; private set; }
    public int KeepAlives { get; private set; }
    public int Flushes { get; private set; }
    public List<ChunkId> Asked { get; } = [];
    public List<ChunkId> Read { get; } = [];
    public int Reads => _reads;
    public bool IsRemote { get; set; }
    public int PreferredPutLength { get; set; } = int.MaxValue;
    /// <summary>The way of the answer.</summary>
    public Func<Task>? DuringRead { get; set; }
    /// <summary>Called with the number of the call, before anything is handed on.</summary>
    public Func<int, Task>? BeforePut { get; set; }
    public Func<Task>? BeforeMissing { get; set; }
    public Action? AfterCommit { get; set; }
    public Action? BeforeMark { get; set; }
    /// <summary>Called with the number of the call.</summary>
    public Action<int>? BeforeRead { get; set; }
    public bool? ParentIntact { get; set; }
    /// <summary>Blocks the repository pretends not to have.</summary>
    public HashSet<ChunkId> Lost { get; } = [];
    /// <summary>Blocks that come back with a wrong content.</summary>
    public HashSet<ChunkId> Damaged { get; } = [];

    public void FailAtPut(int number) => BeforePut = count => count >= number ? throw new RepositoryException("Verbindung verloren") : Task.CompletedTask;

    public SessionInfo Info => ParentIntact is { } isIntact ? inner.Info with { ParentIntact = isIntact } : inner.Info;

    public async Task<bool[]> MissingAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken)
    {
        Assert.InRange(ids.Count, 0, 4096);
        if (BeforeMissing is not null) await BeforeMissing();
        lock (_gate) Asked.AddRange(ids);
        var missing = await inner.MissingAsync(ids, cancellationToken);
        for (var index = 0; index < missing.Length; index++) missing[index] |= Lost.Contains(ids[index]);
        return missing;
    }

    public async Task<long> PutAsync(IReadOnlyList<StoredChunk> chunks, CancellationToken cancellationToken)
    {
        var bytes = chunks.Sum(chunk => (long)chunk.Data.Length);
        int number;
        lock (_gate)
        {
            number = ++Puts;
            PutChunks += chunks.Count;
            _inFlight += bytes;
            PeakInFlight = Math.Max(PeakInFlight, _inFlight);
        }
        try
        {
            if (BeforePut is not null) await BeforePut(number);
            var stored = await inner.PutAsync(chunks, cancellationToken);
            foreach (var chunk in chunks) Lost.Remove(chunk.Id);
            return stored;
        }
        finally { lock (_gate) _inFlight -= bytes; }
    }

    public Task FlushAsync(CancellationToken cancellationToken)
    {
        Flushes++;
        return inner.FlushAsync(cancellationToken);
    }

    public async Task<SnapshotInfo> CommitAsync(SnapshotDocument snapshot, CancellationToken cancellationToken)
    {
        var info = await inner.CommitAsync(snapshot, cancellationToken);
        AfterCommit?.Invoke();
        return info;
    }

    public async Task<IReadOnlyList<StoredChunk>> ReadAsync(IReadOnlyList<ChunkId> ids, CancellationToken cancellationToken)
    {
        lock (_gate) Read.AddRange(ids);
        var number = Interlocked.Increment(ref _reads);
        BeforeRead?.Invoke(number);
        if (DuringRead is not null) await DuringRead().WaitAsync(cancellationToken);
        // As the engine does it: one missing block spoils the whole answer.
        if (ids.Where(Lost.Contains).ToList() is { Count: > 0 } lost) throw new RepositoryDamagedException("Ein Block fehlt.", lost);
        var chunks = await inner.ReadAsync(ids, cancellationToken);
        return [.. chunks.Select(chunk => Damaged.Contains(chunk.Id) ? chunk with { Data = chunk.Data.ToArray().Select((value, index) => index == chunk.Data.Length / 2 ? (byte)~value : value).ToArray() } : chunk)];
    }

    public Task KeepAliveAsync(CancellationToken cancellationToken)
    {
        lock (_gate) KeepAlives++;
        return inner.KeepAliveAsync(cancellationToken);
    }

    public Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string? group, CancellationToken cancellationToken) => inner.ListSnapshotsAsync(group, cancellationToken);
    public Task<IReadOnlyList<string>> ListDeletedSnapshotsAsync(CancellationToken cancellationToken) => inner.ListDeletedSnapshotsAsync(cancellationToken);
    public Task<SnapshotDocument?> GetSnapshotAsync(string snapshotId, CancellationToken cancellationToken) => inner.GetSnapshotAsync(snapshotId, cancellationToken);
    public Task<int> DeleteSnapshotsAsync(IReadOnlyList<string> snapshotIds, CancellationToken cancellationToken) => inner.DeleteSnapshotsAsync(snapshotIds, cancellationToken);
    public Task MarkSnapshotAsync(string snapshotId, string? notes, bool? isProtected, CancellationToken cancellationToken)
    {
        BeforeMark?.Invoke();
        return inner.MarkSnapshotAsync(snapshotId, notes, isProtected, cancellationToken);
    }

    public Task<RepositoryStatus> GetStatusAsync(CancellationToken cancellationToken) => inner.GetStatusAsync(cancellationToken);
    public Task<MaintenanceResult> MaintainAsync(MaintenanceRequest request, CancellationToken cancellationToken) => inner.MaintainAsync(request, cancellationToken);
    public ValueTask DisposeAsync() => inner.DisposeAsync();
}

/// <summary>A source in memory whose entries behave as the test wants: unreadable, changing, gone, endless.</summary>
internal sealed class MemorySource(params string[] selection) : ISnapshotSource, IFolderProbe
{
    public sealed record Held(ManifestEntry Entry, Func<Stream>? Open = null, string? Error = null, string? LateError = null);

    // 2024-05-17: long before every scan.
    public const long Time = 1_715_938_211_000_000_000;
    private readonly Dictionary<string, Held> _items = [];

    public SnapshotSourceInfo Info { get; } = new() { Kind = "memory", Selection = selection };
    public List<string> Opened { get; } = [];
    public bool IsScanned { get; private set; }
    public HashSet<string> EmptyFolders { get; } = [];
    /// <summary>Called when a file is opened, before its content is taken.</summary>
    public Action<string>? OnOpen { get; set; }
    /// <summary>Called for every entry the scan passes.</summary>
    public Func<string, Task>? OnScan { get; set; }

    public Held this[string path]
    {
        get => _items[path];
        set => _items[path] = value;
    }

    public MemorySource Add(string path, byte[] content, long time = Time, long changed = 0, ulong id = 0, long? device = null) =>
        Add(path, content.Length, () => new MemoryStream(content), time, changed, id, device);

    public MemorySource Add(string path, long size, Func<Stream> open, long time = Time, long changed = 0, ulong id = 0, long? device = null)
    {
        var (folder, name) = ManifestOrder.Split(path);
        AddFolder(folder);
        _items[path] = new Held(new ManifestEntry { Folder = folder, Name = name, Size = size, Modified = time, Changed = changed, FileId = id, Device = device }, open);
        return this;
    }

    public MemorySource AddFolder(string path, long? device = null)
    {
        if (path.Length == 0 || device is null && _items.ContainsKey(path)) return this;
        var (folder, name) = ManifestOrder.Split(path);
        AddFolder(folder);
        _items[path] = new Held(new ManifestEntry { Folder = folder, Name = name, Type = EntryType.Folder, Modified = Time, Device = device });
        return this;
    }

    public void Remove(string path)
    {
        foreach (var key in _items.Keys.Where(key => key == path || key.StartsWith(path + "/", StringComparison.Ordinal)).ToList()) _items.Remove(key);
    }

    public async IAsyncEnumerable<SourceEntry> ScanAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        IsScanned = true;
        var late = _items.Values.Where(item => item.LateError is not null).ToList();
        var hidden = _items.Values.Where(item => item.Error is not null || item.LateError is not null).Select(item => item.Entry.Path).ToList();
        var items = _items.Values.Where(item => !hidden.Any(path => item.Entry.Folder == path || item.Entry.Folder.StartsWith(path + "/", StringComparison.Ordinal))).ToList();
        items.Sort((left, right) => ManifestOrder.Compare(left.Entry, right.Entry));
        foreach (var item in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var folder in late.Where(folder => ManifestOrder.CompareFolders(folder.Entry.Path, item.Entry.Folder) < 0).ToList())
            {
                late.Remove(folder);
                yield return new SourceEntry(folder.Entry, folder.LateError);
            }
            if (OnScan is not null) await OnScan(item.Entry.Path);
            yield return new SourceEntry(item.Entry, item.Error);
        }
        foreach (var folder in late) yield return new SourceEntry(folder.Entry, folder.LateError);
    }

    public Task<Stream> OpenReadAsync(ManifestEntry entry, CancellationToken cancellationToken)
    {
        lock (Opened) Opened.Add(entry.Path);
        OnOpen?.Invoke(entry.Path);
        return Task.FromResult(_items.TryGetValue(entry.Path, out var item) ? item.Open!() : throw new FileNotFoundException("nicht vorhanden", entry.Path));
    }

    public Task<ManifestEntry?> GetAsync(ManifestEntry entry, CancellationToken cancellationToken) => Task.FromResult(_items.GetValueOrDefault(entry.Path)?.Entry);
    public Task<bool> IsEmptyAsync(ManifestEntry folder, CancellationToken cancellationToken) => Task.FromResult(EmptyFolders.Contains(folder.Path));
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A long file nobody has to store: noise that depends only on seed and place.</summary>
internal sealed class NoiseStream(long length, int seed, long? failAt = null) : Stream
{
    public static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new NoiseStream(length, seed).ReadExactly(bytes);
        return bytes;
    }

    public override long Position { get; set; }
    public override long Length => length;
    public override bool CanRead => true;
    public override bool CanSeek => !IsForwardOnly;
    public override bool CanWrite => false;
    public bool IsForwardOnly { get; init; }

    public override int Read(Span<byte> buffer)
    {
        if (failAt is { } limit && Position >= limit) throw new IOException("Lesefehler");
        var count = (int)Math.Min(buffer.Length, (failAt ?? length) - Position);
        Span<byte> word = stackalloc byte[8];
        for (var done = 0; done < count;)
        {
            var place = Position + done;
            var value = ((ulong)(place / 8) + 1) * 0x9E3779B97F4A7C15 ^ (ulong)seed * 0xD6E8FEB86659FD93;
            value = (value ^ value >> 30) * 0xBF58476D1CE4E5B9;
            value = (value ^ value >> 27) * 0x94D049BB133111EB;
            BinaryPrimitives.WriteUInt64LittleEndian(word, value ^ value >> 31);
            var part = word[(int)(place % 8)..];
            part = part[..Math.Min(part.Length, count - done)];
            part.CopyTo(buffer[done..]);
            done += part.Length;
        }
        Position += count;
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => length + offset };
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
