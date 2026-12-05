using System.Text.Json.Nodes;
using static Taskfold.Core.Tests.LT;

namespace Taskfold.Core.Tests;

/// <summary>Port of DayPlanTests.swift. The MomentumSummary-based streak test takes the two inputs it reads (goal flag, streak length).</summary>
public class DayPlanTests
{
    const string Account = "owner";
    const string Wed = "2026-11-11";
    static readonly TimeZoneInfo C = Zone();

    static DateTimeOffset At(string day, string hhmm, TimeZoneInfo? zone = null)
    {
        var parts = hhmm.Split(':').Select(int.Parse).ToArray();
        return Civil.WallTime(Day(day), parts[0], parts[1], zone ?? C)!.Value;
    }

    static JsonObject Task(string id, int? minutes = null, int priority = 4, string date = Wed, string? time = null, params (string, JsonNode?)[] extra)
    {
        var row = new JsonObject
        {
            ["id"] = id, ["user_id"] = Account, ["title"] = "Task " + id, ["description"] = "", ["completed"] = false, ["completion_version"] = 0,
            ["task_generation"] = "g", ["priority"] = priority, ["project_id"] = null, ["due_date"] = date, ["created_at"] = "2026-11-01T09:00:00Z",
            ["labels"] = new JsonArray(), ["comments"] = new JsonArray(), ["attachments"] = new JsonArray(), ["reminders"] = new JsonArray(), ["is_recurring"] = false,
        };
        if (minutes is { } m) row["duration_minutes"] = m;
        if (time is not null) row["due_time"] = time;
        foreach (var (k, v) in extra) row[k] = v;
        return row;
    }

    static PlannerEvent Event(string id, string day, string from, string to, bool allDay = false)
        => new(id, "work", Title: id, Start: At(day, from), End: At(day, to), AllDay: allDay);

    static string Clock(DateTimeOffset d, TimeZoneInfo? zone = null) { var k = PlannerClock.Clock(d, zone ?? C); return $"{k.Hour:00}:{k.Minute:00}"; }

    static Dictionary<string, string> Starts(DayPlanFit fit) => fit.Placements.ToDictionary(p => p.TaskId, p => Clock(p.Start));

    static JsonObject Order(string key, string[] ids, string user = "owner") => new() { ["id"] = key, ["user_id"] = user, ["ids"] = new JsonArray(ids.Select(i => (JsonNode)i).ToArray()) };

    static WorkingHours AllDays(int start = 0, int end = 1440) => new(start, end, Enumerable.Range(1, 7));

    static DayPlanFit Fit(IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent>? events = null, string day = Wed, WorkingHours? hours = null, bool noHours = false,
        ISet<string>? evening = null, bool placeEvening = false, DateTimeOffset? notBefore = null)
        => DayPlan.Fit(tasks, events ?? new List<PlannerEvent>(), Day(day), noHours ? null : hours ?? new WorkingHours(), C, evening, placeEvening, notBefore);

    static void SetEq(DayPlanUnplaced[] expected, List<DayPlanUnplaced> actual) => Assert.Equal(expected, actual.ToArray());

    // Steps and formatting

    [Fact]
    public void StepLabelsAndEligibility()
    {
        Assert.Equal("Step 2 of 4, Estimate", DayPlanStep.Estimate.AccessibilityLabel());
        Assert.Equal("Time-block", DayPlanStep.TimeBlock.Title());
        Assert.Equal(new[] { DayPlanStep.Triage, DayPlanStep.Done }, DayPlan.EligibleSteps(3, new List<JsonObject>()).ToArray());
        Assert.Equal(new[] { DayPlanStep.Estimate, DayPlanStep.Done }, DayPlan.EligibleSteps(0, new List<JsonObject> { Task("a") }).ToArray());
        Assert.Equal(new[] { DayPlanStep.Triage, DayPlanStep.Estimate, DayPlanStep.TimeBlock, DayPlanStep.Done }, DayPlan.EligibleSteps(2, new List<JsonObject> { Task("a", 30) }).ToArray());
        var all = DayPlan.EligibleSteps(1, new List<JsonObject> { Task("a", 30) });
        Assert.Equal(DayPlanStep.Estimate, DayPlan.Next(DayPlanStep.Triage, all));
        Assert.Equal(DayPlanStep.Done, DayPlan.Next(DayPlanStep.Done, all));
        Assert.Equal(DayPlanStep.Triage, DayPlan.Previous(DayPlanStep.Estimate, all));
        Assert.Null(DayPlan.Previous(DayPlanStep.Triage, all));
        var sparse = DayPlan.EligibleSteps(0, new List<JsonObject> { Task("a") });
        Assert.Equal(DayPlanStep.Done, DayPlan.Next(DayPlanStep.Estimate, sparse));
    }

    [Fact]
    public void DurationAndSpokenFormatting()
    {
        Assert.Equal("0m", DayPlan.Duration(0)); Assert.Equal("45m", DayPlan.Duration(45)); Assert.Equal("2h", DayPlan.Duration(120)); Assert.Equal("4h 15m", DayPlan.Duration(255));
        Assert.Equal("4 hours 15 minutes", DayPlan.Spoken(255)); Assert.Equal("1 hour", DayPlan.Spoken(60)); Assert.Equal("1 minute", DayPlan.Spoken(1)); Assert.Equal("0 minutes", DayPlan.Spoken(0));
        Assert.Equal("5 tasks · 4h 15m planned · finishes around 16:30", DayPlan.SummaryLine(5, 255, "16:30"));
        Assert.Equal("1 task · 30m planned", DayPlan.SummaryLine(1, 30, null));
        Assert.Equal(90, DayPlan.RoundedUp(86, 5)); Assert.Equal(90, DayPlan.RoundedUp(90, 5));
    }

    // Totals

    [Fact]
    public void TotalsCountFreeTimeMinusEventsAndNeverBlock()
    {
        var d = Day(Wed);
        var tasks = new List<JsonObject> { Task("a", 120), Task("b", 90), Task("c", 60), Task("d"), Task("later", 600, date: "2026-11-12") };
        var events = new List<PlannerEvent> { Event("standup", Wed, "10:00", "11:00"), Event("review", Wed, "14:00", "15:00") };
        var totals = DayPlan.Totals(tasks, events, d, new WorkingHours(), C);
        Assert.Equal(4, totals.TaskCount); Assert.Equal(270, totals.EstimatedMinutes); Assert.Equal(1, totals.UnestimatedCount);
        Assert.Equal(480, totals.WorkingMinutes); Assert.Equal(120, totals.BusyMinutes); Assert.Equal(360, totals.FreeMinutes);
        Assert.False(totals.IsOver); Assert.Null(totals.OverNote);
        Assert.Equal("4h 30m planned · 6h free", totals.CapacityLabel);
        Assert.Equal("Capacity: 4 hours 30 minutes planned, 6 hours free", totals.CapacityAccessibility);
        var over = DayPlan.Totals(tasks.Append(Task("e", 180)), events, d, new WorkingHours(), C);
        Assert.Equal(90, over.OverMinutes); Assert.Equal("About 1h 30m more than your free time", over.OverNote); Assert.Equal(1, over.Fraction);
    }

    [Fact]
    public void AllDayEventsAndOverlappingEventsDoNotDistortCapacity()
    {
        var events = new List<PlannerEvent> { Event("ooo", Wed, "00:00", "23:59", true), Event("a", Wed, "09:00", "10:00"), Event("b", Wed, "09:30", "10:30") };
        var totals = DayPlan.Totals(new List<JsonObject> { Task("a", 60) }, events, Day(Wed), new WorkingHours(), C);
        Assert.Equal(90, totals.BusyMinutes); Assert.Equal(390, totals.FreeMinutes);
    }

    [Fact]
    public void TotalsOnADayWithoutWorkingHoursAreAllOver()
    {
        var totals = DayPlan.Totals(new List<JsonObject> { Task("a", 30, date: "2026-11-14") }, new List<PlannerEvent>(), Day("2026-11-14"), new WorkingHours(), C);
        Assert.Equal(0, totals.FreeMinutes); Assert.Equal(30, totals.OverMinutes); Assert.Equal(1, totals.Fraction);
    }

    [Fact]
    public void FinishesAroundIsTheLatestEstimatedEnd()
    {
        var tasks = new List<JsonObject> { Task("a", 60, time: "09:00"), Task("b", 45, time: "15:45"), Task("c", time: "17:00"), Task("d", 30) };
        Assert.Equal("16:30", Clock(DayPlan.FinishesAround(tasks, C)!.Value));
        Assert.Null(DayPlan.FinishesAround(new List<JsonObject> { Task("d", 30), Task("c", time: "17:00") }, C));
    }

    // Fit my day

    [Fact]
    public void FirstFitUsesGapsAroundEventsWithABuffer()
    {
        var fit = Fit(new List<JsonObject> { Task("a", 60), Task("b", 30), Task("c", 45) }, new List<PlannerEvent> { Event("meeting", Wed, "10:00", "11:00") });
        Assert.Equal(new Dictionary<string, string> { ["a"] = "11:05", ["b"] = "09:00", ["c"] = "12:10" }, Starts(fit));
        Assert.Equal(new[] { "b", "a", "c" }, fit.Placements.Select(p => p.TaskId).ToArray());
        Assert.Empty(fit.DidntFit); Assert.Equal(135, fit.PlacedMinutes);
    }

    [Fact]
    public void BackToBackTasksKeepAFiveMinuteBuffer()
    {
        var fit = Fit(new List<JsonObject> { Task("a", 30), Task("b", 30), Task("c", 15) });
        Assert.Equal(new Dictionary<string, string> { ["a"] = "09:00", ["b"] = "09:35", ["c"] = "10:10" }, Starts(fit));
    }

    [Fact]
    public void PriorityThenManualOrder()
    {
        var tasks = new List<JsonObject> { Task("manual1", 30, 4), Task("urgent", 30, 1), Task("manual2", 30, 4), Task("high", 30, 2) };
        Assert.Equal(new[] { "urgent", "high", "manual1", "manual2" }, Fit(tasks).Placements.Select(p => p.TaskId).ToArray());
    }

    [Fact]
    public void RespectsAlreadyTimedTasksIncludingOnesWithoutAnEstimate()
    {
        var fit = Fit(new List<JsonObject> { Task("fixed", 60, time: "09:00"), Task("point", time: "10:30"), Task("a", 30), Task("b", 30) });
        Assert.Equal(new Dictionary<string, string> { ["a"] = "10:35", ["b"] = "11:10" }, Starts(fit));
    }

    [Fact]
    public void NotBeforeNeverPlacesInThePastAndRoundsToTheGrid()
    {
        var fit = Fit(new List<JsonObject> { Task("a", 30) }, notBefore: At(Wed, "09:07"));
        Assert.Equal(new Dictionary<string, string> { ["a"] = "09:10" }, Starts(fit));
        var late = Fit(new List<JsonObject> { Task("a", 30) }, notBefore: At(Wed, "16:45"));
        Assert.Empty(late.Placements); SetEq(new[] { new DayPlanUnplaced("a", DayPlanSkip.LongerThanAnyGap) }, late.DidntFit);
        var after = Fit(new List<JsonObject> { Task("a", 30) }, notBefore: At(Wed, "19:00"));
        Assert.Equal(DayPlanSkip.NoRoom, after.DidntFit.First().Reason);
    }

    [Fact]
    public void AllDayEventsDoNotBlockButTimedEventsOutsideWorkingHoursAreIgnored()
    {
        var events = new List<PlannerEvent> { Event("holiday", Wed, "00:00", "23:59", true), Event("breakfast", Wed, "07:00", "08:30"), Event("dinner", Wed, "18:00", "20:00") };
        Assert.Equal(new Dictionary<string, string> { ["a"] = "09:00" }, Starts(Fit(new List<JsonObject> { Task("a", 480) }, events)));
    }

    [Fact]
    public void NoEstimateZeroEstimateAndNonWorkingDays()
    {
        var tasks = new List<JsonObject> { Task("none"), Task("zero", extra: ("duration_minutes", 0)), Task("ok", 20) };
        var fit = Fit(tasks);
        SetEq(new[] { new DayPlanUnplaced("none", DayPlanSkip.NoEstimate), new DayPlanUnplaced("zero", DayPlanSkip.NoEstimate) }, fit.DidntFit);
        Assert.Equal(new Dictionary<string, string> { ["ok"] = "09:00" }, Starts(fit));
        SetEq(new[] { new DayPlanUnplaced("a", DayPlanSkip.NoWorkingHours) }, Fit(new List<JsonObject> { Task("a", 20, date: "2026-11-14") }, day: "2026-11-14").DidntFit);
        SetEq(new[] { new DayPlanUnplaced("a", DayPlanSkip.NoWorkingHours) }, Fit(new List<JsonObject> { Task("a", 20) }, noHours: true).DidntFit);
    }

    [Fact]
    public void LongerThanAnyGapVersusNoRoomLeft()
    {
        var events = new List<PlannerEvent> { Event("a", Wed, "11:00", "12:00"), Event("b", Wed, "15:00", "16:00") };
        SetEq(new[] { new DayPlanUnplaced("huge", DayPlanSkip.LongerThanAnyGap) }, Fit(new List<JsonObject> { Task("huge", 200) }, events).DidntFit);
        Assert.Equal(DayPlanSkip.LongerThanAnyGap, Fit(new List<JsonObject> { Task("ten-hours", 600) }).DidntFit.First().Reason);
        var crowded = Fit(new List<JsonObject> { Task("a", 170, 1), Task("b", 100, 2), Task("c", 120, 3), Task("d", 30, 4) }, events);
        Assert.Equal(new Dictionary<string, string> { ["b"] = "09:00", ["a"] = "12:05", ["d"] = "16:05" }, Starts(crowded));
        SetEq(new[] { new DayPlanUnplaced("c", DayPlanSkip.NoRoom) }, crowded.DidntFit);
    }

    [Fact]
    public void RecurringAndFixedZoneTasksArePlacedLikeAnyOther()
    {
        var repeating = Task("daily", 30, extra: new (string, JsonNode?)[] { ("is_recurring", true), ("recurrence_pattern", new JsonObject { ["type"] = "daily", ["interval"] = 1 }) });
        var fixedRow = Task("ny", 30, extra: ("time_zone", "America/New_York"));
        var tasks = new List<JsonObject> { repeating, fixedRow };
        var fit = Fit(tasks);
        Assert.Equal(new HashSet<string> { "daily", "ny" }, fit.Placements.Select(p => p.TaskId).ToHashSet());
        var changes = DayPlan.FieldChanges(fit, tasks, C);
        Assert.Equal(2, changes.Count);
        var ny = changes.First(x => x.Task.Id() == "ny");
        Assert.Equal("America/New_York", ny.Fields["time_zone"]!.GetValue<string>());
        Assert.NotNull(ny.Fields["scheduled_at"]);
        Assert.False(changes.First(x => x.Task.Id() == "daily").Fields.ContainsKey("duration_minutes"));
    }

    [Fact]
    public void CompletedHeadingsAndChecklistChildrenAreNeverPlaced()
    {
        var done = Task("done", 30); done["completed"] = true;
        var child = Task(LegacySubtaskIds.Reference(new[] { "parent", "k1" }), 30);
        var fit = Fit(new List<JsonObject> { done, child, Task("a", 30) });
        Assert.Equal(new[] { "a" }, fit.Placements.Select(p => p.TaskId).ToArray()); Assert.Empty(fit.DidntFit);
    }

    [Fact]
    public void EveningTasksStayUntimedUnlessTheUserOptsIn()
    {
        var tasks = new List<JsonObject> { Task("work", 60), Task("run", 45), Task("read", 30) };
        var ev = new HashSet<string> { "run", "read" };
        var off = Fit(tasks, evening: ev);
        Assert.Equal(new[] { "work" }, off.Placements.Select(p => p.TaskId).ToArray());
        SetEq(new[] { new DayPlanUnplaced("run", DayPlanSkip.Evening), new DayPlanUnplaced("read", DayPlanSkip.Evening) }, off.DidntFit);
        var on = Fit(tasks, evening: ev, placeEvening: true);
        Assert.Equal(new Dictionary<string, string> { ["work"] = "09:00", ["run"] = "17:00", ["read"] = "17:50" }, Starts(on));
        var tight = Fit(new List<JsonObject> { Task("a", 301, 4) }, evening: new HashSet<string> { "a" }, placeEvening: true);
        Assert.Equal(DayPlanSkip.LongerThanAnyGap, tight.DidntFit.First().Reason);
    }

    [Fact]
    public void SpringForwardDayHasTwentyThreeRealHours()
    {
        var fit = Fit(new List<JsonObject> { Task("long", 1320, date: "2026-03-29"), Task("hour", 60, date: "2026-03-29") }, day: "2026-03-29", hours: AllDays());
        Assert.Equal("00:00", Starts(fit)["long"]);
        SetEq(new[] { new DayPlanUnplaced("hour", DayPlanSkip.NoRoom) }, fit.DidntFit);
        var normal = Fit(new List<JsonObject> { Task("long", 1320, date: "2026-11-11"), Task("hour", 60, date: "2026-11-11") }, hours: AllDays());
        Assert.Equal(2, normal.Placements.Count);
    }

    [Fact]
    public void FallBackDayHasTwentyFiveRealHoursAndSkipsTheAmbiguousRepeat()
    {
        var d = "2026-10-25";
        var long_ = Fit(new List<JsonObject> { Task("long", 1440, date: d), Task("half", 30, date: d) }, day: d, hours: AllDays());
        Assert.Equal(2, long_.Placements.Count);
        var hourly = Enumerable.Range(1, 5).Select(i => Task("t" + i, 60, date: d)).ToList();
        var fit = Fit(hourly, day: d, hours: AllDays(60, 300));
        Assert.Equal(3, fit.Placements.Count);
        foreach (var placement in fit.Placements)
            TaskPlanner.Fields(hourly.First(t => t.Id() == placement.TaskId), placement.Start, C);
        Assert.Equal(3, PlannerClock.Clock(fit.Placements[2].Start, C).Hour);
    }

    [Fact]
    public void AppliedFitNeverOverlapsEventsOrEachOther()
    {
        var events = new List<PlannerEvent> { Event("a", Wed, "09:30", "10:15"), Event("b", Wed, "12:00", "13:00"), Event("c", Wed, "14:20", "15:00") };
        var minutes = new[] { 20, 35, 50, 25, 15, 40, 60, 30, 45 }; var priorities = new[] { 2, 4, 3, 1, 4, 2, 3, 4, 1 };
        var tasks = Enumerable.Range(1, 9).Select(i => Task("t" + i, minutes[i - 1], priorities[i - 1])).ToList();
        var fit = Fit(tasks, events);
        var after = DayPlan.Applying(fit, tasks, C);
        foreach (var placement in fit.Placements)
        {
            var record = after.First(t => t.Id() == placement.TaskId);
            Assert.Empty(TaskPlanner.Conflicts(record, placement.Start, placement.Minutes, after.Where(t => t.Id() != record.Id()).ToList(), events, C));
            Assert.Equal(Clock(placement.Start), Clock(TaskPlanning.Start(record, C)!.Value));
            Assert.True(placement.Start >= At(Wed, "09:00")); Assert.True(placement.End <= At(Wed, "17:00"));
        }
        Assert.Equal(tasks.Select(t => t.Id()).ToHashSet(), fit.Placements.Select(p => p.TaskId).Union(fit.DidntFit.Select(x => x.TaskId)).ToHashSet());
    }

    [Fact]
    public void FirstSlotSuggestionIgnoresTheTaskItself()
    {
        var tasks = new List<JsonObject> { Task("fixed", 60, time: "09:00"), Task("a", 30), Task("b", 30, time: "10:30") };
        Assert.Equal("10:05", Clock(DayPlan.FirstSlot(tasks[2], tasks, new List<PlannerEvent>(), Day(Wed), new WorkingHours(), C)!.Value));
        Assert.Equal("11:05", Clock(DayPlan.FirstSlot(tasks[1], tasks, new List<PlannerEvent>(), Day(Wed), new WorkingHours(), C)!.Value));
    }

    [Fact]
    public void RoundedUpGridAnchorsAtTheStartOfTheDay()
    {
        var start = PlannerClock.StartOfDay(Day(Wed), C);
        Assert.Equal(At(Wed, "09:00"), DayPlan.RoundedUp(At(Wed, "09:00"), start));
        Assert.Equal(At(Wed, "09:05"), DayPlan.RoundedUp(At(Wed, "09:01"), start));
        Assert.Equal(At(Wed, "09:10"), DayPlan.RoundedUp(At(Wed, "09:05").AddSeconds(1), start));
    }

    // Estimates and the Today header

    [Fact]
    public void EstimateFieldsAreBoundedAndOnlyWriteTheDuration()
    {
        Assert.True(Same(new JsonObject { ["duration_minutes"] = 90 }, DayPlan.EstimateFields(90)));
        Assert.Throws<PlannerFailure>(() => DayPlan.EstimateFields(0)); Assert.Throws<PlannerFailure>(() => DayPlan.EstimateFields(10081));
        Assert.Equal(new[] { 15, 30, 60, 120 }, DayPlan.Chips);
        Assert.Equal(new[] { "a" }, DayPlan.WithoutEstimate(new[] { Task("a"), Task("b", 5) }).Select(t => t.Id()).ToArray());
    }

    [Fact]
    public void HeaderPromptFollowsThePlannedStateAndWorkingHours()
    {
        var hours = new WorkingHours();
        var fresh = new DayPlanState(Wed); var planned = new DayPlanState(Wed) { PlannedIds = new() { "a" }, Planned = true }; var closed = new DayPlanState(Wed) { Planned = true, ShutDown = true };
        var morning = At(Wed, "08:30"); var afternoon = At(Wed, "15:00"); var evening = At(Wed, "17:30");
        Assert.Equal(DayPlanPrompt.Plan, DayPlan.Prompt(fresh, morning, hours, true, C));
        Assert.Null(DayPlan.Prompt(fresh, morning, hours, false, C));
        Assert.Equal(DayPlanPrompt.Planned, DayPlan.Prompt(planned, afternoon, hours, true, C));
        Assert.Equal(DayPlanPrompt.Shutdown, DayPlan.Prompt(planned, evening, hours, true, C));
        Assert.Null(DayPlan.Prompt(fresh, evening, hours, true, C));
        Assert.Equal(DayPlanPrompt.Shutdown, DayPlan.Prompt(fresh, evening, hours, true, C, completedToday: 1));
        Assert.NotEqual(DayPlanPrompt.Shutdown, DayPlan.Prompt(fresh, afternoon, hours, false, C, completedToday: 2));
        Assert.Equal(DayPlanPrompt.ShutDown, DayPlan.Prompt(closed, evening, hours, true, C));
        Assert.Equal(DayPlanPrompt.ShutDown, DayPlan.Prompt(closed, morning, hours, true, C));
        var saturday = PlannerClock.StartOfDay(Day("2026-11-14"), C);
        Assert.False(DayPlan.IsAfterWorkingHours(saturday.AddSeconds(17 * 3600), hours, C));
        Assert.True(DayPlan.IsAfterWorkingHours(saturday.AddSeconds(18 * 3600), hours, C));
        Assert.True(DayPlan.IsAfterWorkingHours(At(Wed, "17:00"), hours, C)); Assert.False(DayPlan.IsAfterWorkingHours(At(Wed, "16:59"), hours, C));
    }

    // Planned-today state

    [Fact]
    public void PlannedStateIsPerAccountAndExpiresWithTheDay()
    {
        var rows = new List<JsonObject>
        {
            Order("planning:day:2026-11-11", new[] { "a", "b", "a" }), Order("planning:shutdown:2026-11-10", new string[0]), Order("planning:day:2026-11-09", new[] { "x" }),
            Order("planning:day:2026-11-11", new[] { "other" }, "someone-else"), Order("planning:evening:2026-11-11", new[] { "e" }), Order("planning:day:not-a-day", new[] { "z" }),
        };
        var state = DayPlan.State(rows, Account, Wed);
        Assert.True(state.Planned); Assert.False(state.ShutDown); Assert.Equal(new[] { "a", "b" }, state.PlannedIds.ToArray());
        Assert.Equal(new[] { "planning:day:2026-11-09", "planning:shutdown:2026-11-10" }, state.ExpiredKeys.ToArray());
        var tomorrow = DayPlan.State(rows, Account, "2026-11-12");
        Assert.False(tomorrow.Planned); Assert.Empty(tomorrow.PlannedIds);
        Assert.False(DayPlan.State(rows, "", Wed).Planned);
        Assert.False(DayPlan.State(rows, "someone-else", "2026-11-10").Planned);
    }

    [Fact]
    public void MarkPlannedWritesOneRowCleansUpAndIsIdempotent()
    {
        var rows = new List<JsonObject> { Order("planning:day:2026-11-09", new[] { "x" }), Order("planning:shutdown:2026-11-09", new string[0]) };
        var changes = DayPlan.MarkPlanned(new[] { "a", "b", "a", "" }, rows, Account, Wed);
        Assert.Equal(new[] { "DELETE", "DELETE", "POST" }, changes.Select(c => c.Method).ToArray()); Assert.Equal("planning:day:2026-11-11", changes.Last().RecordId);
        Assert.True(Same(new JsonArray("a", "b"), changes.Last().Fields["ids"])); Assert.Equal(Account, changes.Last().Fields["user_id"]!.GetValue<string>());
        foreach (var change in changes) rows = ViewOrderKeys.Apply(rows, change);
        Assert.Equal(new[] { "planning:day:2026-11-11" }, rows.Select(r => r.Id()).ToArray());
        Assert.Empty(DayPlan.MarkPlanned(new[] { "a", "b" }, rows, Account, Wed));
        changes = DayPlan.MarkPlanned(new[] { "a", "b", "c" }, rows, Account, Wed);
        Assert.Equal(new[] { "PATCH" }, changes.Select(c => c.Method).ToArray());
        Assert.ThrowsAny<Exception>(() => DayPlan.MarkPlanned(new[] { "a" }, new List<JsonObject>(), "", Wed));
        Assert.ThrowsAny<Exception>(() => DayPlan.MarkPlanned(new[] { "a" }, new List<JsonObject> { Order("planning:day:2026-11-11", new string[0], "someone-else") }, Account, Wed));
    }

    [Fact]
    public void MarkShutdownIsAnEmptyMarkerThatDoesNotChangePlannedState()
    {
        var rows = new List<JsonObject> { Order("planning:day:2026-11-11", new[] { "a" }) };
        var changes = DayPlan.MarkShutdown(rows, Account, Wed);
        Assert.Equal(new[] { "planning:shutdown:2026-11-11" }, changes.Select(c => c.RecordId).ToArray()); Assert.True(Same(new JsonArray(), changes.First().Fields["ids"]));
        foreach (var change in changes) rows = ViewOrderKeys.Apply(rows, change);
        var state = DayPlan.State(rows, Account, Wed);
        Assert.True(state.Planned); Assert.True(state.ShutDown); Assert.Equal(new[] { "a" }, state.PlannedIds.ToArray());
        Assert.Empty(DayPlan.MarkShutdown(rows, Account, Wed));
    }

    [Fact]
    public void PlannedKeysNeverCollideWithEveningOrSomeday()
    {
        var state = Planning.State(new List<JsonObject> { Order("planning:day:2026-11-09", new[] { "a" }), Order("planning:shutdown:2026-11-09", new string[0]), Order("planning:evening:2026-11-11", new[] { "e" }), Order("planning:someday", new[] { "s" }) }, Account, Wed);
        Assert.Equal(new[] { "e" }, state.Evening.ToArray()); Assert.Equal(new[] { "s" }, state.Someday.ToArray()); Assert.Empty(state.ExpiredEveningKeys);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(DayPlan.PlannedKey("2026-11-11")) < Planning.MaxKeyBytes);
    }

    // Shutdown

    [Fact]
    public void CompletedTodayCountsRootTasksInTheLocalDay()
    {
        JsonObject Done(string id, string? stamp) { var t = Task(id); t["completed"] = true; if (stamp is not null) t["completed_at"] = stamp; return t; }
        var tasks = new List<JsonObject>
        {
            Done("a", "2026-11-11T08:00:00Z"), Done("b", "2026-11-11T22:59:59Z"), Done("midnight", "2026-11-11T23:00:00Z"), Done("early", "2026-11-10T22:59:59Z"), Done("nostamp", null),
            Done(LegacySubtaskIds.Reference(new[] { "p", "k1" }), "2026-11-11T09:00:00Z"), Task("open"),
        };
        Assert.Equal(2, DayPlan.CompletedCount(tasks, Day(Wed), C));
    }

    [Fact]
    public void ShutdownListsOpenWorkPlannedForTodayInOrder()
    {
        var done = Task("done"); done["completed"] = true;
        var tasks = new List<JsonObject> { Task("a"), done, Task("tomorrow", date: "2026-11-12"), Task("b"), Task("overdue", date: "2026-11-09"), Task("moved", date: "2026-11-12"), Task(LegacySubtaskIds.Reference(new[] { "p", "k1" })) };
        Assert.Equal(new[] { "a", "b" }, DayPlan.OpenForShutdown(tasks, new string[0], Wed, C).Select(t => t.Id()).ToArray());
        Assert.Equal(new[] { "a", "b", "overdue" }, DayPlan.OpenForShutdown(tasks, new[] { "overdue", "moved", "done" }, Wed, C).Select(t => t.Id()).ToArray());
    }

    [Fact]
    public void ClosingLineIsStablePerDayAndWarm()
    {
        Assert.Equal(DayPlan.ClosingLine(Wed), DayPlan.ClosingLine(Wed));
        Assert.Contains(DayPlan.ClosingLine("2026-11-12"), DayPlan.ClosingLines);
        Assert.True(Enumerable.Range(1, 28).Select(i => DayPlan.ClosingLine($"2026-11-{i:00}")).ToHashSet().Count > 1);
        Assert.DoesNotContain(DayPlan.ClosingLines, l => l.Contains('!'));
    }

    [Fact]
    public void StreakTextNeedsGoalsAndARunningStreak()
    {
        Assert.Equal("7-day streak", DayPlan.StreakText(true, 7));
        Assert.Equal("1-day streak", DayPlan.StreakText(true, 1));
        Assert.Null(DayPlan.StreakText(true, 0)); Assert.Null(DayPlan.StreakText(false, 7));
    }

    [Fact]
    public void UpcomingFoldsRunsOfEmptyDaysIntoOneLine()
    {
        var days = new List<(string, bool)> { ("2026-11-18", false), ("2026-11-19", true), ("2026-11-20", true), ("2026-11-21", true), ("2026-11-22", false), ("2026-11-23", true), ("2026-11-24", false) };
        Assert.Equal(new UpcomingDayRuns.Item[]
        {
            new UpcomingDayRuns.Day("2026-11-18"), new UpcomingDayRuns.Quiet("2026-11-19", "2026-11-21", 3), new UpcomingDayRuns.Day("2026-11-22"),
            new UpcomingDayRuns.Day("2026-11-23"), new UpcomingDayRuns.Day("2026-11-24"),
        }, UpcomingDayRuns.Collapse(days));
        Assert.Equal(new UpcomingDayRuns.Item[]
        {
            new UpcomingDayRuns.Day("2026-11-18"), new UpcomingDayRuns.Day("2026-11-19"), new UpcomingDayRuns.Quiet("2026-11-20", "2026-11-21", 2), new UpcomingDayRuns.Day("2026-11-22"),
            new UpcomingDayRuns.Day("2026-11-23"), new UpcomingDayRuns.Day("2026-11-24"),
        }, UpcomingDayRuns.Collapse(days, new HashSet<string> { "2026-11-19" }));
        var quiet = Enumerable.Range(0, 14).Select(i => ("d" + i, true)).ToList();
        Assert.Equal(new UpcomingDayRuns.Item[] { new UpcomingDayRuns.Quiet("d0", "d13", 14) }, UpcomingDayRuns.Collapse(quiet));
        Assert.Empty(UpcomingDayRuns.Collapse(new List<(string, bool)>()));
    }
}
