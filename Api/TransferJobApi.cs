using System.Globalization;
using MatBu.Logic;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Api;

/// <summary>
/// The runs of the jobs (<c>/api/transfer-jobs</c>) for the live pages (history, job detail, dashboard) and for scripts (session cookie).
/// The business layer (<see cref="TransferJobLogic"/>) checks the permissions: everyone reads and cancels the runs of their own computers, administrators and operators all.
/// </summary>
public static class TransferJobApi
{
    private const string NotRunningMessage = "Nur laufende und wartende Ausführungen können abgebrochen werden.";

    public static void MapTransferJobApi(this WebApplication app)
    {
        // ?ids=1,2,3 and ?state=Running,Queued narrow the list to what a live page shows; without them every run.
        app.MapGet("/api/transfer-jobs", ([FromServices] Biz biz, string? ids, string? state) =>
            Results.Ok(TransferJobLogic.List(biz, ParseIds(ids), state)));

        app.MapGet("/api/transfer-jobs/{id:long}", (long id, [FromServices] Biz biz) =>
        {
            var run = TransferJobLogic.Get(biz, id);
            return run is null ? Results.NotFound() : Results.Ok(new { job = run.Job, steps = run.Steps, limit = run.LineLimitMbit });
        });

        app.MapPost("/api/transfer-jobs/{id:long}/cancel", (long id, [FromServices] Biz biz) => TransferJobLogic.Cancel(biz, id) switch
        {
            CancelOutcome.Requested => Results.Ok(new { message = "Abbruch angefordert." }),
            CancelOutcome.NotFound => Results.NotFound(),
            _ => Results.Conflict(new { message = NotRunningMessage }),
        });
    }

    private static IReadOnlyCollection<long>? ParseIds(string? ids)
    {
        if (ids is null)
        {
            return null;
        }

        return ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
            .Where(id => id > 0)
            .ToHashSet();
    }
}
