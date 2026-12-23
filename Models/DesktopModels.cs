namespace MatBu.Models;

/// <summary>
/// What an administrator allows one person: whether their own computers are backed up, where to, how much and for how long. The row of <see cref="UserId"/> 0 is the
/// preset for people who have none of their own yet.
/// </summary>
public sealed class DesktopProfile : AuditedEntity
{
    public long UserId { get; set; }
    /// <summary>
    /// The name of the person inside a repository. Not the id of the user: the number of a deleted user is given to a new one, and with it would go the backups.
    /// </summary>
    public string Token { get; set; } = Guid.NewGuid().ToString("N");
    public bool Enabled { get; set; } = true;
    /// <summary>The object whose repository all computers of the person back up into (0 = none chosen yet).</summary>
    public long TargetId { get; set; }
    /// <summary>For all computers of the person together; 0 = no limit.</summary>
    public long LimitBytes { get; set; }
    /// <summary>What the versions of this person occupied when it was last looked up.</summary>
    public long UsedBytes { get; set; }
    public string Retention { get; set; } = "30 Tage";
    public int KeepAtLeast { get; set; } = 3;
    public long CopyTargetId { get; set; }
    public string CopyRetention { get; set; } = "";
}

/// <summary>A computer that a person has connected. Source and job of its backups are made with it and stay when it is disconnected.</summary>
public sealed class DesktopDevice : AuditedEntity
{
    public long UserId { get; set; }
    public long ObjectId { get; set; }
    public long TaskId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>"windows" or "macos".</summary>
    public string Platform { get; set; } = "";
    public string SystemVersion { get; set; } = "";
    public string AppVersion { get; set; } = "";
    /// <summary>The token itself is only on the computer. Empty once it is disconnected.</summary>
    public string TokenHash { get; set; } = "";
    public DateTimeOffset? LastSeenDate { get; set; }
    public DateTimeOffset? DisconnectedDate { get; set; }
}
