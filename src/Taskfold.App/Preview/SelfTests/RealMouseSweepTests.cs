using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Board;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Detail;
using Taskfold.App.Views.Rows;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using CalendarMode = Taskfold.Core.CalendarMode;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// A sweep of the controls a user clicks every day, driven only by REAL headless mouse input (move, press, release on the top level at the point of the
/// control's centre), never by raising Click or running a command: a handler that swallows a real click (the "..." sentinel that overflowed) passes a test
/// that raises the event, and fails here.
/// </summary>
internal static class RealMouseSweepTests
{
    public static void Run()
    {
        Group("realmouse: list rows", ListRows);
        Group("realmouse: sidebar and toolbar", Shell_);
        Group("realmouse: task pop-up", TaskPopup);
        Group("realmouse: pop-up pickers", Pickers);
        Group("realmouse: capture composer", CaptureComposer);
        Group("realmouse: quick add window", QuickAdd);
        Group("realmouse: board", Board);
        Group("realmouse: calendar", CalendarCards);
        Group("realmouse: list headers and chevrons", Headers);
        Group("realmouse: subtask and comment menus", SubtaskMenus);
        Group("realmouse: tray flyout", Tray);
        Group("realmouse: settings", SettingsControls);
    }

    // ---- Input ----

    static Point Centre(Visual v, Visual root) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), root) ?? default;

    /// <summary>Moves the pointer over the control, presses and releases the button on it.</summary>
    static void Click(TopLevel top, Visual target, MouseButton button = MouseButton.Left, int clicks = 1)
    {
        var at = Centre(target, top);
        top.MouseMove(at, RawInputModifiers.None); Pump(2);
        for (var i = 0; i < clicks; i++)
        {
            var mods = button == MouseButton.Right ? RawInputModifiers.RightMouseButton : button == MouseButton.Left ? RawInputModifiers.LeftMouseButton : RawInputModifiers.None;
            top.MouseDown(at, button, mods); if (clicks == 1) Pump(2);
            // A press that closes the window it is in (the tray flyout opening a task) leaves nothing to release on.
            try { top.MouseUp(at, button, RawInputModifiers.None); } catch (ObjectDisposedException) { return; }
            if (clicks == 1) Pump(4);
        }
        if (clicks > 1) Pump(4);
    }

    static void Hover(TopLevel top, Visual target) { top.MouseMove(Centre(target, top), RawInputModifiers.None); Pump(3); }

    static void Away(TopLevel top) { top.MouseMove(new Point(top.Bounds.Width - 4, top.Bounds.Height - 4), RawInputModifiers.None); Pump(2); }

    /// <summary>Overlay popup hosts and popup roots currently showing content under the window.</summary>
    static List<Visual> Popups(TopLevel top) => top.GetVisualDescendants().Where(v => v is OverlayPopupHost or PopupRoot).ToList();

    static int PopupCount(TopLevel top) => Popups(top).Count;

    static int PopupItems(TopLevel top) => Popups(top).SelectMany(p => p.GetVisualDescendants()).OfType<MenuItem>().Count();

    /// <summary>Closes whatever popup is open (Escape) so the next check starts clean.</summary>
    static void Settle(TopLevel top) { for (var i = 0; i < 3 && PopupCount(top) > 0; i++) { Press(top, Key.Escape); Pump(3); } }

    /// <summary>A real click opens a popup (menu or flyout); a second real click on the same control closes it again.</summary>
    static void OpensAndToggles(TopLevel top, Control target, string what, Func<bool>? opened = null, int minItems = 0)
    {
        Settle(top);
        Click(top, target); Pump(3);
        var open = opened?.Invoke() ?? PopupCount(top) > 0;
        Check(open, what + ": a mouse click opens it (popups " + PopupCount(top) + ")");
        if (minItems > 0) Check(PopupItems(top) >= minItems, what + ": it shows its items (" + PopupItems(top) + ")");
        if (!open) return;
        // A tall menu can sit over its own button (the pointer is then on a menu item, not on the button): the second click is only meaningful when it reaches the button.
        var hit = top.InputHitTest(Centre(target, top)) as Visual;
        if (hit is not null && !(ReferenceEquals(hit, target) || target.IsVisualAncestorOf(hit) || hit.GetType().Name == "LightDismissOverlayLayer")) { Settle(top); return; }
        Click(top, target); Pump(4);
        var still = opened?.Invoke() ?? PopupCount(top) > 0;
        Check(!still, what + ": a second mouse click on it closes it (popups " + PopupCount(top) + ")");
        Settle(top);
    }

    // ---- List rows ----

    static void ListRows()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today"); window.Width = 1180; window.Height = 860; Pump(6);
        var ws = First<WorkspaceView>(window)!;
        var list = ws.FindControl<ListBox>("TaskList")!;
        TaskLine Line(string title) => ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == title);
        var gym = Line("Gym");
        Check(gym.HasDateButton, "the Gym row has a date button");
        Control Box(TaskLine l) => list.ContainerFromItem(l)!;

        // The ring: a click completes, a second click on the ring brings it back.
        CompletionLinger.Clear();
        var seconds = CompletionLinger.LingerSeconds; CompletionLinger.LingerSeconds = 600;
        try
        {
            var ring = All<CheckRing>(Box(gym)).First();
            Click(window, ring);
            Check(Until(() => Task(host, "Gym")!.Bool("completed")), "ring: a mouse click completes the task");
            ring = All<CheckRing>(Box(Line("Gym"))).First();
            Click(window, ring);
            Check(Until(() => !Task(host, "Gym")!.Bool("completed")), "ring: a second click un-completes it");
        }
        finally { CompletionLinger.LingerSeconds = seconds; CompletionLinger.Clear(); }
        Away(window); Pump(3);

        // The title: a click opens the pop-up; a click away closes it.
        var title = All<TextBlock>(Box(Line("Gym"))).First(t => t.Text == "Gym");
        Click(window, title); Pump(4);
        Check(ws.PopoverIsOpen && ws.OpenTaskId == gym.Id, "row title: a mouse click opens the task pop-up");
        Settle(window); if (ws.PopoverIsOpen) Press(window, Key.Escape); Pump(4);
        Check(!ws.PopoverIsOpen, "row title: Escape closes the pop-up");

        // Hover shows the actions; the Schedule button opens the date popover, a second click closes it.
        Hover(window, Box(Line("Gym")));
        var schedule = ws.RowAction(Line("Gym"), 0)!;
        Check(schedule.IsEffectivelyVisible && schedule.Parent?.Parent is Visual { Opacity: > 0.9 }, "hover strip: hovering a row shows its Schedule and ... buttons");
        OpensAndToggles(window, schedule, "Schedule button", () => PopupCount(window) > 0 && All<Avalonia.Controls.Calendar>(window).Any());
        Hover(window, Box(Line("Gym")));
        var more = ws.RowAction(Line("Gym"), 1)!;
        OpensAndToggles(window, more, "row ... button", null, 6);
        Away(window);

        // The date button.
        Hover(window, Box(Line("Gym")));
        var dateButton = All<Button>(Box(Line("Gym"))).First(b => b.Classes.Contains("rowDateButton"));
        OpensAndToggles(window, dateButton, "row date button", () => PopupCount(window) > 0 && All<Avalonia.Controls.Calendar>(window).Any());

        // A quick choice in the date popover, with the mouse: Tomorrow.
        Hover(window, Box(Line("Gym")));
        Click(window, ws.RowAction(Line("Gym"), 0)!); Pump(3);
        var tomorrow = All<Button>(window).FirstOrDefault(b => b.Tag as string == "Tomorrow" && b.IsEffectivelyVisible);
        Check(tomorrow is not null, "date popover: shows Tomorrow");
        if (tomorrow is not null)
        {
            Click(window, tomorrow); Pump(8);
            Check(Wire.ParseDay(Task(host, "Gym")!.Str("due_date")) == host.Today.AddDays(1), "date popover: a mouse click on Tomorrow reschedules the task");
            Check(PopupCount(window) == 0, "date popover: it closes after the choice");
        }
        Settle(window);

        // Right-click: the task menu opens with its items.
        var target = ws.Model.Rows.OfType<TaskLine>().First(r => !r.IsHeading && r.Title.Length > 0 && list.ContainerFromItem(r) is { IsEffectivelyVisible: true });
        Click(window, All<TextBlock>(Box(target)).First(t => t.Text == target.DisplayTitle), MouseButton.Right); Pump(4);
        Check(PopupCount(window) > 0 && PopupItems(window) >= 6, "row: a right-click opens the task menu with items (" + PopupItems(window) + ")");
        Check(ws.PopoverIsOpen == false, "row: a right-click does not open the pop-up");
        Settle(window);
        Close(window);
    }

    // ---- Sidebar and toolbar ----

    static void Shell_()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today"); window.Width = 1180; window.Height = 860; Pump(6);
        var ws = First<WorkspaceView>(window)!;
        Button Side(string title) => All<Button>(ws).First(b => b.IsEffectivelyVisible && b.DataContext is SidebarRow { IsItem: true } r && r.Title == title);

        // Sidebar items: a click goes there.
        foreach (var title in new[] { "Upcoming", "Inbox", "Calendar", "Habits", "Website relaunch", "Today" })
        {
            Click(window, Side(title)); Pump(6);
            Check(ws.Model.Sidebar.Any(r => r.IsSelected && r.Title == title), "sidebar: a mouse click on " + title + " opens it");
        }
        // A right-click on a project, a label and a filter opens its menu; on Inbox there is none.
        foreach (var (title, first) in new[] { ("Website relaunch", "Edit project"), ("deep-work", "Edit label") })
        {
            if (!All<Button>(ws).Any(b => b.IsEffectivelyVisible && b.DataContext is SidebarRow { IsItem: true } r && r.Title == title)) { Check(false, "sidebar has " + title); continue; }
            Settle(window);
            Click(window, Side(title), MouseButton.Right); Pump(4);
            Check(PopupCount(window) > 0 && Popups(window).SelectMany(p => p.GetVisualDescendants()).OfType<MenuItem>().Any(m => (m.Header as string ?? "").StartsWith(first)), "sidebar: a right-click on " + title + " opens its menu with " + first);
            Settle(window);
        }
        // Headers collapse and expand with a click.
        var labelsHeader = All<Button>(ws).First(b => b.IsEffectivelyVisible && b.DataContext is SidebarRow { IsHeader: true } r && r.Title == "Labels");
        Click(window, labelsHeader); Pump(4);
        Check(!ws.Model.Sidebar.Any(r => r.Title == "deep-work"), "sidebar: a click on the Labels header collapses it");
        Click(window, All<Button>(ws).First(b => b.IsEffectivelyVisible && b.DataContext is SidebarRow { IsHeader: true } r && r.Title == "Labels")); Pump(4);
        Check(ws.Model.Sidebar.Any(r => r.Title == "deep-work"), "sidebar: and a second click expands it");
        // The account and tools buttons open their menus and a second click closes them.
        OpensAndToggles(window, ws.FindControl<Button>("AccountButton")!, "account button", null, 2);
        OpensAndToggles(window, ws.FindControl<Button>("ToolsButton")!, "tools button", null, 2);

        // Toolbar.
        window.MouseMove(new Point(window.Bounds.Width / 2, window.Bounds.Height / 2)); Pump(2);
        OpensAndToggles(window, ws.FindControl<Button>("ViewButton")!, "view options button", null, 4);
        OpensAndToggles(window, ws.FindControl<Button>("MoreButton")!, "toolbar More button", null, 6);
        // New task: the composer opens.
        var capture = ws.FindControl<Border>("CaptureCard");
        Click(window, All<Button>(ws).First(b => b.IsEffectivelyVisible && Avalonia.Automation.AutomationProperties.GetName(b) == "New task" && b.Classes.Contains("tool")));
        Pump(4);
        Check(capture?.IsVisible == true, "toolbar: a mouse click on New task opens the composer");
        Press(window, Key.Escape); Pump(3);
        // Details: opens the selected task's pop-up and toggles it off again.
        var row = ws.Model.Rows.OfType<TaskLine>().First(r => !r.IsHeading && r.Title.Length > 0);
        ws.OpenTask(row.Id, false); Pump(6);
        ws.ClosePopover(); Pump(4);
        ws.FindControl<ListBox>("TaskList")!.SelectedItems!.Clear(); ws.FindControl<ListBox>("TaskList")!.SelectedItems!.Add(row); Pump(3);
        var details = ws.FindControl<Button>("DetailsButton")!;
        Click(window, details); Pump(6);
        Check(ws.PopoverIsOpen, "toolbar: a mouse click on Details opens the task pop-up");
        Click(window, details); Pump(6);
        Check(!ws.PopoverIsOpen, "toolbar: a second click on Details closes it");
        Settle(window);
        Close(window);
    }

    // ---- The task pop-up ----

    static void TaskPopup()
    {
        TaskDetailView.PreviewComments = true;
        var host = Filled(h => Fixtures.AddPlanning(h));
        var id = DetailFixtures.RichTask(host);
        var window = Main(host, "today"); window.Width = 1180; window.Height = 900; Pump(6);
        var ws = First<WorkspaceView>(window)!;
        try
        {
            ws.OpenTask(id); Pump(8);
            var view = ws.PopoverEditor!;
            Check(ws.PopoverIsOpen && view is not null, "pop-up: the task opened");
            // The ... button.
            OpensAndToggles(window, view.MoreButton, "pop-up ... button", () => view.MenuIsOpen, 5);
            Check(ws.PopoverIsOpen, "pop-up: it stays open after the ... menu was opened and closed with the mouse");
            // Pickers: each field row opens its picker and a second click closes it.
            foreach (var key in new[] { "when", "deadline", "priority", "project", "labels", "reminders", "estimate" })
            {
                view = ws.PopoverEditor!;
                if (view.RowButton(key) is not { } row) { Check(false, "pop-up: the " + key + " row exists"); continue; }
                row.BringIntoView(); Pump(3);
                OpensAndToggles(window, row, "pop-up " + key + " field", () => view.OpenPicker == key);
            }
            // + Add.
            view = ws.PopoverEditor!;
            if (view.RowButton("add") is { } add) { add.BringIntoView(); Pump(3); OpensAndToggles(window, add, "pop-up + Add", null, 3); }
            else Check(false, "pop-up: the + Add row exists");
            // Expand: opens the expanded view; its button closes it again.
            view = ws.PopoverEditor!;
            Click(window, view.ExpandButton); Pump(8);
            Check(ws.ExpandedIsOpen, "pop-up: a mouse click on Expand opens the expanded view");
            if (ws.ExpandedEditor is { } expanded)
            {
                OpensAndToggles(window, expanded.MoreButton, "expanded ... button", () => expanded.MenuIsOpen, 5);
                Click(window, expanded.ExpandButton); Pump(8);
                Check(!ws.ExpandedIsOpen, "pop-up: and the same button closes the expanded view");
            }
            // Open in a window.
            ws.OpenTask(id); Pump(8);
            Click(window, ws.PopoverEditor!.DetachButton); Pump(10);
            Check(DetailWindow.Windows.Count > 0, "pop-up: a mouse click on Open in a window opens the task window");
            if (DetailWindow.Windows.FirstOrDefault() is { } own)
            {
                var detached = First<TaskDetailView>(own)!;
                OpensAndToggles(own, detached.MoreButton, "task window ... button", () => detached.MenuIsOpen, 5);
                Click(own, detached.CloseButton); Pump(6);
                Check(!DetailWindow.Windows.Contains(own), "pop-up: the task window's close button closes it");
            }
        }
        finally
        {
            foreach (var w in DetailWindow.Windows.ToList()) Close(w);
            TaskDetailView.PreviewComments = false;
            CompletionLinger.Clear();
            Close(window);
        }
    }

    // ---- Pickers: choosing a value with the mouse ----

    static Button? InPicker(TaskDetailView view, string text)
        => view.PickerContent is { } body ? All<Button>(body).FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEnabled && FirstText(b) == text) : null;

    static void Pickers()
    {
        var host = Filled(h => Fixtures.AddPlanning(h));
        var id = DetailFixtures.RichTask(host);
        var window = Main(host, "today"); window.Width = 1180; window.Height = 900; Pump(6);
        var ws = First<WorkspaceView>(window)!;
        JsonObject Now() => host.Find("tasks", id)!;
        try
        {
            ws.OpenTask(id); Pump(8);
            TaskDetailView View() => ws.PopoverEditor!;
            void OpenField(string key) { Settle(window); Click(window, View().RowButton(key)!); Pump(3); Check(View().OpenPicker == key, "picker " + key + ": opened"); }

            // When: a quick choice, then a day on the calendar.
            OpenField("when");
            var tomorrow = InPicker(View(), "Tomorrow");
            Check(tomorrow is not null, "when picker: offers Tomorrow");
            if (tomorrow is not null) { Click(window, tomorrow); Pump(8); }
            Check(Until(() => Wire.ParseDay(Now().Str("due_date")) == host.Today.AddDays(1)), "when picker: a mouse click on Tomorrow sets the date");
            Check(View().OpenPicker is null, "when picker: it closes after the choice");
            OpenField("when");
            var target = host.Today.AddDays(3).ToDateTime(TimeOnly.MinValue);
            var day = All<CalendarDayButton>(View().PickerContent!).FirstOrDefault(b => b.IsEffectivelyVisible && b.DataContext is DateTime d && d.Date == target.Date && b.IsEnabled);
            Check(day is not null, "when picker: the calendar shows the day in three days");
            if (day is not null) { Click(window, day); Pump(8); }
            Check(Until(() => Wire.ParseDay(Now().Str("due_date")) == host.Today.AddDays(3)), "when picker: a mouse click on a calendar day sets it (" + Now().Str("due_date") + ")");

            // Priority.
            OpenField("priority");
            if (InPicker(View(), "Priority 1") is { } p1) { Click(window, p1); Pump(8); } else Check(false, "priority picker: offers Priority 1");
            Check(Until(() => Now().Int("priority", 4) == 1), "priority picker: a mouse click on Priority 1 sets it");

            // Project.
            OpenField("project");
            if (InPicker(View(), "Home") is { } home) { Click(window, home); Pump(8); } else Check(false, "project picker: offers Home");
            Check(Until(() => host.Find("projects", Now().StrOr("project_id"))?.StrOr("name") == "Home"), "project picker: a mouse click on Home moves the task");

            // Labels: a checkbox toggles with a click.
            OpenField("labels");
            var box = All<CheckBox>(View().PickerContent!).FirstOrDefault(c => c.IsEffectivelyVisible);
            var before = Now()["labels"]?.AsArray().Count ?? 0;
            Check(box is not null, "labels picker: has labels");
            if (box is not null) { var was = box.IsChecked == true; Click(window, box); Pump(8); Check(Until(() => (Now()["labels"]?.AsArray().Count ?? 0) == before + (was ? -1 : 1)), "labels picker: a mouse click on a label toggles it"); }
            Settle(window);

            // Estimate: a quick choice.
            OpenField("estimate");
            if (InPicker(View(), "15 min") is { } fifteen || (fifteen = All<Button>(View().PickerContent!).FirstOrDefault(b => FirstText(b).StartsWith("15"))) is not null) { Click(window, fifteen!); Pump(8); }
            else Check(false, "estimate picker: offers 15 minutes");
            Check(Until(() => Now().Int("duration_minutes", 0) == 15), "estimate picker: a mouse click on 15 minutes sets it (" + Now().Int("duration_minutes", 0) + ")");
            Settle(window);

            // + Add: Date item reveals the When row and opens its picker (task without a date first).
            Wait(TaskActions.Current.PatchAsync(Now(), new JsonObject { ["due_date"] = null, ["priority"] = 4 })); Pump(8);
            Settle(window);
            Click(window, View().RowButton("add")!); Pump(3);
            var addItem = Popups(window).SelectMany(p => p.GetVisualDescendants()).OfType<MenuItem>().FirstOrDefault(m => m.Header as string == "Priority");
            Check(addItem is not null, "+ Add: lists Priority");
            if (addItem is not null) { Click(window, addItem); Pump(8); }
            Check(Until(() => View().OpenPicker == "priority"), "+ Add: a mouse click on Priority reveals the row and opens its picker");
        }
        finally
        {
            foreach (var w in DetailWindow.Windows.ToList()) Close(w);
            Settle(window);
            CompletionLinger.Clear();
            Close(window);
        }
    }

    // ---- Composers ----

    static Button? ChipById(Visual root, string prefix) => All<Button>(root).FirstOrDefault(b => b.IsEffectivelyVisible && (Avalonia.Automation.AutomationProperties.GetAutomationId(b) ?? "").StartsWith(prefix, StringComparison.Ordinal));

    static void Chips(TopLevel window, Visual root, ComposerChips chips, TextBox box, string where)
    {
        Type(box, "Call Sam tomorrow p1 @errand");
        var date = ChipById(root, "chip-date");
        Check(date is not null, where + ": the date chip is on screen");
        if (date is not null)
        {
            OpensAndToggles(window, date, where + " date chip", () => chips.IsPicking && PopupCount(window) > 0);
            Click(window, date); Pump(3);
            var tomorrowAfter = All<Button>(window).Concat(Popups(window).SelectMany(p => p.GetVisualDescendants()).OfType<Button>()).FirstOrDefault(b => b.IsEffectivelyVisible && FirstText(b) == "Next week");
            Check(tomorrowAfter is not null, where + " date chip: the picker offers Next week");
            if (tomorrowAfter is not null) { Click(window, tomorrowAfter); Pump(5); }
            Check(chips.Effective.Str("due_date") == Wire.Day(RowDatePopover.DateWord("next week", AppHost.Current.Today, DayOfWeek.Monday)), where + " date chip: a mouse click on Next week picks it (" + chips.Effective.Str("due_date") + ")");
        }
        if (ChipById(root, "chip-priority") is { } priority)
        {
            OpensAndToggles(window, priority, where + " priority chip", () => chips.IsPicking && PopupCount(window) > 0);
        }
        else Check(false, where + ": the priority chip is on screen");
        // The x declines a typed word.
        var x = ChipById(root, "decline-label:");
        Check(x is not null, where + ": the label chip has an x");
        if (x is not null)
        {
            Click(window, x); Pump(4);
            Check(chips.State.Declined.Contains("labels"), where + ": a mouse click on the x declines the label");
        }
    }

    static void CaptureComposer()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today"); window.Width = 1180; window.Height = 860; Pump(6);
        var ws = First<WorkspaceView>(window)!;
        var box = ws.FindControl<TextBox>("CaptureBox")!;
        var card = ws.FindControl<Border>("CaptureCard")!;
        try
        {
            ws.NewTask(); Pump(5);
            Chips(window, card, ws.CaptureComposer, box, "capture");
            Settle(window);
            // Add task, with a real click.
            Type(box, "Order paper clips");
            Click(window, ButtonNamed(card, "Add task")!); Pump(6);
            Check(Until(() => Task(host, "Order paper clips") is not null), "capture: a mouse click on Add task adds the task");
            // Cancel.
            ws.NewTask(); Pump(4);
            Click(window, ButtonNamed(card, "Cancel")!); Pump(4);
            Check(!card.IsVisible, "capture: a mouse click on Cancel closes the composer");
            // The list's "New task" row.
            var add = ws.FindControl<ListBox>("TaskList")!.GetVisualDescendants().OfType<StackPanel>().FirstOrDefault(p => p.Cursor?.ToString() == "Hand" && p.Children.OfType<TextBlock>().Any(t => t.Text == "New task"));
            if (add is not null) { add.BringIntoView(); Pump(3); Click(window, add); Pump(5); Check(card.IsVisible, "capture: a mouse click on the New task row opens the composer"); Press(window, Key.Escape); Pump(3); }
        }
        finally { Settle(window); Close(window); }
    }

    static void QuickAdd()
    {
        var host = Filled(Fixtures.AddPlanning);
        QuickAddWindow.Open(); Pump(6);
        var window = QuickAddWindow.Current!;
        try
        {
            var box = window.FindControl<TextBox>("Box")!;
            Chips(window, window, window.Composer, box, "quick add");
            Settle(window);
            // The destination button opens the project menu; a second click closes it; a project can be picked.
            var project = window.FindControl<Button>("ProjectButton")!;
            OpensAndToggles(window, project, "quick add project button", null, 3);
            Click(window, project); Pump(3);
            var home = Popups(window).SelectMany(p => p.GetVisualDescendants()).OfType<MenuItem>().FirstOrDefault(m => m.Header as string == "Home");
            Check(home is not null, "quick add project menu: lists Home");
            if (home is not null) { Click(window, home); Pump(4); }
            Check(window.Composer.Effective.Str("project_id") == Project(host, "Home")!.Id(), "quick add project menu: a mouse click on Home picks it");
            Type(box, "Mouse added task");
            Click(window, window.FindControl<Button>("AddButton")!); Pump(6);
            Check(Until(() => Task(host, "Mouse added task") is not null), "quick add: a mouse click on Add task adds the task");
        }
        finally { foreach (var w in OpenDialogs()) Close(w); Close(QuickAddWindow.Current); }
    }

    // ---- Board and calendar ----

    static Border? CardOf(Visual root, string title) => All<Border>(root).FirstOrDefault(b => b.Tag is ValueTuple<JsonObject, LayoutColumn> t && t.Item1.StrOr("title") == title);

    static Button Named(Visual root, string tag) => All<Button>(root).First(b => b.Tag as string == tag);

    static void Board()
    {
        var host = Filled(h => { Fixtures.AddPlanning(h); Preview.RowPartsPreviews.Decorate(h); });
        var window = Main(host, "today"); window.Width = 1180; window.Height = 1300; Pump(6);
        var ws = First<WorkspaceView>(window)!;
        ws.Model.Navigate(ShellSection.Of(TaskScope.Today)); Pump();
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        try
        {
            var board = First<BoardView>(window)!;
            var card = CardOf(board, "Review homepage copy");
            Check(card is not null, "board: the card is on screen");
            if (card is null) return;
            Hover(window, card);
            OpensAndToggles(window, Named(card, "more-actions"), "board card more button", () => TaskCardParts.LastMenu is { IsOpen: true }, 5);
            Away(window);
            // Schedule and the date popover.
            card = CardOf(First<BoardView>(window)!, "Review homepage copy")!;
            Hover(window, card);
            OpensAndToggles(window, Named(card, "schedule"), "board card Schedule button", () => PopupCount(window) > 0 && All<Avalonia.Controls.Calendar>(window).Any());
            // Right-click on the card.
            card = CardOf(First<BoardView>(window)!, "Review homepage copy")!;
            Click(window, card, MouseButton.Right); Pump(4);
            Check(PopupCount(window) > 0 && PopupItems(window) >= 6, "board: a right-click on a card opens the task menu (" + PopupItems(window) + ")");
            Settle(window);
            // A click on the card opens the task.
            card = CardOf(First<BoardView>(window)!, "Review homepage copy")!;
            var opened = new List<string>(); var was = Shell.OpenTask;
            Shell.OpenTask = id => opened.Add(id);
            try
            {
                var title = All<TextBlock>(card).First(t => t.Text == "Review homepage copy");
                Click(window, title); Pump(5);
                Check(opened.Count > 0 || ws.PopoverIsOpen, "board: a mouse click on a card opens the task");
            }
            finally { Shell.OpenTask = was; }
            Settle(window); if (ws.PopoverIsOpen) { Press(window, Key.Escape); Pump(3); }
            // The ring.
            CompletionLinger.Clear(); var seconds = CompletionLinger.LingerSeconds; CompletionLinger.LingerSeconds = 600;
            try
            {
                var other = CardOf(First<BoardView>(window)!, "Call the bank");
                if (other is not null)
                {
                    Click(window, All<CheckRing>(other).First());
                    Check(Until(() => Task(host, "Call the bank")!.Bool("completed")), "board: a mouse click on a card's ring completes it");
                    other = CardOf(First<BoardView>(window)!, "Call the bank")!;
                    Click(window, All<CheckRing>(other).First());
                    Check(Until(() => !Task(host, "Call the bank")!.Bool("completed")), "board: a second click on the ring undoes it");
                }
            }
            finally { CompletionLinger.LingerSeconds = seconds; CompletionLinger.Clear(); }
        }
        finally { Settle(window); Close(window); }
    }

    static void CalendarCards()
    {
        var host = Filled(h => { Fixtures.AddPlanning(h); Preview.RowPartsPreviews.Decorate(h); });
        var window = Main(host, "calendar"); window.Width = 1600; window.Height = 1300; Pump(6);
        var cal = First<CalendarSection>(window)!;
        try
        {
            foreach (var (text, mode) in new[] { ("Day", CalendarMode.Day), ("Week", CalendarMode.Week), ("Month", CalendarMode.Month), ("Year", CalendarMode.Year), ("Week", CalendarMode.Week) })
            {
                var pill = ButtonNamed(window, text);
                if (pill is null) { Check(false, "calendar: the " + text + " switch exists"); continue; }
                Click(window, pill); Pump(6);
                Check(cal.Mode == mode, "calendar: a mouse click on " + text + " switches to it");
            }
            cal.GoToToday(); Pump(8);
            var columns = First<DayColumnsView>(cal)!;
            bool OnScreen(Control c) => c.Bounds.Height > 0 && Centre(c, window) is { } p && p.Y > 0 && p.Y < window.Height && p.X > 0 && p.X < window.Width;
            var card = All<Border>(columns).FirstOrDefault(b => b.Tag is JsonObject t && !t.Bool("completed") && b.ContextMenu is not null && OnScreen(b));
            Check(card is not null, "calendar: the week shows task cards");
            if (card is null) return;
            var task = (JsonObject)card.Tag!;
            Hover(window, card);
            OpensAndToggles(window, Named(card, "more-actions"), "week card more button", () => TaskCardParts.LastMenu is { IsOpen: true }, 5);
            card = All<Border>(First<DayColumnsView>(cal)!).First(b => b.Tag is JsonObject t && t.Id() == task.Id());
            Click(window, card, MouseButton.Right); Pump(4);
            Check(PopupCount(window) > 0 && PopupItems(window) >= 6, "calendar: a right-click on a week card opens the task menu (" + PopupItems(window) + ")");
            Settle(window);
            card = All<Border>(First<DayColumnsView>(cal)!).First(b => b.Tag is JsonObject t && t.Id() == task.Id());
            var opened = new List<string>(); var was = Shell.OpenTask;
            Shell.OpenTask = id => opened.Add(id);
            try { Click(window, card, clicks: 2); Pump(5); Check(opened.Contains(task.Id()), "calendar: a double-click on a week card opens the task"); }
            finally { Shell.OpenTask = was; }
        }
        finally { Settle(window); Close(window); }
    }

    // ---- Tray flyout ----

    static void Tray()
    {
        var host = Filled(Fixtures.AddPlanning);
        var flyout = TrayFlyout.ForPreview();
        flyout.Show(); Pump(6);
        try
        {
            var row = All<Border>(flyout).First(b => b.Classes.Contains("trayRow"));
            var data = (TrayRow)row.DataContext!;
            Hover(flyout, row);
            var more = All<Button>(row).First(b => b.Classes.Contains("rowAction"));
            Check(more.IsEffectivelyVisible, "tray: hovering a row shows its ... button");
            OpensAndToggles(flyout, more, "tray row ... button", () => flyout.OpenMenu is { IsOpen: true }, 5);
            Click(flyout, row, MouseButton.Right); Pump(4);
            Check(flyout.OpenMenu is { IsOpen: true, Items.Count: > 5 }, "tray: a right-click on a row opens the task menu");
            flyout.OpenMenu?.Close(); Pump(3);
            var opened = new List<string>(); var was = Shell.OpenTask;
            Shell.OpenTask = id => opened.Add(id);
            try
            {
                var title = All<TextBlock>(row).First(t => t.Text == data.Title);
                Click(flyout, title); Pump(6);
                Check(opened.Contains(data.Task.Id()), "tray: a mouse click on a row's title opens the task");
            }
            finally { Shell.OpenTask = was; }
        }
        finally { Close(flyout); }
    }

    // ---- Settings ----

    static void SettingsControls()
    {
        var host = Filled(Fixtures.AddDaily);
        var settings = host.Settings;
        var view = new SettingsView(SettingsTab.General);
        var window = Show(view, 700, 760); Pump(6);
        try
        {
            // The sidebar pages: a click on each opens it.
            foreach (var page in new[] { "Appearance", "Desktop", "Planning", "General" })
            {
                var item = All<ListBoxItem>(view).FirstOrDefault(i => i.DataContext is SettingsView.Page p && p.Title == page);
                if (item is null) { Check(false, "settings: the sidebar lists " + page); continue; }
                Click(window, item); Pump(5);
                Check(All<TextBlock>(view).Any(t => t.Classes.Contains("contentTitle") && t.Text == page), "settings: a mouse click on " + page + " opens that page");
            }
            // A switch: a click flips it and stores it, a second click flips it back.
            var sound = InRow<ToggleSwitch>(view, "Play sound on completion")!;
            var was = settings.Bool(AppSettings.PlayCompletionSound, true);
            sound.BringIntoView(); Pump(3);
            Click(window, sound); Pump(4);
            Check(settings.Bool(AppSettings.PlayCompletionSound, true) == !was, "settings: a mouse click on a switch flips and stores it");
            Click(window, sound); Pump(4);
            Check(settings.Bool(AppSettings.PlayCompletionSound, true) == was, "settings: a second click flips it back");
            // A drop-down: a click opens it, a click on a choice picks it.
            var combo = InRow<ComboBox>(view, "Start view")!;
            combo.BringIntoView(); Pump(3);
            Click(window, combo); Pump(4);
            Check(combo.IsDropDownOpen, "settings: a mouse click on a drop-down opens it");
            var choice = Popups(window).SelectMany(p => p.GetVisualDescendants()).OfType<ComboBoxItem>().FirstOrDefault(i => i.DataContext as string == "Inbox" || i.Content as string == "Inbox");
            Check(choice is not null, "settings: the drop-down lists Inbox");
            if (choice is not null) { Click(window, choice); Pump(5); }
            Check(settings.String(AppSettings.DefaultView, "") == "inbox", "settings: a mouse click on a choice stores it (" + settings.String(AppSettings.DefaultView, "") + ")");
        }
        finally { Close(window); }
    }

    static T? InRow<T>(Visual root, string title) where T : class
        => All<Grid>(root).Where(g => All<TextBlock>(g).Any(t => t.Text == title) && All<T>(g).Any())
            .OrderBy(g => g.GetVisualDescendants().Count()).Select(g => All<T>(g).First()).FirstOrDefault();

    // ---- List headers, chevrons, Reschedule ----

    static void Headers()
    {
        var host = Filled(h => { Fixtures.AddPlanning(h); Preview.RowPartsPreviews.Decorate(h); });
        var window = Main(host, "today"); window.Width = 1180; window.Height = 1300; Pump(8);
        var ws = First<WorkspaceView>(window)!;
        var list = ws.FindControl<ListBox>("TaskList")!;
        try
        {
            // The expand chevron of a task with subtasks.
            var parent = ws.Model.Rows.OfType<TaskLine>().FirstOrDefault(r => r.HasChildren);
            Check(parent is not null, "list: a task with subtasks is on the list");
            if (parent is not null)
            {
                var was = ws.Model.ExpandedTasks.Contains(parent.Id);
                var chevron = All<Button>(list.ContainerFromItem(parent)!).First(b => b.Content is ChevronIcon);
                Click(window, chevron); Pump(5);
                Check(ws.Model.ExpandedTasks.Contains(parent.Id) != was, "list: a mouse click on the chevron expands or folds the subtasks");
                chevron = All<Button>(list.ContainerFromItem(ws.Model.Rows.OfType<TaskLine>().First(r => r.Id == parent.Id))!).First(b => b.Content is ChevronIcon);
                Click(window, chevron); Pump(5);
                Check(ws.Model.ExpandedTasks.Contains(parent.Id) == was, "list: and a second click puts it back");
            }
            // A day or group header folds on a click and unfolds on the next.
            var header = ws.Model.Rows.OfType<HeaderRow>().FirstOrDefault(h => h.IsNormal && !h.ShowsReschedule);
            if (header is not null)
            {
                var key = "list:" + header.Id;
                var box = All<Grid>(list).First(g => g.Classes.Contains("groupHeader") && g.DataContext is HeaderRow r && r.Id == header.Id);
                var title = All<TextBlock>(box).First(t => t.Classes.Contains("groupTitle"));
                Click(window, title); Pump(5);
                Check(ws.Model.CollapsedHeaders.Contains(key), "list: a mouse click on a group header folds it");
                box = All<Grid>(list).First(g => g.Classes.Contains("groupHeader") && g.DataContext is HeaderRow r && r.Id == header.Id);
                Click(window, All<TextBlock>(box).First(t => t.Classes.Contains("groupTitle"))); Pump(5);
                Check(!ws.Model.CollapsedHeaders.Contains(key), "list: and the next click unfolds it");
            }
            else Check(false, "list: a group header is on the list");
            // Overdue's Reschedule button.
            var overdue = ws.Model.Rows.OfType<HeaderRow>().FirstOrDefault(h => h.ShowsReschedule);
            Check(overdue is not null, "list: Overdue offers Reschedule");
            if (overdue is not null)
            {
                var button = All<Button>(list).First(b => b.IsEffectivelyVisible && b.Content as string == "Reschedule");
                var late = host.Rows("tasks").Count(t => !t.Bool("completed") && Wire.ParseDay(t.Str("due_date")) is { } d && d < host.Today);
                Click(window, button); Pump(10);
                var strip = ws.FindControl<TextBlock>("StripText")!;
                var after = host.Rows("tasks").Count(t => !t.Bool("completed") && Wire.ParseDay(t.Str("due_date")) is { } d && d < host.Today);
                Check(after < late || OpenDialogs().Count > 0 || strip.Text?.Length > 0, "list: a mouse click on Reschedule does something (" + late + " overdue before, " + after + " after, strip '" + strip.Text + "')");
                foreach (var d in OpenDialogs()) Close(d);
            }
        }
        finally { Settle(window); Close(window); }

        // Upcoming: a day's + opens the composer for that day.
        var host2 = Filled(h => { Fixtures.AddPlanning(h); Preview.RowPartsPreviews.Decorate(h); });
        var up = Main(host2, "upcoming"); up.Width = 1180; up.Height = 1600; Pump(8);
        try
        {
            var uws = First<WorkspaceView>(up)!;
            var plus = All<Button>(uws.FindControl<ListBox>("TaskList")!).FirstOrDefault(b => b.IsEffectivelyVisible && b.Classes.Contains("dayAdd"));
            Check(plus is not null, "upcoming: a day header offers +");
            if (plus is not null)
            {
                Hover(up, plus.Parent as Visual ?? plus);
                Click(up, plus); Pump(6);
                Check(uws.FindControl<Border>("CaptureCard")!.IsVisible, "upcoming: a mouse click on a day's + opens the composer");
                Press(up, Key.Escape); Pump(3);
            }
        }
        finally { Settle(up); Close(up); }
    }

    // ---- Subtask and comment ... buttons: the second click closes ----

    static void SubtaskMenus()
    {
        TaskDetailView.PreviewComments = true;
        var host = Filled(h => Fixtures.AddPlanning(h));
        var id = DetailFixtures.RichTask(host);
        var window = Main(host, "today"); window.Width = 1180; window.Height = 1300; Pump(6);
        var ws = First<WorkspaceView>(window)!;
        try
        {
            ws.OpenTask(id); Pump(8);
            var view = ws.PopoverEditor!;
            var row = All<Border>(view).First(b => b.Classes.Contains("hoverrow") && b.Tag is string);
            row.BringIntoView(); Pump(3);
            Hover(window, row);
            var more = All<Button>(row).First(b => b.Tag as string == "subtaskMore");
            OpensAndToggles(window, more, "subtask ... button", () => more.ContextMenu is { IsOpen: true }, 5);
            Check(ws.PopoverIsOpen, "subtask ... button: the pop-up is still open after the menu closed");
            view.Scroller.Offset = default; Pump(2);
            if (All<Border>(view).FirstOrDefault(b => b.Tag as string == "commentRow") is { } comment)
            {
                comment.BringIntoView(); Pump(3);
                Hover(window, comment);
                var cm = All<Button>(comment).First(b => b.Tag as string == "commentMore");
                OpensAndToggles(window, cm, "comment ... button", () => cm.ContextMenu is { IsOpen: true }, 1);
            }
            else Check(false, "a comment row exists");
        }
        finally
        {
            TaskDetailView.PreviewComments = false; Settle(window); CompletionLinger.Clear(); Close(window);
        }
    }
}
