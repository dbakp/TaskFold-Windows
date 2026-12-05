using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Pure edits of a task's repeat rule, mirroring the Mac "RecurrenceFields" editor. Every method returns the
/// fields to PATCH onto the task (<c>is_recurring</c>, <c>recurrence_pattern</c>, <c>recurrence_end_date</c> cleared so the
/// pattern's own <c>endDate</c> is the single source) so a UI can pass them straight to <c>TaskActions.PatchAsync</c>.
/// </summary>
public static class RecurrenceEditor
{
    static readonly string[] DayKeys = ["daysOfWeek", "weekday", "weekdayOrdinal", "dayOfMonth", "daysOfMonth", "monthOfYear"];

    /// <summary>The rule a task gets when repeat is switched on.</summary>
    public static JsonObject DefaultRule() => new() { ["type"] = "daily", ["interval"] = 1 };

    /// <summary>The unit word for a rule: day, week, month or year (plural when the interval is above one).</summary>
    public static string Unit(JsonObject rule)
    {
        var singular = rule.StrOr("type") switch { "weekly" => "week", "monthly" => "month", "yearly" => "year", _ => "day" };
        return Interval(rule) > 1 ? singular + "s" : singular;
    }

    /// <summary>The interval, at least 1.</summary>
    public static int Interval(JsonObject rule) => Math.Max(1, Recurrence.Number(rule["interval"], 1, 10000) ?? 1);

    static JsonObject Result(JsonObject rule, bool recurring = true)
        => new() { ["is_recurring"] = recurring, ["recurrence_pattern"] = rule.Clone(), ["recurrence_end_date"] = null };

    static JsonObject Set(JsonObject rule, params (string Key, JsonNode? Value)[] values)
    {
        var copy = rule.Clone();
        foreach (var (key, value) in values) { if (value is null) copy.Remove(key); else copy[key] = value; }
        return copy;
    }

    static JsonObject Without(JsonObject rule, params string[] keys)
    {
        var copy = rule.Clone();
        foreach (var key in keys) copy.Remove(key);
        return copy;
    }

    /// <summary>Switches repeat on: keeps an existing rule, otherwise starts daily; a task with no date gets <paramref name="today"/>.</summary>
    public static JsonObject Enable(JsonObject task, DateOnly today)
    {
        var rule = Recurrence.Effective(task);
        if (rule.StrOr("type").Length == 0) rule = DefaultRule();
        var fields = Result(rule);
        if (task.StrOr("due_date").Length == 0) fields["due_date"] = Wire.Day(today);
        return fields;
    }

    /// <summary>Switches repeat off. The rule is kept so switching back on restores it.</summary>
    public static JsonObject Disable(JsonObject task) => new() { ["is_recurring"] = false };

    /// <summary>The frequency changed; day fields that no longer apply are dropped and monthly/yearly anchor to <paramref name="due"/>.</summary>
    public static JsonObject SetType(JsonObject rule, string type, DateOnly due)
    {
        var next = Without(rule, DayKeys);
        next["type"] = type;
        var fromCompletion = Row.FlagOf(rule["fromCompletion"]);
        if ((type == "monthly" || type == "yearly") && !fromCompletion) next["dayOfMonth"] = due.Day;
        if (type == "yearly" && !fromCompletion) next["monthOfYear"] = due.Month;
        return Result(next);
    }

    /// <summary>Every N units (1 to 365 as the Mac stepper allows).</summary>
    public static JsonObject SetInterval(JsonObject rule, int interval) => Result(Set(rule, ("interval", (JsonNode)Math.Clamp(interval, 1, 365))));

    /// <summary>"Repeat from completion" on or off.</summary>
    public static JsonObject SetFromCompletion(JsonObject rule, bool on) => Result(Set(rule, ("fromCompletion", (JsonNode)on)));

    /// <summary>True when a from-completion monthly or yearly rule follows the completion's own calendar day.</summary>
    public static bool FollowsCompletionDay(JsonObject rule)
        => Row.FlagOf(rule["fromCompletion"]) && rule.IsNull("dayOfMonth") && rule.IsNull("monthOfYear") && rule.IsNull("weekdayOrdinal") && rule.IsNull("daysOfMonth");

    /// <summary>"Use completion calendar day": off pins the rule to the planned day.</summary>
    public static JsonObject SetFollowsCompletionDay(JsonObject rule, bool follows, DateOnly due)
    {
        var next = Without(rule, "weekday", "weekdayOrdinal", "dayOfMonth", "daysOfMonth", "monthOfYear");
        if (!follows)
        {
            next["dayOfMonth"] = due.Day;
            if (rule.StrOr("type") == "yearly") next["monthOfYear"] = due.Month;
        }
        return Result(next);
    }

    /// <summary>A weekday ticked or cleared on a weekly rule (0 = Sunday).</summary>
    public static JsonObject ToggleWeekday(JsonObject rule, int day, bool on)
    {
        var days = Row.ListOf(rule["daysOfWeek"]).Select(d => Recurrence.Number(d, 0, 6)).Where(n => n is not null).Select(n => n!.Value).Where(n => n != day).ToList();
        if (on) days.Add(day);
        days.Sort();
        var array = new JsonArray();
        foreach (var d in days) array.Add(d);
        return Result(days.Count == 0 ? Without(rule, "daysOfWeek") : Set(rule, ("daysOfWeek", array)));
    }

    /// <summary>The weekdays chosen on a rule.</summary>
    public static HashSet<int> Weekdays(JsonObject rule)
        => Row.ListOf(rule["daysOfWeek"]).Select(d => Recurrence.Number(d, 0, 6)).Where(n => n is not null).Select(n => n!.Value).ToHashSet();

    /// <summary>"day", "dates" or "weekday": how a monthly rule picks its day.</summary>
    public static string MonthlyMode(JsonObject rule) => !rule.IsNull("daysOfMonth") ? "dates" : !rule.IsNull("weekdayOrdinal") ? "weekday" : "day";

    /// <summary>Switches how a monthly rule picks its day, seeding from the current choice or the planned day.</summary>
    public static JsonObject SetMonthlyMode(JsonObject rule, string mode, DateOnly due)
    {
        var current = Recurrence.Number(rule["dayOfMonth"], 1, 31);
        var smallest = Row.ListOf(rule["daysOfMonth"]).Select(d => Recurrence.Number(d, 1, 31)).Where(n => n is not null).Select(n => n!.Value).DefaultIfEmpty(0).Min();
        var next = Without(rule, "dayOfMonth", "daysOfMonth", "weekday", "weekdayOrdinal", "daysOfWeek", "monthOfYear");
        switch (mode)
        {
            case "dates": next["daysOfMonth"] = new JsonArray(current ?? due.Day); break;
            case "weekday": next["weekdayOrdinal"] = 1; next["weekday"] = (int)due.DayOfWeek; break;
            default: next["dayOfMonth"] = smallest > 0 ? smallest : due.Day; break;
        }
        return Result(next);
    }

    /// <summary>The chosen dates of a "Multiple dates" rule; never empty.</summary>
    public static JsonObject SetMonthDates(JsonObject rule, IEnumerable<int> days)
    {
        var list = days.Where(d => d is >= 1 and <= 31).Distinct().OrderBy(d => d).ToList();
        if (list.Count == 0) return Result(rule);
        var array = new JsonArray();
        foreach (var d in list) array.Add(d);
        return Result(Set(rule, ("daysOfMonth", array)));
    }

    /// <summary>The day of month of a single-day monthly or yearly rule.</summary>
    public static JsonObject SetDayOfMonth(JsonObject rule, int day) => Result(Set(rule, ("dayOfMonth", (JsonNode)Math.Clamp(day, 1, 31))));

    /// <summary>The month of a yearly rule.</summary>
    public static JsonObject SetMonth(JsonObject rule, int month) => Result(Set(rule, ("monthOfYear", (JsonNode)Math.Clamp(month, 1, 12))));

    /// <summary>"First", "Second"... "Last" (ordinal 1 to 5, or -1) of a "Weekday of month" rule.</summary>
    public static JsonObject SetOrdinal(JsonObject rule, int ordinal) => Result(Set(rule, ("weekdayOrdinal", (JsonNode)(Recurrence.Ordinals.ContainsKey(ordinal) ? ordinal : 1))));

    /// <summary>The weekday (0 = Sunday) of a "Weekday of month" rule.</summary>
    public static JsonObject SetWeekday(JsonObject rule, int weekday) => Result(Set(rule, ("weekday", (JsonNode)Math.Clamp(weekday, 0, 6))));

    /// <summary>An inclusive end day (yyyy-MM-dd), or null for no end.</summary>
    public static JsonObject SetEnd(JsonObject rule, DateOnly? end) => Result(Set(rule, ("endDate", end is { } d ? (JsonNode)Wire.Day(d) : null)));

    /// <summary>An occurrence limit (including this task), or null for none.</summary>
    public static JsonObject SetCount(JsonObject rule, int? count) => Result(Set(rule, ("count", count is { } c ? (JsonNode)Math.Max(1, c) : null)));

    /// <summary>The summary line and upcoming dates for the editor; empty dates mean "no next occurrence".</summary>
    public static (string Summary, bool Valid, List<DateOnly> Upcoming) Reading(JsonObject task, DateOnly today, int limit = 5)
    {
        var rule = Recurrence.Effective(task);
        var valid = Recurrence.Valid(rule);
        var upcoming = valid ? Recurrence.Preview(task, today, limit) : new List<DateOnly>();
        return (Recurrence.Summary(rule), valid, upcoming);
    }
}
