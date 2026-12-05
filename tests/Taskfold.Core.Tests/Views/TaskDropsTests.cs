using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Views;

/// <summary>Dragging tasks: slots, band snapping, what a drop writes in each kind of list, the sidebar targets and the board keys.</summary>
public class TaskDropsTests
{
    static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    const string Today = "2026-12-07", Tomorrow = "2026-12-08", Account = "u1";

    static JsonObject T(string id, string? day = Today, int priority = 4, string project = "", string section = "", string? parent = null, int? minutes = null, bool done = false)
    {
        var t = new JsonObject { ["id"] = id, ["title"] = "Task " + id, ["priority"] = priority, ["project_id"] = project, ["section_id"] = section, ["completed"] = done, ["user_id"] = Account };
        if (day is not null) t["due_date"] = day;
        if (parent is not null) { t["parent_id"] = parent; t["child_order"] = 1; }
        if (minutes is not null) t["duration_minutes"] = minutes;
        return t;
    }

    static JsonObject Order(string key, params string[] ids) => new() { ["id"] = key, ["user_id"] = Account, ["ids"] = new JsonArray(ids.Select(i => (JsonNode?)JsonValue.Create(i)).ToArray()) };

    static DropRequest Req(IEnumerable<string> ids, DropSlot slot, IEnumerable<JsonObject> tasks, IEnumerable<JsonObject>? orders = null, params (string Key, string[] Ids)[] visible)
        => new()
        {
            Ids = ids.ToList(), Slot = slot, Tasks = tasks.ToList(), ViewOrders = (orders ?? []).ToList(), Account = Account, Today = Today, Zone = Utc,
            Visible = visible.ToDictionary(v => v.Key, v => (IReadOnlyList<string>)v.Ids),
        };

    static List<string> OrderWritten(DropPlan plan, string key)
        => ViewOrderKeys.ReadIds(plan.Edits.Single(e => e.Table == "view_orders" && e.RecordId == key).After);

    // ---- Key kinds ----

    [Theory]
    [InlineData("2026-12-07", DropKeyKind.Day)]
    [InlineData("planning:evening", DropKeyKind.Evening)]
    [InlineData("group:p1:s1", DropKeyKind.Group)]
    [InlineData("group:p1:none", DropKeyKind.Group)]
    [InlineData("overdue:today", DropKeyKind.Overdue)]
    [InlineData("scope:inbox", DropKeyKind.Scope)]
    [InlineData("scope:label:l1", DropKeyKind.Scope)]
    public void Keys_say_what_a_drop_into_them_means(string key, DropKeyKind kind) => Assert.Equal(kind, TaskDrops.KindOf(key));

    [Fact]
    public void Days_evening_and_sections_take_tasks_from_anywhere_other_lists_only_reorder()
    {
        Assert.True(TaskDrops.Accepts("2026-12-08", "2026-12-07"));
        Assert.True(TaskDrops.Accepts("planning:evening", "overdue:today"));
        Assert.True(TaskDrops.Accepts("group:p1:s2", "group:p1:s1"));
        Assert.True(TaskDrops.Accepts("scope:inbox", "scope:inbox"));
        Assert.False(TaskDrops.Accepts("scope:inbox", "2026-12-07"));
        Assert.False(TaskDrops.Accepts("overdue:today", "2026-12-07"));
        Assert.False(TaskDrops.Accepts("", ""));
    }

    // ---- Slots under the pointer ----

    [Fact]
    public void Upper_half_of_a_row_is_before_it_and_lower_half_before_its_successor()
    {
        string[] list = ["a", "b", "c"];
        var none = new HashSet<string>();
        Assert.Equal(new DropSlot("k", "b"), TaskDrops.SlotOverRow("k", list, "b", true, none));
        Assert.Equal(new DropSlot("k", "c"), TaskDrops.SlotOverRow("k", list, "b", false, none));
        Assert.Equal(new DropSlot("k", null), TaskDrops.SlotOverRow("k", list, "c", false, none));
    }

    [Fact]
    public void The_successor_skips_tasks_that_are_being_dragged_and_a_dragged_row_is_no_target()
    {
        string[] list = ["a", "b", "c", "d"];
        var dragged = new HashSet<string> { "b", "c" };
        Assert.Equal("d", TaskDrops.Successor(list, "a", dragged));
        Assert.Null(TaskDrops.SlotOverRow("k", list, "b", true, dragged));
        Assert.Null(TaskDrops.Successor(list, "d", dragged));
        Assert.Null(TaskDrops.Successor(list, "zzz", dragged));
    }

    [Fact]
    public void A_slot_among_other_priorities_snaps_to_the_dragged_tasks_band_and_says_why()
    {
        string[] list = ["p1", "p2a", "p2b", "p4"];
        var priorities = new Dictionary<string, int> { ["p1"] = 1, ["p2a"] = 2, ["p2b"] = 2, ["p4"] = 4, ["drag"] = 2 };
        var dragged = new HashSet<string> { "drag" };
        // Aimed above the band: top of the band.
        var (above, hintAbove) = TaskDrops.Constrain(new DropSlot("k", "p1"), list, priorities, dragged, 2);
        Assert.Equal("p2a", above.Before); Assert.Equal("Stays with P2", hintAbove);
        // Aimed below the band: the band's end, which is the slot in front of the next band, so the pointer was already right.
        var (below, hintBelow) = TaskDrops.Constrain(new DropSlot("k", "p4"), list, priorities, dragged, 2);
        Assert.Equal("p4", below.Before); Assert.Null(hintBelow);
        // Aimed at the very end: still the end of the band, with the hint.
        var (end, hintEnd) = TaskDrops.Constrain(new DropSlot("k", null), list, priorities, dragged, 2);
        Assert.Equal("p4", end.Before); Assert.Equal("Stays with P2", hintEnd);
        // Inside the band: untouched, no hint.
        var (inside, none) = TaskDrops.Constrain(new DropSlot("k", "p2b"), list, priorities, dragged, 2);
        Assert.Equal("p2b", inside.Before); Assert.Null(none);
    }

    [Fact]
    public void Evening_is_ordered_by_hand_without_bands()
    {
        var (slot, hint) = TaskDrops.Constrain(new DropSlot(TaskLists.EveningKey, "b"), ["a", "b"], new Dictionary<string, int> { ["a"] = 1, ["b"] = 4 }, new HashSet<string> { "x" }, 2);
        Assert.Equal("b", slot.Before); Assert.Null(hint);
    }

    // ---- The session ----

    static DragSession Session(string[] ids, params (string Key, string[] Ids)[] lists)
        => new(ids, lists.Select(l => new KeyValuePair<string, IReadOnlyList<string>>(l.Key, l.Ids)), new Dictionary<string, int> { ["a"] = 4, ["b"] = 4, ["c"] = 4, ["d"] = 4 });

    [Fact]
    public void Dropping_where_the_task_already_is_is_not_a_move()
    {
        var s = Session(["b"], ("k", ["a", "b", "c"]));
        Assert.True(s.IsNoop(new DropSlot("k", "b")));
        Assert.True(s.IsNoop(new DropSlot("k", "c")));
        Assert.False(s.IsNoop(new DropSlot("k", "a")));
        Assert.False(s.IsNoop(new DropSlot("k", null)));
        Assert.False(s.IsNoop(new DropSlot("other", "c")));
        var last = Session(["c"], ("k", ["a", "b", "c"]));
        Assert.True(last.IsNoop(new DropSlot("k", null)));
        Assert.False(Session(["b", "c"], ("k", ["a", "b", "c"])).IsNoop(new DropSlot("k", null)));
    }

    [Fact]
    public void The_session_proposes_a_slot_for_a_pointer_over_a_row_and_keeps_the_last_proposal()
    {
        var s = Session(["a"], ("k", ["a", "b", "c"]));
        Assert.Equal(new DropSlot("k", "c"), s.OverRow("k", "b", upperHalf: false));
        Assert.Equal(new DropSlot("k", "c"), s.Target);
        Assert.Null(s.OverRow("k", "a", true));
        Assert.Null(s.Target);
        Assert.Equal(new DropSlot("k", null), s.OverEnd("k"));
        Assert.Equal("k", s.SourceKey);
        s.End();
        Assert.Null(s.Target);
    }

    // ---- Reordering ----

    [Fact]
    public void Dropping_before_a_task_in_the_same_day_writes_only_the_day_order()
    {
        var tasks = new[] { T("a"), T("b"), T("c") };
        var plan = TaskDrops.Plan(Req(["c"], new DropSlot(Today, "a"), tasks, null, (Today, ["a", "b", "c"])));
        Assert.Equal("Reordered tasks", plan.Label);
        Assert.Single(plan.Edits);
        Assert.Equal(["c", "a", "b"], OrderWritten(plan, Today));
    }

    [Fact]
    public void Dropping_at_the_end_puts_the_task_last()
    {
        var tasks = new[] { T("a"), T("b"), T("c") };
        var plan = TaskDrops.Plan(Req(["a"], new DropSlot(Today, null), tasks, null, (Today, ["a", "b", "c"])));
        Assert.Equal(["b", "c", "a"], OrderWritten(plan, Today));
    }

    [Fact]
    public void A_stored_order_is_respected_and_extended()
    {
        var tasks = new[] { T("a"), T("b"), T("c"), T("d") };
        var plan = TaskDrops.Plan(Req(["d"], new DropSlot(Today, "b"), tasks, [Order(Today, "c", "b", "a")], (Today, ["c", "b", "a", "d"])));
        Assert.Equal(["c", "d", "b", "a"], OrderWritten(plan, Today));
        Assert.Equal("PATCH", plan.Edits.Single().Method);
    }

    [Fact]
    public void Dropping_into_another_band_lands_at_the_end_of_its_own_band()
    {
        var tasks = new[] { T("hi", priority: 1), T("x", priority: 4), T("y", priority: 4) };
        var plan = TaskDrops.Plan(Req(["y"], new DropSlot(Today, "hi"), tasks, null, (Today, ["hi", "x", "y"])));
        // y is P4: aimed above its band, it goes to the top of the P4 band (before x), which is where it already ranks after the P1.
        Assert.Equal(["hi", "y", "x"], OrderWritten(plan, Today));
    }

    [Fact]
    public void Several_tasks_keep_their_relative_order()
    {
        var tasks = new[] { T("a"), T("b"), T("c"), T("d") };
        var plan = TaskDrops.Plan(Req(["a", "c"], new DropSlot(Today, null), tasks, null, (Today, ["a", "b", "c", "d"])));
        Assert.Equal(["b", "d", "a", "c"], OrderWritten(plan, Today));
    }

    [Fact]
    public void Completed_tasks_and_a_drop_on_the_task_itself_do_nothing()
    {
        var tasks = new[] { T("a", done: true), T("b") };
        Assert.True(TaskDrops.Plan(Req(["a"], new DropSlot(Today, null), tasks, null, (Today, ["b"]))).IsEmpty);
        Assert.True(TaskDrops.Plan(Req(["b"], new DropSlot(Today, "b"), tasks, null, (Today, ["b"]))).IsEmpty);
    }

    [Fact]
    public void Dropping_where_the_displayed_order_already_is_writes_nothing()
    {
        var tasks = new[] { T("a"), T("b"), T("c") };
        Assert.True(TaskDrops.Plan(Req(["b"], new DropSlot(Today, "c"), tasks, null, (Today, ["a", "b", "c"]))).IsEmpty);
    }

    // ---- Days ----

    [Fact]
    public void Dropping_on_another_day_reschedules_and_places_the_task()
    {
        var tasks = new[] { T("a"), T("m", Tomorrow), T("n", Tomorrow) };
        var plan = TaskDrops.Plan(Req(["a"], new DropSlot(Tomorrow, "n"), tasks, null, (Today, ["a"]), (Tomorrow, ["m", "n"])));
        Assert.Equal("Moved task", plan.Label);
        var task = plan.Edits.Single(e => e.Table == "tasks");
        Assert.Equal("a", task.RecordId);
        Assert.Equal(Tomorrow, task.Fields.Str("due_date"));
        Assert.Equal(["m", "a", "n"], OrderWritten(plan, Tomorrow));
    }

    [Fact]
    public void A_task_dropped_on_a_day_leaves_this_evening()
    {
        var tasks = new[] { T("a"), T("m", Tomorrow) };
        var orders = new[] { Order("planning:evening:" + Today, "a") };
        var plan = TaskDrops.Plan(Req(["a"], new DropSlot(Tomorrow, null), tasks, orders, (Tomorrow, ["m"])));
        Assert.Contains(plan.Edits, e => e.Table == "view_orders" && e.RecordId == "planning:evening:" + Today && ViewOrderKeys.ReadIds(e.After).Count == 0);
    }

    [Fact]
    public void The_clock_time_of_a_task_survives_a_move_to_another_day()
    {
        var timed = T("a"); timed["due_time"] = "09:30";
        var plan = TaskDrops.Plan(Req(["a"], new DropSlot(Tomorrow, null), [timed], null, (Tomorrow, [])));
        Assert.Equal(Tomorrow, plan.Edits.Single(e => e.Table == "tasks").Fields.Str("due_date"));
        Assert.False(plan.Edits.Single(e => e.Table == "tasks").Fields.ContainsKey("due_time"));
    }

    // ---- Sections and plain lists ----

    [Fact]
    public void Dropping_on_a_section_moves_the_task_into_it_and_orders_it_there()
    {
        var tasks = new[] { T("a", null, project: "p1", section: "s1"), T("b", null, project: "p1", section: "s2") };
        var plan = TaskDrops.Plan(Req(["a"], new DropSlot("group:p1:s2", "b"), tasks, null, ("group:p1:s1", ["a"]), ("group:p1:s2", ["b"])));
        var edit = plan.Edits.Single(e => e.Table == "tasks");
        Assert.Equal("s2", edit.Fields.Str("section_id"));
        Assert.Equal(["a", "b"], OrderWritten(plan, "group:p1:s2"));
        Assert.Equal("Moved task", plan.Label);
    }

    [Fact]
    public void Dropping_on_the_unsectioned_group_clears_the_section_and_a_subtasks_children_follow()
    {
        var tasks = new[] { T("a", null, project: "p1", section: "s1"), T("kid", null, project: "p1", section: "s1", parent: "a") };
        var plan = TaskDrops.Plan(Req(["a"], new DropSlot("group:p1:none", null), tasks, null, ("group:p1:none", [])));
        Assert.Equal("", plan.Edits.First(e => e.RecordId == "a").After!.StrOr("section_id"));
        Assert.Contains(plan.Edits, e => e.RecordId == "kid" && e.Fields.ContainsKey("section_id"));
    }

    [Fact]
    public void Dropping_inside_a_section_only_reorders()
    {
        var tasks = new[] { T("a", null, project: "p1", section: "s1"), T("b", null, project: "p1", section: "s1") };
        var plan = TaskDrops.Plan(Req(["b"], new DropSlot("group:p1:s1", "a"), tasks, null, ("group:p1:s1", ["a", "b"])));
        Assert.Equal("Reordered tasks", plan.Label);
        Assert.DoesNotContain(plan.Edits, e => e.Table == "tasks");
        Assert.Equal(["b", "a"], OrderWritten(plan, "group:p1:s1"));
    }

    [Fact]
    public void A_plain_list_only_reorders_and_refuses_a_task_from_elsewhere()
    {
        var tasks = new[] { T("a", null), T("b", null), T("x", Today) };
        var key = "scope:inbox";
        Assert.Equal(["b", "a"], OrderWritten(TaskDrops.Plan(Req(["b"], new DropSlot(key, "a"), tasks, null, (key, ["a", "b"]))), key));
        Assert.True(TaskDrops.Plan(Req(["x"], new DropSlot(key, "a"), tasks, null, (key, ["a", "b"]))).IsEmpty);
        Assert.True(TaskDrops.Plan(Req(["x"], new DropSlot("overdue:today", null), tasks, null, ("overdue:today", ["a"]))).IsEmpty);
    }

    // ---- This Evening ----

    [Fact]
    public void Dropping_on_this_evening_plans_it_for_the_evening_without_changing_its_date()
    {
        var tasks = new[] { T("a"), T("b") };
        var plan = TaskDrops.Plan(Req(["a"], new DropSlot(TaskLists.EveningKey, null), tasks, null, (TaskLists.EveningKey, [])));
        Assert.Equal("Moved to This Evening", plan.Label);
        Assert.DoesNotContain(plan.Edits, e => e.Table == "tasks");
        Assert.Equal(["a"], OrderWritten(plan, "planning:evening:" + Today));
    }

    [Fact]
    public void Evening_is_for_tasks_due_today_or_earlier()
    {
        var plan = TaskDrops.Plan(Req(["m"], new DropSlot(TaskLists.EveningKey, null), [T("m", Tomorrow)], null));
        Assert.True(plan.IsEmpty);
        Assert.Equal("This Evening is for tasks due today or earlier.", plan.Error);
    }

    // ---- Subtasks ----

    [Fact]
    public void A_subtask_dragged_down_lands_after_the_anchor_and_up_before_it()
    {
        var kids = new[]
        {
            T("p", null), T("k1", null, parent: "p"), T("k2", null, parent: "p"), T("k3", null, parent: "p"),
        };
        kids[1]["child_order"] = 1; kids[2]["child_order"] = 2; kids[3]["child_order"] = 3;
        var down = TaskDrops.ReorderChild(kids, "k1", "k3");
        Assert.Equal("Reordered subtasks", down.Label);
        var after = kids.Select(k => k.Clone()).ToList();
        foreach (var e in down.Edits) { var row = after.First(r => r.Id() == e.RecordId); foreach (var (k, v) in e.Fields) row[k] = v?.DeepClone(); }
        Assert.Equal(["k2", "k3", "k1"], after.Where(r => r.StrOr("parent_id") == "p").OrderBy(r => r.Double("child_order")).Select(r => r.Id()).ToArray());
        var up = TaskDrops.ReorderChild(kids, "k3", "k1");
        var moved = kids.Select(k => k.Clone()).ToList();
        foreach (var e in up.Edits) { var row = moved.First(r => r.Id() == e.RecordId); foreach (var (k, v) in e.Fields) row[k] = v?.DeepClone(); }
        Assert.Equal(["k3", "k1", "k2"], moved.Where(r => r.StrOr("parent_id") == "p").OrderBy(r => r.Double("child_order")).Select(r => r.Id()).ToArray());
    }

    [Fact]
    public void A_subtask_never_changes_parent_by_dragging()
    {
        var rows = new[] { T("p", null), T("q", null), T("k1", null, parent: "p"), T("k2", null, parent: "q") };
        Assert.True(TaskDrops.ReorderChild(rows, "k1", "k2").IsEmpty);
        Assert.True(TaskDrops.ReorderChild(rows, "k1", "p").IsEmpty);
        Assert.True(TaskDrops.ReorderChild(rows, "k1", "k1").IsEmpty);
    }

    // ---- The sidebar ----

    [Fact]
    public void Sidebar_targets_are_today_tomorrow_the_inbox_and_projects()
    {
        var today = new DateOnly(2026, 12, 7);
        Assert.Equal(new TaskDrops.SidebarDrop(TaskDrops.SidebarAction.Reschedule, Today, "", "today"), TaskDrops.SidebarTarget(TaskScope.Today, today));
        Assert.Equal(new TaskDrops.SidebarDrop(TaskDrops.SidebarAction.Reschedule, Tomorrow, "", "tomorrow"), TaskDrops.SidebarTarget(TaskScope.Upcoming, today));
        Assert.Equal(TaskDrops.SidebarAction.MoveToProject, TaskDrops.SidebarTarget(TaskScope.Inbox, today).Action);
        Assert.Equal("p9", TaskDrops.SidebarTarget(TaskScope.Project("p9"), today, "Home").Project);
        Assert.Equal(TaskDrops.SidebarAction.None, TaskDrops.SidebarTarget(TaskScope.Label("l"), today).Action);
        Assert.Equal(TaskDrops.SidebarAction.None, TaskDrops.SidebarTarget(TaskScope.All, today).Action);
    }

    [Fact]
    public void A_drop_on_today_reschedules_open_tasks_and_leaves_their_subtasks_alone()
    {
        var tasks = new[] { T("a", Tomorrow), T("kid", Tomorrow, parent: "a"), T("done", Tomorrow, done: true), T("none", null) };
        var plan = TaskDrops.Reschedule(["a", "kid", "done", "none"], Today, tasks, Utc, "today");
        Assert.Equal(["a", "none"], plan.Edits.Select(e => e.RecordId).ToArray());
        Assert.All(plan.Edits, e => Assert.Equal(Today, e.Fields.Str("due_date")));
        Assert.Equal("Moved 2 tasks to today", plan.Label);
        Assert.Equal("Moved to today", TaskDrops.Reschedule(["a"], Today, tasks, Utc, "today").Label);
        Assert.True(TaskDrops.Reschedule(["a"], Tomorrow, tasks, Utc, "tomorrow").IsEmpty);
    }

    [Fact]
    public void A_drop_on_a_project_moves_the_tasks_clears_the_section_and_skips_tasks_already_there()
    {
        var tasks = new[] { T("a", null, project: "p1", section: "s1"), T("b", null, project: "p2"), T("c", null, project: "p2", parent: "b"), T("inbox", null) };
        var plan = TaskDrops.MoveToProject(["a", "b", "inbox"], "p2", tasks, "Home");
        Assert.Equal("Moved 3 tasks to Home", plan.Label);
        Assert.Contains(plan.Edits, e => e.RecordId == "a" && e.Fields.Str("project_id") == "p2");
        Assert.Contains(plan.Edits, e => e.RecordId == "inbox" && e.Fields.Str("project_id") == "p2");
        Assert.DoesNotContain(plan.Edits, e => e.RecordId == "b");
        var inbox = TaskDrops.MoveToProject(["b"], "", tasks, "Inbox");
        Assert.Equal("", inbox.Edits.First(e => e.RecordId == "b").After!.StrOr("project_id"));
    }

    [Fact]
    public void SidebarPlan_follows_the_target()
    {
        var tasks = new[] { T("a", Tomorrow) };
        var plan = TaskDrops.SidebarPlan(TaskDrops.SidebarTarget(TaskScope.Today, new DateOnly(2026, 12, 7)), ["a"], tasks, Utc);
        Assert.Equal(Today, plan.Edits.Single().Fields.Str("due_date"));
        Assert.True(TaskDrops.SidebarPlan(TaskDrops.SidebarTarget(TaskScope.All, new DateOnly(2026, 12, 7)), ["a"], tasks, Utc).IsEmpty);
    }

    // ---- Board ----

    [Fact]
    public void Board_columns_are_arranged_under_their_day_or_their_section_group()
    {
        Assert.Equal(Tomorrow, TaskDrops.BoardKey(LayoutColumnKind.OfDay(Tomorrow)));
        Assert.Equal("group:p1:s2", TaskDrops.BoardKey(LayoutColumnKind.OfSection("p1", "s2")));
        Assert.Equal("group:p1:none", TaskDrops.BoardKey(LayoutColumnKind.OfSection("p1", "")));
        Assert.Null(TaskDrops.BoardKey(LayoutColumnKind.OfProject("p1")));
        Assert.Null(TaskDrops.BoardKey(LayoutColumnKind.Overdue));
    }

    [Fact]
    public void Reordering_inside_a_board_column_uses_the_same_arithmetic_as_a_list()
    {
        var tasks = new[] { T("a", null, project: "p1", section: "s1"), T("b", null, project: "p1", section: "s1"), T("c", null, project: "p1", section: "s1") };
        var key = TaskDrops.BoardKey(LayoutColumnKind.OfSection("p1", "s1"))!;
        var plan = TaskDrops.Plan(Req(["c"], new DropSlot(key, "a"), tasks, null, (key, ["a", "b", "c"])));
        Assert.Equal(["c", "a", "b"], OrderWritten(plan, key));
        Assert.DoesNotContain(plan.Edits, e => e.Table == "tasks");
    }

    // ---- Sidebar order ----

    [Fact]
    public void Flat_sidebar_lists_move_before_a_sibling_or_to_the_end()
    {
        string[] ids = ["a", "b", "c", "d"];
        Assert.Equal(["c", "a", "b", "d"], SidebarOrder.Moved(ids, "c", "a"));
        Assert.Equal(["b", "c", "d", "a"], SidebarOrder.Moved(ids, "a", null));
        Assert.Equal(ids, SidebarOrder.Moved(ids, "b", "b"));
        Assert.Throws<StaleListException>(() => SidebarOrder.Moved(ids, "z", null));
        Assert.Equal("c", SidebarOrder.DropBefore(ids, "a", "b", false));
        Assert.Equal("b", SidebarOrder.DropBefore(ids, "a", "b", true));
        Assert.Null(SidebarOrder.DropBefore(ids, "a", "d", false));
    }

    static JsonObject P(string id, int order, string? parent = null)
    {
        var p = new JsonObject { ["id"] = id, ["name"] = id, ["order_index"] = order, ["user_id"] = Account };
        if (parent is not null) p["parent_id"] = parent;
        return p;
    }

    [Fact]
    public void Projects_move_among_their_siblings_and_a_subproject_row_stands_for_its_parent()
    {
        var projects = new[] { P("a", 0), P("a1", 1, "a"), P("b", 2), P("c", 3), P("c1", 4, "c") };
        var ordering = new ProjectTree.Ordering(projects);
        // Only the siblings swap places; a subproject keeps its slot among its own siblings.
        string[] TopLevel(string id, string? before) => ordering.Moving(id, before).Where(i => projects.First(p => p.Id() == i).Str("parent_id") is null).ToArray();
        Assert.Equal(["c", "a", "b"], TopLevel("c", "a"));
        Assert.Equal(["b", "c", "a"], TopLevel("a", null));
        // Dragging a over c1 (inside c's subtree) stands for c: the lower half is after c, the upper half before it.
        Assert.Equal((true, (string?)null), ordering.DropBefore("a", "c1", false));
        Assert.Equal((true, (string?)"c"), ordering.DropBefore("a", "c1", true));
        Assert.Equal((true, (string?)"c"), ordering.DropBefore("a", "c", true));
        // A subproject cannot be dropped among the top-level projects.
        Assert.False(ordering.DropBefore("a1", "b", true).Valid);
        Assert.Equal((true, (string?)"a1"), ordering.DropBefore("a1", "a1", true));
    }

    static string[] SortedAfter(ProjectTree.Ordering ordering, string id, string? before) => ordering.Moving(id, before).ToArray();

    [Fact]
    public void Moving_a_project_writes_one_order_command_and_nothing_when_it_stays()
    {
        var projects = new[] { P("a", 0), P("b", 1), P("c", 2) };
        var ordering = new ProjectTree.Ordering(projects);
        var write = ordering.Move("c", "a");
        Assert.Single(write);
        Assert.Equal("projects", write[0].Table);
        Assert.Equal(["c", "a", "b"], write[0].OrderIds!.ToArray());
        Assert.Empty(ordering.Move("b", "b"));
        Assert.Empty(ordering.Move("a", "b"));
        Assert.Throws<StaleListException>(() => ordering.Moving("nope", null));
    }
}
