using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MatBu.Models;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.TimeMachine;
using MatBu.Services.Repository;

namespace MatBu.Services;

public sealed record SecondaryCommandCompletion(bool Success, string ResultJson, string Error);

/// <summary>The source is no longer the one a transfer was started with, so the transfer cannot continue at its checkpoint.</summary>
public sealed class SourceChangedException(string message) : IOException(message);

public sealed partial class SecondaryConnectionWorker(
    IHttpClientFactory httpClientFactory,
    GatewayTransferService transfers,
    ArchiveService archiveService,
    IncrementalSourceService incrementalSources,
    ReverseIncrementalRepositoryService incrementalRepository,
    BackupRetentionService retentionService,
    RestoreArchiveService restoreArchives,
    ObjectConnectivityTester tester,
    SourceBrowserService sourceBrowser,
    ProxmoxNativeBackupService proxmoxNative,
    SnapshotRunner snapshots,
    RestoreRunner restores,
    ProxmoxService proxmox,
    ProxmoxReceiverHost receiver,
    TimeMachineHost timeMachine,
    SendLimit sendLimit,
    ILogger<SecondaryConnectionWorker> logger,
    TransferSettingsStore? transferSettings = null) : BackgroundService
{
    private const int ChunkSize = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    // Keepalive so the primary's idle watchdog does not kill a long-but-live build/transfer (Settings → Transfer).
    private TimeSpan HeartbeatInterval => TimeSpan.FromSeconds((transferSettings?.Read() ?? TransferSettings.FromEnvironmentDefaults()).SecondaryHeartbeatSeconds);
    // How long a command may show no sign of life before it is ended.
    private TimeSpan MaxSilentBuildWindow => StallWindow ?? TimeSpan.FromSeconds((transferSettings?.Read() ?? TransferSettings.FromEnvironmentDefaults()).SecondaryBuildStallSeconds);
    /// <summary>Instead of the setting, which begins at two minutes; used only by tests.</summary>
    internal TimeSpan? StallWindow { get; set; }
    /// <summary>How long a run that was cancelled gets to end; tests shorten it.</summary>
    internal TimeSpan CancelPatience { get; set; } = TimeSpan.FromMinutes(1);
    /// <summary>Between two questions for work, and after one that did not get through; tests shorten both.</summary>
    internal TimeSpan PollPause { get; set; } = TimeSpan.FromSeconds(1);
    internal TimeSpan RetryPause { get; set; } = TimeSpan.FromSeconds(5);
    private readonly string _primaryEndpoint = (Environment.GetEnvironmentVariable("MATBU_PRIMARY_ENDPOINT") ?? "").TrimEnd('/');
    private readonly string? _token = Environment.GetEnvironmentVariable("MATBU_INSTANCE_TOKEN");
    /// <summary>How long a small request may take in all; tests shorten it.</summary>
    internal TimeSpan RequestLimit { get; set; } = MatBuLine.SmallRequest;
    /// <summary>How long a block may stand still on its way, and how long the Primary may take to store it; tests shorten it.</summary>
    internal TimeSpan BlockSilence { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>The same for the list of all files, which the Primary compares with the last one before it answers.</summary>
    internal TimeSpan CatalogueSilence { get; set; } = TimeSpan.FromMinutes(10);
    // The Primary reads what it already has before it answers.
    private static readonly TimeSpan CheckLimit = TimeSpan.FromMinutes(2);
    // How long a request is repeated while the Primary is not reachable (a restart, a broken line).
    private static readonly TimeSpan RetryPatience = TimeSpan.FromMinutes(10);
    // The work is done then, and the Primary waits for a site that is out of contact as long as this.
    private static readonly TimeSpan CompletionPatience = new RepositoryConnectionOptions().Patience;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(1);
    private readonly ConcurrentDictionary<long, (long SentAt, string Phase)> _lastProgress = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("MATBU_INSTANCE_ROLE"), "Secondary", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
            return;
        }
        if (string.IsNullOrWhiteSpace(_primaryEndpoint) || string.IsNullOrWhiteSpace(_token))
        {
            logger.LogError("Secondary connection is not configured: MATBU_PRIMARY_ENDPOINT and MATBU_INSTANCE_TOKEN are required");
            await Task.Delay(Timeout.Infinite, stoppingToken);
            return;
        }

        logger.LogInformation("Secondary outbound connection worker started; connecting to {PrimaryEndpoint}", _primaryEndpoint);
        var client = httpClientFactory.CreateClient("PrimaryConnection");
        // Every request has a limit of its own; a block takes as long as the line needs for it.
        client.Timeout = Timeout.InfiniteTimeSpan;
        // Null while the Primary answers. Only a change is worth a line: it is asked every second, and it may be away for days.
        string? problem = "not asked yet";
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var command = await PollAsync(client, stoppingToken);
                if (problem is not null) logger.LogInformation("Connected to the Primary");
                problem = null;
                if (command is null) await Task.Delay(PollPause, stoppingToken);
                else Start(client, command, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (problem != ex.Message) logger.LogWarning(ex, "No connection to the Primary; trying again until it answers");
                problem = ex.Message;
                Interlocked.Exchange(ref _unreachableAt, Stopwatch.GetTimestamp());
                await Task.Delay(RetryPause, stoppingToken);
            }
        }
        await WaitForCommandsAsync();
    }

    private async Task<SecondaryCommandEnvelope?> PollAsync(HttpClient client, CancellationToken cancellationToken)
    {
        if (await AskAsync() is not { } command) return null;
        if (command.KnownKind is { } kind) return new SecondaryCommandEnvelope(command.Id, kind, command.TransferId, command.PayloadJson);

        // Answered, or the Primary would hand it out again and again while its job waits.
        logger.LogWarning("Command {CommandId} of the Primary is of an unknown kind: {Kind}", command.Id, command.Kind);
        await CompleteAsync(client, command.Id, false, "", $"Diese Secondary kennt den Befehl '{command.Kind}' nicht. Bitte MatBu auf der Secondary auf den Stand der Primary bringen.", cancellationToken);
        return null;

        async Task<PolledCommand?> AskAsync()
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RequestLimit);
            try
            {
                using var request = CreateRequest(HttpMethod.Post, "/api/secondary/poll");
                request.Headers.TryAddWithoutValidation(MatBuCapabilities.VersionHeader, MatBuVersion.Current);
                request.Headers.TryAddWithoutValidation(MatBuCapabilities.CapabilitiesHeader, MatBuCapabilities.All);
                using var response = await client.SendAsync(request, limit.Token);
                if (response.StatusCode == HttpStatusCode.NoContent) return null;
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadFromJsonAsync<PolledCommand>(JsonOptions, limit.Token);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested) { throw new IOException("It has not answered in time.", ex); }
        }
    }

    /// <summary>A command as it arrives: a newer Primary may send a kind this version does not have, and that must not end the reading.</summary>
    private sealed record PolledCommand(long Id, JsonElement Kind, string TransferId, string PayloadJson)
    {
        public SecondaryCommandKind? KnownKind => Enum.TryParse<SecondaryCommandKind>(Kind.ToString(), ignoreCase: true, out var kind) && Enum.IsDefined(kind) ? kind : null;
    }

    private async Task HandleAsync(HttpClient client, RunningCommand running, Task turn, Task earlier, CancellationToken appCancellation)
    {
        var command = running.Envelope;
        var cancellationToken = running.Token;
        try
        {
            await WaitForTurnAsync(client, command.Id, turn, earlier, cancellationToken);
            switch (command.Kind)
            {
                case SecondaryCommandKind.ObjectTest:
                {
                    var request = JsonSerializer.Deserialize<GatewayObjectTestRequest>(command.PayloadJson) ?? throw new InvalidOperationException("Object-Test-Payload fehlt.");
                    var result = await tester.TestAsync(new BackupObject { Kind = request.Kind, Direction = request.Direction, Location = request.Location }, request.SmbUsername, request.SmbPassword, cancellationToken);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(result), "", cancellationToken);
                    break;
                }
                case SecondaryCommandKind.BrowseSource:
                {
                    var request = JsonSerializer.Deserialize<SourceBrowseRequest>(command.PayloadJson, JsonOptions) ?? throw new InvalidOperationException("Browse-Payload fehlt.");
                    var source = new BackupObject { Kind = request.Kind, Direction = ObjectDirection.Source, Location = request.Location };
                    (string Username, string Password)? credential = string.IsNullOrWhiteSpace(request.SmbUsername) || request.SmbPassword is null ? null : (request.SmbUsername!, request.SmbPassword!);
                    var result = await sourceBrowser.BrowseAsync(source, request.Path, credential, cancellationToken);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(result, JsonOptions), "", cancellationToken);
                    break;
                }
                case SecondaryCommandKind.CreateProxmoxNativeBackup:
                {
                    var request = JsonSerializer.Deserialize<ProxmoxNativeBackupRequest>(command.PayloadJson, JsonOptions)
                        ?? throw new InvalidOperationException("Proxmox-Native-Payload fehlt.");
                    var result = await proxmoxNative.ExecuteAsync(
                        request,
                        heartbeatCancellation => ProgressAsync(client, command.Id, 0, 0, 0, heartbeatCancellation),
                        cancellationToken);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(result, JsonOptions), "", cancellationToken);
                    break;
                }
                case SecondaryCommandKind.ExportSource:
                {
                    var payload = JsonSerializer.Deserialize<SecondaryExportPayload>(command.PayloadJson) ?? throw new InvalidOperationException("Export-Payload fehlt.");
                    try { await ExportSourceAsync(client, command, payload, cancellationToken); }
                    catch (SourceChangedException ex)
                    {
                        logger.LogInformation("Transfer {TransferId} starts again: {Reason}", command.TransferId, ex.Message);
                        transfers.CleanupSourceArtifacts(command.TransferId);
                        await ExportSourceAsync(client, command, payload, cancellationToken);
                    }
                    var metrics = transfers.GetSourceMetrics(command.TransferId);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(metrics), "", cancellationToken);
                    transfers.CleanupSourceArtifacts(command.TransferId);
                    break;
                }
                case SecondaryCommandKind.ImportTarget:
                {
                    var payload = JsonSerializer.Deserialize<SecondaryImportPayload>(command.PayloadJson) ?? throw new InvalidOperationException("Import-Payload fehlt.");
                    var destination = await PullTargetAsync(client, command, payload, cancellationToken);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(destination), "", cancellationToken);
                    break;
                }
                case SecondaryCommandKind.ImportStreamingTarget:
                {
                    var payload = JsonSerializer.Deserialize<SecondaryStreamingImportPayload>(command.PayloadJson)
                        ?? throw new InvalidOperationException("Streaming-Import-Payload fehlt.");
                    var destination = await PullStreamingTargetAsync(client, command, payload, cancellationToken);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(destination), "", cancellationToken);
                    break;
                }
                case SecondaryCommandKind.StreamSourceToTarget:
                {
                    var payload = JsonSerializer.Deserialize<SecondaryLocalStreamingPayload>(command.PayloadJson)
                        ?? throw new InvalidOperationException("Lokales Streaming-Payload fehlt.");
                    var result = await StreamLocalSourceToTargetAsync(client, command, payload, cancellationToken);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(result), "", cancellationToken);
                    transfers.CleanupSourceArtifacts(command.TransferId);
                    break;
                }
                case SecondaryCommandKind.ExportArchive:
                {
                    var payload = JsonSerializer.Deserialize<SecondaryArchiveExportPayload>(command.PayloadJson) ?? throw new InvalidOperationException("Restore-Export-Payload fehlt.");
                    var prepared = await RunWithHeartbeatAsync(client, command.Id, 0, 0, 0, JobPhase.Reading,
                        ct => restoreArchives.PrepareSecondaryExportAsync(payload, command.TransferId, ct),
                        StillAnswers(payload.Kind, payload.Location, payload.SmbUsername, payload.SmbPassword), cancellationToken);
                    try
                    {
                        var length = new FileInfo(prepared.ArchivePath).Length;
                        await PushSourceAsync(client, command, prepared.ArchivePath, 0, length, cancellationToken);
                        await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(new { Bytes = length }), "", cancellationToken);
                    }
                    finally
                    {
                        if (prepared.DeleteAfter)
                        {
                            try { File.Delete(prepared.ArchivePath); } catch { }
                        }
                    }
                    break;
                }
                case SecondaryCommandKind.ApplyRestore:
                {
                    var payload = JsonSerializer.Deserialize<SecondaryRestorePayload>(command.PayloadJson) ?? throw new InvalidOperationException("Restore-Payload fehlt.");
                    var archive = await PullArchiveAsync(client, command, payload.Target.TaskId, payload.TotalBytes, payload.Sha256, cancellationToken);
                    try
                    {
                        await RunWithHeartbeatAsync(client, command.Id, payload.TotalBytes, payload.TotalBytes, 0, JobPhase.Writing, async ct =>
                        {
                            await archiveService.ApplyRestoreArchiveAsync(payload.Target.Kind, payload.Target.Location, archive, ct);
                            return true;
                            // Docker tells nothing about a volume.
                        }, payload.Target.Kind == ObjectKind.DockerVolume ? TakesTimeFor(payload.TotalBytes) : StillAnswers(payload.Target), cancellationToken);
                        var destination = FormatRestoreDestination(payload.Target, payload.RestoreFolderName);
                        await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(destination), "", cancellationToken);
                    }
                    finally
                    {
                        try { File.Delete(archive); } catch { }
                    }
                    break;
                }
                case SecondaryCommandKind.PrepareIncrementalSource:
                {
                    var payload = JsonSerializer.Deserialize<IncrementalSourceCommandPayload>(command.PayloadJson, JsonOptions)
                        ?? throw new InvalidOperationException("Incremental-Source-Payload fehlt.");
                    var source = new BackupObject
                    {
                        Kind = payload.Source.Kind,
                        Direction = ObjectDirection.Source,
                        Location = payload.Source.Location
                    };
                    (string Username, string Password)? credential = string.IsNullOrWhiteSpace(payload.Source.SmbUsername) || payload.Source.SmbPassword is null
                        ? null
                        : (payload.Source.SmbUsername!, payload.Source.SmbPassword!);
                    long scanned = 0;
                    var preparation = await RunWithHeartbeatAsync(client, command.Id, 0, 0, 0, JobPhase.Reading,
                        ct => incrementalSources.PrepareAsync(
                            source,
                            credential,
                            payload.TaskToken,
                            command.TransferId,
                            payload.ChunkSizeMiB,
                            ct,
                            payload.Source.IncludedPaths,
                            bytes => Interlocked.Exchange(ref scanned, bytes)),
                        () => Interlocked.Read(ref scanned),
                        cancellationToken, Counted.Read);
                    preparation.Manifest.Method = payload.Method;
                    var accepted = await RunWithHeartbeatAsync(client, command.Id, 0, preparation.Manifest.TotalBytes, preparation.Manifest.TotalBytes, JobPhase.Transferring,
                        ct => UploadIncrementalManifestAsync(client, command.TransferId, preparation.Manifest, ct), HasItsOwnLimit, cancellationToken);
                    await PushIncrementalChunksAsync(client, command, preparation, accepted, cancellationToken);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(accepted with { MissingHashes = [] }, JsonOptions), "", cancellationToken);
                    TryDeleteDirectory(preparation.WorkingDirectory);
                    break;
                }
                case SecondaryCommandKind.ApplyIncrementalTarget:
                {
                    var payload = JsonSerializer.Deserialize<IncrementalTargetCommandPayload>(command.PayloadJson, JsonOptions)
                        ?? throw new InvalidOperationException("Incremental-Target-Payload fehlt.");
                    var manifest = await PullIncrementalManifestAndChunksAsync(client, command, cancellationToken);
                    var previous = await incrementalRepository.LoadPreviousManifestAsync(payload.TaskToken, cancellationToken);
                    var task = new BackupTask
                    {
                        Id = payload.TaskId,
                        Token = payload.TaskToken,
                        Method = manifest.Method,
                        ChunkSizeMiB = Math.Max(1, manifest.ChunkSizeBytes / 1024 / 1024)
                    };
                    var target = new BackupObject
                    {
                        Id = payload.Target.TaskId,
                        Kind = payload.Target.Kind,
                        Direction = ObjectDirection.Target,
                        Location = payload.Target.Location
                    };
                    var job = new TransferJob
                    {
                        Id = payload.JobId,
                        TaskId = payload.TaskId,
                        TaskToken = payload.TaskToken,
                        TransferId = command.TransferId,
                        Method = manifest.Method
                    };
                    (string Username, string Password)? credential = string.IsNullOrWhiteSpace(payload.Target.SmbUsername) || payload.Target.SmbPassword is null
                        ? null
                        : (payload.Target.SmbUsername!, payload.Target.SmbPassword!);
                    var result = await RunWithHeartbeatAsync(client, command.Id, manifest.StoredBytes, manifest.StoredBytes, 0, JobPhase.Writing,
                        ct => incrementalRepository.ApplyWithoutPrimaryCatalogAsync(task, target, job, manifest, previous, credential, ct), StillAnswers(payload.Target), cancellationToken);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(result, JsonOptions), "", cancellationToken);
                    TryDeleteDirectory(incrementalSources.TransferDirectory(command.TransferId));
                    break;
                }
                case SecondaryCommandKind.ExportIncrementalSnapshot:
                {
                    var payload = JsonSerializer.Deserialize<IncrementalSnapshotExportPayload>(command.PayloadJson, JsonOptions)
                        ?? throw new InvalidOperationException("Incremental-Snapshot-Export-Payload fehlt.");
                    var task = new BackupTask
                    {
                        Id = payload.TaskId,
                        Token = payload.TaskToken,
                        Method = BackupMethod.ReverseIncremental
                    };
                    var target = new BackupObject
                    {
                        Kind = payload.Target.Kind,
                        Direction = ObjectDirection.Target,
                        Location = payload.Target.Location
                    };
                    (string Username, string Password)? credential = string.IsNullOrWhiteSpace(payload.Target.SmbUsername) || payload.Target.SmbPassword is null
                        ? null
                        : (payload.Target.SmbUsername!, payload.Target.SmbPassword!);
                    var outputPath = Path.Combine(archiveService.CacheDirectory, $"incremental-export-{command.TransferId}.tar");
                    try
                    {
                        await RunWithHeartbeatAsync(client, command.Id, 0, 0, 0, JobPhase.Reading, async ct =>
                        {
                            await incrementalRepository.CreateSnapshotArchiveAsync(task, target, payload.SnapshotToken, credential, outputPath, ct);
                            return true;
                        }, StillAnswers(payload.Target), cancellationToken);
                        var length = new FileInfo(outputPath).Length;
                        await PushSourceAsync(client, command, outputPath, 0, length, cancellationToken);
                        await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(new { Bytes = length }), "", cancellationToken);
                    }
                    finally { try { File.Delete(outputPath); } catch { } }
                    break;
                }
                case SecondaryCommandKind.ApplyRetention:
                {
                    var payload = JsonSerializer.Deserialize<RetentionCleanupPayload>(command.PayloadJson, JsonOptions)
                        ?? throw new InvalidOperationException("Retention-Payload fehlt.");
                    var task = new BackupTask
                    {
                        Id = payload.TaskId,
                        Token = payload.TaskToken,
                        Retention = payload.Retention
                    };
                    var target = new BackupObject
                    {
                        Kind = payload.Target.Kind,
                        Direction = ObjectDirection.Target,
                        Location = payload.Target.Location
                    };
                    (string Username, string Password)? credential = string.IsNullOrWhiteSpace(payload.Target.SmbUsername) || payload.Target.SmbPassword is null
                        ? null
                        : (payload.Target.SmbUsername!, payload.Target.SmbPassword!);
                    var result = await RunWithHeartbeatAsync(client, command.Id, 0, 0, 0, JobPhase.Retention,
                        ct => retentionService.ApplyPhysicalAsync(
                            task,
                            target,
                            payload.ExpiredVersions,
                            payload.RetainedSnapshotTokens,
                            credential,
                            ct),
                        StillAnswers(payload.Target), cancellationToken);
                    await CompleteAsync(client, command.Id, true, JsonSerializer.Serialize(result, JsonOptions), "", cancellationToken);
                    break;
                }
                case SecondaryCommandKind.CreateRepositorySnapshot:
                    await CompleteAsync(client, command.Id, true, await CreateSnapshotAsync(client, command, cancellationToken), "", cancellationToken);
                    break;
                case SecondaryCommandKind.TriggerProxmoxBackup:
                    await CompleteAsync(client, command.Id, true, await TriggerProxmoxAsync(client, command, cancellationToken), "", cancellationToken);
                    break;
                case SecondaryCommandKind.ConfigureProxmoxReceiver:
                    await CompleteAsync(client, command.Id, true, await ConfigureReceiverAsync(command, cancellationToken), "", cancellationToken);
                    break;
                case SecondaryCommandKind.ConfigureTimeMachine:
                    await CompleteAsync(client, command.Id, true, await ConfigureTimeMachineAsync(command, cancellationToken), "", cancellationToken);
                    break;
                case SecondaryCommandKind.RestoreRepositorySnapshot:
                    await CompleteAsync(client, command.Id, true, await RestoreSnapshotAsync(client, command, cancellationToken), "", cancellationToken);
                    break;
                default: throw new InvalidOperationException($"Unbekannter Secondary-Befehl: {command.Kind}");
            }
        }
        catch (OperationCanceledException) when (appCancellation.IsCancellationRequested) { }
        catch (Exception ex) when (running.StopReason is { } reason)
        {
            // Report it (Complete maps a cancel to "Cancelled" via the command flag) and reclaim the secondary's
            // source cache. The command handlers' own finally blocks release any lease.
            if (reason == CancelledByUser) logger.LogInformation("Secondary command {CommandId} was cancelled by the user", command.Id);
            else logger.LogWarning(ex, "Secondary command {CommandId} was ended: {Reason}", command.Id, reason);
            if (command.Kind is SecondaryCommandKind.ExportSource or SecondaryCommandKind.StreamSourceToTarget
                && Guid.TryParse(command.TransferId, out _))
            {
                try { transfers.CleanupSourceArtifacts(command.TransferId); } catch (Exception cleanupEx) { logger.LogWarning(cleanupEx, "Cancel cleanup failed for {CommandId}", command.Id); }
            }
            await TryCompleteAsync(reason);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Secondary command {CommandId} failed", command.Id);
            await TryCompleteAsync(MemoryShare.Explain(ex));
        }
        finally
        {
            _commands.TryRemove(command.Id, out _);
            _lastProgress.TryRemove(command.Id, out _);
            running.Dispose();
        }

        async Task TryCompleteAsync(string error)
        {
            try { await CompleteAsync(client, command.Id, false, "", error, appCancellation); }
            catch (OperationCanceledException) when (appCancellation.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogWarning(ex, "Command {CommandId} could not be answered; the Primary hands it out again", command.Id); }
        }
    }

    private async Task ExportSourceAsync(HttpClient client, SecondaryCommandEnvelope command, SecondaryExportPayload payload, CancellationToken cancellationToken)
    {
        ArchiveProgress latest = new(0, 0, 0, 0, 0);
        using var build = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        transfers.ResetBackpressure(command.TransferId);
        var preparation = transfers.PrepareSourceArchiveAsync(
            payload.Source,
            payload.Consistency,
            build.Token,
            progress => latest = progress,
            enableBackpressure: true);
        try { await PushGrowingSourceAsync(client, command, preparation, payload.JobId, () => latest, cancellationToken); }
        finally { await StopBuildAsync(build, preparation); }
    }

    /// <summary>
    /// Ends the archive build of a command that is over. Left alone it would go on reading the source, or wait forever for a transfer that
    /// drains it, and hold the lock the next attempt of the same transfer needs.
    /// </summary>
    private async Task StopBuildAsync(CancellationTokenSource build, Task<string> preparation)
    {
        if (preparation.IsCompletedSuccessfully) return;
        build.Cancel();
        try { await preparation.WaitAsync(TimeSpan.FromMinutes(1)); }
        catch (TimeoutException) { logger.LogWarning("The archive build did not stop within a minute after its transfer ended"); }
        catch { /* the command already reports why it ended */ }
    }

    private async Task<SecondaryLocalStreamingResult> StreamLocalSourceToTargetAsync(
        HttpClient client,
        SecondaryCommandEnvelope command,
        SecondaryLocalStreamingPayload payload,
        CancellationToken cancellationToken)
    {
        ArchiveProgress latest = new(0, 0, 0, 0, 0);
        // Reset any stale target checkpoint from a previous failed attempt: with the sparse cache the source
        // archive is rebuilt from scratch on retry and may differ byte-for-byte, so resuming onto an old
        // target partial would splice mismatched content. Always restart the target from offset 0.
        await RemoveObsoleteAsync(payload.Target, cancellationToken);
        await transfers.ResetStreamingTargetAsync(command.TransferId, payload.Target, cancellationToken);
        using var build = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        transfers.ResetBackpressure(command.TransferId);
        var preparation = transfers.PrepareSourceArchiveAsync(
            payload.Source,
            payload.Consistency,
            build.Token,
            progress => latest = progress,
            enableBackpressure: true);
        try { return await StreamGrowingArchiveToTargetAsync(client, command, payload, preparation, () => latest, cancellationToken); }
        finally { await StopBuildAsync(build, preparation); }
    }

    private async Task<SecondaryLocalStreamingResult> StreamGrowingArchiveToTargetAsync(
        HttpClient client,
        SecondaryCommandEnvelope command,
        SecondaryLocalStreamingPayload payload,
        Task<string> preparation,
        Func<ArchiveProgress> progress,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var syncSpeed = new SpeedWindow();
        long synced = 0;
        long releasedUpTo = 0;
        long lastObservedAvailable = -1;
        long lastSourceBytes = -1;
        var lastHeartbeat = started.Elapsed;
        GatewayStreamingWriteResult? write = null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var latest = progress();
            var finalPath = transfers.SourceArchivePath(command.TransferId);
            var buildingPath = transfers.SourceBuildingPath(command.TransferId);
            var availablePath = File.Exists(finalPath) ? finalPath : buildingPath;
            var available = TryGetFileLength(availablePath);
            if (available > synced)
            {
                // A single tail copy can be up to the backpressure high watermark; pump heartbeats during it
                // so a slow target does not trip the idle watchdog mid-copy.
                try
                {
                    write = await RunWithHeartbeatAsync(
                        client, command.Id, synced, latest.EstimatedStoredBytes, latest.SourceBytes, JobPhase.Writing,
                        ct => transfers.SyncTargetCheckpointAsync(command.TransferId, payload.Target, availablePath, final: false, ct),
                        StillAnswers(payload.Target), cancellationToken);
                }
                catch (FileNotFoundException) when (File.Exists(finalPath))
                {
                    continue;
                }
                // What is really on the target, which may be more than was there before the copy began.
                synced = write.WrittenBytes;
                // Release the producer (backpressure) and reclaim the transferred cache region on disk.
                transfers.ReportConsumed(command.TransferId, synced);
                releasedUpTo = transfers.ReleaseConsumedSpace(availablePath, synced, releasedUpTo);
                var speed = syncSpeed.Sample(synced);
                var estimate = latest.EstimatedStoredBytes > 0 ? latest.EstimatedStoredBytes : synced;
                await ProgressAsync(client, command.Id, synced, estimate, speed, cancellationToken, latest.SourceBytes, write.WrittenBytes, latest.SpeedBytesPerSecond, speed, JobPhase.Writing, latest.EstimatedSourceBytes, latest.EstimatedStoredBytes);
                continue;
            }
            if (!preparation.IsCompleted)
            {
                // Liveness = the source is still being read/compressed (SourceBytes grows), the cache file
                // grows, or we are deliberately throttled. File length alone misses long compressible spans.
                if (available > lastObservedAvailable || latest.SourceBytes > lastSourceBytes || transfers.IsThrottled(command.TransferId)) MarkMoved(command.Id);
                lastObservedAvailable = Math.Max(lastObservedAvailable, available);
                lastSourceBytes = Math.Max(lastSourceBytes, latest.SourceBytes);
                if (started.Elapsed - lastHeartbeat >= HeartbeatInterval)
                {
                    var phase = transfers.IsThrottled(command.TransferId) ? JobPhase.ReadPausedSlowTransfer : JobPhase.Reading;
                    await ProgressAsync(client, command.Id, synced, latest.EstimatedStoredBytes, 0, cancellationToken, latest.SourceBytes, write?.WrittenBytes ?? 0, latest.SpeedBytesPerSecond, 0, phase, latest.EstimatedSourceBytes, latest.EstimatedStoredBytes, hasMoved: false);
                    lastHeartbeat = started.Elapsed;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                continue;
            }

            var archive = await preparation;
            var metrics = transfers.GetSourceMetrics(command.TransferId);
            write = await RunWithHeartbeatAsync(
                client, command.Id, metrics.StoredBytes, metrics.StoredBytes, metrics.SourceBytes, JobPhase.Finalizing,
                ct => transfers.SyncTargetCheckpointAsync(command.TransferId, payload.Target, archive, final: true, ct, metrics.StoredBytes, metrics.Sha256),
                StillAnswers(payload.Target), cancellationToken);
            await ProgressAsync(client, command.Id, metrics.StoredBytes, metrics.StoredBytes, 0, cancellationToken, metrics.SourceBytes, write.WrittenBytes, 0, 0, JobPhase.Finalizing, metrics.SourceBytes, metrics.StoredBytes);
            return new SecondaryLocalStreamingResult(metrics, write.Destination);
        }
    }

    private async Task PushGrowingSourceAsync(
        HttpClient client,
        SecondaryCommandEnvelope command,
        Task<string> preparation,
        long jobId,
        Func<ArchiveProgress> progress,
        CancellationToken cancellationToken)
    {
        var offset = await GetOffsetAsync(client, $"/api/secondary/transfers/{command.TransferId}/source-status", cancellationToken);
        var started = Stopwatch.StartNew();
        var uploadSpeed = new SpeedWindow();
        long releasedUpTo = 0;
        long lastObservedAvailable = -1;
        long lastSourceBytes = -1;
        var lastHeartbeat = started.Elapsed;
        // Continuing an earlier run: the archive is built again from the first byte, so its beginning is compared with what the Primary already
        // has. "verified" is how far that beginning has been read; from the checkpoint on nothing is compared, everything is sent.
        using var prefix = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long verified = 0;
        var resuming = offset > 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Asked before the size: an archive that is complete here has its last bytes in "available" too.
            var complete = preparation.IsCompletedSuccessfully;
            var finalPath = transfers.SourceArchivePath(command.TransferId);
            var buildingPath = transfers.SourceBuildingPath(command.TransferId);
            var availablePath = File.Exists(finalPath) ? finalPath : buildingPath;
            var available = TryGetFileLength(availablePath);

            if (resuming && verified < Math.Min(offset, available))
            {
                var buffer = await TryReadArchiveAsync(availablePath, finalPath, verified, (int)Math.Min(ChunkSize, Math.Min(offset, available) - verified), cancellationToken);
                if (buffer is null) continue;
                prefix.AppendData(buffer);
                verified += buffer.Length;
                transfers.ReportConsumed(command.TransferId, verified);
                releasedUpTo = transfers.ReleaseConsumedSpace(availablePath, verified, releasedUpTo);
                var current = progress();
                await ProgressAsync(client, command.Id, offset, current.EstimatedStoredBytes, 0, cancellationToken, current.SourceBytes, 0, current.SpeedBytesPerSecond, 0, JobPhase.Resuming, current.EstimatedSourceBytes, current.EstimatedStoredBytes);
                continue;
            }

            // The new archive reached the checkpoint, or it is complete and even shorter.
            if (resuming && (verified == offset || complete))
            {
                await RunWithHeartbeatAsync(client, command.Id, offset, progress().EstimatedStoredBytes, progress().SourceBytes, JobPhase.Resuming, async ct =>
                {
                    await EnsureResumableAsync(client, command.TransferId, offset, Convert.ToHexStringLower(prefix.GetHashAndReset()), ct);
                    return true;
                }, TakesTimeFor(offset), cancellationToken);
                resuming = false;
                continue;
            }

            if (!resuming && offset < available)
            {
                var buffer = await TryReadArchiveAsync(availablePath, finalPath, offset, (int)Math.Min(ChunkSize, available - offset), cancellationToken);
                if (buffer is null) continue;

                var result = await SendSourceBlockAsync(client, command, jobId, offset, -1, "", buffer, cancellationToken);
                if (!result.Success && result.Offset == offset) throw new IOException(result.Message);
                // The primary is the authoritative offset, but a BACKWARD jump mid-session means it reset the
                // target; our own source cache has already been sparse-punched up to `offset`, so re-reading
                // from an earlier offset would return zeros from a hole. Fail fatally and let the retry rebuild.
                if (result.Offset < offset)
                    throw new IOException("Primary hat den Offset zurueckgesetzt; der Transfer wird neu aufgebaut.");
                offset = result.Offset;
                transfers.ReportConsumed(command.TransferId, offset);
                releasedUpTo = transfers.ReleaseConsumedSpace(availablePath, offset, releasedUpTo);
                var current = progress();
                var speed = uploadSpeed.Sample(offset);
                var estimatedTotal = current.EstimatedStoredBytes > 0 ? current.EstimatedStoredBytes : Math.Max(offset, current.StoredBytes);
                var phase = transfers.IsThrottled(command.TransferId) ? JobPhase.ReadPausedSlowTransfer : JobPhase.Transferring;
                await ProgressAsync(
                    client,
                    command.Id,
                    offset,
                    estimatedTotal,
                    speed,
                    cancellationToken,
                    current.SourceBytes,
                    0,
                    current.SpeedBytesPerSecond,
                    0,
                    phase,
                    current.EstimatedSourceBytes,
                    current.EstimatedStoredBytes);
                continue;
            }

            if (!preparation.IsCompleted)
            {
                transfers.ReportConsumed(command.TransferId, resuming ? verified : offset);
                var current = progress();
                if (available > lastObservedAvailable || current.SourceBytes > lastSourceBytes || transfers.IsThrottled(command.TransferId)) MarkMoved(command.Id);
                lastObservedAvailable = Math.Max(lastObservedAvailable, available);
                lastSourceBytes = Math.Max(lastSourceBytes, current.SourceBytes);
                if (started.Elapsed - lastHeartbeat >= HeartbeatInterval)
                {
                    var phase = resuming ? JobPhase.Resuming : transfers.IsThrottled(command.TransferId) ? JobPhase.ReadPausedSlowTransfer : JobPhase.Reading;
                    await ProgressAsync(client, command.Id, offset, current.EstimatedStoredBytes, 0, cancellationToken, current.SourceBytes, 0, current.SpeedBytesPerSecond, 0, phase, current.EstimatedSourceBytes, current.EstimatedStoredBytes, hasMoved: false);
                    lastHeartbeat = started.Elapsed;
                }
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
                continue;
            }

            var archivePath = await preparation;
            var total = new FileInfo(archivePath).Length;
            if (resuming || !complete || offset < total) continue;
            var metrics = transfers.GetSourceMetrics(command.TransferId);
            await FinishSourceAsync(client, command, jobId, total, metrics.Sha256, metrics.SourceBytes, cancellationToken);
            var finalProgress = progress();
            await ProgressAsync(
                client,
                command.Id,
                total,
                total,
                (long)(total / Math.Max(0.001, started.Elapsed.TotalSeconds)),
                cancellationToken,
                finalProgress.SourceBytes > 0 ? finalProgress.SourceBytes : metrics.SourceBytes,
                total,
                0,
                0,
                JobPhase.Finalizing,
                metrics.SourceBytes,
                metrics.StoredBytes);
            return;
        }
    }

    /// <summary>Reads a block of the growing archive; null when it was renamed to its final name in this moment.</summary>
    private static async Task<byte[]?> TryReadArchiveAsync(string path, string finalPath, long offset, int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        try
        {
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            input.Position = offset;
            await input.ReadExactlyAsync(buffer, cancellationToken);
            return buffer;
        }
        catch (FileNotFoundException) when (File.Exists(finalPath)) { return null; }
    }

    /// <summary>Returns when the transfer may continue at the checkpoint; throws <see cref="SourceChangedException"/> when it starts from 0.</summary>
    private async Task EnsureResumableAsync(HttpClient client, string transferId, long offset, string sha256, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var response = await SendAsync(client, _ =>
            {
                var request = CreateRequest(HttpMethod.Post, $"/api/secondary/transfers/{transferId}/source-resume");
                request.Content = JsonContent.Create(new GatewayResumeRequest(offset, sha256));
                return request;
            }, cancellationToken, CheckLimit);
            // A Primary from before this check: the checksum at the end decides, as it always did there.
            if (response.StatusCode == HttpStatusCode.NotFound) return;
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<GatewayUploadResult>(cancellationToken) ?? throw new IOException("Primary antwortete ohne Checkpoint-Status.");
            if (result.Pending) continue;
            if (result.Success) return;
            if (result.Offset == offset) throw new IOException(result.Message);
            throw new SourceChangedException(result.Message);
        }
    }

    /// <summary>Asks the Primary to check and publish what it received; the check of a large archive takes several requests.</summary>
    private async Task FinishSourceAsync(HttpClient client, SecondaryCommandEnvelope command, long jobId, long total, string sha256, long sourceBytes, CancellationToken cancellationToken)
    {
        var result = await RunWithHeartbeatAsync(client, command.Id, total, total, sourceBytes, JobPhase.Integrity, async ct =>
        {
            while (true)
            {
                var answer = await SendSourceChunkAsync(client, command, jobId, total, total, sha256, true, [], ct);
                if (!answer.Pending) return answer;
            }
        }, TakesTimeFor(total), cancellationToken);
        if (!result.Success || !result.Completed) throw new IOException(result.Message);
    }

    /// <summary>
    /// Beside others a block takes minutes on a slow line, and a proxy in between passes nothing on before it has all of it: that the command is alive the Primary hears only
    /// from here, as long as the block moves.
    /// </summary>
    private async Task<GatewayUploadResult> SendSourceBlockAsync(HttpClient client, SecondaryCommandEnvelope command, long jobId, long offset, long total, string sha256, byte[] buffer, CancellationToken cancellationToken)
    {
        long sent = 0;
        return await RunWithHeartbeatAsync(client, command.Id, offset, Math.Max(total, 0), 0, "",
            ct => SendSourceChunkAsync(client, command, jobId, offset, total, sha256, false, buffer, ct, count => Interlocked.Add(ref sent, count)),
            () => Interlocked.Read(ref sent), cancellationToken, onlyWhenMoved: true);
    }

    private async Task<GatewayUploadResult> SendSourceChunkAsync(
        HttpClient client,
        SecondaryCommandEnvelope command,
        long jobId,
        long offset,
        long total,
        string sha256,
        bool final,
        byte[] buffer,
        CancellationToken cancellationToken,
        Action<int>? moved = null)
    {
        // Sent again after an error, the block meets a checkpoint that already moved on; the Primary answers with that and nothing is doubled.
        using var response = await SendAsync(client, guard =>
        {
            var request = CreateRequest(HttpMethod.Put, $"/api/secondary/transfers/{command.TransferId}/source");
            request.Headers.Add("X-MatBu-Transfer-Offset", offset.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("X-MatBu-Transfer-Final", final.ToString());
            request.Headers.Add("X-MatBu-Transfer-Job-Id", jobId.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("X-MatBu-Transfer-Total", total.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("X-MatBu-Transfer-Sha256", sha256);
            if (final) request.Headers.Add("X-MatBu-Transfer-Async", "true");
            request.Content = BlockContent(new MemoryStream(buffer), count =>
            {
                guard.Moved();
                moved?.Invoke(count);
            });
            return request;
        }, cancellationToken, BlockSilence);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<GatewayUploadResult>(cancellationToken)
            ?? throw new IOException("Primary antwortete ohne Source-Status.");
    }

    private async Task PushSourceAsync(HttpClient client, SecondaryCommandEnvelope command, string archivePath, long jobId, long total, CancellationToken cancellationToken)
    {
        var (sha256, offset) = await RunWithHeartbeatAsync(client, command.Id, 0, total, 0, JobPhase.Integrity, async ct =>
        {
            var hash = await ArchiveIntegrity.ComputeSha256Async(archivePath, ct);
            return (hash, await GetOffsetAsync(client, $"/api/secondary/transfers/{command.TransferId}/source-status?sha256={hash}", ct));
        }, TakesTimeFor(total), cancellationToken);
        var started = Stopwatch.StartNew();
        while (offset < total)
        {
            var buffer = new byte[(int)Math.Min(ChunkSize, total - offset)];
            await using (var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                input.Position = offset;
                await input.ReadExactlyAsync(buffer, cancellationToken);
            }
            var result = await SendSourceBlockAsync(client, command, jobId, offset, total, sha256, buffer, cancellationToken);
            if (!result.Success && result.Offset == offset) throw new IOException(result.Message);
            offset = result.Offset;
            var speed = (long)(offset / Math.Max(0.001, started.Elapsed.TotalSeconds));
            await ProgressAsync(client, command.Id, offset, total, speed, cancellationToken);
        }
        await FinishSourceAsync(client, command, jobId, total, sha256, 0, cancellationToken);
    }

    private async Task<IncrementalManifestUploadResult> UploadIncrementalManifestAsync(
        HttpClient client,
        string transferId,
        IncrementalBackupManifest manifest,
        CancellationToken cancellationToken)
    {
        using var response = await SendAsync(client, guard =>
        {
            var request = CreateRequest(HttpMethod.Post, $"/api/secondary/transfers/{transferId}/incremental-manifest");
            request.Content = new ThroughContent(JsonContent.Create(manifest, options: JsonOptions), line => new WatchedStream(line, _ => guard.Moved()));
            return request;
        }, cancellationToken, CatalogueSilence);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<IncrementalManifestUploadResult>(JsonOptions, cancellationToken)
            ?? throw new InvalidDataException("Die Primary lieferte keinen Incremental-Transferplan.");
    }

    private async Task PushIncrementalChunksAsync(
        HttpClient client,
        SecondaryCommandEnvelope command,
        IncrementalSourcePreparation preparation,
        IncrementalManifestUploadResult accepted,
        CancellationToken cancellationToken)
    {
        var hashes = accepted.MissingHashes.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var total = hashes.Sum(hash => new FileInfo(incrementalSources.ChunkPath(command.TransferId, hash)).Length);
        long transferred = 0;
        var started = Stopwatch.StartNew();
        foreach (var hash in hashes)
        {
            var path = incrementalSources.ChunkPath(command.TransferId, hash);
            // A block of 32 MiB takes minutes on a slow line; what of it is through is reported meanwhile.
            long sent = 0;
            using var response = await RunWithHeartbeatAsync(client, command.Id, transferred, total, 0, JobPhase.Transferring, ct => SendAsync(client, guard =>
            {
                Interlocked.Exchange(ref sent, 0);
                var request = CreateRequest(HttpMethod.Put, $"/api/secondary/transfers/{command.TransferId}/incremental-chunks/{hash}");
                request.Content = BlockContent(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan), count =>
                {
                    guard.Moved();
                    Interlocked.Add(ref sent, count);
                });
                return request;
            }, ct, BlockSilence), () => Interlocked.Read(ref sent), cancellationToken, Counted.Transferred);
            response.EnsureSuccessStatusCode();
            transferred += new FileInfo(path).Length;
            var speed = (long)(transferred / Math.Max(0.001, started.Elapsed.TotalSeconds));
            await ProgressAsync(client, command.Id, transferred, total, speed, cancellationToken);
        }
    }

    private async Task<IncrementalBackupManifest> PullIncrementalManifestAndChunksAsync(
        HttpClient client,
        SecondaryCommandEnvelope command,
        CancellationToken cancellationToken)
    {
        // It names every file, which over a slow line takes minutes.
        long described = 0;
        var manifest = await RunWithHeartbeatAsync(client, command.Id, 0, 0, 0, JobPhase.Transferring,
            stop => ReceiveAsync(client, $"/api/secondary/transfers/{command.TransferId}/incremental-manifest", count => Interlocked.Add(ref described, count),
                async (body, ct) => await JsonSerializer.DeserializeAsync<IncrementalBackupManifest>(body, JsonOptions, ct) ?? throw new InvalidDataException("Das Incremental-Manifest der Primary ist leer."), stop),
            () => Interlocked.Read(ref described), cancellationToken);
        var missing = incrementalSources.FindMissingChangedHashes(manifest, command.TransferId);
        var expectedByHash = manifest.Files.SelectMany(file => file.Chunks).Where(chunk => chunk.Changed)
            .GroupBy(chunk => chunk.Hash, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Length, StringComparer.OrdinalIgnoreCase);
        var total = missing.Sum(hash => (long)expectedByHash[hash]);
        long transferred = 0;
        var started = Stopwatch.StartNew();
        foreach (var hash in missing)
        {
            long received = 0;
            transferred += await RunWithHeartbeatAsync(client, command.Id, transferred, total, 0, JobPhase.Transferring,
                ct => ReceiveAsync(client, $"/api/secondary/transfers/{command.TransferId}/incremental-chunks/{hash}", count => Interlocked.Add(ref received, count), (body, stop) =>
                {
                    Interlocked.Exchange(ref received, 0);
                    return incrementalSources.ReceiveChunkAsync(command.TransferId, hash, body, stop);
                }, ct), () => Interlocked.Read(ref received), cancellationToken, Counted.Transferred);
            var speed = (long)(transferred / Math.Max(0.001, started.Elapsed.TotalSeconds));
            await ProgressAsync(client, command.Id, transferred, total, speed, cancellationToken);
        }
        await RunWithHeartbeatAsync(client, command.Id, transferred, total, 0, JobPhase.Integrity, async ct =>
        {
            await incrementalSources.VerifyChangedChunksAsync(manifest, command.TransferId, ct);
            return true;
        }, TakesTimeFor(manifest.StoredBytes), cancellationToken);
        return manifest;
    }

    private async Task<string> PullStreamingTargetAsync(
        HttpClient client,
        SecondaryCommandEnvelope command,
        SecondaryStreamingImportPayload payload,
        CancellationToken cancellationToken)
    {
        await RemoveObsoleteAsync(payload.Target, cancellationToken);
        var partial = Path.Combine(archiveService.CacheDirectory, $"stream-target-{command.TransferId}.partial");
        // Which archive the bytes here are from.
        var originPath = partial + ".origin";
        var origin = File.Exists(originPath) ? await File.ReadAllTextAsync(originPath, cancellationToken) : "";
        var offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        var started = Stopwatch.StartNew();
        var lastHeartbeat = TimeSpan.Zero;
        GatewayStreamingWriteResult? write = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await GetStreamStatusAsync(client, command.TransferId, cancellationToken);
            if (status.Failed) throw new IOException(string.IsNullOrWhiteSpace(status.Error) ? "Die Streaming-Quelle ist fehlgeschlagen." : status.Error);
            if (offset > status.AvailableBytes || offset > 0 && origin.Length > 0 && status.Origin.Length > 0 && status.Origin != origin)
            {
                // The source started again from 0, so what is here (and on the target) belongs to the previous archive.
                File.Delete(partial);
                await transfers.ResetStreamingTargetAsync(command.TransferId, payload.Target, cancellationToken);
                offset = 0;
            }

            if (offset < status.AvailableBytes)
            {
                if (offset == 0) await File.WriteAllTextAsync(originPath, origin = status.Origin, cancellationToken);
                // A block comes completely or not at all; a broken one is requested again at the same offset.
                var from = offset;
                long arrived = 0;
                var block = await RunWithHeartbeatAsync(client, command.Id, from, status.TotalBytes, 0, JobPhase.Transferring,
                    stop => ReceiveAsync(client, $"/api/secondary/transfers/{command.TransferId}/stream?offset={from}&maxBytes={ChunkSize}", count => Interlocked.Add(ref arrived, count), async (body, ct) =>
                    {
                        Interlocked.Exchange(ref arrived, 0);
                        using var received = new MemoryStream();
                        await body.CopyToAsync(received, ct);
                        return received.ToArray();
                    }, stop), () => Interlocked.Read(ref arrived), cancellationToken, Counted.Transferred);
                await using (var output = new FileStream(partial, offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await output.WriteAsync(block, cancellationToken);
                offset = new FileInfo(partial).Length;
                write = await RunWithHeartbeatAsync(client, command.Id, offset, status.TotalBytes, 0, JobPhase.Writing,
                    ct => transfers.SyncTargetCheckpointAsync(command.TransferId, payload.Target, partial, final: false, ct), StillAnswers(payload.Target), cancellationToken);
                var speed = (long)(offset / Math.Max(0.001, started.Elapsed.TotalSeconds));
                await ProgressAsync(client, command.Id, offset, Math.Max(status.TotalBytes, status.AvailableBytes), speed, cancellationToken, 0, write.WrittenBytes, 0, speed);
                lastHeartbeat = started.Elapsed;
                continue;
            }

            if (status.Completed)
            {
                if (!ArchiveIntegrity.IsSha256(status.Sha256)) throw new InvalidDataException("Die Primary meldet keinen gueltigen SHA-256-Hash fuer den Streaming-Transfer.");
                try
                {
                    write = await RunWithHeartbeatAsync(client, command.Id, offset, status.TotalBytes, 0, JobPhase.Integrity, async ct =>
                    {
                        await ArchiveIntegrity.VerifySha256Async(partial, status.Sha256, ct);
                        return await transfers.SyncTargetCheckpointAsync(command.TransferId, payload.Target, partial, final: true, ct, status.TotalBytes, status.Sha256);
                    }, StillAnswers(payload.Target), cancellationToken);
                }
                catch (InvalidDataException)
                {
                    // Nothing damaged stays behind for the next attempt to continue.
                    File.Delete(partial);
                    await transfers.ResetStreamingTargetAsync(command.TransferId, payload.Target, cancellationToken);
                    throw;
                }
                var speed = (long)(offset / Math.Max(0.001, started.Elapsed.TotalSeconds));
                await ProgressAsync(client, command.Id, offset, status.TotalBytes, speed, cancellationToken, 0, write.WrittenBytes, 0, 0);
                try { File.Delete(partial); File.Delete(originPath); } catch { }
                return write.Destination;
            }

            if (started.Elapsed - lastHeartbeat >= TimeSpan.FromSeconds(5))
            {
                await ProgressAsync(client, command.Id, offset, Math.Max(status.TotalBytes, status.AvailableBytes), 0, cancellationToken, 0, write?.WrittenBytes ?? 0, 0, 0);
                lastHeartbeat = started.Elapsed;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
        }
    }

    private async Task<GatewayStreamStatus> GetStreamStatusAsync(HttpClient client, string transferId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(client, _ => CreateRequest(HttpMethod.Get, $"/api/secondary/transfers/{transferId}/stream-status"), cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<GatewayStreamStatus>(JsonOptions, cancellationToken)
            ?? throw new IOException("Primary antwortete ohne Streaming-Status.");
    }

    /// <summary>Before the new archive needs the room that the unfinished ones before it still take up.</summary>
    private async Task RemoveObsoleteAsync(GatewayTargetRequest target, CancellationToken cancellationToken)
    {
        foreach (var transfer in target.Obsolete ?? [])
        {
            await transfers.ResetStreamingTargetAsync(transfer.TransferId, target with { Compression = transfer.Compression }, cancellationToken);
            foreach (var name in new[] { $"stream-target-{transfer.TransferId}.partial", $"stream-target-{transfer.TransferId}.partial.origin", $"gateway-upload-{transfer.TransferId}.tar", $"gateway-upload-{transfer.TransferId}.tar.partial", $"gateway-upload-{transfer.TransferId}.tar.partial.sha256" })
                try { File.Delete(Path.Combine(archiveService.CacheDirectory, name)); }
                catch (IOException ex) { logger.LogWarning(ex, "{File} of an earlier transfer could not be removed", name); }
        }
    }

    private async Task<string> PullTargetAsync(HttpClient client, SecondaryCommandEnvelope command, SecondaryImportPayload payload, CancellationToken cancellationToken)
    {
        await RemoveObsoleteAsync(payload.Target, cancellationToken);
        var final = await PullArchiveAsync(client, command, payload.Target.TaskId, payload.TotalBytes, payload.Sha256, cancellationToken);
        try
        {
            return await RunWithHeartbeatAsync(client, command.Id, payload.TotalBytes, payload.TotalBytes, 0, JobPhase.Writing,
                ct => transfers.ApplyTargetArchiveAsync(final, command.TransferId, payload.Target, ct), StillAnswers(payload.Target), cancellationToken);
        }
        finally { try { File.Delete(final); } catch { } }
    }

    private async Task<string> PullArchiveAsync(HttpClient client, SecondaryCommandEnvelope command, long taskId, long expectedTotalBytes, string expectedSha256, CancellationToken cancellationToken)
    {
        var partial = Path.Combine(archiveService.CacheDirectory, $"gateway-upload-{command.TransferId}.tar.partial");
        var final = partial[..^".partial".Length];
        if (!ArchiveIntegrity.IsSha256(expectedSha256)) throw new InvalidDataException("Der Transfer enthält keine gültige SHA-256-Prüfsumme.");
        if (File.Exists(final) && (expectedTotalBytes <= 0 || new FileInfo(final).Length == expectedTotalBytes))
        {
            try
            {
                await VerifyAsync(final);
                return final;
            }
            catch (InvalidDataException) { File.Delete(final); }
        }
        // The Primary may have had to make the archive again since, for instance because its cache was cleared while the run waited for this site.
        var origin = partial + ".sha256";
        var begunWith = File.Exists(origin) ? await File.ReadAllTextAsync(origin, cancellationToken) : "";
        if (ArchiveIntegrity.IsSha256(begunWith) && !begunWith.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase)) File.Delete(partial);
        await File.WriteAllTextAsync(origin, expectedSha256, cancellationToken);
        var offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (expectedTotalBytes > 0 && offset > expectedTotalBytes) { File.Delete(partial); offset = 0; }
        var started = Stopwatch.StartNew();
        // One long response for the whole archive; a broken line continues at the last byte that is on disk. The patience starts again with every byte received.
        while (true)
        {
            var before = offset;
            try
            {
                await RetryAsync(async guard =>
                {
                    var ct = guard.Token;
                    offset = File.Exists(partial) ? new FileInfo(partial).Length : 0;
                    using var request = CreateRequest(HttpMethod.Get, $"/api/secondary/transfers/{command.TransferId}/target?taskId={taskId}&offset={offset}");
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                    EnsureAvailable(response);
                    var total = response.Content.Headers.ContentRange?.Length ?? (response.Content.Headers.ContentLength is long length ? length + offset : expectedTotalBytes);
                    await using var input = await response.Content.ReadAsStreamAsync(ct);
                    await using var output = new FileStream(partial, offset > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    var buffer = new byte[1024 * 1024];
                    while (true)
                    {
                        var read = await input.ReadAsync(buffer, ct);
                        if (read == 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, read), ct);
                        offset += read;
                        var speed = (long)(offset / Math.Max(0.001, started.Elapsed.TotalSeconds));
                        await ProgressAsync(client, command.Id, offset, total, speed, cancellationToken);
                        guard.Moved();
                    }
                    return total > 0 && offset < total ? throw new IOException("Die Verbindung zur Primary endete vor dem letzten Byte.") : true;
                }, BlockSilence, RetryPatience, cancellationToken);
                break;
            }
            catch (Exception ex) when (IsRetriable(ex) && offset > before) { logger.LogWarning("Transfer {TransferId} continues at {Offset}: {Message}", command.TransferId, offset, ex.Message); }
        }

        try { await VerifyAsync(partial); }
        catch (InvalidDataException) { File.Delete(partial); throw; }
        File.Move(partial, final, overwrite: true);
        File.Delete(origin);
        return final;

        async Task VerifyAsync(string path)
        {
            var length = new FileInfo(path).Length;
            await RunWithHeartbeatAsync(client, command.Id, length, length, 0, JobPhase.Integrity, async ct =>
            {
                await ArchiveIntegrity.VerifySha256Async(path, expectedSha256, ct);
                return true;
            }, TakesTimeFor(length), cancellationToken);
        }
    }

    private static string FormatRestoreDestination(GatewayTargetRequest target, string restoreFolderName) => target.Kind == ObjectKind.DockerVolume
        ? $"{target.Location}:/{restoreFolderName}"
        : Path.Combine(target.Location, restoreFolderName);

    private async Task<long> GetOffsetAsync(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(client, _ => CreateRequest(HttpMethod.Get, path), cancellationToken, CheckLimit);
        response.EnsureSuccessStatusCode();
        var status = await response.Content.ReadFromJsonAsync<TransferOffsetResponse>(cancellationToken);
        return status?.Offset ?? 0;
    }

    // ---- Requests to the Primary --------------------------------------------------------------------------------------------------

    private HttpRequestMessage CreateRequest(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, _primaryEndpoint + path);
        request.Headers.Add("X-MatBu-Instance-Token", _token);
        return request;
    }

    /// <summary>
    /// Sends a request that may run twice, again and again while the Primary is not reachable. An interrupted line thus costs the time it is
    /// down and not the whole transfer. The caller decides about any other answer.
    /// </summary>
    /// <param name="silence">How long nothing may move. A request that does not tell its guard about bytes has this as the limit for all of it.</param>
    private Task<HttpResponseMessage> SendAsync(HttpClient client, Func<StallGuard, HttpRequestMessage> create, CancellationToken cancellationToken, TimeSpan? silence = null, TimeSpan? patience = null) =>
        RetryAsync(async guard =>
        {
            using var request = create(guard);
            var response = await client.SendAsync(request, guard.Token);
            if (!IsUnavailable(response.StatusCode)) return response;
            using (response) throw Unavailable(response);
        }, silence ?? RequestLimit, patience ?? RetryPatience, cancellationToken);

    /// <summary>Fetches something large and has <paramref name="read"/> read it, again from its beginning when the line breaks.</summary>
    private Task<T> ReceiveAsync<T>(HttpClient client, string path, Action<int> moved, Func<Stream, CancellationToken, Task<T>> read, CancellationToken cancellationToken) =>
        RetryAsync(async guard =>
        {
            using var request = CreateRequest(HttpMethod.Get, path);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, guard.Token);
            EnsureAvailable(response);
            await using var body = new WatchedStream(await response.Content.ReadAsStreamAsync(guard.Token), count =>
            {
                guard.Moved();
                moved(count);
            });
            return await read(body, guard.Token);
        }, BlockSilence, RetryPatience, cancellationToken);

    private static StreamContent BlockContent(Stream body, Action<int> moved)
    {
        // In small pieces, so that a slow line shows progress all the time.
        var content = new StreamContent(new WatchedStream(body, moved), 16 * 1024);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        return content;
    }

    private async Task<T> RetryAsync<T>(Func<StallGuard, Task<T>> attempt, TimeSpan silence, TimeSpan patience, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        for (var count = 1; ; count++)
        {
            using var guard = new StallGuard(silence, cancellationToken);
            Exception error;
            try { return await attempt(guard); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException ex) { error = new IOException($"Seit {silence.TotalSeconds:0} Sekunden kommt von der Primary nichts mehr.", ex); }
            catch (Exception ex) when (IsRetriable(ex)) { error = ex; }
            var delay = TimeSpan.FromSeconds(Math.Min(15, Math.Pow(2, count - 1)));
            if (started.Elapsed + delay > patience) throw new IOException($"Die Verbindung zur Primary ist unterbrochen: {error.Message}", error);
            logger.LogWarning("Request to the Primary failed ({Message}); attempt {Attempt} follows in {Delay}", error.Message, count + 1, delay);
            await Task.Delay(delay, cancellationToken);
        }
    }

    // InvalidDataException is a damaged block (its checksum did not match): the next attempt fetches it again.
    private static bool IsRetriable(Exception ex) => ex switch
    {
        SmbOperationException or SourceChangedException or FileNotFoundException or DirectoryNotFoundException => false,
        HttpRequestException { StatusCode: { } status } => IsUnavailable(status),
        HttpRequestException or IOException or InvalidDataException => true,
        _ => false
    };

    private static bool IsUnavailable(HttpStatusCode status) =>
        status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

    private static HttpRequestException Unavailable(HttpResponseMessage response) => new($"HTTP {(int)response.StatusCode}", null, response.StatusCode);

    private static void EnsureAvailable(HttpResponseMessage response)
    {
        if (IsUnavailable(response.StatusCode)) throw Unavailable(response);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Tells the Primary how far a command is: at most once a second, except when the phase changes. A report that gets lost is no reason to
    /// stop the work; the answer 409 is, because the command was cancelled or given up.
    /// </summary>
    /// <param name="hasMoved">False: it only says that the command still runs, which is no sign that its source and target do.</param>
    private async Task ProgressAsync(
        HttpClient client,
        long commandId,
        long bytes,
        long total,
        long speed,
        CancellationToken cancellationToken,
        long bytesRead = 0,
        long bytesWritten = 0,
        long readSpeed = 0,
        long writeSpeed = 0,
        string? phase = null,
        long estimatedSource = 0,
        long estimatedStored = 0,
        bool hasMoved = true)
    {
        if (hasMoved) MarkMoved(commandId);
        if (_lastProgress.TryGetValue(commandId, out var last) && last.Phase == (phase ?? "") && Stopwatch.GetElapsedTime(last.SentAt) < ProgressInterval && (total <= 0 || bytes < total)) return;
        _lastProgress[commandId] = (Stopwatch.GetTimestamp(), phase ?? "");
        await SendProgressAsync(client, commandId, new SecondaryCommandProgress(bytes, total, speed, "Secondary-Verbindung", bytesRead, bytesWritten, readSpeed, writeSpeed, phase, estimatedSource, estimatedStored), cancellationToken);
    }

    private async Task SendProgressAsync(HttpClient client, long commandId, SecondaryCommandProgress progress, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        HttpResponseMessage response;
        try
        {
            using var request = CreateRequest(HttpMethod.Post, $"/api/secondary/commands/{commandId}/progress");
            request.Content = JsonContent.Create(progress);
            response = await client.SendAsync(request, limit.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Progress of command {CommandId} could not be reported", commandId);
            return;
        }
        using var answer = response;
        // A 409 on the heartbeat is the primary's stop directive: abort this command.
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            await StopAsync(commandId, response, cancellationToken);
            throw new OperationCanceledException($"Secondary-Kommando {commandId} wurde abgebrochen.");
        }
        if (!response.IsSuccessStatusCode) logger.LogDebug("Progress of command {CommandId} was answered with HTTP {Status}", commandId, (int)response.StatusCode);
    }

    /// <summary>
    /// Run a single long await (e.g. the final chunk PUT, during which the primary hashes the whole archive)
    /// while a background loop keeps posting heartbeats, so the primary's idle watchdog does not kill the
    /// command at the very end. <paramref name="activity"/> is a counter that grows while the operation moves on;
    /// when it does not for longer than the stall window, the command is ended.
    /// </summary>
    private async Task<T> RunWithHeartbeatAsync<T>(
        HttpClient client,
        long commandId,
        long bytes,
        long total,
        long sourceBytes,
        string phase,
        Func<CancellationToken, Task<T>> operation,
        Func<long> activity,
        CancellationToken cancellationToken,
        Counted counted = Counted.Nothing,
        bool onlyWhenMoved = false)
    {
        MarkMoved(commandId);
        using var pumpCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pump = Task.Run(async () =>
        {
            long moved = 0;
            try
            {
                while (!pumpCts.Token.IsCancellationRequested)
                {
                    await Task.Delay(HeartbeatInterval, pumpCts.Token);
                    if (pumpCts.Token.IsCancellationRequested) break;
                    var current = activity();
                    if (current != moved) MarkMoved(commandId);
                    else if (onlyWhenMoved) continue;
                    moved = current;
                    var sent = counted == Counted.Transferred ? bytes + current : bytes;
                    var read = counted == Counted.Read ? Math.Max(sourceBytes, current) : sourceBytes;
                    try { await ProgressAsync(client, commandId, sent, total, 0, pumpCts.Token, read, 0, 0, 0, phase, sourceBytes, total, hasMoved: false); }
                    catch { /* heartbeat is best-effort */ }
                }
            }
            catch (OperationCanceledException) { }
        }, pumpCts.Token);
        try
        {
            return await operation(cancellationToken);
        }
        finally
        {
            pumpCts.Cancel();
            try { await pump; } catch { /* ignore */ }
        }
    }

    /// <summary>What the activity of a step counts, for the live view.</summary>
    private enum Counted { Nothing, Read, Transferred }

    private void MarkMoved(long commandId)
    {
        if (_commands.TryGetValue(commandId, out var command)) command.Moved();
    }

    private Func<long> StillAnswers(GatewayTargetRequest target) => StillAnswers(target.Kind, target.Location, target.SmbUsername, target.SmbPassword);

    /// <summary>The sign of life of a step that counts nothing itself: its folder or share still answers, if only with an error. A frozen one does not.</summary>
    private Func<long> StillAnswers(ObjectKind kind, string location, string? username, string? password)
    {
        // Every question is a sign-in at a share.
        var pause = TimeSpan.FromTicks(Math.Min(TimeSpan.FromMinutes(1).Ticks, MaxSilentBuildWindow.Ticks / 4));
        long answers = 0;
        var askedAt = Stopwatch.GetTimestamp();
        var question = Task.CompletedTask;
        return () =>
        {
            if (question.IsCompleted && Stopwatch.GetElapsedTime(askedAt) >= pause)
            {
                askedAt = Stopwatch.GetTimestamp();
                question = Task.Run(async () =>
                {
                    try { await tester.TestAsync(new BackupObject { Kind = kind, Direction = ObjectDirection.Source, Location = location }, username, password, CancellationToken.None); }
                    catch (Exception ex) { logger.LogDebug(ex, "{Location} answers with an error", location); }
                    Interlocked.Increment(ref answers);
                });
            }
            return Interlocked.Read(ref answers);
        };
    }

    /// <summary>The sign of life of a step that reads this much and tells nothing meanwhile: it moves for as long as that may take on a slow disk.</summary>
    private static Func<long> TakesTimeFor(long bytes)
    {
        var (began, allowed) = (Stopwatch.GetTimestamp(), TimeSpan.FromSeconds(bytes / (4.0 * 1024 * 1024)));
        return () => Math.Min(Stopwatch.GetElapsedTime(began).Ticks, allowed.Ticks);
    }

    /// <summary>For a step that ends by itself when nothing moves.</summary>
    private static long HasItsOwnLimit() => Stopwatch.GetTimestamp();

    private async Task CompleteAsync(HttpClient client, long commandId, bool success, string result, string error, CancellationToken cancellationToken)
    {
        // The work is done at this point; it would be repeated completely if this one message got lost.
        using var response = await SendAsync(client, _ =>
        {
            var request = CreateRequest(HttpMethod.Post, $"/api/secondary/commands/{commandId}/complete");
            request.Content = JsonContent.Create(new SecondaryCommandCompletion(success, result, error));
            return request;
        }, cancellationToken, patience: CompletionPatience);
        response.EnsureSuccessStatusCode();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Transfer-Caches are opportunistic. A later maintenance pass may remove leftovers.
        }
    }

    private static long TryGetFileLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (FileNotFoundException) { return 0; }
    }

    private sealed record TransferOffsetResponse(long Offset);
}
