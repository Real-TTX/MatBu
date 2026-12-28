using MatBu.Logic;
using MatBu.Models;

namespace MatBu.Api;

/// <summary>The objects (sources and targets) for scripts (session cookie). The rules are those of the pages (BackupObjectLogic).</summary>
public static class ObjectApi
{
    public static void MapObjectApi(this WebApplication app)
    {
        app.MapGet("/api/objects", (Biz biz) => Results.Ok(BackupObjectLogic.List(biz).Select(row => WithUserName(biz, row.Object))));

        app.MapGet("/api/objects/{id:long}", (long id, Biz biz) =>
        {
            var detail = BackupObjectLogic.Get(biz, id);
            if (detail is null) return Results.NotFound();
            return Results.Ok(Complete(detail));
        });

        app.MapPost("/api/objects", async (ObjectUpsertRequest request, Biz biz, CancellationToken cancellationToken) =>
        {
            var (id, _) = await BackupObjectLogic.SaveAsync(biz, null, request.ToInput(), cancellationToken);
            return Results.Created($"/api/objects/{id}", Complete(BackupObjectLogic.Get(biz, id)!));
        });

        app.MapPut("/api/objects/{id:long}", async (long id, ObjectUpsertRequest request, Biz biz, CancellationToken cancellationToken) =>
        {
            if (BackupObjectLogic.Get(biz, id) is null) return Results.NotFound();
            await BackupObjectLogic.SaveAsync(biz, id, request.ToInput(), cancellationToken);
            return Results.Ok(Complete(BackupObjectLogic.Get(biz, id)!));
        });

        app.MapDelete("/api/objects/{id:long}", (long id, Biz biz) =>
        {
            if (BackupObjectLogic.Get(biz, id) is null) return Results.NotFound();
            BackupObjectLogic.Delete(biz, id);
            return Results.NoContent();
        });

        app.MapPost("/api/objects/{id:long}/test", async (long id, Biz biz, CancellationToken cancellationToken) =>
        {
            var result = await BackupObjectLogic.TestAsync(biz, id, cancellationToken);
            return result is null ? Results.NotFound() : Results.Ok(result);
        });
    }

    private static BackupObject WithUserName(Biz biz, BackupObject item)
    {
        if (BackupObjectLogic.UsesCredentials(item.Kind)) item.SmbUsername = BackupObjectLogic.Get(biz, item.Id)?.CredentialUserName;
        return item;
    }

    private static BackupObject Complete(BackupObjectDetail detail)
    {
        detail.Object.SmbUsername = detail.CredentialUserName;
        return detail.Object;
    }
}

/// <param name="IsEncrypted">Missing leaves it as it is. The recovery key of a new encrypted target is shown on the page of its repository.</param>
public sealed record ObjectUpsertRequest(string Name, ObjectKind Kind, ObjectDirection Direction, string Location, string Detail, string? SmbUsername, string? SmbPassword, long InstanceId = 1, bool? IsEncrypted = null)
{
    public BackupObjectInput ToInput() => new(Name, Kind, Direction, Location, Detail, InstanceId, SmbUsername, SmbPassword, IsEncrypted);
}
