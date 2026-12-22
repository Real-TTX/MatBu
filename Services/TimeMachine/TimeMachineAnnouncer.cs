using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using MatBu.Services.Repository;

namespace MatBu.Services.TimeMachine;

/// <summary>What the server writes down for the announcer.</summary>
public sealed record TimeMachineAnnouncement
{
    public string Name { get; init; } = "";
    public int Port { get; init; }
}

/// <summary>
/// Makes the server known in the network (Bonjour), so that a Mac lists it by itself. That works only right in the network of the computer and not behind the one
/// Docker makes for a container, so it is a small container of its own from the same image: the web interface of MatBu does not have to move there for it.
/// Without it everything works by address.
/// </summary>
public static partial class TimeMachineAnnouncer
{
    public const string Command = "time-machine-announce";
    private const string Program = "/usr/sbin/avahi-daemon";
    private const string ServiceFolder = "/etc/avahi/services";
    private const string ConfigurationPath = "/run/matbu-announce.conf";
    private const string ProcessIdPath = "/run/avahi-daemon/pid";
    /// <summary>The longest name of a service and of a computer.</summary>
    private const int LongestName = 63;
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(5);

    /// <summary>The networks Docker, Podman, Kubernetes and virtual machines make inside a computer. Nobody looks for a server there.</summary>
    [GeneratedRegex("^(lo|docker|br-[0-9a-f]{12}|veth|virbr|cni|flannel|cali|podman|vnet|tap|tun|fwbr|fwpr|fwln)")] private static partial Regex InnerNetwork();

    public static async Task<int> RunAsync(string dataPath, TextWriter output, CancellationToken cancellationToken)
    {
        if (!File.Exists(Program))
        {
            await output.WriteLineAsync("Avahi fehlt. Dieser Befehl läuft nur im Image von MatBu.");
            return 1;
        }
        var path = Path.Combine(dataPath, "time-machine", TimeMachineHost.AnnouncementFile);
        Process? daemon = null;
        var (shown, problem) = ("", "");
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var wanted = Read(path) is { } announcement && Interfaces() is { Count: > 0 } interfaces ? (Service: Service(announcement), Configuration: Configuration(Environment.MachineName, interfaces)) : default;
                    var key = wanted.Service + wanted.Configuration;
                    if (key != shown || key.Length > 0 && daemon is null or { HasExited: true })
                    {
                        await StopAsync(daemon);
                        daemon = null;
                        if (key.Length > 0)
                        {
                            // The package brings services of its own (SSH), which are not here at all.
                            foreach (var file in Directory.EnumerateFiles(ServiceFolder)) File.Delete(file);
                            await File.WriteAllTextAsync(Path.Combine(ServiceFolder, "matbu.service"), wanted.Service, cancellationToken);
                            await File.WriteAllTextAsync(ConfigurationPath, wanted.Configuration, cancellationToken);
                            // Left behind when the container was cut off. Numbers are small in a container and come again, so Avahi would believe that it runs already.
                            if (File.Exists(ProcessIdPath)) File.Delete(ProcessIdPath);
                            daemon = Process.Start(new ProcessStartInfo(Program, ["--no-drop-root", "--no-rlimits", "-f", ConfigurationPath]) { UseShellExecute = false });
                        }
                        if (key != shown) await output.WriteLineAsync(key.Length > 0 ? "Der Time-Machine-Server wird im Netz bekannt gemacht." : "Der Time-Machine-Server wird nicht mehr bekannt gemacht.");
                        shown = key;
                    }
                    problem = "";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NetworkInformationException)
                {
                    if (problem != ex.Message) await output.WriteLineAsync(ex.Message);
                    problem = ex.Message;
                }
                await Task.Delay(CheckInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException) { }
        await StopAsync(daemon);
        return 0;
    }

    /// <summary>The file is not there as long as the server does not run.</summary>
    private static TimeMachineAnnouncement? Read(string path)
    {
        try { return File.Exists(path) ? RepositoryJson.FromBytes<TimeMachineAnnouncement>(File.ReadAllBytes(path)) : null; }
        catch (Exception ex) when (ex is FileNotFoundException or System.Text.Json.JsonException) { return null; }
    }

    private static List<string> Interfaces() => [.. NetworkInterface.GetAllNetworkInterfaces()
        .Where(item => item.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown && item.NetworkInterfaceType != NetworkInterfaceType.Loopback && IsOuterNetwork(item.Name)
            && item.GetIPProperties().UnicastAddresses.Any(address => address.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
        .Select(item => item.Name).Order(StringComparer.Ordinal)];

    internal static bool IsOuterNetwork(string name) => !InnerNetwork().IsMatch(name);

    /// <summary>The computer often announces itself under its own name already, so this one gets another.</summary>
    internal static string Configuration(string computer, IEnumerable<string> interfaces)
    {
        var name = "matbu-" + Regex.Replace(computer.Split('.')[0].ToLowerInvariant(), "[^a-z0-9-]", "-");
        return $"""
            [server]
            host-name={name[..Math.Min(name.Length, LongestName)].TrimEnd('-')}
            use-ipv4=yes
            use-ipv6=no
            allow-interfaces={string.Join(',', interfaces)}
            enable-dbus=no
            [publish]
            publish-hinfo=no
            publish-workstation=no

            """.ReplaceLineEndings("\n");
    }

    /// <summary>The server, and that its share takes backups of Time Machine over SMB (0x82).</summary>
    internal static string Service(TimeMachineAnnouncement announcement) => $"""
        <?xml version="1.0" standalone='no'?>
        <!DOCTYPE service-group SYSTEM "avahi-service.dtd">
        <service-group>
          <name>{SecurityElement.Escape(Shorten(announcement.Name))}</name>
          <service>
            <type>_smb._tcp</type>
            <port>{announcement.Port}</port>
          </service>
          <service>
            <type>_adisk._tcp</type>
            <port>9</port>
            <txt-record>sys=waMa=0,adVF=0x100</txt-record>
            <txt-record>dk0=adVN={TimeMachineRules.ShareName},adVF=0x82</txt-record>
          </service>
        </service-group>

        """.ReplaceLineEndings("\n");

    private static string Shorten(string name)
    {
        while (Encoding.UTF8.GetByteCount(name) > LongestName) name = name[..^1];
        return name;
    }

    private static async Task StopAsync(Process? daemon)
    {
        if (daemon is null) return;
        if (!daemon.HasExited)
        {
            // It says goodbye to the network when it is asked to end, so the server disappears from the lists at once.
            _ = SambaServer.SendSignal(daemon.Id, SambaServer.Terminate);
            using var patience = new CancellationTokenSource(StopPatience);
            try { await daemon.WaitForExitAsync(patience.Token); }
            catch (OperationCanceledException) { daemon.Kill(); }
        }
        daemon.Dispose();
    }
}
