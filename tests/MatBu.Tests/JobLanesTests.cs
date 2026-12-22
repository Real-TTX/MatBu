using MatBu.Services;

namespace MatBu.Tests;

/// <summary>Which jobs may run at the same time. Instance 1 is the Primary.</summary>
public sealed class JobLanesTests
{
    private static JobRoute Old(long source = 1, long target = 1) => new(false, source, target);
    private static JobRoute New(long source = 1, long target = 1) => new(true, source, target);

    [Fact]
    public void Older_methods_run_one_after_the_other()
    {
        Assert.True(JobLanes.MayStart(Old(), []));
        Assert.False(JobLanes.MayStart(Old(2), [Old(3)]));
        Assert.True(JobLanes.MayStart(Old(), [New(), New(2)]));
    }

    [Fact]
    public void Deduplicated_jobs_run_side_by_side_but_only_one_per_source()
    {
        Assert.True(JobLanes.MayStart(New(2), [New(1), New(3)]));
        Assert.False(JobLanes.MayStart(New(2), [New(2)]));
        Assert.False(JobLanes.MayStart(New(4), [New(1), New(2), New(3)]));
        Assert.True(JobLanes.MayStart(New(1), [Old(1)]));
    }

    [Fact]
    public void A_deduplicated_job_waits_for_an_older_one_that_occupies_its_secondary()
    {
        Assert.False(JobLanes.MayStart(New(2), [Old(source: 2)]));
        Assert.False(JobLanes.MayStart(New(2), [Old(source: 1, target: 2)]));
        Assert.True(JobLanes.MayStart(New(2), [Old(source: 1, target: 3)]));
    }
}
