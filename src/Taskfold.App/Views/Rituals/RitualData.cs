using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Rituals;

/// <summary>Readings and writes the ritual screens share. Every write goes through <see cref="TaskActions"/>.</summary>
static class RitualData
{
    public static AppHost Host => AppHost.Current;
    public static TaskActions Actions => TaskActions.Current;
    public static string Account => Host.UserId;
    public static TimeZoneInfo Zone => Host.Zone;
    public static DateOnly Today => Host.Today;
    public static string TodayKey => Civil.Key(Today);
    public static DateTimeOffset Now => DateTimeOffset.Now;

    /// <summary>Settable by previews so a capture does not depend on the weekday or the clock.</summary>
    public static Func<DateTimeOffset>? Clock { get; set; }
    public static DateTimeOffset Instant => Clock?.Invoke() ?? Now;

    public static IReadOnlyList<JsonObject> Tasks => Host.Rows("tasks");
    public static IReadOnlyList<JsonObject> Rows(string table) => Host.Rows(table);
    /// <summary>The calendar events the planning rituals see: today and the next seven days, after the Mac's rules (see <see cref="CalendarServices"/>).</summary>
    public static IReadOnlyList<PlannerEvent> Events => CalendarServices.Hub.CapacityWindow(Today, Zone);

    /// <summary>Working hours from <c>view_preferences.planner</c>; the 9 to 17 weekday default when nothing is stored, null when unreadable.</summary>
    public static WorkingHours? Hours
    {
        get
        {
            var document = Host.Find("view_preferences", "planner")?["working_hours"];
            if (document is null) return new WorkingHours();
            try { return WorkingHours.FromDocument(document); } catch (PlannerFailure) { return null; }
        }
    }

    public static RescheduleWorkingHours RescheduleHours
    {
        get { var h = Hours ?? new WorkingHours(); return new RescheduleWorkingHours(h.Start, h.End, h.Weekdays); }
    }

    public static PlanningState Planning_ => Taskfold.Core.Planning.State(Rows("view_orders"), Account, TodayKey);
    public static HashSet<string> EveningIds => Planning_.Evening.ToHashSet();
    public static DayPlanState PlanState => DayPlan.State(Rows("view_orders"), Account, TodayKey);

    public static bool Editable(JsonObject task) => string.Equals(task.StrOr("user_id"), Account, StringComparison.OrdinalIgnoreCase) || task.StrOr("user_id").Length == 0;

    /// <summary>Today's open work, priority bands first.</summary>
    public static List<JsonObject> DayTasks() => DayPlan.Prioritised(DayPlan.TodayTasks(Tasks, TodayKey, Zone));

    /// <summary>The triage queue: overdue and open work due today (or over the next seven days for the week review), in list order.</summary>
    public static List<JsonObject> TriageQueue(bool week)
    {
        var last = Civil.Key(Civil.AddDays(Today, week ? 6 : 0) ?? Today);
        var open = Tasks.Where(t => Planning.Eligible(t) && Editable(t) && TaskPlanner.PlannedDay(t, Zone) is { Length: > 0 }).ToList();
        string Day(JsonObject t) => TaskPlanner.PlannedDay(t, Zone);
        var overdue = open.Where(t => string.CompareOrdinal(Day(t), TodayKey) < 0).OrderBy(Day, StringComparer.Ordinal).ToList();
        var coming = open.Where(t => string.CompareOrdinal(Day(t), TodayKey) >= 0 && string.CompareOrdinal(Day(t), last) <= 0)
            .Select((t, i) => (t, i)).OrderBy(x => Day(x.t), StringComparer.Ordinal).ThenBy(x => Row.Priority(x.t)).ThenBy(x => x.i).Select(x => x.t).ToList();
        return overdue.Concat(coming).ToList();
    }

    public static JsonObject? Live(string id) => Host.Find("tasks", id);

    public static JsonObject? Project(string? id) => string.IsNullOrEmpty(id) ? null : Host.Find("projects", id);

    public static bool CanEvening(JsonObject task)
        => Planning.Eligible(task) && TaskPlanner.PlannedDay(task, Zone) is { Length: > 0 } day && string.CompareOrdinal(day, TodayKey) <= 0;

    public static bool CanSomeday(JsonObject task) => Planning.Eligible(task) && !Planning.IsRepeating(task);

    // ---- Writes ----

    /// <summary>Queues edits as one undoable action.</summary>
    public static Task<bool> RunAsync(IEnumerable<RowEdit> edits, string label)
    {
        var list = edits.ToList();
        return Actions.RunAsync(list, label, Inverse(list));
    }

    /// <summary>Queues edits that are not an undoable decision (markers: planned, shut down, reviewed).</summary>
    public static Task<bool> QuietAsync(IEnumerable<RowEdit> edits) => Actions.RunAsync(edits.ToList());

    public static List<RowEdit> Inverse(IEnumerable<RowEdit> edits)
    {
        var inverse = new List<RowEdit>();
        foreach (var edit in edits.Reverse())
        {
            if (edit.Method == Mutation.Patch && edit.Before is { } before)
            {
                var fields = new JsonObject();
                foreach (var (key, _) in edit.Fields) fields[key] = before[key]?.DeepClone();
                var back = RowEdit.Patch(edit.After ?? before, fields);
                back.Table = edit.Table;
                inverse.Add(back);
            }
            else if (edit.Method == Mutation.Post && (edit.After ?? edit.Fields) is { } created)
            {
                var back = RowEdit.Delete(created); back.Table = edit.Table; inverse.Add(back);
            }
            else if (edit.Method == Mutation.Delete && edit.Before is { } gone)
            {
                var back = RowEdit.Insert(gone.Clone()); back.Table = edit.Table; inverse.Add(back);
            }
        }
        return inverse;
    }

    public static Task<bool> ToEvening(IEnumerable<JsonObject> tasks)
        => RunAsync(Planning.MoveToEvening(tasks.Select(t => t.Id()).ToList(), Tasks, Rows("view_orders"), Account, TodayKey, Zone), "Move to This Evening");

    public static Task<bool> ToSomeday(IEnumerable<JsonObject> tasks)
        => RunAsync(Planning.MoveToSomeday(tasks.Select(t => t.Id()).ToList(), Tasks, Rows("view_orders"), Account, TodayKey, Zone), "Move to Someday");

    /// <summary>Moves tasks to a day, keeping each one's time of day.</summary>
    public static Task<bool> ToDay(IEnumerable<JsonObject> tasks, DateOnly day, string label)
    {
        var key = Civil.Key(day);
        var edits = new List<RowEdit>();
        foreach (var task in tasks)
        {
            var fields = SmartReschedule.DayFields(task, key, Zone);
            if (fields.Count == 0) continue;
            edits.Add(PatchEdit(task, fields));
        }
        return RunAsync(edits, label);
    }

    /// <summary>A patch with the stored schedule recomputed (scheduled_at) like every other date write.</summary>
    public static RowEdit PatchEdit(JsonObject task, JsonObject fields)
    {
        var merged = fields.Clone();
        if (fields.ContainsKey("due_date") || fields.ContainsKey("due_time") || fields.ContainsKey("duration_minutes"))
            foreach (var (k, v) in TaskPlanning.Fields(fields.Clone(), task, Zone)) merged[k] = v?.DeepClone();
        return RowEdit.Patch(task, merged);
    }

    public static Task<bool> SetEstimate(JsonObject task, int minutes)
        => RunAsync([RowEdit.Patch(task, DayPlan.EstimateFields(minutes))], "Set Estimate");

    // ---- Words ----

    public static string DayTitle(DateOnly day)
    {
        var name = $"{DueDateDisplay.WeekdayName(day)} {day.Day} {day.ToString("MMM", System.Globalization.CultureInfo.InvariantCulture)}";
        if (day == Today) return "Today, " + name;
        if (day == Today.AddDays(1)) return "Tomorrow, " + name;
        return name;
    }

    public static string ShortDay(string key)
        => Civil.Parse(key) is { } d ? $"{DueDateDisplay.WeekdayName(d)[..3]} {d.Day} {d.ToString("MMM", System.Globalization.CultureInfo.InvariantCulture)}" : key;

    public static string Clock12(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, Zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}
