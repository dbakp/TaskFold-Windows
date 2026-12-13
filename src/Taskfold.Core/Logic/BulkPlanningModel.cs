using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// What the Edit deadlines / Edit estimates dialog shows for a selection: the starting choice, how many tasks a choice would
/// change, each task's current value and the strip text after saving. Pure; the dialog only draws it.
/// </summary>
public static class BulkPlanningModel
{
    /// <summary>The estimate presets next to the minutes field.</summary>
    public static readonly IReadOnlyList<int> EstimatePresets = new[] { 15, 25, 30, 60 };

    /// <summary>The minutes the dialog starts with when no selected task decides it.</summary>
    public const int DefaultMinutes = 25;

    /// <summary>How many of <paramref name="tasks"/> carry a value that differs from <paramref name="fields"/>.</summary>
    public static int ChangedCount(IEnumerable<JsonObject> tasks, JsonObject fields)
        => tasks.Count(task => fields.Any(f => !Row.Eq(task.TryGetPropertyValue(f.Key, out var v) ? v : null, f.Value)));

    /// <summary>The tasks a choice would change (only these are written).</summary>
    public static List<JsonObject> Changing(IEnumerable<JsonObject> tasks, JsonObject fields)
        => tasks.Where(task => fields.Any(f => !Row.Eq(task.TryGetPropertyValue(f.Key, out var v) ? v : null, f.Value))).ToList();

    /// <summary>The deadline day all tasks share (a date to start the picker on), or null when they differ or have none.</summary>
    public static DateOnly? SharedDeadline(IReadOnlyList<JsonObject> tasks)
    {
        if (tasks.Count == 0) return null;
        var first = tasks[0].StrOr("deadline_date");
        if (first.Length == 0 || tasks.Any(t => t.StrOr("deadline_date") != first)) return null;
        return Civil.Parse(first);
    }

    /// <summary>The whole-minute estimate all tasks share (1..10080), or null when they differ, have none or hold a value to review.</summary>
    public static int? SharedMinutes(IReadOnlyList<JsonObject> tasks)
    {
        if (tasks.Count == 0) return null;
        var first = Minutes(tasks[0]);
        if (first is null) return null;
        return tasks.All(t => Minutes(t) == first) ? first : null;
    }

    /// <summary>A stored estimate when it is a whole number of minutes from 1 to 10,080.</summary>
    public static int? Minutes(JsonObject task)
    {
        if (!task.TryGetPropertyValue("duration_minutes", out var node) || node is not JsonValue v) return null;
        double d;
        if (v.TryGetValue<double>(out var asDouble)) d = asDouble;
        else if (v.TryGetValue<long>(out var asLong)) d = asLong;
        else if (v.TryGetValue<int>(out var asInt)) d = asInt;
        else return null;
        return d >= 1 && d <= 10080 && d == Math.Floor(d) ? (int)d : null;
    }

    /// <summary>One task's current value as the dialog lists it ("No deadline", "Deadline · 12 Nov 2026", "Estimate · 30m", "No estimate").</summary>
    public static string CurrentValue(JsonObject task, BulkPlanningField field)
    {
        if (field == BulkPlanningField.Deadline)
        {
            var day = task.StrOr("deadline_date");
            return day.Length > 0 && Civil.Parse(day) is { } d ? "Deadline · " + Short(d) : "No deadline";
        }
        if (Minutes(task) is { } m) return "Estimate · " + TimeFormat.Duration(m);
        return task.TryGetPropertyValue("duration_minutes", out var n) && n is not null ? "Estimate needs review" : "No estimate";
    }

    /// <summary>The planned date of a task, as the deadline list shows it beneath the deadline ("Planned · 12 Nov 2026 · 09:30" or "No planned date").</summary>
    public static string Planned(JsonObject task)
    {
        var day = task.StrOr("due_date");
        if (day.Length >= 10 && Civil.Parse(day[..10]) is { } d)
        {
            var time = task.StrOr("due_time");
            return "Planned · " + Short(d) + (time.Length >= 5 ? " · " + time[..5] : "");
        }
        return "No planned date";
    }

    /// <summary>The line under the choice: how many tasks change.</summary>
    public static string ChangeSummary(int changed, int total, bool valid)
        => valid && changed == 0 ? "The selected tasks already match this choice." : changed + " of " + total + (total == 1 ? " task" : " tasks") + " will change.";

    /// <summary>The footnote under the choice.</summary>
    public static string Footnote(BulkPlanningField field)
        => field == BulkPlanningField.Deadline
            ? "A deadline is when work must be finished. Planned dates, times, estimates and reminders stay in place."
            : "An estimate is how long the task may take. Planned dates, deadlines and reminders stay in place.";

    /// <summary>The label of the undoable step and the strip text.</summary>
    public static string Label(BulkPlanningField field, bool clearing)
        => field == BulkPlanningField.Deadline ? (clearing ? "Deadlines cleared" : "Deadlines set") : (clearing ? "Estimates cleared" : "Estimates updated");

    /// <summary>Why a minutes entry is not accepted, or null when it is.</summary>
    public static string? MinutesProblem(string minutes)
    {
        try { BulkPlanningField.Estimate.Fields(null, minutes, false); return null; }
        catch (PlannerFailure e) { return e.Message; }
    }

    static string Short(DateOnly d) => d.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
}
