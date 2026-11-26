using MatBu.Controls;
using MatBu.Logic;
using MatBu.Services;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Settings;

public sealed class NotificationsModel : AppPageModel
{
    [BindProperty] public NotificationSettings Input { get; set; } = new();
    public bool HasStoredPassword { get; private set; }
    public IReadOnlyList<NotificationDeliveryRow> Deliveries { get; private set; } = [];

    /// <summary>True when the mail goes through MatSMTP: the server fields are shown disabled and nothing is saved for them.</summary>
    public bool SmtpFixed { get; private set; }

    /// <summary>The sentence that says where the mail goes when <see cref="SmtpFixed"/>.</summary>
    public string? SmtpFixedText { get; private set; }

    public ActionBarModel Actions => new([ActionItem.Save(), ActionItem.Back(Url.Page("/Index")!)]);

    public void OnGet() => LoadSettings();

    public void OnPostSave()
    {
        var saved = TryRun(() => SettingsLogic.SaveNotifications(Biz, Input));
        Show(saved ? "Benachrichtigungseinstellungen gespeichert. Neue Ereignisse werden ab jetzt berücksichtigt." : null, !saved, reload: saved);
    }

    public async Task OnPostTestWebhookAsync(CancellationToken cancellationToken)
    {
        NotificationSendResult? result = null;
        var ran = await TryRunAsync(async () => result = await SettingsLogic.TestWebhookAsync(Biz, Input, cancellationToken));
        Show(result?.Message, !ran || result?.Success != true, reload: ran);
    }

    public async Task OnPostTestEmailAsync(CancellationToken cancellationToken)
    {
        NotificationSendResult? result = null;
        var ran = await TryRunAsync(async () => result = await SettingsLogic.TestEmailAsync(Biz, Input, cancellationToken));
        Show(result?.Message, !ran || result?.Success != true, reload: ran);
    }

    private void LoadSettings()
    {
        var view = SettingsLogic.Notifications(Biz);
        Input = view.Input;
        HasStoredPassword = view.HasStoredPassword;
        SmtpFixed = view.SmtpFixed;
        SmtpFixedText = view.SmtpFixedText;
        Deliveries = SettingsLogic.Deliveries(Biz);
    }

    /// <summary>
    /// Shows the result (the layout shows it: a toast for success, an alert for an error); after a save the stored values (the password never
    /// comes back), after an error the form as it was sent.
    /// </summary>
    private void Show(string? message, bool error, bool reload)
    {
        var sent = Input;
        LoadSettings();
        if (!reload && !SmtpFixed)
        {
            Input = sent;
            Input.SmtpPassword = "";
        }

        if (reload)
        {
            ModelState.Clear();
        }

        if (!string.IsNullOrEmpty(message))
        {
            TempData[error ? "Error" : "Message"] = message;
        }
    }
}
