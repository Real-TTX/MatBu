using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Repository;
using Microsoft.Extensions.Logging.Abstractions;
using SMBLibrary;
using SMBLibrary.Client;

namespace MatBu.Tests.Repository;

/// <summary>A share as the source of versions and as the place they are restored to: once in memory and, in the CI, once at a real Samba server.</summary>
public sealed class SmbFilesTests
{
    private static byte[] Random(int seed, int length)
    {
        var content = new byte[length];
        new Random(seed).NextBytes(content);
        return content;
    }

    private sealed class LaterClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddHours(1);
    }

    private static readonly DateTime Summer = new(2026, 7, 3, 12, 30, 15, DateTimeKind.Utc);

    private static async Task WriteAsync(SmbTestShare share, string location, string path, byte[] content, DateTime? modified = null)
    {
        var folders = SmbClientService.FoldersOf(location);
        await share.Smb.WriteTargetAsync(location, path, 0, [content], true, folders, share.Credential, default);
        await share.Smb.SetTargetStateAsync(location, path, false, FileTimes.From(modified ?? DateTime.UtcNow.AddMinutes(-10)), 0, share.Credential, default);
    }

    private static async Task<byte[]> ReadAsync(SmbTestShare share, string location, string path, long size)
    {
        var content = new byte[size];
        Assert.Equal(size, (await share.Smb.ReadSourceAsync(location, path, 0, content, false, share.Credential, default)).Count);
        return content;
    }

    private static async Task<SnapshotBuildResult> SaveAsync(RepositoryFixture repository, SmbTestShare share, string location, string run)
    {
        await using var source = new SmbFolderSource(share.Smb, location, share.Credential, [], new SnapshotSourceInfo { Kind = nameof(ObjectKind.Smb), Name = "Freigabe", Location = location });
        await using var session = await repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/smb", RunId = run }, default);
        // Files that were written just before a run are read again by the next one; here everything was written an hour ago.
        var builder = new SnapshotBuilder(NullLogger<SnapshotBuilder>.Instance) { Limits = new SnapshotBuilderLimits { Clock = new LaterClock() } };
        return await builder.RunAsync(source, session, new MetadataCache(Path.Combine(repository.Root, "cache")),
            new SnapshotBuildRequest { Group = "task/smb", RunId = run, StateFolder = Path.Combine(repository.Root, "state"), FullReadRuns = 0 }, null, default);
    }

    private static async Task<RestoreReport> RestoreAsync(RepositoryFixture repository, SmbTestShare share, string id, string location, string folder)
    {
        await using var session = await repository.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = id }, default);
        await using var target = new SmbRestoreTarget(share.Smb, location, folder, share.Credential);
        return await new VersionRestorer(NullLogger<VersionRestorer>.Instance).RunAsync((await session.GetSnapshotAsync(id, default))!, new RepositoryReader(session), [], target, null, default);
    }

    [Theory, Shares, RealShare]
    public async Task A_share_is_saved_and_comes_back_with_its_times(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await using var repository = await RepositoryFixture.CreateAsync();
        var source = share.Location + @"\Quelle";
        var files = new Dictionary<string, byte[]>
        {
            ["Übersicht 2026.txt"] = "Hallo"u8.ToArray(),
            ["leer.txt"] = [],
            ["Fotos/groß.bin"] = Random(1, 9_000_000),
            ["Fotos/Urlaub/a.jpg"] = Random(2, 300_000)
        };
        foreach (var (path, content) in files) await WriteAsync(share, source, path, content, Summer);

        var first = await SaveAsync(repository, share, source, "lauf-1");
        Assert.Equal(0, first.WarningCount);
        Assert.Equal(4, first.Snapshot.Stats.Files);
        Assert.Equal(files.Values.Sum(content => (long)content.Length), first.Snapshot.Stats.Bytes);

        // Nothing is read again that has not changed.
        await WriteAsync(share, source, "Fotos/Urlaub/a.jpg", Random(3, 300_000));
        var second = await SaveAsync(repository, share, source, "lauf-2");
        Assert.Equal(300_000, second.Snapshot.Stats.ReadBytes);

        foreach (var expectedUnchanged in new[] { 0, 4 })
        {
            var report = await RestoreAsync(repository, share, first.Snapshot.Id, share.Location + @"\Ziel", "zurück");
            Assert.True(report.ErrorCount == 0, string.Join(Environment.NewLine, report.Errors));
            Assert.Equal((4, expectedUnchanged), (report.Files, report.UnchangedFiles));
        }
        foreach (var (path, content) in files)
        {
            Assert.True((await ReadAsync(share, share.Location + @"\Ziel\zurück", path, content.Length)).AsSpan().SequenceEqual(content), path);
            var state = await share.Smb.FindSourceAsync(share.Location + @"\Ziel\zurück", path, share.Credential, default);
            Assert.Equal(Summer, FileTimes.ToUtc(state!.Value.Modified));
        }
        // No unfinished file stays behind.
        Assert.DoesNotContain((await share.Smb.ListSourceAsync(share.Location, "Ziel/zurück/Fotos", share.Credential, default))!, entry => entry.Name.Contains("partial"));
    }

    [Theory, Shares, RealShare]
    public async Task Broken_connections_cost_time_but_no_file(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await using var repository = await RepositoryFixture.CreateAsync();
        var source = share.Location + @"\Quelle";
        var content = Random(5, 12_000_000);
        await WriteAsync(share, source, "a/b/groß.bin", content, Summer);
        await WriteAsync(share, source, "a/klein.txt", "x"u8.ToArray(), Summer);

        share.CountFromHere();
        share.Fault = (_, number) => number % 23 == 0 ? SmbFault.RequestLost : number % 31 == 0 ? SmbFault.AnswerLost : SmbFault.None;
        var saved = await SaveAsync(repository, share, source, "lauf-1");
        Assert.Equal((2, 0), (saved.Snapshot.Stats.Files, saved.WarningCount));
        var report = await RestoreAsync(repository, share, saved.Snapshot.Id, share.Location, "zurück");
        share.Fault = (_, _) => SmbFault.None;

        Assert.True(report.ErrorCount == 0, string.Join(Environment.NewLine, report.Errors));
        Assert.True((await ReadAsync(share, share.Location + @"\zurück", "a/b/groß.bin", content.Length)).AsSpan().SequenceEqual(content));
    }

    [Theory, Shares, RealShare]
    public async Task A_file_can_be_read_from_the_middle_on(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        var content = Random(5, 13_000_000);
        await WriteAsync(share, share.Location, "lang.bin", content, Summer);
        await using var source = new SmbFolderSource(share.Smb, share.Location, share.Credential, [], new SnapshotSourceInfo());
        // The first thing a run does, and what connects.
        await foreach (var _ in source.ScanAsync(default)) { }
        var entry = (await source.GetAsync(new ManifestEntry { Name = "lang.bin" }, default))!;
        // Also one byte before the end and at the end, where nothing is left but the question whether the file is still the same.
        foreach (var start in new[] { 0, 5_000_001, content.Length - 1, content.Length })
        {
            await using var stream = await source.OpenReadAsync(entry, default);
            Assert.True(stream.CanSeek);
            stream.Position = start;
            using var rest = new MemoryStream();
            await stream.CopyToAsync(rest);
            Assert.True(content.AsSpan(start).SequenceEqual(rest.ToArray()), $"from {start}");
            if (rest.Length > 0) Assert.False(stream.CanSeek);
            Assert.Equal(entry with { Device = null }, (await source.GetAsync(entry, default))! with { Device = null });
        }
    }

    [Fact]
    public async Task A_server_that_does_not_answer_or_a_missing_folder_never_looks_like_deleted_files()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var repository = await RepositoryFixture.CreateAsync();
        var source = share.Location + @"\Quelle";
        await WriteAsync(share, source, "a.txt", "a"u8.ToArray());
        await SaveAsync(repository, share, source, "lauf-1");

        share.IsDown = true;
        await Assert.ThrowsAsync<SnapshotSourceException>(() => SaveAsync(repository, share, source, "lauf-2"));
        share.IsDown = false;
        using (share.Memory.Unmount()) await Assert.ThrowsAsync<SnapshotSourceException>(() => SaveAsync(repository, share, source, "lauf-3"));
        Assert.Equal(1, (await SaveAsync(repository, share, source, "lauf-4")).Snapshot.Stats.Files);
    }

    [Fact]
    public async Task A_file_the_server_does_not_deliver_does_not_end_the_run()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var repository = await RepositoryFixture.CreateAsync();
        var source = share.Location + @"\Quelle";
        await WriteAsync(share, source, "a.txt", "a"u8.ToArray(), Summer);
        await WriteAsync(share, source, "b.bin", Random(1, 300_000), Summer);
        await SaveAsync(repository, share, source, "lauf-1");

        // Only this one has to be read again, and only reading gets no answer.
        await WriteAsync(share, source, "b.bin", Random(2, 300_000));
        share.Fault = (name, _) => name == "read" ? SmbFault.RequestLost : SmbFault.None;
        var second = await SaveAsync(repository, share, source, "lauf-2");
        Assert.Equal((2, 1), (second.Snapshot.Stats.Files, second.WarningCount));
        Assert.Equal("„b.bin“: Lesefehler: Der Server antwortet dafür nicht – Stand der letzten Version", Assert.Single(second.Warnings));

        // A server that was away for longer than one question waits only costs time.
        share.CountFromHere();
        share.Fault = (name, number) => name == "read" && share.Count("read") <= 8 ? SmbFault.RequestLost : SmbFault.None;
        Assert.Equal(0, (await SaveAsync(repository, share, source, "lauf-3")).WarningCount);

        // Many in a row are not the fault of the files.
        for (var index = 0; index < 30; index++) await WriteAsync(share, source, $"neu/{index}", [(byte)index]);
        share.Fault = (name, _) => name == "read" ? SmbFault.RequestLost : SmbFault.None;
        Assert.Contains("liefert keine Dateien mehr", (await Assert.ThrowsAsync<SnapshotSourceException>(() => SaveAsync(repository, share, source, "lauf-4"))).Message);
    }

    [Fact]
    public async Task A_folder_the_server_does_not_list_does_not_end_the_run()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var repository = await RepositoryFixture.CreateAsync();
        var source = share.Location + @"\Quelle";
        await WriteAsync(share, source, "a.txt", "a"u8.ToArray(), Summer);
        await WriteAsync(share, source, "tief/b.txt", "b"u8.ToArray(), Summer);
        await SaveAsync(repository, share, source, "lauf-1");
        share.CountFromHere();
        share.Fault = (name, _) => name == "list" && share.Count("list") > 1 ? SmbFault.RequestLost : SmbFault.None;
        var second = await SaveAsync(repository, share, source, "lauf-2");
        Assert.Equal((2, 1), (second.Snapshot.Stats.Files, second.WarningCount));
    }

    [Fact]
    public async Task A_file_a_program_keeps_open_at_a_Windows_server_is_saved_as_it_is()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var fixture = await BackupFixture.CreateAsync();
        share.Memory.ListsWhatWasClosed = true;
        var source = share.Location + @"\Quelle";
        await WriteAsync(share, source, "brief.txt", "x"u8.ToArray(), Summer);
        await WriteAsync(share, source, "dienst.log", "alt"u8.ToArray(), DateTime.UtcNow.AddDays(-20));
        await SaveAsync(fixture.Repository, share, source, "lauf-1");

        // It writes and writes, and never closes the file.
        var program = share.Memory.Connect();
        program.CreateFile(out var file, out _, Assert.Single(share.Memory.Files("dienst.log")), AccessMask.GENERIC_WRITE, 0, ShareAccess.Read, CreateDisposition.FILE_OPEN, 0, null);
        Assert.Equal(NTStatus.STATUS_SUCCESS, program.WriteFile(out _, file, 3, " und neu"u8.ToArray()));
        share.CountFromHere();
        var second = await SaveAsync(fixture.Repository, share, source, "lauf-2");
        Assert.Equal("alt und neu"u8.ToArray(), await fixture.ContentAsync(second.Snapshot.Id, "dienst.log"));
        Assert.Equal(11, second.Snapshot.Stats.ReadBytes);

        // Only the files of the last weeks are asked for one by one, and none of a server that lists them as they are.
        share.CountFromHere();
        Assert.Equal(0, (await SaveAsync(fixture.Repository, share, source, "lauf-3")).Snapshot.Stats.ReadBytes);
        Assert.Equal(1, share.Count("info"));
        share.Memory.ListsWhatWasClosed = false;
        share.CountFromHere();
        Assert.Equal(0, (await SaveAsync(fixture.Repository, share, source, "lauf-4")).Snapshot.Stats.ReadBytes);
        Assert.Equal(0, share.Count("info"));
    }

    [Theory, Shares, RealShare]
    public async Task A_Samba_server_is_recognized(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await WriteAsync(share, share.Location, "a", [1]);
        Assert.True(await share.Smb.IsSambaAsync(share.Location, share.Credential, default));
    }

    [Fact]
    public async Task An_older_server_is_read_as_well()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var repository = await RepositoryFixture.CreateAsync();
        share.Memory.KnowsOnlySimpleLists = true;
        await WriteAsync(share, share.Location + @"\Quelle", "a/b.txt", "b"u8.ToArray());
        Assert.Equal((1, 0), ((await SaveAsync(repository, share, share.Location + @"\Quelle", "lauf-1")).Snapshot.Stats.Files, 0));
    }

    [Fact]
    public async Task Names_a_share_takes_for_the_same_do_not_replace_each_other()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var repository = await RepositoryFixture.CreateAsync();
        var saved = await repository.SaveAsync(new Dictionary<string, byte[]> { ["Bild.jpg"] = [1], ["bild.jpg"] = [2], ["con.txt"] = [3], ["gut.txt"] = [4] });
        var report = await RestoreAsync(repository, share, saved.Id, share.Location, "zurück");
        Assert.Equal((2, 2), (report.Files, report.ErrorCount));
        Assert.Equal([1], await ReadAsync(share, share.Location + @"\zurück", "Bild.jpg", 1));
        Assert.Equal([4], await ReadAsync(share, share.Location + @"\zurück", "gut.txt", 1));
    }

    [Fact]
    public async Task Files_of_a_folder_without_a_name_of_its_own_do_not_get_into_the_other_one()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.BackupAsync(new MemorySource().Add("Fotos/a.jpg", [1]).Add("fotos/a.jpg", [2]).Add("fotos/tief/b.jpg", [3]));
        var report = await RestoreAsync(fixture.Repository, share, version.Snapshot.Id, share.Location, "zurück");
        Assert.Equal(["fotos", "fotos/a.jpg", "fotos/tief", "fotos/tief/b.jpg"], report.Errors.Select(VersionRestorerTests.PathOf).Order(StringComparer.Ordinal));
        Assert.Equal([1], await ReadAsync(share, share.Location + @"\zurück", "Fotos/a.jpg", 1));
        Assert.Single(share.Memory.Files("a.jpg"));
    }

    [Theory, Shares, RealShare]
    public async Task Half_written_files_of_a_restore_that_was_cut_off_are_removed(bool isReal)
    {
        await using var share = new SmbTestShare(isReal);
        await using var repository = await RepositoryFixture.CreateAsync();
        var saved = await repository.SaveAsync(new Dictionary<string, byte[]> { ["a.txt"] = [1], ["tief/b.txt"] = [2], ["tief/c.txt"] = [3] });
        var target = share.Location + @"\zurück";
        string[] gone = [RestoreContent.NewPartialName(), "tief/" + RestoreContent.NewPartialName(), "tief/" + RestoreContent.NewPartialName()];
        string[] kept = ["tief/film.partial", "fremd/" + RestoreContent.NewPartialName()];
        foreach (var path in gone.Concat(kept)) await WriteAsync(share, target, path, [9], Summer);

        var report = await RestoreAsync(repository, share, saved.Id, share.Location, "zurück");
        Assert.Equal((3, 0), (report.Files, report.ErrorCount));
        foreach (var path in gone) Assert.Null(await share.Smb.FindSourceAsync(target, path, share.Credential, default));
        foreach (var path in kept) Assert.NotNull(await share.Smb.FindSourceAsync(target, path, share.Credential, default));
        Assert.Equal([3], await ReadAsync(share, target, "tief/c.txt", 1));
    }

    [Fact]
    public async Task A_full_share_ends_the_restore_with_the_reason()
    {
        await using var share = new SmbTestShare(isReal: false);
        await using var repository = await RepositoryFixture.CreateAsync();
        var saved = await repository.SaveAsync(new Dictionary<string, byte[]> { ["a.bin"] = Random(1, 3_000_000), ["b.bin"] = Random(2, 3_000_000) });
        share.Memory.Room = 1_000_000;
        var error = await Assert.ThrowsAsync<RestoreTargetException>(() => RestoreAsync(repository, share, saved.Id, share.Location, "zurück"));
        Assert.Contains("voll", error.Message);
        Assert.DoesNotContain(share.Memory.Files("zurück"), path => path.EndsWith(".partial"));
    }
}
