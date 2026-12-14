using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Board;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The board's column collapse and its multi-selection (Ctrl/Shift click, keys, menu, batch editor, drag of several cards), all with headless mouse and keyboard input.</summary>
internal static class BoardSelectionSelfTests
{
    public static void Run()
    {
        Group("board selection", Collapse);
        Group("board selection", ClickSelection);
        Group("board selection", KeysAndMenu);
        Group("board selection", DragSeveral);
        Group("board selection", SurvivesRebuild);
    }

    static AppHost Host() => Filled(Fixtures.AddPlanning);

    static RawInputModifiers Raw(KeyModifiers m)
    {
        var raw = RawInputModifiers.None;
        if (m.HasFlag(KeyModifiers.Control)) raw |= RawInputModifiers.Control;
        if (m.HasFlag(KeyModifiers.Shift)) raw |= RawInputModifiers.Shift;
        return raw;
    }

    /// <summary>A real click (move, press, release) at a point of the window.</summary>
    static void ClickAt(Window w, Point p, KeyModifiers mods = KeyModifiers.None, MouseButton button = MouseButton.Left)
    {
        var raw = Raw(mods);
        w.MouseMove(p, raw); Pump();
        w.MouseDown(p, button, raw); Pump();
        w.MouseUp(p, button, raw); Pump();
    }

    /// <summary>The title part of a card, in window coordinates (clear of the ring and the hover actions).</summary>
    static Point TitleOf(Window w, Border card) => card.TranslatePoint(new Point(72, 14), w) ?? default;

    static Point CenterOf(Window w, Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), w) ?? default;

    static BoardView Board(Window w) => First<BoardView>(w)!;

    static (WorkspaceView Ws, MainWindow Window) Open(AppHost host)
    {
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        ws.Model.Navigate(ShellSection.Of(TaskScope.Project(Project(host, "Website relaunch")!.Id()))); Pump();
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        return (ws, window);
    }

    /// <summary>The first column with at least <paramref name="count"/> open cards.</summary>
    static LayoutColumn Crowded(BoardView board, int count)
        => board.Columns.First(c => c.Kind.Type == "section" && board.CardsOf(c).Count >= count);

    static Border CardOf(BoardView board, string id) => board.Columns.SelectMany(board.CardsOf).First(c => ((ValueTuple<JsonObject, LayoutColumn>)c.Tag!).Item1.Id() == id);

    static string IdOf(Border card) => ((ValueTuple<JsonObject, LayoutColumn>)card.Tag!).Item1.Id();

    static bool Picked(Border card) => card.Child is Border face && face.Classes.Contains("picked");

    // ---- Collapse ----

    static void Collapse()
    {
        var host = Host();
        var (ws, window) = Open(host);
        var board = Board(window);
        var column = Crowded(board, 1);
        var toggle = board.ToggleOf(column)!;
        Check(toggle is not null && !board.IsCollapsed(column), "every column header is a collapse button, expanded to begin with");
        var scroll = board.ScrollOf(column)!;
        var open = scroll.IsVisible && scroll.Bounds.Height > 0;
        var frameBefore = scroll.Parent is Control p ? p.Bounds.Height : 0;
        ClickAt(window, CenterOf(window, toggle));
        Check(board.IsCollapsed(column), "clicking the column title with the mouse collapses it");
        Check(open && !scroll.IsVisible, "the cards and the Add task row are hidden while collapsed");
        Check(All<Button>(window).Any(b => b == toggle) && toggle.Bounds.Height > 0, "the header stays so it can be opened again");
        var frameAfter = scroll.Parent is Control q ? q.Bounds.Height : 0;
        Check(frameAfter < frameBefore, "a collapsed column is only as tall as its header");
        var name = Avalonia.Automation.AutomationProperties.GetName(toggle) ?? "";
        Check(name.Contains(column.Title) && name.Contains("collapsed"), "assistive tech hears the column name and that it is collapsed (" + name + ")");
        var other = board.Columns.First(c => c != column);
        Check(!board.IsCollapsed(other), "the other columns stay open");
        Close(window);

        // The choice is remembered for this board: a new window of the same project shows it collapsed, another board is unaffected.
        var (_, window2) = Open(host);
        var board2 = Board(window2);
        var column2 = board2.Columns.First(c => c.Id == column.Id);
        Check(board2.IsCollapsed(column2) && !board2.ScrollOf(column2)!.IsVisible, "reopening the board keeps the column collapsed");
        Check(host.Settings.String("board.collapsed." + TaskScope.Project(Project(host, "Website relaunch")!.Id()).PreferenceKey).Contains(column.Id), "it is stored under the board's own key");
        ClickAt(window2, CenterOf(window2, board2.ToggleOf(column2)!));
        Check(!board2.IsCollapsed(column2) && board2.ScrollOf(column2)!.IsVisible, "clicking again opens it");
        Close(window2);
        var (_, upcoming) = (0, Main(host, "upcoming"));
        Shell.Commands.Find(c => c.Id == "view.layout.board")?.Run(); Pump(8);
        if (First<BoardView>(upcoming) is { } ub) Check(ub.Columns.All(c => !ub.IsCollapsed(c)), "the Upcoming board has no collapsed column");
        Close(upcoming);
    }

    // ---- Click selection ----

    static void ClickSelection()
    {
        var host = Host();
        var (ws, window) = Open(host);
        var board = Board(window);
        var column = Crowded(board, 3);
        var cards = board.CardsOf(column).ToList();
        ClickAt(window, TitleOf(window, cards[0]), KeyModifiers.Control);
        Check(board.SelectedIds.SequenceEqual([IdOf(cards[0])]) && Picked(cards[0]), "Ctrl+click selects a card and lifts it");
        ClickAt(window, TitleOf(window, cards[2]), KeyModifiers.Control);
        Check(board.SelectedIds.Count == 2 && Picked(cards[2]) && !Picked(cards[1]), "Ctrl+click on another card adds it");
        Check(ws.SelectedTasks.Count == 2 && BoardView.ActiveSelection.Count == 2, "the board's selection is what the workspace's selected tasks (and the hook) report");
        Check(!ws.PopoverIsOpen, "Ctrl+click does not open a task card");
        ClickAt(window, TitleOf(window, cards[2]), KeyModifiers.Control);
        Check(board.SelectedIds.SequenceEqual([IdOf(cards[0])]), "Ctrl+click on a selected card takes it out again");
        ClickAt(window, TitleOf(window, cards[0]), KeyModifiers.Control); ClickAt(window, TitleOf(window, cards[0]), KeyModifiers.Control);   // off, then on: the anchor is the first card
        ClickAt(window, TitleOf(window, cards[2]), KeyModifiers.Shift);
        Check(board.SelectedIds.SequenceEqual(cards.Take(3).Select(IdOf)), "Shift+click selects the range from the anchor to the card");
        ClickAt(window, TitleOf(window, cards[1]), KeyModifiers.Control | KeyModifiers.Shift);
        Check(board.SelectedIds.Count == 3, "Ctrl+Shift+click keeps what was selected");

        // A plain click inside the selection narrows to that card and opens it; a plain click on a card outside selects only it.
        ClickAt(window, TitleOf(window, cards[1]));
        Check(board.SelectedIds.SequenceEqual([IdOf(cards[1])]), "a plain click inside a selection narrows it to that card");
        Check(Until(() => ws.PopoverIsOpen && ws.OpenTaskId == IdOf(cards[1])), "and opens that task");
        ws.ClosePopover(); Pump();
        ClickAt(window, TitleOf(window, cards[0]));
        Check(board.SelectedIds.SequenceEqual([IdOf(cards[0])]), "a plain click on another card selects just it");
        ws.ClosePopover(); Pump();

        // Right-click on a card outside the selection selects it; inside, the selection stays.
        ClickAt(window, TitleOf(window, cards[0]), KeyModifiers.Control);   // none selected now
        ClickAt(window, TitleOf(window, cards[1]), KeyModifiers.Control);
        ClickAt(window, TitleOf(window, cards[2]), KeyModifiers.None, MouseButton.Right);
        Check(board.SelectedIds.Count == 1 && board.SelectedIds[0] == IdOf(cards[2]), "right-click on a card outside the selection selects it");
        Close(window);
    }

    // ---- Keys and the menu ----

    static void KeysAndMenu()
    {
        var host = Host();
        var (ws, window) = Open(host);
        var board = Board(window);
        var column = Crowded(board, 3);
        var cards = board.CardsOf(column).ToList();
        var first = cards[0];
        ClickAt(window, TitleOf(window, first), KeyModifiers.Control);
        Press(window, Key.Down, KeyModifiers.Shift);
        Check(board.SelectedIds.SequenceEqual(cards.Take(2).Select(IdOf)), "Shift+Down extends the selection to the next card");
        Press(window, Key.Down, KeyModifiers.Shift);
        Check(board.SelectedIds.Count == 3, "Shift+Down again takes the third");
        Press(window, Key.Up, KeyModifiers.Shift);
        Check(board.SelectedIds.Count == 2, "Shift+Up takes it back");
        Press(window, Key.Down, KeyModifiers.Control);
        Check(board.SelectedIds.Count == 2, "Ctrl+Down moves the keyboard without changing the selection");
        Press(window, Key.Space, KeyModifiers.Control);
        Check(board.SelectedIds.Count == 3, "Ctrl+Space picks the card the keyboard is on");
        Press(window, Key.Down);
        var only = board.SelectedIds;
        Check(only.Count == 1, "a plain arrow selects just the card it lands on");
        Press(window, Key.A, KeyModifiers.Control);
        Check(board.SelectedIds.Count == board.CardsOf(column).Count, "Ctrl+A selects the column");

        // The menu of a selection.
        var menu = board.CardMenu(((ValueTuple<JsonObject, LayoutColumn>)cards[0].Tag!).Item1, column)!;
        var heads = menu.Items.OfType<MenuItem>().Select(m => m.Header as string ?? "").ToList();
        var n = board.SelectedIds.Count;
        Check(heads.Contains($"Edit {n} tasks…"), "the menu of several cards has Edit N tasks… (" + string.Join(" | ", heads) + ")");
        Check(heads.Contains($"Delete {n} tasks") && heads.Contains("Complete") && heads.Contains("Schedule") && heads.Contains("Priority") && heads.Contains("Move to") && heads.Contains("Edit deadlines…") && heads.Contains("Edit estimates…"), "with the list's multi-select items");
        Check(!heads.Contains("Duplicate") && !heads.Contains("Copy title"), "single-task items are left out");
        Check(menu.Items.OfType<MenuItem>().First(m => m.Header as string == "Move to column") is { Items.Count: > 0 }, "Move to column offers the other columns");
        // Enter with several selected opens the batch editor (the same editor the list uses).
        Press(window, Key.Enter);
        Check(Until(() => ws.BatchIsOpen && ws.BatchEditorView?.Tasks.Count == n), "Enter with several cards selected opens the batch editor for them");
        // Selecting fewer closes it.
        Press(window, Key.Escape); Pump();
        ws.ClosePopover(); Pump();
        var edit = board.CardMenu(((ValueTuple<JsonObject, LayoutColumn>)cards[0].Tag!).Item1, column)!.Items.OfType<MenuItem>().First(m => (m.Header as string ?? "").StartsWith("Edit ", StringComparison.Ordinal) && (m.Header as string)!.EndsWith("tasks…", StringComparison.Ordinal));
        edit.Command!.Execute(null); Pump(8);
        Check(Until(() => ws.BatchIsOpen), "the Edit N tasks… item opens the batch editor");
        ws.ClosePopover(); Pump();

        // Esc clears the selection.
        Press(window, Key.Escape);
        Check(board.SelectedIds.Count == 0, "Esc clears the selection");

        // Space completes the selection, Delete deletes it.
        var titles = cards.Take(2).Select(c => ((ValueTuple<JsonObject, LayoutColumn>)c.Tag!).Item1.StrOr("title")).ToList();
        ClickAt(window, TitleOf(window, CardOf(Board(window), IdOf(cards[0]))), KeyModifiers.Control);
        ClickAt(window, TitleOf(window, CardOf(Board(window), IdOf(cards[1]))), KeyModifiers.Control);
        Press(window, Key.Space);
        Check(Until(() => titles.All(t => Task(host, t)!.Bool("completed"))), "Space completes every selected card");
        Check(BoardView.ActiveSelection.Count <= 2, "the selection is still the board's after the rebuild");
        var third = ((ValueTuple<JsonObject, LayoutColumn>)cards[2].Tag!).Item1.StrOr("title");
        ClickAt(window, TitleOf(window, CardOf(Board(window), IdOf(cards[2]))), KeyModifiers.Control);
        ClickAt(window, TitleOf(window, CardOf(Board(window), IdOf(cards[2]))), KeyModifiers.Control);   // off again, then on
        ClickAt(window, TitleOf(window, CardOf(Board(window), IdOf(cards[2]))), KeyModifiers.Control);
        Press(window, Key.Delete);
        Check(Until(() => Task(host, third) is null), "Delete deletes the selected cards");
        Close(window);
    }

    // ---- Dragging several cards ----

    static void DragSeveral()
    {
        var host = Host();
        var (_, window) = Open(host);
        var board = Board(window);
        var column = Crowded(board, 2);
        var target = board.Columns.First(c => c != column && c.Kind.Type == "section");
        var cards = board.CardsOf(column).ToList();
        var ids = cards.Take(2).Select(IdOf).ToList();
        ClickAt(window, TitleOf(window, cards[0]), KeyModifiers.Control);
        ClickAt(window, TitleOf(window, cards[1]), KeyModifiers.Control);
        var from = TitleOf(window, cards[0]);
        var frame = All<Border>(board).First(b => b.Width == 284 && b.Child is DockPanel d && d.Children.Contains(board.ScrollOf(target)!));
        var to = frame.TranslatePoint(new Point(frame.Bounds.Width / 2, 70), window) ?? default;
        window.MouseMove(from, RawInputModifiers.None); Pump();
        window.MouseDown(from, MouseButton.Left, RawInputModifiers.None); Pump();
        for (var i = 1; i <= 6; i++) window.MouseMove(new Point(from.X + (to.X - from.X) * i / 6, from.Y + (to.Y - from.Y) * i / 6), RawInputModifiers.LeftMouseButton);
        Pump();
        window.MouseUp(to, MouseButton.Left, RawInputModifiers.None); Pump();
        var section = target.Kind.Section;
        Check(Until(() => ids.All(id => (host.Find("tasks", id)?.Str("section_id") ?? "") == section)), "dragging one of the selected cards moves them all to the other column");
        Close(window);

        // Dragging a card that is not selected moves only it.
        var host2 = Host();
        var (_, w2) = Open(host2);
        var b2 = Board(w2);
        var col2 = Crowded(b2, 2);
        var tgt2 = b2.Columns.First(c => c != col2 && c.Kind.Type == "section");
        var cs = b2.CardsOf(col2).ToList();
        ClickAt(w2, TitleOf(w2, cs[0]), KeyModifiers.Control);
        var held = TitleOf(w2, cs[1]);
        var fr2 = All<Border>(b2).First(b => b.Width == 284 && b.Child is DockPanel d && d.Children.Contains(b2.ScrollOf(tgt2)!));
        var to2 = fr2.TranslatePoint(new Point(fr2.Bounds.Width / 2, 70), w2) ?? default;
        w2.MouseMove(held, RawInputModifiers.None); Pump();
        w2.MouseDown(held, MouseButton.Left, RawInputModifiers.None); Pump();
        for (var i = 1; i <= 6; i++) w2.MouseMove(new Point(held.X + (to2.X - held.X) * i / 6, held.Y + (to2.Y - held.Y) * i / 6), RawInputModifiers.LeftMouseButton);
        Pump();
        w2.MouseUp(to2, MouseButton.Left, RawInputModifiers.None); Pump();
        Check(Until(() => (host2.Find("tasks", IdOf(cs[1]))?.Str("section_id") ?? "") == tgt2.Kind.Section), "dragging a card outside the selection moves it");
        Check((host2.Find("tasks", IdOf(cs[0]))?.Str("section_id") ?? "") == col2.Kind.Section, "and leaves the selected card where it was");
        Close(w2);

        // Dropping on a collapsed column lands in it (its header is the target).
        var host3 = Host();
        var (_, w3) = Open(host3);
        var b3 = Board(w3);
        var col3 = Crowded(b3, 2);
        var tgt3 = b3.Columns.First(c => c != col3 && c.Kind.Type == "section");
        b3.SetCollapsed(tgt3, true); Pump();
        var card3 = b3.CardsOf(col3)[0];
        var src = TitleOf(w3, card3);
        var dst = CenterOf(w3, b3.ToggleOf(tgt3)!);
        w3.MouseMove(src, RawInputModifiers.None); Pump();
        w3.MouseDown(src, MouseButton.Left, RawInputModifiers.None); Pump();
        for (var i = 1; i <= 6; i++) w3.MouseMove(new Point(src.X + (dst.X - src.X) * i / 6, src.Y + (dst.Y - src.Y) * i / 6), RawInputModifiers.LeftMouseButton);
        Pump();
        w3.MouseUp(dst, MouseButton.Left, RawInputModifiers.None); Pump();
        Check(Until(() => (host3.Find("tasks", IdOf(card3))?.Str("section_id") ?? "") == tgt3.Kind.Section), "dropping a card on a collapsed column's header moves it there");
        Close(w3);
    }

    // ---- The board is rebuilt after each change ----

    static void SurvivesRebuild()
    {
        var host = Host();
        var (_, window) = Open(host);
        var board = Board(window);
        var column = Crowded(board, 2);
        var cards = board.CardsOf(column).ToList();
        ClickAt(window, TitleOf(window, cards[0]), KeyModifiers.Control);
        ClickAt(window, TitleOf(window, cards[1]), KeyModifiers.Control);
        var ids = board.SelectedIds.ToList();
        Wait(TaskActions.Current.PriorityAsync(ids.Select(id => host.Find("tasks", id)!).ToList(), 2)); Pump(10);
        var after = Board(window);
        Check(!ReferenceEquals(after, board), "a data change builds a new board");
        Check(after.SelectedIds.SequenceEqual(ids), "which keeps the selection");
        Check(after.Columns.SelectMany(after.CardsOf).Where(Picked).Count() >= 2, "and draws it");
        Check(TopLevel.GetTopLevel(after)?.FocusManager?.GetFocusedElement() is Border focused && IdOf(focused) == ids[1], "and the keyboard stays on the card it was on");
        // Collapsing a column drops its cards from the selection.
        after.SetCollapsed(column, true); Pump();
        Check(after.SelectedIds.Count == 0 && BoardView.ActiveSelection.Count == 0, "collapsing a column deselects its cards");
        Close(window);
    }
}
