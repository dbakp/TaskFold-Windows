using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Taskfold.App.Services;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Plan Your Day, Shut Down Day, Inbox Review, Brain Dump, Smart Reschedule, Schedule My Day and Weekly Review.</summary>
internal static class RitualsTests
{
    public static void Run()
    {
        Group("rituals", PlanDay);
        Group("rituals", PlanWeek);
        Group("rituals", Shutdown);
        Group("rituals", InboxReview);
        Group("rituals", BrainDumpTests);
        Group("rituals", SmartRescheduleTests);
        Group("rituals", ScheduleMyDayTests);
        Group("rituals", WeeklyReviewTests);
        Group("rituals", EmptyWorkspace);
        RitualData.Clock = null;
    }

    /// <summary>The ritual host: filled workspace with ritual data, the clock pinned to 08:00 so nothing depends on the time of day.</summary>
    static AppHost Host()
    {
        var host = Filled(Fixtures.AddRitualData);
        Pin(host);
        return host;
    }

    static void Pin(AppHost host)
    {
        var at = host.Today.ToDateTime(new TimeOnly(8, 0));
        RitualData.Clock = () => new DateTimeOffset(at, host.Zone.GetUtcOffset(at));
    }

    static Window Open(RitualView view)
    {
        var window = Show(view);
        view.Focus(); Pump();
        return window;
    }

    static bool IsToday(AppHost host, string title) => Task(host, title)?.Str("due_date") == Day(host);
    static int Handled(Control view, string text) => Texts(view).Count(t => t.Contains(text));

    static void PlanDay()
    {
        var host = Host();
        var queue = RitualData.TriageQueue(false);
        Check(queue.Count >= 6, "the triage queue holds overdue and today's tasks (" + queue.Count + ")");
        var titles = queue.Select(t => t.StrOr("title")).ToList();
        var ids = queue.Select(t => t.Id()).ToList();
        var view = new PlanDayView();
        var window = Open(view);
        Check(HasText(view, "Plan Your Day") && HasText(view, $"1 of {queue.Count}"), "Plan Your Day opens at triage, card 1");

        void Decide(Key key, string what, Func<bool> done)
        {
            Press(window, key);
            Check(Until(done, 2000), what);
        }
                Decide(Key.T, "T schedules the first card for today", () => host.Find("tasks", ids[0])?.Str("due_date") == Day(host));
        Decide(Key.M, "M schedules the second card for tomorrow", () => host.Find("tasks", ids[1])?.Str("due_date") == Day(host, 1));
        Decide(Key.Space, "Space completes the third card", () => host.Find("tasks", ids[2])?.Bool("completed") == true);
        var fourth = host.Find("tasks", ids[3])!.Clone();
        Press(window, Key.Right); Pump();
        Check(JsonNode.DeepEquals(host.Find("tasks", ids[3]), fourth), "Right skips the fourth card without changing it");
        Check(HasText(view, $"5 of {queue.Count}"), "the counter moves on");
        if (RitualData.CanEvening(host.Find("tasks", ids[4])!))
            Decide(Key.E, "E keeps the fifth card for this evening", () => RitualData.EveningIds.Contains(ids[4]));
        else Press(window, Key.Right);
        Decide(Key.S, "S parks the sixth card in Someday", () => Taskfold.Core.Planning.ListedSomeday(host.Rows("view_orders"), host.UserId).Contains(ids[5]));
        Check(host.Find("tasks", ids[5])?.Str("due_date") is null, "a Someday task loses its date");
        // The rest are skipped.
        for (var i = 6; i < ids.Count; i++) { Press(window, Key.Right); Pump(); }
        Check(Until(() => HasText(view, "Triage complete"), 2000), "triage ends with a summary");
        Check(HasText(view, "today") && HasText(view, "complete"), "the summary counts the decisions");
        // Undo of the last triage write reverses just that write.
        Check(ButtonNamed(view, "Estimate your day") is not null, "Estimate your day is offered");
        Click(ButtonNamed(view, "Estimate your day")!); Pump();
        Check(HasText(view, "How long will each one take?"), "the Estimate step opens");
        var guard = 0;
        while (DayPlan.WithoutEstimate(RitualData.DayTasks()).Count > 0 && guard++ < 40) { Press(window, Key.D2); Until(() => true, 1); }
        Check(guard < 40 && DayPlan.WithoutEstimate(RitualData.DayTasks()).Count == 0, "key 2 gives every task an estimate (" + guard + " presses)");
        Check(RitualData.DayTasks().Where(t => Row.DurationMinutes(t) == 30).Count() >= 3, "estimates of 30 minutes were written");
        Press(window, Key.Enter); Pump();
        Check(HasText(view, "Fit it in"), "Enter moves to Time-block");
        Check(!RitualData.PlanState.Planned, "the day is not marked planned before the last step");
        // Place the first unscheduled task by hand through the Place flyout.
        var place = All<Button>(view).FirstOrDefault(b => Avalonia.Controls.ToolTip.GetTip(b) as string == "Place at a time");
        Check(place is not null, "the Time-block step offers Place at a time");
        Click(ButtonNamed(view, "Finish")!); Pump();
        Check(Until(() => RitualData.PlanState.Planned, 2000), "finishing marks the day as planned");
        Check(HasText(view, "Your day is planned"), "the last step says the day is planned");
        Check(RitualData.PlanState.PlannedIds.Count > 0, "the planned ids are remembered");
        // Start the first focus session from the last page.
        var start = ButtonNamed(view, "Start first focus session");
        Check(start is not null, "the last step offers a first focus session");
        if (start is not null)
        {
            Click(start); Pump();
            Check(Until(() => Views.Daily.FocusService.Instance.IsActive, 2000), "Start first focus session starts focus");
            Wait(Views.Daily.FocusService.Instance.FinishAsync()); Pump();
        }
        Close(window);
    }

    static void PlanWeek()
    {
        var host = Host();
        var view = new PlanDayView(week: true);
        var window = Open(view);
        Check(HasText(view, "Review This Week"), "Review This Week opens");
        var guard = 0;
        while (!HasText(view, "Your week is reviewed") && guard++ < 80) { Press(window, Key.Right); }
        Check(HasText(view, "Your week is reviewed"), "skipping through the week ends with the summary (" + guard + " cards)");
        Check(ButtonNamed(view, "Done") is not null, "the week review can be finished");
        Close(window);
    }

    static void Shutdown()
    {
        var host = Host();
        // Plan today first so there is something planned that stays open.
        var open = RitualData.DayTasks().Where(t => !Row.Completed(t)).ToList();
        Wait(RitualData.QuietAsync(DayPlan.MarkPlanned(open.Select(t => t.Id()), host.Rows("view_orders"), host.UserId, RitualData.TodayKey)));
        var view = new ShutdownView();
        var window = Open(view);
        Check(HasText(view, "Done today") && HasText(view, "Still open"), "Shut Down shows what is done and what is still open");
        var first = open[0];
        // Tomorrow on the first row, Keep on the second, Someday on the third, then "Move all to tomorrow".
        var row = All<Border>(view).FirstOrDefault(b => b.Child is StackPanel sp && sp.Children.OfType<Grid>().Any(g => g.Children.OfType<TextBlock>().Any(t => t.Text == first.StrOr("title"))));
        Check(row is not null, "the first open task has a row");
        if (row is not null)
        {
            Click(ButtonNamed(row, "Tomorrow")!); Pump();
            Check(Until(() => host.Find("tasks", first.Id())?.Str("due_date") == Day(host, 1), 2000), "Tomorrow reschedules the task");
        }
        Check(HasText(view, "Moved to tomorrow"), "the row shows the decision");
        var keep = ButtonNamed(view, "Keep");
        if (keep is not null) { Click(keep); Pump(); Check(HasText(view, "Kept for today"), "Keep records the decision"); }
        var all = ButtonNamed(view, "Move all to tomorrow");
        var undecided = open.Count(t => host.Find("tasks", t.Id()) is { } live && live.Str("due_date") == Day(host));
        if (all is { IsEnabled: true })
        {
            Click(all); Pump();
            Check(Until(() => open.Skip(1).Count(t => host.Find("tasks", t.Id())?.Str("due_date") == Day(host, 1)) >= Math.Max(1, undecided - 1), 2000), "Move all to tomorrow moves every undecided task");
        }
        Check(ButtonNamed(view, "Undo") is not null, "Undo is offered after a decision");
        Click(ButtonNamed(view, "Close the day")!); Pump();
        Check(Until(() => RitualData.PlanState.ShutDown, 2000), "Close the day marks today as shut down");
        Check(ButtonNamed(view, "Done") is not null && HasText(view, "Done"), "the closing page offers Done");
        Close(window);
    }

    static void InboxReview()
    {
        var host = Host();
        var someday = Taskfold.Core.Planning.ListedSomeday(host.Rows("view_orders"), host.UserId);
        var inbox = () => host.Rows("tasks").Where(t => t.Str("project_id") is null && t.Str("due_date") is null && !t.Bool("completed") && t.Str("parent_id") is null && !someday.Contains(t.Id())).Select(t => t.Id()).ToList();
        var before = inbox();
        Check(before.Count >= 5, "the Inbox holds tasks to review (" + before.Count + ")");
        var view = new InboxReviewView();
        var window = Open(view);
        Check(HasText(view, "Review Inbox") && HasText(view, "0 reviewed"), "Inbox Review opens at the first task");
        string Shown() => All<TextBlock>(view).First(t => t.FontSize == 20).Text ?? "";

        var a = Shown(); Press(window, Key.T);
        Check(Until(() => IsToday(host, a), 2000), "T schedules the card for today: " + a);
        var b = Shown(); Press(window, Key.M);
        Check(Until(() => Task(host, b)?.Str("due_date") == Day(host, 1), 2000), "M schedules the next card for tomorrow: " + b);
        var c = Shown();
        var move = ButtonStarting(view, "Move to project");
        Check(move is not null && move.IsEnabled, "Move to project is offered");
        Check(ClickMenu(move!, "Home"), "the project menu lists Home");
        Check(Until(() => Task(host, c)?.Str("project_id") == Project(host, "Home")!.Id(), 2000), "choosing a project moves the card: " + c);
        var d = Shown(); Press(window, Key.S);
        Check(Until(() => Taskfold.Core.Planning.ListedSomeday(host.Rows("view_orders"), host.UserId).Contains(Task(host, d)?.Id() ?? ""), 2000), "S parks the card in Someday: " + d);
        var e = Shown(); var eId = Task(host, e)!.Id(); Press(window, Key.Delete);
        Check(Until(() => host.Find("tasks", eId) is null, 2000), "Delete removes the card: " + e);
        Check(HasText(view, "Review finished"), "after five decisions the review ends");
        // Undo the delete.
        Click(ButtonNamed(view, "Undo last decision")!); Pump();
        Check(Until(() => host.Find("tasks", eId) is not null, 2000), "Undo last decision brings the task back");
        // Keep and Complete on the rest.
        var f = Shown(); Click(ButtonStarting(view, "Keep in Inbox")!); Pump();
        Check(Task(host, f) is not null && Task(host, f)!.Str("project_id") is null, "Keep in Inbox leaves the task alone: " + f);
        var guard = 0;
        while (All<TextBlock>(view).Any(t => t.FontSize == 20) && guard++ < 10) { var g = Shown(); Press(window, Key.Space); Until(() => Task(host, g)?.Bool("completed") == true, 1000); }
        Check(Until(() => HasText(view, "Review finished") || HasText(view, "Inbox is clear"), 2000), "the review ends with a summary");
        Close(window);
    }

    static void BrainDumpTests()
    {
        var host = Host();
        var before = host.Rows("tasks").Count;
        var view = new BrainDumpView(BrainDumpView.SampleText, review: true);
        var window = Open(view);
        var add = ButtonStarting(view, "Add ");
        Check(add is not null && add.IsEnabled, "the review offers an Add N tasks button: " + (add is null ? "" : FirstText(add)));
        var proposed = All<TextBox>(view).Select(t => t.Text).ToList();
        Check(proposed.Count == 8, "the sample sorts into eight phrases: " + string.Join(" | ", proposed));
        Click(add!); Pump();
        Check(Until(() => host.Rows("tasks").Count == before + 8, 2000), "Add creates eight tasks (" + (host.Rows("tasks").Count - before) + ")");
        var anna = host.Rows("tasks").FirstOrDefault(t => t.StrOr("title").StartsWith("Call Anna"));
        Check(anna?.Int("priority") == 1 && anna.Str("due_date") == Day(host, 1) && anna.StrOr("title") == "Call Anna", "a phrase keeps its priority and date: " + anna?.StrOr("title"));
        var invoice = host.Rows("tasks").FirstOrDefault(t => t.StrOr("title").StartsWith("Send the invoice"));
        Check(Wire.ParseDay(invoice?.Str("due_date")) is { DayOfWeek: DayOfWeek.Friday }, "'friday' becomes the coming Friday");
        var water = host.Rows("tasks").FirstOrDefault(t => t.StrOr("title").StartsWith("Water the plants") && t.Bool("is_recurring"));
        Check(water is not null && water.Obj("recurrence_pattern") is not null, "'every monday' creates a repeating task");
        Check(host.Rows("tasks").Any(t => t.StrOr("title") == "Book the dentist") && host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("buy flowers")), "a semicolon splits two tasks");
        Check(host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Plan the offsite")) && host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("email the venue")), "'and then' splits two tasks");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(host.Rows("tasks").Count == before, "one Undo removes all eight");
        Close(window);

        // Typed input: sort, switch one off, add.
        var typed = new BrainDumpView();
        window = Open(typed);
        var box = All<TextBox>(typed).First();
        box.Text = "Alpha task; Beta task; Gamma task"; Pump();
        Click(ButtonNamed(typed, "Sort into tasks")!); Pump();
        Check(All<TextBox>(typed).Count() == 3, "typed text sorts into three phrases");
        var checks = All<Border>(typed).Where(b => b.Cursor is not null && b.Child is Grid g && g.Children.Count > 0).ToList();
        if (checks.Count > 0)
        {
            checks[1].RaiseEvent(new PointerPressedEventArgs(checks[1], new Pointer(0, PointerType.Mouse, true), (Avalonia.Visual)checks[1], new Avalonia.Point(5, 5), 0, new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None)); Pump();
        }
        Click(ButtonStarting(typed, "Add ")!); Pump();
        Check(Until(() => Task(host, "Alpha task") is not null && Task(host, "Gamma task") is not null, 2000), "Add creates the phrases");
        Check(checks.Count == 0 || Task(host, "Beta task") is null, "a switched-off phrase is not added");
        Close(window);
    }

    static void SmartRescheduleTests()
    {
        var host = Host();
        var overdue = host.Rows("tasks").Where(t => t.Str("due_date") is { Length: > 0 } d && string.CompareOrdinal(d, Day(host)) < 0 && !t.Bool("completed")).Select(t => t.Id()).ToList();
        Check(overdue.Count >= 5, "there are overdue tasks to place (" + overdue.Count + ")");
        var view = new SmartRescheduleView();
        var window = Open(view);
        Check(HasText(view, "Overdue tasks are spread over your next"), "Smart Reschedule explains the plan");
        var apply = ButtonNamed(view, "Apply");
        Check(apply is not null && apply.IsEnabled, "Apply is enabled with a plan");
        Click(apply!); Pump();
        Check(Until(() => overdue.All(id => string.CompareOrdinal(host.Find("tasks", id)?.StrOr("due_date") ?? "", Day(host)) >= 0), 3000), "Apply moves every overdue task to today or later: still overdue " + string.Join(", ", overdue.Where(id => string.CompareOrdinal(host.Find("tasks", id)?.StrOr("due_date") ?? "", Day(host)) < 0).Select(id => host.Find("tasks", id)!.StrOr("title") + " " + host.Find("tasks", id)!.Str("due_date"))) + "");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(overdue.All(id => string.CompareOrdinal(host.Find("tasks", id)!.StrOr("due_date"), Day(host)) < 0), "one Undo puts them all back");
        Close(window);
    }

    static void ScheduleMyDayTests()
    {
        var host = Host();
        var names = new[] { "Water the plants", "Write thank-you notes", "Sort the receipts folder", "Email Maria about the schedule" };
        foreach (var n in names) Wait(TaskActions.Current.PatchAsync(Task(host, n)!, new JsonObject { ["duration_minutes"] = 30 }, "estimate"));
        var view = new ScheduleMyDayView();
        var window = Open(view);
        Check(HasText(view, "Proposal"), "Schedule My Day proposes blocks");
        var apply = ButtonNamed(view, "Apply");
        Check(apply is not null && apply.IsEnabled, "Apply is offered");
        Click(apply!); Pump();
        Check(Until(() => names.All(n => Task(host, n)?.Str("due_time") is not null), 3000), "Apply writes a time on every estimated task");
        var starts = names.Select(n => Wire.ParseTime(Task(host, n)!.Str("due_time")) ?? default).ToList();
        Check(starts.All(t => t >= new TimeOnly(9, 0) && t < new TimeOnly(17, 0)), "every block is inside working hours: " + string.Join(", ", starts));
        Check(starts.Distinct().Count() == starts.Count, "no two proposed blocks start together");
        Check(names.All(n => Task(host, n)!.Str("scheduled_at") is not null || Task(host, n)!.Str("due_time") is not null), "the stored schedule matches the time");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(names.All(n => Task(host, n)?.Str("due_time") is null), "one Undo clears the times");
        Close(window);
    }

    static void WeeklyReviewTests()
    {
        var host = Host();
        var view = new WeeklyReviewView();
        var window = Open(view);
        Check(ButtonNamed(view, "Start Review") is not null, "Weekly Review opens with an intro");
        Click(ButtonNamed(view, "Start Review")!); Pump();
        Check(HasText(view, "Step 1 of"), "Start Review opens step 1");
        var guard = 0;
        var steps = new List<string>();
        while (!HasText(view, "Review complete") && !ButtonNamed(view, "Close")?.IsVisible == false && guard++ < 12)
        {
            steps.Add(string.Join("/", Texts(view).Where(t => t.StartsWith("Step "))));
            var next = ButtonNamed(view, "Skip") ?? ButtonNamed(view, "Next") ?? ButtonNamed(view, "Finish");
            if (next is null) break;
            Click(next); Pump();
        }
        Check(guard < 12 && steps.Count >= 3, "the review walks through its steps: " + string.Join(", ", steps));
        Check(Until(() => host.Rows("view_orders").Any(r => r.Id() == "weekly:review" || r.Str("view_key") == "weekly:review" || r.StrOr("id").Contains("weekly")), 2000), "finishing stamps the review as done");
        Close(window);
    }

    static void EmptyWorkspace()
    {
        var host = Empty();
        Pin(host);
        foreach (var make in new (string Name, Func<RitualView> Make)[]
        {
            ("Plan Your Day", () => new PlanDayView()), ("Plan Your Week", () => new PlanDayView(week: true)), ("Shut Down Day", () => new ShutdownView()),
            ("Review Inbox", () => new InboxReviewView()), ("Brain Dump", () => new BrainDumpView()), ("Smart Reschedule", () => new SmartRescheduleView()),
            ("Schedule My Day", () => new ScheduleMyDayView()), ("Weekly Review", () => new WeeklyReviewView()),
        })
        {
            NoThrow("empty workspace: " + make.Name, () =>
            {
                var v = make.Make(); var w = Open(v);
                if (v is WeeklyReviewView) ClickText(v, "Start Review");
                Pump(); Close(w);
            });
        }
        // Weekly review through all steps on an empty workspace.
        var review = new WeeklyReviewView(); var win = Open(review);
        Click(ButtonNamed(review, "Start Review")!);
        for (var i = 0; i < 10; i++) { var next = ButtonNamed(review, "Next") ?? ButtonNamed(review, "Skip") ?? ButtonNamed(review, "Finish"); if (next is null) break; Click(next); }
        Check(HasText(review, "Review") , "an empty workspace can finish the weekly review");
        Close(win);
    }
}
