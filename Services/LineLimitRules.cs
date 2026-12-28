using System.Globalization;
using MatBu.Models;

namespace MatBu.Services;

/// <summary>Seen from this Primary: what a site sends here, and what goes from here to it.</summary>
internal enum LineDirection { FromSite, ToSite }

/// <summary>When the limit of a Secondary holds and how much it allows: the same for the page that saves it, the run that shows it and the line that keeps it.</summary>
internal static class LineLimitRules
{
    public const int Least = 1;
    public const int Most = 10_000;

    /// <summary>The limit that holds now, in Mbit/s; null = none.</summary>
    /// <param name="now">In the zone of the schedules.</param>
    public static int? At(MatBuInstance site, LineDirection direction, DateTimeOffset now) =>
        site.Role == InstanceRole.Secondary && (direction == LineDirection.FromSite ? site.LimitFromSiteMbit : site.LimitToSiteMbit) is >= Least and var limit && HoldsAt(site, now) ? limit : null;

    /// <summary>A night belongs to the day on which it begins: from Friday 22:00 to 06:00 is Friday, also on Saturday morning.</summary>
    private static bool HoldsAt(MatBuInstance site, DateTimeOffset now)
    {
        var (day, time) = (now.DayOfWeek, TimeOnly.FromTimeSpan(now.TimeOfDay));
        if (TryReadTime(site.LimitFrom, out var from) && TryReadTime(site.LimitUntil, out var until))
        {
            var isOverMidnight = from > until;
            if (isOverMidnight ? time < from && time >= until : time < from || time >= until) return false;
            if (isOverMidnight && time < until) day = now.AddDays(-1).DayOfWeek;
        }
        return site.LimitOnWeekends || day is not (DayOfWeek.Saturday or DayOfWeek.Sunday);
    }

    public static bool TryReadTime(string? value, out TimeOnly time) => TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
}
