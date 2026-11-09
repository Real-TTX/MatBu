using MatBu.Logic;

namespace MatBu.Api;

/// <summary>The health of MatBu for monitoring software: <c>/health</c>, <c>/api/monitoring/health</c> (with the monitoring token) and the token itself (administrators).</summary>
public static class MonitoringApi
{
    public static void MapMonitoringApi(this WebApplication app)
    {
        app.MapGet("/api/summary", (Biz biz) => Results.Ok(MonitoringLogic.Summary(biz)));

        // The liveness of the process (connection.js and the offline page ask it); /api/health is the health of the backups.
        app.MapGet("/health", () => Results.Ok(new { status = "Healthy", timestamp = DateTimeOffset.UtcNow }));

        app.MapGet("/api/monitoring/health", (HttpContext context, Biz biz) =>
        {
            var (healthy, payload) = MonitoringLogic.Health(biz, context.Request.Headers["X-MatBu-Token"].FirstOrDefault());
            return Results.Json(payload, statusCode: healthy ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable);
        });

        app.MapGet("/api/monitoring/token", (Biz biz) => Results.Ok(new { token = SettingsLogic.MonitoringToken(biz) }));
        app.MapPost("/api/monitoring/token/regenerate", (Biz biz) => Results.Ok(new { token = SettingsLogic.RegenerateMonitoringToken(biz) }));
    }
}
