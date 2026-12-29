using MatBu.Platform;
using MatBu.Services;
using MatPlatform;

namespace MatBu.Logic;

/// <summary>A time zone of the system for the schedule.</summary>
public sealed record TimeZoneChoice(string Id, string Label);

/// <summary>The time zone in force and the local time in it.</summary>
public sealed record TimeZoneState(string ZoneId, string LocalTime);

/// <summary>The notification settings as the page shows them: the password is never sent back, only whether one is stored.</summary>
public sealed record NotificationSettingsView(NotificationSettings Input, bool HasStoredPassword, bool SmtpFixed, string? SmtpFixedText);

public sealed record NotificationDeliveryRow(long Id, long JobId, string JobName, string Event, string Channel, string State, int Attempt, string Error, DateTimeOffset UpdateDate);

/// <summary>
/// The settings of MatBu (Einstellungen): time zone, transfer and storage, notifications and the monitoring token. All of it is for
/// administrators only. The values live in the data volume (the *SettingsStore services), so the web and the worker process read the same.
/// </summary>
public static class SettingsLogic
{
    /// <summary>The areas of the settings that are kept in a file, as the tabs call them.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> StoredAreas =
        [("general", "Allgemein"), ("transfer", "Transfer & Speicher"), ("notifications", "Benachrichtigungen"), ("connections", "Verbindungen")];

    /// <summary>What to do when the settings of an area were lost (a power failure can leave an empty file, or a password without its key), or null.</summary>
    public static string? LostHint(Biz biz, string area)
    {
        biz.RequireAdmin();
        const string defaults = "Die Einstellungen waren nicht lesbar, es gelten die Standardwerte. Bitte prüfen und speichern.";
        switch (area)
        {
            case "general":
                var general = biz.Service<GeneralSettingsStore>();
                general.Read();
                return general.IsUnreadable ? defaults : null;
            case "transfer":
                var transfer = biz.Service<TransferSettingsStore>();
                transfer.Read();
                return transfer.IsUnreadable ? defaults : null;
            case "notifications":
                var notifications = biz.Service<NotificationSettingsStore>();
                notifications.Read();
                return notifications.IsUnreadable ? "Die Einstellungen waren nicht lesbar. Bitte neu eingeben und speichern."
                    : notifications.HasUnreadablePassword ? "Das SMTP-Passwort ist nicht mehr lesbar. Bitte neu eingeben." : null;
            case "connections":
                return MatBuPlatform.HasLostConnections(biz.Service<MatPlatformOptions>().DataDirectory!) ? "Die Verbindungen waren nicht lesbar. Bitte neu einrichten." : null;
            default:
                return null;
        }
    }

    // ---- Allgemein ----------------------------------------------------------------------------------------------------------------

    public static GeneralSettings General(Biz biz)
    {
        biz.RequireAdmin();
        return biz.Service<GeneralSettingsStore>().Read();
    }

    public static IReadOnlyList<TimeZoneChoice> TimeZones(Biz biz)
    {
        biz.RequireAdmin();
        // IANA ids on every system (Europe/Berlin, as stored and as a Linux container knows them); Windows names its zones differently, and a
        // list of those would match no stored zone and save the first one of the list.
        return TimeZoneInfo.GetSystemTimeZones()
            .Select(zone => (Zone: zone, Id: zone.HasIanaId ? zone.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var iana) ? iana : zone.Id))
            .DistinctBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item.Zone.BaseUtcOffset)
            .ThenBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(item => new TimeZoneChoice(item.Id, $"{item.Id} (UTC{(item.Zone.BaseUtcOffset < TimeSpan.Zero ? "-" : "+")}{item.Zone.BaseUtcOffset:hh\\:mm})"))
            .ToList();
    }

    public static TimeZoneState TimeZoneInForce(Biz biz)
    {
        biz.RequireAdmin();
        var zone = biz.Service<GeneralSettingsStore>().ResolveTimeZone();
        return new TimeZoneState(zone.Id, TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).ToString("dd.MM.yyyy HH:mm"));
    }

    public static GeneralSettings SaveGeneral(Biz biz, GeneralSettings input)
    {
        biz.RequireAdmin();
        if (!GeneralSettingsStore.IsKnownTimeZone(input.TimeZoneId))
        {
            throw new BizException("Die gewählte Zeitzone ist auf diesem System nicht bekannt.", "Input.TimeZoneId");
        }

        if (!string.IsNullOrWhiteSpace(input.ProxmoxAddress) && Services.ProxmoxReceiver.ProxmoxAddress.Parse(input.ProxmoxAddress) is null)
        {
            throw new BizException("Bitte https://name, https://name:port oder für den direkten Weg name:port eintragen, ohne Pfad dahinter.", "Input.ProxmoxAddress");
        }

        return Persist(() => biz.Service<GeneralSettingsStore>().Save(input));
    }

    // ---- Transfer & Speicher ------------------------------------------------------------------------------------------------------

    public static TransferSettings Transfer(Biz biz)
    {
        biz.RequireAdmin();
        return biz.Service<TransferSettingsStore>().Read();
    }

    public static TransferSettings SaveTransfer(Biz biz, TransferSettings input)
    {
        biz.RequireAdmin();
        if (input.BacklogLowMiB < 8) throw new BizException("Der niedrige Backlog-Schwellwert muss mindestens 8 MiB betragen.", "Input.BacklogLowMiB");
        if (input.BacklogHighMiB <= input.BacklogLowMiB) throw new BizException("Der hohe Backlog-Schwellwert muss größer als der niedrige sein.", "Input.BacklogHighMiB");
        if (input.MinFreeSpaceGiB < 0) throw new BizException("Die Mindest-Freispeicher-Reserve darf nicht negativ sein.", "Input.MinFreeSpaceGiB");
        if (input.CacheRetentionHours is < 1 or > 8760) throw new BizException("Die Cache-Aufbewahrung muss zwischen 1 und 8760 Stunden liegen.", "Input.CacheRetentionHours");
        if (input.HistoryRetentionDays is < 7 or > 3650) throw new BizException("Die Aufbewahrung der Protokolle muss zwischen 7 und 3650 Tagen liegen.", "Input.HistoryRetentionDays");
        if (input.SecondaryIdleTimeoutSeconds is < 5 or > 3600) throw new BizException("Der Idle-Timeout muss zwischen 5 und 3600 Sekunden liegen.", "Input.SecondaryIdleTimeoutSeconds");
        if (input.SecondaryHeartbeatSeconds is < 2 or > 60) throw new BizException("Das Heartbeat-Intervall muss zwischen 2 und 60 Sekunden liegen.", "Input.SecondaryHeartbeatSeconds");
        if (input.SecondaryBuildStallSeconds is < 120 or > 21600) throw new BizException("Das Build-Stall-Fenster muss zwischen 120 und 21600 Sekunden liegen.", "Input.SecondaryBuildStallSeconds");
        return Persist(() => biz.Service<TransferSettingsStore>().Save(input));
    }

    public static TransferSettings ResetTransfer(Biz biz)
    {
        biz.RequireAdmin();
        return Persist(() => biz.Service<TransferSettingsStore>().Save(TransferSettings.FromEnvironmentDefaults()));
    }

    // ---- Benachrichtigungen -------------------------------------------------------------------------------------------------------

    public static NotificationSettingsView Notifications(Biz biz)
    {
        biz.RequireAdmin();
        var mailServer = biz.Service<MailServer>();
        // With MatSMTP the page shows its values (never its password); MatBu's own stay stored for when the variables are gone.
        var input = mailServer.InForce(biz.Service<NotificationSettingsStore>().Read());
        var hasPassword = !string.IsNullOrEmpty(input.SmtpPassword);
        input.SmtpPassword = "";
        return new NotificationSettingsView(input, hasPassword, mailServer.IsFixed, mailServer.Describe("de"));
    }

    public static void SaveNotifications(Biz biz, NotificationSettings input)
    {
        biz.RequireAdmin();
        var settings = WithFixedValues(biz, input);
        var error = biz.Service<MailServer>().Validate(settings);
        if (error is not null) throw new BizException(error);
        biz.Service<NotificationSettingsStore>().Save(settings);
    }

    /// <summary>Saves the form and sends a test to the webhook; answers the result for the person.</summary>
    public static async Task<NotificationSendResult> TestWebhookAsync(Biz biz, NotificationSettings input, CancellationToken cancellationToken)
    {
        biz.RequireAdmin();
        if (string.IsNullOrWhiteSpace(input.WebhookUrl)) throw new BizException("Für den Webhook-Test ist eine URL erforderlich.", "Input.WebhookUrl");
        var settings = biz.Service<NotificationSettingsStore>().Save(WithFixedValues(biz, input));
        return await biz.Service<NotificationService>().SendWebhookTestAsync(settings, cancellationToken);
    }

    /// <summary>Saves the form and sends a test e-mail; answers the result for the person.</summary>
    public static async Task<NotificationSendResult> TestEmailAsync(Biz biz, NotificationSettings input, CancellationToken cancellationToken)
    {
        biz.RequireAdmin();
        var settings = biz.Service<NotificationSettingsStore>().Save(WithFixedValues(biz, input));
        return await biz.Service<NotificationService>().SendEmailTestAsync(settings, cancellationToken);
    }

    /// <summary>The last 20 deliveries of notifications, newest first.</summary>
    public static IReadOnlyList<NotificationDeliveryRow> Deliveries(Biz biz)
    {
        biz.RequireAdmin();
        var data = biz.Store.Read();
        var jobs = data.TransferJobs.ToDictionary(job => job.Id);
        return data.NotificationDeliveries.OrderByDescending(item => item.UpdateDate).Take(20)
            .Select(item => new NotificationDeliveryRow(
                item.Id,
                item.TransferJobId,
                jobs.GetValueOrDefault(item.TransferJobId)?.TaskName ?? $"Job #{item.TransferJobId}",
                item.Event,
                item.Channel,
                item.State,
                item.Attempt,
                item.Error,
                item.UpdateDate))
            .ToList();
    }

    // ---- Monitoring API -----------------------------------------------------------------------------------------------------------

    public static string MonitoringToken(Biz biz)
    {
        biz.RequireAdmin();
        return biz.Store.GetMonitoringToken();
    }

    /// <summary>A new monitoring token; the old one stops working at once.</summary>
    public static string RegenerateMonitoringToken(Biz biz)
    {
        biz.RequireAdmin();
        return biz.Store.RegenerateMonitoringToken();
    }

    /// <summary>The SMTP fields MatSMTP fixes keep their stored values, whatever the form sent.</summary>
    private static NotificationSettings WithFixedValues(Biz biz, NotificationSettings input) =>
        biz.Service<MailServer>().KeepFixed(input, biz.Service<NotificationSettingsStore>().Read());

    private static T Persist<T>(Func<T> save)
    {
        try
        {
            return save();
        }
        catch (IOException exception)
        {
            throw new BizException($"Einstellungen konnten nicht gespeichert werden: {exception.Message}");
        }
    }
}
