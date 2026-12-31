using System.Text;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.Repository;

namespace MatBu.Services;

public sealed partial class BackupTaskExecutor
{
    /// <summary>
    /// Has Proxmox back up the guests of the job straight into the repository of the target: Proxmox knows which blocks of a running VM have changed and sends only
    /// those. Backups that Proxmox starts itself stand in the same place, under the same access.
    /// </summary>
    private async Task ExecuteProxmoxToReceiverAsync(
        BackupTask task, BackupObject source, BackupObject target, MatBuInstance sourceInstance, MatBuInstance targetInstance, TransferJob job, string route, CancellationToken cancellationToken)
    {
        MatBuCapabilities.Require(sourceInstance, MatBuCapabilities.ProxmoxReceiver);
        MatBuCapabilities.Require(targetInstance, MatBuCapabilities.ProxmoxReceiver);
        var accesses = store.Query(data => data.ProxmoxAccesses.Where(item => item.ObjectId == target.Id && item.Enabled).ToList());
        // Without one of its own: a job from before the accesses belonged to an object, at a target with several of them. Proxmox says which one it knows.
        if (accesses.Where(item => item.SourceObjectId == source.Id).ToList() is { Count: > 0 } own) accesses = own;
        if (accesses.Count == 0)
            throw new InvalidOperationException($"Proxmox ist mit dem Ziel „{target.Name}“ noch nicht verbunden. Bitte den Job einmal speichern und den Befehl, der dann erscheint, in Proxmox ausführen.");
        var transferId = EnsureTransferId(job);
        var destination = RepositoryRules.FolderOf(target);
        var credential = store.GetSmbCredential(source.Id);
        var existing = (await ListProxmoxVersionsAsync(target, cancellationToken)).Versions;
        var before = existing.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        // What an earlier attempt of this start has saved is not saved again, as long as it is still there and intact.
        var recorded = store.Query(data => data.BackupSnapshots.Where(item => item.TransferJobId == job.Id).Select(item => item.Token).ToHashSet(StringComparer.Ordinal));
        var saved = existing.Where(item => recorded.Contains(item.Id) && item.State == SnapshotState.Ok);
        var request = new ProxmoxTriggerRequest
        {
            Location = source.Location,
            TokenId = credential?.Username,
            TokenSecret = credential?.Password,
            SelectedGuests = SourceSelection.Parse(task.SourceSelectionJson),
            SkippedGuests = [.. saved.Select(item => GuestOf(item.Group))],
            Datastores = [.. accesses.Select(item => new ProxmoxDatastore { Name = item.Name, TokenId = item.TokenId })]
        };

        MarkPhase(job.Id, JobPhase.Transferring);
        AppendStep(job.Id, "Proxmox", "Started", "Proxmox sichert die gewählten Gäste nacheinander und schickt nur, was sich geändert hat.", $"{sourceInstance.Name} → {targetInstance.Name}", destination);
        var runs = accesses.Select(proxmoxRuns.Begin).ToList();
        IReadOnlyList<ProxmoxTriggeredGuest> guests = [];
        var errors = new List<string>();
        List<string>? failed = null;
        try
        {
            var result = sourceInstance.Role == InstanceRole.Primary
                ? await proxmox.BackUpToReceiverAsync(request, (guest, _) => { MarkCurrentGuest(job.Id, guest); return Task.CompletedTask; }, cancellationToken)
                : await TriggerOnSecondaryAsync(sourceInstance, job, transferId, request, cancellationToken);
            guests = result.Guests;
            var access = accesses.First(item => item.Name == result.Datastore);
            var (repositoryId, versions) = await ListProxmoxVersionsAsync(target, cancellationToken);
            var unsaved = new List<string>();
            foreach (var guest in guests)
            {
                var label = ProxmoxRuns.LabelOf(guest.Guest) + (guest.Name.Length > 0 ? $" „{guest.Name}“" : "");
                var version = versions.Where(item => item.Group == RepositoryRules.PrefixOf(access) + guest.Guest && !before.Contains(item.Id)).MaxBy(item => item.BackupTime);
                var error = guest.Error.Length > 0 ? guest.Error
                    : version is null ? $"Proxmox meldet Erfolg, aber im Repository ist keine neue Version angekommen. Zeigt der Storage „{result.Storage}“ auf dieses MatBu?" : "";
                if (error.Length > 0)
                {
                    errors.Add($"{label}: {error}");
                    unsaved.Add(guest.Guest);
                    AppendStep(job.Id, "Proxmox", "Failed", $"{label}: {error}", sourceInstance.Name, source.Location);
                    continue;
                }
                RecordGuest(job.Id, version!, repositoryId, destination);
                AppendStep(job.Id, "Proxmox", "Completed", $"{label}: {RunFormat.Bytes(version!.Stats.Bytes)}, davon neu gespeichert {RunFormat.Bytes(version.Stats.StoredBytes)}.", targetInstance.Name, destination, version.Stats.StoredBytes, version.Stats.Bytes);
            }
            failed = unsaved;
        }
        finally
        {
            // Broken off: the guest it was at breaks off with it. What Proxmox backs up by itself over the same access has nothing to do with that.
            var ended = failed ?? (CurrentGuest(ReadJob(job.Id).CheckpointPath) is { } current ? [current] : []);
            foreach (var run in runs) proxmoxRuns.End(run, ended);
            repositoryCare.Wake(target.Id);
        }

        if (errors.Count > 0) throw new IOException($"{errors.Count} von {guests.Count} Gästen konnten nicht gesichert werden. {string.Join(" ", errors.Take(3))}");
        var all = store.Query(data => data.BackupSnapshots.Where(item => item.TransferJobId == job.Id).ToList());
        var (total, stored) = (all.Sum(item => item.TotalBytes), all.Sum(item => item.StoredBytes));
        Complete(job.Id, total, destination);
        AppendStep(job.Id, "Abschluss", "Completed", $"{all.Count} Gäste gesichert: {RunFormat.Bytes(total)}, davon neu gespeichert {RunFormat.Bytes(stored)}. Weg: {route}.", $"{sourceInstance.Name} → {targetInstance.Name}", destination, stored, total);
        logger.LogInformation("Task {TaskId} ({TaskName}) had Proxmox save {Guests} guests; {Stored} bytes were new", task.Id, task.Name, all.Count, stored);
    }

    private static string GuestOf(string group) => group.Split('/') is [_, _, var type, var id] ? $"{type}/{id}" : group;

    private async Task<ProxmoxTriggerResult> TriggerOnSecondaryAsync(MatBuInstance instance, TransferJob job, string transferId, ProxmoxTriggerRequest request, CancellationToken cancellationToken)
    {
        var commandId = commands.Queue(instance.Id, SecondaryCommandKind.TriggerProxmoxBackup, transferId, request);
        AppendStep(job.Id, "Gateway", "Queued", $"Auftrag #{commandId} wartet auf die Secondary '{instance.Name}', die Proxmox erreicht.", instance.Name, request.Location);
        var command = await commands.WaitForCompletionAsync(commandId, cancellationToken);
        if (command.State != "Completed") throw new IOException(string.IsNullOrWhiteSpace(command.Error) ? "Die Secondary konnte das Proxmox-Backup nicht starten." : command.Error);
        return RepositoryJson.FromBytes<ProxmoxTriggerResult>(Encoding.UTF8.GetBytes(command.ResultJson));
    }

    private async Task<(string RepositoryId, IReadOnlyList<SnapshotInfo> Versions)> ListProxmoxVersionsAsync(BackupObject target, CancellationToken cancellationToken)
    {
        // Made here if it is the first backup, so a target that is not there stops the run before Proxmox begins with anything.
        await using var session = await repositories.OpenOrCreateAsync(target, cancellationToken);
        return (session.Info.RepositoryId, [.. (await session.ListSnapshotsAsync(null, cancellationToken)).Where(item => item.Kind == SnapshotDocument.ProxmoxKind)]);
    }

    /// <summary>"webserver (vm/100)" → "vm/100"; null when the job was at no guest.</summary>
    internal static string? CurrentGuest(string place) =>
        place.LastIndexOf(" (", StringComparison.Ordinal) is >= 0 and var start && place.EndsWith(')') && place[(start + 2)..^1] is var guest && guest.Split('/').Length == 2 ? guest : null;

    private void MarkCurrentGuest(long jobId, string guest) => store.UpdateJob(jobId, job => (job.CheckpointPath, job.UpdateDate) = (guest, DateTimeOffset.UtcNow));

    private void RecordGuest(long jobId, SnapshotInfo version, string repositoryId, string destination) => store.Update(data =>
    {
        // The daily care may have been faster with one an earlier attempt left behind.
        if (data.BackupSnapshots.Any(item => item.Token == version.Id)) return;
        var now = DateTimeOffset.UtcNow;
        var job = data.TransferJobs.First(item => item.Id == jobId);
        job.SnapshotId = ProxmoxRuns.AddSnapshot(data, store, job, version, repositoryId, now).Id;
        // Also when another guest fails, this one can be restored.
        job.ResolvedDestination = destination;
        var all = data.BackupSnapshots.Where(item => item.TransferJobId == jobId).ToList();
        (job.SourceBytes, job.StoredBytes, job.ReusedBytes, job.UpdateDate) = (all.Sum(item => item.TotalBytes), all.Sum(item => item.StoredBytes), all.Sum(item => item.ReusedBytes), now);
    });
}
