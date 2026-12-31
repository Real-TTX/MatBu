using System.Diagnostics;
using MatBu.Models;

namespace MatBu.Services;

public sealed class ObjectConnectivityTester(SmbClientService smbClient, ProxmoxService proxmox, ProxmoxBackupServerService pbs)
{
    /// <summary>MatBu never opens a connection to it: a Mac, a computer, or a Proxmox without access to its API.</summary>
    public static bool SignsInItself(BackupObject item) => item.Kind is ObjectKind.Mac or ObjectKind.DesktopClient || item.Kind == ObjectKind.Proxmox && item.Location.Length == 0;

    public async Task<GatewayObjectTestResult> TestAsync(
        BackupObject item,
        string? username,
        string? password,
        CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        if (SignsInItself(item)) return new GatewayObjectTestResult(true, "Hier gibt es nichts zu testen: Diese Quelle meldet sich selbst bei MatBu.", 0);
        if (item.Kind == ObjectKind.LocalFolder)
        {
            var success = Directory.Exists(item.Location);
            return new GatewayObjectTestResult(
                success,
                success ? "Lokaler Pfad ist erreichbar." : "Lokaler Pfad wurde nicht gefunden.",
                started.ElapsedMilliseconds);
        }

        if (item.Kind == ObjectKind.DockerVolume)
            return new GatewayObjectTestResult(true, "Docker-Volume wird durch den lokalen Worker geprüft.", started.ElapsedMilliseconds);

        if (item.Kind == ObjectKind.Proxmox)
            return await proxmox.TestAsync(item.Location, username, password, cancellationToken);

        if (item.Kind == ObjectKind.ProxmoxBackupServer)
            return await pbs.TestAsync(item.Location, username, password, cancellationToken);

        if (item.Kind != ObjectKind.Smb)
            return new GatewayObjectTestResult(false, "Dieser Object-Typ unterstützt keinen lokalen Verbindungstest.", started.ElapsedMilliseconds);

        (string Username, string Password)? credential = string.IsNullOrWhiteSpace(username) || password is null
            ? null
            : (username.Trim(), password);
        return await smbClient.TestAsync(item.Location, item.Direction, credential, cancellationToken);
    }
}
