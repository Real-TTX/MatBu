using System.Collections.Concurrent;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace MatBu.Tests.Engine;

/// <summary>A job whose Secondary is out of contact waits: it uses up no attempt, holds up nobody and goes on by itself.</summary>
public sealed class WaitingJobTests : IAsyncDisposable
{
    private const string Token = "secondary-test-token";
    private const string WaitsForB = "Wartet auf Standort B";
    private readonly BackupRig _rig = new(BackupMethod.Deduplicated);
    private readonly SecondaryCommandService _commands;
    private readonly DockerVolumeBackupWorker _worker;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentQueue<SecondaryCommandEnvelope> _given = [];
    private readonly Task _secondary;
    private volatile bool _isUp;

    public WaitingJobTests()
    {
        _rig.Store.Update(data =>
        {
            data.Instances.Add(new MatBuInstance { Id = 2, Name = "Standort B", Role = InstanceRole.Secondary, Enabled = true });
            _rig.Store.SetInstanceToken(data, 2, Token);
            data.Objects.Single(item => item.Id == 1).InstanceId = 2;
            data.Tasks.Single().State = "Geplant";
        });
        Directory.CreateDirectory(_rig.Target.Location);
        _commands = _rig.Get<SecondaryCommandService>();
        _commands.AwayAfter = TimeSpan.FromSeconds(1);
        _rig.Get<BackupTaskExecutor>().LineCheck = TimeSpan.FromMilliseconds(50);
        _worker = ActivatorUtilities.CreateInstance<DockerVolumeBackupWorker>(_rig.Get<IServiceProvider>());
        _worker.CyclePause = TimeSpan.FromMilliseconds(50);
        // A Secondary that asks for work as long as the line is up.
        _secondary = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                if (_isUp && _commands.LeaseNext(Token, "1.0", MatBuCapabilities.All) is { } command) _given.Enqueue(command);
                await Task.Delay(20);
            }
        });
    }

    private TransferJob Run => _rig.Store.Query(data => data.TransferJobs.Where(job => job.TaskId == _rig.Task.Id).MaxBy(job => job.Id)) ?? new TransferJob { State = "" };
    private BackupTask Job => _rig.Store.Query(data => data.Tasks.Single(task => task.Id == _rig.Task.Id));
    private List<JobStep> Steps(string stage) => [.. _rig.Store.Query(data => data.JobSteps.Where(step => step.Stage == stage).ToList())];
    private static Task UntilAsync(Func<bool> condition, string what) => LoneSecondary.UntilAsync(condition, what);

    [Fact]
    public async Task A_job_waits_for_its_secondary_while_others_run_and_goes_on_with_all_its_attempts()
    {
        _rig.Write("a.txt", "eins"u8.ToArray());
        _rig.Store.Update(data =>
        {
            data.Objects.Add(new BackupObject { Id = 5, InstanceId = 1, Name = "Hier", Kind = ObjectKind.LocalFolder, Location = _rig.Source });
            data.Tasks.Add(new BackupTask { Id = 4, Name = "Nur Primary", SourceId = 5, TargetId = 2, Method = BackupMethod.Deduplicated, State = "Geplant" });
        });
        await _worker.StartAsync(CancellationToken.None);

        await UntilAsync(() => Run.State == "Queued", "It does not wait.");
        Assert.Equal((WaitsForB, 1, "Geplant"), (Run.Phase, Run.Attempt, Job.State));
        await UntilAsync(() => _rig.Store.Query(data => data.Tasks.Single(task => task.Id == 4).State) == "Gesichert", "It holds up the other job.");
        // Many cycles later it still is the same run, and the protocol says it once.
        await Task.Delay(500);
        Assert.Equal((1, 1), (_rig.Store.Query(data => data.TransferJobs.Count(job => job.TaskId == 3)), Steps("Verbindung").Count));

        _isUp = true;
        await UntilAsync(() => !_given.IsEmpty, "It does not go on.");
        Assert.True(_given.TryDequeue(out var command));
        Assert.Equal(("Running", 1, "Läuft"), (Run.State, Run.Attempt, Job.State));
        _commands.Complete(Token, command.Id, false, "", "Die Quelle ist leer.");
        await UntilAsync(() => Run.State == "Fehler" && Job.State == BackupScheduler.RetryWaitingState, "It does not end.");
        Assert.Equal(1, Run.Attempt);
    }

    [Fact]
    public async Task A_run_shows_an_outage_bridges_it_and_waits_when_it_lasts_without_using_an_attempt()
    {
        _rig.Get<BackupTaskExecutor>().LineCheck = TimeSpan.FromMilliseconds(300);
        _isUp = true;
        await _worker.StartAsync(CancellationToken.None);
        await UntilAsync(() => !_given.IsEmpty, "It does not begin.");
        var phase = Run.Phase;

        _isUp = false;
        // On a busy disk the run looks at the line again before it could write down what it saw.
        await using (var busy = new SqliteConnection($"Data Source={Path.Combine(_rig.DataPath, "matbu.db")}"))
        {
            await busy.OpenAsync();
            await using var transaction = busy.BeginTransaction(deferred: false);
            await Task.Delay(1900);
        }
        await UntilAsync(() => Run.Phase == WaitsForB, "The outage is not shown.");
        Assert.Equal("Running", Run.State);
        _isUp = true;
        await UntilAsync(() => Run.Phase == phase, "It is still shown.");
        Assert.Equal("Running", Run.State);

        _commands.Patience = TimeSpan.FromSeconds(1.5);
        _isUp = false;
        await UntilAsync(() => Run.State == "Queued", "It does not wait.");
        Assert.Equal((WaitsForB, 1, "Geplant", ""), (Run.Phase, Run.Attempt, Job.State, Run.Error));
        Assert.Empty(Steps("Retry"));

        var given = _given.Count;
        _isUp = true;
        await UntilAsync(() => _given.Count > given, "It does not go on.");
        Assert.Equal(("Running", 1), (Run.State, Run.Attempt));
        Assert.Equal(1, _rig.Store.Query(data => data.TransferJobs.Count));
    }

    /// <summary>A Secondary that goes down under the run each time comes back each time as well; without an end nobody would ever hear of it.</summary>
    [Theory]
    [InlineData(40, "Fehler", BackupScheduler.RetryWaitingState)]
    [InlineData(100, "Queued", "Geplant")]
    public async Task A_run_that_is_cut_off_again_and_again_fails_unless_it_gets_further(long reached, string expected, string job)
    {
        _commands.Patience = TimeSpan.FromSeconds(1);
        _isUp = true;
        await _worker.StartAsync(CancellationToken.None);
        await UntilAsync(() => !_given.IsEmpty, "It does not begin.");
        for (var i = 0; i < 5; i++) _rig.Store.AppendStep(Run.Id, "Verbindung", "Queued", "", "Standort B", "", 50);
        Assert.True(_given.TryDequeue(out var command));
        Assert.True(_commands.UpdateProgress(Token, command.Id, new SecondaryCommandProgress(reached, 1000, 0, "")));

        _isUp = false;
        await UntilAsync(() => Run.State != "Running", "It does not end.");

        Assert.Equal((expected, 1, job), (Run.State, Run.Attempt, Job.State));
        // The step of a waiting run is written right after its state.
        var furthest = expected == "Queued" ? reached : 50;
        await UntilAsync(() => Steps("Verbindung").Max(step => step.BytesTransferred) == furthest, "The step does not say how far it got.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_waiting_run_ends_when_it_is_cancelled_or_its_job_is_deleted(bool isCancelled)
    {
        await _worker.StartAsync(CancellationToken.None);
        await UntilAsync(() => Run.State == "Queued", "It does not wait.");

        _rig.Store.Update(data =>
        {
            if (isCancelled) data.TransferJobs.Single().CancelRequested = true;
            else data.Tasks.Clear();
        });

        await UntilAsync(() => Run.State == "Abgebrochen", "It still waits.");
        if (isCancelled) Assert.Equal("Abgebrochen", Job.State);
        // And it stays that way.
        await Task.Delay(300);
        Assert.Equal((1, "Abgebrochen"), (_rig.Store.Query(data => data.TransferJobs.Count), Run.State));
    }

    /// <summary>A run of Proxmox that goes on leaves out the guests it has saved already.</summary>
    [Theory]
    [InlineData(1, 1, "Fehler", 1)]
    [InlineData(72, 1, "Fehler", 1)]
    [InlineData(72, 48, "Abgebrochen", 2)]
    public async Task Proxmox_starts_anew_after_a_long_wait(int began, int waits, string expected, int runs)
    {
        _rig.Store.Update(data =>
        {
            var source = data.Objects.Single(item => item.Id == 1);
            (source.InstanceId, source.Kind, source.Location) = (1, ObjectKind.Proxmox, "https://127.0.0.1:1/pve");
            var now = DateTimeOffset.UtcNow;
            data.TransferJobs.Add(new TransferJob { Id = 5, TaskId = 3, TransferId = Guid.NewGuid().ToString("N"), State = "Queued", CreateDate = now.AddHours(-began), UpdateDate = now.AddHours(-waits) });
        });

        await _rig.RunAsync();

        Assert.Equal((expected, runs), (_rig.Store.FindJob(5)!.State, _rig.Store.Query(data => data.TransferJobs.Count)));
    }

    [Theory]
    [InlineData(true, 4)]
    [InlineData(false, 1)]
    public async Task A_new_start_has_all_its_attempts_also_when_it_goes_on_with_a_failed_run(bool isFurtherAttempt, int expected)
    {
        _rig.Store.Update(data =>
        {
            data.Objects.Single(item => item.Id == 1).InstanceId = 1;
            data.TransferJobs.Add(new TransferJob { Id = 5, TaskId = 3, TransferId = Guid.NewGuid().ToString("N"), State = "Fehler", Attempt = 3 });
            if (isFurtherAttempt) data.Tasks.Single().NextRetryDate = DateTimeOffset.UtcNow;
        });

        var job = await _rig.RunSuccessfullyAsync();

        Assert.Equal((5, expected), (job.Id, job.Attempt));
    }

    public async ValueTask DisposeAsync()
    {
        await _worker.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
        _stop.Cancel();
        await _secondary;
        _rig.Dispose();
    }
}
