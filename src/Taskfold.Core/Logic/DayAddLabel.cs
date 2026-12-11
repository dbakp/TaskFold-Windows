using System.Globalization;

namespace Taskfold.Core;

/// <summary>Tooltip and accessible name of the "+" on an Upcoming day header.</summary>
public static class DayAddLabel
{
    /// <summary>"Add task to Today, 9 December", "Add task to Tomorrow, 10 December", otherwise "Add task to Friday 11 December".</summary>
    public static string Make(DateOnly day, DateOnly today, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        var date = day.ToString("d MMMM", culture);
        return (day.DayNumber - today.DayNumber) switch
        {
            0 => "Add task to Today, " + date,
            1 => "Add task to Tomorrow, " + date,
            _ => "Add task to " + day.ToString("dddd", culture) + " " + date,
        };
    }

    /// <summary>The label for a day key (yyyy-MM-dd); a day that does not parse gives "Add task".</summary>
    public static string Make(string? dayKey, DateOnly today, CultureInfo? culture = null)
        => Wire.ParseDay(dayKey) is { } day ? Make(day, today, culture) : "Add task";
}
