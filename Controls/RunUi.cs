namespace MatBu.Controls;

/// <summary>
/// How the pages of the runs (dashboard, history, run, protocol) show a state in MatUi: the tone of its pill, of its point on a timeline and of
/// a progress bar. The live scripts (jobs-live.js, job-detail-live.js) map the states the same way, so a badge does not change its look when a
/// script takes it over. The words are German (StateLabel, StepLabel; COLOR-04: the colour only supports them).
/// </summary>
public static class RunUi
{
    /// <summary>The word of a run's state for a person; the stored states are partly English (Queued, Running, Completed, Cancelled) and partly German.</summary>
    public static string StateLabel(string state) => state switch
    {
        "Queued" => "Wartet",
        "Running" => "Läuft",
        "Completed" => "Erfolgreich",
        "Failed" => "Fehler",
        "Cancelled" => "Abgebrochen",
        "Expired" => "Abgelaufen",
        _ => state,
    };

    /// <summary>The word of a step's state for a person.</summary>
    public static string StepLabel(string state) => state switch
    {
        "Started" => "Gestartet",
        "Resumed" => "Fortgesetzt",
        "Queued" => "Wartet",
        "Running" => "Läuft",
        "Completed" => "Erledigt",
        "Failed" => "Fehler",
        "Cancelled" => "Abgebrochen",
        "Warning" => "Warnung",
        _ => state,
    };

    /// <summary>The pill of a run's state: <c>class="mat-pill @RunUi.StatePill(state)"</c>.</summary>
    public static string StatePill(string state) => state switch
    {
        "Completed" => "mat-pill--ok",
        "Running" or "Queued" => "mat-pill--info mat-pill--busy",
        "Geplant" => "mat-pill--info",
        "Fehler" or "Failed" => "mat-pill--error",
        "Abgebrochen" or "Cancelled" => "mat-pill--warn",
        _ => string.Empty,
    };

    /// <summary>The tone of a run's progress bar (<c>data-tone</c> of <c>mat-meter__fill</c>); the accent while it runs.</summary>
    public static string? MeterTone(string state) => state switch
    {
        "Completed" => "ok",
        "Fehler" or "Failed" => "error",
        "Abgebrochen" or "Cancelled" => "warn",
        _ => null,
    };

    /// <summary>The pill of a step's state (Started, Completed, Failed, Cancelled, Warning, Info …).</summary>
    public static string StepPill(string state) => state switch
    {
        "Completed" => "mat-pill--ok",
        "Failed" => "mat-pill--error",
        "Cancelled" or "Warning" => "mat-pill--warn",
        "Started" or "Queued" or "Resumed" or "Running" => "mat-pill--info",
        _ => string.Empty,
    };

    /// <summary>The point of a step on the timeline of the run page.</summary>
    public static string StepTimeline(string state) => state switch
    {
        "Completed" => "mat-timeline__ok",
        "Failed" => "mat-timeline__error",
        "Cancelled" or "Warning" => "mat-timeline__warn",
        _ => string.Empty,
    };
}
