using System.Text.Json.Nodes;
using static Taskfold.Core.Tests.LT;

namespace Taskfold.Core.Tests;

/// <summary>Port of PlannerTests.swift (pure parts). Skipped: Buddhist-calendar display test, TaskCache query half, EditHistory/Snapshot/WorkspaceBackup halves, NaN date, PlannerTaskSearchTests, DurableSnapshotReadCacheTests, timing diagnostics.</summary>
public class PlannerTests
{
    [Fact]
    public void SlotsUseActualDSTDayAndExposeBothRepeatedHours()
    {
        var c = Zone();
        Assert.Equal(92, TaskPlanner.Slots(Day("2026-03-29"), c).Count);
        var fall = TaskPlanner.Slots(Day("2026-10-25"), c);
        Assert.Equal(100, fall.Count);
        Assert.Equal(2, fall.Count(s => { var k = PlannerClock.Clock(s, c); return k.Hour == 2 && k.Minute == 30; }));
        Assert.Empty(TaskPlanner.Slots(Day("2026-10-05"), 0, c));
    }

    [Fact]
    public void StoredISODateDoesNotChangeWithDisplayCalendar()
    {
        var c = Zone();
        var date = Day("2026-10-05");
        Assert.Equal("2026-10-05", TaskPlanner.DayKey(date));
        var fields = TaskPlanner.Fields(new JsonObject(), PlannerClock.StartOfDay(date, c), c);
        Assert.Equal("2026-10-05", fields["due_date"]!.GetValue<string>());
    }

    [Fact]
    public void OverlapLanesReuseSpaceAndNeverAssignUnknownEstimates()
    {
        var c = Zone(); var date = Day("2026-10-05");
        var blocks = TaskPlanner.Blocks(new[] { Task("a", "09:00", 60), Task("b", "09:30", 30), Task("c", "10:00", 25), Task("unknown", "11:00") }, date, c);
        Assert.Equal(new[] { 2, 2, 1, 1 }, blocks.Select(b => b.LaneCount).ToArray());
        Assert.Equal(new[] { 0, 1, 0, 0 }, blocks.Select(b => b.Lane).ToArray());
        Assert.Null(blocks.Last().End); Assert.Equal(0, blocks.Last().Length);
        var capacity = TaskPlanner.Capacity(blocks.Select(b => b.Task).ToList(), new List<PlannerEvent>(), date, new WorkingHours(), c);
        Assert.Equal(115, capacity.EstimatedMinutes); Assert.Equal(1, capacity.UnknownTasks);
    }

    [Fact]
    public void CarryOverClipsAtMidnightAndCompletedWorkIsExcluded()
    {
        var c = Zone(); var date = Day("2026-10-06");
        var done = Task("done", "09:00", 60, "2026-10-06"); done["completed"] = true;
        var blocks = TaskPlanner.Blocks(new[] { Task("carry", "23:30", 90), Task("anchor", "23:30"), done }, date, c);
        Assert.Equal(new[] { "carry" }, blocks.Select(b => b.Id).ToArray());
        Assert.Equal(0, blocks[0].Minute); Assert.Equal(60, blocks[0].Length);
    }

    [Fact]
    public void WorkingHoursValidateAndBusyIntervalsAreUnioned()
    {
        var c = Zone(); var date = Day("2026-10-05"); var hours = new WorkingHours();
        Assert.Equal(hours, WorkingHours.FromDocument(hours.Document()));
        Assert.Null(hours.Interval(Day("2026-10-04"), c));
        JsonNode[] bad =
        {
            new JsonObject(),
            new JsonObject { ["version"] = 1, ["start"] = 540, ["end"] = 500, ["days"] = new JsonArray() },
            new JsonObject { ["version"] = 1, ["start"] = 540, ["end"] = 1020, ["days"] = new JsonArray(8) },
        };
        foreach (var doc in bad) Assert.ThrowsAny<Exception>(() => WorkingHours.FromDocument(doc));
        var nine = TaskPlanning.Start(Task("a", "09:00"), c)!.Value;
        var intervals = new[]
        {
            new PlanInterval(nine.AddSeconds(-3600), nine.AddSeconds(3600)),
            new PlanInterval(nine, nine.AddSeconds(7200)),
            new PlanInterval(nine, nine.AddSeconds(3600)),
        };
        Assert.Equal(120, TaskPlanner.UnionMinutes(intervals, hours.Interval(date, c)!.Value));
        var allDay = Task("loose", "", 25);
        Assert.Equal(25, TaskPlanner.Capacity(new[] { allDay }, new List<PlannerEvent>(), date, hours, c).EstimatedMinutes);
        var full = new WorkingHours(0, 1440, new[] { 1 });
        Assert.Equal(23 * 3600, full.Interval(Day("2026-03-29"), c)!.Value.Duration);
        Assert.Equal(25 * 3600, full.Interval(Day("2026-10-25"), c)!.Value.Duration);
    }

    [Fact]
    public void FixedSchedulingTravelAndDateDropPreserveVisibleClockAndDeadline()
    {
        var source = Zone(); var local = Zone("America/New_York");
        var t = Task("a", "09:00", 25);
        var instant = TaskPlanning.Start(t, source)!.Value;
        t = Merge(t, TaskPlanner.Fields(t, instant, local, null, source.Id));
        Assert.Equal("2026-10-05", TaskPlanner.PlannedDay(t, local));
        var changes = TaskPlanner.DayFields(t, "2026-10-06", local);
        t = Merge(t, changes);
        Assert.Equal(3, PlannerClock.Clock(TaskPlanning.Start(t, local)!.Value, local).Hour);
        Assert.Equal("2026-10-30", t.StrOr("deadline_date")); Assert.Equal(25, Row.DurationMinutes(t));
        Assert.False(changes.ContainsKey("deadline_date")); Assert.False(changes.ContainsKey("duration_minutes"));
    }

    [Fact]
    public void FloatingSecondFoldRequiresExplicitFixedTime()
    {
        var c = Zone(); var t = Task("a", "02:30", null, "2026-10-25");
        var first = Instant("2026-10-25T00:30:00Z"); var second = Instant("2026-10-25T01:30:00Z");
        TaskPlanner.Fields(t, first, c);
        Assert.Throws<PlannerFailure>(() => TaskPlanner.Fields(t, second, c));
        var fields = TaskPlanner.Fields(t, second, c, null, c.Id);
        Assert.Equal("2026-10-25T01:30:00Z", fields["scheduled_at"]!.GetValue<string>());
        Assert.Null(TaskPlanner.ResizedMinutes(t, 15));
        Assert.Equal(1, TaskPlanner.ResizedMinutes(Task("known", "09:00", 5), -15));
    }

    [Fact]
    public void LocalDayQueriesAndDropsAgreeAfterTravelAcrossMidnight()
    {
        var c = Zone("America/New_York");
        var t = Task("fixed", "00:30", 25, "2026-10-06");
        t["time_zone"] = "Europe/Copenhagen"; t["scheduled_at"] = "2026-10-05T22:30:00Z";
        Assert.Equal("2026-10-05", TaskPlanner.PlannedDay(t, c));
        Assert.Equal(5, TaskPlanner.DayDate(t, c)!.Value.Day);
        Assert.Equal("18:30", TaskPlanner.ClockValue(t, c));
        Assert.NotEmpty(TaskPlanner.ZoneLabel(t, c));
        var changes = DayPlacement.Changes(t, "2026-10-07", new List<string>(), null, c);
        Assert.Equal(2, changes.Count);
        var moved = TaskAfter(changes, t);
        Assert.Equal("2026-10-07", TaskPlanner.PlannedDay(moved, c));
        Assert.Equal(18, PlannerClock.Clock(TaskPlanning.Start(moved, c)!.Value, c).Hour);
        Assert.Equal("2026-10-08", moved.StrOr("due_date"));
    }

    [Fact]
    public void DateDropRepairsMissingSpringClockTimeWithoutInventingEstimate()
    {
        var c = Zone(); var t = Task("float", "02:30", null, "2026-03-28");
        var fields = TaskPlanner.DayFields(t, "2026-03-29", c);
        Assert.Equal("2026-03-29", fields["due_date"]!.GetValue<string>()); Assert.Equal("03:30", fields["due_time"]!.GetValue<string>());
        Assert.False(fields.ContainsKey("duration_minutes")); Assert.False(fields.ContainsKey("deadline_date"));
        Assert.True(Same(TaskPlanner.DayFields(t, "2026-03-30", c), new JsonObject { ["due_date"] = "2026-03-30" }));
    }

    [Fact]
    public void ConflictEndpointsAndOneCommitUndoPreserveIndependentFields()
    {
        var c = Zone(); var a = Task("a", "09:00", 60); var b = Task("b", "10:00", 25); var point = Task("point", "09:30");
        var start = TaskPlanning.Start(a, c)!.Value;
        Assert.Equal(new[] { "point" }, TaskPlanner.Conflicts(a, start, 60, new[] { a, b, point }, new List<PlannerEvent>(), c).ToArray());
        var fields = TaskPlanner.Fields(a, start.AddSeconds(900), c, 45);
        var changed = Merge(a, fields);
        Assert.Equal(45, Row.DurationMinutes(changed));
        // Undo restores the original row: the edit's before image keeps the independent fields.
        var edit = RowEdit.Patch(a, fields);
        Assert.Equal("09:00", edit.Before!.StrOr("due_time")); Assert.Equal("2026-10-30", edit.Before!.StrOr("deadline_date"));
    }

    [Fact]
    public void WorkingHoursEditPreservesExtensions()
    {
        var document = new WorkingHours().Document();
        var extension = new JsonObject { ["breaks"] = new JsonArray(720, 780), ["zone"] = "Europe/Copenhagen" };
        document["future_options"] = extension.DeepClone();
        var changed = new WorkingHours(480, 960, new[] { 1, 3, 5 }).Replacing(document);
        Assert.True(Same(extension, changed["future_options"]));
        Assert.Equal(new WorkingHours(480, 960, new[] { 1, 3, 5 }), WorkingHours.FromDocument(changed));
    }

    [Fact]
    public void WorkingHoursNeverReplaceUnsupportedOrMalformedDocuments()
    {
        JsonNode[] docs =
        {
            new JsonObject { ["version"] = 2, ["future"] = "preserve" }, new JsonObject { ["version"] = 1, ["start"] = 540 },
            JsonValue.Create("invalid")!, new JsonArray(),
        };
        foreach (var d in docs)
        {
            Assert.False(WorkingHours.Editable(d));
            Assert.ThrowsAny<Exception>(() => new WorkingHours().Replacing(d));
        }
        Assert.True(Same(new WorkingHours().Replacing(null), new WorkingHours().Document()));
        Assert.ThrowsAny<Exception>(() => new WorkingHours(1020, 540).Replacing(new WorkingHours().Document()));
    }

    [Theory]
    [InlineData("")] [InlineData("2026-10-10")] [InlineData("2026-10-12")] [InlineData("2026-10-13")] [InlineData("2026-10-20")]
    public void NotificationTomorrowPlansUndatedAndFutureWorkOnActualTomorrow(string originalDay)
    {
        var c = Zone(); var now = Start("2026-10-12", c).AddSeconds(12 * 3600);
        var original = Task("notification", "", 45, originalDay);
        original["description"] = "Keep the independent notes";
        original["reminder_specs"] = new JsonArray(new JsonObject { ["kind"] = "absolute", ["at"] = "2026-10-12T10:00:00Z" });
        var fields = TaskPlanner.TomorrowFields(original, now, c);
        var moved = Merge(original, fields);
        Assert.Equal("2026-10-13", moved.StrOr("due_date"));
        foreach (var key in new[] { "id", "title", "description", "duration_minutes", "deadline_date", "reminder_specs", "completed", "due_time" })
            Assert.True(Same(moved[key], original[key]), key + " from " + originalDay);
        if (originalDay == "2026-10-13") Assert.Empty(fields);
    }

    [Fact]
    public void NotificationTomorrowUsesCalendarDayAcrossDSTAndKeepsFixedLocalClock()
    {
        var c = Zone(); var now = Start("2026-03-28", c).AddSeconds(23 * 3600);
        var floating = Task("floating", "02:30", null, "2026-04-10");
        var spring = TaskPlanner.TomorrowFields(floating, now, c);
        Assert.Equal("2026-03-29", spring["due_date"]!.GetValue<string>());
        Assert.Equal("03:30", spring["due_time"]!.GetValue<string>());
        var travel = Zone("America/New_York");
        var fixedTask = Task("fixed", "00:30", null, "2026-10-20");
        fixedTask["time_zone"] = "Europe/Copenhagen"; fixedTask["scheduled_at"] = "2026-10-19T22:30:00Z";
        var localNow = Start("2026-10-12", travel).AddSeconds(22 * 3600);
        var moved = Merge(fixedTask, TaskPlanner.TomorrowFields(fixedTask, localNow, travel));
        Assert.Equal("2026-10-13", TaskPlanner.PlannedDay(moved, travel));
        Assert.Equal("18:30", TaskPlanner.ClockValue(moved, travel));
        Assert.Equal("Europe/Copenhagen", moved.StrOr("time_zone"));
        Assert.Equal(fixedTask.StrOr("deadline_date"), moved.StrOr("deadline_date"));
    }
}

/// <summary>Port of TaskRowPlanningReadTests.</summary>
public class TaskRowPlanningReadTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_794_266_100);

    static JsonObject Task(string day = "2026-11-09", string time = "09:30", string zone = "UTC", string instant = "2026-11-09T09:30:00Z") => new()
    {
        ["id"] = "row", ["title"] = "Keep this title", ["due_date"] = day, ["due_time"] = time, ["time_zone"] = zone, ["scheduled_at"] = instant,
        ["completed"] = false, ["deadline_date"] = "2026-11-08",
    };

    static void AssertOriginalReads(JsonObject task, TimeZoneInfo zone, DateTimeOffset now, bool compact = false)
    {
        var read = new TaskRowPlanningRead(task, zone, now, compact);
        var day = TaskPlanner.DayDate(task, zone); var today = Civil.Today(now, zone);
        var overdue = Row.MayComplete(task) && !Row.Completed(task) && day is { } d && d < today;
        Assert.Equal(day, read.Day); Assert.Equal(TaskPlanner.ClockValue(task, zone), read.Clock); Assert.Equal(TaskPlanner.ZoneLabel(task, zone), read.Zone);
        Assert.Equal(overdue, read.Overdue);
        Assert.Equal(TaskPlanner.PlannedDay(task, zone) == TaskPlanner.DayKey(now, zone), read.DueToday);
        Assert.Equal(day is not null && (!compact || overdue || task.StrOr("due_time").Length > 0 || Row.FlagOf(task["is_recurring"])), read.ShowsDate);
        Assert.Equal(Civil.Parse(task.StrOr("deadline_date")), read.Deadline);
        Assert.Equal(!Row.Completed(task) && read.Deadline is { } dl && dl < today, read.DeadlineOverdue);
    }

    [Fact]
    public void FloatingAndMissingDatesKeepTheirOriginalClockFallback()
    {
        foreach (var day in new[] { "", "2026-11-09", "not a date", "2026-02-30", "2026-11-09T12:00:00Z" })
            foreach (var time in new[] { "", "9:0", "09:30", "bad clock" })
                AssertOriginalReads(Task(day, time, "", "ignored"), LT.Zone("UTC"), Now, true);
    }

    [Fact]
    public void FixedTimeCrossesDisplayedDayAndKeepsZoneAbbreviation()
    {
        var row = Task("2026-11-09", "23:30", "America/New_York", "2026-11-10T04:30:00Z");
        foreach (var z in new[] { "Europe/Copenhagen", "Pacific/Auckland", "America/Los_Angeles" }) AssertOriginalReads(row, LT.Zone(z), Now);
        var cph = LT.Zone("Europe/Copenhagen");
        var read = new TaskRowPlanningRead(row, cph, Now);
        Assert.Equal("2026-11-10", Civil.Key(read.Day!.Value)); Assert.Equal("05:30", read.Clock);
    }

    [Fact]
    public void InvalidZoneClockOrSavedInstantUsesTheSameSafeFallback()
    {
        foreach (var row in new[] { Task(zone: "Unknown/Zone"), Task(time: "29:99"), Task(instant: ""), Task(instant: "invalid"), Task(instant: "2026-11-08T09:30:00Z") })
            AssertOriginalReads(row, LT.Zone("Europe/Copenhagen"), Now);
    }

    [Fact]
    public void SavedDSTFoldAndHalfHourGapUseExistingPlanningRules()
    {
        foreach (var row in new[] { Task("2026-10-25", "02:30", "Europe/Copenhagen", "2026-10-25T01:30:00Z"), Task("2026-10-04", "02:15", "Australia/Lord_Howe", "") })
            foreach (var z in new[] { "UTC", "Europe/Copenhagen", "Australia/Lord_Howe" }) AssertOriginalReads(row, LT.Zone(z), Now);
    }

    [Fact]
    public void CompletionHeadingRecurrenceAndCompactFlagsStayConsistent()
    {
        var c = LT.Zone("UTC"); var today = LT.Start("2026-11-09", c);
        foreach (var completed in new[] { false, true })
            foreach (var kind in new JsonNode?[] { null, true, "future" })
                foreach (var compact in new[] { false, true })
                {
                    var row = Task("2026-11-08", "", "", ""); row["completed"] = completed; row["is_heading"] = kind?.DeepClone();
                    AssertOriginalReads(row, c, today, compact);
                    row["is_recurring"] = true; AssertOriginalReads(row, c, today, compact);
                }
    }

    [Fact]
    public void NewRecordClockAndZoneAreReadFreshWithoutMutatingSource()
    {
        var c = LT.Zone("UTC");
        var row = Task(); row["description"] = "Café é";
        var before = row.Clone();
        var first = new TaskRowPlanningRead(row, c, Now);
        var tomorrow = new TaskRowPlanningRead(row, c, LT.Start("2026-11-10", c));
        Assert.NotEqual(first.Overdue, tomorrow.Overdue);
        var edited = row.Clone(); edited["due_time"] = "14:45"; edited["scheduled_at"] = null;
        var changed = new TaskRowPlanningRead(edited, c, Now);
        Assert.Equal("14:45", changed.Clock); Assert.NotEqual(first.Clock, changed.Clock);
        var travel = new TaskRowPlanningRead(row, LT.Zone("America/New_York"), Now);
        Assert.NotEqual(first.Clock, travel.Clock);
        Assert.True(JsonNode.DeepEquals(before, row));
    }

    [Fact]
    public void RepeatedRowDateWorkloadMatchesSingleRead()
    {
        var c = LT.Zone("Europe/Copenhagen");
        for (var n = 0; n < 40; n++)
        {
            var row = Task(); row["id"] = "row-" + n;
            var legacy = (TaskPlanner.DayDate(row, c) is null ? 0 : 1) + TaskPlanner.ClockValue(row, c).Length + TaskPlanner.ZoneLabel(row, c).Length;
            var read = new TaskRowPlanningRead(row, c, Now);
            Assert.Equal(legacy, (read.Day is null ? 0 : 1) + read.Clock.Length + read.Zone.Length);
        }
    }
}

/// <summary>Port of PlannerDayReadingTests.</summary>
public class PlannerDayReadingTests
{
    static JsonObject Task(string id, string day, string time = "", int? minutes = 25)
    {
        var o = new JsonObject { ["id"] = id, ["title"] = id, ["due_date"] = day, ["due_time"] = time, ["opaque"] = new JsonObject { ["future"] = "é" } };
        if (minutes is { } m) o["duration_minutes"] = m;
        return o;
    }

    static void AssertBlocks(List<PlannerBlock> l, List<PlannerBlock> r)
    {
        Assert.Equal(l.Count, r.Count);
        for (var i = 0; i < l.Count; i++)
        {
            Assert.True(JsonNode.DeepEquals(l[i].Task, r[i].Task));
            Assert.Equal((l[i].Start, l[i].End, l[i].Minute, l[i].Length, l[i].Lane, l[i].LaneCount), (r[i].Start, r[i].End, r[i].Minute, r[i].Length, r[i].Lane, r[i].LaneCount));
        }
    }

    [Fact]
    public void DisplayKeepsCapacityLanesCarryOverAndDSTParity()
    {
        foreach (var zid in new[] { "Europe/Copenhagen", "America/New_York", "Asia/Tokyo" })
        {
            var c = LT.Zone(zid);
            foreach (var date in new[] { "2026-03-29", "2026-10-25", "2026-10-05" })
            {
                var day = LT.Day(date); var start = PlannerClock.StartOfDay(day, c); var prior = Civil.AddDays(day, -1)!.Value;
                var done = Task("done", date, "09:00"); done["completed"] = true;
                var rows = new List<JsonObject>
                {
                    Task("loose", date), Task("unknown", date, "10:00", null), Task("a", date, "09:00", 90), Task("b", date, "09:30", 60),
                    Task("carry", TaskPlanner.DayKey(prior), "23:30", 90), done,
                };
                var work = new PlannerProductiveWork(rows); var bounds = PlannerClock.Bounds(day, c);
                var events = new List<PlannerEvent>
                {
                    new("meeting", "c", Start: start.AddSeconds(9 * 3600), End: start.AddSeconds(10 * 3600)),
                    new("holiday", "c", Start: bounds.Start, End: bounds.End, AllDay: true),
                };
                var hours = new WorkingHours(weekdays: Enumerable.Range(1, 7));
                var result = new PlannerDayReading(work, events, day, hours, c);
                AssertBlocks(result.Blocks, TaskPlanner.Blocks(work.Presentation, day, c));
                Assert.Equal(new[] { "loose" }, result.AllDay.Select(t => t.Id()).ToArray());
                Assert.Equal(result.Capacity, TaskPlanner.Capacity(work.Presentation, events, day, hours, c, work));
                Assert.Equal(PlannerTimelineItem.Layout(result.Blocks, events, day, c).Select(i => i.Id).ToArray(), result.Timeline.Select(i => i.Id).ToArray());
                Assert.Equal(new[] { "holiday" }, result.AllDayEvents.Select(e => e.Id).ToArray());
                Assert.Equal(new[] { "meeting" }, result.TimedEvents.Select(e => e.Id).ToArray());
                Assert.Equal((int)(bounds.Duration / 3600), result.Ticks.Count);
                Assert.Equal(result.Timeline.Count == 0 ? 1 : result.Timeline.Max(i => i.LaneCount), result.LaneCount);
            }
        }
    }

    [Fact]
    public void AgendaKeepsSameTasksCapacityAndInitialPositionWithoutGraphicalLayout()
    {
        var c = LT.Zone(); var day = LT.Day("2026-10-05");
        var work = new PlannerProductiveWork(new[] { Task("early", "2026-10-05", "07:00"), Task("loose", "2026-10-05") });
        var graph = new PlannerDayReading(work, new List<PlannerEvent>(), day, new WorkingHours(), c);
        var agenda = new PlannerDayReading(work, new List<PlannerEvent>(), day, new WorkingHours(), c, includeTimeline: false);
        AssertBlocks(graph.Blocks, agenda.Blocks); Assert.Equal(graph.Capacity, agenda.Capacity);
        Assert.Equal(graph.AllDay.Select(t => t.Id()), agenda.AllDay.Select(t => t.Id())); Assert.Equal(6, agenda.InitialHourIndex);
        Assert.Equal(graph.InitialHourIndex, agenda.InitialHourIndex); Assert.Empty(agenda.Timeline);
    }

    [Fact]
    public void NewRenderReadsMovedCompletedTasksEventsDayZoneAndHoursImmediately()
    {
        var c = LT.Zone(); var day = LT.Day("2026-10-05"); var start = PlannerClock.StartOfDay(day, c);
        var row = Task("move", "2026-10-05", "09:00", 60);
        var old = new PlannerDayReading(new PlannerProductiveWork(new[] { row }), new List<PlannerEvent>(), day, new WorkingHours(), c);
        var edited = row.Clone(); edited["due_time"] = "11:00"; edited["duration_minutes"] = 90;
        var ev = new PlannerEvent("fresh", "c", Start: start.AddSeconds(11 * 3600), End: start.AddSeconds(12 * 3600));
        var next = new PlannerDayReading(new PlannerProductiveWork(new[] { edited }), new List<PlannerEvent> { ev }, day, new WorkingHours(600, 900), c);
        Assert.NotEqual(old.Blocks.First().Start, next.Blocks.First().Start); Assert.Equal(90, next.Capacity.EstimatedMinutes);
        Assert.Equal(300, next.Capacity.WorkingMinutes); Assert.Equal(new[] { "fresh" }, next.TimedEvents.Select(e => e.Id).ToArray());
        Assert.Equal(60, old.Capacity.EstimatedMinutes); Assert.Equal("09:00", old.Blocks.First().Task.StrOr("due_time"));
        edited["completed"] = true;
        var completed = new PlannerDayReading(new PlannerProductiveWork(new[] { edited }), new List<PlannerEvent>(), day, null, c);
        Assert.Empty(completed.Blocks); Assert.Equal(0, completed.Capacity.EstimatedMinutes); Assert.Equal(0, completed.Capacity.WorkingMinutes);
        var tomorrow = new PlannerDayReading(new PlannerProductiveWork(new[] { edited }), new List<PlannerEvent>(), Civil.AddDays(day, 1)!.Value, new WorkingHours(), LT.Zone("America/New_York"));
        Assert.Empty(tomorrow.Blocks); Assert.Empty(tomorrow.AllDay);
    }
}
