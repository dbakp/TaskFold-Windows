using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Daily;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Planning and reminders wiring: blocked tasks hidden from Today and Upcoming (and the View menu toggle), the Automatic reminder
/// applied wherever a task gets a time, the Focus-finished toast, "Set hours", the recovery-copies default, "Set a daily goal" and
/// the project week ring. Input is real headless mouse and keyboard on the window.
/// </summary>
internal static class PlanningWiringSelfTests
{
    public static void Run()
    {
        Group("planwire", Blocked);
        Group("planwire", AutomaticReminder);
        Group("planwire", AutomaticOnCalendarDrag);
        Group("planwire", FocusToast);
        Group("planwire", SetHours);
        Group("planwire", RecoveryDefault);
        Group("planwire", DailyGoalLink);
        Group("planwire", ProjectWeek);
    }

    // ---- Real input ----

    static Point Centre(Control c, Visual window) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window) ?? default;

    static void Tap(Window w, Control c, MouseButton button = MouseButton.Left)
    {
        Pump(6);   // a rebuilt header is laid out on the next render tick
        var p = Centre(c, w);
        w.MouseMove(p, RawInputModifiers.None); Pump();
        var raw = button == MouseButton.Right ? RawInputModifiers.RightMouseButton : RawInputModifiers.LeftMouseButton;
        w.MouseDown(p, button, raw); Pump();
        w.MouseUp(p, button, RawInputModifiers.None); Pump();
    }

    static MenuItem? MenuItemWith(Window w, string text)
        => w.GetVisualDescendants().OfType<MenuItem>().FirstOrDefault(m => m.IsEffectivelyVisible && m.Header is string h && h.Contains(text, StringComparison.Ordinal));

    // ---- Blocked tasks (P1, P2) ----

    static void Blocked()
    {
        var host = Filled(Fixtures.AddDaily);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var open = ws.Model.Rows.OfType<TaskLine>().Where(l => !l.Completed && l.Depth == 0).Take(2).ToList();
        Check(open.Count == 2, "Today has two open tasks to link");
        var (blocker, waiting) = (open[0].Id, open[1].Id);
        bool Shown(string id) => ws.Model.Rows.OfType<TaskLine>().Any(l => l.Id == id);
        Check(Shown(blocker) && Shown(waiting), "before any link both rows are listed");

        Wait(TaskActions.Current.SendAsync([TaskDependencies.Add(waiting, blocker, host.UserId, DateTimeOffset.UtcNow)]));
        Check(Until(() => !Shown(waiting)), "a task blocked by an open task is hidden from Today");
        Check(Shown(blocker), "its blocker stays");

        // View menu, by mouse: "Show blocked tasks" brings it back.
        var viewButton = ws.FindControl<Button>("ViewButton")!;
        Tap(window, viewButton);
        var item = MenuItemWith(window, "Show blocked tasks");
        Check(item is not null && item.IsEnabled, "the View menu offers Show blocked tasks on Today (" + (item is null ? "missing" : "ok") + ")");
        if (item is not null) Tap(window, item);
        Check(Until(() => Shown(waiting)), "choosing it lists the blocked task again");
        Check(host.Settings.Bool("showBlockedTasks.today", false) && !host.Settings.Bool("showBlockedTasks.upcoming", false), "the choice is kept on this device, for Today only");

        Tap(window, viewButton);
        var ticked = MenuItemWith(window, "Show blocked tasks");
        Check(ticked?.Header is string t && t.Contains('✓'), "the entry is ticked while on");
        if (ticked is not null) Tap(window, ticked);
        Check(Until(() => !Shown(waiting)), "choosing it again hides the task");
        Check(!host.Settings.Bool("showBlockedTasks.today", true), "and the choice is stored as off");

        // Completing the blocker releases the task.
        Wait(TaskActions.Current.ToggleAsync(host.Find("tasks", blocker)!));
        Check(Until(() => Shown(waiting), 4000), "once the blocker is done the task comes back");

        // The menu entry is for Today and Upcoming only.
        ws.Model.Navigate(ShellSection.Of(TaskScope.All)); Pump();
        Tap(window, viewButton);
        Check(MenuItemWith(window, "Show blocked tasks") is not { IsEnabled: true }, "All tasks does not offer it");
        Close(window);
    }

    // ---- Automatic reminder (P1) ----

    static void SetAutomatic(AppHost host, int minutes)
    {
        var previous = ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId);
        Wait(TaskActions.Current.SendAsync([MutationCapture.ReminderAutomatic(host.UserId, minutes, previous)]));
    }

    static string[] Specs(JsonObject? task) => task is null ? [] : ReminderSpec.Rows(task).OfType<JsonObject>().Select(r => r.StrOr("id")).ToArray();

    static void AutomaticReminder()
    {
        var host = Filled(Fixtures.AddDaily);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        SetAutomatic(host, 15);

        // Composer: a typed time gets the default.
        var box = ws.FindControl<TextBox>("CaptureBox")!;
        ws.NewTask(); Pump(4);
        Type(box, "Plan the offsite today 3pm");
        Press(window, Key.Enter);
        Check(Until(() => Task(host, "Plan the offsite") is not null), "the composer adds the task");
        var made = Task(host, "Plan the offsite");
        Check(made?.StrOr("due_time") == "15:00" && Specs(made).SequenceEqual([ReminderAutomatic.SpecId]), "a task added with a time gets the 15 minute reminder (" + string.Join(",", Specs(made)) + ")");

        // No time, no reminder.
        ws.NewTask(); Pump(4);
        Type(box, "Water the ferns today");
        Press(window, Key.Enter);
        Check(Until(() => Task(host, "Water the ferns") is not null), "a dated task without a time is added");
        Check(Specs(Task(host, "Water the ferns")).Length == 0, "and gets no reminder");

        // The When picker / row date popover / batch edit all write through PatchAsync: giving an untimed task a time adds it, undo takes both back.
        var plain = Task(host, "Water the ferns")!;
        Wait(TaskActions.Current.PatchAsync(plain, new JsonObject { ["due_time"] = "10:30" }, "Updated time"));
        var timed = host.Find("tasks", plain.Id())!;
        Check(Specs(timed).SequenceEqual([ReminderAutomatic.SpecId]), "setting a time later adds the default");
        Wait(TaskActions.Current.PatchAsync(timed, new JsonObject { ["due_time"] = "11:45" }, "Updated time"));
        Check(Specs(host.Find("tasks", plain.Id())).SequenceEqual([ReminderAutomatic.SpecId]), "changing the time again leaves the reminder alone (still one)");
        Wait(TaskActions.Current.UndoAsync()); Wait(TaskActions.Current.UndoAsync());
        var undone = host.Find("tasks", plain.Id())!;
        Check(string.IsNullOrEmpty(undone.Str("due_time")) && Specs(undone).Length == 0, "undo returns the time and the default together");

        // A task that already has its own reminder keeps exactly that one.
        var manual = Task(host, "Call the dentist")!;
        var own = ReminderSpec.Relative(-45, "11111111-1111-4111-8111-111111111111").Raw;
        Wait(TaskActions.Current.PatchAsync(manual, new JsonObject { ["due_time"] = null, ["reminder_specs"] = new JsonArray(own) }, "Own reminder"));
        Wait(TaskActions.Current.PatchAsync(host.Find("tasks", manual.Id())!, new JsonObject { ["due_time"] = "09:00" }, "Updated time"));
        Check(Specs(host.Find("tasks", manual.Id())).SequenceEqual(["11111111-1111-4111-8111-111111111111"]), "a reminder the user set is never replaced");

        // "No automatic reminder" adds nothing that fires.
        SetAutomatic(host, -1);
        var other = Task(host, "Pick up dry cleaning")!;
        Wait(TaskActions.Current.PatchAsync(other, new JsonObject { ["due_date"] = Day(host), ["due_time"] = "08:15" }, "Updated time"));
        Check(!ReminderSpec.PlannedEnabled(host.Find("tasks", other.Id())!) && !Specs(host.Find("tasks", other.Id())).Contains(ReminderAutomatic.SpecId), "with the default set to none no reminder is switched on");

        // Several tasks at once (batch edit) each get it.
        SetAutomatic(host, 30);
        var batch = new[] { "Tighten the hero headline", "Water the plants" }.Select(t => Task(host, t)!).ToList();
        Wait(TaskActions.Current.PatchAsync(batch, new JsonObject { ["due_time"] = "14:00" }, "Updated time"));
        Check(batch.All(b => Specs(host.Find("tasks", b.Id())).SequenceEqual([ReminderAutomatic.SpecId])), "a batch edit gives every task its default");

        // Copies and restores keep the reminders the task had (Mac applyReminderDefaults: false): duplicate, undo of a delete.
        var bare = batch[0];
        Wait(TaskActions.Current.PatchAsync(host.Find("tasks", bare.Id())!, new JsonObject { ["reminder_specs"] = new JsonArray() }, "Removed reminders"));
        Check(Specs(host.Find("tasks", bare.Id())).Length == 0, "a timed task can have its reminders removed");
        var copies = Wait(TaskActions.Current.DuplicateAsync(new[] { host.Find("tasks", bare.Id())! }));
        Check(copies.Count == 1 && Specs(host.Find("tasks", copies[0].Id())).Length == 0, "duplicating it does not add the default reminder (" + (copies.Count == 1 ? string.Join(",", Specs(host.Find("tasks", copies[0].Id()))) : "no copy") + ")");
        Wait(TaskActions.Current.DeleteAsync([host.Find("tasks", bare.Id())!]));
        Wait(TaskActions.Current.UndoAsync());
        Check(host.Find("tasks", bare.Id()) is { } back && Specs(back).Length == 0, "undoing its delete brings it back without a reminder");
        Close(window);
    }

    static void AutomaticOnCalendarDrag()
    {
        var host = Filled(Fixtures.AddPlanning);
        SetAutomatic(host, 15);
        var window = Main(host, "calendar");
        var cal = First<CalendarSection>(window)!;
        cal.Mode = Taskfold.Core.CalendarMode.Day; cal.GoToToday(); Pump(8);
        var canvas = First<TimeGridCanvas>(cal)!;
        if (canvas.FindAncestorOfType<ScrollViewer>() is { } sv) { sv.Offset = default; Pump(); }
        var x = canvas.TranslatePoint(new Point(TimeGridCanvas.Gutter + 30, 0), window)!.Value.X;
        var y0 = canvas.TranslatePoint(new Point(0, 6 * TimeGridCanvas.HourHeight + 2), window)!.Value.Y;
        var from = new Point(x, y0); var to = new Point(x, y0 + TimeGridCanvas.HourHeight - 4);
        window.MouseMove(from, RawInputModifiers.None); Pump();
        window.MouseDown(from, MouseButton.Left, RawInputModifiers.LeftMouseButton); Pump();
        for (var i = 1; i <= 6; i++) window.MouseMove(new Point(from.X, from.Y + (to.Y - from.Y) * i / 6), RawInputModifiers.LeftMouseButton);
        Pump();
        window.MouseUp(to, MouseButton.Left, RawInputModifiers.None); Pump();
        var box = First<TextBox>(canvas);
        Check(box is not null, "dragging over an empty hour opens the slot editor");
        if (box is null) { Close(window); return; }
        box.Focus(); Type(box, "Review the roadmap"); Press(window, Key.Enter);
        Check(Until(() => Task(host, "Review the roadmap") is not null), "Enter creates the task in the dragged slot");
        var row = Task(host, "Review the roadmap");
        Check(Specs(row).SequenceEqual([ReminderAutomatic.SpecId]), "a task made by dragging on the calendar gets the default reminder (" + string.Join(",", Specs(row)) + ")");
        Close(window);
    }

    // ---- Focus finished (P1) ----

    static void FocusToast()
    {
        var host = Filled(Fixtures.AddDaily);
        var notifier = new ConsoleNotifier(_ => { });
        var scheduler = new RemindersScheduler(host, notifier);
        scheduler.Start();
        var focus = FocusService.Instance;
        var task = host.Rows("tasks").First(t => !t.Bool("completed") && t.StrOr("title").Length > 0 && Row.DurationMinutes(t) is not null && !t.Bool("is_recurring"));
        string? Tag() => notifier.Scheduled.FirstOrDefault(p => p.Value.Request.Kind == ToastKind.FocusFinished).Key;
        try
        {
            Wait(focus.StartAsync(task.Id(), 25, pomodoro: false));
            Check(Until(() => Tag() is not null, 5000), "starting a focus session schedules its finish toast");
            if (Tag() is { } tag)
            {
                var (request, at) = notifier.Scheduled[tag];
                Check(request.Kind == ToastKind.FocusFinished && request.Title == "Time well spent", "it says Time well spent (" + request.Title + ")");
                Check(request.Body is { } b && b.StartsWith(task.StrOr("title"), StringComparison.Ordinal) && b.EndsWith("Your Focus timer is finished.", StringComparison.Ordinal), "naming the task and the finished timer");
                Check(Math.Abs((at - DateTimeOffset.Now).TotalMinutes - 25) < 1, "for when the 25 minutes are up (" + at + ")");
            }
            Wait(focus.PauseAsync());
            Check(Until(() => Tag() is null, 5000), "pausing withdraws it");
            Wait(focus.ResumeAsync());
            Check(Until(() => Tag() is not null, 5000), "resuming schedules it again");
            Wait(focus.AddTimeAsync(5));
            Check(Until(() => Tag() is not null && Math.Abs((notifier.Scheduled[Tag()!].At - DateTimeOffset.Now).TotalMinutes - 30) < 1.5, 5000), "adding time moves it later");
            // A reminder toast's Snooze / Complete / Tomorrow withdraws the task's toasts; the focus toast shares its group and must come back.
            scheduler.CancelTaskKeepingFocus(task.Id()); Pump(2);
            Check(Tag() is not null, "withdrawing the task's reminder toasts keeps its focus-finished toast");
            host.Settings.Set(AppSettings.RemindersEnabled, false);
            Check(Until(() => Tag() is null, 5000), "turning task reminders off withdraws it");
            host.Settings.Set(AppSettings.RemindersEnabled, true);
            Check(Until(() => Tag() is not null, 5000), "and on schedules it again");
            Wait(focus.FinishAsync());
            Check(Until(() => Tag() is null, 5000), "finishing early withdraws it");
        }
        finally { scheduler.Dispose(); }
    }

    // ---- Set hours (P1) ----

    static void SetHours()
    {
        var host = Filled(Fixtures.AddDaily);
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        bool Has(string tag) => All<Button>(window).Any(b => b.Tag as string == tag && b.IsEffectivelyVisible);
        Check(Has("planRing") && !Has("setHours"), "with working hours set the capsule offers Plan into the ring");

        Wait(host.CommitAsync([new Mutation { Table = "view_preferences", RecordId = "planner", Method = Mutation.Delete }]));
        Check(Until(() => Has("setHours")), "without working hours it offers Set hours instead");
        Pump(10);   // the list refresh swaps the header for a fresh one
        var button = All<Button>(window).First(b => b.Tag as string == "setHours");
        Tap(window, button);
        Check(Until(() => SettingsWindow.Instance is { } s && s.View.Tab == SettingsTab.Planning), "clicking Set hours opens Settings on the Planning tab (" + SettingsWindow.Instance?.View.Tab + ")");
        SettingsWindow.Instance?.Close(); Pump();

        // The ring's own menu leads to the same place.
        Pump(10);
        var ring = ws.GetVisualDescendants().OfType<DayRing>().First();
        Tap(window, ring, MouseButton.Right);
        var item = MenuItemWith(window, "Set working hours");
        Check(item is not null, "right-clicking the ring offers Set working hours");
        if (item is not null) Tap(window, item);
        Check(Until(() => SettingsWindow.Instance is { } s && s.View.Tab == SettingsTab.Planning), "and it opens the Planning tab too");
        SettingsWindow.Instance?.Close(); Pump();
        Close(window);
    }

    // ---- Daily recovery copies (P1) ----

    static void RecoveryDefault()
    {
        var host = Filled();
        Check(!host.Settings.Has("dailyBackups.enabled"), "a fresh workspace has not chosen");
        var view = new SettingsView(SettingsTab.Data);
        var window = Show(view, 700, 760); Pump(6);
        ToggleSwitch? Switch() => All<Grid>(view).Where(g => All<TextBlock>(g).Any(t => t.Text == "Daily recovery copies") && All<ToggleSwitch>(g).Any())
            .OrderBy(g => g.GetVisualDescendants().Count()).Select(g => All<ToggleSwitch>(g).First()).FirstOrDefault();
        Check(Switch()?.IsChecked == true, "daily recovery copies are on by default, as on the Mac");
        Tap(window, Switch()!);
        Check(Switch()?.IsChecked == false && !host.Settings.Bool("dailyBackups.enabled", true), "the user can turn them off");
        Close(window);
        var again = new SettingsView(SettingsTab.Data);
        var window2 = Show(again, 700, 760); Pump(6);
        var second = All<Grid>(again).Where(g => All<TextBlock>(g).Any(t => t.Text == "Daily recovery copies") && All<ToggleSwitch>(g).Any())
            .OrderBy(g => g.GetVisualDescendants().Count()).Select(g => All<ToggleSwitch>(g).First()).FirstOrDefault();
        Check(second?.IsChecked == false, "a saved choice of off is not overwritten by the new default");
        Close(window2);
    }

    // ---- Set a daily goal (P2) ----

    static void DailyGoalLink()
    {
        var host = Filled(Fixtures.AddDaily);
        var none = new MomentumGoals(host.ZoneId) { DailyTarget = 0, WeeklyTarget = 0 };
        Wait(TaskActions.Current.SendAsync([MutationCapture.ProductivityGoals(host.UserId, none.Validated().Document(), host.Find("view_preferences", "insights"))]));
        var view = new InsightsView(7);
        var window = Show(view, 900, 420); Pump(8);
        var link = ButtonNamed(view, "Set a daily goal");
        Check(link is not null, "with no daily goal the Momentum card offers Set a daily goal");
        if (link is null) { Close(window); return; }
        var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().First();
        Tap(window, link);
        Check(Until(() => window.FocusManager?.GetFocusedElement() is ToggleSwitch { Tag: "dailyGoalEnabled" }), "clicking it puts the keyboard on the daily goal switch");
        Check(scroll.Offset.Y > 0, "and scrolls the goals editor into view (offset " + scroll.Offset.Y + ")");
        Close(window);
    }

    // ---- Project week ring (P2) ----

    static string RingText(Control c) => string.Concat(All<TextBlock>(c).Select(t => t.Inlines is { Count: > 0 } i ? string.Concat(i.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)) : t.Text ?? ""));

    static void ProjectWeek()
    {
        var host = Filled();
        var work = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
        var window = Main(host, TaskScope.Project(work.Id()).PreferenceKey);
        var ws = First<WorkspaceView>(window)!;
        Control? Ring() => All<Control>(window).FirstOrDefault(c => c.Tag as string == "projectWeekRing" && c.IsEffectivelyVisible);
        Check(Until(() => Ring() is not null), "a project with estimated work this week shows its week ring under the title");
        var text = Ring() is { } r ? RingText(r) : "";
        Check(text.Contains("this week") && text.Contains(" of "), "reading like '0m of 4h 15m this week' (" + text + ")");
        Check(Ring() is { } ring && All<DayRing>(ring).Any(), "with a ring beside it");

        // Finishing estimated work moves the figure.
        var done = host.Rows("tasks").First(t => t.StrOr("project_id") == work.Id() && !t.Bool("completed") && t.StrOr("title") == "Review homepage copy");
        CompletionLinger.LingerSeconds = 0;
        Wait(TaskActions.Current.ToggleAsync(done));
        Check(Until(() => Ring() is { } rr && RingText(rr).StartsWith("45m", StringComparison.Ordinal), 4000), "completing 45 minutes of work updates the figure (" + (Ring() is { } r2 ? RingText(r2) : "no ring") + ")");

        // Searching hides it; so does a project with nothing estimated.
        ws.Model.SearchText = "launch"; Pump(); ws.Model.Navigate(ShellSection.Of(TaskScope.Project(work.Id()))); ws.Model.SearchText = "launch"; Pump(6);
        Check(Until(() => Ring() is null), "while searching the list it is hidden");
        ws.Model.SearchText = ""; Pump();
        var empty = Rec.NewId();
        Wait(TaskActions.Current.SaveRowAsync("projects", new JsonObject { ["id"] = empty, ["user_id"] = host.UserId, ["name"] = "Empty project", ["color"] = "red", ["order_index"] = 9 }));
        ws.Model.Navigate(ShellSection.Of(TaskScope.Project(empty))); Pump(6);
        Check(Ring() is null, "a project with nothing estimated this week shows none");
        Close(window);
    }
}
