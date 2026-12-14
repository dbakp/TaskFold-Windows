using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Avalonia.Input;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Calendar;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;
using CalendarMode = Taskfold.Core.CalendarMode;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Adding a task to a day from the calendar: the month cell "+", the week column "+", the day panel's add row, the Day view, and N / Ctrl+N.</summary>
internal static class CalendarAddTests
{
    public static void Run()
    {
        Group("calendar-add", MonthCell);
        Group("calendar-add", MonthDoubleClick);
        Group("calendar-add", WeekColumn);
        Group("calendar-add", Panel);
        Group("calendar-add", DayView);
        Group("calendar-add", Keys);
        Group("calendar-add", DateWords);
        Group("calendar-add", DraftSurvivesRebuild);
        Group("calendar-add", PanelOpensPopoverInside);
        Group("calendar-add", ClickAwayCommits);
        Group("calendar-add", NoMojibake);
    }

    static CalendarSection Cal(MainWindow w) => First<CalendarSection>(w)!;
    static DayQuickAdd? Field(Avalonia.Visual root) => First<DayQuickAdd>(root);
    static int Count(AppHost host) => host.Rows("tasks").Count;

    /// <summary>Types into the open field and presses Enter (Esc closes).</summary>
    static void Enter(MainWindow w, string text)
    {
        var box = Field(w)!.Box; box.Focus(); Type(box, text); Press(w, Key.Enter);
    }

    static void MonthCell()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        cal.Mode = CalendarMode.Month; cal.GoToToday(); Pump(8);
        var month = First<MonthView>(cal)!;
        var day = host.Today.AddDays(3);
        Check(month.PlusOf(day) is { IsVisible: false }, "a month cell's + is hidden until hovered");
        month.Hover(day); Pump();
        Check(month.PlusOf(day) is { IsVisible: true }, "hovering a cell shows its +");
        Click(month.PlusOf(day)!);
        Check(Field(cal) is { } f && f.Day == day, "clicking + opens the quick-add in that cell with the day prefilled");
        Check(cal.Selected == day, "the day becomes the selected one");

        Enter(window, "Plan the offsite");
        Check(Until(() => Task(host, "Plan the offsite")?.Str("due_date") == Wire.Day(day)), "Enter adds the task on that day");
        Check(Until(() => Field(cal) is { } again && again.Day == day), "the field stays open for the next task");
        Enter(window, "Book the venue");
        Check(Until(() => Task(host, "Book the venue")?.Str("due_date") == Wire.Day(day)), "a second Enter adds another task on the same day");

        var before = Count(host);
        Field(cal)!.Box.Focus(); Press(window, Key.Enter); Pump(8);
        Check(Count(host) == before && Field(cal) is not null, "an empty Enter adds nothing");
        Type(Field(cal)!.Box, "   "); Press(window, Key.Enter); Pump(8);
        Check(Count(host) == before, "a blank title adds nothing");

        var box = Field(cal)!.Box; box.Focus(); Type(box, "Never made"); Press(window, Key.Escape); Pump(8);
        Check(Field(cal) is null && Task(host, "Never made") is null && Count(host) == before, "Esc closes the field and creates no task");

        // Natural language works as in the composer: a word for a day moves the task there.
        cal.BeginQuickAdd(day); Pump(8);
        Enter(window, "Call Sam tomorrow");
        Check(Until(() => Task(host, "Call Sam") is not null), "the composer's parser runs: the date words leave the title");
        Check(Task(host, "Call Sam")?.Str("due_date") == Day(host, 1), "and its date wins over the cell's (" + Task(host, "Call Sam")?.Str("due_date") + ")");
        cal.Select(host.Today.AddDays(5)); Pump(8);
        Check(Field(cal) is null, "selecting another day closes the field");
        Close(window);
    }

    static void MonthDoubleClick()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        cal.Mode = CalendarMode.Month; cal.GoToToday(); Pump(8);
        var month = First<MonthView>(cal)!;
        var day = host.Today.AddDays(2);
        // Double click on the empty lower part of the cell (below its chips).
        var cell = month.PlusOf(day)!.GetVisualAncestors().OfType<Border>().First(b => b.Bounds.Width > 60);
        var point = cell.TranslatePoint(new Avalonia.Point(cell.Bounds.Width / 2, cell.Bounds.Height - 4), window)!.Value;
        window.MouseDown(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
        window.MouseUp(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
        window.MouseDown(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
        window.MouseUp(point, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None);
        Pump(8);
        Check(Field(cal) is { } f && f.Day == day, "double-clicking empty space in a month cell opens its quick-add");
        if (Field(cal) is not null) { Enter(window, "Dentist"); Check(Until(() => Task(host, "Dentist")?.Str("due_date") == Wire.Day(day)), "and adds to that day"); }
        Close(window);
    }

    static void WeekColumn()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        cal.Mode = CalendarMode.Week; cal.GoToToday(); Pump(8);
        var columns = First<DayColumnsView>(cal)!;
        var plus = All<Button>(columns).Where(b => b.Tag is "add").ToList();
        Check(plus.Count == columns.ColumnCount && plus.Count >= 5, "every week column has a + in its header");
        var target = columns.Days[2];
        Click(plus[2]);
        Check(Field(cal) is { } f && f.Day == target, "the header + opens the quick-add at the top of that column");
        Enter(window, "Send the invoice");
        Check(Until(() => Task(host, "Send the invoice")?.Str("due_date") == Wire.Day(target)), "Enter adds the task to that column's day");
        Check(Until(() => Field(cal) is not null), "the column field stays open");
        var box = Field(cal)!.Box; box.Focus(); Type(box, "Never made"); Press(window, Key.Escape); Pump(8);
        Check(Field(cal) is null && Task(host, "Never made") is null, "Esc closes the column field without a task");
        Close(window);
    }

    static void Panel()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        cal.Mode = CalendarMode.Week; cal.GoToToday(); cal.Select(host.Today.AddDays(1)); Pump(8);
        var panel = First<DayPanel>(cal);
        Check(panel is not null, "the day panel is shown");
        if (panel is null) { Close(window); return; }
        var row = All<Button>(panel).FirstOrDefault(b => b.Tag is "addrow");
        Check(row is not null && HasText(row, "Add task"), "the day panel has a + Add task row");
        Click(row!);
        Check(Field(cal) is { } f && f.Day == host.Today.AddDays(1), "the row turns into the quick-add for the selected day");
        Enter(window, "Review the budget");
        Check(Until(() => Task(host, "Review the budget")?.Str("due_date") == Day(host, 1)), "Enter adds to the selected day");
        Check(Until(() => First<DayPanel>(cal) is { } p && Field(p) is not null), "the panel field stays open");
        Enter(window, "Order lunch");
        Check(Until(() => Task(host, "Order lunch")?.Str("due_date") == Day(host, 1)), "and takes the next one");
        var before = Count(host);
        var box = Field(cal)!.Box; box.Focus(); Type(box, "Never made"); Press(window, Key.Escape); Pump(8);
        Check(Task(host, "Never made") is null && Count(host) == before, "Esc adds nothing");
        Check(First<DayPanel>(cal) is { } p2 && All<Button>(p2).Any(b => b.Tag is "addrow"), "Esc brings the ghost row back");
        Close(window);
    }

    static void DayView()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        cal.Mode = CalendarMode.Day; cal.GoToToday(); Pump(8);
        var add = All<Button>(cal).FirstOrDefault(b => b.Tag is "addday");
        Check(add is not null, "the Day view header has an Add task button");
        Click(add!);
        Check(Field(cal) is { } f && f.Day == host.Today, "it opens the quick-add for the day");
        Enter(window, "Water the plants");
        Check(Until(() => Task(host, "Water the plants")?.Str("due_date") == Day(host)), "Enter adds an untimed task to the day");
        Check(string.IsNullOrEmpty(Task(host, "Water the plants")?.Str("due_time")), "without a time");
        Close(window);

        // Timed: a double click or drag on a slot (the inline editor of the hour grid) creates the task at that day and time.
        host = Filled(Fixtures.AddPlanning);
        window = Main(host, "calendar"); cal = Cal(window);
        cal.Mode = CalendarMode.Day; cal.GoToToday(); Pump(8);
        var canvas = First<TimeGridCanvas>(cal)!;
        if (canvas.FindAncestorOfType<ScrollViewer>() is { } sv) { sv.Offset = default; Pump(); }
        canvas.BeginCreate(0, 6 * 60, 45); Pump();
        var slot = First<TextBox>(canvas)!; slot.Focus(); Type(slot, "Practice scales"); Press(window, Key.Enter);
        Check(Until(() => Task(host, "Practice scales") is not null), "the slot editor creates a task");
        var run = Task(host, "Practice scales");
        Check(run?.Str("due_date") == Day(host) && (run?.Str("due_time") ?? "").StartsWith("06:00") && run?.Int("duration_minutes") == 45, "at the slot's day, time and length");
        canvas.BeginCreate(0, 9 * 60, 30); Pump();
        var empty = First<TextBox>(canvas)!; empty.Focus(); Type(empty, "  "); var count = Count(host); Press(window, Key.Enter); Pump(8);
        Check(Count(host) == count, "an empty slot title creates nothing");
        Close(window);
    }

    static void Keys()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        cal.Mode = CalendarMode.Month; cal.GoToToday(); cal.Select(host.Today.AddDays(4)); Pump(8);
        cal.Focus(); Pump();
        Press(window, Key.N);
        Check(Field(cal) is { } f && f.Day == host.Today.AddDays(4), "N opens the quick-add for the selected day");
        Press(window, Key.Escape); Pump(8);
        Check(Field(cal) is null, "Esc closes it");
        cal.Select(host.Today.AddDays(6)); Pump(8);
        Shell.Run("task.new"); Pump(8);
        Check(Field(cal) is { } g && g.Day == host.Today.AddDays(6), "Ctrl+N (New task) adds to the selected day while the calendar shows");
        Enter(window, "Ctrl+N task");
        Check(Until(() => Task(host, "Ctrl+N task")?.Str("due_date") == Day(host, 6)), "and the task lands on that day");
        Close(window);
    }

    /// <summary>The day field's date rules (as the Mac: its capture starts on the day, the parsed words win): a date word wins and "tomorrow" is relative to today, a time keeps the cell's day, nothing leaves the cell's day.</summary>
    static void DateWords()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        cal.Mode = CalendarMode.Month; cal.GoToToday(); Pump(8);
        var day = host.Today.AddDays(3);
        cal.BeginQuickAdd(day); Pump(8);
        Enter(window, "Call Sam tomorrow");
        Check(Until(() => Task(host, "Call Sam") is not null), "the date word leaves the title");
        Check(Task(host, "Call Sam")?.Str("due_date") == Day(host, 1), "an explicit relative word is relative to today, not to the cell (" + Task(host, "Call Sam")?.Str("due_date") + ")");
        Enter(window, "Call Pat 3pm");
        Check(Until(() => Task(host, "Call Pat") is not null), "a time alone leaves the title");
        Check(Task(host, "Call Pat")?.Str("due_date") == Wire.Day(day) && (Task(host, "Call Pat")?.Str("due_time") ?? "").StartsWith("15:00"), "a time alone keeps the cell's day (" + Task(host, "Call Pat")?.Str("due_date") + " " + Task(host, "Call Pat")?.Str("due_time") + ")");
        Enter(window, "Water the ferns");
        Check(Until(() => Task(host, "Water the ferns")?.Str("due_date") == Wire.Day(day)), "no date word means the cell's day");
        Close(window);
    }

    /// <summary>A change elsewhere rebuilds the calendar; what is typed in the open field (and its caret) stays.</summary>
    static void DraftSurvivesRebuild()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        cal.Mode = CalendarMode.Month; cal.GoToToday(); cal.Select(host.Today.AddDays(2)); Pump(8);
        cal.BeginQuickAdd(); Pump(8);
        var box = Field(cal)!.Box; box.Focus(); Type(box, "Pay the electric bill"); box.CaretIndex = 7; Pump();
        var other = host.Rows("tasks").First(t => !t.Bool("completed"));
        Wait(TaskActions.Current.PatchAsync(other, new JsonObject { ["title"] = other.StrOr("title") + " (edited)" }, "Edit")); Pump(12);
        var again = Field(cal);
        Check(again is not null && again.Box.Text == "Pay the electric bill", "the draft survives a rebuild for an unrelated data change (" + again?.Box.Text + ")");
        Check(again is not null && again.Box.CaretIndex == 7, "and so does the caret (" + again?.Box.CaretIndex + ")");
        Check(again is not null && again.Box.IsKeyboardFocusWithin, "and the field keeps the keyboard");
        Press(window, Key.Escape); Pump(8);
        cal.BeginQuickAdd(); Pump(8);
        Check(Field(cal)?.Box.Text is null or "", "a closed field does not bring its old text back");
        Close(window);
    }

    /// <summary>Clicking away from a field with text adds it (like Enter); an empty field just closes.</summary>
    static void ClickAwayCommits()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        cal.Mode = CalendarMode.Month; cal.GoToToday(); Pump(8);
        var day = host.Today.AddDays(2);
        cal.BeginQuickAdd(day); Pump(8);
        var box = Field(cal)!.Box; box.Focus(); Type(box, "Typed then clicked away"); Pump();
        First<Button>(window, b => b.Focusable && b.IsVisible && b.Tag is not "addrow")!.Focus(); Pump(10);
        Check(Until(() => Task(host, "Typed then clicked away")?.Str("due_date") == Wire.Day(day)), "click-away commits the typed text on that day");
        Check(Until(() => Field(cal) is null), "and closes the field");
        var before = Count(host);
        cal.BeginQuickAdd(day); Pump(8);
        Field(cal)!.Box.Focus(); Pump();
        First<Button>(window, b => b.Focusable && b.IsVisible && b.Tag is not "addrow")!.Focus(); Pump(10);
        Check(Until(() => Field(cal) is null) && Count(host) == before, "an empty field closes silently on click-away");
        Close(window);
    }

    /// <summary>No garbled "Â·" (UTF-8 read as Latin-1) in any label or tooltip the calendar draws.</summary>
    static void NoMojibake()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        var cal = Cal(window);
        foreach (var mode in new[] { CalendarMode.Day, CalendarMode.Week, CalendarMode.Month })
        {
            cal.Mode = mode; cal.GoToToday(); Pump(8);
            cal.BeginQuickAdd(); Pump(8);
            var strings = All<TextBlock>(cal).Select(t => t.Text ?? "")
                .Concat(All<Control>(cal).Select(c => ToolTip.GetTip(c) as string ?? ""))
                .Concat(All<Control>(cal).Select(c => Avalonia.Automation.AutomationProperties.GetName(c) ?? ""));
            var bad = strings.FirstOrDefault(t => t.Contains('\u00C2') || t.Contains('\u00E2') && t.Contains('\u20AC'));
            Check(bad is null, mode + " view has no mojibake (" + bad + ")");
        }
        Close(window);
    }

    /// <summary>Opening a task from the day panel (its right edge) puts the popover inside the window and leaves the title alone.</summary>
    static void PanelOpensPopoverInside()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "calendar");
        window.Width = 1260; window.Height = 860;
        var cal = Cal(window);
        cal.Mode = CalendarMode.Week; cal.GoToToday(); Pump(10);
        var panel = First<DayPanel>(cal);
        Check(panel is not null, "the day panel is showing");
        if (panel is null) { Close(window); return; }
        var title = All<TextBlock>(panel).FirstOrDefault(t => t.Text == "Stand-up notes");
        Check(title is not null, "the panel lists today's tasks");
        if (title is null) { Close(window); return; }
        var rightEdge = panel.TranslatePoint(new Avalonia.Point(panel.Bounds.Width - 90, 0), window)!.Value.X;
        var y = title.TranslatePoint(new Avalonia.Point(2, title.Bounds.Height / 2), window)!.Value.Y;
        var at = new Avalonia.Point(rightEdge, y);
        window.MouseMove(at, Avalonia.Input.RawInputModifiers.None); Pump(2);
        window.MouseDown(at, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None); Pump(2);
        window.MouseUp(at, Avalonia.Input.MouseButton.Left, Avalonia.Input.RawInputModifiers.None); Pump(10);
        var ws = First<Views.WorkspaceView>(window)!;
        var card = ws.PopoverCard;
        Check(card is not null && card.IsVisible, "clicking a task in the day panel opens its popover");
        if (card is not null)
        {
            var left = Avalonia.Controls.Canvas.GetLeft(card); var top = Avalonia.Controls.Canvas.GetTop(card);
            var m = Views.WorkspaceView.PopoverMargin;
            Check(left >= m - 0.5 && left + card.Bounds.Width <= window.Bounds.Width - m + 0.5, "the card lies inside the window sideways (" + left + " + " + card.Bounds.Width + " in " + window.Bounds.Width + ")");
            Check(top >= m - 0.5 && top + card.Bounds.Height <= window.Bounds.Height - m + 0.5, "and vertically (" + top + " + " + card.Bounds.Height + " in " + window.Bounds.Height + ")");
            var focused = window.FocusManager?.GetFocusedElement() as Avalonia.Visual;
            Check(!(focused is TextBox && card.IsVisualAncestorOf(focused)), "the title is not focused or selected by opening from the calendar");
        }
        Close(window);
    }
}
