using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

/// <summary>
/// Port of WeeklyReviewTests.swift for the pure parts. Skipped (they need the DayPlan capacity/ring code or Planning
/// Someday review, which are not in this module): testLoad* (3), testStaleSomedayIdsMatchTheExistingReview and all
/// "This week in rings" tests (13).
/// </summary>
public class WeeklyReviewTests
{
    const string Account = "owner";
    const string ZoneId = "Europe/Copenhagen";
    static readonly TimeZoneInfo Zone = Civil.Zone(ZoneId)!;
    const string Today = "2026-11-11"; // Wednesday

    static DateTimeOffset At(string day, string hhmm = "08:00")
    {
        var p = hhmm.Split(':').Select(int.Parse).ToArray();
        return Civil.WallTime(Civil.Parse(day)!.Value, p[0], p[1], Zone)!.Value;
    }

    static JsonObject Task(string id, string? date = "2026-11-09", int? minutes = null, int priority = 4, string? project = null, Dictionary<string, JsonNode?>? extra = null)
    {
        var row = new JsonObject
        {
            ["id"] = id, ["user_id"] = Account, ["project_id"] = project, ["created_at"] = "2026-11-01T09:00:00Z", ["completed"] = false,
            ["title"] = "Task " + id, ["priority"] = priority, ["due_date"] = date,
        };
        if (minutes is not null) row["duration_minutes"] = minutes;
        if (extra is not null) foreach (var (k, v) in extra) row[k] = v;
        return row;
    }

    static JsonObject Project(string id, string name = "P", Dictionary<string, JsonNode?>? extra = null)
    {
        var row = new JsonObject { ["id"] = id, ["user_id"] = Account, ["name"] = name, ["team_id"] = null, ["is_archived"] = false };
        if (extra is not null) foreach (var (k, v) in extra) row[k] = v;
        return row;
    }

    static List<string> Slipped(IReadOnlyList<JsonObject> tasks, ISet<string>? held = null, Func<JsonObject, bool>? editable = null)
        => WeeklyReview.Slipped(tasks, Today, held, Zone, editable).Select(t => t.Id()).ToList();

    // MARK: Slipped

    [Fact]
    public void SlippedIsOpenWorkPlannedInTheSevenDaysBeforeToday()
    {
        var rows = new[]
        {
            Task("edge-first", "2026-11-04"), Task("yesterday", "2026-11-10"), Task("too-old", "2026-11-03"), Task("today", "2026-11-11"),
            Task("future", "2026-11-12"), Task("undated", null), Task("done", "2026-11-09", extra: new() { ["completed"] = true }),
        };
        Assert.Equal(new HashSet<string> { "edge-first", "yesterday" }, Slipped(rows).ToHashSet());
    }

    [Fact]
    public void SlippedCountsTimedTasksAndSkipsHeldReadOnlyAndChecklistChildren()
    {
        var timed = Task("timed", "2026-11-08", extra: new() { ["due_time"] = "10:00", ["time_zone"] = ZoneId });
        var child = Task(SmartReschedule.LegacySubtaskReference(["root", "child"]), "2026-11-09");
        var rows = new[] { timed, Task("evening", "2026-11-09"), Task("shared", "2026-11-09"), child };
        Assert.Equal(["timed"], Slipped(rows, new HashSet<string> { "evening" }, t => t.Id() != "shared"));
    }

    [Fact]
    public void SlippedOrdersByPriorityThenDeadlineThenOldestDay()
    {
        var rows = new[]
        {
            Task("low-old", "2026-11-05", priority: 4), Task("high", "2026-11-10", priority: 1),
            Task("low-deadline", "2026-11-09", priority: 4, extra: new() { ["deadline_date"] = "2026-11-12" }), Task("low-new", "2026-11-10", priority: 4),
        };
        Assert.Equal(["high", "low-deadline", "low-old", "low-new"], Slipped(rows));
    }

    [Fact]
    public void SmartRescheduleRestrictedToSlippedLeavesOlderOverdueAlone()
    {
        var rows = new[] { Task("a", "2026-11-09", 60), Task("b", "2026-11-02", 60) };
        var plan = SmartReschedule.MakePlan(rows, [], new RescheduleWorkingHours(), SmartReschedule.DefaultWorkingDays, At(Today), Zone, only: Slipped(rows).ToHashSet());
        Assert.Equal(["a"], plan.Placements.Select(p => p.TaskId));
        Assert.Empty(plan.UnplacedTasks);
        var all = SmartReschedule.MakePlan(rows, [], new RescheduleWorkingHours(), SmartReschedule.DefaultWorkingDays, At(Today), Zone);
        Assert.Equal(new HashSet<string> { "a", "b" }, all.Placements.Select(p => p.TaskId).ToHashSet());
    }

    // MARK: Projects

    [Fact]
    public void ProjectsWithoutNextActionNeedAnOpenUndatedTask()
    {
        var projects = new[] { Project("empty", "Empty"), Project("dated", "Dated"), Project("ready", "Ready"), Project("done", "Done") };
        var tasks = new[] { Task("t1", "2026-11-12", project: "dated"), Task("t2", null, project: "ready"), Task("t3", null, project: "done", extra: new() { ["completed"] = true }) };
        var result = WeeklyReview.ProjectsWithoutNextAction(projects, tasks, null, Account, Zone).Select(p => p.Id());
        Assert.Equal(["dated", "done", "empty"], result);
    }

    [Fact]
    public void ProjectsSkipArchivedSharedForeignAndSomedayOnlyProjects()
    {
        var projects = new[]
        {
            Project("archived", extra: new() { ["is_archived"] = true }), Project("child", extra: new() { ["parent_id"] = "archived" }),
            Project("team", extra: new() { ["team_id"] = "t" }), Project("other", extra: new() { ["user_id"] = "someone" }), Project("shelf", "Shelf"),
        };
        var tasks = new[] { Task("idea", null, project: "shelf") };
        Assert.Equal(["shelf"], WeeklyReview.ProjectsWithoutNextAction(projects, tasks, new HashSet<string> { "idea" }, Account, Zone).Select(p => p.Id()));
        Assert.Empty(WeeklyReview.ProjectsWithoutNextAction(projects, tasks, null, Account, Zone));
    }

    // MARK: Last reviewed

    [Fact]
    public void MarkReviewedWritesOneRowAndReadsBack()
    {
        var now = At(Today, "17:30");
        var first = WeeklyReview.MarkReviewed(now, [], Account);
        Assert.Equal("view_orders", first.Table); Assert.Equal("POST", first.Method); Assert.Equal("weekly:review", first.RecordId);
        var rows = new[] { first.Fields.Clone() };
        Assert.Equal(now, WeeklyReview.LastReviewed(rows, Account));
        var later = WeeklyReview.MarkReviewed(now.AddSeconds(86_400), rows, Account);
        Assert.Equal("PATCH", later.Method);
    }

    [Fact]
    public void LastReviewedIgnoresForeignMalformedAndMissingRows()
    {
        var row = WeeklyReview.MarkReviewed(At(Today), [], Account).Fields.Clone();
        Assert.Null(WeeklyReview.LastReviewed([row], "someone"));
        Assert.Null(WeeklyReview.LastReviewed([], Account));
        Assert.Null(WeeklyReview.LastReviewed([new JsonObject { ["id"] = "weekly:review", ["user_id"] = Account, ["ids"] = new JsonArray("yesterday") }], Account));
        Assert.Throws<BreakdownFailureException>(() => WeeklyReview.MarkReviewed(At(Today), [row], "someone"));
        Assert.Throws<BreakdownFailureException>(() => WeeklyReview.MarkReviewed(At(Today), [], ""));
    }

    [Fact]
    public void DueAfterSevenDaysAndStatusWording()
    {
        var last = At("2026-11-04", "17:00");
        Assert.False(WeeklyReview.IsDue(last, At("2026-11-10"), Zone));
        Assert.True(WeeklyReview.IsDue(last, At("2026-11-11"), Zone));
        Assert.True(WeeklyReview.IsDue(null, At(Today), Zone));
        Assert.Equal("Last review: never", WeeklyReview.StatusText(null, At(Today), Zone));
        Assert.Equal("Reviewed today", WeeklyReview.StatusText(At(Today, "07:00"), At(Today, "20:00"), Zone));
        Assert.Equal("Reviewed yesterday", WeeklyReview.StatusText(At("2026-11-10"), At(Today), Zone));
        Assert.Equal("Reviewed 7 days ago", WeeklyReview.StatusText(last, At(Today), Zone));
    }

    [Fact]
    public void NextReminderIsTheNextFridayAtFour()
    {
        Assert.Equal(At("2026-11-13", "16:00"), WeeklyReview.NextReminder(At(Today), 6, 960, Zone));
        Assert.Equal(At("2026-11-20", "16:00"), WeeklyReview.NextReminder(At("2026-11-13", "16:00"), 6, 960, Zone));
        Assert.Null(WeeklyReview.NextReminder(At(Today), 9, 960, Zone));
    }

    // MARK: Steps and the done screen

    [Fact]
    public void StepsKeepOnlyWhatHasSomethingToDoAndNextWeekAlways()
    {
        Assert.Equal([WeeklyReviewStep.NextWeek], WeeklyReview.Steps(0, 0, false, 0, 0));
        Assert.Equal(Enum.GetValues<WeeklyReviewStep>(), WeeklyReview.Steps(3, 2, true, 1, 4));
        Assert.Equal([WeeklyReviewStep.Slipped, WeeklyReviewStep.Someday, WeeklyReviewStep.NextWeek], WeeklyReview.Steps(0, 2, false, 0, 1));
    }

    [Fact]
    public void StepIdentifiersAreStableAndOneBased()
    {
        Assert.Equal(Enumerable.Range(1, 6).Select(i => $"weeklyReviewStep-{i}"), Enum.GetValues<WeeklyReviewStep>().Select(s => s.Identifier()));
        Assert.Equal(["Inbox", "Slipped last week", "Estimates", "Next actions", "Someday", "Next week"], Enum.GetValues<WeeklyReviewStep>().Select(s => s.Title()));
    }

    [Fact]
    public void DoneSummaryNamesOnlyWhatChangedWithoutScoring()
    {
        Assert.Equal("Nothing needed changing this week.", new WeeklyReviewProgress().Summary);
        Assert.Equal("You’re up to date", new WeeklyReviewProgress().Headline);
        var progress = new WeeklyReviewProgress { InboxCleared = 1, Rescheduled = 4, Deleted = 1, Skipped = 2 };
        Assert.Equal(["1 inbox task sorted", "4 slipped tasks rescheduled", "1 task deleted"], progress.Lines);
        Assert.Equal("1 inbox task sorted. 4 slipped tasks rescheduled. 1 task deleted.", progress.Summary);
        Assert.Equal("Review finished", progress.Headline);
    }
}
