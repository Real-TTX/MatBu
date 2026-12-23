using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;

namespace MatBu.Tests.Engine;

/// <summary>Which backups of Proxmox get a run of their own, and which belong to the run of a job.</summary>
public sealed class ProxmoxRunsTests : IDisposable
{
    private readonly BackupRig _rig = new(BackupMethod.Deduplicated, source: new BackupObject { Kind = ObjectKind.Proxmox, Location = "https://pve.test:8006?node=pve1" });
    private readonly ProxmoxAccess _access = new() { Id = 1, ObjectId = 2, Name = "pve-buero", TokenId = "matbu@pbs!pve-buero", Enabled = true };

    public ProxmoxRunsTests() => _rig.Store.Update(data => data.ProxmoxAccesses.Add(_access));

    private ProxmoxRuns Runs => _rig.Get<ProxmoxRuns>();
    private List<TransferJob> Jobs => [.. _rig.Store.ReadOverview().TransferJobs];

    private static SnapshotInfo Version(string guest, DateTimeOffset created, string? group = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"), Kind = SnapshotDocument.ProxmoxKind, Group = group ?? $"pve/pve-buero/{guest}", CreatedUtc = created, BackupTime = created.ToUnixTimeSeconds()
    };

    private static ReceiverReport Success(string guest, string? group = null) => new() { Datastore = "pve-buero", Guest = guest, RepositoryId = "repo", Snapshot = Version(guest, DateTimeOffset.UtcNow, group), Date = DateTimeOffset.UtcNow };
    private static ReceiverReport Failure(string guest) => new() { Datastore = "pve-buero", Guest = guest, Error = "Die Verbindung brach ab.", Date = DateTimeOffset.UtcNow };

    [Fact]
    public void What_a_running_job_has_saved_waits_until_it_records_that_itself()
    {
        SnapshotInfo[] versions = [Version("vm/100", DateTimeOffset.UtcNow.AddHours(-2)), Version("vm/101", DateTimeOffset.UtcNow.AddHours(-1))];
        _rig.Store.Update(data => data.TransferJobs.Add(new TransferJob
        {
            Id = 9, TaskId = 3, State = "Running", Method = BackupMethod.Deduplicated, SourceObjectKind = nameof(ObjectKind.Proxmox), TargetObjectId = 2, TransferId = "running"
        }));
        Collect();
        Assert.Equal([9], Jobs.Select(job => job.Id));

        // What the job did not record after all is found by the next care.
        _rig.Store.UpdateJob(9, job => job.State = "Fehler");
        Collect();
        Assert.Equal(["pve-buero · VM 100", "pve-buero · VM 101"], Jobs.Where(job => job.TaskId == 0).Select(job => job.TaskName).Order(StringComparer.Ordinal));

        void Collect() => _rig.Store.Update(data => ProxmoxRuns.Collect(data, _rig.Store, data.Objects.First(item => item.Id == 2), versions, "repo", DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Only_a_failure_the_job_shows_itself_gets_no_run()
    {
        var run = Runs.Begin(_access);
        foreach (var report in new[] { Failure("vm/100"), Success("vm/101"), Failure("vm/102") }) Runs.Record(report);
        Assert.Empty(Jobs);
        Runs.End(run, ["vm/100"]);
        Assert.Equal([("pve-buero · VM 101", "Completed"), ("pve-buero · VM 102", "Fehler")], Jobs.OrderBy(job => job.TaskName, StringComparer.Ordinal).Select(job => (job.TaskName, job.State)));

        // Proxmox itself backs up one of the guests of the job right after it, and fails.
        Runs.Record(Failure("vm/100"));
        Runs.Record(Failure("vm/101"));
        Assert.Equal(["pve-buero · VM 101", "pve-buero · VM 102", "pve-buero · VM 101"], Jobs.OrderBy(job => job.Id).Select(job => job.TaskName));
    }

    [Fact]
    public void A_job_that_breaks_off_hides_only_the_failure_of_the_guest_it_was_at()
    {
        var run = Runs.Begin(_access);
        foreach (var report in new[] { Failure("vm/100"), Failure("vm/200") }) Runs.Record(report);
        Runs.End(run, ["vm/100"]);
        Runs.Record(Failure("vm/201"));
        Assert.Equal(["pve-buero · VM 200", "pve-buero · VM 201"], Jobs.Select(job => job.TaskName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void What_only_waits_for_the_end_of_a_job_is_not_acknowledged_and_counts_once_when_it_comes_again()
    {
        var run = Runs.Begin(_access);
        var (own, other) = (Failure("vm/100"), Failure("vm/200"));
        for (var time = 0; time < 2; time++) Assert.All([own, other], report => Assert.False(Runs.Record(report)));

        // This MatBu ends before the job does: the sender still has the report.
        Assert.True(new ProxmoxRuns(_rig.Store, _rig.Get<RepositoryCare>()).Record(Failure("vm/300")));
        Assert.Equal(["pve-buero · VM 300"], Jobs.Select(job => job.TaskName));

        Runs.End(run, ["vm/100"]);
        for (var time = 0; time < 2; time++) Assert.All([own, other], report => Assert.True(Runs.Record(report)));
        Assert.Equal(["pve-buero · VM 200", "pve-buero · VM 300"], Jobs.Select(job => job.TaskName).Order(StringComparer.Ordinal));
        // Brought long after the job, it still belongs to it.
        run.EndedAt = DateTimeOffset.UtcNow.AddHours(-1);
        Assert.True(Runs.Record(own));
        Assert.Equal(2, Jobs.Count);
    }

    [Theory]
    [InlineData("web (alt) (vm/100)", "vm/100")]
    [InlineData("web (vm/100)", "vm/100")]
    [InlineData("/data/transfer-cache/7 (2)", null)]
    [InlineData("", null)]
    public void The_guest_a_job_is_at_is_read_from_its_progress(string place, string? guest) => Assert.Equal(guest, BackupTaskExecutor.CurrentGuest(place));

    [Theory]
    [InlineData("vm/1")]
    [InlineData("pve/pve-andere/vm/100")]
    public void A_version_outside_the_groups_of_the_access_is_not_taken_from_a_report(string group)
    {
        Runs.Record(Success("vm/100", group));
        Assert.Empty(Jobs);
    }

    public void Dispose() => _rig.Dispose();
}
