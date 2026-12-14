using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;
using CalendarMode = Taskfold.Core.CalendarMode;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Time blocking on the Day view, all with real (headless) pointer and key input: "Schedule a task" from the header menu and from an empty slot, dropping
/// an all-day chip or a day-panel row on the grid, the block's keys and menu, and Schedule my day as ghost blocks on the grid with Tomorrow / Someday.
/// </summary>
internal static class TimeBlockingTests
{
    public static void Run()
    {
        Group("timeblock", ScheduleSheet);
        Group("timeblock", DropOnGrid);
        Group("timeblock", BlockKeys);
        Group("timeblock", BlockMenu);
        Group("timeblock", Ghosts);
        Group("timeblock", DialogLinks);
        RitualData.Clock = null;
    }

    static AppHost Host()
    {
        var host = Filled(h => { Fixtures.AddPlanning(h); Fixtures.AddRitualData(h); });
        var at = host.Today.ToDateTime(new TimeOnly(8, 0));
        RitualData.Clock = () => new DateTimeOffset(at, host.Zone.GetUtcOffset(at));
        return host;
    }

    static (MainWindow Window, CalendarSection Cal, TimeGridCanvas Canvas) DayView(AppHost host)
    {
        var window = Main(host, "calendar");
        var cal = First<CalendarSection>(window)!;
        cal.Mode = CalendarMode.Day; cal.GoToToday(); Pump(8);
        var canvas = First<TimeGridCanvas>(cal)!;
        if (canvas.FindAncestorOfType<ScrollViewer>() is { } sv) { sv.Offset = default; Pump(); }
        return (window, cal, canvas);
    }

    static JsonObject T(AppHost host, string title) => Task(host, title)!;

    // ---- Real input ----

    static Point At(Control c, TopLevel top, double fx = 0.5, double fy = 0.5) => c.TranslatePoint(new Point(c.Bounds.Width * fx, c.Bounds.Height * fy), top) ?? default;

    static void Tap(TopLevel top, Point p, MouseButton button = MouseButton.Left)
    {
        top.MouseMove(p, RawInputModifiers.None); Pump();
        top.MouseDown(p, button, RawInputModifiers.None); Pump();
        top.MouseUp(p, button, RawInputModifiers.None); Pump(8);
    }

    static void Tap(Control c) => Tap((TopLevel)TopLevel.GetTopLevel(c)!, At(c, TopLevel.GetTopLevel(c)!));

    /// <summary>Presses on <paramref name="from"/>, drags to <paramref name="to"/> in steps and returns before the release so the preview can be read.</summary>
    static void Hold(TopLevel top, Point from, Point to)
    {
        top.MouseMove(from, RawInputModifiers.None); Pump();
        top.MouseDown(from, MouseButton.Left, RawInputModifiers.None); Pump();
        for (var i = 1; i <= 8; i++) top.MouseMove(new Point(from.X + (to.X - from.X) * i / 8, from.Y + (to.Y - from.Y) * i / 8), RawInputModifiers.LeftMouseButton);
        Pump();
    }

    static void Release(TopLevel top, Point at) { top.MouseUp(at, MouseButton.Left, RawInputModifiers.None); Pump(8); }

    /// <summary>A point in the grid at a minute of the day, in window coordinates (x a little right of the gutter, or at <paramref name="fx"/> of the width).</summary>
    static Point Slot(TimeGridCanvas canvas, TopLevel top, double minute, double fx = 0.5)
        => canvas.TranslatePoint(new Point(TimeGridCanvas.Gutter + (canvas.Bounds.Width - TimeGridCanvas.Gutter) * fx, minute / 60.0 * TimeGridCanvas.HourHeight), top) ?? default;

    static Window? Dialog() => OpenDialogs().FirstOrDefault();

    static Control? Chip(Visual root, string title) => All<Avalonia.Controls.Border>(root).FirstOrDefault(b => b.Tag is JsonObject t && t.StrOr("title") == title);

    // ---- Schedule a task ----

    static void ScheduleSheet()
    {
        var host = Host();
        var (window, cal, canvas) = DayView(host);

        // The header's Schedule menu opens with a real click and offers "Schedule a task…".
        var menu = All<Button>(cal).FirstOrDefault(b => b.Tag is "plannerScheduleMenu");
        Check(menu is not null && All<Button>(cal).Any(b => b.Tag is "scheduleMyDay"), "the Day header has a Schedule menu and Schedule my day");
        if (menu is not null)
        {
            Tap(menu);
            var flyout = menu.Flyout as MenuFlyout;
            Check(flyout is { IsOpen: true }, "a real click opens the Schedule menu");
            var item = flyout?.Items.OfType<MenuItem>().FirstOrDefault(m => m.Header as string == "Schedule a task…");
            Check(item is not null, "the menu holds Schedule a task…");
            flyout?.Hide(); Pump();
            item?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent)); Pump(8);
            var dialog = Dialog();
            Check(dialog is not null && First<TextBox>(dialog, b => b.Tag is "plannerTaskSearch") is not null, "Schedule a task… opens the searchable chooser");
            Check(dialog is not null && HasText(dialog, "9:00"), "from the menu it starts at 9:00 of the shown day");
            Close(dialog); CloseDialogs();
        }

        // A click on an empty slot (06:00-07:00 has nothing) opens the chooser for that time.
        Tap(window, Slot(canvas, window, 6 * 60 + 5));
        var sheet = Dialog();
        Check(sheet is not null, "clicking an empty slot opens Schedule a task");
        if (sheet is null) { Close(window); return; }
        Check(HasText(sheet, "6:00"), "the chooser names the clicked time (06:00)");
        var search = First<TextBox>(sheet, b => b.Tag is "plannerTaskSearch")!;
        var all = All<Button>(sheet).Count(b => b.Tag is string tag && tag.StartsWith("plannerChoose-"));
        Check(all >= 5, "the chooser lists open tasks (" + all + ")");
        Type(search, "maria");
        var choices = All<Button>(sheet).Where(b => b.Tag is string tag && tag.StartsWith("plannerChoose-")).ToList();
        Check(choices.Count == 1 && HasText(choices[0], "Email Maria about the schedule"), "searching narrows the list by title");
        Type(search, "website");
        Check(All<Button>(sheet).Count(b => b.Tag is string tag && tag.StartsWith("plannerChoose-")) >= 2, "and by project name");
        Type(search, "zzzz");
        Check(HasText(sheet, "No tasks found"), "an empty result says so");
        Type(search, "maria");
        Tap(All<Button>(sheet).First(b => b.Tag is string tag && tag.StartsWith("plannerChoose-")));
        var picker = First<TimePicker>(sheet);
        Check(picker is not null && picker.SelectedTime == new TimeSpan(6, 0, 0), "choosing the task opens the form at the clicked time");
        Check(First<CheckBox>(sheet, c => c.Tag is "plannerFixedTime") is not null && First<CheckBox>(sheet, c => c.Tag is "plannerHasEstimate") is not null, "with Fixed time and Set an estimate");
        var estimate = First<CheckBox>(sheet, c => c.Tag is "plannerHasEstimate")!;
        estimate.IsChecked = true; Pump();
        var minutes = First<TextBox>(sheet, b => b.Tag is "plannerEstimate")!;
        Type(minutes, "0");
        Check(First<Button>(sheet, b => b.Tag is "plannerSave")!.IsEnabled == false && HasText(sheet, "Choose an estimate between 1 minute and 7 days."), "an estimate outside 1 to 10,080 is refused");
        Type(minutes, "45");
        Tap(First<Button>(sheet, b => b.Tag is "plannerSave")!);
        Check(Until(() => T(host, "Email Maria about the schedule").StrOr("due_time").StartsWith("06:00")), "Save gives the task that start (" + T(host, "Email Maria about the schedule").StrOr("due_time") + ")");
        Check(T(host, "Email Maria about the schedule").Int("duration_minutes") == 45 && T(host, "Email Maria about the schedule").StrOr("due_date") == Day(host), "and the estimate, on the shown day");
        Check(Until(() => Dialog() is null), "the sheet closes");
        Wait(TaskActions.Current.UndoAsync()); Pump(8);
        Check(T(host, "Email Maria about the schedule").StrOr("due_time").Length == 0 && T(host, "Email Maria about the schedule").Int("duration_minutes") == 0, "one Undo takes the time and estimate back");

        // An overlap is named, a Cancel writes nothing.
        if (First<TimeGridCanvas>(cal)!.FindAncestorOfType<ScrollViewer>() is { } scroll) { scroll.Offset = new Vector(0, 12 * TimeGridCanvas.HourHeight - 150); Pump(); }
        Tap(window, Slot(First<TimeGridCanvas>(cal)!, window, 12 * 60 + 35));
        var second = Dialog();
        Check(second is not null && HasText(second, "12:30"), "a slot between blocks opens at that time" + (second is null ? " (no dialog)" : " (" + string.Join("|", Texts(second).Take(6)) + ")"));
        if (second is not null)
        {
            Tap(All<Button>(second).First(b => b.Tag is string tag && tag.StartsWith("plannerChoose-")));
            Check(!HasText(second, "Overlaps"), "no overlap warning at 12:30");
            First<TimePicker>(second)!.SelectedTime = new TimeSpan(10, 0, 0); Pump(8);
            Check(HasText(second, "Overlaps") && HasText(second, "Sync with design"), "moving the start into the 09:45 block warns about the overlap");
            var count = host.Rows("tasks").Count(t => t.StrOr("due_time").Length > 0);
            Tap(All<Button>(second).First(b => FirstText(b) == "Cancel"));
            Check(Until(() => Dialog() is null) && host.Rows("tasks").Count(t => t.StrOr("due_time").Length > 0) == count, "Cancel closes without writing");
        }
        Close(window);
    }

    // ---- Dropping on the grid ----

    static void DropOnGrid()
    {
        var host = Host();
        var (window, cal, canvas) = DayView(host);
        string? opened = null; var previous = Shell.OpenTask; Shell.OpenTask = id => opened = id;
        try
        {
            // A plain click on an all-day chip still opens the task.
            var chip = Chip(cal, "Write thank-you notes");
            Check(chip is not null, "today's untimed task is a chip in the all-day lane");
            if (chip is null) return;
            Tap(window, At(chip, window, 0.3));
            Check(opened == T(host, "Write thank-you notes").Id(), "a click on a chip opens the task");

            // Drag it to 07:00: the preview shows the start, the release gives the task that time.
            Hold(window, At(chip, window, 0.3), Slot(canvas, window, 7 * 60));
            Check(canvas.PreviewSlot is { Minute: 420 }, "while dragging, the grid previews 07:00 (" + canvas.PreviewSlot + ")");
            Release(window, Slot(canvas, window, 7 * 60));
            Check(Until(() => T(host, "Write thank-you notes").StrOr("due_time").StartsWith("07:00")), "dropping the chip at 07:00 gives the task that time (" + T(host, "Write thank-you notes").StrOr("due_time") + ")");
            Check(T(host, "Write thank-you notes").StrOr("due_date") == Day(host) && T(host, "Write thank-you notes").Int("duration_minutes") == 30, "on the same day, estimate kept");
            Check(First<TimeGridCanvas>(cal)!.PreviewSlot is null, "the preview is gone after the drop");
            Wait(TaskActions.Current.UndoAsync()); Pump(8);
            Check(T(host, "Write thank-you notes").StrOr("due_time").Length == 0, "one Undo takes the time back");

            // From the day panel: a row dragged to 06:30.
            canvas = First<TimeGridCanvas>(cal)!;
            var panel = First<DayPanel>(cal);
            var label = panel is null ? null : All<TextBlock>(panel).FirstOrDefault(t => t.Text == "Sort the receipts folder");
            Check(label is not null, "the day panel lists the untimed task");
            if (label is not null)
            {
                opened = null;
                Tap(window, At(label, window));
                Check(opened == T(host, "Sort the receipts folder").Id(), "a click on a day-panel row opens the task");
                Hold(window, At(label, window), Slot(canvas, window, 6 * 60 + 30));
                Check(canvas.PreviewSlot is { Minute: 390 }, "dragging a row previews 06:30 (" + canvas.PreviewSlot + ")");
                Release(window, Slot(canvas, window, 6 * 60 + 30));
                Check(Until(() => T(host, "Sort the receipts folder").StrOr("due_time").StartsWith("06:30")), "dropping the row gives the task 06:30");
            }

            // Released over the day panel (off the grid): nothing happens.
            canvas = First<TimeGridCanvas>(cal)!;
            chip = Chip(cal, "Email Maria about the schedule");
            if (chip is not null && First<DayPanel>(cal) is { } side)
            {
                var off = At(side, window, 0.5, 0.9);
                Hold(window, At(chip, window, 0.3), off);
                Check(canvas.PreviewSlot is null, "no preview off the grid");
                Release(window, off);
                Check(T(host, "Email Maria about the schedule").StrOr("due_time").Length == 0, "released off the grid leaves the task alone");
            }
        }
        finally { Shell.OpenTask = previous; }
        Close(window);
    }

    // ---- A block's keys and menu ----

    static Control? BlockAt(TimeGridCanvas canvas, double minute)
    {
        var y = minute / 60.0 * TimeGridCanvas.HourHeight;
        return canvas.Children.OfType<Control>().FirstOrDefault(c => c is not TextBox && Math.Abs(c.Bounds.Top - y) < 6 && c.Bounds.Height > 5);
    }

    static void BlockKeys()
    {
        var host = Host();
        var (window, cal, canvas) = DayView(host);
        string? opened = null; var previous = Shell.OpenTask; Shell.OpenTask = id => opened = id;
        try
        {
            var block = BlockAt(canvas, 9 * 60 + 45);
            Check(block is not null, "the 09:45 task has a block");
            if (block is null) return;
            Tap(window, At(block, window));
            Check(opened == T(host, "Sync with design").Id(), "a click opens the task");
            string Start() => T(host, "Sync with design").StrOr("due_time");
            Press(window, Key.Down);
            Check(Until(() => Start().StartsWith("10:00")), "Down moves the selected block 15 minutes later (" + Start() + ")");

            Press(window, Key.Down);
            Check(Until(() => Start().StartsWith("10:15")), "and again: the keys still work after the grid was rebuilt (" + Start() + ")");
            Press(window, Key.Up); Press(window, Key.Up);
            Check(Until(() => Start().StartsWith("09:45")), "Up moves it 15 minutes earlier (" + Start() + ")");
            Press(window, Key.Down, KeyModifiers.Shift);
            Check(Until(() => T(host, "Sync with design").Int("duration_minutes") == 75), "Shift+Down adds 15 minutes (" + T(host, "Sync with design").Int("duration_minutes") + ")");
            Press(window, Key.Up, KeyModifiers.Shift);
            Check(Until(() => T(host, "Sync with design").Int("duration_minutes") == 60), "Shift+Up takes 15 minutes off");
            Check(Start().StartsWith("09:45"), "a length change keeps the start");
            opened = null;
            Press(window, Key.Enter);
            Check(opened == T(host, "Sync with design").Id(), "Enter opens the task");
            Press(window, Key.Delete);
            Check(Until(() => Start().Length == 0), "Delete takes the time off (moves it to all day)");
            Check(T(host, "Sync with design").StrOr("due_date") == Day(host), "the day stays");
            Wait(TaskActions.Current.UndoAsync()); Pump(8);
            Check(Start().StartsWith("09:45"), "Undo puts the time back");
        }
        finally { Shell.OpenTask = previous; }
        Close(window);
    }

    static void BlockMenu()
    {
        var host = Host();
        var (window, cal, canvas) = DayView(host);
        var block = BlockAt(canvas, 9 * 60 + 45);
        if (block is null) { Check(false, "the 09:45 task has a block"); Close(window); return; }
        Tap(window, At(block, window, 0.5, 0.5), MouseButton.Right);
        var menu = TimeGridCanvas.LastMenu;
        Check(menu is { IsOpen: true }, "a real right click on a block opens its menu");
        var heads = menu?.Items.OfType<MenuItem>().Select(m => m.Header as string ?? "").ToList() ?? [];
        Check(new[] { "Open", "Complete", "Schedule", "Priority", "Move to", "Delete" }.All(heads.Contains), "it is the shared task menu: " + string.Join(", ", heads));
        Check(new[] { "Schedule…", "15 minutes earlier", "15 minutes later", "Add 15 minutes", "Remove 15 minutes", "Move to all day" }.All(heads.Contains), "plus the block's own items");
        void Run(string header) => menu!.Items.OfType<MenuItem>().First(m => m.Header as string == header).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Run("15 minutes later");
        Check(Until(() => T(host, "Sync with design").StrOr("due_time").StartsWith("10:00")), "15 minutes later moves it");
        Run("Add 15 minutes");
        Check(Until(() => T(host, "Sync with design").Int("duration_minutes") == 75), "Add 15 minutes lengthens it");
        Run("Remove 15 minutes"); Run("15 minutes earlier");
        Check(Until(() => T(host, "Sync with design").StrOr("due_time").StartsWith("09:45") && T(host, "Sync with design").Int("duration_minutes") == 60), "Remove 15 minutes and 15 minutes earlier undo those");
        Run("Move to all day");
        Check(Until(() => T(host, "Sync with design").StrOr("due_time").Length == 0 && T(host, "Sync with design").StrOr("scheduled_at").Length == 0), "Move to all day clears the time");
        Check(T(host, "Sync with design").StrOr("due_date") == Day(host) && Until(() => Chip(cal, "Sync with design") is not null), "and it is an all-day chip");

        // The chip's menu offers Schedule… for that task.
        var chip = Chip(cal, "Sync with design");
        if (chip is not null)
        {
            Tap(window, At(chip, window, 0.4), MouseButton.Right);
            var chipMenu = chip.ContextMenu;
            var chipHeads = TaskMenu.Refresh(chipMenu!).Items.OfType<MenuItem>().Select(m => m.Header as string ?? "").ToList();
            Check(chipHeads.Contains("Schedule…"), "an all-day chip's menu has Schedule…");
            TaskMenu.Refresh(chipMenu!).Items.OfType<MenuItem>().First(m => m.Header as string == "Schedule…").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent)); Pump(8);
            var dialog = Dialog();
            Check(dialog is not null && First<TimePicker>(dialog) is not null && HasText(dialog, "Sync with design"), "it opens the form for that task");
            Close(dialog); CloseDialogs();
        }
        Close(window);
    }

    // ---- Schedule my day on the grid ----

    static void Unfit(AppHost host)
    {
        foreach (var (name, minutes) in new[] { ("Write thank-you notes", 15), ("Sort the receipts folder", 15), ("Email Maria about the schedule", 15) })
            Wait(TaskActions.Current.PatchAsync(T(host, name), new JsonObject { ["duration_minutes"] = minutes }, "estimate"));
        foreach (var (name, minutes) in new[] { ("Marathon review", 720), ("Giant migration", 900) })
            Wait(TaskActions.Current.AddAsync(name, new JsonObject { ["due_date"] = Day(host), ["duration_minutes"] = minutes }));
        Pump(8);
    }

    static void Ghosts()
    {
        var host = Host();
        Unfit(host);
        var (window, cal, canvas) = DayView(host);
        var timedBefore = host.Rows("tasks").Count(t => t.StrOr("due_time").Length > 0);
        var start = All<Button>(cal).FirstOrDefault(b => b.Tag is "scheduleMyDay");
        Check(start is { IsEnabled: true }, "Schedule my day is enabled on today");
        if (start is null) { Close(window); return; }
        Tap(start);
        canvas = First<TimeGridCanvas>(cal)!;
        var ghosts = canvas.GhostViews.ToList();
        Check(ghosts.Count == 3, "the proposal shows a dashed ghost block per estimated task on the grid (" + ghosts.Count + ")");
        Check(First<Control>(cal, c => c.Tag is "scheduleProposal") is not null && HasText(cal, "Proposed:"), "with a proposal strip and its headline");
        Check(CalendarSection.ProposalBlocks.Count == 3 && host.Rows("tasks").Count(t => t.StrOr("due_time").Length > 0) == timedBefore, "nothing is written yet");
        Check(HasText(cal, "Didn't fit · 2") && ButtonNamed(cal, "Tomorrow") is not null && ButtonNamed(cal, "Someday") is not null, "the tasks that did not fit are listed with Tomorrow and Someday");

        // Drag a ghost down two hours with the mouse.
        var first = CalendarSection.ProposalBlocks[0];
        var view = ghosts.First(g => g.Id == first.TaskId).View;
        if (canvas.FindAncestorOfType<ScrollViewer>() is { } sv) { sv.Offset = new Vector(0, Math.Max(0, view.Bounds.Top - 120)); Pump(); }
        var from = At(view, window, 0.5, 0.2);
        Hold(window, from, new Point(from.X, from.Y + 2 * TimeGridCanvas.HourHeight));
        Release(window, new Point(from.X, from.Y + 2 * TimeGridCanvas.HourHeight));
        var moved = CalendarSection.ProposalBlocks.First(b => b.TaskId == first.TaskId);
        Check(moved.Start > first.Start.AddMinutes(60), "dragging a ghost moves its proposed start (" + first.Start.ToString("HH:mm") + " to " + moved.Start.ToString("HH:mm") + ")");
        Check(host.Rows("tasks").Count(t => t.StrOr("due_time").Length > 0) == timedBefore, "a drag changes only the proposal");
        var before = moved.Start;
        Press(window, Key.Up);
        Check(CalendarSection.ProposalBlocks.First(b => b.TaskId == first.TaskId).Start == before.AddMinutes(-15), "Up nudges the selected ghost 15 minutes earlier");
        Press(window, Key.Down); Press(window, Key.Down);
        Check(CalendarSection.ProposalBlocks.First(b => b.TaskId == first.TaskId).Start == before.AddMinutes(15), "Down nudges it later, again after a rebuild");
        Press(window, Key.Delete);
        Check(CalendarSection.ProposalBlocks.Count == 2 && First<TimeGridCanvas>(cal)!.GhostViews.Count() == 2, "Delete takes the ghost out of the proposal");

        // Tomorrow and Someday on the tasks that did not fit.
        var marathon = T(host, "Marathon review").Id(); var giant = T(host, "Giant migration").Id();
        Tap(All<Button>(cal).First(b => b.Tag is string tag && tag == "scheduleTomorrow-" + marathon));
        Check(Until(() => T(host, "Marathon review").StrOr("due_date") == Day(host, 1)), "Tomorrow moves that task to tomorrow");
        Check(Until(() => First<Control>(cal, c => c.Tag is string t && t == "scheduleDidntFit-" + marathon) is null), "and it leaves the list");
        Tap(All<Button>(cal).First(b => b.Tag is string tag && tag == "scheduleSomeday-" + giant));
        Check(Until(() => TaskLists.SomedayListed(host.Rows("view_orders"), host.UserId).Contains(giant)), "Someday puts that task in Someday");
        Check(CalendarSection.ProposalBlocks.Count == 2, "the proposal is still open");

        // Enter applies everything as one undoable change.
        Press(window, Key.Enter);
        var kept = CalendarSection.ProposalBlocks.Count;
        Check(Until(() => CalendarSection.ProposalBlocks.Count == 0), "Enter applies the proposal and closes it");
        var timed = new[] { "Write thank-you notes", "Sort the receipts folder", "Email Maria about the schedule" }.Count(n => T(host, n).StrOr("due_time").Length > 0);
        Check(timed == 2, "the two kept blocks got their times (" + timed + " of 3; one was taken out, kept was " + kept + ")");
        Wait(TaskActions.Current.UndoAsync()); Pump(8);
        Check(new[] { "Write thank-you notes", "Sort the receipts folder", "Email Maria about the schedule" }.All(n => T(host, n).StrOr("due_time").Length == 0), "one Undo takes all the times back");
        Close(window);

        // Escape discards without writing; Ctrl+Alt+S (the command) starts it on a Day view.
        host = Host(); Unfit(host); timedBefore = host.Rows("tasks").Count(t => t.StrOr("due_time").Length > 0);
        (window, cal, canvas) = DayView(host);
        Shell.Run("plan.schedule"); Pump(8);
        Check(CalendarSection.ProposalBlocks.Count == 3 && Dialog() is null, "Plan > Schedule my day on a Day view proposes on the grid, not in a dialog");
        Press(window, Key.Escape);
        Check(CalendarSection.ProposalBlocks.Count == 0 && First<TimeGridCanvas>(cal)!.GhostViews.Count() == 0, "Escape discards the proposal");
        Check(host.Rows("tasks").Count(t => t.StrOr("due_time").Length > 0) == timedBefore, "and writes nothing");
        Tap(All<Button>(cal).First(b => b.Tag is "scheduleMyDay"));
        Tap(All<Button>(cal).First(b => b.Tag is "scheduleDiscard"));
        Check(CalendarSection.ProposalBlocks.Count == 0, "Discard closes it too");
        // Another day: the button is off and the command opens the dialog.
        cal.Shift(1); Pump(8);
        Check(All<Button>(cal).First(b => b.Tag is "scheduleMyDay") is { IsEnabled: false }, "on another day Schedule my day is off");
        Shell.Run("plan.schedule"); Pump(8);
        Check(Dialog() is not null, "and the command falls back to the dialog");
        CloseDialogs();
        Close(window);
    }

    static void DialogLinks()
    {
        var host = Host();
        Unfit(host);
        var view = new ScheduleMyDayView();
        var window = Show(view); view.Focus(); Pump();
        var marathon = T(host, "Marathon review").Id(); var giant = T(host, "Giant migration").Id();
        var tomorrow = All<Button>(view).FirstOrDefault(b => b.Tag is string t && t == "scheduleTomorrow-" + marathon);
        var someday = All<Button>(view).FirstOrDefault(b => b.Tag is string t && t == "scheduleSomeday-" + giant);
        Check(tomorrow is not null && someday is not null, "the dialog lists Tomorrow and Someday for each task that did not fit");
        if (tomorrow is not null) { Tap(tomorrow); Check(Until(() => T(host, "Marathon review").StrOr("due_date") == Day(host, 1)), "Tomorrow moves that one task"); }
        if (someday is not null) { Tap(All<Button>(view).First(b => b.Tag is string t && t == "scheduleSomeday-" + giant)); Check(Until(() => TaskLists.SomedayListed(host.Rows("view_orders"), host.UserId).Contains(giant)), "Someday puts that one task in Someday"); }
        Check(T(host, "Write thank-you notes").StrOr("due_time").Length == 0, "neither writes a time");
        Close(window);
    }
}
