using System.Globalization;

namespace Taskfold.Core;

/// <summary>The planner's calendar modes (Swift <c>CalendarMode</c>).</summary>
public enum CalendarMode { Day, ThreeDay, FiveDay, Week, Month, Year }

/// <summary>Period math for the planner's calendar modes: visible days, paging and titles. Weeks start on the supplied weekday.</summary>
public static class CalendarPeriods
{
    /// <summary>Number of day columns a mode shows (0 for month and year, which use grids).</summary>
    public static int DayCount(CalendarMode mode) => mode switch { CalendarMode.Day => 1, CalendarMode.ThreeDay => 3, CalendarMode.FiveDay => 5, CalendarMode.Week => 7, _ => 0 };

    /// <summary>First day of the week containing <paramref name="day"/>.</summary>
    public static DateOnly StartOfWeek(DateOnly day, DayOfWeek firstWeekday) => day.AddDays(-(((int)day.DayOfWeek - (int)firstWeekday + 7) % 7));

    /// <summary>First day of the period the anchor belongs to: week start for week, the anchor for day/3/5, first of month, first of year.</summary>
    public static DateOnly Start(CalendarMode mode, DateOnly anchor, DayOfWeek firstWeekday) => mode switch
    {
        CalendarMode.Week => StartOfWeek(anchor, firstWeekday),
        CalendarMode.Month => new DateOnly(anchor.Year, anchor.Month, 1),
        CalendarMode.Year => new DateOnly(anchor.Year, 1, 1),
        _ => anchor,
    };

    /// <summary>The anchor moved by <paramref name="pages"/> periods (day modes page by their width, month by months, year by years).</summary>
    public static DateOnly Shift(CalendarMode mode, DateOnly anchor, int pages) => mode switch
    {
        CalendarMode.Month => new DateOnly(anchor.Year, anchor.Month, 1).AddMonths(pages),
        CalendarMode.Year => new DateOnly(anchor.Year, 1, 1).AddYears(pages),
        _ => anchor.AddDays(pages * DayCount(mode)),
    };

    /// <summary>The visible days for the day-column modes.</summary>
    public static List<DateOnly> Days(CalendarMode mode, DateOnly anchor, DayOfWeek firstWeekday)
    {
        var start = Start(mode, anchor, firstWeekday);
        return Enumerable.Range(0, DayCount(mode)).Select(start.AddDays).ToList();
    }

    /// <summary>Six weeks of days starting at the start of the week containing the first of the month (42 days).</summary>
    public static List<DateOnly> MonthDays(DateOnly month, DayOfWeek firstWeekday)
    {
        var start = StartOfWeek(new DateOnly(month.Year, month.Month, 1), firstWeekday);
        return Enumerable.Range(0, 42).Select(start.AddDays).ToList();
    }

    /// <summary>The twelve mini-months of a year, each a 42-cell grid (see <see cref="MonthDays"/>).</summary>
    public static List<List<DateOnly>> YearMonths(int year, DayOfWeek firstWeekday)
        => Enumerable.Range(1, 12).Select(m => MonthDays(new DateOnly(year, m, 1), firstWeekday)).ToList();

    /// <summary>Single-letter weekday headings starting at the first weekday.</summary>
    public static List<string> WeekdayInitials(DayOfWeek firstWeekday)
        => Enumerable.Range(0, 7).Select(i => DayNames.Weekdays[((int)firstWeekday + i) % 7][..1]).ToList();

    /// <summary>The visible items of a month cell and the "+n more" label: when the list overflows the last slot becomes the label.</summary>
    public static (int Shown, string? More) Overflow(int count, int visible)
    {
        if (count <= visible) return (count, null);
        var shown = Math.Max(1, visible - 1);
        return (shown, $"+{count - shown} more");
    }

    /// <summary>Header title for the period ("Dec 5, 2026", "Dec 5 – 9, 2026", "December 2026", "2026").</summary>
    public static string Title(CalendarMode mode, DateOnly anchor, DayOfWeek firstWeekday)
    {
        var inv = CultureInfo.InvariantCulture;
        switch (mode)
        {
            case CalendarMode.Month: return $"{DayNames.Months[anchor.Month - 1]} {anchor.Year.ToString(inv)}";
            case CalendarMode.Year: return anchor.Year.ToString(inv);
            case CalendarMode.Day: return $"{DayNames.ShortMonths[anchor.Month - 1]} {anchor.Day.ToString(inv)}, {anchor.Year.ToString(inv)}";
        }
        var days = Days(mode, anchor, firstWeekday); var a = days[0]; var b = days[^1];
        string M(DateOnly d) => DayNames.ShortMonths[d.Month - 1];
        if (a.Year != b.Year) return $"{M(a)} {a.Day} {a.Year} – {M(b)} {b.Day} {b.Year}";
        if (a.Month != b.Month) return $"{M(a)} {a.Day} – {M(b)} {b.Day}, {b.Year}";
        return $"{M(a)} {a.Day} – {b.Day}, {b.Year}";
    }
}
