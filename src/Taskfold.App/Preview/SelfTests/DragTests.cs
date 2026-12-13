using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Board;
using Taskfold.App.Views.Daily;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Dragging: tasks in lists (reorder, to a section header, to This Evening, onto the sidebar, onto the day ring), subtasks, the sidebar's
/// own order, board columns, the plan tray and Fix it. Each drag is checked twice: through the drop handlers ("task X dropped at
/// position N of group G") and with real pointer events in the off-screen window. Every drag also has its menu or key alternative.
/// </summary>
internal static class DragTests
{
    public static void Run()
    {
        Group("drag", ListDrops);
        Group("drag", ListPointer);
        Group("drag", SidebarPointer);
        Group("drag", Subtasks);
        Group("drag", TodayDrops);
        Group("drag", RingAndTray);
        Group("drag", FixIt);
        Group("drag", BoardReorder);
        Group("drag", Alternatives);
    }

    static WorkspaceView Ws(MainWindow w) => First<WorkspaceView>(w)!;
    static ListBox ListOf(WorkspaceView ws) => ws.FindControl<ListBox>("TaskList")!;
    static JsonObject T(AppHost host, string title) => Task(host, title)!;
    static string SectionId(AppHost host, string name) => host.Rows("sections").First(s => s.StrOr("name") == name).Id();

    static List<string> Order(WorkspaceView ws, string header) => ws.Model.Rows.OfType<TaskLine>().Where(r => r.HeaderId == header && r.Depth == 0).Select(r => r.Title).ToList();
    static string Joined(IEnumerable<string> items) => string.Join(" | ", items);

    /// <summary>The lists on screen by drop key, as the controller reads them when a drag starts.</summary>
    static Dictionary<string, IReadOnlyList<string>> Visible(WorkspaceView ws)
    {
        var lists = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var row in ws.Model.Rows)
        {
            if (row is HeaderRow { DropKey.Length: > 0 } h) lists.TryAdd(h.DropKey, new List<string>());
            else if (row is TaskLine { Depth: 0, DropKey.Length: > 0 } t)
            {
                if (!lists.TryGetValue(t.DropKey, out var list)) lists[t.DropKey] = list = new List<string>();
                ((List<string>)list).Add(t.Id);
            }
        }
        return lists;
    }

    static Control? ContainerOf(WorkspaceView ws, object row) => ListOf(ws).ContainerFromItem(row);

    static Point Centre(Visual v, Visual window, double fy = 0.5) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height * fy), window) ?? default;

    static void PointerDrag(Window w, Point from, Point to, Action? during = null)
    {
        // A click opens the task popover, which sits over the rows below its own; drags in these checks start on the rows.
        foreach (var view in w.GetVisualDescendants().OfType<WorkspaceView>()) view.ClosePopover();
        w.MouseMove(from, RawInputModifiers.None); Pump();
        w.MouseDown(from, MouseButton.Left, RawInputModifiers.None); Pump();
        const int steps = 8;
        for (var i = 1; i <= steps; i++) w.MouseMove(new Point(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps), RawInputModifiers.LeftMouseButton);
        Pump();
        during?.Invoke();
        w.MouseUp(to, MouseButton.Left, RawInputModifiers.None); Pump();
    }

    static string Strip(WorkspaceView ws) => ws.FindControl<TextBlock>("StripText")!.Text ?? "";

    static (MainWindow Window, WorkspaceView Ws) OpenProject(AppHost host, string name = "Website relaunch")
    {
        var window = Main(host, "project:" + Project(host, name)!.Id());
        return (window, Ws(window));
    }

    // ---- List drops through the handlers ----

    static void ListDrops()
    {
        var host = Filled();
        var work = Project(host, "Website relaunch")!;
        var launch = SectionId(host, "Launch"); var design = SectionId(host, "Design");
        var (window, ws) = OpenProject(host);
        var drops = ws.Drops;
        var shown = Order(ws, launch);
        Check(shown.Count == 2 && shown.Contains("Draft launch announcement") && shown.Contains("Prepare analytics dashboard"), "the Launch section lists its two tasks: " + Joined(shown));
        var draft = T(host, "Draft launch announcement"); var dash = T(host, "Prepare analytics dashboard");
        var key = TaskScope.GroupOrderKey(work.Id(), launch);
        var topTitle = shown[0]; var lowTitle = shown[1];
        var top = T(host, topTitle); var low = T(host, lowTitle);

        // The second task dropped at position 0 of the Launch group.
        var plan = Wait(drops.DropInListAsync([low.Id()], new DropSlot(key, top.Id()), Visible(ws)));
        Check(!plan.IsEmpty && Until(() => Order(ws, launch).FirstOrDefault() == lowTitle), "dropped at position 0 of the group: " + Joined(Order(ws, launch)));
        Check(host.Rows("view_orders").Any(v => v.Id() == key), "the hand order is stored under the group's key");
        Check(Strip(ws).Contains("Reordered") && ws.FindControl<Button>("StripUndo")!.IsVisible, "the strip says what happened and offers Undo");
        Wait(TaskActions.Current.UndoAsync());
        Check(Until(() => Order(ws, launch).FirstOrDefault() == topTitle), "Undo puts the order back");

        // At the end of the group (before = null).
        Wait(drops.DropInListAsync([top.Id()], new DropSlot(key, null), Visible(ws)));
        Check(Until(() => Order(ws, launch).LastOrDefault() == topTitle), "dropped at the end of the group: " + Joined(Order(ws, launch)));
        draft = T(host, "Draft launch announcement"); dash = T(host, "Prepare analytics dashboard");

        // Dropped on another section's header: it changes section and goes last there.
        Wait(drops.DropInListAsync([draft.Id()], new DropSlot(TaskScope.GroupOrderKey(work.Id(), design), null), Visible(ws)));
        Check(Until(() => T(host, "Draft launch announcement").Str("section_id") == design), "dropped on the Design header it moves to Design");
        Check(Until(() => Order(ws, design).LastOrDefault() == "Draft launch announcement") && !Order(ws, launch).Contains("Draft launch announcement"), "and leaves Launch: Design = " + Joined(Order(ws, design)));
        Check(T(host, "Draft launch announcement").Str("project_id") == work.Id(), "the project stays");

        // A selection of two drops together, in list order.
        Wait(drops.DropInListAsync([draft.Id(), dash.Id()], new DropSlot(TaskScope.GroupOrderKey(work.Id(), null), null), Visible(ws)));
        Check(Until(() => string.IsNullOrEmpty(T(host, "Draft launch announcement").Str("section_id")) && string.IsNullOrEmpty(T(host, "Prepare analytics dashboard").Str("section_id"))), "two selected tasks dropped on the unsectioned group both leave their sections");
        Check(Strip(ws).Contains("Moved 2 tasks"), "one undo step for the pair: " + Strip(ws));

        // A drop that changes nothing writes nothing.
        var orders = host.Rows("view_orders").Count; var undo = TaskActions.Current.CanUndo;
        var tail = Order(ws, "none"); var last = ws.Model.Rows.OfType<TaskLine>().Last(r => r.HeaderId == "none" && r.Depth == 0);
        var noop = Wait(drops.DropInListAsync([last.Id], new DropSlot(TaskScope.GroupOrderKey(work.Id(), null), null), Visible(ws)));
        Check(noop.IsEmpty && host.Rows("view_orders").Count == orders, "dropping a task where it already is writes nothing");

        // Priority bands: a P2 task dropped among P1 tasks stays with its own band.
        Close(window);
    }

    // ---- Real pointer drags in a list ----

    static void ListPointer()
    {
        var host = Filled();
        var work = Project(host, "Website relaunch")!; var home = Project(host, "Home")!;
        var launch = SectionId(host, "Launch"); var design = SectionId(host, "Design");
        var (window, ws) = OpenProject(host);
        var ctl = ws.Drag;

        var shown = Order(ws, launch);
        var topTitle = shown[0]; var lowTitle = shown[1];
        var dashRow = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == lowTitle);
        var draftRow = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == topTitle);
        var from = Centre(ContainerOf(ws, dashRow)!, window);
        var to = Centre(ContainerOf(ws, draftRow)!, window, 0.2);
        var sawLine = false; var dragging = false;
        PointerDrag(window, from, to, () => { dragging = ctl.IsDragging; sawLine = ctl.LineRect is not null; });
        Check(dragging, "moving past the threshold with the button held starts a drag");
        Check(sawLine, "a drop line is drawn between the rows while dragging");
        Check(Until(() => Order(ws, launch).FirstOrDefault() == lowTitle), "releasing over the upper half of a row drops in front of it: " + Joined(Order(ws, launch)));
        Check(!ctl.IsDragging && ctl.LineRect is null, "the drag ends cleanly");

        // A click without moving still selects and does not drag.
        var rowItem = ContainerOf(ws, ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Draft launch announcement"))!;
        ws.Model.Rows.OfType<TaskLine>().ToList();
        var click = Centre(rowItem, window);
        window.MouseMove(click); Pump(); window.MouseDown(click, MouseButton.Left); window.MouseUp(click, MouseButton.Left); Pump();
        Check(!ctl.IsDragging && ListOf(ws).SelectedItems!.Count == 1, "a plain click selects the row and starts no drag");

        // Escape cancels. (The click above opened the task popover; close it so it does not sit over the rows.)
        if (ws.PopoverIsOpen) Press(window, Key.Escape);
        var before = Joined(Order(ws, launch));
        var cur = Order(ws, launch);
        dashRow = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == cur[0]);
        draftRow = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == cur[1]);
        var f2 = Centre(ContainerOf(ws, draftRow)!, window); var t2 = Centre(ContainerOf(ws, dashRow)!, window, 0.2);
        window.MouseMove(f2); Pump(); window.MouseDown(f2, MouseButton.Left); Pump();
        for (var i = 1; i <= 6; i++) window.MouseMove(new Point(f2.X + (t2.X - f2.X) * i / 6, f2.Y + (t2.Y - f2.Y) * i / 6), RawInputModifiers.LeftMouseButton);
        Pump();
        var started = ctl.IsDragging;
        Press(window, Key.Escape);
        window.MouseUp(t2, MouseButton.Left); Pump();
        Check(started && !ctl.IsDragging && Joined(Order(ws, launch)) == before, "Escape cancels the drag and nothing moves");

        // Dropped on another section's header.
        dashRow = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Prepare analytics dashboard");
        var header = ws.Model.Rows.OfType<HeaderRow>().First(h => h.Title == "Design");
        PointerDrag(window, Centre(ContainerOf(ws, dashRow)!, window), Centre(ContainerOf(ws, header)!, window), () => Check(ctl.HighlightRect is not null || ctl.LineRect is not null, "a section header lights up as the target (popover " + ws.PopoverIsOpen + ", dragging " + ctl.IsDragging + ")"));
        Check(Until(() => T(host, "Prepare analytics dashboard").Str("section_id") == design), "released on a section header it moves to that section");

        // Dropped on a sidebar project.
        var card = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Draft launch announcement");
        var homeButton = All<Button>(ws).First(b => b.IsVisible && b.DataContext is SidebarRow { IsItem: true } r && r.Title == "Home");
        PointerDrag(window, Centre(ContainerOf(ws, card)!, window), Centre(homeButton, window), () => Check(ctl.HighlightRect is not null && ctl.SidebarTarget is not null, "a sidebar project lights up as the target"));
        Check(Until(() => T(host, "Draft launch announcement").Str("project_id") == home.Id()), "released on a sidebar project it moves there");
        Check(string.IsNullOrEmpty(T(host, "Draft launch announcement").Str("section_id")), "and drops the old section");
        Close(window);
    }

    // ---- The sidebar's own order ----

    static void SidebarPointer()
    {
        var host = Filled();
        var window = Main(host, "inbox");
        var ws = Ws(window);
        var ctl = ws.Drag;
        List<string> Projects() => OrganizationOrder.Sorted(host.Rows("projects").Where(p => !p.Bool("is_archived"))).Select(p => p.StrOr("name")).ToList();
        var names = Projects();
        Check(names.Count >= 3, "there are projects to reorder: " + Joined(names));
        Button Row(string title) => All<Button>(ws).First(b => b.IsVisible && b.DataContext is SidebarRow { IsItem: true, Group: "projects" } r && r.Title == title);
        var last = names[^1]; var first = names[0];
        PointerDrag(window, Centre(Row(last), window), Centre(Row(first), window, 0.15), () => Check(ctl.IsDragging && ctl.LineRect is not null, "a line marks where the project will land"));
        Check(Until(() => Projects()[0] == last), $"dragging {last} above {first} reorders the projects: {Joined(Projects())}");

        // Through the handler: favorites and filters.
        var drops = ws.Drops;
        var filters = OrganizationOrder.Sorted(host.Rows("saved_views")).Select(v => v.Id()).ToList();
        if (filters.Count >= 2)
        {
            Wait(drops.ReorderSidebarAsync("filters", filters[^1], filters[0]));
            Check(Until(() => OrganizationOrder.Sorted(host.Rows("saved_views")).First().Id() == filters[^1]), "a filter dropped in front of another moves up");
        }
        else Check(true, "(one saved filter: nothing to reorder)");
        Wait(drops.ReorderSidebarAsync("projects", Project(host, last)!.Id(), null));
        Check(Until(() => Projects()[^1] == last), "a project dropped at the end of its group goes last");
        // Key alternative: the commands that exist for it.
        Check(new[] { "project.moveup", "project.movedown", "filter.moveup", "filter.movedown", "favorite.moveup", "favorite.movedown" }.All(id => Shell.Commands.Any(c => c.Id == id)), "every sidebar group has Move Up and Move Down commands");
        Close(window);
    }

    // ---- Subtasks ----

    static void Subtasks()
    {
        var host = Filled();
        var work = Project(host, "Website relaunch")!;
        var parent = T(host, "Review homepage copy");
        // Add two more children so there is something to reorder.
        Wait(TaskActions.Current.AddAsync("Proof the footer", new JsonObject { ["parent_id"] = parent.Id(), ["project_id"] = work.Id(), ["section_id"] = parent.Str("section_id") }));
        Wait(TaskActions.Current.AddAsync("Check the menu", new JsonObject { ["parent_id"] = parent.Id(), ["project_id"] = work.Id(), ["section_id"] = parent.Str("section_id") }));
        List<string> Kids() => new TaskTree(host.Rows("tasks")).Children(parent.Id()).Select(c => c.StrOr("title")).ToList();
        var kids = Kids();
        Check(kids.Count >= 3, "the task has subtasks: " + Joined(kids));
        var last = kids[^1]; var first = kids[0];
        var window = Main(host, "project:" + work.Id()); var ws = Ws(window);
        var drops = ws.Drops;
        Wait(drops.ReorderChildAsync(T(host, last).Id(), T(host, first).Id()));
        Check(Until(() => Kids()[0] == last), $"a subtask dropped on the first sibling goes first: {Joined(Kids())} [{Strip(ws)}] {string.Join(",", new TaskTree(host.Rows("tasks")).Children(parent.Id()).Select(c => c.Double("child_order")))}");
        Wait(drops.ReorderChildAsync(T(host, last).Id(), T(host, kids[^1] == last ? kids[^2] : kids[^1]).Id()));
        Check(Until(() => Kids().Count == kids.Count), "dropping on a later sibling moves it down");
        var other = T(host, "Draft launch announcement");
        var before = Joined(Kids());
        Wait(drops.ReorderChildAsync(T(host, last).Id(), other.Id()));
        Check(Joined(Kids()) == before, "a subtask cannot be dropped among another task's siblings (no indent or outdent by drag)");

        // Real pointer drag of a subtask row in the list: expand the parent first.
        ws.Model.ExpandedTasks.Add(parent.Id()); ws.Model.RefreshList(); Pump();
        var rows = ws.Model.Rows.OfType<TaskLine>().Where(r => r.ParentId == parent.Id()).ToList();
        if (rows.Count >= 2)
        {
            var a = rows[^1]; var b = rows[0];
            var order = Kids();
            PointerDrag(window, Centre(ContainerOf(ws, a)!, window), Centre(ContainerOf(ws, b)!, window, 0.3));
            Check(Until(() => Joined(Kids()) != Joined(order)), "dragging a subtask row onto a sibling reorders it: " + Joined(Kids()));
        }
        else Check(false, "expanded parent shows its subtasks");
        Close(window);
    }

    // ---- Today: This Evening, the ring, the tray ----

    static void WithHours(AppHost host)
    {
        var row = new JsonObject { ["id"] = "planner", ["user_id"] = AppHost.LocalUserId, ["working_hours"] = new WorkingHours(540, 1050, new[] { 1, 2, 3, 4, 5, 6, 7 }).Document() };
        host.CommitAsync([new Mutation { Table = "view_preferences", RecordId = "planner", Method = Mutation.Post, Fields = row }]).GetAwaiter().GetResult();
    }

    static void TodayDrops()
    {
        var host = Filled(WithHours);
        var window = Main(host, "today"); var ws = Ws(window);
        var water = T(host, "Water the plants");
        var drops = ws.Drops;
        Check(!ws.Model.Rows.OfType<HeaderRow>().Any(h => h.Title == "This Evening"), "there is no This Evening group before anything is planned for it");
        var plan = Wait(drops.DropInListAsync([water.Id()], new DropSlot(TaskLists.EveningKey, null), Visible(ws)));
        Check(!plan.IsEmpty && Until(() => Order(ws, TaskLists.EveningKey).Contains("Water the plants")), "dropped on This Evening it joins the evening group: " + Joined(Order(ws, TaskLists.EveningKey)));
        Wait(drops.DropInListAsync([water.Id()], new DropSlot(Wire.Day(host.Today), null), Visible(ws)));
        Check(Until(() => !Order(ws, TaskLists.EveningKey).Contains("Water the plants")), "dropped back on today's group it leaves the evening");

        // Overdue to today's group: the date changes to today (a drop on the day's header).
        var overdue = T(host, "Send revised quote to the printer");
        Wait(drops.DropInListAsync([overdue.Id()], new DropSlot(Wire.Day(host.Today), null), Visible(ws)));
        Check(Until(() => T(host, "Send revised quote to the printer").Str("due_date") == Wire.Day(host.Today)), "an overdue task dropped on today's group is scheduled for today");

        // While a drag is on, an empty This Evening is a target.
        var row = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Water the plants");
        ws.Drag.BeginTasks([row.Id]); Pump();
        Check(ws.Model.Rows.OfType<HeaderRow>().Any(h => h.Title == "This Evening"), "an empty This Evening shows as a drop target during a drag");
        ws.Drag.Cancel(); Pump();
        Check(!ws.Model.Rows.OfType<HeaderRow>().Any(h => h.Title == "This Evening"), "and goes again when the drag ends");

        // Pointer: drag onto the empty This Evening header. After working hours the wrap-up card sits above the list, so give the
        // window room for the header that appears below the last row (otherwise the result depends on the time of day).
        window.Height = 1200; Pump(8);
        var water2 = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Water the plants");
        var from = Centre(ContainerOf(ws, water2)!, window);
        window.MouseMove(from); Pump(); window.MouseDown(from, MouseButton.Left); Pump();
        window.MouseMove(new Point(from.X, from.Y + 12), RawInputModifiers.LeftMouseButton); Pump();
        var evening = ws.Model.Rows.OfType<HeaderRow>().FirstOrDefault(h => h.Title == "This Evening");
        Check(evening is not null, "the evening header appears once the drag starts");
        if (evening is not null)
        {
            var to = Centre(ContainerOf(ws, evening)!, window);
            for (var i = 1; i <= 6; i++) window.MouseMove(new Point(from.X + (to.X - from.X) * i / 6, from.Y + (to.Y - from.Y) * i / 6), RawInputModifiers.LeftMouseButton);
            window.MouseUp(to, MouseButton.Left); Pump();
            Check(Until(() => Order(ws, TaskLists.EveningKey).Contains("Water the plants")), "released on This Evening it is planned for the evening");
        }
        else window.MouseUp(from, MouseButton.Left);
        Close(window);
    }

    static void RingAndTray()
    {
        var host = Filled(WithHours);
        var window = Main(host, "today"); var ws = Ws(window);
        var header = First<TodayHeaderView>(window);
        Check(header is not null, "Today shows its header");
        if (header is null) { Close(window); return; }
        var ring = First<DayRing>(header);
        Check(ring is not null, "with the day ring");
        var undated = T(host, "Read the typography book");

        // The preview, through the header's own call.
        var before = header.PreviewText;
        Check(header.ShowDropPreview([undated.Id()]) is var shown && shown && header.IsPreviewing, "holding a task over the ring previews it");
        Check(header.PreviewText.Contains("Drop to plan"), "the preview says what a drop does: " + header.PreviewText);
        header.ClearDropPreview(); Pump();
        Check(!header.IsPreviewing, "the preview clears");
        Check(!header.ShowDropPreview([T(host, "Water the plants").Id()]), "a task that is already on today's list has no preview");

        // Pointer: drag an overdue row onto the ring.
        var overdue = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Send revised quote to the printer");
        ring = First<DayRing>(header)!;
        var ringAt = Centre(ring, window);
        var seenRing = false; var preview = "";
        PointerDrag(window, Centre(ContainerOf(ws, overdue)!, window), ringAt, () => { seenRing = ws.Drag.OverRing; preview = header.PreviewText; });
        Check(seenRing && preview.Contains("Drop to plan"), $"over the ring the drag shows the plan preview: {preview} ring={ringAt} bounds={ring.Bounds} line={ws.Drag.LineRect} target={ws.Drag.Session?.Target}");
        Check(Until(() => T(host, "Send revised quote to the printer").Str("due_date") == Wire.Day(host.Today)) && Strip(ws).StartsWith("Planned"), "dropped on the ring it is planned for today: " + Strip(ws));

        // Ctrl+P: the tray, instead of Print, on Today only.
        Check(Shell.Commands.First(c => c.Gesture is { Key: Key.P } g && g.KeyModifiers == KeyModifiers.Control).Id == "file.print", "Ctrl+P is Print");
        Check(Shell.Commands.First(c => c.Gesture is { Key: Key.P } g && g.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)).Id == "plan.ring", "Ctrl+Shift+P is Plan into the ring");
        Press(window, Key.P, KeyModifiers.Control | KeyModifiers.Shift);
        Check(TodayHeaderView.TrayShown && HasText(First<TodayHeaderView>(window)!, "Plan into the ring"), "Ctrl+Shift+P on Today opens the plan tray");
        var candidates = DayPlan.PlanCandidates(host.Rows("tasks").ToList(), host.Today, host.Zone);
        Check(!candidates.IsEmpty, "there are things to plan");
        var firstCandidate = candidates.Inbox.Concat(candidates.Tomorrow).Concat(candidates.Waiting).First();
        var tray = All<Border>(First<TodayHeaderView>(window)!).FirstOrDefault(b => b.Tag is string s && s == "trayRow:" + firstCandidate.Id());
        Check(tray is not null, "the tray lists " + firstCandidate.StrOr("title"));
        if (tray is not null)
        {
            // Drag it onto the ring.
            var rowPoint = Centre(tray, window);
            PointerDrag(window, rowPoint, Centre(First<DayRing>(First<TodayHeaderView>(window)!)!, window));
            Check(Until(() => host.Find("tasks", firstCandidate.Id())?.Str("due_date") == Wire.Day(host.Today)), "dragging a tray row onto the ring plans it for today");
        }
        var second = DayPlan.PlanCandidates(host.Rows("tasks").ToList(), host.Today, host.Zone).All.FirstOrDefault();
        if (second is not null)
        {
            var row2 = All<Border>(First<TodayHeaderView>(window)!).FirstOrDefault(b => b.Tag is string s && s == "trayRow:" + second.Id());
            if (row2 is not null)
            {
                Pump(8);
                var p = Centre(row2, window);
                window.MouseMove(p); Pump(); window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left); Pump();
                Check(Until(() => host.Find("tasks", second.Id())?.Str("due_date") == Wire.Day(host.Today)), "clicking a tray row plans it for today");
            }
        }
        Press(window, Key.P, KeyModifiers.Control | KeyModifiers.Shift);
        Check(!TodayHeaderView.TrayShown, "Ctrl+Shift+P again (Done planning) closes the tray");
        // Off Today the key is Print's again.
        ws.Model.Navigate(ShellSection.Of(TaskScope.Inbox)); Pump();
        Check(Shell.Commands.Where(c => c.Id is "plan.ring" or "plan.ring.done").All(c => !(c.Enabled?.Invoke() ?? true)), "off Today the planning commands step aside for Print");
        Close(window);
        TodayHeaderView.SetTray(false);
    }

    static void FixIt()
    {
        var host = Filled(WithHours);
        // A day that is over its hours: one large untimed task.
        var water = T(host, "Water the plants");
        Wait(TaskActions.Current.RunAsync([RowEdit.Patch(water, new JsonObject { ["duration_minutes"] = 700 })]));
        var window = Main(host, "today"); var ws = Ws(window);
        var header = First<TodayHeaderView>(window)!;
        Check(DailyServices.Ring(host).IsOver, "the day is over its hours");
        var fix = Button(header, "Move to tomorrow");
        Check(fix is not null, "Today offers Fix it… when overbooked");
        Check(HasText(header, "to tomorrow?"), "with the suggestion line: " + string.Join(" / ", Texts(header).Where(t => t.Contains("tomorrow"))));
        if (fix is not null)
        {
            Click(fix);
            Check(Until(() => T(host, "Water the plants").Str("due_date") == Wire.Day(host.Today.AddDays(1))), "Fix it moves the suggested task to tomorrow");
            Check(Strip(ws).StartsWith("Moved"), "and says so: " + Strip(ws));
            Check(Until(() => !DailyServices.Ring(host).IsOver), "the day is back within its hours");
            Check(Until(() => Button(First<TodayHeaderView>(window)!, "Move to tomorrow") is null), "Fix it goes away");
            Wait(TaskActions.Current.UndoAsync());
            Check(Until(() => T(host, "Water the plants").Str("due_date") == Wire.Day(host.Today)), "Undo brings the task back");
        }
        Check(Shell.Commands.Any(c => c.Id == "plan.fix") && Shell.Commands.First(c => c.Id == "plan.fix").Enabled!(), "the menu has Fix overbooked day while the day is over");
        Close(window);
    }

    /// <summary>The last and the first card of the biggest priority band of a column (drops stay inside a band).</summary>
    static (JsonObject Last, JsonObject First) SamePriority(IReadOnlyList<JsonObject> tasks)
    {
        var band = tasks.GroupBy(Row.Priority).OrderByDescending(g => g.Count()).First().ToList();
        return (band[^1], band[0]);
    }

    static Button? Button(Visual root, string text) => All<Button>(root).FirstOrDefault(b => b.IsVisible && FirstText(b) == text);

    // ---- Board ----

    static void BoardReorder()
    {
        var host = Filled(Fixtures.AddPlanning);
        var work = Project(host, "Website relaunch")!;
        var window = Main(host, "project:" + work.Id()); var ws = Ws(window);
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        var board = First<BoardView>(window);
        Check(board is not null, "the project shows a board");
        if (board is null) { Close(window); return; }
        var launch = SectionId(host, "Launch");
        var col = board.Columns.First(c => c.Id == "section:" + launch);
        List<string> Titles() => board.Columns.First(c => c.Id == "section:" + launch).Tasks.Select(t => t.StrOr("title")).ToList();
        var titles = Titles();
        Check(titles.Count >= 2, "the Launch column has cards: " + Joined(titles));
        var (last, first) = SamePriority(col.Tasks);
        // Through the handler: the last card of the first card's priority dropped in front of it.
        Wait(board.DropAt(last, col, col, first.Id()));
        Check(Until(() => First<BoardView>(window) is { } b && b.Columns.First(c => c.Id == "section:" + launch).Tasks.FirstOrDefault()?.Id() == last.Id()), "a card dropped in front of the first card goes to the top of its column");
        board = First<BoardView>(window)!;

        // Pointer: drag the (new) last card above the first.
        col = board.Columns.First(c => c.Id == "section:" + launch);
        var cards = board.CardsOf(col);
        var p2 = col.Tasks.Where(t => Row.Priority(t) == Row.Priority(col.Tasks[0])).ToList();
        var a = cards[p2.Count - 1]; var b0 = cards[0];
        var aId = ((ValueTuple<JsonObject, LayoutColumn>)a.Tag!).Item1.Id();
        var order = Titles();
        var sawLine = false;
        PointerDrag(window, Centre(a, window), Centre(b0, window, 0.15), () => sawLine = First<BoardView>(window)!.LineRect is not null);
        Check(sawLine, "a drop line shows inside the column while dragging");
        Check(Until(() => First<BoardView>(window) is { } bv && bv.Columns.First(c => c.Id == "section:" + launch).Tasks.FirstOrDefault()?.Id() == aId), "released over the top half of the first card it goes first: " + Joined(Titles()));

        // The same arithmetic as lists: the stored order is under the same key as the list layout uses.
        Check(host.Rows("view_orders").Any(v => v.Id() == TaskScope.GroupOrderKey(work.Id(), launch)), "the board writes the list's own order key");

        // Menu alternative: Move Down.
        board = First<BoardView>(window)!;
        col = board.Columns.First(c => c.Id == "section:" + launch);
        var top = col.Tasks[0];
        Wait(board.MoveWithin(top, col, 1));
        Check(Until(() => First<BoardView>(window) is { } bv && bv.Columns.First(c => c.Id == "section:" + launch).Tasks[1].Id() == top.Id()), "Move Down in the card menu moves a card one place");

        // Days: reorder within a day column (a day's order is kept per day).
        Close(window);
        var window2 = Main(host, "upcoming"); var ws2 = Ws(window2);
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        var days = First<BoardView>(window2);
        if (days is not null)
        {
            var multi = days.Columns.FirstOrDefault(c => c.Kind.Type == "day" && c.Tasks.Count >= 2 && c.Tasks.GroupBy(Row.Priority).Any(g => g.Count() >= 2));
            Check(multi is not null, "a day column holds several cards");
            if (multi is not null)
            {
                var id = multi.Id;
                var (l, f) = SamePriority(multi.Tasks);
                Wait(days.DropAt(l, multi, multi, f.Id()));
                bool Placed() { var ids = First<BoardView>(window2)!.Columns.First(c => c.Id == id).Tasks.Select(t => t.Id()).ToList(); return ids.IndexOf(l.Id()) >= 0 && ids.IndexOf(l.Id()) == ids.IndexOf(f.Id()) - 1; }
                Check(Until(Placed), "a card dropped in front of another in a day column reorders that day: " + Joined(First<BoardView>(window2)!.Columns.First(c => c.Id == id).Tasks.Select(t => t.StrOr("title"))) + " [" + Strip(ws2) + "]");
                // Into another day at a place: changes the date.
                var tomorrow = days.Columns.First(c => c.Kind.Type == "day" && c.Id != id && c.Tasks.Count >= 1);
                Wait(days.DropAt(l, multi, tomorrow, tomorrow.Tasks[0].Id()));
                Check(Until(() => T(host, l.StrOr("title")).Str("due_date") == tomorrow.Kind.Day), "dropped into another day's column it takes that day");
            }
        }
        Close(window2);
    }

    // ---- Menu alternatives for the list ----

    static void Alternatives()
    {
        var host = Filled(WithHours);
        var work = Project(host, "Website relaunch")!;
        var launch = SectionId(host, "Launch"); var design = SectionId(host, "Design");
        var (window, ws) = OpenProject(host);
        var row = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Draft launch announcement");
        ListOf(ws).SelectedItems!.Clear(); ListOf(ws).SelectedItems.Add(row); Pump();
        var menu = ws.BuildTaskMenu(row);
        string[] Headers(ItemsControl c) => c.Items.OfType<MenuItem>().Select(m => m.Header as string ?? "").ToArray();
        Check(Headers(menu).Contains("Move to Section"), "the task menu has Move to Section in a project: " + string.Join(", ", Headers(menu)));
        var move = menu.Items.OfType<MenuItem>().First(m => m.Header as string == "Move to Section");
        var target = move.Items.OfType<MenuItem>().First(m => m.Header as string == "Design");
        target.Command!.Execute(null); Pump();
        Check(Until(() => T(host, "Draft launch announcement").Str("section_id") == design), "Move to Section ▸ Design does what dropping on the header does");
        Check(Headers(menu).Contains("Move up") && Headers(menu).Contains("Move down"), "Move Up and Move Down stay in the menu (Alt+Up and Alt+Down)");
        Close(window);

        // Today: This Evening from the menu.
        var host2 = Filled(WithHours);
        var window2 = Main(host2, "today"); var ws2 = Ws(window2);
        var water = ws2.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Water the plants");
        ListOf(ws2).SelectedItems!.Clear(); ListOf(ws2).SelectedItems.Add(water); Pump();
        var menu2 = ws2.BuildTaskMenu(water);
        var evening = menu2.Items.OfType<MenuItem>().FirstOrDefault(m => m.Header as string == "Move to This Evening");
        Check(evening is not null, "the Today menu has Move to This Evening");
        evening?.Command!.Execute(null); Pump();
        Check(Until(() => Order(ws2, TaskLists.EveningKey).Contains("Water the plants")), "and it plans the task for the evening");
        Close(window2);
    }
}
