using MatBu.Models;

namespace MatBu.Logic;

/// <summary>
/// What belongs to one person: their computers, the runs and the files in them. Administrators and operators see that a computer was backed up, when and how much it
/// was, but no file and no name of one; the role User sees nothing but its own.
/// </summary>
public static class Ownership
{
    /// <summary>The stage of steps that may name files. The one of a personal run is for its owner alone.</summary>
    public const string HintStage = "Hinweis";

    public static bool Owns(this Biz biz, long ownerUserId) => ownerUserId > 0 && biz.User?.Id == ownerUserId;

    /// <summary>Whether the run or the computer appears for this person at all.</summary>
    public static bool MaySee(this Biz biz, long ownerUserId) => biz.CanEdit || biz.Owns(ownerUserId);

    /// <summary>Whether this person may open the files of a version: those of a person only the person, whatever the role.</summary>
    public static bool MayOpenFiles(this Biz biz, long ownerUserId) => ownerUserId > 0 ? biz.Owns(ownerUserId) : biz.CanEdit;

    public static void RequireFiles(this Biz biz, TransferJob version)
    {
        biz.RequireSignedIn();
        if (biz.MayOpenFiles(version.OwnerUserId)) return;
        throw new ForbiddenException(version.OwnerUserId > 0 ? "Diese Dateien kann nur öffnen, wem der Computer gehört." : "Diese Dateien gehören zu keinem deiner Computer.");
    }

    /// <summary>Where on the server the backups lie is for administrators and operators; everybody else reads only that it is MatBu.</summary>
    public static TransferJob WithoutPlaces(this Biz biz, TransferJob job)
    {
        if (!biz.CanEdit) (job.TargetLocation, job.CheckpointPath, job.ResolvedDestination) = ("", "", job.ResolvedDestination.Length > 0 ? "MatBu" : "");
        return job;
    }

    /// <summary>The steps of a run as this person may read them.</summary>
    public static bool MayRead(this Biz biz, JobStep step, long ownerUserId) => ownerUserId == 0 || step.Stage != HintStage || biz.Owns(ownerUserId);
}
