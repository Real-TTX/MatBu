using System.Net.Http.Headers;
using MatBu.Data;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.Desktop;
using MatBu.Services.Repository;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Api;

/// <summary>
/// What a computer of a person asks for (<c>/api/desktop/v1</c>). <c>device/*</c> connects it, everything else needs the token it got (<c>Authorization: Bearer</c>).
/// It can add versions and read those of its person, and there is no way to delete one.
/// </summary>
public static class DesktopApi
{
    public const string Path = "/api/desktop";
    public const string StartRateLimit = "desktop-start";
    private static readonly TimeSpan SeenEvery = TimeSpan.FromMinutes(1);
    private static readonly RequestSizeLimitAttribute BodyLimit = new(RepositoryWire.MaximumBodyLength + 1024L * 1024);

    public sealed record StartInput(string? DeviceName, string? Platform, string? SystemVersion, string? AppVersion);
    public sealed record PollInput(string? DeviceCode);
    public sealed record HelloInput(string? DeviceName, string? SystemVersion, string? AppVersion);
    public sealed record RunInput(string? RunId);

    public static void MapDesktopApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(Path + "/v1");
        api.MapGet("/info", () => Results.Ok(new { app = "MatBu", version = MatBuVersion.Current, api = 1 }));
        api.MapPost("/device/start", Start).RequireRateLimiting(StartRateLimit);
        api.MapPost("/device/poll", Poll);
        api.MapDelete("/device", (HttpContext context, PersistentStore store, RepositorySessionRegistry sessions) => WithDeviceAsync(context, store, async device =>
        {
            await DesktopLogic.DisconnectAsync(store, sessions, device.Id, device.UserId);
            return Results.NoContent();
        }));
        api.MapPost("/hello", (HttpContext context, HelloInput input, PersistentStore store) => WithDeviceAsync(context, store, device => Task.FromResult(Hello(store, device, input))));
        api.MapPost("/runs", (HttpContext context, RunInput input, PersistentStore store, DesktopRuns runs) => WithDeviceAsync(context, store, async device =>
            Results.Ok(await runs.StartAsync(device, input.RunId ?? "", context.RequestAborted))));
        api.MapPost("/runs/{runId}/progress", (HttpContext context, string runId, DesktopRunProgress input, PersistentStore store, DesktopRuns runs) => WithDeviceAsync(context, store, device =>
            Task.FromResult(Results.Ok(new { cancel = runs.Report(device, runId, input) }))));
        api.MapPost("/runs/{runId}/finish", (HttpContext context, string runId, DesktopRunEnd input, PersistentStore store, DesktopRuns runs) => WithDeviceAsync(context, store, async device =>
        {
            await runs.FinishAsync(device, runId, input, context.RequestAborted);
            return Results.NoContent();
        }));
        api.MapGet("/computers", (HttpContext context, PersistentStore store) => WithDeviceAsync(context, store, device => Task.FromResult(Computers(store, device))));
        api.MapPost("/versions/{id:long}/session", (HttpContext context, long id, PersistentStore store, DesktopRuns runs) => WithDeviceAsync(context, store, async device =>
        {
            var (sessionId, versionId) = await runs.OpenVersionAsync(device, id, context.RequestAborted);
            return Results.Ok(new { sessionId, versionId });
        }));
        api.MapGet("/sessions/{sessionId}", (HttpContext context, string sessionId, PersistentStore store, RepositorySessionRegistry registry, IHostApplicationLifetime lifetime) =>
            Authenticate(context, store) is { } device ? RepositoryApi.DescribeForAsync(context, DesktopRules.SessionKeyOf(device.Id), sessionId, registry, lifetime) : Task.CompletedTask);
        api.MapPost("/sessions/{sessionId}/{operation}", (HttpContext context, string sessionId, string operation, PersistentStore store, RepositorySessionRegistry registry, IHostApplicationLifetime lifetime) =>
            Authenticate(context, store) is { } device ? RepositoryApi.InvokeForAsync(context, DesktopRules.SessionKeyOf(device.Id), sessionId, operation, registry, lifetime) : Task.CompletedTask).WithMetadata(BodyLimit);
    }

    private static IResult Start(HttpContext context, StartInput input, DesktopPairing pairing)
    {
        var name = Clean(input.DeviceName, 80);
        if (name.Length == 0) return Problem(StatusCodes.Status400BadRequest, "invalid", "Der Name des Computers fehlt.");
        var platform = input.Platform?.ToLowerInvariant() switch { "windows" => "windows", "macos" or "mac" or "osx" => "macos", _ => "" };
        if (pairing.Start(new DesktopComputer(name, platform, Clean(input.SystemVersion, 80), Clean(input.AppVersion, 40))) is not { } request)
            return Problem(StatusCodes.Status429TooManyRequests, "slow_down", "Gerade wollen sich zu viele Computer verbinden. Bitte gleich noch einmal versuchen.");
        return Results.Ok(new
        {
            deviceCode = request.DeviceCode,
            userCode = request.UserCode,
            verificationUrl = $"{context.Request.Scheme}://{context.Request.Host}/Connect?code={request.UserCode}",
            interval = DesktopPairing.PollSeconds,
            expiresIn = (int)DesktopPairing.Lifetime.TotalSeconds
        });
    }

    private static IResult Poll(PollInput input, DesktopPairing pairing) => pairing.Poll(input.DeviceCode) switch
    {
        (PairingState.Approved, var token, var accountName) => Results.Ok(new { token, accountName }),
        (PairingState.Pending, _, _) => Problem(StatusCodes.Status428PreconditionRequired, "authorization_pending", "Noch nicht bestätigt."),
        (PairingState.Denied, _, _) => Problem(StatusCodes.Status403Forbidden, "access_denied", "Die Verbindung wurde abgelehnt."),
        _ => Problem(StatusCodes.Status410Gone, "expired_token", "Der Code gilt nicht mehr.")
    };

    private static IResult Hello(PersistentStore store, DesktopDevice device, HelloInput input)
    {
        var (name, system, app) = (Clean(input.DeviceName, 80), Clean(input.SystemVersion, 80), Clean(input.AppVersion, 40));
        if (name.Length > 0 && name != device.Name || system.Length > 0 && system != device.SystemVersion || app.Length > 0 && app != device.AppVersion)
            store.Update(data =>
            {
                if (data.DesktopDevices.FirstOrDefault(item => item.Id == device.Id) is not { } current) return;
                (current.Name, current.SystemVersion, current.AppVersion, current.UpdateDate) = (name.Length > 0 ? name : current.Name, system.Length > 0 ? system : current.SystemVersion, app.Length > 0 ? app : current.AppVersion, DateTimeOffset.UtcNow);
                if (data.Tasks.FirstOrDefault(item => item.Id == current.TaskId) is { } task) task.Name = current.Name;
                if (data.Objects.FirstOrDefault(item => item.Id == current.ObjectId) is { } source) (source.Name, source.Location) = (current.Name, current.SystemVersion);
            });
        return store.Query(data =>
        {
            var profile = DesktopRules.ProfileOf(data, device.UserId);
            var last = data.TransferJobs.Where(item => item.TaskId == device.TaskId && item.OwnerUserId == device.UserId && TransferJobLogic.IsRestorable(item)).MaxBy(item => item.CreateDate);
            return Results.Ok(new
            {
                accountName = data.Users.FirstOrDefault(item => item.Id == device.UserId)?.UserName ?? "",
                computerId = device.Id,
                usedBytes = profile?.UsedBytes ?? 0,
                limitBytes = profile?.LimitBytes ?? 0,
                obstacle = DesktopRules.FindObstacle(data, profile),
                lastBackup = last?.CreateDate,
                isHeld = data.Tasks.FirstOrDefault(item => item.Id == device.TaskId)?.RetentionHold == true
            });
        });
    }

    /// <summary>All computers of the person, so that a new one can fetch the files of the old one.</summary>
    private static IResult Computers(PersistentStore store, DesktopDevice device) => store.Query(data =>
    {
        var versions = data.TransferJobs.Where(item => item.OwnerUserId == device.UserId && TransferJobLogic.IsRestorable(item)).ToLookup(item => item.TaskId);
        return Results.Ok(data.DesktopDevices.Where(item => item.UserId == device.UserId).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Select(item => new
        {
            id = item.Id,
            name = item.Name,
            platform = item.Platform,
            isThis = item.Id == device.Id,
            versions = versions[item.TaskId].OrderByDescending(job => job.CreateDate).Select(job => new { id = job.Id, date = job.CreateDate, bytes = job.TotalBytes, storedBytes = job.StoredBytes, warnings = job.WarningCount }).ToList()
        }).ToList());
    });

    private static async Task<IResult> WithDeviceAsync(HttpContext context, PersistentStore store, Func<DesktopDevice, Task<IResult>> action)
    {
        if (Find(context, store) is not { } device) return Problem(StatusCodes.Status401Unauthorized, "disconnected", "Dieser Computer ist nicht mehr verbunden.");
        if (device.LastSeenDate is null || DateTimeOffset.UtcNow - device.LastSeenDate > SeenEvery)
            store.Update(data =>
            {
                if (data.DesktopDevices.FirstOrDefault(item => item.Id == device.Id) is { } seen) seen.LastSeenDate = DateTimeOffset.UtcNow;
            });
        try { return await action(device); }
        catch (DesktopException exception)
        {
            return Problem(exception.Code switch { "gone" => StatusCodes.Status404NotFound, "not-allowed" => StatusCodes.Status403Forbidden, _ => StatusCodes.Status409Conflict }, exception.Code, exception.Message);
        }
        catch (RepositoryLimitException exception) { return Problem(StatusCodes.Status409Conflict, "limit", exception.Message); }
        // The target does not answer or somebody else works on it: the computer tries again later.
        catch (Exception exception) when (exception is RepositoryException or IOException or TimeoutException)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, "target", exception.Message);
        }
    }

    private static DesktopDevice? Authenticate(HttpContext context, PersistentStore store)
    {
        var device = Find(context, store);
        if (device is null) RepositoryApi.Refuse(context, StatusCodes.Status401Unauthorized, RepositoryHeaders.Error);
        return device;
    }

    private static DesktopDevice? Find(HttpContext context, PersistentStore store) =>
        AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var given) && given.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ? DesktopRules.FindDevice(store, given.Parameter) : null;

    private static IResult Problem(int status, string code, string error) => Results.Json(new { code, error }, statusCode: status);

    private static string Clean(string? text, int length)
    {
        var clean = new string([.. (text ?? "").Where(letter => !char.IsControl(letter))]).Trim();
        return clean.Length > length ? clean[..length].Trim() : clean;
    }
}
