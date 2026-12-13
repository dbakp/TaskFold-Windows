using System.Globalization;

namespace Taskfold.Core;

/// <summary>The words a calendar event is shown with (grid block, all-day strip, the read-only sheet).</summary>
public static class CalendarEventText
{
    // The regional short-time pattern (TimeFormat), like every other clock in the app; tests pass a culture.
    static string Clock(DateTimeOffset instant, TimeZoneInfo zone, CultureInfo? culture) => TimeFormat.Short(instant, zone, culture);

    static string Date(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var t = TimeZoneInfo.ConvertTime(instant, zone);
        return $"{DayNames.ShortWeekdays[(int)t.DayOfWeek]} {t.Day} {DayNames.ShortMonths[t.Month - 1]}";
    }

    /// <summary>"9:00–10:00" for an event within one day, "Mon 3 Aug 22:00 – Tue 4 Aug 6:00" across days, "All day" for an all-day event.</summary>
    public static string Range(PlannerEvent ev, TimeZoneInfo zone, CultureInfo? culture = null)
    {
        if (ev.AllDay) return "All day";
        var a = TimeZoneInfo.ConvertTime(ev.Start, zone); var b = TimeZoneInfo.ConvertTime(ev.End, zone);
        return a.Date == b.Date || (b.TimeOfDay == TimeSpan.Zero && b.Date == a.Date.AddDays(1))
            ? $"{Clock(ev.Start, zone, culture)}–{Clock(ev.End, zone, culture)}"
            : $"{Date(ev.Start, zone)} {Clock(ev.Start, zone, culture)} – {Date(ev.End, zone)} {Clock(ev.End, zone, culture)}";
    }

    /// <summary>The start for the read-only sheet: "Mon 3 Aug" for an all-day event, "Mon 3 Aug, 9:00" otherwise.</summary>
    public static string Starts(PlannerEvent ev, TimeZoneInfo zone, CultureInfo? culture = null) => ev.AllDay ? Date(ev.Start, zone) : $"{Date(ev.Start, zone)}, {Clock(ev.Start, zone, culture)}";

    /// <summary>The end for the read-only sheet. An all-day event ends on the last day it covers (its end instant is the next midnight).</summary>
    public static string Ends(PlannerEvent ev, TimeZoneInfo zone, CultureInfo? culture = null)
    {
        if (!ev.AllDay) return $"{Date(ev.End, zone)}, {Clock(ev.End, zone, culture)}";
        var last = ev.End.AddSeconds(-1);
        return Date(last < ev.Start ? ev.Start : last, zone);
    }

    /// <summary>The all-day lane line of the Mac: "Title · All day · Calendar".</summary>
    public static string AllDayLine(PlannerEvent ev) => ev.Source.Length > 0 ? $"{ev.Title} · All day · {ev.Source}" : $"{ev.Title} · All day";
}
