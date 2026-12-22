using MatBu.Models;
using MatBu.Services;
using MatBu.Tests.Engine;

namespace MatBu.Tests;

/// <summary>A backup method this version does not know ends with an error everywhere; it is never taken for "Full" or silently skipped.</summary>
public sealed class UnknownMethodTests
{
    private const BackupMethod Unknown = (BackupMethod)99;

    [Fact]
    public void It_has_no_label_and_is_neither_chunked_nor_not()
    {
        Assert.Contains("99", Assert.Throws<InvalidOperationException>(() => BackupMethodPolicy.Label(Unknown)).Message);
        Assert.Contains("99", Assert.Throws<InvalidOperationException>(() => BackupMethodPolicy.IsChunked(Unknown)).Message);
    }

    [Fact]
    public async Task A_job_with_it_ends_with_an_error_and_writes_nothing()
    {
        using var rig = new BackupRig(Unknown);
        rig.Write("a.txt", "a"u8.ToArray());

        var job = await rig.RunAsync();

        Assert.Equal("Fehler", job.State);
        Assert.Contains("99", job.Error);
        Assert.Empty(BackupRig.ReadFolder(rig.Target.Location));
    }

    [Fact]
    public async Task A_version_of_it_is_not_opened_as_an_archive()
    {
        using var rig = new BackupRig(BackupMethod.Full);
        rig.Write("a.txt", "a"u8.ToArray());
        var job = await rig.RunSuccessfullyAsync();
        rig.Store.UpdateJob(job.Id, current => current.Method = Unknown);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.RestoreAsync(job));
    }

    [Fact]
    public async Task The_retention_deletes_nothing_and_marks_nothing_when_one_of_the_versions_has_it()
    {
        using var rig = new BackupRig(BackupMethod.Full);
        var jobs = new List<TransferJob>();
        for (var version = 0; version < 3; version++)
        {
            rig.Write("a.txt", [(byte)version]);
            jobs.Add(await rig.RunSuccessfullyAsync());
        }
        rig.Store.UpdateJob(jobs[0].Id, job => job.CreateDate = DateTimeOffset.UtcNow.AddDays(-50));
        rig.Store.UpdateJob(jobs[1].Id, job => { job.CreateDate = DateTimeOffset.UtcNow.AddDays(-40); job.Method = Unknown; });
        var data = rig.Store.ReadOverview();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Get<BackupRetentionService>().ApplyForTaskAsync(rig.Task, data.Objects.Single(item => item.Id == 2), data.Instances.Single(item => item.Id == 1), CancellationToken.None));

        Assert.Equal(3, BackupRig.ReadFolder(rig.Target.Location).Count);
        Assert.DoesNotContain(rig.Store.ReadOverview().TransferJobs, job => job.RetentionExpired);
    }
}
