using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MatBu.Services.Repository;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace MatBu.Services.ProxmoxReceiver;

/// <summary>
/// The calls a Proxmox host makes under "/api2/json" before, after and beside a backup, and the two that turn the connection into a backup or reader session.
/// Every one of them carries the access token; there is no other login.
/// </summary>
internal sealed partial class ProxmoxApi(ReceiverContext context, SessionBridge bridge) : IAsyncDisposable
{
    private const string Root = "/api2/json/";
    private const string DatastoreRoot = "admin/datastore";
    private const string BackupProtocol = "proxmox-backup-protocol-v1";
    private const string ReaderProtocol = "proxmox-backup-reader-protocol-v1";
    private const int MaximumLog = 1024 * 1024;
    private const int MaximumRefusals = 32;
    private static readonly TimeSpan ClockTolerance = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, DatastoreView> _views = [];
    private readonly ConcurrentDictionary<TaskCompletionSource, bool> _open = [];
    private int _refusals;

    [GeneratedRegex("/{2,}")] private static partial Regex Slashes();

    private DatastoreView View(string datastore) => _views.GetOrAdd(datastore, name => new DatastoreView(context, name));

    public Task CloseIdleAsync() => Task.WhenAll(_views.Values.Select(view => view.CloseIdleAsync()));

    public async Task HandleAsync(ReceiverRequest request)
    {
        var http = request.Context.Request;
        // The client written in Rust sends "//api2/json/…" for some calls.
        var path = Slashes().Replace(http.Path.Value ?? "", "/").TrimEnd('/');
        if (!path.StartsWith(Root, StringComparison.Ordinal)) throw Unknown();
        path = path[Root.Length..];
        var isUpgrade = path is "backup" or "reader";
        // Every call comes from a process of its own; without this an idle connection would stay open for an hour.
        if (!isUpgrade) request.Context.Response.Headers.Connection = "close";

        if (path == "ping")
        {
            await request.AnswerAsync(new JsonObject { ["pong"] = true });
            return;
        }
        if (path == "access/ticket")
            throw new ReceiverException("MatBu nimmt nur API-Token an. Bitte im Storage als Benutzer die Token-Kennung (Name@pbs!Token) und als Passwort das Token-Geheimnis eintragen.", status: StatusCodes.Status401Unauthorized);

        var (tokenId, datastores) = await AuthenticateAsync(request);
        if (isUpgrade)
        {
            if (http.Method != "GET") throw Unknown();
            await UpgradeAsync(request, tokenId, datastores, path == "backup");
            return;
        }
        if (path == "version" && http.Method == "GET")
        {
            await request.AnswerAsync(new JsonObject { ["version"] = "4.2", ["release"] = "1", ["repoid"] = "matbu" });
            return;
        }
        if (path == DatastoreRoot && http.Method == "GET")
        {
            await request.AnswerAsync(new JsonArray([.. datastores.Select(item => (JsonNode)new JsonObject { ["store"] = item.Name, ["comment"] = item.Comment })]));
            return;
        }
        if (!path.StartsWith(DatastoreRoot + "/", StringComparison.Ordinal) || path[(DatastoreRoot.Length + 1)..].Split('/') is not [var datastore, var action]) throw Unknown();
        EnsureAllowed(datastores, datastore, tokenId);
        await HandleDatastoreAsync(request, View(datastore), http.Method, action);
    }

    private static ReceiverException Unknown() => new("Diese Funktion gibt es in MatBu nicht.", status: StatusCodes.Status404NotFound);

    // ---- Access -------------------------------------------------------------------------------------------------------------------

    private async Task<(string TokenId, IReadOnlyList<ProxmoxDatastore> Datastores)> AuthenticateAsync(ReceiverRequest request)
    {
        if (ReadToken(request.Context.Request.Headers.Authorization.ToString()) is { } token)
        {
            var datastores = await context.Backend.AuthenticateAsync(token.Id, token.Secret, request.Aborted);
            if (datastores.Count > 0) return (token.Id, datastores);
            context.Logger.LogWarning("Proxmox receiver: wrong access token {Token} from {Address}", token.Id, request.Context.Connection.RemoteIpAddress);
        }
        // Whoever guesses has to wait; only so many at once, because every one of them holds a connection.
        if (Interlocked.Increment(ref _refusals) <= MaximumRefusals)
            try { await Task.Delay(context.Options.WrongTokenDelay, context.Options.Clock, request.Aborted); }
            finally { Interlocked.Decrement(ref _refusals); }
        else
        {
            Interlocked.Decrement(ref _refusals);
            throw new ReceiverException("Zu viele Anmeldungen mit falschem Token. Bitte später erneut versuchen.", status: StatusCodes.Status429TooManyRequests);
        }
        throw new ReceiverException("Anmeldung abgelehnt: MatBu kennt dieses API-Token nicht oder das Geheimnis ist falsch.", status: StatusCodes.Status401Unauthorized);
    }

    /// <summary>"PBSAPIToken=id:secret" (Perl) or "PBSAPIToken id:secret" with an encoded secret (Rust).</summary>
    internal static (string Id, string Secret)? ReadToken(string header)
    {
        const string scheme = "PBSAPIToken";
        if (header.Length <= scheme.Length + 1 || !header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) || header[scheme.Length] is not ('=' or ' ')) return null;
        var token = header[(scheme.Length + 1)..].Trim();
        var colon = token.IndexOf(':');
        return colon <= 0 || colon == token.Length - 1 ? null : (Uri.UnescapeDataString(token[..colon]), Uri.UnescapeDataString(token[(colon + 1)..]));
    }

    private static void EnsureAllowed(IReadOnlyList<ProxmoxDatastore> datastores, string datastore, string tokenId)
    {
        if (datastores.All(item => item.Name != datastore)) throw new ReceiverException($"Den Datastore '{datastore}' gibt es nicht oder das Token '{tokenId}' darf ihn nicht benutzen.", status: StatusCodes.Status403Forbidden);
    }

    private async Task EnsureStillAllowedAsync(ReceiverRequest request, string datastore)
    {
        if (ReadToken(request.Context.Request.Headers.Authorization.ToString()) is { } token
            && (await context.Backend.AuthenticateAsync(token.Id, token.Secret, request.Aborted)).Any(item => item.Name == datastore)) return;
        throw new ReceiverException($"Der Zugang „{datastore}“ wurde in MatBu geändert oder gelöscht.", status: StatusCodes.Status401Unauthorized);
    }

    // ---- Lists, notes, protection -------------------------------------------------------------------------------------------------

    private async Task HandleDatastoreAsync(ReceiverRequest request, DatastoreView view, string method, string action)
    {
        // The body of this one is the file itself.
        if (action != "upload-backup-log") await request.ReadBodyParametersAsync();
        request.RefuseNamespace();
        switch (method, action)
        {
            case ("GET", "status"):
                var status = await view.GetStatusAsync(request.Aborted);
                await request.AnswerAsync(Describe(status));
                break;
            case ("GET", "snapshots"):
                await request.AnswerAsync(await ListSnapshotsAsync(request, view));
                break;
            case ("GET", "groups"):
                await request.AnswerAsync(await ListGroupsAsync(request, view));
                break;
            case ("GET", "files"):
                await request.AnswerAsync(Describe(await view.FilesAsync(await FindAsync(request, view), request.Aborted)));
                break;
            case ("GET", "notes"):
                await request.AnswerAsync((await FindAsync(request, view)).Notes);
                break;
            case ("PUT", "notes"):
                await view.MarkAsync((await FindAsync(request, view)).Id, request.Text("notes") ?? "", null, request.Aborted);
                await request.AnswerAsync(null);
                break;
            case ("GET", "protected"):
                await request.AnswerAsync((await FindAsync(request, view)).Protected);
                break;
            case ("PUT", "protected"):
                var isProtected = request.Flag("protected") ?? throw new ReceiverException("Der Parameter 'protected' fehlt.");
                await view.MarkAsync((await FindAsync(request, view)).Id, null, isProtected, request.Aborted);
                await request.AnswerAsync(null);
                break;
            case ("POST", "prune"):
                await request.AnswerAsync(await ListAsKeptAsync(request, view));
                break;
            case ("DELETE", "snapshots" or "groups"):
                throw new ReceiverException("Versionen werden in MatBu gelöscht.", status: StatusCodes.Status403Forbidden);
            case ("POST", "upload-backup-log"):
                await StoreLogAsync(request, view);
                break;
            default:
                throw Unknown();
        }
    }

    private static async Task<SnapshotInfo> FindAsync(ReceiverRequest request, DatastoreView view)
    {
        var (type, id, time) = request.Snapshot();
        return await view.FindAsync(type, id, time, request.Aborted);
    }

    private static JsonObject Describe(RepositoryStatus status)
    {
        // Without an answer of the target about its size only what the repository occupies is known.
        var total = status.TotalBytes ?? status.StoredBytes;
        var free = status.TotalBytes is null ? 0 : Math.Clamp(status.FreeBytes ?? 0, 0, total);
        return new JsonObject { ["total"] = total, ["used"] = total - free, ["avail"] = free };
    }

    private static JsonArray Describe(IReadOnlyList<ReceivedFile> files) =>
        new([.. files.Select(file => (JsonNode)new JsonObject { ["filename"] = file.Name, ["size"] = file.Size, ["crypt-mode"] = "none" })]);

    private async Task<JsonArray> ListSnapshotsAsync(ReceiverRequest request, DatastoreView view)
    {
        var (type, id) = (request.Text("backup-type"), request.Text("backup-id"));
        var versions = await view.ListAsync(type, id, request.Aborted);
        if (type is null && id is null) view.Trim(versions);
        var result = new JsonArray();
        foreach (var version in versions)
        {
            var files = await view.FilesAsync(version, request.Aborted);
            var item = CreateItem(view, version);
            item["size"] = files.Sum(file => file.Size);
            item["files"] = Describe(files);
            item["protected"] = version.Protected;
            if (version.TokenId.Length > 0) item["owner"] = version.TokenId;
            if (version.Notes.Length > 0) item["comment"] = version.Notes.Split('\n')[0].Trim();
            // Every version was read back when it was written, and it is checked again and again; a version that lost blocks must be seen at the Proxmox host too.
            item["verification"] = new JsonObject { ["state"] = version.State == SnapshotState.Ok ? "ok" : "failed", ["upid"] = CreateTaskId(version) };
            result.Add(item);
        }
        return result;
    }

    private static JsonObject CreateItem(DatastoreView view, SnapshotInfo version)
    {
        var (type, id) = view.GuestOf(version);
        return new JsonObject { ["backup-type"] = type, ["backup-id"] = id, ["backup-time"] = version.BackupTime };
    }

    /// <summary>The clients read this field only if it looks like a task of Proxmox; there is none behind it.</summary>
    private static string CreateTaskId(SnapshotInfo version) =>
        $"UPID:matbu:00000001:00000001:00000001:{version.CreatedUtc.ToUnixTimeSeconds():X8}:verify:{version.Id}:{(version.TokenId.Length > 0 ? version.TokenId : "matbu@pbs")}:";

    private async Task<JsonArray> ListGroupsAsync(ReceiverRequest request, DatastoreView view)
    {
        var result = new JsonArray();
        foreach (var group in (await view.ListAsync(null, null, request.Aborted)).GroupBy(version => version.Group))
        {
            var newest = group.MaxBy(version => version.BackupTime)!;
            var (type, id) = view.GuestOf(newest);
            var item = new JsonObject
            {
                ["backup-type"] = type,
                ["backup-id"] = id,
                ["last-backup"] = newest.BackupTime,
                ["backup-count"] = group.Count(),
                ["files"] = new JsonArray([.. (await view.FilesAsync(newest, request.Aborted)).Select(file => (JsonNode)file.Name)])
            };
            if (newest.TokenId.Length > 0) item["owner"] = newest.TokenId;
            result.Add(item);
        }
        return result;
    }

    /// <summary>How long versions stay is decided in MatBu. The job of the Proxmox host must not fail because of that, so the answer is: everything is kept.</summary>
    private async Task<JsonArray> ListAsKeptAsync(ReceiverRequest request, DatastoreView view)
    {
        var (type, id) = request.Guest();
        var result = new JsonArray();
        foreach (var version in await view.ListAsync(type, id, request.Aborted))
        {
            var item = CreateItem(view, version);
            item["keep"] = true;
            item["protected"] = version.Protected;
            result.Add(item);
        }
        return result;
    }

    /// <summary>The log of the backup job arrives after the version is complete and can no longer become part of it; MatBu keeps it with the run.</summary>
    private async Task StoreLogAsync(ReceiverRequest request, DatastoreView view)
    {
        var version = await FindAsync(request, view);
        var log = Encoding.UTF8.GetString(ProxmoxBlob.Unpack(await request.ReadBodyAsync(16 * MaximumLog), 16 * MaximumLog)).Replace("\r\n", "\n");
        // The end tells how it went, so that is what stays.
        if (log.Length > MaximumLog) log = "[…]\n" + log[^(MaximumLog - 8)..];
        await context.Backend.StoreLogAsync(GetDatastore(version), version.Id, log, request.Aborted);
        await request.AnswerAsync(null);
    }

    private static string GetDatastore(SnapshotInfo version) => version.Group.Split('/')[1];

    // ---- Backup and restore -------------------------------------------------------------------------------------------------------

    private async Task UpgradeAsync(ReceiverRequest request, string tokenId, IReadOnlyList<ProxmoxDatastore> datastores, bool isBackup)
    {
        var protocol = isBackup ? BackupProtocol : ReaderProtocol;
        if (request.Context.Features.Get<IHttpUpgradeFeature>() is not { IsUpgradableRequest: true } upgrade || request.Context.Request.Headers.Upgrade != protocol)
            throw new ReceiverException($"Diese Verbindung muss auf {protocol} umgestellt werden.");
        var datastore = request.Required("store");
        EnsureAllowed(datastores, datastore, tokenId);
        request.RefuseNamespace();
        var (type, id, time) = request.Snapshot();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _open[ended] = true;
        try
        {
            if (isBackup) await RunBackupAsync(request, upgrade, new BackupTarget(datastore, tokenId, type, id, time));
            else await RunReaderAsync(request, upgrade, datastore, type, id, time);
        }
        finally
        {
            _open.TryRemove(ended, out _);
            ended.SetResult();
        }
    }

    /// <summary>Until every backup that was open has been closed and recorded.</summary>
    public async Task WaitForSessionsAsync(TimeSpan patience)
    {
        try { await Task.WhenAll(_open.Keys.Select(ended => ended.Task)).WaitAsync(patience); }
        catch (TimeoutException) { context.Logger.LogWarning("Proxmox sessions did not end in time"); }
    }

    private async Task RunBackupAsync(ReceiverRequest request, IHttpUpgradeFeature upgrade, BackupTarget target)
    {
        if (request.Flag("benchmark") == true)
        {
            await using var benchmark = new BenchmarkSession(context);
            await bridge.RunAsync(request.Context, upgrade, BackupProtocol, benchmark, target.Datastore, () => EnsureStillAllowedAsync(request, target.Datastore));
            return;
        }

        ProxmoxBackupSession session;
        try { session = await OpenBackupAsync(request, target); }
        catch (Exception ex) when (!request.Aborted.IsCancellationRequested)
        {
            await ReportAsync(target, null, ex is ReceiverException or RepositoryException ? ex.Message : $"Die Sicherung konnte nicht begonnen werden: {ex.Message}");
            throw;
        }

        context.Logger.LogInformation("Proxmox backup of {Guest} into {Datastore} started", target.Guest, target.Datastore);
        ExceptionDispatchInfo? failure = null;
        try
        {
            await using (session) await bridge.RunAsync(request.Context, upgrade, BackupProtocol, session, target.Datastore, () => EnsureStillAllowedAsync(request, target.Datastore));
        }
        catch (Exception ex)
        {
            failure = ExceptionDispatchInfo.Capture(ex);
            context.Logger.LogWarning(ex, "Proxmox backup of {Guest} into {Datastore} broke off", target.Guest, target.Datastore);
            session.NoteError($"Die Verbindung zum Proxmox-Host ist abgebrochen: {ex.Message}");
        }

        if (session.Completed is { } version)
        {
            context.Logger.LogInformation("Proxmox backup of {Guest} into {Datastore} completed as version {Snapshot}", target.Guest, target.Datastore, version.Id);
            _ = View(target.Datastore).WarmUpAsync(version, CancellationToken.None);
            await ReportAsync(target, version, null);
            return;
        }
        var error = session.Error ?? "Der Proxmox-Host hat die Verbindung beendet, bevor die Sicherung fertig war.";
        context.Logger.LogWarning("Proxmox backup of {Guest} into {Datastore} failed: {Error}", target.Guest, target.Datastore, error);
        await ReportAsync(target, null, error);
        // Still an ordinary request: then it has to be answered as one.
        if (!request.Context.Response.HasStarted) failure?.Throw();
    }

    /// <summary>
    /// From here until the first answers the file system of the guest may stand still, so nothing looks at the target. Everything that could go wrong is said
    /// now, before the connection is switched over.
    /// </summary>
    private async Task<ProxmoxBackupSession> OpenBackupAsync(ReceiverRequest request, BackupTarget target)
    {
        request.RefuseEncryption();
        var now = context.Options.Clock.GetUtcNow();
        if (target.Time <= 0 || target.Time > now.Add(ClockTolerance).ToUnixTimeSeconds())
            throw new ReceiverException($"Die Uhr des Proxmox-Hosts stimmt nicht: Die Sicherung trägt die Zeit {Time(target.Time)}, hier ist es {Time(now.ToUnixTimeSeconds())}. Bitte die Uhr des Hosts stellen.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Aborted);
        timeout.CancelAfter(context.Options.StartTimeout);
        IRepositorySession? repository = null;
        try
        {
            repository = await OpenInTimeAsync(target.Datastore, new SessionRequest { Purpose = SessionPurpose.Backup, Group = target.Group, RunId = Guid.NewGuid().ToString("N"), Quick = true }, timeout.Token);
            var versions = await repository.ListSnapshotsAsync(target.Group, timeout.Token);
            if (versions.FirstOrDefault() is { TokenId.Length: > 0 } newest && newest.TokenId != target.TokenId)
                throw new ReceiverException($"Die Sicherungen von {target.Guest} gehören zum Token '{newest.TokenId}'. Zwei Gäste mit derselben Nummer dürfen sich nicht vermischen: Bitte für jeden Cluster einen eigenen Datastore mit eigenem Token anlegen.", status: StatusCodes.Status403Forbidden);
            if (versions.Count > 0 && versions.Max(version => version.BackupTime) is var last && target.Time <= last)
                throw new ReceiverException($"Von {target.Guest} gibt es schon eine Sicherung vom {Time(last)}; diese trägt die Zeit {Time(target.Time)}. Geht die Uhr des Proxmox-Hosts nach?");
            return new ProxmoxBackupSession(context, repository, target);
        }
        catch (Exception ex)
        {
            if (repository is not null) await repository.DisposeAsync();
            if (ex is OperationCanceledException && !request.Aborted.IsCancellationRequested) throw new ReceiverException("Das Repository antwortet gerade nicht.", ex, StatusCodes.Status503ServiceUnavailable);
            throw;
        }
    }

    /// <summary>Even a repository that does not listen to being cancelled may not hold up the guest. A session that comes too late is closed.</summary>
    private async Task<IRepositorySession> OpenInTimeAsync(string datastore, SessionRequest request, CancellationToken cancellationToken)
    {
        var opening = Task.Run(() => context.Backend.OpenSessionAsync(datastore, request, cancellationToken), CancellationToken.None);
        try { return await opening.WaitAsync(cancellationToken); }
        catch (OperationCanceledException)
        {
            _ = opening.ContinueWith(async late => await late.Result.DisposeAsync(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            throw;
        }
    }

    private static string Time(long seconds) => $"{DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(seconds, 0, 253402300799)):dd.MM.yyyy HH:mm:ss} UTC";

    private async Task RunReaderAsync(ReceiverRequest request, IHttpUpgradeFeature upgrade, string datastore, string type, string id, long time)
    {
        var version = await View(datastore).FindAsync(type, id, time, request.Aborted);
        var repository = await context.Backend.OpenSessionAsync(datastore, new SessionRequest { Purpose = SessionPurpose.Read, SnapshotId = version.Id, Quick = true }, request.Aborted);
        SnapshotDocument? snapshot;
        try { snapshot = await repository.GetSnapshotAsync(version.Id, request.Aborted) ?? throw new ReceiverException("Diese Version gibt es in MatBu nicht mehr."); }
        catch
        {
            await repository.DisposeAsync();
            throw;
        }
        context.Logger.LogInformation("Proxmox reads version {Snapshot} of {Guest} from {Datastore}", version.Id, $"{type}/{id}", datastore);
        await using var session = new ProxmoxReaderSession(context, repository, snapshot);
        await bridge.RunAsync(request.Context, upgrade, ReaderProtocol, session, datastore, () => EnsureStillAllowedAsync(request, datastore));
    }

    private async Task ReportAsync(BackupTarget target, SnapshotInfo? version, string? error)
    {
        try { await context.Backend.ReportAsync(target.Datastore, target.Guest, version, error, CancellationToken.None); }
        catch (Exception ex) { context.Logger.LogError(ex, "The Proxmox backup of {Guest} could not be recorded", target.Guest); }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var view in _views.Values) await view.DisposeAsync();
    }
}

/// <summary>"proxmox-backup-client benchmark": sends data to measure the line; nothing is stored.</summary>
internal sealed class BenchmarkSession(ReceiverContext context) : ReceiverSession(context)
{
    public override Task HandleAsync(ReceiverRequest request) => request.Context.Request is { Method: "POST", Path.Value: "/speedtest" }
        ? DiscardBodyAsync(request)
        : throw new ReceiverException("In einem Geschwindigkeitstest wird nichts gesichert.");
}
