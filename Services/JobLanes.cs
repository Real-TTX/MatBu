namespace MatBu.Services;

/// <summary>What matters about a run for the question which others may go on beside it.</summary>
public sealed record JobRoute(bool Deduplicated, long SourceInstanceId, long TargetInstanceId);

/// <summary>
/// Which jobs run at the same time. The older methods go one after the other, as ever: they share caches. Deduplicated ones run beside them and beside each other, but
/// only one per instance that is read, so a NAS never has to deliver two sources at once.
/// </summary>
public static class JobLanes
{
    public const int MaximumDeduplicated = 3;

    public static bool MayStart(JobRoute next, IReadOnlyCollection<JobRoute> running)
    {
        if (!next.Deduplicated) return running.All(item => item.Deduplicated);
        return running.Count(item => item.Deduplicated) < MaximumDeduplicated && running.All(item => item.Deduplicated
            ? item.SourceInstanceId != next.SourceInstanceId
            // A Secondary of an earlier version takes the next command only when one of the older kind is through, and the run would time out waiting for that.
            : next.SourceInstanceId == PrimaryId || item.SourceInstanceId != next.SourceInstanceId && item.TargetInstanceId != next.SourceInstanceId);
    }

    /// <summary>The Primary itself is always instance 1.</summary>
    private const long PrimaryId = 1;
}
