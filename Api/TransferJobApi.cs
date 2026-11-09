using MatBu.Data;
using MatBu.Models;

namespace MatBu.Api;

/// <summary>The runs of the jobs (<c>/api/transfer-jobs</c>) for the live pages (history, job detail, dashboard) and for scripts (session cookie).</summary>
public static class TransferJobApi
{
    public static void MapTransferJobApi(this WebApplication app)
    {
        app.MapGet("/api/transfer-jobs", (PersistentStore store) => Results.Ok(store.Read().TransferJobs.OrderByDescending(x => x.UpdateDate)));
        app.MapGet("/api/transfer-jobs/{id:long}", (long id, PersistentStore store) =>
        {
            var data = store.Read();
            var job = data.TransferJobs.FirstOrDefault(x => x.Id == id);
            return job is null
                ? Results.NotFound()
                : Results.Ok(new
                {
                    job,
                    steps = data.JobSteps.Where(x => x.TransferJobId == id).OrderBy(x => x.Sequence)
                });
        });
        app.MapPost("/api/transfer-jobs/{id:long}/cancel", (long id, HttpContext context, PersistentStore store) =>
        {
            // Role gate is in-handler: the shared write-guard middleware only covers /api/tasks and /api/objects.
            var user = CurrentUser(context, store);
            if (user is null) return Results.Unauthorized();
            // Results.Forbid() throws when no auth scheme is registered (there is none); return an explicit 403.
            if (user.Role == UserRole.User) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var job = store.Read().TransferJobs.FirstOrDefault(x => x.Id == id);
            if (job is null) return Results.NotFound();
            if (job.State != "Running") return Results.Conflict(new { message = "Nur laufende Ausführungen können abgebrochen werden." });
            var applied = false;
            store.Update(data =>
            {
                var current = data.TransferJobs.FirstOrDefault(x => x.Id == id);
                if (current is null || current.State != "Running") return; // re-check inside the transaction (cancel-vs-completion race)
                current.CancelRequested = true;
                current.Phase = JobPhase.Cancelling;
                current.UpdateDate = DateTimeOffset.UtcNow;
                foreach (var command in data.SecondaryCommands.Where(c => c.TransferId == current.TransferId && c.State is "Queued" or "Running"))
                {
                    command.CancelRequested = true;
                    command.UpdateDate = DateTimeOffset.UtcNow;
                }
                applied = true;
            });
            return applied
                ? Results.Ok(new { message = "Abbruch angefordert." })
                : Results.Conflict(new { message = "Nur laufende Ausführungen können abgebrochen werden." });
        });
    }


    private static AppUser? CurrentUser(HttpContext context, PersistentStore store)
    {
        var data = store.Read();
        var session = data.UserSessions.FirstOrDefault(item => item.Token == context.Request.Cookies["matbu_session"] && item.ExpiresDate > DateTimeOffset.UtcNow);
        return session is null ? null : data.Users.FirstOrDefault(item => item.Id == session.UserId);
    }
}
