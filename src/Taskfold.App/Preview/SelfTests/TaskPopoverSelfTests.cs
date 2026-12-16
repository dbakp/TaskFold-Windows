using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The task popover (the Mac's TaskDetailPresenter): opening, following, closing, detaching, and what it does with several tasks.</summary>
internal static class TaskPopoverSelfTests
{
    public static void Run() => Group("task popover", Popover);

    static void Popover()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var list = ws.FindControl<ListBox>("TaskList")!;
        var rows = ws.Model.Rows.OfType<TaskLine>().Where(r => r.Depth == 0).Take(4).ToList();
        Check(rows.Count >= 3, "the list has tasks to open");
        // The right end of the row: the card covers the rows below the one it shows, but not their right ends.
        Point Title(TaskLine row, double x = 0)
        {
            var c = list.ContainerFromItem(row)!;
            return c.TranslatePoint(new Point(x > 0 ? x : Math.Max(120, c.Bounds.Width - 70), Math.Min(18, c.Bounds.Height / 2)), window) ?? default;
        }
        void Click(TaskLine row, RawInputModifiers mods = RawInputModifiers.None)
        {
            var at = Title(row);
            window.MouseMove(at); Pump();
            window.MouseDown(at, MouseButton.Left, mods); Pump();
            window.MouseUp(at, MouseButton.Left, mods); Pump();
        }
        bool InCard() => ws.PopoverCard is { } card && window.FocusManager?.GetFocusedElement() is Visual f && card.IsVisualAncestorOf(f);
        bool InList() => window.FocusManager?.GetFocusedElement() is Visual f && (f == list || list.IsVisualAncestorOf(f));
        void CloseIt() { if (ws.PopoverIsOpen) Press(window, Key.Escape); Pump(); }

        // A plain click opens it on release, the keyboard stays with the list.
        Click(rows[0]);
        Check(ws.PopoverIsOpen && ws.OpenTaskId == rows[0].Id, "a single click opens the popover of the row");
        Check(ws.PopoverCard!.Bounds.Width == WorkspaceView.PopoverWidth, "it is 440 px wide (" + ws.PopoverCard.Bounds.Width + ")");
        Check(!InCard() && InList(), "a click leaves the keyboard with the list");
        var rowBox = list.ContainerFromItem(rows[0])!.TranslatePoint(default, window)!.Value;
        var cardTop = ws.PopoverCard.TranslatePoint(default, window)!.Value.Y;
        var rowHeight = list.ContainerFromItem(rows[0])!.Bounds.Height;
        Check(cardTop >= rowBox.Y + rowHeight || cardTop + ws.PopoverCard.Bounds.Height <= rowBox.Y, "it sits under its row, or above it when there is no room below, never over it (card " + cardTop + "+" + ws.PopoverCard.Bounds.Height + ", row " + rowBox.Y + "+" + rowHeight + ")");
        Check(ws.PopoverCard.Bounds.Height <= window.Height * 0.7 + 1, "it is no taller than 70% of the window (" + ws.PopoverCard.Bounds.Height + ")");
        Check(First<TaskDetailView>(ws.PopoverCard) is not null && !list.IsVisualAncestorOf(ws.PopoverCard), "the card holds the task editor, outside the list");
        Check(ws.FindControl<Border>("Inspector") is null, "the inspector column is gone");

        // Arrow keys move the selection and the popover with it, with no close and reopen.
        var card = ws.PopoverCard;
        Press(window, Key.Down);
        Check(Until(() => ws.OpenTaskId == rows[1].Id), "the Down arrow moves the popover to the next task");
        Check(ReferenceEquals(ws.PopoverCard, card), "the same card moves (no close and reopen)");
        Check(InList(), "and the keyboard is still in the list");
        Click(rows[2]);
        Check(ws.OpenTaskId == rows[2].Id, "clicking another row moves it there");

        // Ctrl+Down and Ctrl+Up go through the visible order.
        var ids = Views.Detail.DetailHooks.VisibleTaskIds!.Invoke().ToList();
        var at = ids.IndexOf(rows[2].Id);
        Press(window, Key.Up, KeyModifiers.Control);
        Check(Until(() => ws.OpenTaskId == ids[at - 1]), "Ctrl+Up shows the previous task");
        Press(window, Key.Down, KeyModifiers.Control);
        Check(Until(() => ws.OpenTaskId == ids[at]), "Ctrl+Down shows the next task");
        Check(Selected(list).Select(r => r.Id).SequenceEqual([ids[at]]), "the list selection follows");

        // Esc closes; the keyboard goes back to the list.
        CloseIt();
        Check(!ws.PopoverIsOpen && ws.OpenTaskId is null, "Esc closes the popover");
        Check(InList(), "the keyboard returns to the list");

        // Enter opens it with the title focused; Esc saves what was typed and closes.
        Click(rows[1]); CloseIt();
        Press(window, Key.Enter);
        Check(Until(() => ws.PopoverIsOpen && InCard()), "Enter opens the popover with the keyboard inside it");
        var title = All<TextBox>(ws.PopoverCard!).First(b => b.Text == rows[1].Title);
        Check(window.FocusManager?.GetFocusedElement() == title, "the title has the focus");
        title.Text = rows[1].Title + " (renamed)"; Pump();
        title.CaretIndex = title.Text.Length; Pump(); // typing leaves the caret at the end; a set text leaves it behind, inside a word whose suggestions would take the Esc
        Press(window, Key.Escape);
        Check(!ws.PopoverIsOpen, "Esc closes it from the title");
        Check(host.Find("tasks", rows[1].Id)?.StrOr("title") == rows[1].Title + " (renamed)", "closing saved the pending edit");
        Check(InList(), "the keyboard is back in the list");
        rows = ws.Model.Rows.OfType<TaskLine>().Where(r => r.Depth == 0).Take(4).ToList();

        // A double-click opens it with the title focused too.
        {
            var at2 = Title(rows[0]);
            window.MouseMove(at2); Pump();
            window.MouseDown(at2, MouseButton.Left); window.MouseUp(at2, MouseButton.Left); Pump();
            window.MouseDown(at2, MouseButton.Left, RawInputModifiers.None); window.MouseUp(at2, MouseButton.Left); Pump();
            Check(Until(() => ws.PopoverIsOpen && ws.OpenTaskId == rows[0].Id), "a double-click opens the popover");
            Check(Until(InCard), "...with the keyboard in it");
        }
        CloseIt();

        // A press that becomes a drag never opens it, and closes one that is open.
        {
            var from = Title(rows[1], 300); var to = new Point(from.X + 30, from.Y + 90);
            window.MouseMove(from); Pump();
            window.MouseDown(from, MouseButton.Left); Pump();
            for (var i = 1; i <= 6; i++) { window.MouseMove(new Point(from.X + (to.X - from.X) * i / 6, from.Y + (to.Y - from.Y) * i / 6), RawInputModifiers.LeftMouseButton); Pump(1); }
            window.MouseUp(to, MouseButton.Left); Pump();
            Check(!ws.PopoverIsOpen, "a press that became a drag does not open the popover");
            rows = ws.Model.Rows.OfType<TaskLine>().Where(r => r.Depth == 0).Take(4).ToList();
            Click(rows[0]);
            Check(ws.PopoverIsOpen, "(a click opens it again)");
            System.Threading.Thread.Sleep(700);
            from = Title(rows[0]);
            window.MouseMove(from); Pump();
            window.MouseDown(from, MouseButton.Left); Pump();
            for (var i = 1; i <= 4; i++) { window.MouseMove(new Point(from.X, from.Y + 12 * i), RawInputModifiers.LeftMouseButton); Pump(1); }
            Check(!ws.PopoverIsOpen, "a drag closes an open popover");
            window.MouseUp(new Point(from.X, from.Y + 48), MouseButton.Left); Pump();
            Check(!ws.PopoverIsOpen, "and it stays closed after the drop");
            rows = ws.Model.Rows.OfType<TaskLine>().Where(r => r.Depth == 0).Take(4).ToList();
        }

        // Ctrl-click (several tasks) does not open the single-task popover and closes an open one.
        Click(rows[0]); Check(ws.PopoverIsOpen, "(open again)");
        Click(rows[1], RawInputModifiers.Control);
        Check(Selected(list).Count == 2, "Ctrl-click adds to the selection");
        Check(!ws.PopoverIsOpen, "several selected tasks close the single-task popover");
        CloseIt();
        Click(rows[2], RawInputModifiers.Control);
        Check(!ws.PopoverIsOpen && Selected(list).Count == 3, "Ctrl-click opens nothing");
        Click(rows[3], RawInputModifiers.Shift);
        Check(!ws.PopoverIsOpen, "Shift-click opens nothing either");
        Press(window, Key.Escape);

        // A click elsewhere in the window closes it, not a click inside it and not one on another row.
        Click(rows[0]);
        Check(ws.PopoverIsOpen, "(open again)");
        var inside = ws.PopoverCard!.TranslatePoint(new Point(200, 6), window)!.Value;
        window.MouseMove(inside); window.MouseDown(inside, MouseButton.Left); window.MouseUp(inside, MouseButton.Left); Pump();
        Check(ws.PopoverIsOpen, "a click inside the popover keeps it open");
        var search = ws.FindControl<Taskfold.App.Controls.ToolbarSearchBox>("SearchBox")!;
        var outside = search.TranslatePoint(new Point(20, 8), window)!.Value;
        window.MouseMove(outside); window.MouseDown(outside, MouseButton.Left); window.MouseUp(outside, MouseButton.Left); Pump();
        Check(!ws.PopoverIsOpen, "a click elsewhere in the window closes it");

        // The wheel over the list keeps the card while its row is still in view, and closes it once the row has scrolled away.
        Click(rows[0]); Check(ws.PopoverIsOpen, "(open again)");
        window.MouseWheel(Title(rows[0]), new Vector(0, -1)); Pump();
        Check(ws.PopoverIsOpen, "the wheel over the list does not close the card while its row is in view");
        var scroller = ws.FindControl<ScrollViewer>("ListScroll")!;
        var oldHeight = window.Height;
        window.Height = 260; Pump(6);
        Click(rows[0]);
        if (scroller.Extent.Height - scroller.Viewport.Height > 60 && ws.PopoverIsOpen)
        {
            scroller.Offset = new Vector(0, scroller.Extent.Height - scroller.Viewport.Height); Pump();
            window.MouseWheel(new Point(300, 150), new Vector(0, -1)); Pump(6);
            Check(!ws.PopoverIsOpen, "it closes when the wheel has scrolled its row out of view");
        }
        else Check(false, "the list scrolls in a short window");
        window.Height = oldHeight; Pump(6);

        // The Details button toggles it; Ctrl+E opens it with the title focused.
        var details = ws.FindControl<Button>("DetailsButton")!;
        Check(ToolTip.GetTip(details) is string tip && tip.StartsWith("Details", StringComparison.Ordinal), "the toolbar has a Details button");
        Click(rows[0]); CloseIt();
        Press(window, Key.E, KeyModifiers.Control);
        Check(Until(() => ws.PopoverIsOpen && InCard()), "Ctrl+E opens the popover with the title focused");
        var press = details.TranslatePoint(new Point(10, 10), window)!.Value;
        window.MouseMove(press); window.MouseDown(press, MouseButton.Left); window.MouseUp(press, MouseButton.Left); Pump();
        Check(!ws.PopoverIsOpen, "the Details button closes an open popover");

        // Ctrl+O turns it into a floating window and closes the popover.
        Click(rows[0]);
        var id = ws.OpenTaskId!;
        Press(window, Key.O, KeyModifiers.Control);
        Check(!ws.PopoverIsOpen, "Ctrl+O closes the popover");
        Check(DetailWindow.Windows.Count == 1, "...and opens the task in its own window (" + DetailWindow.Windows.Count + ")");
        foreach (var w in DetailWindow.Windows.ToList()) Close(w);

        // Deleted task: it closes.
        Click(rows[1]);
        var doomed = rows[1].Id;
        Check(ws.OpenTaskId == doomed, "(open on the task to delete)");
        Wait(TaskActions.Current.DeleteAsync([host.Find("tasks", doomed)!])); Pump(10);
        Check(Until(() => !ws.PopoverIsOpen), "deleting the task closes the popover");

        // Opening a task that is not in the list (a search result, a board card): at the last click, else top-centre.
        var elsewhere = host.Rows("tasks").First(t => !ws.Model.Rows.OfType<TaskLine>().Any(r => r.Id == t.Id()) && !t.Bool("completed"));
        System.Threading.Thread.Sleep(1600);
        Shell.OpenTask!(elsewhere.Id()); Pump(6);
        Check(ws.PopoverIsOpen && ws.OpenTaskId == elsewhere.Id(), "a task outside the list opens the popover");
        var left = Avalonia.Controls.Canvas.GetLeft(ws.PopoverCard!);
        Check(Math.Abs(left - (ws.FindControl<Canvas>("PopoverLayer")!.Bounds.Width - WorkspaceView.PopoverWidth) / 2) < 2, "with no recent click it sits at the top centre");
        CloseIt();
        var spot = new Point(500, 90);
        window.MouseMove(spot); window.MouseDown(spot, MouseButton.Left); window.MouseUp(spot, MouseButton.Left); Pump();
        Shell.OpenTask!(elsewhere.Id()); Pump(6);
        var layerPoint = window.TranslatePoint(spot, ws.FindControl<Canvas>("PopoverLayer")!)!.Value;
        Check(Math.Abs(Avalonia.Controls.Canvas.GetTop(ws.PopoverCard!) - (layerPoint.Y + 12)) < 2, "a task opened right after a click points at that click");
        CloseIt();

        // Changing section closes it.
        Click(ws.Model.Rows.OfType<TaskLine>().First(r => r.Depth == 0)); Check(ws.PopoverIsOpen, "(open again)");
        ws.Model.Navigate(ShellSection.Of(TaskScope.Upcoming)); Pump(6);
        Check(!ws.PopoverIsOpen, "going to another list closes it");
        Close(window);
    }

    static System.Collections.Generic.List<TaskLine> Selected(ListBox list) => list.SelectedItems?.OfType<TaskLine>().ToList() ?? new();
}
