using System.Collections.Concurrent;
using System.Text;
using MatBu.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MatBu.Tests.Engine;

/// <summary>
/// Plays a Proxmox VE node and a Proxmox Backup Server on one local port, as far as MatBu talks to them: guests, vzdump, the state of a task and
/// stopping it, and the snapshots a backup into PBS leaves there. No test contacts a real one.
/// </summary>
internal sealed class FakeProxmox : IAsyncDisposable
{
    public const string Node = "pve1";
    public static readonly (string Username, string Password) Token = ("root@pam!matbu", "test-secret");

    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, int> _tasks = new();
    private readonly List<(string Type, int Id, long Time)> _snapshots = [];

    private FakeProxmox(WebApplication app, string exportPath) { _app = app; ExportPath = exportPath; }

    public string ExportPath { get; }
    public List<(string Type, int Id)> Guests { get; } = [("qemu", 101), ("lxc", 102), ("qemu", 103)];
    /// <summary>What the task of a guest ends with; "OK" when not listed. Null: it never ends by itself.</summary>
    public Dictionary<int, string?> Exits { get; } = [];
    /// <summary>What happens to the first queries for the state of a task.</summary>
    public Queue<Func<HttpContext, Task>> StatusFailures { get; } = new();
    /// <summary>The guests whose task was stopped through the API.</summary>
    public ConcurrentQueue<int> Stopped { get; } = new();
    public ConcurrentQueue<int> Started { get; } = new();
    /// <summary>The bytes of the dump of a guest.</summary>
    public Func<int, byte[]> Dump { get; set; } = id => Encoding.UTF8.GetBytes($"VMA {id}");

    public string Location => $"{Address}?node={Node}&storage=dumps&path={Uri.EscapeDataString(ExportPath)}";
    public string PbsLocation => $"{Address}?datastore=backup&pveStorage=pbs";
    public BackupObject Source => new() { Kind = ObjectKind.Proxmox, Location = Location };
    private string Address => _app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First().TrimEnd('/') + "/";

    public IEnumerable<string> Files => Directory.EnumerateFiles(ExportPath).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal);

    public static async Task<FakeProxmox> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var fake = new FakeProxmox(app, Directory.CreateTempSubdirectory("matbu-pve-").FullName);
        fake.Map();
        await app.StartAsync();
        return fake;
    }

    private void Map()
    {
        _app.MapGet("/api2/json/version", () => Results.Json(new { data = new { version = "9.0" } }));
        _app.MapGet("/api2/json/cluster/resources", () => Results.Json(new { data = Guests.Select(guest => new { type = guest.Type, vmid = guest.Id, name = $"gast-{guest.Id}", node = Node, status = "running" }) }));
        _app.MapPost("/api2/json/nodes/{node}/vzdump", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            var id = int.Parse(form["vmid"]!);
            var type = Guests.Single(guest => guest.Id == id).Type;
            Started.Enqueue(id);
            if (Exits.GetValueOrDefault(id, "OK") is { } exit)
            {
                if (form["storage"] == "pbs") lock (_snapshots) _snapshots.Add((type == "qemu" ? "vm" : "ct", id, DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
                else WriteDump(type, id, complete: exit == "OK" || exit.StartsWith("WARNINGS", StringComparison.Ordinal));
            }
            var upid = $"UPID:{Node}:0000{id}:00000001:69000000:vzdump:{id}:root@pam:";
            _tasks[upid] = id;
            return Results.Json(new { data = upid });
        });
        _app.MapGet("/api2/json/nodes/{node}/tasks/{upid}/status", async (string upid, HttpContext context) =>
        {
            if (StatusFailures.TryDequeue(out var failure)) { await failure(context); return; }
            var id = _tasks[Uri.UnescapeDataString(upid)];
            var exit = Stopped.Contains(id) ? "unexpected status" : Exits.GetValueOrDefault(id, "OK");
            await context.Response.WriteAsJsonAsync(new { data = exit is null ? new { status = "running", exitstatus = (string?)null } : new { status = "stopped", exitstatus = (string?)exit } });
        });
        _app.MapDelete("/api2/json/nodes/{node}/tasks/{upid}", (string upid) =>
        {
            Stopped.Enqueue(_tasks[Uri.UnescapeDataString(upid)]);
            return Results.Json(new { data = (string?)null });
        });
        _app.MapGet("/api2/json/admin/datastore/{store}/snapshots", (HttpRequest request) =>
        {
            lock (_snapshots)
                return Results.Json(new
                {
                    data = _snapshots.Where(snapshot => snapshot.Type == request.Query["backup-type"] && $"{snapshot.Id}" == request.Query["backup-id"])
                        .Select(snapshot => new Dictionary<string, object> { ["backup-type"] = snapshot.Type, ["backup-id"] = $"{snapshot.Id}", ["backup-time"] = snapshot.Time, ["size"] = 4096L }).ToList()
                });
        });
    }

    /// <summary>The dump and what vzdump puts next to it; log and notes are the newer files.</summary>
    private void WriteDump(string type, int id, bool complete)
    {
        var name = Path.Combine(ExportPath, $"vzdump-{type}-{id}-{DateTime.UtcNow:yyyy_MM_dd-HH_mm_ss}");
        var archive = name + (type == "qemu" ? ".vma" : ".tar");
        var now = DateTime.UtcNow;
        if (complete)
        {
            File.WriteAllBytes(archive, Dump(id));
            File.SetLastWriteTimeUtc(archive, now);
            File.WriteAllText(archive + ".notes", $"gast-{id}");
            File.SetLastWriteTimeUtc(archive + ".notes", now.AddSeconds(1));
        }
        File.WriteAllText(name + ".log", "INFO: log");
        File.SetLastWriteTimeUtc(name + ".log", now.AddSeconds(2));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        try { Directory.Delete(ExportPath, recursive: true); } catch (IOException) { }
    }
}
