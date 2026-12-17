using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views.Board;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// The "Add task" box at the foot of a board column stays open while the person types, whatever else changes on the board meanwhile
/// (a sync, the activity read, a write from another window rebuild the board).
/// </summary>
internal static class BoardAddSelfTests
{
    public static void Run()
    {
        Group("board add box stays open", Upcoming);
        Group("calendar grid new-task box stays open", CalendarGrid);
    }

    static void CalendarGrid()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = First<Taskfold.App.Views.Calendar.CalendarSection>(window)!;
        cal.Mode = Taskfold.Core.CalendarMode.Day; cal.GoToToday(); Pump(8);
        var grid = First<Taskfold.App.Views.Calendar.TimeGridCanvas>(window);
        Check(grid is not null, "the day grid is shown");
        if (grid is null) { Close(window); return; }
        grid.BeginCreate(0, 15 * 60, 60); Pump(6);
        var box = All<TextBox>(grid).FirstOrDefault();
        Check(box is not null && box.IsFocused, "the New task box over the slot has the focus");
        if (box is null) { Close(window); return; }
        foreach (var c in "Ca") { window.KeyTextInput(c.ToString()); Pump(1); }
        Wait(TaskActions.Current.AddAsync("Written elsewhere", new JsonObject { ["due_date"] = Wire.Day(host.Today.AddDays(5)) }));
        Pump(12);
        var nowGrid = First<Taskfold.App.Views.Calendar.TimeGridCanvas>(window)!;
        var still = All<TextBox>(nowGrid).FirstOrDefault();
        Check(!ReferenceEquals(nowGrid, grid), "the change rebuilt the grid");
        Check(still is not null && still.IsFocused && still.Text == "Ca", $"the box is still open, focused, with what was typed ({still?.Text})");
        foreach (var c in "ll Sam") { window.KeyTextInput(c.ToString()); Pump(1); }
        Press(window, Key.Enter); Pump(10);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title") == "Call Sam" && t.Str("due_date") == Wire.Day(host.Today))), "Enter adds the task at that time today");
        Pump(6);
        Check(All<TextBox>(First<Taskfold.App.Views.Calendar.TimeGridCanvas>(window)!).FirstOrDefault() is null, "and the box is gone afterwards");
        Close(window);
    }

    static TextBox? BoxIn(BoardView board, string columnId)
    {
        var column = board.Columns.FirstOrDefault(c => c.Id == columnId);
        var scroll = column is null ? null : board.ScrollOf(column);
        var frame = All<Border>(board).FirstOrDefault(x => x.Child is DockPanel d && scroll is not null && d.Children.Contains(scroll));
        return frame?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
    }

    static void Upcoming()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "upcoming");
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        var board = First<BoardView>(window);
        Check(board is not null, "Upcoming opens as a board");
        if (board is null) { Close(window); return; }
        var day = Wire.Day(host.Today.AddDays(2));
        var column = board.Columns.FirstOrDefault(c => c.Kind.Type == "day" && c.Kind.Day == day);
        Check(column is not null, "the day column is there");
        if (column is null) { Close(window); return; }
        var scroll = board.ScrollOf(column);
        var frame = All<Border>(board).First(x => x.Child is DockPanel d && d.Children.Contains(scroll!));
        var add = frame.GetVisualDescendants().OfType<Button>().First(x => x.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Add task"));
        var at = add.TranslatePoint(new Point(add.Bounds.Width / 2, add.Bounds.Height / 2), window) ?? default;
        window.MouseMove(at, RawInputModifiers.None); Pump(2);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.LeftMouseButton); Pump(2);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None); Pump(4);
        var box = BoxIn(board, column.Id);
        Check(box is not null && box.IsFocused, "a mouse click on Add task opens a focused box");
        if (box is null) { Close(window); return; }
        window.KeyTextInput("C"); Pump(2);

        // Something else changes while the person is about to type (here: a task added to another day).
        Wait(TaskActions.Current.AddAsync("Written elsewhere", new JsonObject { ["due_date"] = Wire.Day(host.Today.AddDays(4)) }));
        Pump(10);
        var now = First<BoardView>(window)!;
        var still = BoxIn(now, column.Id);
        Check(still is not null, "the add box is still open after the board changed");
        Check(still is not null && still.IsFocused, "and it still has the keyboard focus");
        Check(still?.Text == "C", $"and what was typed is kept ({still?.Text})");
        foreach (var c in "all Sam") { window.KeyTextInput(c.ToString()); Pump(1); }
        Check(BoxIn(First<BoardView>(window)!, column.Id)?.Text == "Call Sam", "typing carries on in the same box");
        Check(host.Rows("tasks").Any(t => t.StrOr("title") == "Written elsewhere"), "the other change was applied");
        Check(First<BoardView>(window)!.Columns.Any(c => c.Tasks.Any(t => t.StrOr("title") == "Written elsewhere")), "and the board shows it");

        // Enter adds the card (which rebuilds the board) and the box is ready for the next one.
        Press(window, Key.Enter); Pump(10);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title") == "Call Sam" && t.Str("due_date") == day)), "Enter adds the card to the column's day");
        Pump(6);
        var next = BoxIn(First<BoardView>(window)!, column.Id);
        Check(next is not null && next.IsFocused && (next.Text ?? "") == "", "after Enter the empty box stays open and focused for the next task");
        foreach (var c in "Book room") { window.KeyTextInput(c.ToString()); Pump(1); }
        Press(window, Key.Enter); Pump(10);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title") == "Book room")), "a second task can be typed straight away");

        // Esc closes it, and it does not come back on the next rebuild.
        Pump(6);
        Press(window, Key.Escape); Pump(4);
        Check(BoxIn(First<BoardView>(window)!, column.Id) is null, "Esc closes the box");
        Wait(TaskActions.Current.AddAsync("Another write", new JsonObject { ["due_date"] = Wire.Day(host.Today.AddDays(4)) })); Pump(10);
        Check(BoxIn(First<BoardView>(window)!, column.Id) is null, "a closed box stays closed when the board changes");

        // An open box is forgotten when the person leaves the board for another view.
        var again = All<Border>(First<BoardView>(window)!).First(x => x.Child is DockPanel d && d.Children.Contains(First<BoardView>(window)!.ScrollOf(First<BoardView>(window)!.Columns.First(c => c.Id == column.Id))!))
            .GetVisualDescendants().OfType<Button>().First(x => x.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Add task"));
        var at2 = again.TranslatePoint(new Point(again.Bounds.Width / 2, again.Bounds.Height / 2), window) ?? default;
        window.MouseMove(at2, RawInputModifiers.None); Pump(2);
        window.MouseDown(at2, MouseButton.Left, RawInputModifiers.LeftMouseButton); Pump(2);
        window.MouseUp(at2, MouseButton.Left, RawInputModifiers.None); Pump(4);
        Check(BoxIn(First<BoardView>(window)!, column.Id) is not null, "the box opens again");
        Close(window);
        var back = Main(host, "upcoming"); Pump(8);
        var board2 = First<BoardView>(back);
        Check(board2 is not null && BoxIn(board2, column.Id) is null, "coming back to the board later does not reopen an old box");
        Close(back);
    }
}
