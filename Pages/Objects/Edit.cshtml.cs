using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Objects;

public class EditModel : AppPageModel
{
    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    [BindProperty] public BackupObject Input { get; set; } = new() { Direction = ObjectDirection.Both };
    [BindProperty] public string? SmbUsername { get; set; }
    [BindProperty] public string? SmbPassword { get; set; }

    public IReadOnlyList<MatBuInstance> Instances { get; private set; } = [];
    public bool HasStoredSmbCredential { get; private set; }
    /// <summary>Whether the target is encrypted can be chosen only as long as nothing lies there.</summary>
    public bool CanChangeEncryption { get; private set; } = true;
    private bool IsLastWithKey { get; set; }
    /// <summary>What has to be done with the key of this target before something is written there.</summary>
    public string? KeyHint => Id is null ? null : RepositoryLogic.KeyHint(Biz, Id.Value);
    public string? SmbPathSummary => BackupObjectLogic.SmbSummary(Input.Kind, Input.Location);

    public ActionBarModel Actions => new(
    [
        ActionItem.Save(),
        new ActionItem("Speichern & testen", "refresh") { FormAction = Url.Page("/Objects/Edit", "Test", new { id = Id }) },
        Id is not null && RepositoryLogic.CanHoldRepository(Input) ? new ActionItem("Repository", "archive") { Url = Url.Page("/Objects/Repository", new { id = Id }) } : null,
        Id is not null && TimeMachineLogic.CanServe(Input) && (!Input.IsEncrypted || TimeMachineLogic.Get(Biz, Id.Value) is { Accesses.Count: > 0 }) ? new ActionItem("Time Machine", "monitor") { Url = Url.Page("/Objects/TimeMachine", new { id = Id }) } : null,
        ActionItem.Back(Url.Page("/Objects/Index")!),
        Id is null ? null : ActionItem.Delete(Url.Page("/Objects/Edit", "Delete", new { id = Id })!, IsLastWithKey ? "Object wirklich löschen? Der Schlüssel seiner Sicherungen wird hier mit gelöscht." : "Object wirklich löschen?"),
    ]);

    public IActionResult OnGet()
    {
        Biz.RequireEditor();
        Instances = BackupObjectLogic.Instances(Biz);
        if (Id is null) return Page();
        var detail = BackupObjectLogic.Get(Biz, Id.Value);
        if (detail is null) return NotFound();
        Input = detail.Object;
        SmbUsername = detail.CredentialUserName;
        HasStoredSmbCredential = detail.HasStoredCredential;
        CanChangeEncryption = detail.CanChangeEncryption;
        IsLastWithKey = detail.IsLastWithKey;
        return Page();
    }

    public async Task<IActionResult> OnPost(CancellationToken cancellationToken)
    {
        if (!await SaveAsync(cancellationToken)) return Page();
        TempData["Message"] = "Object gespeichert.";
        if (_problem is not null) return ShowProblem();
        return KeyHint is null ? RedirectToPage("/Objects/Index") : RedirectToPage("/Objects/Repository", new { id = Id });
    }

    public async Task<IActionResult> OnPostTest(CancellationToken cancellationToken)
    {
        if (!await SaveAsync(cancellationToken)) return Page();
        if (_problem is not null) return ShowProblem();
        var result = await BackupObjectLogic.TestAsync(Biz, Id!.Value, cancellationToken);
        // A passed test is a toast that goes by itself, a failed one an alert that stays (the layout shows both, _Flash).
        if (result is not null) TempData[result.Success ? "Message" : "Error"] = $"{result.Message} ({result.DurationMs} ms)";
        return RedirectToPage("/Objects/Edit", new { id = Id });
    }

    public IActionResult OnPostDelete()
    {
        if (Id is null) return RedirectToPage("/Objects/Index");
        if (!TryRun(() => BackupObjectLogic.Delete(Biz, Id.Value)))
        {
            PreparePostedPage();
            return Page();
        }

        TempData["Message"] = "Object gelöscht.";
        return RedirectToPage("/Objects/Index");
    }

    /// <summary>The object is saved, but what lies at the target does not go with it.</summary>
    private string? _problem;

    private IActionResult ShowProblem()
    {
        TempData["Error"] = _problem;
        return RedirectToPage("/Objects/Edit", new { id = Id });
    }

    private async Task<bool> SaveAsync(CancellationToken cancellationToken)
    {
        // The model binder knows nothing of these: the business layer checks the object as a whole.
        ModelState.Clear();
        // A box that cannot be changed is not sent.
        bool? isEncrypted = Id is not null && BackupObjectLogic.Get(Biz, Id.Value)?.CanChangeEncryption == false ? null : Input.IsEncrypted;
        var input = new BackupObjectInput(Input.Name, Input.Kind, Input.Direction, Input.Location, Input.Detail, Input.InstanceId, SmbUsername, SmbPassword, isEncrypted);
        if (await TryRunAsync(async () => (Id, _problem) = await BackupObjectLogic.SaveAsync(Biz, Id, input, cancellationToken))) return true;

        PreparePostedPage();
        return false;
    }

    private void PreparePostedPage()
    {
        Instances = BackupObjectLogic.Instances(Biz);
        var detail = Id is null ? null : BackupObjectLogic.Get(Biz, Id.Value);
        HasStoredSmbCredential = detail?.HasStoredCredential == true;
        CanChangeEncryption = detail?.CanChangeEncryption != false;
        IsLastWithKey = detail?.IsLastWithKey == true;
        if (!CanChangeEncryption) Input.IsEncrypted = detail!.Object.IsEncrypted;
        var stored = detail?.Object;
        Input.LastTestDate = stored?.LastTestDate;
        Input.LastTestMessage = stored?.LastTestMessage ?? string.Empty;
        Input.Status = stored?.Status ?? ObjectStatus.Warning;
    }
}
