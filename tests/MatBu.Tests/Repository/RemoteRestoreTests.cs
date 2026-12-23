using System.Text;
using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

/// <summary>Restores over a line: what counts is how often one waits for an answer.</summary>
public sealed class RemoteRestoreTests
{
    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static MemorySource Library(int files)
    {
        var source = new MemorySource().Add("0 leer", []);
        for (var index = 0; index < files; index++) source.Add($"{index / 100:D2}/{index:D4}", Text($"Inhalt {index}"));
        return source;
    }

    [Fact]
    public async Task Many_small_files_come_in_few_answers_and_stay_in_their_order_in_an_archive()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.BackupAsync(Library(1000));
        using var tar = new MemoryStream();
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new TarRestoreTarget(tar), setUp: session => session.IsRemote = true);
        Assert.Equal((1001, 0), (report.Files, report.ErrorCount));
        Assert.InRange(fixture.LastSession.Reads, 1, 60);
        Assert.Equal(1000, fixture.LastSession.Read.Count);
        tar.Position = 0;
        var reader = new TarItemReader(tar);
        var files = new List<string>();
        while (await reader.ReadNextAsync(CancellationToken.None) is { } item)
        {
            if (!item.HasData) continue;
            var content = new byte[item.Size];
            for (var done = 0; done < content.Length;) done += await reader.ReadDataAsync(content.AsMemory(done), CancellationToken.None);
            if (item.Size > 0) Assert.Equal($"Inhalt {int.Parse(item.Name[^4..])}", Encoding.UTF8.GetString(content));
            files.Add(item.Name);
        }
        Assert.Equal(await fixture.ReadAsync(version.Snapshot.Id, async (snapshot, entries) => await entries.EntriesAsync(snapshot.Manifest).Where(entry => entry.Type == EntryType.File).Select(entry => entry.Path).ToListAsync()), files);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Many_small_files_come_in_few_answers_also_for_a_folder_or_a_share(bool isShare)
    {
        await using var fixture = await BackupFixture.CreateAsync();
        await using var share = new SmbTestShare(isReal: false);
        var version = await fixture.BackupAsync(Library(1000));
        IRestoreTarget Target() => isShare ? new SmbRestoreTarget(share.Smb, share.Location, "zurück", share.Credential) : new LocalRestoreTarget(fixture.Restored);
        void SetUp(TestSession session) => (session.IsRemote, session.DuringRead) = (true, () => Task.Delay(5));
        var report = await fixture.RestoreAsync(version.Snapshot.Id, Target(), setUp: SetUp);
        Assert.Equal((1001, 0), (report.Files, report.ErrorCount));
        Assert.InRange(fixture.LastSession.Reads, 1, 400);

        // Each file is read back and compared while it is written; once more, and nothing has to be fetched.
        report = await fixture.RestoreAsync(version.Snapshot.Id, Target(), setUp: SetUp);
        Assert.Equal((1001, 1001, 0), (report.Files, report.UnchangedFiles, report.ErrorCount));
        Assert.Empty(fixture.LastSession.Read);
    }

    [Fact]
    public async Task What_lies_there_already_is_hardly_fetched_in_vain()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.BackupAsync(Library(1000));
        await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored));
        for (var index = 5; index < 1000; index += 10) File.Delete(Path.Combine(fixture.Restored, $"{index / 100:D2}", $"{index:D4}"));
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored), setUp: session => session.IsRemote = true);
        Assert.Equal((1001, 901, 0), (report.Files, report.UnchangedFiles, report.ErrorCount));
        Assert.InRange(fixture.LastSession.Read.Count, 100, 300);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_a_long_file_the_next_answers_are_on_their_way_already_but_only_over_a_line(bool isRemote)
    {
        const int size = 60_000_000;
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.BackupAsync(new MemorySource().Add("lang", size, () => new NoiseStream(size, 1)));
        foreach (var isArchive in new[] { false, true })
        {
            int running = 0, most = 0;
            var isFull = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var tar = new MemoryStream();
            var report = await fixture.RestoreAsync(version.Snapshot.Id, isArchive ? new TarRestoreTarget(tar) : new LocalRestoreTarget(fixture.Restored), setUp: session =>
            {
                session.IsRemote = isRemote;
                session.DuringRead = async () =>
                {
                    // The first request goes alone, and shows how fast the line is.
                    if (session.Reads == 1) return;
                    var now = Interlocked.Increment(ref running);
                    lock (isFull) most = Math.Max(most, now);
                    // The next answer comes when three others have been asked for as well.
                    if (now == RepositoryReader.RemoteRequests) isFull.TrySetResult();
                    if (isRemote) await isFull.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    Interlocked.Decrement(ref running);
                };
            });
            Assert.Equal((1, 0), (report.Files, report.ErrorCount));
            Assert.Equal(isRemote ? RepositoryReader.RemoteRequests : 1, most);
            var expected = NoiseStream.Bytes(size, 1);
            Assert.True(isArchive ? tar.ToArray().AsSpan().IndexOf(expected) >= 0 : expected.AsSpan().SequenceEqual(fixture.ReadRestored("lang")));
        }
    }

    [Fact]
    public async Task Small_files_between_long_ones_arrive_as_well()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        for (var index = 0; index < 60; index++) fixture.Write($"{index:D2}", index % 13 == 5 ? NoiseStream.Bytes(5_000_000, index) : NoiseStream.Bytes(30_000 * (index % 4), index));
        var version = await fixture.BackupAsync();
        var report = await fixture.RestoreAsync(version.Snapshot.Id, new LocalRestoreTarget(fixture.Restored), setUp: session => session.IsRemote = true);
        Assert.Equal((60, 0), (report.Files, report.ErrorCount));
        for (var index = 0; index < 60; index++) Assert.True(File.ReadAllBytes(Path.Combine(fixture.Source, $"{index:D2}")).AsSpan().SequenceEqual(fixture.ReadRestored($"{index:D2}")));
    }

    [Fact]
    public async Task A_line_that_is_lost_ends_the_restore()
    {
        await using var fixture = await BackupFixture.CreateAsync();
        var version = await fixture.BackupAsync(Library(500));
        foreach (var target in new IRestoreTarget[] { new LocalRestoreTarget(fixture.Restored), new TarRestoreTarget(new MemoryStream()) })
            await Assert.ThrowsAsync<RepositorySessionLostException>(() => fixture.RestoreAsync(version.Snapshot.Id, target, setUp: session =>
            {
                session.IsRemote = true;
                session.BeforeRead = count => { if (count > 10) throw new RepositorySessionLostException("Sitzung verloren"); };
            })).WaitAsync(TimeSpan.FromSeconds(60));
    }
}
