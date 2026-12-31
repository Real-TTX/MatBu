using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;
using MatBu.Services;
using Microsoft.AspNetCore.Mvc;

namespace MatBu.Pages.Tasks;

public class EditModel : AppPageModel
{
    /// <summary>
    /// The texts of the job that BackupTaskLogic checks itself (German messages; trimmed; the hook fields may stay empty). MVC's implicit
    /// Required of the entity's non-nullable strings would only stand in the way.
    /// </summary>
    private static readonly string[] TextFields =
    [
        nameof(BackupTask.Name),
        nameof(BackupTask.Retention),
        nameof(BackupTask.CopyRetention),
        nameof(BackupTask.ConsistencyContainerNames),
        nameof(BackupTask.PreBackupCommand),
        nameof(BackupTask.PostBackupCommand),
    ];

    [BindProperty(SupportsGet = true)] public long? Id { get; set; }
    /// <summary>A new job from the page of a target.</summary>
    [BindProperty(Name = "target", SupportsGet = true)] public long? ForTarget { get; set; }
    [BindProperty] public BackupTask Input { get; set; } = BackupTaskLogic.NewTask();
    [BindProperty] public List<long> SelectedLabelIds { get; set; } = [];
    [BindProperty] public List<string> SelectedSourcePaths { get; set; } = [];
    /// <summary>The target whose old versions of this job are held because the source had shrunk.</summary>
    public long? HeldRepositoryId { get; private set; }
    [BindProperty] public string ScheduleKind { get; set; } = ScheduleChoice.DailyKind;
    [BindProperty] public int ScheduleInterval { get; set; } = 2;
    [BindProperty] public string ScheduleIntervalUnit { get; set; } = "Hours";
    [BindProperty] public string ScheduleTime { get; set; } = "02:00";
    [BindProperty] public List<string> ScheduleWeekdays { get; set; } = [nameof(DayOfWeek.Sunday)];

    public BackupTaskFormOptions Options { get; private set; } = BackupTaskFormOptions.Empty;
    public IReadOnlyList<int> AllowedChunkSizesMiB => BackupTaskLogic.ChunkSizesMiB;
    public IReadOnlyList<string> RetentionChoices => BackupTaskLogic.RetentionChoices;
    public bool CanManageConsistency => Biz.IsAdmin;
    public bool HasRouteWarning => BackupRoutePolicy.Warn(Input, Options.Sources.FirstOrDefault(item => item.Id == Input.SourceId), Options.Targets.FirstOrDefault(item => item.Id == Input.TargetId)) is not null;

    /// <summary>The areas of the form; a panel with a validation error opens by itself (js/matbu.js).</summary>
    public TabsModel Tabs { get; } = new()
    {
        Id = "task-tabs",
        Label = "Bereiche des Jobs",
        Items =
        [
            new TabItem("general", "Allgemein", "info") { PanelId = "task-panel-general" },
            new TabItem("route", "Datenweg", "route") { PanelId = "task-panel-route" },
            new TabItem("method", "Verfahren", "sliders") { PanelId = "task-panel-method" },
            new TabItem("schedule", "Zeitplan", "calendar") { PanelId = "task-panel-schedule" },
            new TabItem("retention", "Aufbewahrung", "archive") { PanelId = "task-panel-retention" },
        ],
    };

    public ActionBarModel Actions => new(
    [
        ActionItem.Save(),
        Id is not null && SourceConnectionLogic.Get(Biz, Id.Value) is not null ? new ActionItem("Verbinden", "plug") { Url = Url.Page("/Tasks/Connect", new { id = Id }) } : null,
        ActionItem.Back(Url.Page("/Tasks/Index")!),
        Id is null ? null : ActionItem.Delete(Url.Page("/Tasks/Edit", "Delete", new { id = Id })!, Input.StartsAtSource
            ? "Job wirklich löschen? Die Quelle kann dann nicht mehr hierher sichern. Vorhandene Sicherungen bleiben liegen und werden nicht mehr automatisch gelöscht."
            : "Job wirklich löschen?"),
    ]);

    public TabItem Tab(string key) => Tabs.Items.First(item => item.Key == key);

    public IActionResult OnGet()
    {
        var edit = BackupTaskLogic.GetForEdit(Biz, Id);
        if (edit is null) return NotFound();
        Input = edit.Task;
        HeldRepositoryId = edit.Task.RetentionHold ? edit.Task.TargetId : null;
        SelectedLabelIds = edit.LabelIds.ToList();
        SelectedSourcePaths = edit.SourcePaths.ToList();
        ScheduleKind = edit.Schedule.Kind;
        ScheduleInterval = edit.Schedule.Interval;
        ScheduleIntervalUnit = edit.Schedule.IntervalUnit;
        ScheduleTime = edit.Schedule.Time;
        ScheduleWeekdays = edit.Schedule.Weekdays.ToList();
        Options = BackupTaskLogic.FormOptions(Biz);
        if (Id is null && Options.Targets.Any(item => item.Id == ForTarget)) Input.TargetId = ForTarget!.Value;
        return Page();
    }

    public async Task<IActionResult> OnPost(CancellationToken cancellationToken)
    {
        foreach (var field in TextFields) ModelState.Remove($"{nameof(Input)}.{field}");
        if (ModelState.IsValid && TryRun(Save))
        {
            if (_saved is not { NewSecret: { } secret } saved) return RedirectToPage("/Tasks/Index");
            // The source has to be set up once, and its token or password is only known now.
            await ConnectModel.ShowSecretAsync(Biz, TempData, saved.Id, secret, isRenewed: false, cancellationToken);
            return RedirectToPage("/Tasks/Connect", new { id = saved.Id });
        }
        Options = BackupTaskLogic.FormOptions(Biz);
        return Page();
    }

    public IActionResult OnPostDelete()
    {
        if (Id is not null) BackupTaskLogic.Delete(Biz, Id.Value);
        return RedirectToPage("/Tasks/Index");
    }

    public async Task<IActionResult> OnGetBrowseSourceAsync(long objectId, string? path, CancellationToken cancellationToken)
    {
        try
        {
            return new JsonResult(await BackupTaskLogic.BrowseSourceAsync(Biz, objectId, path, cancellationToken));
        }
        catch (BizException exception)
        {
            return BadRequest(new { message = exception.Message });
        }
    }

    private BackupTask? _saved;

    private void Save()
    {
        var schedule = new ScheduleChoice(ScheduleKind, ScheduleInterval, ScheduleIntervalUnit, ScheduleTime, ScheduleWeekdays);
        try
        {
            _saved = BackupTaskLogic.Save(Biz, Id, new BackupTaskEdit(Input, SelectedLabelIds, SelectedSourcePaths, schedule));
        }
        catch (BizException exception)
        {
            throw new BizException(exception.Message, FormField(exception.Field));
        }
    }

    /// <summary>The field of the form a rule of the job (a property of <see cref="BackupTask"/>) belongs to.</summary>
    private static string? FormField(string? property) => property switch
    {
        null => null,
        nameof(BackupTask.Schedule) => nameof(ScheduleKind),
        nameof(BackupTask.LabelIds) => nameof(SelectedLabelIds),
        _ => $"{nameof(Input)}.{property}",
    };
}
