using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The writes and the message of planning tasks into the ring or fixing an overbooked day.</summary>
public sealed record RingPlan(List<RowEdit> Edits, string Toast, string FirstId);

/// <summary>
/// "Plan Into the Ring" and "Fix it…" on Today's header (Swift <c>Workspace.planIntoToday</c>, <c>ringPlannable</c>,
/// <c>fixOverbooked</c>). The figures themselves come from <see cref="DayPlan"/>; this is the part that turns a drop or a click into writes.
/// </summary>
public static class RingPlanning
{
    /// <summary>The dragged tasks that can still be planned for today (open, ordinary, not already planned today), in the order given.</summary>
    public static List<JsonObject> Plannable(IEnumerable<string> ids, IReadOnlyList<JsonObject> tasks, DateOnly today, TimeZoneInfo zone)
    {
        var key = TaskPlanner.DayKey(today);
        var byId = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in tasks) byId.TryAdd(task.Id(), task);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return ids.Where(seen.Add).Select(id => byId.GetValueOrDefault(id)).Where(t => t is not null && Planning.Eligible(t) && TaskPlanner.PlannedDay(t, zone) != key).Select(t => t!).ToList();
    }

    /// <summary>What a task held over the ring previews: its estimate (the sum for several) joins the ring as a ghost segment. Null when nothing can be planned.</summary>
    public static RingDropPreview? Preview(TodayRing ring, IReadOnlyList<JsonObject> plannable)
    {
        if (plannable.Count == 0) return null;
        var minutes = plannable.Sum(t => Row.DurationMinutes(t) ?? 0);
        return DayPlan.DropPreview(ring, plannable[0].Id(), plannable[0].StrOr("project_id"), minutes > 0 ? minutes : null);
    }

    /// <summary>Plans the tasks for today (a drop on the ring, a click in the tray). Null when none of them can be planned.</summary>
    public static RingPlan? PlanIntoToday(IEnumerable<string> ids, IReadOnlyList<JsonObject> tasks, DateOnly today, TimeZoneInfo zone)
    {
        var plannable = Plannable(ids, tasks, today, zone);
        if (plannable.Count == 0) return null;
        var day = TaskPlanner.DayKey(today);
        var edits = new List<RowEdit>();
        foreach (var task in plannable)
        {
            var fields = TaskPlanner.DayFields(task, day, zone);
            if (fields.Count > 0) edits.Add(RowEdit.Patch(task, fields));
        }
        if (edits.Count == 0) return null;
        var first = plannable[0];
        var toast = plannable.Count == 1 ? DayPlan.PlannedToast(Row.Title(first), Row.DurationMinutes(first)) : $"Planned {plannable.Count} tasks for today";
        return new RingPlan(edits, toast, first.Id());
    }

    /// <summary>"Fix it…": the suggested tasks move to tomorrow in one step. Null when there is nothing to move.</summary>
    public static RingPlan? FixOverbooked(IReadOnlyList<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (tasks.Count == 0) return null;
        var edits = new List<RowEdit>();
        foreach (var task in tasks)
        {
            var fields = TaskPlanner.TomorrowFields(task, now, zone);
            if (fields.Count > 0) edits.Add(RowEdit.Patch(task, fields));
        }
        return edits.Count == 0 ? null : new RingPlan(edits, DayPlan.OverflowFixToast(tasks), tasks[0].Id());
    }

    /// <summary>The tasks "Fix it…" would move for today's ring (empty when the day is not over).</summary>
    public static List<JsonObject> Fix(IEnumerable<JsonObject> tasks, TodayRing ring, DateOnly today, TimeZoneInfo zone) => DayPlan.OverflowFix(tasks, ring, today, zone);
}

/// <summary>Reordering the flat lists of the sidebar (favorites, filters) by drag.</summary>
public static class SidebarOrder
{
    /// <summary>
    /// The ids after dropping <paramref name="id"/> in front of <paramref name="before"/> (null: at the end). Unchanged when it is
    /// dropped on itself.
    /// </summary>
    public static List<string> Moved(IReadOnlyList<string> ids, string id, string? before)
    {
        var list = ids.ToList();
        if (!list.Contains(id) || (before is not null && !list.Contains(before))) throw new StaleListException();
        if (before == id) return list;
        list.Remove(id);
        var at = before is null ? -1 : list.IndexOf(before);
        list.Insert(at >= 0 ? at : list.Count, id);
        return list;
    }

    /// <summary>Where a pointer over <paramref name="hovered"/> drops <paramref name="dragged"/>: in front of it (upper half) or in front of its successor.</summary>
    public static string? DropBefore(IReadOnlyList<string> ids, string dragged, string hovered, bool upperHalf)
    {
        if (hovered == dragged) return dragged;
        if (upperHalf) return hovered;
        var index = ids.ToList().IndexOf(hovered);
        return ids.Skip(index + 1).FirstOrDefault(i => i != dragged);
    }
}
