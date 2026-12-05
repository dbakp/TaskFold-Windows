using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Where a dragged task lands: an order key (a planner day <c>yyyy-MM-dd</c>, <c>group:project:section</c>, <c>scope:…</c>,
/// <c>overdue:…</c> or <see cref="TaskLists.EveningKey"/>) and the task it goes in front of (<c>null</c> is the end of the list).
/// Swift <c>DragSlot</c>.
/// </summary>
public sealed record DropSlot(string Key, string? Before);

/// <summary>What an order key stands for.</summary>
public enum DropKeyKind
{
    /// <summary>A planner day: a drop also moves the task to that day.</summary>
    Day,
    /// <summary>This Evening on Today: a drop plans the task for the evening without touching its date.</summary>
    Evening,
    /// <summary>A project section: a drop also moves the task into that project and section.</summary>
    Group,
    /// <summary>The Overdue group: only reordering inside it.</summary>
    Overdue,
    /// <summary>Any other hand-ordered list (Inbox, a label, one group of a filter): only reordering inside it.</summary>
    Scope,
}

/// <summary>The writes of one drop, ready for <c>TaskActions.RunAsync</c>. An empty plan means nothing changes (or <see cref="Error"/> says why).</summary>
public sealed record DropPlan(List<RowEdit> Edits, string Label, string? Error = null)
{
    /// <summary>True when there is nothing to write.</summary>
    public bool IsEmpty => Edits.Count == 0;
    /// <summary>An empty plan, optionally with the reason.</summary>
    public static DropPlan None(string? error = null) => new(new List<RowEdit>(), "", error);
}

/// <summary>Everything <see cref="TaskDrops.Plan"/> needs: the dragged ids in list order, the slot, and the rows as they are now.</summary>
public sealed class DropRequest
{
    /// <summary>Dragged task ids, in the order they appear in the list.</summary>
    public IReadOnlyList<string> Ids { get; init; } = [];
    /// <summary>The landing slot.</summary>
    public DropSlot Slot { get; init; } = new("", null);
    /// <summary>All task rows.</summary>
    public IReadOnlyList<JsonObject> Tasks { get; init; } = [];
    /// <summary><c>view_orders</c> rows.</summary>
    public IReadOnlyList<JsonObject> ViewOrders { get; init; } = [];
    /// <summary>The ids shown in each list (by order key, top-level rows in display order). Lists that are not shown fall back to the stored order.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Visible { get; init; } = new Dictionary<string, IReadOnlyList<string>>();
    /// <summary>The signed-in account id.</summary>
    public string Account { get; init; } = "";
    /// <summary>Today's day key.</summary>
    public string Today { get; init; } = "";
    /// <summary>The display time zone.</summary>
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Utc;
}

/// <summary>
/// The arithmetic of dragging tasks (Swift <c>Workspace.move(_:to:)</c>, <c>DragCoordinator</c> and the sidebar drop targets):
/// which slot a pointer position means, how a slot snaps into the task's priority band, and what a drop writes. The views only
/// translate pointer positions into these calls.
/// </summary>
public static class TaskDrops
{
    /// <summary>The kind of list an order key names.</summary>
    public static DropKeyKind KindOf(string key)
    {
        if (key == TaskLists.EveningKey) return DropKeyKind.Evening;
        if (key.StartsWith(ViewOrderKeys.GroupPrefix, StringComparison.Ordinal)) return DropKeyKind.Group;
        if (key.StartsWith("overdue:", StringComparison.Ordinal)) return DropKeyKind.Overdue;
        if (ViewOrderKeys.Classify(key).Kind == ViewOrderKind.ManualDay) return DropKeyKind.Day;
        return DropKeyKind.Scope;
    }

    /// <summary>Whether a task from the list <paramref name="source"/> may be dropped into the list <paramref name="destination"/>.</summary>
    public static bool Accepts(string destination, string source)
        => destination.Length > 0 && (destination == source || KindOf(destination) is DropKeyKind.Day or DropKeyKind.Evening or DropKeyKind.Group);

    // ---- Where the pointer means ----

    /// <summary>The first id after <paramref name="id"/> in <paramref name="list"/> that is not being dragged; null at the end.</summary>
    public static string? Successor(IReadOnlyList<string> list, string id, ISet<string> dragged)
    {
        var index = IndexOf(list, id);
        if (index < 0) return null;
        for (var next = index + 1; next < list.Count; next++)
            if (!dragged.Contains(list[next])) return list[next];
        return null;
    }

    static int IndexOf(IReadOnlyList<string> list, string id)
    {
        for (var i = 0; i < list.Count; i++) if (string.Equals(list[i], id, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>The slot for a pointer over a row: the upper half is "before this row", the lower half "before its successor".</summary>
    public static DropSlot? SlotOverRow(string key, IReadOnlyList<string> list, string rowId, bool upperHalf, ISet<string> dragged)
    {
        if (dragged.Contains(rowId) || IndexOf(list, rowId) < 0) return null;
        return new DropSlot(key, upperHalf ? rowId : Successor(list, rowId, dragged));
    }

    /// <summary>The slot "at the end of the list" (a header, the empty space under the last row).</summary>
    public static DropSlot AtEnd(string key) => new(key, null);

    /// <summary>
    /// Snaps a slot into the dragged task's priority band (a slot among other priorities lands at the end of the task's own band)
    /// and says why when it moved. <paramref name="members"/> are the list's ids with their priorities.
    /// </summary>
    public static (DropSlot Slot, string? Hint) Constrain(DropSlot slot, IReadOnlyList<string> members, IReadOnlyDictionary<string, int> priorities, ISet<string> dragged, int priority)
    {
        // This Evening is ordered by hand, not by priority band.
        if (slot.Key == TaskLists.EveningKey) return (slot, null);
        var rows = members.Where(id => !dragged.Contains(id))
            .Select(id => new JsonObject { ["id"] = id, ["priority"] = Row.Num(priorities.TryGetValue(id, out var p) ? p : 4) }).ToList();
        var before = DayPlacement.Constrained(slot.Before, priority, rows);
        var moved = !string.Equals(before, slot.Before, StringComparison.Ordinal);
        return (slot with { Before = before }, moved ? $"Stays with P{priority}" : null);
    }

    // ---- The write ----

    static JsonObject Merge(JsonObject row, JsonObject fields)
    {
        var copy = row.Clone();
        foreach (var (key, value) in fields) copy[key] = value?.DeepClone();
        return copy;
    }

    /// <summary>
    /// What dropping tasks at a slot writes. Days change the due date and the day's order; a project section changes project and
    /// section and the section's order; every other list only re-ranks. A drop stays inside the task's priority band and is one
    /// undoable commit. A task dropped on a day also leaves This Evening.
    /// </summary>
    public static DropPlan Plan(DropRequest request)
    {
        var slot = request.Slot;
        var kind = KindOf(slot.Key);
        var byId = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        foreach (var task in request.Tasks) byId.TryAdd(task.Id(), task);
        try
        {
            return kind == DropKeyKind.Evening ? PlanEvening(request, byId) : PlanOrder(request, kind, byId);
        }
        catch (PlannerFailure e) { return DropPlan.None(e.Message); }
        catch (TaskTreeException e) { return DropPlan.None(e.Message); }
    }

    static DropPlan PlanEvening(DropRequest r, Dictionary<string, JsonObject> byId)
    {
        var movable = r.Ids.Where(id => byId.TryGetValue(id, out var t) && !Row.Completed(t) && !string.Equals(id, r.Slot.Before, StringComparison.OrdinalIgnoreCase)).ToList();
        if (movable.Count == 0) return DropPlan.None();
        var edits = Planning.MoveToEvening(movable, r.Tasks.ToList(), r.ViewOrders.ToList(), r.Account, r.Today, r.Zone, r.Slot.Before);
        return new DropPlan(edits, movable.Count == 1 ? "Moved to This Evening" : $"Moved {movable.Count} tasks to This Evening");
    }

    static List<string> StoredOrder(DropRequest r, string key) => ViewOrderKeys.ReadIds(r.ViewOrders.FirstOrDefault(v => v.Id() == key));

    static DropPlan PlanOrder(DropRequest r, DropKeyKind kind, Dictionary<string, JsonObject> byId)
    {
        var key = r.Slot.Key;
        var working = new Dictionary<string, JsonObject>(byId, StringComparer.OrdinalIgnoreCase);
        var order = StoredOrder(r, key);
        var edits = new List<RowEdit>();
        var movedIds = new List<string>();
        var fieldChanges = false;
        var before = r.Slot.Before;

        foreach (var id in r.Ids)
        {
            if (!working.TryGetValue(id, out var current) || Row.Completed(current) || string.Equals(id, before, StringComparison.OrdinalIgnoreCase)) continue;
            // Only the Overdue group and plain lists refuse a task from elsewhere (it would never show up there).
            if (kind is DropKeyKind.Overdue or DropKeyKind.Scope && !(r.Visible.TryGetValue(key, out var shown) && shown.Contains(id, StringComparer.OrdinalIgnoreCase)) && !order.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;

            List<JsonObject> members;
            if (kind == DropKeyKind.Day)
                members = working.Values.Where(t => !Row.Completed(t) && TaskPlanner.PlannedDay(t, r.Zone) == key).ToList();
            else
            {
                var visible = r.Visible.TryGetValue(key, out var v) ? v : [];
                var known = new HashSet<string>(visible, StringComparer.OrdinalIgnoreCase);
                var all = visible.Concat(order.Where(o => !known.Contains(o)));
                members = all.Select(i => working.GetValueOrDefault(i)).Where(t => t is not null).Select(t => t!).ToList();
            }
            var destination = DayPlacement.Arranged(members, order);
            var others = destination.Where(t => !string.Equals(t.Id(), current.Id(), StringComparison.OrdinalIgnoreCase)).ToList();
            var anchor = DayPlacement.Constrained(before, Row.Priority(current), others);

            var ids = others.Select(t => t.Id()).ToList();
            var at = anchor is null ? -1 : ids.FindIndex(i => string.Equals(i, anchor, StringComparison.OrdinalIgnoreCase));
            ids.Insert(at >= 0 ? at : ids.Count, current.Id());

            if (kind == DropKeyKind.Day)
            {
                var fields = TaskPlanner.DayFields(current, key, r.Zone);
                if (fields.Count > 0)
                {
                    edits.Add(RowEdit.Patch(current, fields));
                    working[current.Id()] = Merge(current, fields);
                    fieldChanges = true;
                }
            }
            else if (kind == DropKeyKind.Group && ViewOrderKeys.ParseGroup(key) is { } group)
            {
                var section = group.Section == "none" ? "" : group.Section;
                if (current.StrOr("project_id") != group.Project || current.StrOr("section_id") != section)
                {
                    var tree = new TaskTree(working.Values.ToList());
                    var treeEdits = tree.MoveToProject(current.Id(), group.Project, section.Length == 0 ? null : section);
                    var rows = TaskTree.Edits(treeEdits, working.Values.ToList());
                    edits.AddRange(rows);
                    foreach (var edit in rows) if (working.TryGetValue(edit.RecordId, out var row)) working[edit.RecordId] = Merge(row, edit.Fields);
                    fieldChanges = true;
                }
            }
            order = ids;
            movedIds.Add(current.Id());
        }
        if (movedIds.Count == 0) return DropPlan.None();

        var stored = StoredOrder(r, key);
        if (!stored.SequenceEqual(order) && !(stored.Count == 0 && !fieldChanges && IsSameAsDisplayed(r, key, order)))
            edits.Add(ViewOrderKeys.Upsert(key, order, r.ViewOrders.ToList(), r.Account));

        if (kind == DropKeyKind.Day)
        {
            var state = Planning.State(r.ViewOrders, r.Account, r.Today);
            var leaving = movedIds.Where(state.Evening.Contains).ToList();
            if (leaving.Count > 0) edits.AddRange(Planning.RemoveFromEvening(leaving, working.Values.ToList(), r.ViewOrders.ToList(), r.Account, r.Today, r.Zone));
        }
        if (edits.Count == 0) return DropPlan.None();
        var label = fieldChanges ? (movedIds.Count == 1 ? "Moved task" : $"Moved {movedIds.Count} tasks") : "Reordered tasks";
        return new DropPlan(edits, label);
    }

    /// <summary>A list nobody ordered yet shows its source order; dropping where that already is writes nothing.</summary>
    static bool IsSameAsDisplayed(DropRequest r, string key, List<string> order)
        => r.Visible.TryGetValue(key, out var shown) && shown.SequenceEqual(order);

    // ---- Subtasks ----

    /// <summary>
    /// Drag reorder inside one parent: <paramref name="id"/> lands before <paramref name="anchor"/>, or after it when moving down.
    /// Nothing when the two are not children of the same parent (a subtask never changes parent by dragging).
    /// </summary>
    public static DropPlan ReorderChild(IReadOnlyList<JsonObject> tasks, string id, string anchor)
    {
        if (string.Equals(id, anchor, StringComparison.OrdinalIgnoreCase)) return DropPlan.None();
        var tree = new TaskTree(tasks);
        var parent = tree.ParentId(anchor);
        if (parent is null || tree.ParentId(id) is not { } own || !string.Equals(own, parent, StringComparison.OrdinalIgnoreCase)) return DropPlan.None();
        var siblings = tree.Children(parent).Select(c => c.Id()).ToList();
        var from = IndexOf(siblings, id); var to = IndexOf(siblings, anchor);
        if (from < 0 || to < 0) return DropPlan.None();
        try
        {
            var edits = TaskTree.Edits(tree.Move(id, parent, from < to ? TreePosition.After(anchor) : TreePosition.Before(anchor)), tasks);
            return edits.Count == 0 ? DropPlan.None() : new DropPlan(edits, "Reordered subtasks");
        }
        catch (TaskTreeException e) { return DropPlan.None(e.Message); }
    }

    // ---- The sidebar ----

    /// <summary>What a sidebar destination does with dropped tasks.</summary>
    public enum SidebarAction
    {
        /// <summary>Not a drop target.</summary>
        None,
        /// <summary>Plans the tasks for a day.</summary>
        Reschedule,
        /// <summary>Moves the tasks to a project (empty is the Inbox).</summary>
        MoveToProject,
    }

    /// <summary>A sidebar drop target: today, tomorrow (Upcoming), the Inbox or a project.</summary>
    public sealed record SidebarDrop(SidebarAction Action, string Day, string Project, string Name);

    /// <summary>The drop target a sidebar scope stands for (Today, Upcoming = tomorrow, Inbox, a project); <see cref="SidebarAction.None"/> for the rest.</summary>
    public static SidebarDrop SidebarTarget(TaskScope scope, DateOnly today, string projectName = "")
        => scope.Kind switch
        {
            TaskScopeKind.Today => new SidebarDrop(SidebarAction.Reschedule, Wire.Day(today), "", "today"),
            TaskScopeKind.Upcoming => new SidebarDrop(SidebarAction.Reschedule, Wire.Day(today.AddDays(1)), "", "tomorrow"),
            TaskScopeKind.Inbox => new SidebarDrop(SidebarAction.MoveToProject, "", "", "Inbox"),
            TaskScopeKind.Project => new SidebarDrop(SidebarAction.MoveToProject, "", scope.Id, projectName.Length > 0 ? projectName : "project"),
            _ => new SidebarDrop(SidebarAction.None, "", "", ""),
        };

    /// <summary>The ids that move: open tasks, without the ones whose ancestor is moving too.</summary>
    static List<JsonObject> Roots(IReadOnlyList<string> ids, IReadOnlyList<JsonObject> tasks)
    {
        var tree = new TaskTree(tasks);
        var chosen = ids.Where(i => tree.Task(i) is { } t && !Row.Completed(t)).ToList();
        var set = new HashSet<string>(chosen, StringComparer.OrdinalIgnoreCase);
        return chosen.Where(i => !tree.Ancestors(i).Any(a => set.Contains(a.Id()))).Select(i => tree.Task(i)!).ToList();
    }

    /// <summary>Plans the tasks for a day (a drop on Today or Upcoming in the sidebar): the schedule fields only, as the calendar drop does.</summary>
    public static DropPlan Reschedule(IReadOnlyList<string> ids, string day, IReadOnlyList<JsonObject> tasks, TimeZoneInfo zone, string name)
    {
        var edits = new List<RowEdit>();
        foreach (var task in Roots(ids, tasks))
        {
            var fields = TaskPlanner.DayFields(task, day, zone);
            if (fields.Count > 0) edits.Add(RowEdit.Patch(task, fields));
        }
        return edits.Count == 0 ? DropPlan.None() : new DropPlan(edits, edits.Count == 1 ? $"Moved to {name}" : $"Moved {edits.Count} tasks to {name}");
    }

    /// <summary>Moves the tasks to a project (empty is the Inbox) with no section; subtasks leave their parent, descendants follow.</summary>
    public static DropPlan MoveToProject(IReadOnlyList<string> ids, string project, IReadOnlyList<JsonObject> tasks, string name)
    {
        var tree = new TaskTree(tasks);
        var edits = new List<RowEdit>();
        var roots = Roots(ids, tasks);
        foreach (var task in roots)
        {
            if (task.StrOr("project_id") == project && task.StrOr("section_id").Length == 0 && task.StrOr("parent_id").Length == 0) continue;
            try { edits.AddRange(TaskTree.Edits(tree.MoveToProject(task.Id(), project.Length == 0 ? null : project, null), tasks)); }
            catch (TaskTreeException e) { return DropPlan.None(e.Message); }
        }
        return edits.Count == 0 ? DropPlan.None() : new DropPlan(edits, roots.Count == 1 ? $"Moved to {name}" : $"Moved {roots.Count} tasks to {name}");
    }

    /// <summary>The plan for dropping tasks on a sidebar destination.</summary>
    public static DropPlan SidebarPlan(SidebarDrop target, IReadOnlyList<string> ids, IReadOnlyList<JsonObject> tasks, TimeZoneInfo zone) => target.Action switch
    {
        SidebarAction.Reschedule => Reschedule(ids, target.Day, tasks, zone, target.Name),
        SidebarAction.MoveToProject => MoveToProject(ids, target.Project, tasks, target.Name),
        _ => DropPlan.None(),
    };

    // ---- Board columns ----

    /// <summary>
    /// The order key a board column is arranged under: a day column is the day, a section column its project group; project and
    /// overdue columns have no hand order (null).
    /// </summary>
    public static string? BoardKey(LayoutColumnKind kind) => kind.Type switch
    {
        "day" => kind.Day,
        "section" => ViewOrderKeys.Group(kind.Project, kind.Section.Length == 0 ? null : kind.Section),
        _ => null,
    };
}

/// <summary>
/// Live state of one drag (Swift <c>DragCoordinator</c>): the dragged ids, the lists on screen and the slot being proposed.
/// Pure, so the same calls the pointer makes can be made by a test.
/// </summary>
public sealed class DragSession
{
    readonly Dictionary<string, List<string>> _lists = new();
    readonly Dictionary<string, int> _priorities = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _dragged;

    /// <summary>Starts a drag of <paramref name="ids"/>. <paramref name="lists"/> are the displayed lists by order key; <paramref name="priorities"/> by task id.</summary>
    public DragSession(IReadOnlyList<string> ids, IEnumerable<KeyValuePair<string, IReadOnlyList<string>>> lists, IReadOnlyDictionary<string, int> priorities)
    {
        Ids = ids.ToList();
        _dragged = new HashSet<string>(Ids, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, list) in lists) _lists[key] = list.ToList();
        foreach (var (id, p) in priorities) _priorities[id] = p;
    }

    /// <summary>The dragged ids.</summary>
    public IReadOnlyList<string> Ids { get; }
    /// <summary>The slot the drop would land in (after band snapping), or null.</summary>
    public DropSlot? Target { get; private set; }
    /// <summary>"Stays with P2" when the pointer was over another priority band.</summary>
    public string? Hint { get; private set; }
    /// <summary>The band of the dragged task (the first task's for a mixed drag).</summary>
    public int Priority => Ids.Count > 0 && _priorities.TryGetValue(Ids[0], out var p) ? p : 4;
    /// <summary>The ids being dragged, as a set.</summary>
    public ISet<string> Dragged => _dragged;
    /// <summary>Every list on screen, by order key.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Lists => _lists.ToDictionary(l => l.Key, l => (IReadOnlyList<string>)l.Value);
    /// <summary>The list shown under an order key.</summary>
    public IReadOnlyList<string> List(string key) => _lists.TryGetValue(key, out var l) ? l : [];
    /// <summary>The key of the list the first dragged task sits in, or null.</summary>
    public string? SourceKey => Ids.Count == 0 ? null : _lists.FirstOrDefault(l => l.Value.Contains(Ids[0], StringComparer.OrdinalIgnoreCase)).Key;

    /// <summary>Snaps a raw slot into the dragged task's band.</summary>
    public (DropSlot Slot, string? Hint) Constrain(DropSlot raw) => TaskDrops.Constrain(raw, List(raw.Key), _priorities, _dragged, Priority);

    /// <summary>Proposes a raw slot (or none). Returns whether the proposal changed.</summary>
    public bool Propose(DropSlot? raw)
    {
        DropSlot? next = null; string? hint = null;
        if (raw is not null) (next, hint) = Constrain(raw);
        var changed = next != Target || hint != Hint;
        Target = next; Hint = hint;
        return changed;
    }

    /// <summary>The slot for a pointer over a row (see <see cref="TaskDrops.SlotOverRow"/>), proposed.</summary>
    public DropSlot? OverRow(string key, string rowId, bool upperHalf)
    {
        var raw = TaskDrops.SlotOverRow(key, List(key), rowId, upperHalf, _dragged);
        Propose(raw);
        return Target;
    }

    /// <summary>The end of a list (a header, the strip under the last row), proposed.</summary>
    public DropSlot? OverEnd(string key) { Propose(TaskDrops.AtEnd(key)); return Target; }

    /// <summary>Landing exactly where the task already sits is not a move.</summary>
    public bool IsNoop(DropSlot slot)
    {
        if (Ids.Count != 1) return false;
        var id = Ids[0];
        var key = SourceKey;
        if (key is null || key != slot.Key) return false;
        var successor = TaskDrops.Successor(List(key), id, _dragged);
        return Same(slot.Before, id) || Same(slot.Before, successor);
    }

    static bool Same(string? a, string? b) => a is null ? b is null : b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The proposed slot unless it is where the task already is.</summary>
    public DropSlot? Effective => Target is { } t && !IsNoop(t) ? t : null;

    /// <summary>Ends the drag.</summary>
    public void End() { Target = null; Hint = null; }
}
