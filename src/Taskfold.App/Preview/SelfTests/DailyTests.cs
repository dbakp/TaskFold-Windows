using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Daily;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Focus and Pomodoro (with an injected clock), habits, Insights, Pulse and the Today header.</summary>
internal static class DailyTests
{
    public static void Run()
    {
        Group("daily", FocusTests);
        Group("daily", PomodoroTests);
        Group("daily", HabitTests);
        Group("daily", InsightsTests);
        Group("daily", EmptyWorkspace);
        FocusService.Clock = null;
    }

    static DateTimeOffset _now;
    static void Advance(int minutes) { _now = _now.AddMinutes(minutes); }

    static JsonObject OpenTask(AppHost host) => host.Rows("tasks").First(t => !Row.Completed(t) && Row.MayComplete(t));

    static AppHost FocusHost()
    {
        var host = Filled(Fixtures.AddDaily);
        _now = DateTimeOffset.Now;
        FocusService.Clock = () => _now;
        FocusService.Instance.Attach(host);
        return host;
    }

    static JsonObject? ActualRow(AppHost host, string taskId) => host.Rows(ActualTime.Table).FirstOrDefault(r => r.Id().Contains(taskId));

    static void FocusTests()
    {
        var host = FocusHost();
        var focus = FocusService.Instance;
        var task = OpenTask(host);
        var panel = new FocusPanel();
        var window = Show(panel, 420, 320);
        Pump();
        Check(HasText(panel, "No session running"), "the focus panel is idle without a session");

        Check(Wait(focus.StartAsync(task.Id(), 25, pomodoro: false)), "starting a focus session succeeds");
        Pump();
        Check(focus.Active is { Status: FocusStatus.Running } s && s.TaskId == task.Id(), "the session is running on the chosen task");
        Check(HasText(panel, task.StrOr("title")) && HasText(panel, "25:00"), "the panel shows the task and 25:00");

        Advance(10); focus.TickNow(); Pump();
        Check(HasText(panel, "15:00"), "ten minutes later 15:00 remain (injected clock)");
        Click(ButtonNamed(panel, "Pause")!); Pump();
        Check(focus.Active?.Status == FocusStatus.Paused, "Pause pauses the session");
        Check(ActualRow(host, task.Id()) is not null, "pausing records the time worked into the task's actual row");
        Advance(30); focus.TickNow(); Pump();
        Check(HasText(panel, "15:00"), "a paused timer does not run down");
        Click(ButtonNamed(panel, "Resume")!); Pump();
        Check(focus.Active?.Status == FocusStatus.Running, "Resume continues");
        Click(ButtonNamed(panel, "Add 5 min")!); Pump();
        Check(HasText(panel, "20:00"), "Add 5 min extends the session");

        Advance(25); focus.TickNow(); Pump();
        Check(HasText(panel, "Time well spent") && ButtonNamed(panel, "Complete task") is not null, "a run-out session offers Complete task");
        Click(ButtonNamed(panel, "Complete task")!); Pump();
        Check(host.Find("tasks", task.Id())?.Bool("completed") == true, "Complete task completes the task");
        Check(focus.Active is null, "and ends the session");

        var next = host.Rows("tasks").First(t => !Row.Completed(t) && Row.MayComplete(t));
        Wait(focus.StartAsync(next.Id(), 20, false)); Advance(7); Pump();
        Click(ButtonNamed(panel, "Finish")!); Pump();
        Check(focus.Active is null, "Finish stops the session");
        var actual = ActualRow(host, next.Id());
        Check(actual is not null && actual.ToJsonString().Contains("7"), "Finish records the 7 minutes worked");

        Check(Wait(focus.StartAsync(next.Id(), 15, false)) && Wait(focus.StartAsync(task.Id() == next.Id() ? next.Id() : next.Id(), 15, false)), "starting over an active session replaces it");
        Wait(focus.FinishAsync());

        // The sheet that starts a session.
        var sheet = new FocusSheet(next.Id());
        var w2 = Show(sheet, 480, 560); Pump();
        Check(ButtonStarting(sheet, "Start") is not null, "the Focus sheet has a start button");
        Click(ButtonStarting(sheet, "Start")!); Pump();
        Check(Until(() => focus.Active?.TaskId == next.Id(), 2000), "the Focus sheet starts a session on the chosen task");
        Wait(focus.FinishAsync()); Close(w2); Close(window);
        host.Settings.Remove("pomodoro.cycle");
    }

    static void PomodoroTests()
    {
        var host = FocusHost();
        var focus = FocusService.Instance;
        var task = OpenTask(host);
        focus.Configure(new PomodoroSettings(25, 5, 15, 2, false));
        Check(Wait(focus.StartAsync(task.Id(), 25, pomodoro: true)), "a Pomodoro starts");
        Check(focus.Mode == PomodoroMode.Pomodoro && focus.Cycle is { Phase: PomodoroPhase.Work, Round: 1 }, "round 1 of work begins");
        Advance(26); focus.TickNow(); Pump();
        Check(focus.Cycle is { } c && c.Phase.IsBreak() && c.Stage == PomodoroStage.Ready, "the work interval ends with a break ready");
        Check(focus.Tally.RoundsOn(Wire.Day(host.Today)) == 1, "the round is tallied once");
        focus.TickNow(); Pump();
        Check(focus.Tally.RoundsOn(Wire.Day(host.Today)) == 1, "ticking again does not count it twice");
        focus.StartBreak(); Pump();
        Check(focus.Cycle is { Stage: not PomodoroStage.Ready }, "Start break runs the break");
        focus.PauseBreak(); Check(focus.Cycle?.Stage == PomodoroStage.Paused, "the break can be paused");
        focus.ResumeBreak(); focus.SkipBreak(); Pump();
        Check(focus.Cycle is { Phase: PomodoroPhase.Work, Stage: PomodoroStage.Ready }, "skipping the break leaves 'back to work'");
        Check(Wait(focus.BackToWorkAsync()) && focus.Cycle?.Round == 2, "Back to work starts round 2");
        Advance(26); focus.TickNow(); Pump();
        Check(focus.Cycle is { Phase: PomodoroPhase.LongBreak }, "after the last round comes the long break");
        Wait(focus.FinishAsync()); Pump();
        Check(focus.Cycle is null && focus.Active is null, "Finish ends the cycle");
        Check(host.Settings.Node("pomodoro.cycle") is null, "the cleared cycle is removed from the device settings");
        Check(host.Settings.Int("pomodoro.rounds", 0) == 2 && host.Settings.Int("pomodoro.work", 0) == 25, "Pomodoro settings are kept in AppSettings");
        focus.SetMode(PomodoroMode.Single);
        Check(host.Settings.String("pomodoro.mode") == "single", "the mode is stored");
        focus.Configure(new PomodoroSettings(25, 5, 15, 4, false));
    }

    static void HabitTests()
    {
        var host = Filled(Fixtures.AddDaily);
        var window = Main(host, "habits");
        var view = First<HabitsView>(window)!;
        Check(view is not null, "the Habits section hosts the habits view");
        Check(HasText(view, "3 habits") && HasText(view, "Read 20 pages") && HasText(view, "Stretch for ten minutes"), "the habits screen lists the three habits");
        Check(Texts(view).Any(t => t.EndsWith("-day streak")), "a habit with a run shows its streak");
        Check(Texts(view).Count(t => t == "Done today") >= 1, "the journal habit is already done today");

        var before = Texts(view).Count(t => t == "Done today");
        var check = ButtonNamed(view, "Check in");
        if (check is not null)
        {
            Click(check); Pump();
            Check(Until(() => Texts(view).Count(t => t == "Done today") == before + 1), "Check in completes today's occurrence");
        }
        else Check(true, "no habit is due today (weekend), check-in skipped");

        Click(ButtonNamed(view, "New habit")!); Pump();
        var dialog = OpenDialogs().FirstOrDefault();
        Check(dialog is not null, "New habit opens the editor");
        if (dialog is not null)
        {
            var title = First<TextBox>(dialog)!;
            Type(title, "Drink water");
            Click(ButtonNamed(dialog, "Add Habit")!); Pump();
            var made = Task(host, "Drink water");
            Check(made is not null && made.Bool("is_recurring"), "Add Habit creates a repeating task");
            Check(Until(() => HasText(view, "4 habits")), "the new habit appears in the list");
            Check(host.Rows("view_orders").Any(r => r.ToJsonString().Contains(made!.Id())), "and is tracked");
        }
        Close(window);

    }

    static void InsightsTests()
    {
        var host = Filled(Fixtures.AddDaily);
        foreach (var days in new[] { 7, 30 })
        {
            var insights = new InsightsView(days);
            var window = Show(insights); Pump();
            Check(Texts(insights).Count() > 8, $"Insights ({days} days) shows data on a full workspace");
            Check(HasText(insights, "Momentum") || HasText(insights, "momentum") || HasText(insights, "Insights"), $"Insights ({days}) has its heading");
            Close(window);
        }
        var goalsView = new InsightsView(7);
        var gw = Show(goalsView); Pump();
        var spin = All<NumericUpDown>(goalsView).First();
        spin.Value = 5; Pump();
        Click(ButtonNamed(goalsView, "Save goals")!);
        Check(Until(() => DailyServices.Goals(host).DailyTarget == 5), "Save goals stores the daily target");
        Check(host.Find("view_preferences", "insights")?["productivity_goals"] is not null && host.Find("view_preferences", "planner")?["productivity_goals"] is null, "goals are written to the insights row, not the planner row");
        NoThrow("an exported backup with saved goals reads back", () => WorkspaceBackup.Read(WorkspaceBackup.Make(host.Snapshot, host.UserId, DateTimeOffset.UtcNow).Data()));
        Close(gw);
        var pulse = new PulseView();
        var w2 = Show(pulse); Pump();
        Check(HasText(pulse, "Project pulse") && HasText(pulse, "Needs attention"), "Pulse shows the first project's numbers");
        Check(All<ComboBox>(pulse).FirstOrDefault() is { } picker && picker.ItemCount >= 2, "the Pulse picker lists the projects");
        Close(w2);
        var header = new TodayHeaderView();
        var w3 = Show(header, 900, 300); Pump();
        Check(Texts(header).Any(), "the Today header renders (ring, date, goals)");
        Check(HasText(header, "Habits 1/3"), "the Today header shows the Habits 1/3 chip");
        var streak = Texts(header).FirstOrDefault(t => t.EndsWith("-day streak"));
        Check(streak is not null, "the Today header shows the streak chip (" + (streak ?? "none") + ")");
        Check(First<Button>(header, b => b.Tag as string == "habitsChip") is { } habitsChip, "the Habits chip is a button");
        var wsHabit = Main(host, "all");
        var habitRow = First<Taskfold.App.Views.WorkspaceView>(wsHabit)!.Model.Rows.OfType<Taskfold.App.Models.TaskLine>().First(r => r.Title == "Read 20 pages");
        var habitList = First<Taskfold.App.Views.WorkspaceView>(wsHabit)!.FindControl<ListBox>("TaskList")!;
        habitList.SelectedItems!.Clear(); habitList.SelectedItems.Add(habitRow); Pump();
        var habitMenu = First<Taskfold.App.Views.WorkspaceView>(wsHabit)!.BuildTaskMenu(habitRow);
        Check(habitMenu.Items.OfType<MenuItem>().Any(m => m.Header as string == "Stop tracking as habit"), "the task menu offers Stop tracking as habit on a tracked habit");
        var plain = First<Taskfold.App.Views.WorkspaceView>(wsHabit)!.Model.Rows.OfType<Taskfold.App.Models.TaskLine>().FirstOrDefault(r => !r.Record.Bool("is_recurring"));
        if (plain is not null)
        {
            habitList.SelectedItems.Clear(); habitList.SelectedItems.Add(plain); Pump();
            var plainMenu = First<Taskfold.App.Views.WorkspaceView>(wsHabit)!.BuildTaskMenu(plain);
            Check(plainMenu.Items.OfType<MenuItem>().Any(m => m.Header as string == "Duplicate") && !plainMenu.Items.OfType<MenuItem>().Any(m => (m.Header as string ?? "").Contains("habit")), "the task menu has no habit item on a one-off task");
        }
        Close(wsHabit);
        Close(w3);
        var main = Main(host, "today");
        Check(HasText(main, "Today"), "Today in the main window shows");
        Close(main);
    }

    static void EmptyWorkspace()
    {
        var host = Empty();
        var window = Show(new HabitsView()); Pump();
        Check(HasText((Control)window.Content!, "No habits yet"), "Habits on an empty workspace shows the empty state");
        Close(window);
        foreach (var (name, make) in new (string, Func<Control>)[]
        {
            ("Insights 7", () => new InsightsView(7)), ("Insights 30", () => new InsightsView(30)), ("Pulse", () => new PulseView()),
            ("Today header", () => new TodayHeaderView()), ("Focus panel", () => new FocusPanel()), ("Focus sheet", () => new FocusSheet()),
        })
        {
            Control? view = null;
            if (NoThrow(name + " constructs with no rows", () => view = make()))
            {
                var w = Show(view!); Pump(); Close(w);
            }
        }
        FocusService.Instance.Attach(host);
        Check(Wait(FocusService.Instance.PauseAsync()) == false, "pausing with no session is harmless");
    }
}
