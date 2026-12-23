using System.Net.Http.Json;
using System.Text.Json;
using MailKit.Net.Smtp;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.DataProtection;
using MimeKit;

namespace MatBu.Services;

public class NotificationSettings
{
    public bool WebhookEnabled { get; set; }
    public string WebhookUrl { get; set; } = "";
    public bool EmailEnabled { get; set; }
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public bool SmtpUseSsl { get; set; } = true;
    public string SmtpUsername { get; set; } = "";
    public string SmtpPassword { get; set; } = "";
    public string MailFrom { get; set; } = "";
    public string MailRecipients { get; set; } = "";
    public bool NotifyOnSuccess { get; set; }
    public bool NotifyOnFailure { get; set; } = true;
    public DateTimeOffset ActivationDate { get; set; } = DateTimeOffset.UtcNow;
}

internal sealed class StoredNotificationSettings : NotificationSettings
{
    public string ProtectedSmtpPassword { get; set; } = "";
}

public sealed class NotificationSettingsStore
{
    private readonly string _path;
    private readonly IDataProtector _protector;
    private readonly object _gate = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>The file is there but nobody can read it: nothing is sent until somebody saves the settings again.</summary>
    public bool IsUnreadable { get; private set; }

    /// <summary>There is a password, but the key it was encrypted with is lost.</summary>
    public bool HasUnreadablePassword { get; private set; }

    public NotificationSettingsStore(IHostEnvironment environment, IDataProtectionProvider protectionProvider)
    {
        var directory = Environment.GetEnvironmentVariable("MATBU_DATA_PATH") ?? Path.Combine(environment.ContentRootPath, "data");
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "notifications.json");
        _protector = protectionProvider.CreateProtector("MatBu.NotificationSettings.v1");
    }

    public NotificationSettings Read()
    {
        lock (_gate)
        {
            var stored = Load();
            var password = Unprotect(stored.ProtectedSmtpPassword);
            HasUnreadablePassword = password.Length == 0 && !string.IsNullOrWhiteSpace(stored.ProtectedSmtpPassword);
            return Copy(stored, password);
        }
    }

    private StoredNotificationSettings Load()
    {
        IsUnreadable = false;
        if (!File.Exists(_path)) return new StoredNotificationSettings();
        try
        {
            if (JsonSerializer.Deserialize<StoredNotificationSettings>(File.ReadAllText(_path), JsonOptions) is { } stored) return stored;
        }
        catch (JsonException) { }
        IsUnreadable = true;
        return new StoredNotificationSettings();
    }

    /// <summary>
    /// Saves <paramref name="input"/>. An empty <see cref="NotificationSettings.SmtpPassword"/> keeps the stored password (the settings page never shows it),
    /// unless <paramref name="clearPassword"/> is set.
    /// </summary>
    public NotificationSettings Save(NotificationSettings input, bool clearPassword = false)
    {
        lock (_gate)
        {
            var existing = Load();
            var password = !string.IsNullOrEmpty(input.SmtpPassword) ? input.SmtpPassword
                : clearPassword ? ""
                : Unprotect(existing.ProtectedSmtpPassword);
            var stored = new StoredNotificationSettings
            {
                WebhookEnabled = input.WebhookEnabled,
                WebhookUrl = Normalize(input.WebhookUrl),
                EmailEnabled = input.EmailEnabled,
                SmtpHost = Normalize(input.SmtpHost),
                SmtpPort = input.SmtpPort,
                SmtpUseSsl = input.SmtpUseSsl,
                SmtpUsername = Normalize(input.SmtpUsername),
                ProtectedSmtpPassword = string.IsNullOrEmpty(password) ? "" : _protector.Protect(password),
                MailFrom = Normalize(input.MailFrom),
                MailRecipients = Normalize(input.MailRecipients),
                NotifyOnSuccess = input.NotifyOnSuccess,
                NotifyOnFailure = input.NotifyOnFailure,
                ActivationDate = DateTimeOffset.UtcNow
            };
            DurableFile.Write(_path, JsonSerializer.Serialize(stored, JsonOptions));
            IsUnreadable = HasUnreadablePassword = false;
            return Copy(stored, password);
        }
    }

    private string Unprotect(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        try { return _protector.Unprotect(value); }
        catch { return ""; }
    }

    private static string Normalize(string? value) => value?.Trim() ?? "";

    private static NotificationSettings Copy(NotificationSettings source, string password) => new()
    {
        WebhookEnabled = source.WebhookEnabled,
        WebhookUrl = source.WebhookUrl,
        EmailEnabled = source.EmailEnabled,
        SmtpHost = source.SmtpHost,
        SmtpPort = source.SmtpPort,
        SmtpUseSsl = source.SmtpUseSsl,
        SmtpUsername = source.SmtpUsername,
        SmtpPassword = password,
        MailFrom = source.MailFrom,
        MailRecipients = source.MailRecipients,
        NotifyOnSuccess = source.NotifyOnSuccess,
        NotifyOnFailure = source.NotifyOnFailure,
        ActivationDate = source.ActivationDate
    };
}

/// <summary>The rules of the notification settings (the settings page and the platform API).</summary>
public static class NotificationSettingsRules
{
    /// <summary>The first problem of <paramref name="settings"/>, or null.</summary>
    public static string? Validate(NotificationSettings settings)
    {
        if (!settings.WebhookEnabled && !settings.EmailEnabled) return null;
        if (!settings.NotifyOnSuccess && !settings.NotifyOnFailure) return "Aktiviere mindestens ein Ereignis: Erfolg oder Fehler.";
        if (settings.WebhookEnabled && !IsWebhookUrl(settings.WebhookUrl))
            return "Die Webhook-URL muss eine absolute HTTP- oder HTTPS-Adresse sein.";
        if (settings.EmailEnabled && (string.IsNullOrWhiteSpace(settings.SmtpHost) || settings.SmtpPort is < 1 or > 65535 || string.IsNullOrWhiteSpace(settings.MailFrom) || string.IsNullOrWhiteSpace(settings.MailRecipients)))
            return "Für E-Mail sind SMTP-Host, Port, Absender und Empfänger erforderlich.";
        return null;
    }

    public static bool IsWebhookUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}

public sealed record NotificationSendResult(bool Success, string Message);

/// <summary>Sends the notifications: webhooks, and e-mail through the server <see cref="MailServer"/> chooses (MatSMTP when Mattiverse provides it, else MatBu's own).</summary>
public sealed class NotificationService(IHttpClientFactory httpClientFactory, MailServer mailServer)
{
    public async Task<NotificationSendResult> SendWebhookTestAsync(NotificationSettings settings, CancellationToken cancellationToken) =>
        await SendWebhookAsync(settings, new
        {
            source = "MatBu",
            eventType = "Test",
            status = "Healthy",
            message = "MatBu Webhook-Test erfolgreich ausgelöst.",
            timestamp = DateTimeOffset.UtcNow
        }, cancellationToken);

    public Task<NotificationSendResult> SendEmailTestAsync(NotificationSettings settings, CancellationToken cancellationToken) =>
        SendEmailAsync(settings, "MatBu · Testbenachrichtigung", "Die E-Mail-Benachrichtigung von MatBu funktioniert.", cancellationToken);

    public Task<NotificationSendResult> SendJobWebhookAsync(NotificationSettings settings, TransferJob job, CancellationToken cancellationToken) =>
        SendWebhookAsync(settings, BuildPayload(job), cancellationToken);

    public Task<NotificationSendResult> SendJobEmailAsync(NotificationSettings settings, TransferJob job, CancellationToken cancellationToken)
    {
        var (result, state, about) = job.State switch
        {
            TransferJobLogic.Completed => ("Erfolgreich", job.State, "Fehler"),
            TransferJobLogic.Waiting => ("Standort nicht erreichbar", "Wartet", "Hinweis"),
            _ => ("Fehlgeschlagen", job.State, "Fehler")
        };
        var subject = $"MatBu · {result} · {job.TaskName}";
        var body = $"Job #{job.Id}: {job.TaskName}\nStatus: {state}\nRoute: {job.SourceInstanceName} / {job.SourceObjectName} → {job.TargetInstanceName} / {job.TargetObjectName}\n{RunFormat.Pipeline(job)}\n{(job.WarningCount > 0 ? $"{RunFormat.Warnings(job)}, siehe Ablaufprotokoll\n" : "")}Ziel: {job.ResolvedDestination}\n{about}: {job.Error}\nZeitpunkt: {job.UpdateDate:O}";
        return SendEmailAsync(settings, subject, body, cancellationToken);
    }

    private async Task<NotificationSendResult> SendWebhookAsync(NotificationSettings settings, object payload, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(settings.WebhookUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return new(false, "Webhook-URL muss eine absolute HTTP- oder HTTPS-Adresse sein.");
        try
        {
            using var response = await httpClientFactory.CreateClient("Notifications").PostAsJsonAsync(uri, payload, cancellationToken);
            if (response.IsSuccessStatusCode) return new(true, $"Webhook antwortete mit HTTP {(int)response.StatusCode}.");
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            return new(false, $"Webhook antwortete mit HTTP {(int)response.StatusCode}: {Limit(detail)}");
        }
        catch (Exception exception) { return new(false, $"Webhook fehlgeschlagen: {exception.Message}"); }
    }

    private async Task<NotificationSendResult> SendEmailAsync(NotificationSettings settings, string subject, string body, CancellationToken cancellationToken)
    {
        var recipients = (settings.MailRecipients ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var server = mailServer.Compose(settings);
        if (string.IsNullOrWhiteSpace(server.Host) || server.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(server.From) || recipients.Length == 0)
            return new(false, "SMTP-Host, Port, Absender und mindestens ein Empfänger sind erforderlich.");
        try
        {
            using var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = body } };
            message.From.Add(MailboxAddress.Parse(server.From));
            foreach (var recipient in recipients) message.To.Add(MailboxAddress.Parse(recipient));
            using var client = new SmtpClient();
            await client.ConnectAsync(server.Host, server.Port, server.SocketOptions, cancellationToken);
            if (server.Username is not null) await client.AuthenticateAsync(server.Username, server.Password ?? "", cancellationToken);
            await client.SendAsync(message, cancellationToken);
            await client.DisconnectAsync(true, cancellationToken);
            return new(true, $"Test-E-Mail an {recipients.Length} Empfänger gesendet{(server.ThroughMatSmtp ? " (über MatSMTP)" : "")}.");
        }
        catch (Exception exception) { return new(false, $"E-Mail fehlgeschlagen: {exception.Message}"); }
    }

    private static object BuildPayload(TransferJob job) => new
    {
        source = "MatBu",
        eventType = job.State switch { TransferJobLogic.Completed => "JobSucceeded", TransferJobLogic.Waiting => "JobWaiting", _ => "JobFailed" },
        job = new { job.Id, job.TaskId, job.TaskName, job.State, job.Attempt, job.BytesTransferred, job.TotalBytes, job.SourceBytes, job.StoredBytes, job.WarningCount, job.Error },
        route = new { sourceInstance = job.SourceInstanceName, sourceObject = job.SourceObjectName, targetInstance = job.TargetInstanceName, targetObject = job.TargetObjectName, destination = job.ResolvedDestination },
        timestamp = job.UpdateDate
    };

    private static string Limit(string value) => value.Length <= 300 ? value : value[..300];
}
