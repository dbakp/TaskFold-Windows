using System.Globalization;

namespace Taskfold.Core;

/// <summary>How near a row's date is: the five colour roles of a task row (the Mac's <c>dateRole</c>).</summary>
public enum DueRole { Overdue, Today, Tomorrow, ThisWeek, Later }

/// <summary>Pure wording and classification for the dates a list shows: a row's date role, and the one line that stands for a run of empty days.</summary>
public static class RowDates
{
    /// <summary>Overdue before <paramref name="today"/>, then today, tomorrow, the next days of this week (they show the weekday name), and later.</summary>
    public static DueRole Role(DateOnly day, DateOnly today)
    {
        var gap = day.DayNumber - today.DayNumber;
        return gap switch { < 0 => DueRole.Overdue, 0 => DueRole.Today, 1 => DueRole.Tomorrow, <= 6 => DueRole.ThisWeek, _ => DueRole.Later };
    }

    /// <summary>"Mon 23 – Fri 27 · nothing planned": the line a run of quiet Upcoming days folds into.</summary>
    public static string QuietLine(DateOnly first, DateOnly last)
    {
        var culture = CultureInfo.CurrentCulture;
        return first.ToString("ddd d", culture) + " – " + last.ToString("ddd d", culture) + " · nothing planned";
    }
}
