using System.Text.Json;
using MatBu.Data;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatBu.Services.TimeMachine;
using MatBu.Services.Repository;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Api;

/// <summary>
/// The machine-to-machine API between a Primary and its Secondaries: <c>/api/gateway/*</c> on a Secondary (the Primary calls it with the
/// instance token of that Secondary) and <c>/api/secondary/*</c> on a Primary (a Secondary calls it with its registered token). The gate in
/// Program.cs checks the tokens; no person is involved.
/// </summary>
public static class GatewayApi
{
    // Kestrel refuses bodies over 30 MB by default. Blocks are up to 32 MiB; the catalogue lists every file and block of a source.
    private static readonly RequestSizeLimitAttribute BlockLimit = new(64L * 1024 * 1024);
    private static readonly RequestSizeLimitAttribute CatalogueLimit = new(1024L * 1024 * 1024);

    public static void MapGatewayApi(this WebApplication app)
    {
        app.MapPost("/api/gateway/object-test", async (GatewayObjectTestRequest request, ObjectConnectivityTester tester, CancellationToken cancellationToken) =>
        {
            var item = new BackupObject { Kind = request.Kind, Direction = request.Direction, Location = request.Location };
            return Results.Ok(await tester.TestAsync(item, request.SmbUsername, request.SmbPassword, cancellationToken));
        });
        app.MapPost("/api/gateway/transfer/{transferId}/source", async (string transferId, GatewaySourceRequest request, GatewayTransferService transfers, HttpContext context, CancellationToken cancellationToken) =>
        {
            if (!string.Equals(transferId, request.TransferId, StringComparison.OrdinalIgnoreCase)) return Results.BadRequest(new { message = "Transfer-ID stimmt nicht überein." });
            var archivePath = await transfers.PrepareSourceArchiveAsync(request, cancellationToken);
            var length = new FileInfo(archivePath).Length;
            var offset = Math.Max(0, request.Offset);
            if (offset > length) { context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable; context.Response.Headers.ContentRange = $"bytes */{length}"; return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable); }
            var stream = transfers.OpenSourceRange(archivePath, offset);
            context.Response.ContentLength = length - offset;
            if (offset > 0)
            {
                context.Response.StatusCode = StatusCodes.Status206PartialContent;
                context.Response.Headers.ContentRange = $"bytes {offset}-{length - 1}/{length}";
            }
            return Results.Stream(stream, "application/x-tar");
        });
        app.MapGet("/api/gateway/transfer/{transferId}/upload-status", (string transferId, GatewayTransferService transfers) => Results.Ok(new { offset = transfers.GetUploadOffset(transferId) }));
        app.MapPut("/api/gateway/transfer/{transferId}/upload", async (string transferId, HttpContext context, GatewayTransferService transfers, CancellationToken cancellationToken) =>
        {
            if (!long.TryParse(context.Request.Headers["X-MatBu-Task-Id"], out var taskId) ||
                !Enum.TryParse<ObjectKind>(context.Request.Headers["X-MatBu-Target-Kind"], true, out var kind) ||
                string.IsNullOrWhiteSpace(context.Request.Headers["X-MatBu-Target-Location"].FirstOrDefault()) ||
                !long.TryParse(context.Request.Headers["X-MatBu-Transfer-Offset"], out var offset))
                return Results.BadRequest(new { message = "Transfer-Metadaten fehlen." });
            _ = Enum.TryParse<BackupCompression>(context.Request.Headers["X-MatBu-Target-Compression"], true, out var compression);
            var target = new GatewayTargetRequest(taskId, kind, context.Request.Headers["X-MatBu-Target-Location"].First()!, context.Request.Headers["X-MatBu-Target-Smb-Username"].FirstOrDefault(), context.Request.Headers["X-MatBu-Target-Smb-Password"].FirstOrDefault(), compression, context.Request.Headers["X-MatBu-Transfer-Sha256"].FirstOrDefault() ?? "");
            var final = bool.TryParse(context.Request.Headers["X-MatBu-Transfer-Final"], out var isFinal) && isFinal;
            var result = await transfers.ReceiveUploadAsync(transferId, target, offset, final, context.Request.Body, cancellationToken);
            return Results.Ok(result);
        }).WithMetadata(BlockLimit);
        app.MapPost("/api/secondary/poll", (HttpContext context, SecondaryCommandService commands) =>
        {
            // A Secondary that is older than these headers sends none, and then it has none of the newer abilities.
            var headers = context.Request.Headers;
            var command = commands.LeaseNext(headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "",
                headers[MatBuCapabilities.VersionHeader].FirstOrDefault() ?? "", headers[MatBuCapabilities.CapabilitiesHeader].FirstOrDefault() ?? "");
            return command is null ? Results.NoContent() : Results.Ok(command);
        });
        app.MapPost("/api/secondary/commands/{commandId:long}/complete", async (long commandId, SecondaryCommandCompletion completion, HttpContext context, SecondaryCommandService commands) =>
        {
            var changed = commands.Complete(context.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "", commandId, completion.Success, completion.ResultJson, completion.Error);
            return changed ? Results.Ok() : Results.NotFound();
        });
        app.MapPost("/api/secondary/commands/{commandId:long}/progress", (long commandId, SecondaryCommandProgress progress, HttpContext context, SecondaryCommandService commands) =>
        {
            var token = context.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "";
            if (!commands.IsOwnCommand(token, commandId)) return Results.NotFound();
            // Back-channel stop directive: if the command was cancelled, tell the secondary to abort on its heartbeat.
            if (commands.FindStop(commandId) is { } stop) return Results.Conflict(stop);
            return commands.UpdateProgress(token, commandId, progress) ? Results.Ok() : Results.NotFound();
        });
        app.MapPost("/api/secondary/proxmox-report", async (HttpContext context, SecondaryCommandService commands, PersistentStore store, ProxmoxRuns runs, CancellationToken cancellationToken) =>
        {
            if (commands.FindInstance(context.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "") is not { } instance) return Results.Unauthorized();
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, cancellationToken);
            var report = RepositoryJson.FromBytes<ReceiverReport>(body.ToArray());
            // A Secondary speaks only for the repositories that lie at it.
            var isItsOwn = store.Query(data => data.ProxmoxAccesses.Any(access => access.Name == report.Datastore && data.Objects.Any(item => item.Id == access.ObjectId && item.InstanceId == instance.Id)));
            return isItsOwn && !runs.Record(report) ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.NoContent();
        });
        app.MapPost("/api/secondary/time-machine-report", async (HttpContext context, SecondaryCommandService commands, PersistentStore store, CancellationToken cancellationToken) =>
        {
            if (commands.FindInstance(context.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "") is not { } instance) return Results.Unauthorized();
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, cancellationToken);
            TimeMachineRules.Record(store, instance.Id, RepositoryJson.FromBytes<TimeMachineState>(body.ToArray()));
            return Results.NoContent();
        });
        // The data of a transfer are only for the Secondaries that have a command for it.
        var ofTransfer = app.MapGroup("/api/secondary/transfers/{transferId}").AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext.Request;
            var isOwn = context.HttpContext.RequestServices.GetRequiredService<SecondaryCommandService>()
                .IsOwnTransfer(request.Headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "", request.RouteValues["transferId"] as string ?? "");
            if (isOwn) return await next(context);
            await ReadToEndAsync(request.Body, context.HttpContext.RequestAborted);
            return Results.NotFound();
        });
        // The data themselves share the line of the site with everything else; questions about them do not wait.
        var ofData = ofTransfer.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var services = http.RequestServices;
            var commands = services.GetRequiredService<SecondaryCommandService>();
            if (commands.FindInstance(http.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "") is not { } instance) return await next(context);
            var limits = services.GetRequiredService<LineLimits>();
            var transferId = http.Request.RouteValues["transferId"] as string ?? "";
            // Whatever passes shows that the command is alive, however slow it is.
            void Moved() => commands.Moved(instance.Id, transferId);
            if (HttpMethods.IsGet(http.Request.Method))
            {
                http.Response.Body = limits.Send(instance.Id, http.Response.Body, Moved);
                return await next(context);
            }
            await using var body = limits.ReceiveBlock(instance.Id, http.Request.Body, http.Request.ContentLength, http.Request.Path, http.Abort, isCatalogue: HttpMethods.IsPost(http.Request.Method), Moved);
            http.Request.Body = body;
            try { return await next(context); }
            finally { await ReadToEndAsync(body, http.RequestAborted); }
        });
        ofTransfer.MapGet("/source-status", async (string transferId, string? sha256, GatewayTransferService transfers, CancellationToken cancellationToken) => Results.Ok(new { offset = await transfers.GetSourceOffsetAsync(transferId, sha256 ?? "", cancellationToken) }));
        ofTransfer.MapGet("/stream-status", (string transferId, GatewayTransferService transfers) =>
            Results.Ok(transfers.GetIncomingSourceStatus(transferId)));
        ofData.MapGet("/stream", (string transferId, long offset, long? maxBytes, GatewayTransferService transfers, HttpContext context) =>
        {
            var status = transfers.GetIncomingSourceStatus(transferId);
            if (offset < 0 || offset > status.AvailableBytes)
            {
                context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                context.Response.Headers.ContentRange = $"bytes */{status.AvailableBytes}";
                return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }
            var length = Math.Min(Math.Clamp(maxBytes ?? 4 * 1024 * 1024, 1, 16 * 1024 * 1024), status.AvailableBytes - offset);
            context.Response.ContentLength = length;
            return Results.Stream(transfers.OpenIncomingSourceRange(transferId, offset, length), "application/octet-stream");
        });
        ofData.MapPut("/source", async (string transferId, HttpContext context, PersistentStore store, GatewayTransferService transfers, CancellationToken cancellationToken) =>
        {
            if (!long.TryParse(context.Request.Headers["X-MatBu-Transfer-Offset"], out var offset) || !long.TryParse(context.Request.Headers["X-MatBu-Transfer-Job-Id"], out var jobId) || !long.TryParse(context.Request.Headers["X-MatBu-Transfer-Total"], out var total)) return Results.BadRequest(new { message = "Transfer-Metadaten fehlen." });
            // The run decides which file at the target is written.
            if (jobId > 0 && store.FindJob(jobId)?.TransferId != transferId) return Results.BadRequest(new { message = "Der Transfer gehört nicht zu diesem Lauf." });
            var final = bool.TryParse(context.Request.Headers["X-MatBu-Transfer-Final"], out var isFinal) && isFinal;
            var sha256 = context.Request.Headers["X-MatBu-Transfer-Sha256"].FirstOrDefault() ?? "";
            var mayPend = bool.TryParse(context.Request.Headers["X-MatBu-Transfer-Async"], out var async) && async;
            try { return Results.Ok(await transfers.ReceiveSourceChunkAsync(transferId, offset, final, jobId, total, sha256, context.Request.Body, cancellationToken, mayPend)); }
            catch (Exception ex) when (ex is InvalidDataException or IOException and not BadHttpRequestException) { return Results.Ok(new GatewayUploadResult(false, offset, false, ex.Message)); }
        }).WithMetadata(BlockLimit);
        ofTransfer.MapPost("/source-resume", async (string transferId, GatewayResumeRequest request, GatewayTransferService transfers, CancellationToken cancellationToken) =>
        {
            try { return Results.Ok(await transfers.CheckResumeAsync(transferId, request, cancellationToken)); }
            catch (IOException ex) { return Results.Ok(new GatewayUploadResult(false, request.Offset, false, ex.Message)); }
        });
        ofData.MapPost("/incremental-manifest", async (
            string transferId,
            HttpContext context,
            PersistentStore store,
            IncrementalSourceService incrementalSources,
            ReverseIncrementalRepositoryService repository,
            CancellationToken cancellationToken) =>
        {
            // Read here and not as a parameter, which would be before the limit of the line is there.
            IncrementalBackupManifest? manifest;
            try { manifest = await JsonSerializer.DeserializeAsync<IncrementalBackupManifest>(context.Request.Body, IncrementalManifestJson.Options, cancellationToken); }
            catch (JsonException) { manifest = null; }
            if (manifest is null) return Results.BadRequest(new { message = "Das Incremental-Manifest ist unverständlich." });
            if (!string.Equals(transferId, manifest.TransferId, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { message = "Transfer-ID des Incremental-Manifests stimmt nicht überein." });
            var job = store.FindJobByTransferId(transferId);
            var (task, target, targetInstance) = store.Query(data =>
            {
                var task = job is null ? null : data.Tasks.FirstOrDefault(item => item.Id == job.TaskId && item.Token == manifest.TaskToken);
                var target = task is null ? null : data.Objects.FirstOrDefault(item => item.Id == task.TargetId);
                return (task, target, target is null ? null : data.Instances.FirstOrDefault(item => item.Id == target.InstanceId));
            });
            if (job is null || task is null || target is null || targetInstance is null)
                return Results.BadRequest(new { message = "Der Incremental-Transfer gehört zu keinem aktiven Job." });

            var repositoryKey = repository.BuildRepositoryKey(task, target, targetInstance);
            var previous = await repository.LoadPreviousManifestAsync(task, target, targetInstance, cancellationToken);
            var baseline = manifest.Method == BackupMethod.Differential
                ? await repository.LoadBaselineManifestAsync(task, target, targetInstance, cancellationToken)
                : null;
            var comparison = manifest.Method == BackupMethod.Differential ? baseline : previous;
            manifest.ParentSnapshotToken = previous?.SnapshotToken ?? "";
            manifest.BaselineSnapshotToken = baseline?.SnapshotToken ?? comparison?.SnapshotToken ?? manifest.SnapshotToken;
            manifest.ChainDepth = previous is null ? 0 : previous.ChainDepth + 1;
            incrementalSources.ApplyPreviousManifest(manifest, comparison, repositoryKey);
            if (manifest.Method == BackupMethod.Differential)
                IncrementalSourceService.MarkChunksNeededForTransition(manifest, previous);
            await IncrementalManifestJson.WriteAsync(incrementalSources.ManifestPath(transferId), manifest, cancellationToken);
            var missing = incrementalSources.FindMissingChangedHashes(manifest, transferId);
            return Results.Ok(new IncrementalManifestUploadResult(
                true,
                missing,
                manifest.TotalBytes,
                manifest.StoredBytes,
                manifest.ReusedBytes,
                $"Manifest angenommen; {missing.Count:N0} geänderte Chunks fehlen."));
        }).WithMetadata(CatalogueLimit);
        ofData.MapGet("/incremental-manifest", async (
            string transferId,
            IncrementalSourceService incrementalSources,
            CancellationToken cancellationToken) =>
        {
            var path = incrementalSources.ManifestPath(transferId);
            if (!File.Exists(path)) return Results.NotFound();
            return Results.Ok(await IncrementalManifestJson.ReadAsync(path, cancellationToken));
        });
        ofData.MapPut("/incremental-chunks/{hash}", async (
            string transferId,
            string hash,
            HttpContext context,
            IncrementalSourceService incrementalSources,
            CancellationToken cancellationToken) =>
        {
            var length = await incrementalSources.ReceiveChunkAsync(transferId, hash, context.Request.Body, cancellationToken);
            return Results.Ok(new { hash, length });
        }).WithMetadata(BlockLimit);
        ofData.MapGet("/incremental-chunks/{hash}", (
            string transferId,
            string hash,
            IncrementalSourceService incrementalSources) =>
        {
            var path = incrementalSources.ChunkPath(transferId, hash);
            return File.Exists(path)
                ? Results.Stream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), "application/octet-stream", enableRangeProcessing: true)
                : Results.NotFound();
        });
        ofData.MapGet("/target", (string transferId, long taskId, long offset, GatewayTransferService transfers, HttpContext context) =>
        {
            var archivePath = transfers.ResolveOutgoingTargetArchive(transferId, taskId);
            if (!File.Exists(archivePath)) return Results.NotFound();
            var length = new FileInfo(archivePath).Length;
            if (offset < 0 || offset > length) return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            context.Response.ContentLength = length - offset;
            if (offset > 0) { context.Response.StatusCode = StatusCodes.Status206PartialContent; context.Response.Headers.ContentRange = $"bytes {offset}-{length - 1}/{length}"; }
            return Results.Stream(transfers.OpenSourceRange(archivePath, offset), "application/x-tar");
        });
    }

    /// <summary>
    /// Not every block is needed: it is here already, or its command was cancelled. The site hears that only when it has sent all of it, which with a limit takes longer than
    /// the web server waits for the rest of a body (5 seconds); it would find a broken line, and send the block again and again.
    /// </summary>
    private static async Task ReadToEndAsync(Stream body, CancellationToken cancellationToken)
    {
        var rest = new byte[LineBucket.Piece];
        try { while (await body.ReadAsync(rest, cancellationToken) > 0) { } }
        catch (Exception exception) when (exception is IOException or OperationCanceledException) { /* nobody waits for the answer any more */ }
    }
}
