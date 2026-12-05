using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Daily;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Recorded activity: the real write path appends the ledger, and Insights, Momentum and Project pulse read it.</summary>
internal static class ActivitySelfTests
{
    public static void Run()
    {
        try { Group("activity", WritePath); Group("activity", InsightsFromHistory); Group("activity", NoHistory); Group("activity", Pulse); Group("goals", GoalsAndVacation); }
        finally { Shell.OpenTask = null; }
    }

    static int Today(AppHost host) => InsightsSource.Read(host, DailyServices.Goals(host), DateTimeOffset.Now).Today;

    static void WritePath()
    {
        var host = Filled(Fixtures.AddDaily);
        var before = host.Rows(TaskActivity.Table).Count;
        var open = host.Rows("tasks").First(t => Row.MayComplete(t) && !Row.Completed(t) && t.IsNull("recurrence_parent_id"));
        var today = Today(host);
        var done = TaskActions.Current.SendAsync([MutationCapture.ForPatch("tasks", open, new JsonObject { ["completed"] = true, ["completed_at"] = Wire.Instant(DateTimeOffset.UtcNow) })]).GetAwaiter().GetResult();
        Check(done, "Completing a task through the write path succeeds");
        var rows = host.Rows(TaskActivity.Table);
        Check(rows.Count == before + 1, "The write path appends one ledger row for the completion");
        var last = TaskActivity.Parse(rows[^1]);
        Check(last is { } e && e.Kinds.SequenceEqual([ActivityKind.Completed]) && e.TaskId == open.Id().ToLowerInvariant() && e.Actor == host.UserId && e.Operation?.Origin == "local_commit", "The row is a local-commit completion by this account for that task");
        Check(!rows[^1].ToJsonString().Contains(open.StrOr("title")), "The ledger keeps no task titles or notes");
        Check(Today(host) == today + 1, "Today's Insights count goes up by one");
        var current = host.Find("tasks", open.Id())!;
        TaskActions.Current.SendAsync([MutationCapture.ForPatch("tasks", current, new JsonObject { ["completed"] = false, ["completed_at"] = null })]).GetAwaiter().GetResult();
        Check(host.Rows(TaskActivity.Table).Count == before + 2 && Today(host) == today, "Reopening records a reopen and removes the credit again");
        TaskActions.Current.SendAsync([MutationCapture.ForPatch("tasks", host.Find("tasks", open.Id())!, new JsonObject { ["title"] = "Renamed only" })]).GetAwaiter().GetResult();
        Check(host.Rows(TaskActivity.Table).Count == before + 2, "A change that is not completion, place or plan records nothing");
        var reread = Snapshot.FromJson(host.Snapshot.ToJson());
        Check(reread.RowsOf(TaskActivity.Table).Count == host.Rows(TaskActivity.Table).Count, "The ledger survives saving and reloading the workspace");
    }

    static void InsightsFromHistory()
    {
        var host = Filled(Fixtures.AddDaily);
        var view = new InsightsView(7);
        var window = Show(view, 700, 900); Pump(6);
        Check(HasText(view, "Recorded completions") && HasText(view, "Mine") && HasText(view, "Workspace"), "Insights shows the chart with its Mine and Workspace scopes");
        Check(First<TextBlock>(view, t => t.Tag as string == "insightsHistoryCoverage") is not null, "Insights says from when history is recorded");
        var count = First<TextBlock>(view, t => t.Tag as string == "insightsWindowCount")?.Text ?? "";
        var mine = InsightsSource.Read(host, DailyServices.Goals(host), DateTimeOffset.Now);
        Check(count.StartsWith(mine.Sum(7) + " recorded completions"), "The window count matches the recorded completions");
        Close(window);

        ActivityFixtures.AddCollaboratorWork(host, host.Rows("projects").First().Id());
        var all = InsightsSource.Read(host, DailyServices.Goals(host), DateTimeOffset.Now);
        Check(all.Workspace!.Sum(7) > all.Sum(7) && all.Sum(7) == mine.Sum(7), "The Workspace scope adds other people's work and Mine does not");
        var ws = new InsightsView(7, InsightsScope.Workspace);
        var w2 = Show(ws, 700, 900); Pump(6);
        Check(HasText(ws, "including other people's work"), "The Workspace chart says it includes other people");
        Close(w2);
    }

    static void NoHistory()
    {
        var host = Filled(Fixtures.AddDaily);
        ActivityFixtures.Clear(host);
        var view = new InsightsView(7);
        var window = Show(view, 700, 600); Pump(6);
        Check(First<TextBlock>(view, t => t.Tag as string == "insightsNoHistory") is not null && HasText(view, "Complete a task to start recording progress on this device."), "Without a ledger Insights says there is no recorded history yet");
        Check(!InsightsSource.Read(host, DailyServices.Goals(host), DateTimeOffset.Now).HasHistory, "Completed task rows alone are not history");
        Close(window);
        // The first recorded change starts the history.
        var open = host.Rows("tasks").First(t => Row.MayComplete(t) && !Row.Completed(t));
        TaskActions.Current.SendAsync([MutationCapture.ForPatch("tasks", open, new JsonObject { ["completed"] = true, ["completed_at"] = Wire.Instant(DateTimeOffset.UtcNow) })]).GetAwaiter().GetResult();
        var after = InsightsSource.Read(host, DailyServices.Goals(host), DateTimeOffset.Now);
        Check(after.HasHistory && after.Today == 1 && after.RecordedFrom is not null, "The first recorded completion starts the history");
    }

    static void Pulse()
    {
        var host = Filled(Fixtures.AddDaily);
        var project = ActivityPreviews.PreparePulse(host);
        string? opened = null;
        Shell.OpenTask = id => opened = id;
        var view = new PulseView(project);
        var window = Show(view, 700, 1500); Pump(6);
        Check(HasText(view, "Project activity") && First<TextBlock>(view, t => t.Tag as string == "pulseActivityCounts") is not null, "Project pulse shows the recorded counts and the activity timeline");
        Check(All<Expander>(view).Any(x => (x.Tag as string ?? "").StartsWith("pulseActivityGroup-")), "Changes recorded together are grouped");
        Check(HasText(view, "Mira Holt") || All<TextBlock>(view).Any(t => t.Text == "Mira Holt"), "A collaborator's changes name them");
        var link = All<Button>(view).FirstOrDefault(b => (b.Tag as string ?? "").StartsWith("pulseActivityTask-"));
        Check(link is not null, "A timeline row links to the task as it is now");
        if (link is not null) { Click(link); Pump(); }
        Check(opened is not null && host.Find("tasks", opened) is not null, "The link opens that task");
        var only = First<CheckBox>(view, c => c.Tag as string == "pulseOnlyMine");
        if (only is not null) { only.IsChecked = true; Pump(6); }
        Check(!All<TextBlock>(view).Any(t => t.Text == "Mira Holt"), "Only my changes hides the collaborator's changes");
        Close(window);
    }

    static void GoalsAndVacation()
    {
        var host = Filled(Fixtures.AddDaily);
        var view = new InsightsView(7);
        var window = Show(view, 700, 1800); Pump(6);
        Check(First<ToggleSwitch>(view, t => t.Tag as string == "vacationModeEnabled") is { IsChecked: false }, "The goals editor has a vacation switch, off to start");
        Check(All<CheckBox>(view).Count(c => (c.Tag as string ?? "").StartsWith("goalWeekday-")) == 7, "The goals editor lists the seven active days");
        Check(First<ComboBox>(view, c => c.Tag as string == "goalTimeZone")?.ItemCount > 100, "The goals editor offers the time zones");
        First<ToggleSwitch>(view, t => t.Tag as string == "vacationModeEnabled")!.IsChecked = true; Pump(4);
        Click((Button)First<Control>(view, c => c.Tag as string == "saveProductivityGoals")!);
        Check(Until(() => DailyServices.Goals(host).VacationStatusAt(DateTimeOffset.Now) is VacationStatus.On), "Saving with vacation mode on starts the vacation");
        Check(host.Find("view_preferences", "insights")?["productivity_goals"]?["vacation_from"] is not null, "The vacation is stored in the goals document");
        Close(window);

        var again = new InsightsView(7);
        var w2 = Show(again, 700, 1800); Pump(6);
        Check(First<Control>(again, c => c.Tag as string == "vacationBanner") is not null && HasText(again, "On vacation"), "Insights shows the vacation banner while it runs");
        Click((Button)First<Control>(again, c => c.Tag as string == "turnOffVacation")!);
        Check(Until(() => DailyServices.Goals(host).VacationStatusAt(DateTimeOffset.Now) is VacationStatus.Off), "Turn off ends the vacation");
        Close(w2);

        var bad = new InsightsView(7);
        var w3 = Show(bad, 700, 1800); Pump(6);
        var daily = First<ToggleSwitch>(bad, t => t.Tag as string == "dailyGoalEnabled")!;
        daily.IsChecked = true;
        foreach (var box in All<CheckBox>(bad).Where(c => (c.Tag as string ?? "").StartsWith("goalWeekday-"))) box.IsChecked = false;
        Pump(4);
        Click((Button)First<Control>(bad, c => c.Tag as string == "saveProductivityGoals")!);
        Check(HasText(bad, "Choose at least one active day, or turn off the daily goal."), "An invalid draft shows the Mac's message and is not saved");
        Close(w3);
    }
}
