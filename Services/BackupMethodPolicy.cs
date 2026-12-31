using MatBu.Models;

namespace MatBu.Services;

public static class BackupMethodPolicy
{
    /// <summary>
    /// For every switch on the method. None may have a default that means one of the known methods: a new one would then be stored as "Full",
    /// or count as expired without anything being deleted.
    /// </summary>
    public static InvalidOperationException Unknown(BackupMethod method) => new($"Die Backup-Methode '{method}' ist hier nicht bekannt.");

    public static bool IsChunked(BackupMethod method) => method switch
    {
        BackupMethod.ForwardIncremental or BackupMethod.Differential or BackupMethod.ReverseIncremental => true,
        BackupMethod.Full or BackupMethod.ProxmoxNative or BackupMethod.Deduplicated or BackupMethod.TimeMachine => false,
        _ => throw Unknown(method)
    };

    public static string Label(BackupMethod method) => method switch
    {
        BackupMethod.Full => "Full",
        BackupMethod.ForwardIncremental => "Forward Incremental",
        BackupMethod.Differential => "Differential",
        BackupMethod.ReverseIncremental => "Reverse Incremental",
        BackupMethod.ProxmoxNative => "Proxmox Native (PBS)",
        BackupMethod.Deduplicated => "Deduplizierend",
        BackupMethod.TimeMachine => "Time Machine",
        _ => throw Unknown(method)
    };
}
