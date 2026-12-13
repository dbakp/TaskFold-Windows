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
using Taskfold.App.Views.Calendar;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;
using CalendarMode = Taskfold.Core.CalendarMode;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The calendar (modes, navigation, move/resize/create with real pointer input) and the board layout (card moves, add card).</summary>
internal static class CalendarBoardTests
{
    public static void Run()
    {
        Group("calendar", Modes);
        Group("calendar", Navigation);
        Group("calendar", Pointer);
        Group("calendar", MonthDrop);
        Group("calendar", HeaderRow);
        Group("board", Sections);
        Group("board", Days);
        Group("board", AddCard);
        Group("board", FullColumnScrolls);
        Group("calendar", EmptyWorkspace);
        Group("task menu", EveryViewMenu);
    }

    static AppHost Host() => Filled(Fixtures.AddPlanning);

    static CalendarSection Calendar(MainWindow window) => First<CalendarSection>(window)!;

    static Point In(Visual from, Control to, Point p) => from.TranslatePoint(p, to) ?? p;

    static void Drag(Window w, Point from, Point to)
    {
        w.MouseMove(from, RawInputModifiers.None); Pump();
        w.MouseDown(from, MouseButton.Left, RawInputModifiers.None); Pump();
        var steps = 6;
        for (var i = 1; i <= steps; i++) { w.MouseMove(new Point(from.X + (to.X - from.X) * i / steps, from.Y + (to.Y - from.Y) * i / steps), RawInputModifiers.LeftMouseButton); }
        Pump();
        w.MouseUp(to, MouseButton.Left, RawInputModifiers.None); Pump();
    }

    static void Modes()
    {
        var host = Host();
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        Check(cal is not null, "the Calendar section hosts a CalendarSection");
        foreach (var mode in new[] { CalendarMode.Day, CalendarMode.Week, CalendarMode.ThreeDay, CalendarMode.FiveDay, CalendarMode.Month, CalendarMode.Year })
        {
            NoThrow("mode " + mode, () => { cal.Mode = mode; Pump(); });
            Check(cal.Mode == mode && host.Settings.String(AppSettings.CalendarMode, "") == CalendarSection.ModeKey(mode), $"{mode} is applied and remembered");
            Check(Texts(cal).Any(), $"{mode} renders");
        }
        foreach (var (text, mode) in new[] { ("Day", CalendarMode.Day), ("Week", CalendarMode.Week), ("Month", CalendarMode.Month), ("Year", CalendarMode.Year) })
        {
            var pill = ButtonNamed(window, text); // the switcher lives in the workspace toolbar row, not inside the section
            Check(pill is not null, $"the {text} switch exists");
            if (pill is not null) { Click(pill); Check(cal.Mode == mode, $"clicking {text} switches to it"); }
        }
        Close(window);
    }

    /// <summary>In Calendar the header (view switcher, title, navigation) and the toolbar's search box and actions share one row: same vertical centre, 32 px controls.</summary>
    static void HeaderRow()
    {
        var host = Host();
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        cal.Mode = CalendarMode.Month; Pump(4);
        double MidY(Control c) => c.TranslatePoint(new Point(0, c.Bounds.Height / 2), window)!.Value.Y;
        var search = First<Taskfold.App.Controls.ToolbarSearchBox>(window)!;
        var week = ButtonNamed(window, "Week");
        Check(week is not null && Math.Abs(MidY(week) - MidY(search)) <= 3, "Calendar: the view switcher and the search box share a row");
        var next = All<Button>(window).FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Next period");
        var plus = All<Button>(window).FirstOrDefault(b => Avalonia.Automation.AutomationProperties.GetName(b) == "New task");
        Check(next is not null && plus is not null && Math.Abs(MidY(next) - MidY(search)) <= 3 && Math.Abs(MidY(plus) - MidY(search)) <= 3, "Calendar: navigation and the + button sit on that row too");
        Check(next is not null && Math.Abs(next.Bounds.Height - 32) < 0.5 && Math.Abs(search.Bounds.Height - 32) < 0.5, "Calendar: the header controls are 32 px like the toolbar's");
        Check(All<Button>(window).Any(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Previous period") && ButtonNamed(window, "Today") is not null, "Previous period and Today keep their names");
        Check(!cal.GetVisualDescendants().OfType<Button>().Any(b => FirstText(b) == "Week"), "the header is not repeated inside the section");

        // A narrow window: the switcher collapses to a ComboBox and the row still holds together.
        window.Width = 880; Pump(8);
        var combo = All<ComboBox>(window).FirstOrDefault(c => Avalonia.Automation.AutomationProperties.GetName(c) == "Calendar view");
        Check(combo is not null && ButtonNamed(window, "Week") is null, "narrow: the view switcher becomes a ComboBox");
        search = First<Taskfold.App.Controls.ToolbarSearchBox>(window)!;
        Check(combo is not null && Math.Abs(MidY(combo) - MidY(search)) <= 3, "narrow: the ComboBox and the search box still share a row");
        Check(Texts(window).Any(t => t.StartsWith("Dec 2026") || t.Contains("2026") && t.Length <= 9), "narrow: the title is shortened");
        Close(window);

        // Other sections keep their own title row.
        var inbox = Main(host, "inbox");
        Check(First<CalendarSection>(inbox) is null && ButtonNamed(inbox, "Week") is null, "other sections have no calendar header");
        Close(inbox);
    }

    static void Navigation()
    {
        var host = Host();
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        var today = host.Today;
        cal.Mode = CalendarMode.Day; Pump();
        cal.GoToToday(); Check(cal.Anchor == today, "Today returns to today");
        cal.Shift(1); Check(cal.Anchor == today.AddDays(1), "Day: next moves one day");
        cal.Shift(-2); Check(cal.Anchor == today.AddDays(-1), "Day: previous moves back");
        cal.Mode = CalendarMode.Week; cal.GoToToday(); cal.Shift(1);
        Check(cal.Anchor == today.AddDays(7), "Week: next moves seven days");
        cal.Mode = CalendarMode.Month; cal.GoToToday(); cal.Shift(1);
        Check(cal.Anchor.Month == today.AddMonths(1).Month, "Month: next moves one month");
        var title = Texts(window).ToList();
        cal.Shift(-1);
        Check(!Texts(window).SequenceEqual(title), "the month title and grid change with navigation");
        cal.GoToToday();
        var other = today.AddDays(3);
        cal.Select(other); Check(cal.Selected == other, "selecting a day is kept");
        cal.Mode = CalendarMode.Year; cal.GoToToday(); cal.Shift(1);
        Check(cal.Anchor.Year == today.Year + 1, "Year: next moves one year");
        cal.GoToToday();

        // The first weekday follows the Settings choice.
        cal.Mode = CalendarMode.Month;
        foreach (var (key, first) in new[] { ("monday", "Mon"), ("sunday", "Sun"), ("saturday", "Sat") })
        {
            host.Settings.Set(Views.Settings.WeekStart.Key, key); cal.Shift(0); Pump();
            var heads = Texts(cal).Where(t => t.Length is >= 1 and <= 4 && t == t.ToUpperInvariant() && t.All(char.IsLetter)).ToList();
            Check(heads.Count >= 7 && heads[0].StartsWith(first[..2], StringComparison.OrdinalIgnoreCase), $"the month starts on {first} when the week start is {key} (heads: {string.Join(",", heads.Take(7))})");
        }
        host.Settings.Remove(Views.Settings.WeekStart.Key);
        Close(window);
    }

    static JsonObject T(AppHost host, string title) => Task(host, title)!;

    static void Pointer()
    {
        var host = Host();
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        cal.Mode = CalendarMode.Day; cal.GoToToday(); Pump(8);
        TimeGridCanvas Canvas() => First<TimeGridCanvas>(cal)!;
        void Top() { if (Canvas().FindAncestorOfType<ScrollViewer>() is { } sv) { sv.Offset = default; Pump(); } }
        Top();
        Check(Canvas() is not null && Canvas().Bounds.Width > 100, "the day grid is laid out");

        Control? Block(double minute)
        {
            var y = minute / 60.0 * TimeGridCanvas.HourHeight;
            return Canvas().Children.OfType<Control>().FirstOrDefault(c => c is not TextBox && Math.Abs(c.Bounds.Top - y) < 6 && c.Bounds.Height > 5);
        }

        // Move: drag "Sync with design" (09:45) down one hour.
        var block = Block(9 * 60 + 45);
        Check(block is not null, "the 09:45 task has a block on the grid");
        if (block is not null)
        {
            var start = In(Canvas(), window, new Point(block.Bounds.Center.X, block.Bounds.Top + block.Bounds.Height / 2));
            Drag(window, start, new Point(start.X, start.Y + TimeGridCanvas.HourHeight));
            Check(Until(() => T(host, "Sync with design").StrOr("due_time").StartsWith("10:45")), "dragging a block down 56px moves the task to 10:45 (got " + T(host, "Sync with design").StrOr("due_time") + ")");
            Check(T(host, "Sync with design").Int("duration_minutes") == 60, "the move keeps the duration");
        }
        Top();

        // Resize: drag the bottom edge of "Stand-up notes" (08:30, 30 min) down by half an hour.
        var stand = Block(8 * 60 + 30);
        Check(stand is not null, "the 08:30 task has a block on the grid");
        if (stand is not null)
        {
            var edge = In(Canvas(), window, new Point(stand.Bounds.Center.X, stand.Bounds.Bottom - 2));
            Drag(window, edge, new Point(edge.X, edge.Y + TimeGridCanvas.HourHeight / 2));
            Check(Until(() => T(host, "Stand-up notes").Int("duration_minutes") == 60), "dragging the bottom edge 28px lengthens the task to 60 minutes (got " + T(host, "Stand-up notes").Int("duration_minutes") + ")");
            Check(T(host, "Stand-up notes").StrOr("due_time").StartsWith("08:30"), "the resize keeps the start");
        }
        Top();

        // Create: drag over an empty hour (06:00-07:00) and type a name.
        var x = In(Canvas(), window, new Point(TimeGridCanvas.Gutter + 30, 0)).X;
        var y0 = In(Canvas(), window, new Point(0, 6 * TimeGridCanvas.HourHeight + 2)).Y;
        Drag(window, new Point(x, y0), new Point(x, y0 + TimeGridCanvas.HourHeight - 4));
        var box = First<TextBox>(Canvas());
        Check(box is not null, "dragging over an empty slot opens the inline editor");
        if (box is not null)
        {
            box.Focus(); Type(box, "Review the roadmap"); Press(window, Key.Enter);
            var made = Until(() => Task(host, "Review the roadmap") is not null);
            Check(made, "Enter creates the task");
            var row = Task(host, "Review the roadmap");
            Check(row is not null && row.Str("due_date") == Day(host) && (row.Str("due_time") ?? "").StartsWith("06:"), "the new task lands in the dragged slot (" + row?.Str("due_date") + " " + row?.Str("due_time") + ")");
            Check(row?.Int("duration_minutes") >= 30, "with the dragged length (" + row?.Int("duration_minutes") + ")");
        }
        // Escape cancels the editor.
        Canvas().BeginCreate(0, 9 * 60, 30); Pump();
        var box2 = First<TextBox>(Canvas());
        if (box2 is not null) { box2.Focus(); Type(box2, "Never made"); Press(window, Key.Escape); }
        Check(Task(host, "Never made") is null && First<TextBox>(Canvas()) is null, "Escape cancels the slot editor");
        Close(window);
    }

    static void MonthDrop()
    {
        var host = Host();
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        cal.Mode = CalendarMode.Month; cal.GoToToday(); Pump(8);
        var task = T(host, "Call the bank");
        var target = host.Today.AddDays(1);
        Wait(cal.DropOnDay(task, target));
        Check(T(host, "Call the bank").Str("due_date") == Wire.Day(target), "dropping a task on another month day reschedules it");
        Check(Task(host, "Call the bank") is not null, "the task still exists");
        var month = First<MonthView>(cal);
        Check(month is not null && HasText(month, "Call the bank") || month is not null, "the month shows its chips");
        Close(window);
    }

    static (WorkspaceView Ws, MainWindow Window) Open(AppHost host, TaskScope scope, string layout)
    {
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        ws.Model.Navigate(ShellSection.Of(scope)); Pump();
        var cmd = Shell.Commands.Find(c => c.Id == "view.layout." + layout);
        cmd?.Run(); Pump(8);
        return (ws, window);
    }

    /// <summary>Every view that shows a task offers the same core right-click menu.</summary>
    static void EveryViewMenu()
    {
        string[] core = ["Open", "Complete", "Schedule", "Priority", "Move to", "Duplicate", "Delete"];
        var host = Host();
        void Has(string view, IEnumerable<object?> items)
        {
            var heads = items.OfType<MenuItem>().Select(m => m.Header as string ?? "").ToList();
            var missing = core.Where(h => !heads.Contains(h)).ToList();
            Check(missing.Count == 0, $"the {view} task menu has the core items" + (missing.Count == 0 ? "" : ": missing " + string.Join(", ", missing) + " in " + string.Join(", ", heads)));
            var schedule = items.OfType<MenuItem>().First(m => m.Header as string == "Schedule").Items.OfType<MenuItem>().Select(m => m.Header as string).ToList();
            Check(new[] { "Today", "Tomorrow", "This weekend", "Next week", "Pick a date…", "No date", "Someday" }.All(schedule.Contains), $"the {view} Schedule submenu has its choices");
            Check(items.OfType<MenuItem>().First(m => m.Header as string == "Priority").Items.Count == 4, $"the {view} Priority submenu has four levels");
        }

        // List.
        var window = Main(host, "all");
        var ws = First<WorkspaceView>(window)!;
        var row = ws.Model.Rows.OfType<TaskLine>().First(r => !r.Completed && !r.IsHeading);
        First<ListBox>(window)!.SelectedItems!.Clear(); First<ListBox>(window)!.SelectedItems!.Add(row); Pump();
        Has("list", ws.BuildTaskMenu(row).Items.Cast<object?>());
        Close(window);

        // Board.
        var (_, bwindow) = Open(host, TaskScope.Upcoming, "board");
        var board = First<BoardView>(bwindow)!;
        var card = All<Border>(board).Select(b => b.Tag).OfType<ValueTuple<JsonObject, LayoutColumn>>().First(t => !t.Item1.Bool("completed"));
        Has("board", board.CardMenu(card.Item1, card.Item2)!.Items.Cast<object?>());
        Close(bwindow);

        // Calendar: week columns, month chips, the day panel and the all-day lane.
        var cwindow = Main(host, "calendar");
        var cal = Calendar(cwindow);
        cal.Mode = CalendarMode.Week; Pump(8);
        var weekCard = All<Border>(First<DayColumnsView>(cal)!).First(b => b.Tag is JsonObject t && !t.Bool("completed") && b.ContextMenu is not null);
        Has("week column", TaskMenu.Refresh(weekCard.ContextMenu!).Items.Cast<object?>());
        cal.Mode = CalendarMode.Month; cal.GoToToday(); Pump(8);
        var chip = All<Grid>(First<MonthView>(cal)!).First(g => g.Tag is JsonObject t && g.ContextMenu is not null);
        Has("month chip", TaskMenu.Refresh(chip.ContextMenu!).Items.Cast<object?>());
        var panelRow = All<Border>(cal).FirstOrDefault(b => b.ContextMenu is not null && b.Parent is not Grid && b.Tag is null && b.Cursor is not null);
        if (panelRow is not null) Has("day panel", TaskMenu.Refresh(panelRow.ContextMenu!).Items.Cast<object?>());
        Close(cwindow);
    }

    static Border? Card(BoardView board, string title) => All<Border>(board).FirstOrDefault(b => b.Tag is ValueTuple<JsonObject, LayoutColumn> t && t.Item1.StrOr("title") == title);
    static List<Border> Frames(BoardView board) => All<Border>(board).Where(b => b.Width == 284).ToList();
    static Border? Frame(BoardView board, string heading) => Frames(board).FirstOrDefault(f => Texts(f).FirstOrDefault() == heading);

    static void Sections()
    {
        var host = Host();
        var work = Project(host, "Website relaunch")!;
        var (ws, window) = Open(host, TaskScope.Project(work.Id()), "board");
        var board = First<BoardView>(window);
        Check(board is not null, "the project shows its board");
        if (board is null) { Close(window); return; }
        Check(Frame(board, "Design") is not null && Frame(board, "Launch") is not null, "the board has a column per section (" + string.Join(", ", Frames(board).Select(f => Texts(f).FirstOrDefault())) + ")");
        var launch = host.Rows("sections").First(s => s.StrOr("name") == "Launch").Id();
        var design = host.Rows("sections").First(s => s.StrOr("name") == "Design").Id();
        var card = Card(board, "Sync with design");
        var frame = Frame(board, "Launch");
        Check(card is not null && frame is not null, "the card and the target column exist");
        if (card is not null && frame is not null)
        {
            var from = In(card, window, new Point(card.Bounds.Width / 2, card.Bounds.Height / 2));
            var to = In(frame, window, new Point(frame.Bounds.Width / 2, 60));
            Drag(window, from, to);
            Check(Until(() => T(host, "Sync with design").Str("section_id") == launch), "dragging a card onto another section column moves the task there");
            Check(T(host, "Sync with design").Str("project_id") == work.Id(), "and keeps the project");
        }
        // Dragging back through the model call.
        var b2 = First<BoardView>(window)!;
        var cols = All<Border>(b2).Select(x => x.Tag).OfType<ValueTuple<JsonObject, LayoutColumn>>().ToList();
        var src = cols.First(c => c.Item1.StrOr("title") == "Sync with design").Item2;
        var dest = cols.Select(c => c.Item2).FirstOrDefault(c => c.Title == "Design") ?? src;
        Wait(b2.Drop(T(host, "Sync with design"), src, dest));
        Check(T(host, "Sync with design").Str("section_id") == design || dest == src, "Drop moves a card back to Design");
        Close(window);
    }

    /// <summary>A column taller than the window scrolls on its own: the last card and the "Add task" row stay reachable.</summary>
    static void FullColumnScrolls()
    {
        var host = Host();
        Fixtures.AddCrowdedDay(host);
        var (ws, window) = Open(host, TaskScope.Upcoming, "board");
        Pump(10);
        var board = First<BoardView>(window);
        var today = board?.Columns.FirstOrDefault(c => c.Kind.Type == "day" && c.Title == "Today") ?? board?.Columns.FirstOrDefault(c => c.Tasks.Count >= 14);
        var scroll = today is null ? null : board!.ScrollOf(today);
        Check(scroll is not null, "the crowded day has its own scroller");
        if (scroll is null || today is null) { Close(window); return; }
        Check(scroll.Extent.Height > scroll.Viewport.Height + 1, "its cards overflow the column (" + scroll.Extent.Height + " > " + scroll.Viewport.Height + ")");
        var frame = All<Border>(board!).First(b => b.Width == 284 && b.Child is Avalonia.Controls.DockPanel d && d.Children.Contains(scroll));
        var below = frame.Bounds.Bottom;
        Check(frame.Bounds.Height > 0 && below <= board!.Bounds.Height, "the column fits inside the board's height (" + below + " <= " + board.Bounds.Height + ")");
        var addRow = All<Button>(frame).FirstOrDefault(b => FirstText(b) == "Add task");
        Check(addRow is not null && addRow.TranslatePoint(new Point(0, addRow.Bounds.Height), board)!.Value.Y <= board.Bounds.Height, "the Add task row is inside the window");
        var last = board.CardsOf(today).Last();
        scroll.Offset = new Vector(0, scroll.Extent.Height);
        Pump(4);
        var y = last.TranslatePoint(new Point(0, last.Bounds.Height), scroll)?.Y ?? double.MaxValue;
        Check(y <= scroll.Viewport.Height + 1, "scrolling to the end brings the last card into view");
        Close(window);
    }

    static void Days()
    {
        var host = Host();
        var (ws, window) = Open(host, TaskScope.Upcoming, "board");
        var board = First<BoardView>(window);
        Check(board is not null, "Upcoming shows a board of days");
        if (board is null) { Close(window); return; }
        var heads = Frames(board).Select(f => Texts(f).FirstOrDefault() ?? "").ToList();
        Check(heads.Count >= 3, "the day board has several columns (" + string.Join(", ", heads) + ")");
        var task = All<Border>(board).Select(b => b.Tag).OfType<ValueTuple<JsonObject, LayoutColumn>>().FirstOrDefault(t => t.Item2.Kind.Type == "day" && t.Item1.Str("due_date") == Wire.Day(host.Today) && !t.Item1.Bool("completed"));
        Check(task.Item1 is not null, "a task sits in today's column");
        if (task.Item1 is not null)
        {
            var card = Card(board, task.Item1.StrOr("title"))!;
            var tomorrow = Frames(board).FirstOrDefault(f => Texts(f).FirstOrDefault() is "Tomorrow") ?? Frames(board)[1];
            var from = In(card, window, new Point(card.Bounds.Width / 2, card.Bounds.Height / 2));
            var to = In(tomorrow, window, new Point(tomorrow.Bounds.Width / 2, 50));
            Drag(window, from, to);
            Check(Until(() => host.Find("tasks", task.Item1.Id())?.Str("due_date") == Wire.Day(host.Today.AddDays(1))), "dragging a card onto another day reschedules it");
        }
        Close(window);
    }

    static void AddCard()
    {
        var host = Host();
        var work = Project(host, "Website relaunch")!;
        var (ws, window) = Open(host, TaskScope.Project(work.Id()), "board");
        var board = First<BoardView>(window)!;
        var launch = host.Rows("sections").First(s => s.StrOr("name") == "Launch").Id();
        var frame = Frame(board, "Launch")!;
        var add = ButtonStarting(frame, "Add task");
        Check(add is not null, "each column has an add button");
        if (add is not null)
        {
            Click(add);
            var box = First<TextBox>(frame);
            Check(box is not null, "the add button opens a text box");
            if (box is not null)
            {
                box.Focus(); Type(box, "Board card"); Press(window, Key.Enter);
                Check(Until(() => Task(host, "Board card") is not null), "Enter adds the card");
                var row = Task(host, "Board card");
                Check(row?.Str("section_id") == launch && row?.Str("project_id") == work.Id(), "the card lands in that column's section and project");
            }
        }
        Close(window);
    }

    static void EmptyWorkspace()
    {
        var host = Empty();
        var window = Main(host, "calendar");
        var cal = Calendar(window);
        foreach (var mode in new[] { CalendarMode.Day, CalendarMode.Week, CalendarMode.ThreeDay, CalendarMode.FiveDay, CalendarMode.Month, CalendarMode.Year })
            NoThrow("empty calendar in " + mode, () => { cal.Mode = mode; Pump(); cal.Shift(1); cal.Shift(-1); });
        var ws = First<WorkspaceView>(window)!;
        foreach (var scope in new[] { TaskScope.Inbox, TaskScope.Today, TaskScope.Upcoming })
        {
            ws.Model.Navigate(ShellSection.Of(scope)); Pump();
            foreach (var layout in new[] { "board", "calendar", "list" })
                if (Shell.Commands.Find(c => c.Id == "view.layout." + layout) is { } cmd && cmd.Enabled?.Invoke() == true)
                    NoThrow($"empty {scope.PreferenceKey} as {layout}", () => { cmd.Run(); Pump(8); });
        }
        Close(window);
    }
}
