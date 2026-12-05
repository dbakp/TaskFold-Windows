using System.Text.Json.Nodes;
using static Taskfold.Core.Tests.LT;

namespace Taskfold.Core.Tests;

/// <summary>Port of PlannerTimelineTests.swift.</summary>
public class PlannerTimelineTests
{
    static readonly TimeZoneInfo C = Zone();
    static readonly DateOnly D = Day("2026-10-21");

    static JsonObject Task(string id, string time, int? minutes = null)
    {
        var row = new JsonObject { ["id"] = id, ["title"] = id, ["due_date"] = "2026-10-21", ["due_time"] = time };
        if (minutes is { } m) row["duration_minutes"] = m;
        return row;
    }

    static PlannerEvent Event(string id, int minute, int duration, bool allDay = false)
    {
        var start = PlannerClock.StartOfDay(D, C).AddSeconds(minute * 60.0);
        return new PlannerEvent(id, "synthetic-calendar", Title: id, Start: start, End: start.AddSeconds(duration * 60.0), AllDay: allDay);
    }

    [Fact]
    public void CalendarAndTasksShareCollisionLanesWithoutChangingRecordsOrCapacity()
    {
        var tasks = new[] { Task("design", "09:00", 60), Task("review", "09:30", 30) }; var events = new List<PlannerEvent> { Event("meeting", 540, 60) };
        var blocks = TaskPlanner.Blocks(tasks, D, C); var capacity = TaskPlanner.Capacity(tasks, events, D, new WorkingHours(), C);
        var result = PlannerTimelineItem.Layout(blocks, events, D, C);
        Assert.Equal(3, result.Count); Assert.Equal(3, result.Select(r => r.Lane).Distinct().Count()); Assert.All(result, r => Assert.Equal(3, r.LaneCount));
        Assert.Equal("task:design", result.First().Id);
        Assert.Equal(60, TaskPlanner.Capacity(tasks, events, D, new WorkingHours(), C).BusyMinutes);
        Assert.Equal(capacity, TaskPlanner.Capacity(tasks, events, D, new WorkingHours(), C));
        var rendered = result.Where(i => i.Block is not null).Select(i => i.Block!.Task).ToList();
        Assert.Equal(tasks.Length, rendered.Count);
        for (var i = 0; i < tasks.Length; i++) Assert.True(JsonNode.DeepEquals(tasks[i], rendered[i]));
    }

    [Fact]
    public void CalendarOverlapsReuseLanesAndIndependentLaterPlansStayFullWidth()
    {
        var result = PlannerTimelineItem.Layout(new List<PlannerBlock>(), new List<PlannerEvent> { Event("a", 540, 60), Event("b", 555, 15), Event("c", 585, 15), Event("later", 660, 60) }, D, C);
        Assert.Equal(new[] { 0, 1, 1, 0 }, result.Select(r => r.Lane).ToArray()); Assert.Equal(new[] { 2, 2, 2, 1 }, result.Select(r => r.LaneCount).ToArray());
        Assert.True(result[0].Width(300) >= 136); Assert.Equal(296, result.Last().Width(300));
        var reversed = PlannerTimelineItem.Layout(new List<PlannerBlock>(), new List<PlannerEvent> { Event("later", 660, 60), Event("c", 585, 15), Event("b", 555, 15), Event("a", 540, 60) }, D, C);
        Assert.Equal(reversed.Select(r => r.Id).ToArray(), result.Select(r => r.Id).ToArray());
    }

    [Fact]
    public void ShortMeetingsAndUnknownEstimatesKeepVisualTargetsWithoutInventingBusyTime()
    {
        var tasks = new[] { Task("anchor", "09:00") }; var events = new List<PlannerEvent> { Event("short", 540, 5), Event("next", 545, 5) };
        var result = PlannerTimelineItem.Layout(TaskPlanner.Blocks(tasks, D, C), events, D, C);
        Assert.All(result, r => { Assert.Equal(3, r.LaneCount); Assert.Equal(30, r.RenderLength); });
        var capacity = TaskPlanner.Capacity(tasks, events, D, new WorkingHours(), C);
        Assert.Equal(10, capacity.BusyMinutes); Assert.Equal(0, capacity.EstimatedMinutes); Assert.Equal(1, capacity.UnknownTasks);
    }

    [Fact]
    public void AllDayCalendarStaysOutsideTimedLanesAndStillCountsTowardCapacity()
    {
        var allDay = Event("offsite", 0, 1440, true); var task = Task("work", "09:00", 60);
        var result = PlannerTimelineItem.Layout(TaskPlanner.Blocks(new[] { task }, D, C), new List<PlannerEvent> { allDay }, D, C);
        Assert.Equal(new[] { "task:work" }, result.Select(r => r.Id).ToArray()); Assert.Equal(1, result.First().LaneCount);
        Assert.Equal(480, TaskPlanner.Capacity(new[] { task }, new List<PlannerEvent> { allDay }, D, new WorkingHours(), C).BusyMinutes);
    }

    [Fact]
    public void MidnightClippingInvalidEventsAndCrossKindIdentity()
    {
        var result = PlannerTimelineItem.Layout(TaskPlanner.Blocks(new[] { Task("same", "09:00", 30) }, D, C),
            new List<PlannerEvent> { Event("same", 540, 30), Event("carry", -60, 90), Event("ended", -60, 60), Event("tomorrow", 1440, 60), Event("invalid", 600, -5) }, D, C);
        Assert.Equal(new HashSet<string> { "task:same", "calendar:same", "calendar:carry" }, result.Select(r => r.Id).ToHashSet());
        Assert.Equal(0, result.First().Minute); Assert.Equal(30, result.First().Length);
    }

    [Fact]
    public void DSTFoldsKeepAbsolutePositionsAndDayBoundaries()
    {
        var day = Day("2026-10-25"); var first = Instant("2026-10-25T00:30:00Z"); var second = Instant("2026-10-25T01:30:00Z");
        var events = new[] { first, second }.Select((d, i) => new PlannerEvent(i.ToString(), "fixture", Start: d, End: d.AddSeconds(900))).ToList();
        var result = PlannerTimelineItem.Layout(new List<PlannerBlock>(), events, day, C);
        Assert.Equal(new double[] { 150, 210 }, result.Select(r => r.Minute).ToArray()); Assert.All(result, r => Assert.Equal(1, r.LaneCount));
    }

    [Fact]
    public void DenseVisualIntervalsNeverShareAColumnOrCollapseToUnreadableWidths()
    {
        var events = Enumerable.Range(0, 70).Select(i => Event(i.ToString(), 480 + (i * 17) % 180, 1 + (i * 23) % 120)).ToList();
        var result = PlannerTimelineItem.Layout(new List<PlannerBlock>(), events, D, C);
        for (var a = 0; a < result.Count; a++)
        {
            Assert.True(result[a].Width(280) >= 136);
            for (var b = a + 1; b < result.Count; b++)
                if (result[a].Minute < result[b].RenderEnd && result[a].RenderEnd > result[b].Minute) Assert.NotEqual(result[a].Lane, result[b].Lane);
        }
    }
}

/// <summary>Port of PlannerWallClockTests.swift.</summary>
public class PlannerWallClockTests
{
    static readonly TimeZoneInfo C = Zone();
    static DateTimeOffset At(string key, int hour, int minute, bool lastFold = false) => Civil.WallTime(Day(key), hour, minute, C, lastFold)!.Value;
    static JsonObject Task(string id, string key, string time, int? minutes = null)
    {
        var row = new JsonObject { ["id"] = id, ["title"] = id, ["due_date"] = key, ["due_time"] = time };
        if (minutes is { } m) row["duration_minutes"] = m;
        return row;
    }

    [Fact]
    public void OrdinaryDayWallMinuteMatchesElapsedMinute()
    {
        var key = "2026-11-18";
        Assert.Equal(86_400, PlannerClock.Bounds(Day(key), C).Duration);
        foreach (var (hour, minute) in new[] { (0, 0), (9, 0), (10, 15), (23, 45) })
            Assert.Equal(hour * 60 + minute, TaskPlanner.WallMinute(At(key, hour, minute), Day(key), C));
        Assert.Equal(615, TaskPlanner.Blocks(new[] { Task("a", key, "10:15", 60) }, Day(key), C).First().Minute);
    }

    [Fact]
    public void SpringForwardKeepsBlocksOnTheirHourLabels()
    {
        var key = "2026-03-29";
        Assert.Equal(23 * 3600, PlannerClock.Bounds(Day(key), C).Duration);
        Assert.Equal(90, TaskPlanner.WallMinute(At(key, 1, 30), Day(key), C));
        var blocks = TaskPlanner.Blocks(new[] { Task("standup", key, "10:00", 30), Task("late", key, "23:30", 30) }, Day(key), C);
        var standup = blocks.First(b => b.Id == "standup"); var late = blocks.First(b => b.Id == "late");
        Assert.Equal(540, standup.Minute);
        Assert.Equal(600, TaskPlanner.WallMinute(standup.ClippedStart, Day(key), C));
        Assert.Equal(1410, TaskPlanner.WallMinute(late.ClippedStart, Day(key), C));
        Assert.Equal(180, TaskPlanner.WallMinute(At(key, 2, 30), Day(key), C));
        var ev = new PlannerEvent("review", "c", Start: At(key, 14, 30), End: At(key, 15, 0));
        var item = PlannerTimelineItem.Layout(new List<PlannerBlock>(), new List<PlannerEvent> { ev }, Day(key), C).First();
        var start = PlannerClock.Bounds(Day(key), C).Start.AddSeconds(item.Minute * 60);
        Assert.Equal(810, item.Minute); Assert.Equal(870, TaskPlanner.WallMinute(start, Day(key), C));
    }

    [Fact]
    public void FallBackKeepsBlocksOnTheirHourLabels()
    {
        var key = "2026-10-25";
        Assert.Equal(25 * 3600, PlannerClock.Bounds(Day(key), C).Duration);
        var blocks = TaskPlanner.Blocks(new[] { Task("standup", key, "10:00", 30), Task("late", key, "23:30", 30) }, Day(key), C);
        var standup = blocks.First(b => b.Id == "standup"); var late = blocks.First(b => b.Id == "late");
        Assert.Equal(660, standup.Minute);
        Assert.Equal(600, TaskPlanner.WallMinute(standup.ClippedStart, Day(key), C));
        Assert.Equal(1410, TaskPlanner.WallMinute(late.ClippedStart, Day(key), C));
        var first = At(key, 2, 30); var second = At(key, 2, 30, lastFold: true);
        Assert.Equal(3600, (second - first).TotalSeconds);
        Assert.Equal(150, TaskPlanner.WallMinute(first, Day(key), C)); Assert.Equal(150, TaskPlanner.WallMinute(second, Day(key), C));
    }

    [Fact]
    public void WallMinuteIsClampedToTheDay()
    {
        foreach (var key in new[] { "2026-03-29", "2026-10-25", "2026-11-18" })
        {
            var b = PlannerClock.Bounds(Day(key), C);
            Assert.Equal(0, TaskPlanner.WallMinute(b.Start, Day(key), C));
            Assert.Equal(0, TaskPlanner.WallMinute(b.Start.AddSeconds(-3600), Day(key), C));
            Assert.Equal(1440, TaskPlanner.WallMinute(b.End, Day(key), C));
            Assert.Equal(1439, TaskPlanner.WallMinute(b.End.AddSeconds(-60), Day(key), C));
            Assert.Equal(1.5, TaskPlanner.WallMinute(b.Start.AddSeconds(90), Day(key), C));
        }
    }

    [Fact]
    public void EveryQuarterHourRoundTripsThroughWallTime()
    {
        foreach (var key in new[] { "2026-03-29", "2026-10-25", "2026-11-18" })
            for (var slot = 0; slot < 1440; slot += 15)
            {
                var date = At(key, slot / 60, slot % 60);
                var expected = key == "2026-03-29" && slot >= 120 && slot < 180 ? 180 : slot;
                Assert.True(expected == TaskPlanner.WallMinute(date, Day(key), C), $"{key} {slot}");
            }
    }
}

/// <summary>Port of PlannerLaneScalingTests.swift with the reference layout implementation.</summary>
public class PlannerLaneScalingTests
{
    static readonly TimeZoneInfo C = Zone();

    static List<PlannerEvent> Events(int count, DateOnly day, ulong seed, bool dense = false)
    {
        var state = seed;
        int Next() { unchecked { state = state * 6364136223846793005UL + 1442695040888963407UL; } return (int)((state >> 32) & 0x7fffffff); }
        var start = PlannerClock.StartOfDay(day, C);
        var result = new List<PlannerEvent>();
        for (var i = 0; i < count; i++)
        {
            var minute = dense ? 540 : Next() % 1800 - 180;
            var length = dense ? 300 : Next() % 300 + 1;
            result.Add(new PlannerEvent("event-" + i, "synthetic", Start: start.AddSeconds(minute * 60.0), End: start.AddSeconds((minute + length) * 60.0), AllDay: !dense && i % 29 == 0));
        }
        return result;
    }

    static void AssertSame(List<PlannerTimelineItem> actual, List<PlannerTimelineItem> expected)
    {
        Assert.Equal(expected.Select(i => i.Id).ToArray(), actual.Select(i => i.Id).ToArray());
        Assert.Equal(expected.Select(i => i.Minute).ToArray(), actual.Select(i => i.Minute).ToArray());
        Assert.Equal(expected.Select(i => i.Length).ToArray(), actual.Select(i => i.Length).ToArray());
        Assert.Equal(expected.Select(i => i.Lane).ToArray(), actual.Select(i => i.Lane).ToArray());
        Assert.Equal(expected.Select(i => i.LaneCount).ToArray(), actual.Select(i => i.LaneCount).ToArray());
        for (var i = 0; i < actual.Count; i++)
        {
            if (actual[i].Block is { } x && expected[i].Block is { } y) Assert.True(JsonNode.DeepEquals(x.Task, y.Task));
            else if (actual[i].Event is { } ex && expected[i].Event is { } ey) Assert.Equal(ex, ey);
            else Assert.Fail("Content changed");
        }
    }

    static List<PlannerTimelineItem> Reference(IReadOnlyList<PlannerBlock> blocks, IReadOnlyList<PlannerEvent> events, DateOnly day)
    {
        static int Order(PlannerTimelineItem i) => i.Block is not null ? 0 : 1;
        var bounds = PlannerClock.Bounds(day, C);
        var seen = new HashSet<string>();
        var raw = blocks.Select(b => new PlannerTimelineItem { Block = b, Minute = b.Minute, Length = b.Length }).ToList();
        foreach (var e in events)
        {
            if (e.AllDay || !(e.End > e.Start) || !(e.Start < bounds.End) || !(e.End > bounds.Start)) continue;
            var start = PlannerClock.Max(e.Start, bounds.Start); var end = PlannerClock.Min(e.End, bounds.End);
            raw.Add(new PlannerTimelineItem { Event = e, Minute = (start - bounds.Start).TotalSeconds / 60, Length = (end - start).TotalSeconds / 60 });
        }
        raw = raw.Where(i => seen.Add(i.Id)).OrderBy(i => i.Minute).ThenByDescending(i => i.RenderEnd).ThenBy(Order).ThenBy(i => i.Id, StringComparer.Ordinal).ToList();
        var result = new List<PlannerTimelineItem>(); var cluster = new List<PlannerTimelineItem>(); var ends = new List<double>(); var clusterEnd = double.NegativeInfinity;
        void Finish() { foreach (var item in cluster) { item.LaneCount = ends.Count; result.Add(item); } cluster = new(); ends = new(); clusterEnd = double.NegativeInfinity; }
        foreach (var item in raw)
        {
            if (item.Minute >= clusterEnd) Finish();
            var lane = ends.FindIndex(x => x <= item.Minute); if (lane < 0) lane = ends.Count;
            if (lane == ends.Count) ends.Add(item.RenderEnd); else ends[lane] = item.RenderEnd;
            item.Lane = lane; cluster.Add(item); clusterEnd = Math.Max(clusterEnd, item.RenderEnd);
        }
        Finish();
        return result;
    }

    [Fact]
    public void MatchesPriorLayoutAcrossMixedInputsAndClockChanges()
    {
        foreach (var date in new[] { "2026-10-21", "2026-10-25", "2026-03-29" })
        {
            var day = Day(date);
            for (var seed = 1; seed <= 80; seed++)
            {
                var input = Events(80, day, (ulong)seed); input.Add(input[3]);
                var rows = Enumerable.Range(0, 24).Select(i => new JsonObject
                {
                    ["id"] = "task-" + i, ["due_date"] = date, ["due_time"] = $"{(i * 7) % 24:00}:{(i * 13) % 60:00}",
                    ["duration_minutes"] = i % 3 == 0 ? null : (i * 23) % 240 + 1,
                }).ToList();
                var blocks = TaskPlanner.Blocks(rows, day, C);
                AssertSame(PlannerTimelineItem.Layout(blocks, input, day, C), Reference(blocks, input, day));
            }
        }
    }

    [Fact]
    public void ReusesLowestAvailableColumnRatherThanEarliestEndingColumn()
    {
        var day = Day("2026-10-21"); var start = PlannerClock.StartOfDay(day, C);
        var spans = new[] { (0, 300), (1, 100), (2, 50), (101, 30), (301, 30) };
        var input = spans.Select((s, i) => new PlannerEvent("e" + i, "synthetic", Start: start.AddSeconds(s.Item1 * 60.0), End: start.AddSeconds((s.Item1 + s.Item2) * 60.0))).ToList();
        var result = PlannerTimelineItem.Layout(new List<PlannerBlock>(), input, day, C);
        Assert.Equal(new[] { 0, 1, 2, 1, 0 }, result.Select(r => r.Lane).ToArray());
        Assert.Equal(new[] { 3, 3, 3, 3, 1 }, result.Select(r => r.LaneCount).ToArray());
        AssertSame(result, Reference(new List<PlannerBlock>(), input, day));
    }

    [Fact]
    public void DenseLayoutPreservesEveryColumn()
    {
        var day = Day("2026-10-21"); var input = Events(4096, day, 42, dense: true);
        var expected = Reference(new List<PlannerBlock>(), input, day);
        var result = PlannerTimelineItem.Layout(new List<PlannerBlock>(), input, day, C);
        AssertSame(result, expected);
        Assert.Equal(4096, result.Select(r => r.Lane).Distinct().Count()); Assert.All(result, r => Assert.Equal(4096, r.LaneCount));
    }
}
