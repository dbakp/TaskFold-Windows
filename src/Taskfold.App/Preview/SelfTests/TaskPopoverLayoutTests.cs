using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// The redesigned task popover and the expanded task view: scrolling the card does no layout, every property row opens its own picker beside the row
/// while the card stays put (Esc closes the picker first, then the card), the header stays pinned, the actions live in the "..." menu, the composer sends,
/// and the expanded view opens, saves and closes from the shortcut, the button and the scrim.
/// </summary>
internal static class TaskPopoverLayoutTests
{
    public static void Run()
    {
        Group("popover scrolling", Scrolling);
        Group("popover pickers", Pickers);
        Group("popover layout", Layout);
        Group("expanded task view", Expanded);
        Group("popover add menu and reminders", AddMenu);
        Group("popover delete", DeleteFromMenu);
        Group("popover repeat picker", RepeatPicker);
        Group("more menu and paste placement", MoreMenuAndPaste);
    }

    /// <summary>TASKFOLD_SELFTEST_ONLY=moremenu: just the "..." menu and paste placement checks.</summary>
    public static void RunMoreMenuOnly() => Group("more menu and paste placement", MoreMenuAndPaste);

    /// <summary>TASKFOLD_SELFTEST_ONLY=addmenu: just the + Add menu and the delete checks.</summary>
    public static void RunAddMenuOnly()
    {
        Group("popover add menu and reminders", AddMenu);
        Group("popover delete", DeleteFromMenu);
        Group("popover repeat picker", RepeatPicker);
    }

    // The "..." button must open its menu with items in the popover, the expanded view and the task window, and pasting an image into a comment must not move the card.
    static void MoreMenuAndPaste()
    {
        var (host, id, window, ws) = Open();
        void MenuOpens(TaskDetailView view, string where)
        {
            Check(!view.MenuIsOpen, where + ": the menu starts closed");
            // A real press and release, as the mouse does it (a raised Click event skipped the press handler that swallowed every click).
            var top = (TopLevel.GetTopLevel(view.MoreButton) as Window)!;
            var at = view.MoreButton.TranslatePoint(new Point(view.MoreButton.Bounds.Width / 2, view.MoreButton.Bounds.Height / 2), top)!.Value;
            top.MouseMove(at, RawInputModifiers.None); Pump();
            top.MouseDown(at, MouseButton.Left, RawInputModifiers.None); Pump();
            top.MouseUp(at, MouseButton.Left, RawInputModifiers.None); Pump(3);
            Check(Until(() => view.MenuIsOpen), where + ": a mouse click on the ... button opens the menu");
            Check(view.MenuItemCount >= 5, where + ": the menu has its items (" + view.MenuItemCount + ")");
            view.ToggleMenu(); Pump(3);
            Check(!view.MenuIsOpen, where + ": clicking again closes it");
        }
        MenuOpens(ws.PopoverEditor!, "popover");

        // Edits of every kind: the card keeps its top-left corner (it may only shift up to stay inside the window), for a row near the top and one near the bottom.
        var rows = ws.Model.Rows.OfType<TaskLine>().Where(r => r.Depth == 0).ToList();
        foreach (var target in new[] { id, rows[0].Id, rows[^1].Id })
        {
            ws.OpenTask(target); Pump(24);
            var card = ws.PopoverCard!; var view = ws.PopoverEditor!;
            var layer = (Canvas)card.Parent!;
            Check(Edits(host, target, view, () => new Point(Canvas.GetLeft(card), Canvas.GetTop(card)), () => (card.Bounds.Height, card.Bounds.Bottom, layer.Bounds.Height - WorkspaceView.PopoverMargin), "popover"), "popover edits done");
            ws.ClosePopover(); Pump(4);
        }

        // Expanded view: top edge fixed while content grows.
        ws.OpenExpanded(id, true); Pump(10);
        if (ws.ExpandedEditor is { } expanded)
        {
            MenuOpens(expanded, "expanded view");
            var card = ws.ExpandedCard!;
            Point Top() => card.TranslatePoint(default, window) ?? default;
            Edits(host, id, expanded, Top, () => (card.Bounds.Height, (Top().Y + card.Bounds.Height), window.Bounds.Height), "expanded view");
        }
        else Check(false, "the expanded view opened");
        ws.CloseExpandedForTest(); Pump(4);
        ws.OpenTask(id); Pump(8);
        ws.PopoverEditor!.Detach(); Pump(10);
        var own = DetailWindow.Windows.FirstOrDefault();
        Check(own is not null, "the task window opened");
        if (own is not null)
        {
            var detached = First<TaskDetailView>(own)!;
            MenuOpens(detached, "task window");
            detached.Scroller.Offset = default;
            Edits(host, id, detached, () => new Point(own.Position.X, own.Position.Y), () => (own.Bounds.Height, own.Position.Y + own.Bounds.Height, 100000), "task window");
        }
        foreach (var w in DetailWindow.Windows.ToList()) Close(w);
        Done(window);
    }

    /// <summary>Title wraps to more lines, a property changes, a comment is added, an image is attached: after each the card's top-left stays (unless it had to shift up to stay on screen).</summary>
    static bool Edits(AppHost host, string target, TaskDetailView view, Func<Point> where, Func<(double Height, double Bottom, double Limit)> size, string name)
    {
        void Same(string what, Point before)
        {
            Pump(14);
            var after = where(); var (_, bottom, limit) = size();
            var shifted = bottom >= limit - 0.5;
            Check(Math.Abs(after.X - before.X) < 0.5, name + ": " + what + " keeps the left edge (" + before.X + " -> " + after.X + ")");
            Check(Math.Abs(after.Y - before.Y) < 0.5 || (shifted && after.Y < before.Y), name + ": " + what + " keeps the top edge (" + before.Y + " -> " + after.Y + ", bottom " + bottom + " of " + limit + ")");
        }
        var b = where();
        view.TitleBox.Text = "A much longer title that has to wrap onto several lines of the card so that the header grows taller than before, then a few more words to be safe";
        view.Flush(); Same("a title that wraps", b);
        b = where();
        _ = TaskActions.Current.PatchAsync(host.Find("tasks", target)!, new JsonObject { ["priority"] = 1 }, "Priority");
        Same("changing the priority", b);
        b = where();
        view.CommentBox.Text = "A comment with a few words in it"; view.CommentSendButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Same("adding a comment", b);
        b = where();
        for (var i = 0; i < 2; i++) view.AttachCommentImage(new CommentImageData(FixtureImage.Png(320, 200), CommentImages.PastedName(), "image/png"));
        Same("pasting images", b);
        return true;
    }

    // A repeating task's Repeat picker used to patch the task again and again as its fields were built (each patch rebuilt the picker): opening it must settle and change nothing.
    static void RepeatPicker()
    {
        var host = Filled(Fixtures.AddPlanning);
        var id = DetailFixtures.RecurringTask(host);
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;
        ws.OpenTask(id); Pump(8);
        var view = ws.PopoverEditor!;
        var before = host.Find("tasks", id)!.ToJsonString();
        view.OpenEditor("repeat"); Pump(10);
        Check(Until(() => view.OpenPicker == "repeat"), "the Repeat picker of a repeating task opens");
        Pump(20);
        Check(host.Find("tasks", id)!.ToJsonString() == before, "opening it changes nothing in the task");
        Check(view.PickerOpen && ws.PopoverIsOpen, "...and it stays open");
        Press(window, Key.Escape); Pump(4);
        Check(!view.PickerOpen && ws.PopoverIsOpen, "Esc closes the picker, leaving the card");
        Done(window);
    }

    static string Bare(AppHost host, string title)
    {
        var row = MutationCapture.NewTask(AppHost.LocalUserId, null, null);
        row["title"] = title; row["created_at"] = Wire.Instant(DateTimeOffset.UtcNow.AddDays(-1));
        Wait(host.CommitAsync([new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row }]));
        return row.Id();
    }

    // ---- The + Add menu and the Reminder picker apply what they offer (until now only opening them was tested) ----

    static void AddMenu()
    {
        var host = Filled(Fixtures.AddPlanning);
        var id = Bare(host, "Add menu target");
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;
        ws.OpenTask(id); Pump(8);
        var view = ws.PopoverEditor!;
        JsonObject Live() => host.Find("tasks", id)!;
        void Add(string header, string picker)
        {
            Check(ClickMenu(view.RowButton("add")!, header), "+ Add offers " + header);
            Pump(6);
            Check(Until(() => view.OpenPicker == picker), "+ Add > " + header + " opens the " + picker + " picker (open: " + view.OpenPicker + ")");
        }
        void Esc(string what, bool mustBeOpen = false)
        {
            // A pick that settles the choice (a day, a priority) closes its picker by itself; one that does not (a ticked label) leaves it open, and then Esc must close it.
            if (mustBeOpen) Check(view.PickerOpen, "(the " + what + " picker is still open after the pick)");
            if (view.PickerOpen) { Press(window, Key.Escape); Pump(6); }
            Check(!view.PickerOpen && ws.PopoverIsOpen, "Esc closes the " + what + " picker and leaves the card (picker " + view.PickerOpen + ", card " + ws.PopoverIsOpen + ", focus " + window.FocusManager?.GetFocusedElement()?.GetType().Name + ")");
        }

        Add("Date", "when");
        Click(ButtonStarting(view.PickerContent!, "Tomorrow")!);
        Check(Until(() => Live().StrOr("due_date") == Day(host, 1)), "Add > Date > Tomorrow applies (due " + Live().StrOr("due_date") + ")");
        Esc("date");

        Add("Priority", "priority");
        var p1 = All<Button>(view.PickerContent!).FirstOrDefault(b => FirstText(b).Contains("1"));
        Check(p1 is not null, "the new Priority picker lists the priorities");
        if (p1 is not null) Click(p1);
        Check(Until(() => Live()["priority"]?.GetValue<int>() == 1), "Add > Priority > 1 applies");
        Esc("priority");

        Add("Labels", "labels");
        var box = All<CheckBox>(view.PickerContent!).FirstOrDefault();
        Check(box is not null, "the new Labels picker lists labels");
        if (box is not null) { box.IsChecked = true; Pump(6); }
        Check(Until(() => Live()["labels"] is JsonArray { Count: > 0 }), "Add > Labels > a ticked label applies");
        Esc("labels", mustBeOpen: true);

        // Reminder: the planned-time switch writes (and removes) the reminder.
        Add("Reminder", "reminders");
        var planned = All<ToggleSwitch>(view.PickerContent!).First();
        var startOn = ReminderSpec.PlannedEnabled(Live());
        Check(planned.IsEnabled && (planned.IsChecked == true) == startOn, "the planned-time switch shows the task's state (" + (startOn ? "on" : "off") + ") and can be changed");
        planned.IsChecked = !startOn; Pump(6);
        Check(Until(() => ReminderSpec.PlannedEnabled(Live()) == !startOn), "flipping the planned-time switch writes the reminder setting");
        Check(view.PickerOpen, "(the picker stays open while it is used)");
        All<ToggleSwitch>(view.PickerContent!).First().IsChecked = startOn; Pump(6);
        Check(Until(() => ReminderSpec.PlannedEnabled(Live()) == startOn), "flipping it back restores it");
        var addReminder = ButtonNamed(view.PickerContent!, "Add reminder");
        Check(addReminder is not null && addReminder.IsEnabled, "the picker offers Add reminder");
        if (addReminder is not null)
        {
            var dialogs = OpenDialogs().Count;
            Click(addReminder); Pump(8);
            Check(OpenDialogs().Count > dialogs, "Add reminder opens its sheet");
            CloseDialogs();
        }
        if (view.PickerOpen) Esc("reminder");

        Add("Deadline", "deadline");
        Check(Until(() => Live().StrOr("deadline_date") == Day(host, 0)), "Add > Deadline sets today as the deadline (" + Live().StrOr("deadline_date") + ")");
        Esc("deadline");

        Add("Estimate", "estimate");
        Check(Until(() => Live()["duration_minutes"]?.GetValue<int>() == 30), "Add > Estimate starts at 30 minutes");
        var q = ButtonStarting(view.PickerContent!, "15");
        if (q is not null) { Click(q); Check(Until(() => Live()["duration_minutes"]?.GetValue<int>() == 15), "...and a quick estimate changes it"); }
        Esc("estimate");

        Add("Repeat", "repeat");
        Check(view.PickerContent is { Bounds.Width: > 100 }, "Add > Repeat opens the repeat picker");
        Esc("repeat");

        // Every row that was added shows its value now.
        Check(Until(() => view.RowButton("when") is not null && view.RowButton("priority") is not null && view.RowButton("labels") is not null && view.RowButton("deadline") is not null && view.RowButton("estimate") is not null), "the rows added from the menu stay as rows");
        Done(window);
    }

    // ---- Deleting from the "..." menu closes the card and moves the keyboard on to the next row ----

    static void DeleteFromMenu()
    {
        var host = Filled(Fixtures.AddPlanning);
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;
        var list = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "TaskList");
        var all = ws.Model.Rows.OfType<TaskLine>().ToList();
        var at = all.FindIndex(r => r.Title == "Call the bank");
        Check(at >= 0 && at < all.Count - 1, "(the list has a task to delete with one after it)");
        var doomed = all[at];
        ws.OpenTask(doomed.Id); Pump(8);
        var view = ws.PopoverEditor!;
        view.FindMenuItem("Delete task…")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(6);
        Check(view.DeleteBarShown && ws.PopoverIsOpen, "Delete asks first");
        Click(view.DeleteConfirmButton!); Pump(10);
        Check(Until(() => host.Find("tasks", doomed.Id) is null), "the task is deleted");
        Check(Until(() => !ws.PopoverIsOpen), "the card closes");
        var after = ws.Model.Rows.OfType<TaskLine>().ToList();
        var next = after[Math.Min(at, after.Count - 1)];
        Check(Until(() => list.SelectedItems!.OfType<TaskLine>().Select(r => r.Id).SequenceEqual([next.Id])), "the row that took its place is selected (" + next.Title + ")");
        Check(Until(() => window.FocusManager?.GetFocusedElement() is Visual f && (f == list || list.IsVisualAncestorOf(f))), "the keyboard is in the list, so the arrow keys carry on from there");
        // Undo brings the task back.
        Shell.Run("edit.undo"); Pump(8);
        Check(Until(() => host.Find("tasks", doomed.Id) is not null), "Undo restores it");
        Done(window);
    }

    static (AppHost Host, string Id, MainWindow Window, WorkspaceView Ws) Open()
    {
        TaskDetailView.PreviewComments = true;
        TaskDetailView.AudioPanelFactory = _ => AudioRig.Sample(compact: true).Panel;
        var host = Filled(h => { Fixtures.AddPlanning(h); });
        var id = DetailFixtures.RichTask(host);
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;
        ws.OpenTask(id); Pump(8);
        return (host, id, window, ws);
    }

    static void Done(Window window)
    {
        TaskDetailView.PreviewComments = false; TaskDetailView.AudioPanelFactory = null;
        Close(window);
    }

    static Point Center(Visual v, Visual root) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), root) ?? default;

    static void Tap(Window window, Point at)
    {
        window.MouseMove(at, RawInputModifiers.None); Pump(2);
        window.MouseDown(at, MouseButton.Left, RawInputModifiers.None); Pump(2);
        window.MouseUp(at, MouseButton.Left, RawInputModifiers.None); Pump(4);
    }

    static int Comments(JsonObject? t) => t?["comments"]?.AsArray().Count ?? 0;

    // ---- Scrolling ----

    static void Scrolling()
    {
        var (_, _, window, ws) = Open();
        var view = ws.PopoverEditor!;
        var card = ws.PopoverCard!;
        var scroller = view.Scroller;
        Check(scroller.Extent.Height > scroller.Viewport.Height + 100, "the long task needs scrolling (extent " + scroller.Extent.Height + ", viewport " + scroller.Viewport.Height + ")");
        var bounds = card.Bounds; var at = (Canvas.GetLeft(card), Canvas.GetTop(card));
        window.CaptureRenderedFrame(); Pump(2);
        var passes = ws.PopoverLayoutPasses!.Value; var placements = ws.PopoverPlacements;
        var inside = Center(card, window);
        for (var i = 0; i < 40; i++)
        {
            window.MouseWheel(inside, new Vector(0, -1), RawInputModifiers.None); Pump(1);
            if (i % 8 == 0) window.CaptureRenderedFrame();
        }
        Check(scroller.Offset.Y > 100, "the wheel scrolls the card content (offset " + scroller.Offset.Y + ")");
        var after = ws.PopoverLayoutPasses!.Value;
        Check(after.Measures == passes.Measures, "40 wheel steps measure the card no more (" + passes.Measures + " -> " + after.Measures + ")");
        Check(after.Arranges == passes.Arranges, "...and arrange it no more (" + passes.Arranges + " -> " + after.Arranges + ")");
        Check(ws.PopoverPlacements == placements, "...and never re-anchor it (" + placements + " -> " + ws.PopoverPlacements + " placements)");
        Check(card.Bounds == bounds && (Canvas.GetLeft(card), Canvas.GetTop(card)) == at, "the card keeps its size and position while its content scrolls");
        var max = scroller.Extent.Height - scroller.Viewport.Height;
        for (var i = 0; i <= 30; i++) { scroller.Offset = new Vector(0, max * i / 30); Pump(1); }
        for (var i = 30; i >= 0; i--) { scroller.Offset = new Vector(0, max * i / 30); Pump(1); }
        Check(ws.PopoverLayoutPasses!.Value == passes && ws.PopoverPlacements == placements, "scrolling to the end and back by offset adds no layout pass or placement either");
        scroller.Offset = new Vector(0, max); Pump(2);
        var title = view.TitleBox.TranslatePoint(default, card);
        Check(title is { Y: >= 0 } && title.Value.Y < 80, "the title stays pinned at the top while the content scrolls (y " + title?.Y + ")");
        scroller.Offset = default; Pump(2);
        Done(window);
    }

    // ---- Pickers ----

    static void Pickers()
    {
        var (host, id, window, ws) = Open();
        var view = ws.PopoverEditor!;
        var card = ws.PopoverCard!;
        JsonObject Live() => host.Find("tasks", id)!;
        Rect CardRect() => new(Canvas.GetLeft(card), Canvas.GetTop(card), card.Bounds.Width, card.Bounds.Height);
        string[] keys = ["when", "deadline", "priority", "project", "labels", "reminders", "estimate"];
        foreach (var key in keys) Check(view.RowButton(key) is not null, "the " + key + " row is shown");
        Check(view.RowButton("add") is not null, "the + Add row is shown");

        Rect before = default;
        void OpenPicker(string key, bool mouse = false)
        {
            var row = view.RowButton(key)!;
            row.BringIntoView(); Pump(3);
            before = CardRect();
            Tap(window, Center(row, window));
            Check(Until(() => view.OpenPicker == key), "clicking the " + key + " row opens its picker (open: " + view.OpenPicker + ")");
            Pump(4);
            Check(ws.PopoverIsOpen && ReferenceEquals(ws.PopoverCard, card), "the card is still open after opening " + key);
            Check(CardRect() == before, "the card does not move or resize when the " + key + " picker opens");
            var body = view.PickerContent;
            Check(body is not null && body.IsEffectivelyVisible && body.Bounds.Width > 100, "the " + key + " picker has content");
            if (body is not null)
            {
                var shown = body.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault() ?? (Visual)body;
                var rect = new Rect(shown.TranslatePoint(default, window) ?? default, shown.Bounds.Size);
                Check(rect.Left >= -1 && rect.Top >= -1 && rect.Right <= window.Bounds.Width + 1 && rect.Bottom <= window.Bounds.Height + 1, "the " + key + " picker is inside the window (" + rect + ")");
            }
        }
        void ClosePicker(string key)
        {
            if (view.PickerOpen) { Press(window, Key.Escape); Pump(4); }
            Check(!view.PickerOpen && ws.PopoverIsOpen, "(" + key + " picker closed, card open)");
            // The card follows its row when the list re-sorts under a pick, but it never changes size.
            Check(CardRect().Width == before.Width, "the card keeps its width after the " + key + " pick (" + before + " -> " + CardRect() + ")");
        }

        // When: a real mouse click on the row opens the picker (this was the bug), and a quick day applies.
        OpenPicker("when", mouse: true);
        var tomorrow = ButtonStarting(view.PickerContent!, "Tomorrow");
        Check(tomorrow is not null && All<Calendar>(view.PickerContent!).Any(), "the When picker offers the quick days and a calendar");
        // The wheel over the calendar scrolls the picker down to what lies below it; the month does not change.
        {
            var whenCal = All<Calendar>(view.PickerContent!).First();
            var scroller = whenCal.FindAncestorOfType<ScrollViewer>()!;
            var month = whenCal.DisplayDate;
            var top = TopLevel.GetTopLevel(whenCal)!;
            var at = whenCal.TranslatePoint(new Point(whenCal.Bounds.Width / 2, whenCal.Bounds.Height / 2), top) ?? default;
            var offset = scroller.Offset.Y;
            for (var i = 0; i < 3; i++) { top.MouseWheel(at, new Vector(0, -1)); Pump(1); }
            Check(whenCal.DisplayDate.Year == month.Year && whenCal.DisplayDate.Month == month.Month, "the wheel over the When calendar does not change the month (" + month.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) + " -> " + whenCal.DisplayDate.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture) + ")");
            var room = scroller.Extent.Height - scroller.Viewport.Height;
            Check(room <= 0.5 || scroller.Offset.Y > offset, "the wheel over the calendar scrolls the picker (offset " + offset + " -> " + scroller.Offset.Y + ", room " + room + ")");
            scroller.Offset = scroller.Offset.WithY(0); Pump(2);
        }
        Click(tomorrow!);
        Check(Until(() => Live().StrOr("due_date") == Day(host, 1)), "Tomorrow applies at once (due " + Live().StrOr("due_date") + ")");
        ClosePicker("when");

        // Esc closes the picker first, then the card.
        OpenPicker("when");
        Press(window, Key.Escape); Pump(4);
        Check(!view.PickerOpen && ws.PopoverIsOpen, "Esc closes the picker and leaves the card");
        Press(window, Key.Escape); Pump(4);
        Check(!ws.PopoverIsOpen, "a second Esc closes the card");
        ws.OpenTask(id); Pump(8); view = ws.PopoverEditor!; card = ws.PopoverCard!;

        // Deadline: a date in the calendar.
        OpenPicker("deadline");
        var cal = All<Calendar>(view.PickerContent!).First();
        var deadline = host.Today.AddDays(9);
        cal.SelectedDate = deadline.ToDateTime(TimeOnly.MinValue); Pump(6);
        Check(Until(() => Live().StrOr("deadline_date") == Wire.Day(deadline)), "a calendar date applies as the deadline (" + Live().StrOr("deadline_date") + ")");
        ClosePicker("deadline");

        // Priority 1.
        OpenPicker("priority");
        var p1 = All<Button>(view.PickerContent!).FirstOrDefault(b => FirstText(b).Contains("1"));
        Check(p1 is not null, "the Priority picker lists the priorities");
        if (p1 is not null) Click(p1);
        Check(Until(() => Live()["priority"]?.GetValue<int>() == 1), "Priority 1 applies at once");
        ClosePicker("priority");

        // Project.
        OpenPicker("project");
        var lisbon = ButtonStarting(view.PickerContent!, "Lisbon trip") ?? All<Button>(view.PickerContent!).FirstOrDefault(b => FirstText(b).Contains("Lisbon"));
        var lisbonId = host.Rows("projects").First(p => p.StrOr("name") == "Lisbon trip").Id();
        Check(lisbon is not null, "the Project picker lists the projects");
        if (lisbon is not null) Click(lisbon);
        Check(Until(() => Live().StrOr("project_id") == lisbonId), "choosing a project moves the task there");
        ClosePicker("project");

        // Labels: tick one.
        OpenPicker("labels");
        var boxes = All<CheckBox>(view.PickerContent!).ToList();
        Check(boxes.Count >= 2, "the Labels picker lists the labels (" + boxes.Count + ")");
        var labelsBefore = Live()["labels"]?.ToJsonString();
        var unticked = boxes.FirstOrDefault(b => b.IsChecked == true);
        if (unticked is not null) { unticked.IsChecked = false; Pump(6); }
        Check(Until(() => Live()["labels"]?.ToJsonString() != labelsBefore), "unticking a label applies at once");
        ClosePicker("labels");

        // Reminder: it opens with content (the reminder list).
        OpenPicker("reminders");
        ClosePicker("reminders");

        // Estimate: 15 minutes.
        OpenPicker("estimate");
        var q = ButtonStarting(view.PickerContent!, "15");
        Check(q is not null, "the Estimate picker offers quick estimates");
        if (q is not null) Click(q);
        Check(Until(() => Live()["duration_minutes"]?.GetValue<int>() == 15 || Live()["estimate_minutes"]?.GetValue<int>() == 15 || Live().ToJsonString().Contains("\"15\"")), "a quick estimate applies at once");
        ClosePicker("estimate");

        // + Add menu.
        var add = view.RowButton("add")!;
        Check(add.Flyout is MenuFlyout { Items.Count: > 0 }, "the + Add row has a menu of the properties still unset");
        Check(Until(() => (view.RowButton("when")?.Content as Visual) is { } g && Texts(g).Any()), "the rows show their values again once the pickers close");
        Done(window);
    }

    // ---- Layout and actions ----

    static void Layout()
    {
        var (host, id, window, ws) = Open();
        var view = ws.PopoverEditor!;
        JsonObject Live() => host.Find("tasks", id)!;
        Check(!HasText(view, "Audio comments"), "there is no separate Audio comments section");
        Check(ButtonNamed(view, "Record") is null, "...and no big Record button");
        Check(ButtonNamed(view, "Duplicate") is null && ButtonNamed(view, "Move to Someday") is null && ButtonNamed(view, "Delete task…") is null, "Duplicate, Someday and Delete are not buttons at the bottom any more");
        view.Scroller.Offset = new Vector(0, 100000); Pump(3);
        Check(HasText(view, "Created "), "Created ... is a quiet caption at the bottom");
        view.Scroller.Offset = default; Pump(2);
        var titles = view.MenuTitles();
        Check(titles.Contains("Duplicate") && titles.Contains("Move to Someday") && titles.Contains("Delete task…"), "the … menu holds Duplicate, Move to Someday and Delete (" + string.Join(" | ", titles) + ")");
        Check(view.NotesBox.Watermark == "Add notes", "the notes field says Add notes");
        Check(view.RowButton("when")!.Bounds.Height == 36 && view.RowButton("project")!.Bounds.Height == 36, "property rows are 36 px");
        var unnamed = All<Button>(view).Where(b => b.IsVisible && b.Content is FluentIcons.Avalonia.SymbolIcon && string.IsNullOrEmpty(AutomationProperties.GetName(b))).Count();
        Check(unnamed == 0, "every icon-only button has a name for Narrator (" + unnamed + " without)");

        // Comment composer: the send button follows the text; Enter sends, Shift+Enter does not.
        view.Scroller.Offset = new Vector(0, 100000); Pump(3);
        var box = view.CommentBox; var send = view.CommentSendButton; var mic = view.MicButton;
        var start = Comments(Live());
        Check(!send.IsEnabled, "the send button is off while the comment is empty");
        box.Focus(); box.Text = "Looks good to me"; Pump(3);
        Check(send.IsEnabled, "the send button turns on with text");
        Press(window, Key.Enter, KeyModifiers.Shift); Pump(4);
        Check(Comments(Live()) == start, "Shift+Enter does not send");
        box.Focus(); Press(window, Key.Enter); Pump(6);
        Check(Until(() => Comments(Live()) == start + 1), "Enter sends the comment");
        Check(Until(() => string.IsNullOrEmpty(box.Text) && !send.IsEnabled), "the box empties and the send button rests again");
        box.Text = "Second one"; box.Focus(); Pump(2);
        Press(window, Key.Enter, KeyModifiers.Control); Pump(6);
        Check(Until(() => Comments(Live()) == start + 2), "Ctrl+Enter sends too (" + Comments(Live()) + " vs " + (start + 2) + ", send " + send.IsEnabled + ", text '" + box.Text + "', focus " + window.FocusManager?.GetFocusedElement()?.GetType().Name + ")");
        Check(mic is not null && mic.IsVisible, "the composer has a mic for audio comments");

        // Subtask: the ghost row adds one.
        view.Scroller.Offset = default; Pump(2);
        var ghost = All<TextBox>(view).FirstOrDefault(b => b.Watermark == "Add subtask");
        Check(ghost is not null, "the subtask list ends in a ghost Add subtask row");
        if (ghost is not null)
        {
            var kids = host.Rows("tasks").Count(t => t.StrOr("parent_id") == id);
            ghost.BringIntoView(); ghost.Focus(); ghost.Text = "Archive the old site"; Pump(2);
            Press(window, Key.Enter); Pump(8);
            Check(Until(() => host.Rows("tasks").Count(t => t.StrOr("parent_id") == id) == kids + 1), "typing in the Add subtask row and pressing Enter adds a subtask");
        }

        // Delete asks first, in a strip under the pinned header.
        var item = view.FindMenuItem("Delete task…")!;
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(6);
        Check(view.DeleteBarShown && host.Find("tasks", id) is not null, "Delete… asks first (the task is still there)");
        Check(view.DeleteConfirmButton is { IsEffectivelyVisible: true }, "the confirmation is on screen wherever the content is scrolled");
        Click(ButtonNamed(view, "Cancel")!);
        Check(!view.DeleteBarShown, "Cancel dismisses the confirmation");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Pump(6);
        Click(view.DeleteConfirmButton!); Pump(10);
        Check(Until(() => host.Find("tasks", id) is null), "Delete task deletes it");
        Done(window);
    }

    // ---- Expanded view ----

    static void Expanded()
    {
        var (host, id, window, ws) = Open();
        var list = window.GetVisualDescendants().OfType<ListBox>().First(l => l.Name == "TaskList");
        ws.ClosePopover(); Pump(4);
        // Ctrl+Shift+Enter with a task selected in the list.
        var row = ws.Model.Rows.OfType<TaskLine>().First(r => r.Depth == 0);
        list.SelectedItems!.Clear(); list.SelectedItems.Add(row); Pump(4);
        list.ContainerFromItem(row)?.Focus(); Pump(2);
        Press(window, Key.Enter, KeyModifiers.Control | KeyModifiers.Shift); Pump(8);
        Check(ws.ExpandedIsOpen && ws.ExpandedEditor?.TaskId == row.Id, "Ctrl+Shift+Enter in the list opens the expanded view of the selected task");
        if (!ws.ExpandedIsOpen) { Done(window); return; }
        var card = ws.ExpandedCard!;
        Check(Math.Abs(card.Bounds.Width - WorkspaceView.ExpandedWidth) < 1, "it is 720 px wide (" + card.Bounds.Width + ")");
        Check(card.Bounds.Height <= window.Bounds.Height * 0.85 + 1 && card.Bounds.Height >= window.Bounds.Height * 0.55, "...and up to 85% of the window tall (" + card.Bounds.Height + " of " + window.Bounds.Height + ")");
        var mid = Center(card, window);
        Check(Math.Abs(mid.X - window.Bounds.Width / 2) < 3 && mid.Y > window.Bounds.Height * 0.3 && mid.Y < window.Bounds.Height * 0.7, "...centred in the window");
        Check(!ws.PopoverIsOpen, "the popover gives way");
        Check(window.FindControl<Border>("TopDim") is { IsVisible: true }, "the dim reaches over the title bar, so the whole window is covered");
        Check(Until(() => ws.ExpandedEditor!.TitleBox.IsFocused), "opened by keyboard, the title has the caret");
        // Typing is saved when it closes.
        ws.ExpandedEditor!.TitleBox.Text = row.Title + " (expanded)"; Pump(2);
        Press(window, Key.Escape); Pump(6);
        Check(!ws.ExpandedIsOpen, "Esc closes the expanded view");
        Check(window.FindControl<Border>("TopDim") is { IsVisible: false }, "...and the title bar is bright again");
        Check(host.Find("tasks", row.Id)?.StrOr("title") == row.Title + " (expanded)", "...and saves what was typed");
        Check(window.FocusManager?.GetFocusedElement() is Visual f && (f == list || list.IsVisualAncestorOf(f)), "the keyboard is back in the list");

        // From the popover: the shortcut, then the scrim closes it.
        ws.OpenTask(id); Pump(8);
        Press(window, Key.Enter, KeyModifiers.Control | KeyModifiers.Shift); Pump(8);
        Check(ws.ExpandedIsOpen && !ws.PopoverIsOpen && ws.ExpandedEditor?.TaskId == id, "Ctrl+Shift+Enter in the popover expands it");
        if (ws.ExpandedIsOpen)
        {
            Check(ws.ExpandedEditor!.Expanded, "the editor is in its roomier layout");
            ws.ExpandedEditor!.TitleBox.Text = "Prepare the launch checklist, expanded"; Pump(2);
            Tap(window, new Point(8, window.Bounds.Height - 8));
            Check(!ws.ExpandedIsOpen, "a click on the scrim closes it");
            Check(host.Find("tasks", id)?.StrOr("title") == "Prepare the launch checklist, expanded", "...and saves");
        }

        // The expand button in the popover header.
        ws.OpenTask(id); Pump(8);
        var expand = ws.PopoverEditor!.ExpandButton;
        Check(!string.IsNullOrEmpty(AutomationProperties.GetName(expand)), "the Expand button has a name for Narrator");
        Click(expand); Pump(6);
        Check(ws.ExpandedIsOpen, "the expand button opens the expanded view");
        if (ws.ExpandedIsOpen)
        {
            ws.ExpandedEditor!.OpenEditor("priority"); Pump(8);
            Check(Until(() => ws.ExpandedEditor!.PickerOpen), "a property picker opens in the expanded view");
            Press(window, Key.Escape); Pump(4);
            Check(!ws.ExpandedEditor!.PickerOpen && ws.ExpandedIsOpen, "Esc closes the picker first");
            Press(window, Key.Escape); Pump(4);
            Check(!ws.ExpandedIsOpen, "then the view");
        }
        // The expand button with a real mouse click: the card has the keyboard (Esc works) but no caret sits in the title.
        ws.OpenTask(id); Pump(8);
        Tap(window, Center(ws.PopoverEditor!.ExpandButton, window)); Pump(8);
        Check(ws.ExpandedIsOpen, "a mouse click on the expand button opens the expanded view");
        if (ws.ExpandedIsOpen)
        {
            var title = ws.ExpandedEditor!.TitleBox;
            Check(Until(() => window.FocusManager?.GetFocusedElement() == ws.ExpandedCard), "the keyboard is on the card");
            Check(!title.IsFocused, "...and the title has no caret");
            Press(window, Key.Escape); Pump(4);
            Check(!ws.ExpandedIsOpen, "Esc still closes it");
        }
        // Enter on the focused expand button (keyboard) puts the caret in the title.
        ws.OpenTask(id); Pump(8);
        ws.PopoverEditor!.ExpandButton.Focus(); Pump(2);
        Press(window, Key.Enter); Pump(8);
        Check(Until(() => ws.ExpandedIsOpen), "Enter on the expand button opens the expanded view");
        if (ws.ExpandedIsOpen) { Check(Until(() => ws.ExpandedEditor!.TitleBox.IsFocused), "opened with the keyboard from the button, the title has the caret"); Press(window, Key.Escape); Pump(4); }
        // Ctrl+O still opens the separate window.
        ws.OpenTask(id); Pump(8);
        Press(window, Key.O, KeyModifiers.Control); Pump(6);
        Check(DetailWindow.Windows.Count >= 1, "Ctrl+O still opens the task in its own window");
        foreach (var w in DetailWindow.Windows.ToList()) Close(w);
        Done(window);
    }
}
