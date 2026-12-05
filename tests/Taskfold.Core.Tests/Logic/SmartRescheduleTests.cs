using System.Text.Json.Nodes;
using Taskfold.Core;
using SR = Taskfold.Core.SmartReschedule;

namespace Taskfold.Core.Tests.Logic;

/// <summary>Port of SmartRescheduleTests.swift: the deterministic plan, its limits and the one-line note rules.</summary>
public class SmartRescheduleTests
{
    const string Account = "owner";
    static TimeZoneInfo Cal(string zone = "Europe/Copenhagen") => Civil.Zone(zone)!;
    static DateTimeOffset At(string day, string hhmm, TimeZoneInfo c)
    {
        var parts = hhmm.Split(':').Select(int.Parse).ToArray();
        return Civil.WallTime(Civil.Parse(day)!.Value, parts[0], parts[1], c)!.Value;
    }

    static JsonObject Task(string id, int? minutes = null, int priority = 4, string date = "2026-11-09", string? time = null, string? deadline = null, Dictionary<string, JsonNode?>? extra = null)
    {
        var row = new JsonObject
        {
            ["id"] = id, ["user_id"] = Account, ["created_at"] = "2026-11-01T09:00:00Z", ["completed"] = false, ["title"] = "Task " + id,
            ["due_date"] = date, ["priority"] = priority,
        };
        if (minutes is not null) row["duration_minutes"] = minutes;
        if (time is not null) row["due_time"] = time;
        if (deadline is not null) row["deadline_date"] = deadline;
        if (extra is not null) foreach (var (k, v) in extra) row[k] = v;
        return row;
    }

    static JsonObject Pattern(string type, params (string, JsonNode?)[] more)
    {
        var o = new JsonObject { ["type"] = type, ["interval"] = 1 };
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }
    static Dictionary<string, JsonNode?> Recurring(JsonObject pattern) => new() { ["is_recurring"] = true, ["recurrence_pattern"] = pattern };
    static JsonObject Weekly(string id, string date) => Task(id, 30, date: date, extra: Recurring(Pattern("weekly")));

    static readonly RescheduleWorkingHours EveryDay9To17 = new(540, 1020, new HashSet<int> { 1, 2, 3, 4, 5, 6, 7 });

    // Wednesday 11 Nov 2026, 08:00 in Copenhagen: the working days are Wed 11, Thu 12, Fri 13, Mon 16 and Tue 17.
    static SR.Plan Plan(IReadOnlyList<JsonObject> tasks, IReadOnlyList<RescheduleEvent>? events = null, RescheduleWorkingHours? hours = null, int days = 5,
        string now = "08:00", string on = "2026-11-11", string zone = "Europe/Copenhagen", ISet<string>? held = null, Func<JsonObject, bool>? editable = null, bool defaultHours = true)
    {
        var c = Cal(zone);
        return SR.MakePlan(tasks, events ?? [], defaultHours && hours is null ? new RescheduleWorkingHours() : hours, days, At(on, now, c), c, held, null, editable);
    }

    static JsonObject[] Many(int from, int to, Func<int, JsonObject> f) => Enumerable.Range(from, to - from + 1).Select(f).ToArray();

    // MARK: Spreading and capacity

    [Fact]
    public void SpreadsOverdueWorkAcrossWorkingDaysWithinCapacity()
    {
        var p = Plan(Many(1, 5, i => Task($"t{i}", 240, date: $"2026-11-0{i + 3}")));
        Assert.Equal(["2026-11-11", "2026-11-12", "2026-11-13", "2026-11-16", "2026-11-17"], p.Days.Select(d => d.DayKey));
        Assert.Equal([480, 480, 480, 480, 480], p.Days.Select(d => d.FreeMinutes));
        Assert.Equal(5, p.Placements.Count); Assert.Empty(p.UnplacedTasks);
        foreach (var day in p.Days) Assert.True(p.Load(day.DayKey) <= day.FreeMinutes);
        Assert.Equal(480, p.Load("2026-11-11")); Assert.Equal(480, p.Load("2026-11-12")); Assert.Equal(240, p.Load("2026-11-13"));
    }

    [Fact]
    public void MissingEstimateCountsThirtyMinutes()
    {
        var p = Plan([Task("a"), Task("b", 45)]);
        Assert.Equal(30, p.Placements.First(x => x.TaskId == "a").Minutes); Assert.True(p.Placements.First(x => x.TaskId == "a").Guessed);
        Assert.False(p.Placements.First(x => x.TaskId == "b").Guessed);
        Assert.Equal(75, p.Load("2026-11-11"));
    }

    [Fact]
    public void EventsAndAlreadyPlannedWorkReduceFreeTime()
    {
        var c = Cal();
        var events = new[]
        {
            new RescheduleEvent("m", "w", At("2026-11-11", "10:00", c), At("2026-11-11", "14:00", c)),
            new RescheduleEvent("ad", "w", At("2026-11-12", "00:00", c), At("2026-11-13", "00:00", c), AllDay: true),
        };
        var planned = new[] { Task("p1", 60, date: "2026-11-12"), Task("p2", date: "2026-11-12"), Task("done", 600, date: "2026-11-12", extra: new() { ["completed"] = true }) };
        var p = Plan([Task("a", 30), .. planned], events);
        Assert.Equal(240, p.Days[0].FreeMinutes);
        Assert.Equal(480 - 60 - 30, p.Days[1].FreeMinutes);
        Assert.Equal(480, p.Days[2].FreeMinutes);
    }

    [Fact]
    public void TodayOffersOnlyWhatRemains()
    {
        Assert.Equal(60, Plan([Task("a")], now: "16:00").Days[0].FreeMinutes);
        Assert.Equal(480, Plan([Task("a")], now: "07:00").Days[0].FreeMinutes);
        var late = Plan([Task("a")], now: "18:00");
        Assert.Equal("2026-11-12", late.Days.First().DayKey);
        Assert.Equal(5, late.Days.Count);
    }

    [Fact]
    public void OverCapacityLeavesTasksOverdueWithAMessage()
    {
        var tasks = Many(1, 12, i => Task($"t{i}", 240, priority: Math.Min(4, (i + 2) / 3)));
        var p = Plan(tasks);
        Assert.Equal(10, p.Placements.Count); Assert.Equal(2, p.UnplacedTasks.Count);
        Assert.All(p.UnplacedTasks, u => Assert.Equal(SR.Reason.NoRoom, u.Reason));
        Assert.Equal("2 tasks didn’t fit in 5 days. Keep them overdue or extend to 10 days.", p.UnplacedMessage);
        Assert.True(p.CanExtend);
        var wide = Plan(tasks, days: 10);
        Assert.Equal(12, wide.Placements.Count); Assert.Null(wide.UnplacedMessage);
        Assert.Equal("1 task didn’t fit in 10 days. Keep it overdue or choose dates yourself.", Plan(Many(1, 21, i => Task($"t{i}", 240)), days: 10).UnplacedMessage);
    }

    [Fact]
    public void TaskLongerThanAnyDayIsReported()
    {
        var p = Plan([Task("huge", 700), Task("ok", 60)]);
        Assert.Equal([new SR.Unplaced("huge", SR.Reason.LongerThanAnyDay)], p.UnplacedTasks);
        Assert.Equal(["ok"], p.Placements.Select(x => x.TaskId));
    }

    [Fact]
    public void NothingOverdueGivesAnEmptyPlan()
    {
        var p = Plan([Task("today", date: "2026-11-11"), Task("future", date: "2026-11-14")]);
        Assert.True(p.IsEmpty); Assert.Null(p.UnplacedMessage);
        Assert.True(Plan([]).IsEmpty);
    }

    // MARK: Order, priority, deadlines and age

    [Fact]
    public void PriorityThenDeadlineThenAge()
    {
        var tasks = new[]
        {
            Task("low-old", 480, priority: 4, date: "2026-11-02"),
            Task("p1-new", 480, priority: 1, date: "2026-11-10"),
            Task("p2-deadline", 480, priority: 2, date: "2026-11-09", deadline: "2026-11-20"),
            Task("p2-nodeadline-old", 480, priority: 2, date: "2026-11-01"),
            Task("p2-sooner", 480, priority: 2, date: "2026-11-09", deadline: "2026-11-13"),
        };
        var ordered = SR.Prioritised(tasks, Cal()).Select(t => t.Id()).ToList();
        Assert.Equal(["p1-new", "p2-sooner", "p2-deadline", "p2-nodeadline-old", "low-old"], ordered);
        var p = Plan(tasks);
        Assert.Equal(["2026-11-11", "2026-11-12", "2026-11-13", "2026-11-16", "2026-11-17"], p.Placements.Select(x => x.Day));
        Assert.Equal(ordered, p.Placements.Select(x => x.TaskId));
    }

    [Fact]
    public void AgeBreaksTiesAndIdsKeepItStable()
    {
        var ordered = SR.Prioritised([Task("b", date: "2026-11-05"), Task("a", date: "2026-11-05"), Task("c", date: "2026-11-03")], Cal()).Select(t => t.Id());
        Assert.Equal(["c", "a", "b"], ordered);
    }

    [Fact]
    public void NeverSchedulesAfterADeadline()
    {
        var p = Plan([Task("a", 480, priority: 1), Task("c", 60, priority: 4, deadline: "2026-11-12")]);
        Assert.Equal("2026-11-12", p.Placements.First(x => x.TaskId == "c").Day);
        var tasks = Many(1, 8, i => Task($"x{i}", 240, priority: i % 4 + 1, date: $"2026-11-0{i}", deadline: i % 2 == 0 ? "2026-11-12" : null));
        var many = Plan(tasks);
        var deadlines = tasks.ToDictionary(t => t.Id(), t => t.StrOr("deadline_date"));
        Assert.NotEmpty(many.Placements);
        foreach (var placement in many.Placements)
            if (deadlines[placement.TaskId] is { Length: > 0 } deadline) Assert.True(string.CompareOrdinal(placement.Day, deadline) <= 0, placement.TaskId);
    }

    [Fact]
    public void DeadlineBeforeTheFirstDayStaysOverdue()
    {
        var p = Plan([Task("late", deadline: "2026-11-10"), Task("fine")]);
        Assert.Equal([new SR.Unplaced("late", SR.Reason.AfterDeadline)], p.UnplacedTasks);
        Assert.Equal(["fine"], p.Placements.Select(x => x.TaskId));
    }

    [Fact]
    public void DeadlineWithNoRoomBeforeItIsNoRoom()
    {
        var p = Plan([Task("a", 480, priority: 1, deadline: "2026-11-11"), Task("b", 60, priority: 2, deadline: "2026-11-11")]);
        Assert.Equal([new SR.Unplaced("b", SR.Reason.NoRoom)], p.UnplacedTasks);
    }

    // MARK: Recurring, timed and editable tasks

    [Fact]
    public void RecurringTaskMovesOnlyToItsNextOccurrenceAndShowsWhatItPasses()
    {
        var p = Plan([Weekly("w", "2026-11-02")]);
        Assert.Equal([new SR.Placement("w", "2026-11-16", 30, false, 2)], p.Placements);
        Assert.Empty(p.MoveTargets("w"));
        var copy = p.Copy();
        Assert.False(copy.Move("w", "2026-11-12")); Assert.Equal(p.Placements, copy.Placements);
    }

    [Fact]
    public void DailyRecurringTaskLandsOnTodayAndCountsAgainstTheDay()
    {
        var daily = Task("d", 60, date: "2026-11-09", extra: Recurring(Pattern("daily")));
        var p = Plan([daily, Task("a", 450, priority: 1)]);
        Assert.Equal("2026-11-11", p.Placements.First(x => x.TaskId == "d").Day);
        Assert.Equal(2, p.Placements.First(x => x.TaskId == "d").RepeatSkipped);
        Assert.Equal("2026-11-12", p.Placements.First(x => x.TaskId == "a").Day);
    }

    [Fact]
    public void RecurringTaskBeyondTheWindowStaysOverdue()
    {
        var monthly = Task("m", 30, date: "2026-10-20", extra: Recurring(Pattern("monthly")));
        Assert.Equal([new SR.Unplaced("m", SR.Reason.RecurringBeyondWindow)], Plan([monthly]).UnplacedTasks);
        Assert.Equal(["2026-11-20"], Plan([monthly], days: 10).Placements.Select(x => x.Day));
    }

    [Fact]
    public void RecurringTaskOnADayOffIsShownOnItsOwnDay()
    {
        var saturday = Task("s", 30, date: "2026-11-07", extra: Recurring(Pattern("weekly", ("daysOfWeek", new JsonArray(6)))));
        var p = Plan([saturday]);
        Assert.Equal("2026-11-14", p.Placements.First().Day);
        var day = p.Days.First(d => d.DayKey == "2026-11-14");
        Assert.Equal(0, day.WorkingMinutes); Assert.False(p.IsOver("2026-11-14"));
        Assert.Equal(p.Days.Select(d => d.DayKey).OrderBy(x => x, StringComparer.Ordinal), p.Days.Select(d => d.DayKey));
    }

    [Fact]
    public void TimedTaskKeepsItsTimeOfDay()
    {
        var c = Cal();
        var timed = Task("t", 30, date: "2026-11-05", time: "14:30");
        var p = Plan([timed, Task("x", 480, priority: 1)]);
        var day = p.Placements.First(x => x.TaskId == "t").Day;
        Assert.Equal("2026-11-12", day);
        var changes = SR.FieldChanges(p, [timed], c);
        Assert.Single(changes);
        Assert.Equal("2026-11-12", changes[0].Fields.Str("due_date"));
        Assert.False(changes[0].Fields.ContainsKey("due_time"));
        var untimed = timed.Clone(); untimed["due_time"] = null;
        Assert.False((SR.FieldChanges(p, [untimed], c).FirstOrDefault().Fields?.ContainsKey("due_time")) ?? false);
    }

    [Fact]
    public void FixedTimeZoneTaskKeepsItsZone()
    {
        var c = Cal();
        var fixedTask = Task("f", 30, date: "2026-11-05", time: "09:00", extra: new() { ["time_zone"] = "America/New_York", ["scheduled_at"] = "2026-11-05T14:00:00Z" });
        var p = Plan([fixedTask]);
        var changes = SR.FieldChanges(p, [fixedTask], c);
        Assert.Single(changes);
        Assert.Equal("2026-11-11", changes[0].Fields.Str("due_date"));
        Assert.Equal("2026-11-11T14:00:00Z", changes[0].Fields.Str("scheduled_at"));
        Assert.False(changes[0].Fields.ContainsKey("time_zone")); Assert.False(changes[0].Fields.ContainsKey("due_time"));
    }

    [Fact]
    public void ReadOnlyHeldAndNonTasksAreNeverTouched()
    {
        var shared = Task("shared", 30);
        var heading = Task("h"); heading["is_heading"] = true;
        var child = Task(SR.LegacySubtaskReference(["parent", "child"]));
        var p = Plan([shared, Task("mine"), Task("evening"), Task("done", extra: new() { ["completed"] = true }), heading, child], held: new HashSet<string> { "evening" }, editable: t => t.Id() != "shared");
        Assert.Equal(["mine"], p.Placements.Select(x => x.TaskId));
        Assert.Equal(1, p.ReadOnlyCount); Assert.Empty(p.UnplacedTasks);
    }

    // MARK: Working days, time zones and DST

    [Fact]
    public void WorkingDaysSettingDecidesWhichDaysCount()
    {
        var friday = Plan([Task("a")], now: "09:30", on: "2026-11-13");
        Assert.Equal(["2026-11-13", "2026-11-16", "2026-11-17", "2026-11-18", "2026-11-19"], friday.Days.Select(d => d.DayKey));
        Assert.Equal(450, friday.Days[0].FreeMinutes);
        var everyDay = Plan([Task("a")], hours: EveryDay9To17, now: "09:30", on: "2026-11-13", zone: "Europe/Copenhagen");
        Assert.Equal(["2026-11-13", "2026-11-14", "2026-11-15", "2026-11-16", "2026-11-17"], everyDay.Days.Select(d => d.DayKey));
        var none = Plan([Task("a")], hours: new RescheduleWorkingHours(540, 1020, new HashSet<int>()));
        Assert.Empty(none.Days); Assert.Equal([new SR.Unplaced("a", SR.Reason.NoWorkingDays)], none.UnplacedTasks);
        Assert.Equal(5, Plan([Task("a")], hours: null).Days.Count);
    }

    [Fact]
    public void DaylightSavingDaysKeepTheirRealWorkingTime()
    {
        var everyDay = new RescheduleWorkingHours(0, 1440, new HashSet<int> { 1, 2, 3, 4, 5, 6, 7 });
        var spring = Plan([Task("a")], hours: everyDay, now: "00:00", on: "2026-03-27");
        Assert.Equal(["2026-03-27", "2026-03-28", "2026-03-29", "2026-03-30", "2026-03-31"], spring.Days.Select(d => d.DayKey));
        Assert.Equal([1440, 1440, 1380, 1440, 1440], spring.Days.Select(d => d.WorkingMinutes));
        var autumn = Plan([Task("a")], hours: everyDay, now: "00:00", on: "2026-10-23");
        Assert.Equal(["2026-10-23", "2026-10-24", "2026-10-25", "2026-10-26", "2026-10-27"], autumn.Days.Select(d => d.DayKey));
        Assert.Equal([1440, 1440, 1500, 1440, 1440], autumn.Days.Select(d => d.WorkingMinutes));
        var office = Plan([Task("a")], hours: EveryDay9To17, now: "08:00", on: "2026-10-23");
        Assert.Equal([480, 480, 480, 480, 480], office.Days.Select(d => d.FreeMinutes));
    }

    [Fact]
    public void OtherTimeZonesUseTheirOwnCalendarDay()
    {
        var sydney = Plan([Task("a")], now: "08:00", on: "2026-11-11", zone: "Australia/Sydney");
        Assert.Equal("2026-11-11", sydney.Days.First().DayKey);
        var honolulu = Plan([Task("a")], now: "08:00", on: "2026-11-11", zone: "Pacific/Honolulu");
        Assert.Equal(["2026-11-11", "2026-11-12", "2026-11-13", "2026-11-16", "2026-11-17"], honolulu.Days.Select(d => d.DayKey));
        Assert.Single(Plan([Task("a", date: "2026-11-10")], now: "08:00", on: "2026-11-11", zone: "Pacific/Honolulu").Placements);
    }

    // MARK: Review edits

    [Fact]
    public void MovingAndExcludingUpdateTheDayTotals()
    {
        var p = Plan([Task("a", 120), Task("b", 60), Task("c", 90)]);
        Assert.Equal("3 tasks · 4h 30m", p.Summary("2026-11-11"));
        Assert.Equal("No tasks", p.Summary("2026-11-12"));
        Assert.True(p.Move("b", "2026-11-12"));
        Assert.Equal("2 tasks · 3h 30m", p.Summary("2026-11-11")); Assert.Equal("1 task · 1h", p.Summary("2026-11-12"));
        p.SetExcluded("a", true);
        Assert.Equal(2, p.IncludedCount); Assert.Equal("1 task · 1h 30m", p.Summary("2026-11-11"));
        Assert.Equal(["b", "c"], SR.FieldChanges(p, [Task("a"), Task("b"), Task("c")], Cal()).Select(x => x.Task.Id()).OrderBy(x => x, StringComparer.Ordinal));
        p.SetExcluded("a", false); Assert.Equal(3, p.IncludedCount);
        Assert.False(p.Move("b", "2026-11-14"));
        Assert.False(p.Move("missing", "2026-11-12"));
        Assert.Equal(5, p.MoveTargets("b").Count);
    }

    [Fact]
    public void MovingAfterADeadlineIsFlagged()
    {
        var p = Plan([Task("a", 60, deadline: "2026-11-12")]);
        Assert.True(p.Move("a", "2026-11-13", "2026-11-12"));
        Assert.True(p.Placements.First().AfterDeadline);
        Assert.True(p.Move("a", "2026-11-12", "2026-11-12"));
        Assert.False(p.Placements.First().AfterDeadline);
    }

    [Fact]
    public void OverCapacityDayAfterAManualMove()
    {
        var p = Plan([Task("a", 480), Task("b", 60)]);
        Assert.False(p.IsOver("2026-11-12"));
        Assert.True(p.Move("b", "2026-11-11")); Assert.True(p.IsOver("2026-11-11"));
    }

    [Fact]
    public void AccessibilityLabelNamesDayCountAndCapacity()
    {
        var p = Plan([Task("a", 60), Task("b", 60)]);
        Assert.Equal("Wednesday, 2 tasks, 2 hours of 8 hours free", p.Accessibility("2026-11-11"));
        Assert.Equal("Thursday, 0 tasks, 0 minutes of 8 hours free", p.Accessibility("2026-11-12"));
    }

    // MARK: Plan stays deterministic and bounded

    [Fact]
    public void PlanIsDeterministicAndBounded()
    {
        var tasks = Enumerable.Range(0, 700).Select(i => Task($"t{i:000}", 5, priority: i % 4 + 1, date: $"2026-10-{i % 28 + 1:00}")).ToList();
        var a = Plan(tasks, days: 10); var b = Plan(Enumerable.Reverse(tasks).ToList(), days: 10);
        Assert.Equal(SR.MaximumTasks, a.Placements.Count + a.UnplacedTasks.Count);
        Assert.Equal(a, b);
        Assert.Equal(30, Plan(tasks, days: 99).Days.Count);
    }

    // MARK: One-line notes never change the plan

    [Fact]
    public void NotesAreCleanedAndOnlyForDaysWithTasks()
    {
        var p = Plan([Task("a", 60)]);
        var notes = SR.CleanNotes([("2026-11-11", "  Light start:\none call\0 and the report  "), ("2026-11-12", "Empty day note"), ("2099-01-01", "Unknown"), ("2026-11-11", "Duplicate")], p);
        Assert.Equal(new Dictionary<string, string> { ["2026-11-11"] = "Light start: one call and the report" }, notes);
        Assert.Equal(90, SR.CleanNote(new string('x', 200))?.Length);
        Assert.Null(SR.CleanNote(" \n "));
    }

    [Fact]
    public void NotePromptDescribesThePlanOnly()
    {
        var p = Plan([Task("a", 60)]);
        var text = SR.NotesPrompt(p, new Dictionary<string, string> { ["a"] = "Prepare\nreport" });
        Assert.True(text.Contains("2026-11-11") && text.Contains("1h of 8h free") && text.Contains("Prepare report"), text);
        Assert.DoesNotContain("2026-11-12", text);
        Assert.True(SR.NotesPrompt(p, new Dictionary<string, string> { ["a"] = new string('x', 5_000) }).Length <= 6_000);
    }

    [Fact]
    public void NoteSessionRejectsStaleAndSupersededResults()
    {
        var workspace = new WorkspaceBinding(Account, Guid.NewGuid()); var session = Guid.NewGuid();
        var p = Plan([Task("a", 60), Task("b", 60)]);
        var run = new SmartRescheduleSession(workspace, session);
        var first = run.Begin(p, workspace, session)!.Value;
        var second = run.Begin(p, workspace, session)!.Value;
        Assert.Null(run.Receive([("2026-11-11", "Old")], first, p, workspace, session));
        var moved = p.Copy(); moved.Move("b", "2026-11-12");
        Assert.Null(run.Receive([("2026-11-11", "Late")], second, moved, workspace, session));
        var third = run.Begin(p, workspace, session)!.Value;
        Assert.Null(run.Receive([("2026-11-11", "x")], third, p, new WorkspaceBinding(Account, Guid.NewGuid()), session));
        var fourth = run.Begin(p, workspace, session)!.Value;
        Assert.Equal(new Dictionary<string, string> { ["2026-11-11"] = "Two calls and the report" }, run.Receive([("2026-11-11", "Two calls and the report")], fourth, p, workspace, session));
        Assert.Null(run.Receive([("2026-11-11", "Again")], fourth, p, workspace, session));
        var fifth = run.Begin(p, workspace, session)!.Value; run.Close();
        Assert.Null(run.Receive([("2026-11-11", "x")], fifth, p, workspace, session));
        p.SetExcluded("a", true);
        Assert.NotEqual(SmartRescheduleSession.Fingerprint(p), SmartRescheduleSession.Fingerprint(Plan([Task("a", 60), Task("b", 60)])));
    }
}
