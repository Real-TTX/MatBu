using MatBu.Models;
using MatBu.Services;

namespace MatBu.Logic;

/// <summary>An instance in the list: online means the local Primary, or a Secondary that reported within the last 30 seconds.</summary>
public sealed record InstanceRow(MatBuInstance Instance, bool IsLocalPrimary, bool EffectivelyOnline);

/// <summary>What the setup page of a Secondary shows: its ready compose, or why there is none.</summary>
public sealed record SecondarySetup(MatBuInstance Instance, string Compose, string? Error);

/// <summary>How much of the line of a Secondary the backups may use (Mbit/s, null = no limit), and when: from/until as HH:mm, both empty = all day.</summary>
public sealed record LineLimitInput(int? FromSiteMbit, int? ToSiteMbit, string? From, string? Until, bool OnWeekends);

/// <summary>
/// The MatBu instances: the local Primary and the Secondaries that connect outward to it. Only administrators and
/// operators create, change, set up and delete Secondaries.
/// </summary>
public static class InstanceLogic
{
    public const long PrimaryId = 1;

    public static IReadOnlyList<InstanceRow> List(Biz biz, string? search = null, InstanceRole? role = null, InstanceStatus? status = null, string? sort = null)
    {
        biz.RequireEditor();
        var instances = biz.Store.ReadOverview().Instances.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            instances = instances.Where(item => item.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || item.Endpoint.Contains(text, StringComparison.OrdinalIgnoreCase));
        }

        if (role is not null) instances = instances.Where(item => item.Role == role);
        if (status is not null) instances = instances.Where(item => item.Status == status);
        instances = sort == "updated"
            ? instances.OrderByDescending(item => item.UpdateDate)
            : instances.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase);
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-30);
        return instances.Select(item =>
        {
            var isLocalPrimary = item.Role == InstanceRole.Primary && string.IsNullOrWhiteSpace(item.Endpoint);
            var online = isLocalPrimary || (item.Enabled && item.Status == InstanceStatus.Online && item.LastSeenDate >= cutoff);
            return new InstanceRow(item, isLocalPrimary, online);
        }).ToList();
    }

    public static MatBuInstance? Get(Biz biz, long id)
    {
        biz.RequireEditor();
        return biz.Store.ReadOverview().Instances.FirstOrDefault(item => item.Id == id);
    }

    /// <summary>
    /// Creates a Secondary (<paramref name="id"/> null; MatBu makes its token) or changes an instance; the Primary keeps its role and has no
    /// endpoint. Answers the id.
    /// </summary>
    /// <param name="limit">Null leaves the limit of the line as it is. A running job follows a change within seconds.</param>
    public static long Save(Biz biz, long? id, string? name, string? endpoint, bool enabled, LineLimitInput? limit = null)
    {
        biz.RequireEditor();
        var existing = id is null ? null : Get(biz, id.Value) ?? throw new BizException("Die Instanz gibt es nicht mehr.");
        var isPrimary = existing?.Role == InstanceRole.Primary;
        var trimmedName = (name ?? string.Empty).Trim();
        if (trimmedName.Length == 0) throw new BizException("Ein Name ist erforderlich.", "Input.Name");
        var trimmedEndpoint = (endpoint ?? string.Empty).Trim().TrimEnd('/');
        if (!isPrimary && !IsHttpAddress(trimmedEndpoint))
        {
            throw new BizException("Eine von der Secondary erreichbare HTTP- oder HTTPS-Adresse ist erforderlich.", "Input.Endpoint");
        }

        if (isPrimary) limit = null;
        if (limit is not null) limit = Checked(limit);

        var token = existing is null ? SecondaryComposeGenerator.GenerateToken() : null;
        var savedId = id ?? 0;
        biz.Store.Update(data =>
        {
            var instance = existing is null ? null : data.Instances.First(item => item.Id == existing.Id);
            if (instance is null)
            {
                instance = new MatBuInstance { Id = biz.Store.NextId(data.Instances.Select(item => item.Id)), Role = InstanceRole.Secondary, Status = InstanceStatus.Unknown };
                biz.Stamp(instance, created: true);
                data.Instances.Add(instance);
                biz.Store.SetInstanceToken(data, instance.Id, token!);
            }
            else
            {
                biz.Stamp(instance, created: false);
            }

            instance.Name = trimmedName;
            instance.Endpoint = instance.Role == InstanceRole.Primary ? string.Empty : trimmedEndpoint;
            instance.Enabled = instance.Role == InstanceRole.Primary || enabled;
            if (limit is not null)
            {
                (instance.LimitFromSiteMbit, instance.LimitToSiteMbit) = (limit.FromSiteMbit, limit.ToSiteMbit);
                (instance.LimitFrom, instance.LimitUntil, instance.LimitOnWeekends) = (limit.From!, limit.Until!, limit.OnWeekends);
            }
            savedId = instance.Id;
        });
        return savedId;
    }

    private static LineLimitInput Checked(LineLimitInput limit)
    {
        void CheckRate(int? value, string field)
        {
            if (value is < LineLimitRules.Least or > LineLimitRules.Most) throw new BizException("Bitte 1 bis 10000 Mbit/s eingeben.", field);
        }

        string CheckTime(string? value, string field)
        {
            var text = (value ?? "").Trim();
            return text.Length == 0 || LineLimitRules.TryReadTime(text, out _) ? text : throw new BizException("Bitte eine Uhrzeit wie 07:00 eingeben.", field);
        }

        CheckRate(limit.FromSiteMbit, "Input.LimitFromSiteMbit");
        CheckRate(limit.ToSiteMbit, "Input.LimitToSiteMbit");
        var (from, until) = (CheckTime(limit.From, "Input.LimitFrom"), CheckTime(limit.Until, "Input.LimitUntil"));
        if (from.Length == 0 != (until.Length == 0)) throw new BizException("Bitte beide Uhrzeiten eingeben oder beide leer lassen.", from.Length == 0 ? "Input.LimitFrom" : "Input.LimitUntil");
        if (from.Length > 0 && from == until) throw new BizException("Beginn und Ende sind gleich. Für den ganzen Tag beide leer lassen.", "Input.LimitUntil");
        return limit with { From = from, Until = until };
    }

    /// <summary>Deletes a Secondary that no object uses any more; the Primary stays.</summary>
    public static void Delete(Biz biz, long id)
    {
        biz.RequireEditor();
        if (id == PrimaryId) throw new BizException("Die lokale Primary kann nicht gelöscht werden.");
        var data = biz.Store.ReadOverview();
        if (data.Instances.All(item => item.Id != id)) return;
        var used = data.Objects.Count(item => item.InstanceId == id);
        if (used > 0) throw new BizException($"Die Instanz wird noch von {used} Object(s) verwendet und kann deshalb nicht gelöscht werden.");
        biz.Store.Update(current => current.Instances.RemoveAll(item => item.Id == id));
    }

    /// <summary>The compose of a Secondary with its token; it runs the channel of this Primary.</summary>
    public static SecondarySetup? Setup(Biz biz, long id)
    {
        biz.RequireEditor();
        var instance = Get(biz, id);
        if (instance is null || instance.Role != InstanceRole.Secondary) return null;
        var token = biz.Store.GetInstanceToken(id);
        if (string.IsNullOrWhiteSpace(token))
        {
            return new SecondarySetup(instance, string.Empty, "Für diese Secondary ist kein lesbares Token gespeichert. Erzeuge unten ein neues Token.");
        }

        try
        {
            var receivesProxmox = biz.Store.Query(data => data.ProxmoxAccesses.Any(access => data.Objects.Any(item => item.Id == access.ObjectId && item.InstanceId == id)));
            var servesMacs = biz.Store.Query(data => data.TimeMachineAccesses.Any(access => data.Objects.Any(item => item.Id == access.ObjectId && item.InstanceId == id)));
            return new SecondarySetup(instance, SecondaryComposeGenerator.Generate(instance.Endpoint, token, MatBuVersion.Channel, receivesProxmox, servesMacs ? instance.TimeMachinePort : null), null);
        }
        catch (ArgumentException exception)
        {
            return new SecondarySetup(instance, string.Empty, exception.Message);
        }
    }

    /// <summary>A new token for a Secondary; its old compose stops working at once.</summary>
    public static void RegenerateToken(Biz biz, long id)
    {
        biz.RequireEditor();
        var instance = Get(biz, id);
        if (instance is null || instance.Role != InstanceRole.Secondary) throw new BizException("Die Secondary gibt es nicht mehr.");
        var token = SecondaryComposeGenerator.GenerateToken();
        biz.Store.Update(data =>
        {
            var current = data.Instances.First(item => item.Id == id);
            biz.Store.SetInstanceToken(data, id, token);
            current.Status = InstanceStatus.Unknown;
            current.LastSeenDate = null;
            current.LastMessage = "Instance-Token wurde erneuert; Secondary muss mit dem neuen Compose neu gestartet werden.";
            biz.Stamp(current, created: false);
        });
    }

    public static string StatusLabel(InstanceStatus status) => status switch
    {
        InstanceStatus.Online => "Online",
        InstanceStatus.Offline => "Offline",
        _ => "Unbekannt",
    };

    private static bool IsHttpAddress(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));
}
