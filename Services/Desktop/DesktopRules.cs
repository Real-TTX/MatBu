using System.Security.Cryptography;
using System.Text;
using MatBu.Data;
using MatBu.Models;

namespace MatBu.Services.Desktop;

/// <summary>What belongs to the computers of people in the data of MatBu, and who may use it.</summary>
public static class DesktopRules
{
    /// <summary>The preset for people who have no profile of their own yet.</summary>
    public const long PresetUserId = 0;
    public const string Connected = "Bereit";
    private const string TokenPrefix = "mbd_";

    public static string NewToken() => TokenPrefix + DesktopPairing.NewSecret();

    /// <summary>The token is random and long, so a plain hash is enough: there is nothing to guess.</summary>
    public static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>
    /// The sessions of a computer in <see cref="Repository.RepositorySessionRegistry"/>, whose keys are otherwise the ids of instances: a negative one belongs to no instance.
    /// </summary>
    public static long SessionKeyOf(long deviceId) => -deviceId;

    public static DesktopDevice? FindDevice(PersistentStore store, string? token)
    {
        if (string.IsNullOrEmpty(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal)) return null;
        var hash = HashOf(token);
        return store.Query(data => data.DesktopDevices.FirstOrDefault(item => item.TokenHash == hash));
    }

    public static DesktopProfile? ProfileOf(AppData data, long userId) => data.DesktopProfiles.FirstOrDefault(item => item.UserId == userId);

    /// <summary>What applies to a person: their own profile, or what the preset would give them.</summary>
    public static DesktopProfile? EffectiveProfileOf(AppData data, long userId) => ProfileOf(data, userId) ?? ProfileOf(data, PresetUserId);

    /// <summary>The job of a computer follows the profile of its person.</summary>
    public static void Apply(DesktopProfile profile, BackupTask task, DateTimeOffset now) =>
        (task.TargetId, task.Retention, task.KeepAtLeast, task.CopyTargetId, task.CopyRetention, task.UpdateDate) =
        (profile.TargetId, profile.Retention, profile.KeepAtLeast, profile.CopyTargetId, profile.CopyRetention, now);

    /// <summary>Why this person cannot back up a computer at the moment, or null.</summary>
    public static string? FindObstacle(AppData data, DesktopProfile? profile)
    {
        if (profile is null || profile.TargetId == 0) return "Für dich ist noch kein Speicherplatz eingerichtet. Bitte frag deinen Admin.";
        if (!profile.Enabled) return "Sicherungen von Computern sind für dich ausgeschaltet. Bitte frag deinen Admin.";
        var target = data.Objects.FirstOrDefault(item => item.Id == profile.TargetId);
        var instance = target is null ? null : data.Instances.FirstOrDefault(item => item.Id == target.InstanceId);
        if (target is null || instance is null) return "Das Ziel deiner Sicherungen gibt es nicht mehr. Bitte frag deinen Admin.";
        return instance.Role == InstanceRole.Primary ? null : MatBuCapabilities.FindObstacle(instance, MatBuCapabilities.RepositoryOwners);
    }
}
