using MatBu.Controls;
using MatBu.Logic;
using MatBu.Models;

namespace MatBu.Tests;

/// <summary>How states and times appear on the pages: German words that match their colour, times in the zone of the settings.</summary>
public sealed class DisplayTests
{
    [Fact]
    public void A_Secondary_without_contact_is_not_a_red_Online()
    {
        var stale = new MatBuInstance { Role = InstanceRole.Secondary, Enabled = true, Status = InstanceStatus.Online, LastSeenDate = DateTimeOffset.UtcNow.AddMinutes(-5) };

        Assert.Equal(("mat-pill--ok", "Online"), StatusUi.Instance(stale, online: true));
        Assert.Equal(("mat-pill--warn", "Keine Verbindung"), StatusUi.Instance(stale, online: false));
        Assert.Equal(("mat-pill--error", "Offline"), StatusUi.Instance(new MatBuInstance { Enabled = true, Status = InstanceStatus.Offline }, online: false));
        Assert.Equal(("mat-pill--plain", "Deaktiviert"), StatusUi.Instance(new MatBuInstance { Enabled = false, Status = InstanceStatus.Online }, online: false));
        Assert.Equal(("mat-pill--warn", "Unbekannt"), StatusUi.Instance(new MatBuInstance { Enabled = true }, online: false));
    }

    [Fact]
    public void Object_states_are_German()
    {
        var tested = DateTimeOffset.UtcNow;

        Assert.Equal(("mat-pill--ok", "Erreichbar"), StatusUi.Object(new BackupObject { Status = ObjectStatus.Healthy, LastTestDate = tested }));
        Assert.Equal(("mat-pill--warn", "Warnung"), StatusUi.Object(new BackupObject { Status = ObjectStatus.Warning, LastTestDate = tested }));
        Assert.Equal(("mat-pill--error", "Offline"), StatusUi.Object(new BackupObject { Status = ObjectStatus.Offline, LastTestDate = tested }));
        Assert.Equal(("mat-pill--plain", "Ungetestet"), StatusUi.Object(new BackupObject { Status = ObjectStatus.Warning }));
    }

    [Fact]
    public void Times_are_shown_in_the_zone_of_the_settings_not_of_the_machine()
    {
        // A container runs on UTC; the settings say Tokyo (a zone no test machine runs in): the pages show Tokyo time.
        var tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        var instant = new DateTimeOffset(2026, 11, 14, 9, 52, 3, TimeSpan.Zero);
        AppTime.Use(() => tokyo);
        try
        {
            Assert.Equal(new DateTimeOffset(2026, 11, 14, 18, 52, 3, TimeSpan.FromHours(9)), instant.InAppZone());
            Assert.Equal("14.11.26 18:52:03", RunFormat.Timestamp(instant));
            Assert.Equal("18:52:03", RunFormat.Time(instant));
            Assert.Equal("Asia/Tokyo", AppTime.ZoneId);
        }
        finally
        {
            AppTime.Use(() => TimeZoneInfo.Local);
        }
    }
}
