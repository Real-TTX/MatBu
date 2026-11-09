using MatBu.Data;
using MatBu.Models;
using MatBu.Services;

namespace MatBu.Api;

/// <summary>
/// The machine-to-machine API between a Primary and its Secondaries: <c>/api/gateway/*</c> on a Secondary (the Primary calls it with the
/// instance token of that Secondary) and <c>/api/secondary/*</c> on a Primary (a Secondary calls it with its registered token). The gate in
/// Program.cs checks the tokens; no person is involved.
/// </summary>
public static class GatewayApi
{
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
        });
        app.MapPost("/api/secondary/poll", (HttpContext context, SecondaryCommandService commands) =>
        {
            var command = commands.LeaseNext(context.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "");
            return command is null ? Results.NoContent() : Results.Ok(command);
        });
        app.MapPost("/api/secondary/commands/{commandId:long}/complete", async (long commandId, SecondaryCommandCompletion completion, HttpContext context, SecondaryCommandService commands) =>
        {
            var changed = commands.Complete(context.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "", commandId, completion.Success, completion.ResultJson, completion.Error);
            return changed ? Results.Ok() : Results.NotFound();
        });
        app.MapPost("/api/secondary/commands/{commandId:long}/progress", (long commandId, SecondaryCommandProgress progress, HttpContext context, SecondaryCommandService commands) =>
        {
            // Back-channel stop directive: if the command was cancelled, tell the secondary to abort on its heartbeat.
            if (commands.IsCancelRequested(commandId)) return Results.Conflict(new { message = "Kommando abgebrochen." });
            var changed = commands.UpdateProgress(context.Request.Headers["X-MatBu-Instance-Token"].FirstOrDefault() ?? "", commandId, progress);
            return changed ? Results.Ok() : Results.NotFound();
        });
        app.MapGet("/api/secondary/transfers/{transferId}/source-status", async (string transferId, string? sha256, GatewayTransferService transfers, CancellationToken cancellationToken) => Results.Ok(new { offset = await transfers.GetSourceOffsetAsync(transferId, sha256 ?? "", cancellationToken) }));
        app.MapGet("/api/secondary/transfers/{transferId}/stream-status", (string transferId, GatewayTransferService transfers) =>
            Results.Ok(transfers.GetIncomingSourceStatus(transferId)));
        app.MapGet("/api/secondary/transfers/{transferId}/stream", (string transferId, long offset, long? maxBytes, GatewayTransferService transfers, HttpContext context) =>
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
        app.MapPut("/api/secondary/transfers/{transferId}/source", async (string transferId, HttpContext context, GatewayTransferService transfers, CancellationToken cancellationToken) =>
        {
            if (!long.TryParse(context.Request.Headers["X-MatBu-Transfer-Offset"], out var offset) || !long.TryParse(context.Request.Headers["X-MatBu-Transfer-Job-Id"], out var jobId) || !long.TryParse(context.Request.Headers["X-MatBu-Transfer-Total"], out var total)) return Results.BadRequest(new { message = "Transfer-Metadaten fehlen." });
            var final = bool.TryParse(context.Request.Headers["X-MatBu-Transfer-Final"], out var isFinal) && isFinal;
            var sha256 = context.Request.Headers["X-MatBu-Transfer-Sha256"].FirstOrDefault() ?? "";
            return Results.Ok(await transfers.ReceiveSourceChunkAsync(transferId, offset, final, jobId, total, sha256, context.Request.Body, cancellationToken));
        });
        app.MapPost("/api/secondary/transfers/{transferId}/incremental-manifest", async (
            string transferId,
            IncrementalBackupManifest manifest,
            PersistentStore store,
            IncrementalSourceService incrementalSources,
            ReverseIncrementalRepositoryService repository,
            CancellationToken cancellationToken) =>
        {
            if (!string.Equals(transferId, manifest.TransferId, StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { message = "Transfer-ID des Incremental-Manifests stimmt nicht überein." });
            var data = store.Read();
            var job = data.TransferJobs.FirstOrDefault(item => item.TransferId.Equals(transferId, StringComparison.OrdinalIgnoreCase));
            var task = job is null ? null : data.Tasks.FirstOrDefault(item => item.Id == job.TaskId && item.Token == manifest.TaskToken);
            var target = task is null ? null : data.Objects.FirstOrDefault(item => item.Id == task.TargetId);
            var targetInstance = target is null ? null : data.Instances.FirstOrDefault(item => item.Id == target.InstanceId);
            if (job is null || task is null || target is null || targetInstance is null)
                return Results.BadRequest(new { message = "Der Incremental-Transfer gehört zu keinem aktiven Job." });

            var repositoryKey = repository.BuildRepositoryKey(task, target, targetInstance);
            var previous = await repository.LoadPreviousManifestAsync(task.Token, cancellationToken);
            var baseline = manifest.Method == BackupMethod.Differential
                ? await repository.LoadBaselineManifestAsync(task.Token, cancellationToken)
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
        });
        app.MapGet("/api/secondary/transfers/{transferId}/incremental-manifest", async (
            string transferId,
            IncrementalSourceService incrementalSources,
            CancellationToken cancellationToken) =>
        {
            var path = incrementalSources.ManifestPath(transferId);
            if (!File.Exists(path)) return Results.NotFound();
            return Results.Ok(await IncrementalManifestJson.ReadAsync(path, cancellationToken));
        });
        app.MapPut("/api/secondary/transfers/{transferId}/incremental-chunks/{hash}", async (
            string transferId,
            string hash,
            HttpContext context,
            IncrementalSourceService incrementalSources,
            CancellationToken cancellationToken) =>
        {
            var length = await incrementalSources.ReceiveChunkAsync(transferId, hash, context.Request.Body, cancellationToken);
            return Results.Ok(new { hash, length });
        });
        app.MapGet("/api/secondary/transfers/{transferId}/incremental-chunks/{hash}", (
            string transferId,
            string hash,
            IncrementalSourceService incrementalSources) =>
        {
            var path = incrementalSources.ChunkPath(transferId, hash);
            return File.Exists(path)
                ? Results.Stream(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read), "application/octet-stream", enableRangeProcessing: true)
                : Results.NotFound();
        });
        app.MapGet("/api/secondary/transfers/{transferId}/target", (string transferId, long taskId, long offset, GatewayTransferService transfers, HttpContext context) =>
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
}
