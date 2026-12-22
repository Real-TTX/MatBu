using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

public sealed class RepositoryReaderTests
{
    [Fact]
    public async Task Folders_files_and_subtrees_are_found_in_a_manifest_of_many_parts()
    {
        await using var fixture = await RepositoryFixture.CreateAsync();
        await using var session = await fixture.Engine.OpenSessionAsync(new SessionRequest { Purpose = SessionPurpose.Backup, Group = "task/a", RunId = "1" }, default);
        var entries = new List<ManifestEntry> { new() { Name = "a", Type = EntryType.Folder }, new() { Name = "a-b", Type = EntryType.Folder }, new() { Name = "b.txt" } };
        foreach (var folder in new[] { "a", "a/x", "a-b" })
        {
            if (folder == "a") entries.Add(new ManifestEntry { Folder = "a", Name = "0", Size = 3, Content = [new ChunkRef(ChunkId.Of("eins"u8), 4)] });
            for (var index = 0; index < 3000; index++) entries.Add(new ManifestEntry { Folder = folder, Name = $"datei {index:D5}", Modified = index });
            if (folder == "a") entries.Add(new ManifestEntry { Folder = "a", Name = "x", Type = EntryType.Folder });
        }
        var writer = new ManifestWriter(async (chunk, token) => await session.PutAsync([chunk], token));
        foreach (var entry in entries) await writer.AddAsync(entry, default);
        await writer.FinishAsync(default);
        Assert.True(writer.Finished.Count > 3);

        var reader = new RepositoryReader(session, new MetadataCache(Path.Combine(fixture.Root, "cache")));
        for (var pass = 0; pass < 2; pass++) // the second one comes from the cache
        {
            Assert.Equal(["a", "a-b", "b.txt"], (await reader.ListFolderAsync(writer.Finished, "", default)).Select(entry => entry.Name));
            Assert.Equal(3002, (await reader.ListFolderAsync(writer.Finished, "a", default)).Count);
            Assert.Equal(3000, (await reader.ListFolderAsync(writer.Finished, "a-b", default)).Count);
            Assert.Empty(await reader.ListFolderAsync(writer.Finished, "gibt es nicht", default));
            Assert.Equal(2999, (await reader.FindAsync(writer.Finished, "a/x/datei 02999", default))?.Modified);
            Assert.Null(await reader.FindAsync(writer.Finished, "a/x/datei 99999", default));
            var subtree = await reader.SubtreeAsync(writer.Finished, "a").ToListAsync();
            Assert.Equal(1 + 3002 + 3000, subtree.Count);
            Assert.DoesNotContain(subtree, entry => entry.Folder == "a-b");
            Assert.Equal(entries.Count, await reader.SubtreeAsync(writer.Finished, "").CountAsync());
        }
    }
}
