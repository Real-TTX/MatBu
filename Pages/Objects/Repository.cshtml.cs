using System.Text;
using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using MatBu.Services.ProxmoxReceiver;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Objects;

/// <summary>The repository of a target: how full it is, what it holds, looking after it by hand, and the accesses for Proxmox.</summary>
public class RepositoryModel : AppPageModel
{
    public sealed class AccessInput
    {
        public long? Id { get; set; }
        public string? Name { get; set; }
        public bool Enabled { get; set; } = true;
        public string? Retention { get; set; }
        public int KeepAtLeast { get; set; } = 3;
        public long CopyTargetId { get; set; }
        public string? CopyRetention { get; set; }
    }

    [BindProperty(SupportsGet = true)] public long Id { get; set; }
    /// <summary>The job or guest whose versions are listed.</summary>
    [BindProperty(SupportsGet = true)] public string? Group { get; set; }
    /// <summary>The access that is being changed; 0 = a new one.</summary>
    [BindProperty(SupportsGet = true)] public long? Edit { get; set; }
    [BindProperty] public AccessInput Access { get; set; } = new();

    /// <summary>What a person types in when MatBu does not have the key.</summary>
    [BindProperty] public string? RecoveryKey { get; set; }

    public RepositoryView View { get; private set; } = null!;
    /// <summary>The key as it is shown: until it is confirmed always, afterwards only when an administrator asks for it.</summary>
    public (string Text, string Id)? ShownKey { get; private set; }
    /// <summary>Right after an access was made: the only time its token is shown.</summary>
    public (long AccessId, string Secret)? NewSecret { get; private set; }

    public bool CanEdit => Biz.CanEdit;
    public bool IsAdmin => Biz.IsAdmin;
    public bool CanShowKey => Biz.IsAdmin && View.Key == RepositoryKeyState.Ready;
    public RepositoryGroup? Shown => View.Groups.FirstOrDefault(item => item.Key == Group);
    public bool IsBusy => View.Activity.Length > 0;
    public bool HasFailed => View.Record?.State == "Fehler" || View.HasNeverSucceeded;
    public IReadOnlyList<string> RetentionChoices => BackupTaskLogic.RetentionChoices;
    /// <summary>The address Proxmox reaches this MatBu at. That of a Secondary is not known here.</summary>
    public bool IsOnPrimary => View.Instance.Role == InstanceRole.Primary;
    public ProxmoxAddress AddressFor(ProxmoxAccess access) => IsOnPrimary
        ? ProxmoxAddress.Resolve(Biz.Service<GeneralSettingsStore>().Read().ProxmoxAddress, Biz.Service<MatPlatformSettings>().AppPublicUrl, Request.IsHttps, Request.Host, access.ReceiverPort)
        : new ProxmoxAddress("<Adresse von " + View.Instance.Name + ">", access.ReceiverPort, IsHttps: false);

    public ActionBarModel Actions => new(
    [
        CanEdit && !IsBusy && View.Record is not null ? new ActionItem("Jetzt prüfen", "shield") { FormAction = Url.Page("/Objects/Repository", "Check", new { id = Id }), Confirm = "Liest alle Blöcke am Ziel und vergleicht sie. Bei großen Repositorys dauert das Stunden; Backups laufen weiter. Jetzt prüfen?" } : null,
        CanEdit && !IsBusy && View.Record is not null ? new ActionItem("Speicher freigeben", "trash") { FormAction = Url.Page("/Objects/Repository", "Free", new { id = Id }), Confirm = "Gibt den Platz gelöschter Versionen sofort frei. Sie lassen sich danach nicht mehr zurückholen. Speicher freigeben?" } : null,
        CanEdit && !IsBusy && View.Record is { DamagedVersions: > 0 } ? new ActionItem("Unlesbare Versionen verwerfen", "x") { FormAction = Url.Page("/Objects/Repository", "Discard", new { id = Id }), Confirm = "Löscht Versionen, deren Inhaltsverzeichnis nicht lesbar ist. Sie lassen sich nicht wiederherstellen und halten das Freigeben von Speicher auf." } : null,
        CanEdit && !IsBusy ? new ActionItem("Repository übernehmen", "download") { FormAction = Url.Page("/Objects/Repository", "TakeOver", new { id = Id }), Confirm = "Dieses MatBu arbeitet ab jetzt mit dem Repository an diesem Ziel und liest seine Versionen ein. Ein anderes MatBu darf dann nicht mehr hineinschreiben. Übernehmen?" } : null,
        ActionItem.Back(Url.Page("/Objects/Index")!),
    ]) { UnderList = true };

    public IActionResult OnGet()
    {
        if (!Load()) return NotFound();
        if (Edit is > 0 && View.Accesses.FirstOrDefault(item => item.Access.Id == Edit)?.Access is { } access)
            Access = new AccessInput { Id = access.Id, Name = access.Name, Enabled = access.Enabled, Retention = access.Retention, KeepAtLeast = access.KeepAtLeast, CopyTargetId = access.CopyTargetId, CopyRetention = access.CopyRetention };
        if (TempData["ProxmoxSecret"] is string shown && shown.Split('|') is [var id, var secret] && long.TryParse(id, out var accessId) && View.Accesses.FirstOrDefault(item => item.Access.Id == accessId) is { } row)
        {
            NewSecret = (accessId, secret);
            // Without the certificate the command is not complete yet: the token stays for the next look.
            if (!row.IsReady) TempData.Keep("ProxmoxSecret");
        }
        return Page();
    }

    /// <summary>For the page while something is running.</summary>
    public IActionResult OnGetActivity() => Load() ? new JsonResult(new { activity = View.Activity, copying = View.Copying }) : NotFound();

    public IActionResult OnPostCheck() => Do(() => RepositoryLogic.CheckNow(Biz, Id), "Die Prüfung läuft im Hintergrund.");
    public IActionResult OnPostFree() => Do(() => RepositoryLogic.FreeNow(Biz, Id), "Der Speicher wird im Hintergrund freigegeben.");
    public IActionResult OnPostDiscard() => Do(() => RepositoryLogic.DiscardUnreadable(Biz, Id), "Die unlesbaren Versionen werden im Hintergrund verworfen.");
    public IActionResult OnPostTakeOver() => Do(() => RepositoryLogic.TakeOver(Biz, Id), "Das Repository wird übernommen und eingelesen.");

    public IActionResult OnPostShowKey()
    {
        ModelState.Clear();
        return Load(withKey: true) ? Page() : NotFound();
    }

    public IActionResult OnPostKeyFile()
    {
        ModelState.Clear();
        if (!Load(withKey: true)) return NotFound();
        if (ShownKey is not { } key) return Done(false, "");
        var text = $"# Wiederherstellungsschlüssel für das Ziel „{View.Object.Name}“ in MatBu\r\n# Getrennt vom Ziel aufbewahren: Ohne ihn kann niemand die Sicherungen lesen.\r\n# Kennung: {key.Id}\r\n{key.Text}\r\n";
        return File(Encoding.UTF8.GetBytes(text), "text/plain; charset=utf-8", $"MatBu-Schluessel-{key.Id[..8]}.txt");
    }

    public IActionResult OnPostConfirmKey(string? keyId, bool isKept) => Do(() => RepositoryLogic.ConfirmKey(Biz, Id, keyId, isKept), "Ab jetzt sichert MatBu verschlüsselt an dieses Ziel.");

    public async Task<IActionResult> OnPostEnterKey(CancellationToken cancellationToken)
    {
        // The form of an access is another one.
        ModelState.Clear();
        if (await TryRunAsync(() => RepositoryLogic.EnterKeyAsync(Biz, Id, RecoveryKey, cancellationToken)))
            return Done(true, "Der Schlüssel passt. Gehörte das Repository bisher zu einem anderen MatBu, jetzt „Repository übernehmen“ wählen.");
        return Load() ? Page() : NotFound();
    }

    public async Task<IActionResult> OnPostForget(CancellationToken cancellationToken)
    {
        ModelState.Clear();
        return Done(await TryRunAsync(() => RepositoryLogic.ForgetAsync(Biz, Id, cancellationToken)), RepositoryLogic.KeyHint(Biz, Id) ?? "Der nächste Lauf legt an diesem Ziel ein neues Repository an.");
    }

    public async Task<IActionResult> OnPostDeleteVersion(string version, CancellationToken cancellationToken)
    {
        ModelState.Clear();
        return Done(await TryRunAsync(() => RepositoryLogic.DeleteVersionAsync(Biz, Id, version, cancellationToken)), "Version gelöscht. Ihr Platz wird beim Aufräumen frei.");
    }

    public IActionResult OnPostRelease(long taskId) => Do(() => BackupTaskLogic.ReleaseRetention(Biz, taskId), "Alte Versionen dieses Jobs werden wieder gelöscht.");

    public async Task<IActionResult> OnPostSaveAccess(CancellationToken cancellationToken)
    {
        (long Id, string? Secret) saved = default;
        var input = new ProxmoxAccessInput(Access.Name, Access.Enabled, Access.Retention, Access.KeepAtLeast, Access.CopyTargetId, Access.CopyRetention);
        if (!TryRun(() => saved = RepositoryLogic.SaveAccess(Biz, Id, Access.Id, input)))
        {
            Edit = Access.Id ?? 0;
            return Load() ? Page() : NotFound();
        }
        if (saved.Secret is not null) await ShowSecretAsync(saved.Id, saved.Secret, cancellationToken);
        else TempData["Message"] = "Zugang gespeichert.";
        return RedirectToPage(null, null, new { id = Id }, "proxmox");
    }

    public async Task<IActionResult> OnPostRenewAccess(long accessId, CancellationToken cancellationToken)
    {
        ModelState.Clear();
        var secret = "";
        if (!TryRun(() => secret = RepositoryLogic.RenewSecret(Biz, Id, accessId))) return Done(false, "");
        await ShowSecretAsync(accessId, secret, cancellationToken);
        return RedirectToPage(null, null, new { id = Id }, "proxmox");
    }

    public IActionResult OnPostDeleteAccess(long accessId) => Do(() => RepositoryLogic.DeleteAccess(Biz, Id, accessId), "Zugang gelöscht. Seine Versionen bleiben erhalten.");

    private async Task ShowSecretAsync(long accessId, string secret, CancellationToken cancellationToken)
    {
        TempData["ProxmoxSecret"] = $"{accessId}|{secret}";
        await RepositoryLogic.WaitForReceiverAsync(Biz, accessId, cancellationToken);
    }

    private IActionResult Do(Action operation, string message)
    {
        // Only the values in the address count here; those of the form for an access belong to another button.
        ModelState.Clear();
        return Done(TryRun(operation), message);
    }

    private IActionResult Done(bool succeeded, string message)
    {
        if (succeeded) TempData["Message"] = message;
        else TempData["Error"] = string.Join(" ", ModelState.Values.SelectMany(item => item.Errors).Select(item => item.ErrorMessage));
        return RedirectToPage(new { id = Id, group = Group });
    }

    private bool Load(bool withKey = false)
    {
        if (RepositoryLogic.Get(Biz, Id) is not { } view) return false;
        View = view;
        if (view.Key == RepositoryKeyState.Unconfirmed || withKey) TryRun(() => ShownKey = RepositoryLogic.ReadKey(Biz, Id));
        if (ShownKey is not null) Response.Headers.CacheControl = "no-store";
        return true;
    }
}
