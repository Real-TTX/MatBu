using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;

namespace MatBu.Services;

public sealed class NotificationDispatcher(
    PersistentStore store,
    NotificationSettingsStore settingsStore,
    NotificationService notificationService,
    SecondaryCommandService commands,
    ILogger<NotificationDispatcher> logger) : BackgroundService
{
    private const string Succeeded = "JobSucceeded";
    private const string Failed = "JobFailed";
    private const string Waiting = "JobWaiting";
    /// <summary>A job that waits for its Secondary for longer than this is worth a message; it is no failure yet.</summary>
    private static readonly TimeSpan LongWait = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (MatBuRole.IsSecondary || MatBuRole.IsTransferWorker) return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await DispatchAsync(stoppingToken); }
            catch (Exception exception) { logger.LogError(exception, "Notification dispatch failed."); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    internal async Task DispatchAsync(CancellationToken cancellationToken)
    {
        var settings = settingsStore.Read();
        var channels = EnabledChannels(settings);
        if (channels.Count == 0 || (!settings.NotifyOnSuccess && !settings.NotifyOnFailure)) return;

        RegisterDeliveries(settings, channels);
        var due = store.Query(data => data.NotificationDeliveries
            .Where(item => item.State != "Sent" && item.Attempt < 3 && (item.NextAttemptDate is null || item.NextAttemptDate <= DateTimeOffset.UtcNow))
            .OrderBy(item => item.Id)
            .Take(10)
            .ToList());

        foreach (var delivery in due)
        {
            var job = store.FindJob(delivery.TransferJobId);
            if (job is null) { UpdateDelivery(delivery.Id, new(false, "Job wurde nicht gefunden.")); continue; }
            // It could not be sent at once, and meanwhile the run goes on.
            if (delivery.Event == Failed && job.State != TransferJobLogic.Failed || delivery.Event == Waiting && job.State != TransferJobLogic.Waiting)
            {
                store.Update(data => data.NotificationDeliveries.RemoveAll(item => item.Id == delivery.Id));
                continue;
            }
            if (delivery.Event == Waiting) (job.State, job.Error) = (TransferJobLogic.Failed, DescribeWait(job));
            var result = delivery.Channel == "Webhook"
                ? await notificationService.SendJobWebhookAsync(settings, job, cancellationToken)
                : await notificationService.SendJobEmailAsync(settings, job, cancellationToken);
            UpdateDelivery(delivery.Id, result);
        }
    }

    /// <summary>
    /// What is worth a message now. A failure is one when no further attempt is planned any more. A run that is started again later and fails again, or waits again, is
    /// reported again.
    /// </summary>
    private void RegisterDeliveries(NotificationSettings settings, IReadOnlyCollection<string> channels)
    {
        var now = DateTimeOffset.UtcNow;
        var candidates = store.Query(data =>
        {
            var tasks = data.Tasks.ToDictionary(task => task.Id);
            var instances = data.Instances.ToDictionary(instance => instance.Id);
            var latest = data.TransferJobs.GroupBy(job => job.TaskId).ToDictionary(group => group.Key, group => group.Max(job => job.Id));
            var deliveries = data.NotificationDeliveries.ToDictionary(item => (item.TransferJobId, item.Event, item.Channel));
            return data.TransferJobs.Where(job => job.UpdateDate >= settings.ActivationDate).Select(job => (Job: job, Event: EventOf(job)))
                .Where(item => item.Event is not null)
                .SelectMany(item => channels.Select(channel => (item.Job, Event: item.Event!, Channel: channel, Earlier: deliveries.GetValueOrDefault((item.Job.Id, item.Event!, channel)))))
                .ToList();

            string? EventOf(TransferJob job) => job.State switch
            {
                TransferJobLogic.Completed when settings.NotifyOnSuccess => Succeeded,
                TransferJobLogic.Failed when settings.NotifyOnFailure && IsFinal(job) => Failed,
                TransferJobLogic.Waiting when settings.NotifyOnFailure && now - job.UpdateDate >= LongWait && IsCutOff(job) => Waiting,
                _ => null
            };

            bool IsFinal(TransferJob job) => job.TaskId == 0 || !tasks.TryGetValue(job.TaskId, out var task) || latest[job.TaskId] != job.Id
                || task.NextRetryDate is null && task.State is not ("Geplant" or "Läuft" or BackupScheduler.RetryWaitingState);

            bool IsCutOff(TransferJob job) => new[] { job.SourceInstanceId, job.TargetInstanceId }.Any(id => instances.TryGetValue(id, out var instance) && commands.IsAway(instance));
        });
        var missing = candidates.Where(item => item.Earlier is null || IsNewSince(item.Job, item.Event, item.Earlier.CreateDate)).ToList();
        if (missing.Count == 0) return;

        store.Update(data =>
        {
            foreach (var candidate in missing)
            {
                data.NotificationDeliveries.RemoveAll(item => item.TransferJobId == candidate.Job.Id && item.Event == candidate.Event && item.Channel == candidate.Channel);
                data.NotificationDeliveries.Add(new NotificationDelivery
                {
                    Id = store.NextId(data.NotificationDeliveries.Select(item => item.Id)),
                    TransferJobId = candidate.Job.Id,
                    Event = candidate.Event,
                    Channel = candidate.Channel,
                    State = "Pending",
                    NextAttemptDate = now,
                    CreateDate = now,
                    UpdateDate = now
                });
            }
        });
    }

    /// <summary>Whether what happened to this run is something else than what was reported then. Only of the last day: nobody needs a message about an old failure.</summary>
    private bool IsNewSince(TransferJob job, string happened, DateTimeOffset reported) => happened switch
    {
        // A run that waits keeps the time at which it began to.
        Waiting => job.UpdateDate > reported,
        Failed => job.UpdateDate > reported && DateTimeOffset.UtcNow - job.UpdateDate < TimeSpan.FromDays(1) && store.FindSteps(job.Id, "Start").Any(step => step.CreateDate > reported),
        _ => false
    };

    private string DescribeWait(TransferJob job) => store.Query(data => data.Instances.FirstOrDefault(item => (item.Id == job.SourceInstanceId || item.Id == job.TargetInstanceId) && commands.IsAway(item))) is { } absent
        ? $"{commands.DescribeAway(absent)}. Das Backup geht von selbst weiter, sobald der Standort wieder da ist."
        : "";

    private void UpdateDelivery(long id, NotificationSendResult result)
    {
        store.Update(data =>
        {
            var item = data.NotificationDeliveries.FirstOrDefault(current => current.Id == id);
            if (item is null) return;
            item.Attempt++;
            item.State = result.Success ? "Sent" : "Failed";
            item.Error = result.Success ? "" : result.Message;
            item.SentDate = result.Success ? DateTimeOffset.UtcNow : null;
            item.NextAttemptDate = result.Success || item.Attempt >= 3 ? null : DateTimeOffset.UtcNow.AddMinutes(item.Attempt);
            item.UpdateDate = DateTimeOffset.UtcNow;
        });
        if (!result.Success) logger.LogWarning("Notification delivery {DeliveryId} failed: {Message}", id, result.Message);
    }

    private static IReadOnlyList<string> EnabledChannels(NotificationSettings settings)
    {
        var channels = new List<string>();
        if (settings.WebhookEnabled) channels.Add("Webhook");
        if (settings.EmailEnabled) channels.Add("Email");
        return channels;
    }
}
