using MatBu.Data;
using MatBu.Models;
using MatBu.Services;

namespace MatBu.Api;

/// <summary>The objects (sources and targets) for scripts (session cookie).</summary>
public static class ObjectApi
{
    public static void MapObjectApi(this WebApplication app)
    {
        app.MapGet("/api/objects", (PersistentStore store) =>
        {
            var data = store.Read();
            foreach (var item in data.Objects.Where(x => UsesCredentials(x.Kind))) item.SmbUsername = store.GetSmbCredential(item.Id)?.Username;
            return Results.Ok(data.Objects);
        });
        app.MapGet("/api/objects/{id:long}", (long id, PersistentStore store) =>
        {
            var item = store.Read().Objects.FirstOrDefault(x => x.Id == id);
            if (item is null) return Results.NotFound();
            if (UsesCredentials(item.Kind)) item.SmbUsername = store.GetSmbCredential(item.Id)?.Username;
            return Results.Ok(item);
        });
        app.MapPost("/api/objects", (ObjectUpsertRequest request, PersistentStore store) =>
        {
            var item = request.ToObject();
            if (!store.Read().Instances.Any(x => x.Id == item.InstanceId)) return Results.BadRequest(new { message = "Die ausgewählte Instanz existiert nicht." });
            item.Id = store.NextId(store.Read().Objects.Select(x => x.Id));
            item.Status = ObjectStatus.Healthy;
            item.CreateDate = item.UpdateDate = DateTimeOffset.UtcNow;
            store.Update(data => { data.SmbCredentials.RemoveAll(x => x.ObjectId == item.Id); data.Objects.Add(item); if (UsesCredentials(item.Kind) && !string.IsNullOrWhiteSpace(request.SmbUsername) && request.SmbPassword is not null) store.SetSmbCredential(data, item.Id, request.SmbUsername, request.SmbPassword); });
            return Results.Created($"/api/objects/{item.Id}", item);
        });
        app.MapPut("/api/objects/{id:long}", (long id, ObjectUpsertRequest request, PersistentStore store) =>
        {
            var item = request.ToObject();
            var existing = store.Read().Objects.FirstOrDefault(x => x.Id == id);
            if (existing is null) return Results.NotFound();
            if (!store.Read().Instances.Any(x => x.Id == item.InstanceId)) return Results.BadRequest(new { message = "Die ausgewählte Instanz existiert nicht." });
            store.Update(data =>
            {
                var target = data.Objects.First(x => x.Id == id);
                target.Name = item.Name; target.Kind = item.Kind; target.Direction = item.Direction; target.Location = item.Location; target.Detail = item.Detail; target.InstanceId = item.InstanceId; target.UpdateDate = DateTimeOffset.UtcNow;
                if (!UsesCredentials(item.Kind)) data.SmbCredentials.RemoveAll(x => x.ObjectId == id);
                else if (!string.IsNullOrWhiteSpace(request.SmbUsername))
                {
                    var password = request.SmbPassword ?? store.GetSmbCredential(id)?.Password;
                    if (password is not null) store.SetSmbCredential(data, id, request.SmbUsername, password);
                }
            });
            return Results.Ok(item);
        });
        app.MapDelete("/api/objects/{id:long}", (long id, PersistentStore store) =>
        {
            var removed = false;
            store.Update(data => { removed = data.Objects.RemoveAll(x => x.Id == id) > 0; data.SmbCredentials.RemoveAll(x => x.ObjectId == id); });
            return removed ? Results.NoContent() : Results.NotFound();
        });
        app.MapPost("/api/objects/{id:long}/test", async (long id, PersistentStore store, SecondaryGatewayClient gateway, ObjectConnectivityTester tester, CancellationToken cancellationToken) =>
        {
            var item = store.Read().Objects.FirstOrDefault(x => x.Id == id);
            if (item is null) return Results.NotFound();
            var instance = store.Read().Instances.FirstOrDefault(x => x.Id == item.InstanceId);
            GatewayObjectTestResult result;
            if (instance is null)
            {
                result = new GatewayObjectTestResult(false, "Die zugeordnete MatBu-Instanz wurde nicht gefunden.", 0);
            }
            else if (instance.Role == InstanceRole.Secondary)
            {
                result = await gateway.TestObjectAsync(instance, item, store.GetSmbCredential(item.Id), cancellationToken);
            }
            else
            {
                var credential = store.GetSmbCredential(item.Id);
                result = await tester.TestAsync(item, credential?.Username, credential?.Password, cancellationToken);
            }

            store.Update(data =>
            {
                var current = data.Objects.FirstOrDefault(x => x.Id == id);
                if (current is null) return;
                current.Status = result.Success ? ObjectStatus.Healthy : ObjectStatus.Warning;
                current.LastTestDate = DateTimeOffset.UtcNow;
                current.LastTestMessage = result.Message;
                current.UpdateDate = DateTimeOffset.UtcNow;
            });
            return Results.Ok(result);
        });
    }

    private static bool UsesCredentials(ObjectKind kind) => kind is ObjectKind.Smb or ObjectKind.Proxmox or ObjectKind.ProxmoxBackupServer;
}

public sealed record ObjectUpsertRequest(string Name, ObjectKind Kind, ObjectDirection Direction, string Location, string Detail, string? SmbUsername, string? SmbPassword, long InstanceId = 1)
{
    public BackupObject ToObject() => new() { Name = Name, Kind = Kind, Direction = Direction, Location = Location, Detail = Detail, InstanceId = InstanceId };
}
