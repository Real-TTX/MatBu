using MatBu.Controls;
using MatBu.Logic;
using MatBu.Services;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Settings;

public sealed class TransferModel : AppPageModel
{
    [BindProperty] public TransferSettings Input { get; set; } = new();
    public string? Message { get; private set; }

    public ActionBarModel Actions => new(
    [
        ActionItem.Save(),
        new ActionItem("Standardwerte", "refresh") { FormAction = Url.Page("/Settings/Transfer", "Reset"), Confirm = "Alle Transfer-Einstellungen auf die Standardwerte zurücksetzen?", NoValidate = true },
        ActionItem.Back(Url.Page("/Index")!),
    ]);

    public void OnGet() => Input = SettingsLogic.Transfer(Biz);

    public void OnPostSave()
    {
        if (TryRun(() => Input = SettingsLogic.SaveTransfer(Biz, Input)))
        {
            Message = "Transfer-Einstellungen gespeichert. Neue Transfers und Prüfungen verwenden ab sofort diese Werte.";
        }
    }

    public void OnPostReset()
    {
        ModelState.Clear();
        if (TryRun(() => Input = SettingsLogic.ResetTransfer(Biz)))
        {
            Message = "Auf Standardwerte zurückgesetzt.";
        }
    }
}
