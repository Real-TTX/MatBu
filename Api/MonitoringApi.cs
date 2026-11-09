using MatBu.Data;
using MatBu.Models;

namespace MatBu.Api;

/// <summary>The health of MatBu for monitoring software: <c>/health</c>, <c>/api/monitoring/health</c> (with the monitoring token) and the token itself (administrators).</summary>
public static class MonitoringApi
{
    public static void MapMonitoringApi(this WebApplication app)
    {
        app.MapGet("/api/summary", (PersistentStore store) =>
        {
            var data = store.Read();
            return Results.Ok(new
            {
                activeTasks = data.Tasks.Count(t => t.Enabled),
                healthyObjects = data.Objects.Count(o => o.Status == ObjectStatus.Healthy),
                attentionObjects = data.Objects.Count(o => o.Status != ObjectStatus.Healthy),
                lastBackup = data.Tasks.Where(t => t.LastRun is not null).OrderByDescending(t => t.LastRun).FirstOrDefault()?.LastRun,
                transfer = new[] { 68, 74, 72, 81, 78, 86, 91 }
            });
        });
        app.MapGet("/health", () => Results.Ok(new { status = "Healthy", timestamp = DateTimeOffset.UtcNow }));
        app.MapGet("/api/monitoring/health", (PersistentStore store) =>
        {
            var data = store.Read();
            var failureCutoff = DateTimeOffset.UtcNow.AddHours(-24);
            var unhealthyObjects = data.Objects.Where(x => x.Status != ObjectStatus.Healthy).Select(x => new { x.Id, x.Name, status = x.Status.ToString(), x.Detail }).ToList();
            var failedJobs = data.TransferJobs.Count(x =>
                x.State.Equals("Fehler", StringComparison.OrdinalIgnoreCase) &&
                x.UpdateDate >= failureCutoff);
            var failedTasks = data.Tasks.Where(x => x.State.Equals("Fehler", StringComparison.OrdinalIgnoreCase))
                .Select(x => new { x.Id, x.Name, x.LastRun })
                .ToList();
            var healthy = unhealthyObjects.Count == 0 && failedJobs == 0 && failedTasks.Count == 0;
            var payload = new
            {
                status = healthy ? "Healthy" : "Degraded",
                timestamp = DateTimeOffset.UtcNow,
                objects = new { total = data.Objects.Count, unhealthy = unhealthyObjects },
                tasks = new { failed = failedTasks },
                jobs = new
                {
                    failed = failedJobs,
                    failureWindowHours = 24,
                    active = data.TransferJobs.Count(x => x.State == "Running")
                }
            };
            return Results.Json(payload, statusCode: healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        });

        app.MapGet("/api/monitoring/token", (HttpContext context, PersistentStore store) =>
        {
            var data = store.Read();
            var session = data.UserSessions.FirstOrDefault(x => x.Token == context.Request.Cookies["matbu_session"] && x.ExpiresDate > DateTimeOffset.UtcNow);
            var user = session is null ? null : data.Users.FirstOrDefault(x => x.Id == session.UserId);
            return user?.Role == UserRole.Admin ? Results.Ok(new { token = store.GetMonitoringToken() }) : Results.Forbid();
        });
        app.MapPost("/api/monitoring/token/regenerate", (HttpContext context, PersistentStore store) =>
        {
            var data = store.Read();
            var session = data.UserSessions.FirstOrDefault(x => x.Token == context.Request.Cookies["matbu_session"] && x.ExpiresDate > DateTimeOffset.UtcNow);
            var user = session is null ? null : data.Users.FirstOrDefault(x => x.Id == session.UserId);
            return user?.Role == UserRole.Admin ? Results.Ok(new { token = store.RegenerateMonitoringToken() }) : Results.Forbid();
        });
    }
}
