using System;
using System.Collections.Generic;
using System.Linq;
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
using Taskfold.App.Views.Detail;
using Taskfold.Core;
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
            top.MouseDown(at, button, mods); Pump(2);
            top.MouseUp(at, button, RawInputModifiers.None); Pump(4);
        }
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
}
