using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Api;

/// <summary>
/// The jobs (<c>/api/tasks</c>) for scripts (session cookie). The rules and permissions are those of <see cref="BackupTaskLogic"/>: a broken
/// rule answers 400 <c>{message, field}</c>, a missing permission 403.
/// </summary>
public static class TaskApi
{
    public static void MapTaskApi(this WebApplication app)
    {
        app.MapGet("/api/tasks", ([FromServices] Biz biz) => Results.Ok(BackupTaskLogic.All(biz)));

        app.MapPost("/api/tasks/{id:long}/run", (long id, [FromServices] Biz biz) => BackupTaskLogic.RunNow(biz, id) switch
        {
            RunNowResult.Planned => Results.Ok(new { message = "Task wurde zur sofortigen Ausführung eingeplant." }),
            RunNowResult.AlreadyPlanned => Results.Conflict(new { message = "Der Task ist bereits zur Ausführung eingeplant." }),
            _ => Results.NotFound(),
        });

        app.MapPost("/api/tasks", (BackupTask task, [FromServices] Biz biz) =>
        {
            var saved = BackupTaskLogic.Save(biz, null, task);
            return Results.Created($"/api/tasks/{saved.Id}", saved);
        });

        app.MapPut("/api/tasks/{id:long}", (long id, BackupTask task, [FromServices] Biz biz) =>
            BackupTaskLogic.Get(biz, id) is null ? Results.NotFound() : Results.Ok(BackupTaskLogic.Save(biz, id, task)));

        app.MapDelete("/api/tasks/{id:long}", (long id, [FromServices] Biz biz) =>
            BackupTaskLogic.Delete(biz, id) ? Results.NoContent() : Results.NotFound());
    }
}
