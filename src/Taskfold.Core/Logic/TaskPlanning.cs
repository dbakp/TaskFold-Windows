using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A date-only plan floats with the user's calendar. A timed plan with a zone keeps a canonical instant
/// (<c>scheduled_at</c>), so travelling or crossing a DST fold does not shift reminders.
/// </summary>
public static class TaskPlanning
{
    /// <summary>The columns whose change forces <c>scheduled_at</c> to be recomputed.</summary>
    public static readonly HashSet<string> Keys = ["due_date", "due_time", "time_zone"];

    /// <summary>Equivalent to <see cref="Fields(JsonObject, JsonObject?, TimeZoneInfo)"/> with the device's local zone (used by the sync queue, which has no viewer zone).</summary>
    public static JsonObject Fields(JsonObject fields, JsonObject? existing) => Fields(fields, existing, TimeZoneInfo.Local);

    /// <summary><see cref="Start(JsonObject, TimeZoneInfo)"/> with the device's local zone.</summary>
    public static DateTimeOffset? Start(JsonObject task) => Start(task, TimeZoneInfo.Local);

    /// <summary>Resolves a wall-clock minute: the first of two folds, or the next valid minute across a DST gap on the same day.</summary>
    public static DateTimeOffset? WallTime(DateOnly day, int hour, int minute, TimeZoneInfo zone) => Civil.WallTime(day, hour, minute, zone);

    /// <summary>Parses a stored instant (with or without fractional seconds).</summary>
    public static DateTimeOffset? Instant(string? value) => Wire.ParseInstant(value);

    /// <summary>
    /// The task's start instant. Fixed-time tasks (with <c>time_zone</c>) use that zone, others the device
    /// <paramref name="deviceZone"/>. A saved <c>scheduled_at</c> is kept when it still agrees with the wall time
    /// (this preserves an explicitly chosen DST fold). Null when the task has no valid day and clock.
    /// </summary>
    public static DateTimeOffset? Start(JsonObject task, TimeZoneInfo deviceZone)
    {
        var zone = deviceZone;
        var zoneId = task.StrOr("time_zone");
        if (zoneId.Length > 0)
        {
            if (Civil.Zone(zoneId) is not { } z) return null;
            zone = z;
        }
        if (Civil.Parse(task.StrOr("due_date")) is not { } day) return null;
        var pieces = task.StrOr("due_time").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var n) ? (int?)n : null)
            .Where(n => n is not null).Select(n => n!.Value).ToList();
        if (pieces.Count < 2 || pieces[0] is < 0 or > 23 || pieces[1] is < 0 or > 59) return null;
        if (zoneId.Length > 0 && Instant(task.StrOr("scheduled_at")) is { } saved)
        {
            var local = Civil.Local(saved, zone);
            if (local.Day == day && local.Hour == pieces[0] && local.Minute == pieces[1]) return saved;
        }
        return Civil.WallTime(day, pieces[0], pieces[1], zone);
    }

    /// <summary>
    /// Completes a field set for a task write: when the plan changes, <c>scheduled_at</c> is recomputed from
    /// due_date + due_time + time_zone (null when any is missing). <paramref name="existing"/> is the row before the edit.
    /// Returns a new object; the input is untouched.
    /// </summary>
    public static JsonObject Fields(JsonObject fields, JsonObject? existing, TimeZoneInfo deviceZone)
    {
        if (!Keys.Any(fields.ContainsKey)) return fields.Clone();
        var result = fields.Clone();
        var task = existing?.Clone() ?? new JsonObject();
        foreach (var (key, value) in fields) task[key] = value?.DeepClone();
        var changed = Keys.Any(k => fields.ContainsKey(k) && (existing is null || !Row.Eq(fields[k], existing.TryGetPropertyValue(k, out var old) ? old : null)));
        if (changed && !fields.ContainsKey("scheduled_at")) task["scheduled_at"] = null;
        if (task.StrOr("time_zone").Length == 0 || task.StrOr("due_time").Length == 0 || Row.Due(task) is null) result["scheduled_at"] = null;
        else result["scheduled_at"] = Start(task, deviceZone) is { } s ? Civil.Stamp(s) : null;
        return result;
    }

    /// <summary>The task moved to its next occurrence date: deadline cleared, scheduled_at and reminder rows re-derived.</summary>
    public static JsonObject NextOccurrence(JsonObject task, DateOnly date, TimeZoneInfo zone)
    {
        var copy = task.Clone();
        copy["due_date"] = Civil.Key(date);
        copy["deadline_date"] = null; // a one-off hard deadline never follows a repeat
        copy["scheduled_at"] = null;
        copy["reminder_specs"] = ReminderSpec.SuccessorRows(ReminderSpec.Rows(task));
        return Fields(copy, null, zone);
    }
}

/// <summary>Colour class of a due date in lists and chips.</summary>
public enum DueTone { Overdue, Today, Tomorrow, ThisWeek, Later, Completed }

/// <summary>Display text and tone for a due date, as the Mac list rows classify it.</summary>
public readonly record struct DueDisplay(string Text, DueTone Tone);

/// <summary>Due-date display helpers (overdue / today / tomorrow / this week / later) used for colouring.</summary>
public static class DueDateDisplay
{
    static readonly string[] DayNames = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    static readonly string[] MonthAbbrev = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    /// <summary>"Mon, Jan 5" (English, abbreviated weekday, month and day).</summary>
    public static string Absolute(DateOnly day) => $"{DayNames[Civil.Weekday(day)][..3]}, {MonthAbbrev[day.Month - 1]} {day.Day}";

    /// <summary>Full weekday name, "Wednesday".</summary>
    public static string WeekdayName(DateOnly day) => DayNames[Civil.Weekday(day)];

    /// <summary>
    /// Today/Tomorrow for the next two days, the weekday name for days 2..6 ahead, the absolute date otherwise.
    /// Past days are overdue; a completed task is never overdue.
    /// </summary>
    public static DueDisplay Describe(DateOnly day, DateOnly today, bool completed = false)
    {
        var delta = Civil.DaysBetween(today, day);
        var absolute = Absolute(day);
        if (completed) return new(absolute, DueTone.Completed);
        if (delta < 0) return new(absolute, DueTone.Overdue);
        return delta switch
        {
            0 => new("Today", DueTone.Today),
            1 => new("Tomorrow", DueTone.Tomorrow),
            >= 2 and <= 6 => new(WeekdayName(day), DueTone.ThisWeek),
            _ => new(absolute, DueTone.Later),
        };
    }

    /// <summary>True when the task is open, an ordinary task and due before today.</summary>
    public static bool IsOverdue(JsonObject task, DateOnly today)
        => !Row.Completed(task) && Row.MayComplete(task) && Row.Due(task) is { } d && d < today;

    /// <summary>The estimate as "45 min", "2 h" or "1 h 30 min".</summary>
    public static string Estimate(int minutes)
        => minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min";

    /// <summary>The next day with the given Gregorian weekday (Sunday = 1), optionally today itself.</summary>
    public static DateOnly DayForWeekday(int weekday, DateOnly reference, bool includingToday)
    {
        var current = Civil.Weekday(reference) + 1;
        if (includingToday && current == weekday) return reference;
        var delta = (weekday - current + 7) % 7;
        return Civil.AddDays(reference, delta == 0 ? 7 : delta) ?? reference;
    }
}
