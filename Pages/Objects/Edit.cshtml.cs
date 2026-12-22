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
    public string? SmbPathSummary => BackupObjectLogic.SmbSummary(Input.Kind, Input.Location);

    public ActionBarModel Actions => new(
    [
        ActionItem.Save(),
        new ActionItem("Speichern & testen", "refresh") { FormAction = Url.Page("/Objects/Edit", "Test", new { id = Id }) },
        Id is not null && RepositoryLogic.CanHoldRepository(Input) ? new ActionItem("Repository", "archive") { Url = Url.Page("/Objects/Repository", new { id = Id }) } : null,
        Id is not null && TimeMachineLogic.CanServe(Input) ? new ActionItem("Time Machine", "monitor") { Url = Url.Page("/Objects/TimeMachine", new { id = Id }) } : null,
        ActionItem.Back(Url.Page("/Objects/Index")!),
        Id is null ? null : ActionItem.Delete(Url.Page("/Objects/Edit", "Delete", new { id = Id })!, "Object wirklich löschen?"),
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
        return Page();
    }

    public IActionResult OnPost()
    {
        if (!Save()) return Page();
        TempData["Message"] = "Object gespeichert.";
        return RedirectToPage("/Objects/Index");
    }

    public async Task<IActionResult> OnPostTest(CancellationToken cancellationToken)
    {
        if (!Save()) return Page();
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

    private bool Save()
    {
        // The model binder knows nothing of these: the business layer checks the object as a whole.
        ModelState.Clear();
        var input = new BackupObjectInput(Input.Name, Input.Kind, Input.Direction, Input.Location, Input.Detail, Input.InstanceId, SmbUsername, SmbPassword);
        long savedId = 0;
        if (TryRun(() => savedId = BackupObjectLogic.Save(Biz, Id, input)))
        {
            Id = savedId;
            return true;
        }

        PreparePostedPage();
        return false;
    }

    private void PreparePostedPage()
    {
        Instances = BackupObjectLogic.Instances(Biz);
        HasStoredSmbCredential = Id is not null && BackupObjectLogic.Get(Biz, Id.Value)?.HasStoredCredential == true;
        var stored = Id is null ? null : BackupObjectLogic.Get(Biz, Id.Value)?.Object;
        Input.LastTestDate = stored?.LastTestDate;
        Input.LastTestMessage = stored?.LastTestMessage ?? string.Empty;
        Input.Status = stored?.Status ?? ObjectStatus.Warning;
    }
}
