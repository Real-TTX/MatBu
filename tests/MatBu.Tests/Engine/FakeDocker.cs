using System.Collections.Concurrent;
using System.Formats.Tar;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MatBu.Tests.Engine;

/// <summary>
/// Plays the Docker engine on a unix socket as far as MatBu reads a volume (a container with the volume, and the archive of its content) or restores to one, and as
/// far as it pauses containers.
/// </summary>
internal sealed class FakeDocker : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly string? _previous = Environment.GetEnvironmentVariable("DOCKER_SOCKET_PATH");

    private readonly string _socket;

    private FakeDocker(WebApplication app, string socket) { _app = app; _socket = socket; }

    public string Version { get; set; } = "28.5.1";
    /// <summary>The archive that was sent to be unpacked in the volume.</summary>
    public byte[] Unpacked { get; private set; } = [];

    /// <summary>The containers on this computer by name: "running" or "paused".</summary>
    public ConcurrentDictionary<string, string> Containers { get; } = new();
    /// <summary>Called for "pause web", "unpause web" and "exec web", before it happens; false: the engine answers with an error.</summary>
    public Func<string, bool> Request { get; set; } = _ => true;

    private IResult Change(string action, string name, string? state)
    {
        if (!Containers.ContainsKey(name)) return Results.NotFound();
        if (!Request($"{action} {name}")) return Results.StatusCode(500);
        if (state is null) return Results.Json(new { Id = "e1" });
        if (Containers[name] == state) return Results.Conflict();
        Containers[name] = state;
        return Results.NoContent();
    }

    /// <param name="files">The content of the volume "daten".</param>
    public static async Task<FakeDocker> StartAsync(SortedDictionary<string, byte[]> files)
    {
        // Short: the path of a unix socket may have about 100 characters.
        var socket = Path.Combine(Path.GetTempPath(), $"md-{Guid.NewGuid():N}"[..12]);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenUnixSocket(socket));
        var app = builder.Build();
        app.MapGet("/v1.41/volumes/daten", () => Results.Json(new { Name = "daten" }));
        app.MapPost("/v1.41/containers/create", () => Results.Json(new { Id = "c1" }));
        app.MapPost("/v1.41/containers/c1/start", () => Results.NoContent());
        app.MapDelete("/v1.41/containers/c1", () => Results.NoContent());
        app.MapGet("/v1.41/containers/c1/archive", async (HttpContext context) =>
        {
            context.Response.ContentType = "application/x-tar";
            await using var writer = new TarWriter(context.Response.Body, TarEntryFormat.Gnu, leaveOpen: true);
            await writer.WriteEntryAsync(new GnuTarEntry(TarEntryType.Directory, "source/"));
            foreach (var (path, content) in files)
                await writer.WriteEntryAsync(new GnuTarEntry(TarEntryType.RegularFile, "source/" + path) { DataStream = new MemoryStream(content) });
        });
        var docker = new FakeDocker(app, socket);
        app.MapGet("/v1.41/version", () => Results.Json(new { docker.Version }));
        app.MapGet("/v1.41/containers/{name}/json", (string name) => docker.Containers.TryGetValue(name, out var state)
            ? Results.Json(new { Id = name, Name = "/" + name, State = new { Running = true, Paused = state == "paused" } })
            : Results.NotFound());
        app.MapPost("/v1.41/containers/{name}/pause", (string name) => docker.Change("pause", name, "paused"));
        app.MapPost("/v1.41/containers/{name}/unpause", (string name) => docker.Change("unpause", name, "running"));
        app.MapPost("/v1.41/containers/{name}/exec", (string name) => docker.Change("exec", name, null));
        app.MapPost("/v1.41/exec/{id}/start", (string id) => Results.Text(""));
        app.MapGet("/v1.41/exec/{id}/json", (string id) => Results.Json(new { Running = false, ExitCode = 0 }));
        app.MapPut("/v1.41/containers/c1/archive", async (HttpContext context) =>
        {
            using var content = new MemoryStream();
            await context.Request.Body.CopyToAsync(content);
            docker.Unpacked = content.ToArray();
        });
        await app.StartAsync();
        Environment.SetEnvironmentVariable("DOCKER_SOCKET_PATH", socket);
        return docker;
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable("DOCKER_SOCKET_PATH", _previous);
        await _app.StopAsync();
        await _app.DisposeAsync();
        File.Delete(_socket);
    }
}
