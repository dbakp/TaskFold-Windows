using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Board;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Indent / Outdent and the schedule, priority and move commands on the selected rows (no card open), "Edit N tasks…" in the menu of a
/// multi-selection, and Ctrl+Down / Ctrl+Up following the board's cards. All input is real headless keyboard and mouse input.
/// </summary>
internal static class SelectionCommandsSelfTests
{
    public static void Run()
    {
        Group("selection commands", Commands);
        Group("next and previous task", Order);
    }

    static ListBox List(WorkspaceView ws) => ws.FindControl<ListBox>("TaskList")!;

    /// <summary>A real click on the row (Ctrl held: add to the selection).</summary>
    static void ClickRow(MainWindow window, WorkspaceView ws, string id, bool ctrl = false)
    {
        var row = ws.Model.Rows.OfType<TaskLine>().First(r => r.Id == id);
        var container = (Control)List(ws).ContainerFromItem(row)!;
        var p = container.TranslatePoint(new Point(260, container.Bounds.Height / 2), window)!.Value;
        var mods = ctrl ? RawInputModifiers.Control : RawInputModifiers.None;
        window.MouseMove(p, mods); Pump(2);
        window.MouseDown(p, MouseButton.Left, mods); Pump(2);
        window.MouseUp(p, MouseButton.Left, mods); Pump(4);
    }

    /// <summary>Clicks the row, then closes the card the click opened, so the keyboard acts on the selection alone.</summary>
    static void SelectOnly(MainWindow window, WorkspaceView ws, params string[] ids)
    {
        for (var i = 0; i < ids.Length; i++)
        {
            ClickRow(window, ws, ids[i], i > 0);
            if (ws.PopoverIsOpen) { Press(window, Key.Escape); Pump(4); }
        }
    }

    static string Due(AppHost host, string id) => host.Find("tasks", id)!.StrOr("due_date");

    static void Commands()
    {
        var host = Filled();
        var window = Main(host, "all");
        var ws = First<WorkspaceView>(window)!;
        var rows = ws.Model.Rows.OfType<TaskLine>().ToList();
        TaskLine? above = null, below = null;
        for (var i = 0; i + 1 < rows.Count && below is null; i++)
        {
            var a = rows[i]; var b = rows[i + 1];
            if (a.Depth == 0 && b.Depth == 0 && !a.Completed && !b.Completed && !a.IsHeading && !b.IsHeading
                && a.Record.StrOr("project_id") == b.Record.StrOr("project_id") && a.Record.StrOr("section_id") == b.Record.StrOr("section_id")
                && b.Record.StrOr("parent_id").Length == 0) { above = a; below = b; }
        }
        Check(below is not null, "the fixtures have two neighbouring tasks of one project");
        if (above is null || below is null) { Close(window); return; }

        // Indent / Outdent on a selected row with no card open.
        SelectOnly(window, ws, below.Id);
        Check(TaskDetailView.Current is null && !ws.PopoverIsOpen, "(no card is open)");
        Press(window, Key.OemCloseBrackets, KeyModifiers.Control);
        Check(Until(() => host.Find("tasks", below.Id)!.StrOr("parent_id") == above.Id), "Ctrl+] nests the selected row under the one above it, with no card open");
        Check(TaskActions.Current.UndoLabel == "Indented task", "and it can be undone as one step");
        Press(window, Key.Z, KeyModifiers.Control);
        Check(Until(() => host.Find("tasks", below.Id)!.StrOr("parent_id").Length == 0), "Ctrl+Z puts it back");

        SelectOnly(window, ws, below.Id);
        Press(window, Key.Right, KeyModifiers.Control | KeyModifiers.Alt);
        Check(Until(() => host.Find("tasks", below.Id)!.StrOr("parent_id") == above.Id), "Ctrl+Alt+Right does the same from the list");
        ws.Model.ExpandedTasks.Add(above.Id); ws.Model.RefreshList(); Pump(6);
        SelectOnly(window, ws, below.Id);
        Press(window, Key.OemOpenBrackets, KeyModifiers.Control);
        Check(Until(() => host.Find("tasks", below.Id)!.StrOr("parent_id").Length == 0), "Ctrl+[ lifts the selected subtask one level, with no card open");
        SelectOnly(window, ws, below.Id);
        Press(window, Key.OemOpenBrackets, KeyModifiers.Control);
        Check(host.Find("tasks", below.Id)!.StrOr("parent_id").Length == 0, "Ctrl+[ on a task that has no parent does nothing");

        // The row menu has Indent and Outdent, dimmed when they cannot apply.
        SelectOnly(window, ws, below.Id);
        var menu = ws.BuildTaskMenu(below);
        var indent = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Header as string == "Indent");
        var outdent = menu.Items.OfType<MenuItem>().FirstOrDefault(m => m.Header as string == "Outdent");
        Check(indent is { IsEnabled: true } && outdent is { IsEnabled: false }, "the row menu offers Indent (on) and Outdent (off) for a top-level row");

        // Schedule shortcuts on one row and on several.
        var tomorrow = Day(host, 1);
        SelectOnly(window, ws, below.Id);
        Press(window, Key.T, KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift);
        Check(Until(() => Due(host, below.Id) == tomorrow), "Ctrl+Alt+Shift+T schedules the selected row for tomorrow");
        Check(TaskActions.Current.CanUndo && ws.FindControl<TextBlock>("StripText")!.Text is { Length: > 0 } toast && toast.StartsWith("Moved", StringComparison.Ordinal), "with a toast and Undo");
        Press(window, Key.Z, KeyModifiers.Control);
        Check(Until(() => Due(host, below.Id) != tomorrow), "Ctrl+Z restores the date");

        SelectOnly(window, ws, above.Id, below.Id);
        Check(ws.CommandTargets().Count == 2, "(two rows selected)");
        Shell.Run("task.schedule.none"); Pump(6);
        Check(Due(host, above.Id).Length == 0 && Due(host, below.Id).Length == 0, "Remove date clears the dates of the whole selection");
        Press(window, Key.T, KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift);
        Check(Until(() => Due(host, above.Id) == tomorrow && Due(host, below.Id) == tomorrow), "Ctrl+Alt+Shift+T schedules the whole selection for tomorrow");
        Shell.Run("task.schedule.weekend"); Pump(6);
        Shell.Run("task.schedule.nextweek"); Pump(6);
        Check(Due(host, above.Id).Length > 0 && Due(host, above.Id) != tomorrow, "This weekend and Next week follow the saved date words");
        Shell.Run("task.priority.1"); Pump(6);
        Check(host.Find("tasks", above.Id)!.Int("priority") == 1 && host.Find("tasks", below.Id)!.Int("priority") == 1, "Set priority 1 applies to the whole selection");
        Press(window, Key.D4, KeyModifiers.Control);
        Check(Until(() => host.Find("tasks", above.Id)!.Int("priority") == 4), "Ctrl+4 clears it again");
        var ids = Shell.Commands.Where(c => c.Id.StartsWith("task.schedule.") || c.Id.StartsWith("task.priority.") || c.Id == "task.move").Select(c => c.Id).ToList();
        Check(ids.Count == 10 && Shell.Commands.All(c => c.Menu != "Task" || c.Title.Length > 0), "the commands are registered (so the palette lists them)");

        // "Edit N tasks…" heads the menu of a multi-selection and opens the batch editor.
        var multi = ws.BuildTaskMenu(below);
        var edit = multi.Items.OfType<MenuItem>().FirstOrDefault();
        Check(edit?.Header as string == "Edit 2 tasks…" && edit.IsEnabled, "the menu of two selected rows starts with \"Edit 2 tasks…\"");
        edit?.Command?.Execute(null); Pump(6);
        Check(Until(() => ws.PopoverIsOpen && ws.PopoverCard?.Child is Views.BulkEdit.BatchEditor), "choosing it opens the batch editor");
        Close(window);
    }

    static bool Until(Func<bool> done)
    {
        for (var i = 0; i < 30 && !done(); i++) Pump(2);
        return done();
    }

    static void Order()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        ws.Model.Navigate(ShellSection.Of(TaskScope.Today)); Pump();
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        var board = First<BoardView>(window);
        Check(board is not null, "Today opens as a board");
        if (board is null) { Close(window); return; }
        var listOrder = ws.Model.Rows.OfType<TaskLine>().Select(r => r.Id).ToList();
        var order = DetailHooks.VisibleTaskIds!.Invoke().ToList();
        var cards = board.Columns.SelectMany(c => c.Tasks).Select(t => t.Id()).ToList();
        Check(order.Count > 1 && order.SequenceEqual(cards), "the visible order is the board's cards, column by column");
        Check(!order.SequenceEqual(listOrder), "(the board order differs from the list rows behind it)");
        var first = order[0];
        Shell.OpenTask!(first); Pump(6);
        Check(Until(() => TaskDetailView.Current?.TaskId == first), "a board card opens its card");
        Press(window, Key.Down, KeyModifiers.Control);
        Check(Until(() => TaskDetailView.Current?.TaskId == order[1]), "Ctrl+Down moves to the next card of the board");
        Press(window, Key.Up, KeyModifiers.Control);
        Check(Until(() => TaskDetailView.Current?.TaskId == first), "Ctrl+Up moves back");
        Close(window);

        // The Calendar: the dated tasks, day by day.
        var cwindow = Main(host, "calendar");
        Check(DetailHooks.LayoutOrder is not null, "the Calendar claims the order");
        var days = DetailHooks.VisibleTaskIds!.Invoke().Select(id => host.Find("tasks", id)!.StrOr("due_date")).ToList();
        Check(days.Count > 1 && days.SequenceEqual(days.OrderBy(d => d, StringComparer.Ordinal)), "its order runs day by day");
        var ids = DetailHooks.VisibleTaskIds!.Invoke().ToList();
        Shell.OpenTask!(ids[0]); Pump(6);
        Press(cwindow, Key.Down, KeyModifiers.Control);
        Check(Until(() => TaskDetailView.Current?.TaskId == ids[1]), "Ctrl+Down moves to the next task of the Calendar");
        Close(cwindow);
        Check(DetailHooks.LayoutOrder is null, "closing the Calendar gives the order back");
    }
}
