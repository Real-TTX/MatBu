using MatBu.Models;

namespace MatBu.Controls;

/// <summary>
/// The pill of an object's and of an instance's state, the same on the dashboard, in the lists and on the edit page:
/// <c>var (tone, label) = StatusUi.Object(item);</c> → <c>&lt;span class="mat-pill @tone"&gt;@label&lt;/span&gt;</c>. The words are German;
/// the stored states (Healthy, Warning, Online …) are never shown as they are.
/// </summary>
public static class StatusUi
{
    /// <summary>Erreichbar, Ungetestet, Offline or Warnung (a test that failed); nothing is tested where the source signs in here.</summary>
    public static (string Tone, string Label) Object(BackupObject item) =>
        MatBu.Services.ObjectConnectivityTester.SignsInItself(item) ? ("mat-pill--plain", "Meldet sich selbst")
        : item.Status == ObjectStatus.Healthy ? ("mat-pill--ok", "Erreichbar")
        : item.LastTestDate is null ? ("mat-pill--plain", "Ungetestet")
        : item.Status == ObjectStatus.Offline ? ("mat-pill--error", "Offline")
        : ("mat-pill--warn", "Warnung");

    /// <summary>
    /// Online only while the instance is in contact (<paramref name="online"/>: the local Primary, or contact within the last 30 seconds).
    /// A Secondary whose stored state is still Online but that has not been heard of since is "Keine Verbindung", not a red "Online".
    /// </summary>
    public static (string Tone, string Label) Instance(MatBuInstance item, bool online) =>
        online ? ("mat-pill--ok", "Online")
        : !item.Enabled ? ("mat-pill--plain", "Deaktiviert")
        : item.Status == InstanceStatus.Offline ? ("mat-pill--error", "Offline")
        : item.Status == InstanceStatus.Online ? ("mat-pill--warn", "Keine Verbindung")
        : ("mat-pill--warn", "Unbekannt");
}
