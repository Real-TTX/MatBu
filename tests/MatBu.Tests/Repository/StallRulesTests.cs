using MatBu.Services.Repository;

namespace MatBu.Tests.Repository;

public sealed class StallRulesTests
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(30);

    [Fact]
    public void Making_the_version_has_more_time_but_not_for_ever()
    {
        Assert.Equal(Window, StallRules.PatienceFor(Window, null));
        Assert.Equal(Window, StallRules.PatienceFor(Window, "a/b"));
        Assert.Equal(TimeSpan.FromHours(4), StallRules.PatienceFor(TimeSpan.FromHours(1), ""));
        // However impatient somebody is with the source: the version may be waiting for the cleanup of the repository.
        Assert.Equal(TimeSpan.FromHours(2), StallRules.PatienceFor(TimeSpan.FromMinutes(2), ""));
    }

    [Fact]
    public void The_reason_names_the_place_and_accuses_nobody()
    {
        Assert.Equal("Seit 30 Minuten kommen keine Daten mehr (zuletzt: a/b). Antworten Quelle und Ziel noch?", StallRules.Explain(Window, "a/b"));
        Assert.Equal("Seit 30 Minuten kommen keine Daten mehr. Antworten Quelle und Ziel noch?", StallRules.Explain(Window, null));
        Assert.Contains("seit 120 Minuten", StallRules.Explain(Window, ""));
    }
}
