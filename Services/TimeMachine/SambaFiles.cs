using System.Text;
using SMBLibrary.Authentication.NTLM;

namespace MatBu.Services.TimeMachine;

/// <summary>
/// The files Samba runs with. They follow from the accesses alone and are written anew at every start and every change, so nothing has to be looked after in them.
/// <list type="bullet">
/// <item>All accesses share one name (<see cref="TimeMachineRules.ShareName"/>). Which folder is behind it says a file per person, which Samba reads after the sign-in.</item>
/// <item>The space a Mac sees is computed by MatBu. The option of Samba for it (<c>fruit:time machine max size</c>) counts only folders that end in "sparsebundle" and
/// does not know what the disk really has left.</item>
/// <item>Samba asks for a user of the system behind every name. Those carry a prefix, so that an access may be called "backup" or "root" and still is nobody else.</item>
/// </list>
/// </summary>
public sealed class SambaFiles(string folder, string stateFolder, string systemUserPath = "/etc/passwd")
{
    public const string UserPrefix = "tm-";
    private const string UserMark = ":MatBu Time Machine:";
    private const long FirstUserId = 100_000;

    public string ConfigurationPath => Path.Combine(folder, "smb.conf");
    public string PasswordPath => Path.Combine(folder, "smbpasswd");
    public string UserMapPath => Path.Combine(folder, "usermap");
    public string PeopleFolder => Path.Combine(folder, "people");
    public string SpaceFolder => Path.Combine(folder, "space");
    public string LockFolder => Path.Combine(folder, "lock");
    public string StateFolder => stateFolder;
    /// <summary>The list of the users of this computer.</summary>
    public string SystemUserPath => systemUserPath;

    public static string UserOf(string name) => UserPrefix + name;

    /// <summary>What Samba keeps instead of a password; it is worth as much as the password itself.</summary>
    public static string HashOf(string password) => Convert.ToHexString(NTLMCryptography.NTOWFv1(password));

    /// <summary>Characters that mean something in smb.conf. A path with one of them is refused instead of being changed.</summary>
    public static bool IsUsablePath(string path) => Path.IsPathFullyQualified(path) && path.All(character => character is not ('%' or '"') && !char.IsControl(character)) && !path.EndsWith(' ');

    /// <summary>For everyone; nothing in it depends on the accesses, so Samba runs on when one is added.</summary>
    public string Configuration(string serverName, int port) => Lines(
        "[global]",
        "server role = standalone server",
        $"server string = {string.Concat(serverName.Where(character => character != '%' && !char.IsControl(character)))}",
        $"smb ports = {port}",
        "server min protocol = SMB3",
        "disable netbios = yes",
        "map to guest = never",
        "restrict anonymous = 2",
        $"passdb backend = smbpasswd:{PasswordPath}",
        $"username map = {UserMapPath}",
        "idmap config * : backend = tdb",
        "idmap config * : range = 2000000-2999999",
        $"pid directory = {LockFolder}",
        $"lock directory = {LockFolder}",
        $"ncalrpc dir = {LockFolder}/rpc",
        $"state directory = {StateFolder}",
        $"cache directory = {StateFolder}",
        $"private dir = {StateFolder}",
        "load printers = no",
        "printcap name = /dev/null",
        "disable spoolss = yes",
        "usershare max shares = 0",
        "log level = 1",
        // What a Mac expects of a server for Time Machine: its own metadata, and a write that is acknowledged only once it is on the disk.
        "vfs objects = catia fruit streams_xattr",
        "fruit:aapl = yes",
        "fruit:model = TimeCapsule8,119",
        "fruit:metadata = stream",
        "fruit:nfs_aces = no",
        "fruit:delete_empty_adfiles = yes",
        "durable handles = yes",
        "kernel oplocks = no",
        "kernel share modes = no",
        "posix locking = no",
        $"include = {PeopleFolder}/%U.conf");

    /// <summary>The share as this one person sees it.</summary>
    public string Person(TimeMachineShare share) => Lines(
        $"[{TimeMachineRules.ShareName}]",
        $"path = {share.Folder}",
        $"valid users = {UserOf(share.Name)}",
        // The folders of a NAS often let in nobody but root and their own accounts. The access leaves its folder neither by a path nor by a link.
        "force user = root",
        "follow symlinks = no",
        "read only = no",
        "create mask = 0600",
        "directory mask = 0700",
        "fruit:time machine = yes",
        $"dfree command = {SpaceScriptPath(share.Name)}",
        // Samba measures this time by a clock that moves only once a minute: with any other value the Mac would see an old figure.
        "dfree cache time = 0");

    public string PersonPath(string name) => Path.Combine(PeopleFolder, name + ".conf");
    public string SpacePath(string name) => Path.Combine(SpaceFolder, name);
    public string SpaceScriptPath(string name) => Path.Combine(SpaceFolder, name + ".sh");
    public string SpaceScript(string name) => $"#!/bin/sh\nexec cat {SpacePath(name)}\n";

    /// <summary>Size and free space in blocks of 1024 bytes. A full share has one block left: Samba takes 0 for "unknown" and tells the Mac 1024 blocks.</summary>
    public static string Space(long limitBytes, long freeBytes) => $"{limitBytes / 1024} {Math.Max(1, freeBytes / 1024)} 1024\n";

    public static string Passwords(IEnumerable<TimeMachineShare> shares) =>
        string.Concat(shares.Select(share => $"{UserOf(share.Name)}:{UserIdOf(share)}:{new string('X', 32)}:{share.PasswordHash}:[U          ]:LCT-00000001:\n"));

    /// <summary>The name on the Mac → the user behind it. The mark at the beginning ends the search at the first hit.</summary>
    public static string UserMap(IEnumerable<TimeMachineShare> shares) => string.Concat(shares.Select(share => $"!{UserOf(share.Name)} = {share.Name}\n"));

    /// <summary>The users of the system with those of the accesses, and without those of accesses that are gone.</summary>
    public static string SystemUsers(string current, IEnumerable<TimeMachineShare> shares)
    {
        var text = new StringBuilder();
        foreach (var line in current.Split('\n').Where(line => line.Length > 0 && !line.Contains(UserMark, StringComparison.Ordinal))) text.Append(line).Append('\n');
        foreach (var share in shares) text.Append($"{UserOf(share.Name)}:x:{UserIdOf(share)}:65534{UserMark}/nonexistent:/usr/sbin/nologin\n");
        return text.ToString();
    }

    private static long UserIdOf(TimeMachineShare share) => FirstUserId + share.Id % 1_000_000;

    private static string Lines(params string[] lines) => string.Join('\n', lines) + "\n";
}
