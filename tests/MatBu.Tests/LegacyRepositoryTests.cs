using System.Security.Cryptography;
using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Engine;

namespace MatBu.Tests;

/// <summary>
/// The chunk repository of Forward, Differential and Reverse Incremental ("current" with the newest version, ".matbu/chunks" with the blocks only
/// older versions need) from the backup to the restored byte. Whatever replaces it: versions written this way must stay restorable.
/// </summary>
public sealed class LegacyRepositoryTests
{
    private const int MiB = 1024 * 1024;

    public static TheoryData<BackupMethod, ObjectKind> Repositories => new()
    {
        { BackupMethod.ForwardIncremental, ObjectKind.LocalFolder },
        { BackupMethod.Differential, ObjectKind.LocalFolder },
        { BackupMethod.ReverseIncremental, ObjectKind.LocalFolder },
        { BackupMethod.ForwardIncremental, ObjectKind.Smb },
        { BackupMethod.Differential, ObjectKind.Smb },
        { BackupMethod.ReverseIncremental, ObjectKind.Smb }
    };

    [Theory]
    [MemberData(nameof(Repositories))]
    public async Task Every_version_is_restored_byte_for_byte_also_after_the_oldest_expired(BackupMethod method, ObjectKind target)
    {
        using var rig = new BackupRig(method, target);
        var contents = new List<SortedDictionary<string, byte[]>>();
        var jobs = new List<TransferJob>();
        async Task BackUpAsync()
        {
            contents.Add(rig.SourceContent());
            jobs.Add(await rig.RunSuccessfullyAsync());
        }

        // 1: blocks are 4 MiB, so the large file has three.
        var large = RandomNumberGenerator.GetBytes(10 * MiB);
        rig.Write("groß.bin", large);
        rig.Write("Ordner/bleibt gleich.txt", "immer gleich"u8.ToArray());
        rig.Write("Ordner/klein.txt", "eins"u8.ToArray());
        rig.Write("leer.txt", []);
        rig.Write("fällt weg.bin", RandomNumberGenerator.GetBytes(5 * MiB));
        var moved = RandomNumberGenerator.GetBytes(5 * MiB);
        rig.Write("alt/Name.bin", moved);
        await BackUpAsync();

        // 2: the second block of the large file, a deleted, a renamed and a new file.
        RandomNumberGenerator.Fill(large.AsSpan(5 * MiB, 100));
        rig.Write("groß.bin", large);
        rig.Write("Ordner/klein.txt", "zwei, und länger"u8.ToArray());
        rig.Remove("fällt weg.bin");
        rig.Remove("alt/Name.bin");
        rig.Write("neu/Name.bin", moved);
        rig.Write("Zugang.txt", "neu in 2"u8.ToArray());
        await BackUpAsync();

        // 3: the first block again, the file grows; the renamed file goes back to its old name; the deleted one returns with other content.
        RandomNumberGenerator.Fill(large.AsSpan(0, 100));
        rig.Write("groß.bin", [.. large, .. RandomNumberGenerator.GetBytes(3 * MiB)]);
        rig.Write("Ordner/klein.txt", "3"u8.ToArray());
        rig.Remove("neu/Name.bin");
        rig.Write("alt/Name.bin", moved);
        rig.Write("fällt weg.bin", RandomNumberGenerator.GetBytes(6 * MiB));
        rig.Write("leer.txt", "nicht mehr leer"u8.ToArray());
        await BackUpAsync();

        Assert.Equal(contents[2].Keys, await CurrentFilesAsync(rig));
        for (var version = 0; version < 3; version++) BackupRig.AssertSame(contents[version], await rig.RestoreAsync(jobs[version]));

        var before = await ChunksAsync(rig);
        rig.Store.UpdateJob(jobs[0].Id, job => job.CreateDate = DateTimeOffset.UtcNow.AddDays(-40));
        var instance = rig.Store.ReadOverview().Instances.Single(item => item.Id == 1);
        var targetObject = rig.Store.ReadOverview().Objects.Single(item => item.Id == 2);
        var result = await rig.Get<BackupRetentionService>().ApplyForTaskAsync(rig.Task, targetObject, instance, CancellationToken.None);

        Assert.Equal(1, result.ExpiredVersions);
        Assert.True(rig.Store.FindJob(jobs[0].Id)!.RetentionExpired);
        Assert.Equal(result.DeletedChunks > 0, (await ChunksAsync(rig)).Count < before.Count);
        Assert.True(result.DeletedChunks > 0, "the first version had blocks no other version uses");
        for (var version = 1; version < 3; version++) BackupRig.AssertSame(contents[version], await rig.RestoreAsync(jobs[version]));
    }

    private static Task<List<string>> CurrentFilesAsync(BackupRig rig) => rig.Target.FilesBelowAsync($"{rig.RepositoryBase}/current");
    private static Task<List<string>> ChunksAsync(BackupRig rig) => rig.Target.FilesBelowAsync($"{rig.RepositoryBase}/.matbu/chunks");
}
