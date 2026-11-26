namespace MatBu.Logic;

/// <summary>
/// The time zone a person reads MatBu's times in: the zone of Settings → Allgemein, in which the schedule runs, not the zone of the
/// machine. In Docker the machine runs on UTC, so a page showed a run started at 10:52 in Berlin as 09:52 next to the live time 10:53
/// and "Täglich · 22:30" with the next run at 21:30. The live scripts read the same zone from <c>data-time-zone</c> of the page.
/// </summary>
public static class AppTime
{
    private static Func<TimeZoneInfo> zone = () => TimeZoneInfo.Local;

    /// <summary>Program.cs hands over the zone of the settings once (read anew each time); without it (tests, tools) the zone of the machine applies.</summary>
    public static void Use(Func<TimeZoneInfo> source) => zone = source;

    /// <summary>The zone of the settings.</summary>
    public static TimeZoneInfo Zone => zone();

    /// <summary>The IANA id of the zone for the live scripts (<c>Intl.DateTimeFormat</c>), e.g. Europe/Berlin.</summary>
    public static string ZoneId => TimeZoneInfo.TryConvertWindowsIdToIanaId(Zone.Id, out var iana) ? iana : Zone.Id;

    /// <summary>The time in the zone of the settings: <c>@run.CreateDate.InAppZone().ToString("dd.MM.yy HH:mm")</c>.</summary>
    public static DateTimeOffset InAppZone(this DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, Zone);
}
