using System.Text.Json.Nodes;
using static Taskfold.Core.Tests.LT;

namespace Taskfold.Core.Tests;

/// <summary>Port of TaskDayGroupsReadTests.swift. Skipped: Buddhist/Japanese display calendars (a TimeZoneInfo has no calendar), the 9007199254740993 big-number payload, timing.</summary>
public class TaskDayGroupsReadTests
{
    const string Today = "2026-11-07";

    static JsonObject Row_(string id, string day, bool done = false) => new() { ["id"] = id, ["title"] = "Task " + id, ["due_date"] = day, ["completed"] = done, ["priority"] = 4 };

    static JsonObject Timed(string id, string day = "2026-11-07", string instant = "2026-11-07T23:30:00Z")
    {
        var r = Row_(id, day); r["due_time"] = "23:30"; r["time_zone"] = "UTC"; r["scheduled_at"] = instant; return r;
    }

    static void ExactRows(IReadOnlyList<JsonObject> a, IReadOnlyList<JsonObject> b)
    {
        Assert.Equal(a.Count, b.Count);
        for (var i = 0; i < a.Count; i++) Assert.True(JsonNode.DeepEquals(a[i], b[i]));
    }

    static List<(string, List<JsonObject>)> Legacy(List<JsonObject> rows, List<string> horizon, TimeZoneInfo c)
    {
        var overdue = rows.Where(r => !Row.Completed(r) && TaskPlanner.PlannedDay(r, c).Length > 0 && string.CompareOrdinal(TaskPlanner.PlannedDay(r, c), Today) < 0).ToList();
        var future = rows.Where(r => string.CompareOrdinal(TaskPlanner.PlannedDay(r, c), Today) >= 0).ToList();
        var days = future.Select(r => TaskPlanner.PlannedDay(r, c)).Union(horizon).OrderBy(d => d, StringComparer.Ordinal).ToList();
        var result = new List<(string, List<JsonObject>)> { ("Overdue", overdue) };
        result.AddRange(days.Select(d => (d, future.Where(r => TaskPlanner.PlannedDay(r, c) == d).ToList())));
        return result;
    }

    static void AssertLegacy(List<JsonObject> rows, TimeZoneInfo c, List<string>? horizon = null)
    {
        horizon ??= new() { "2026-11-07", "2026-11-08" };
        var expected = Legacy(rows, horizon, c); var read = new TaskDayGroupsRead(rows, Today, c);
        var actual = new List<(string, List<JsonObject>)> { ("Overdue", read.Overdue) };
        actual.AddRange(read.UpcomingDays(horizon).Select(d => (d, read.RowsByDay.GetValueOrDefault(d) ?? new List<JsonObject>())));
        Assert.Equal(expected.Select(e => e.Item1).ToArray(), actual.Select(a => a.Item1).ToArray());
        for (var i = 0; i < actual.Count; i++) ExactRows(actual[i].Item2, expected[i].Item2);
        ExactRows(read.RowsByDay.GetValueOrDefault(Today) ?? new(), rows.Where(r => TaskPlanner.PlannedDay(r, c) == Today).ToList());
    }

    [Fact]
    public void MixedOpenCompletedMissingAndUnusualDaysKeepPreviousSections()
    {
        var rows = new List<JsonObject> { Row_("a", "2026-11-05"), Row_("b", Today), Row_("c", "2026-11-04", true), Row_("d", ""), Row_("e", "2026-11-08", true), Row_("f", "unknown"), Row_("g", Today, true) };
        AssertLegacy(rows, Zone("UTC"));
        var read = new TaskDayGroupsRead(rows, Today, Zone("UTC"));
        Assert.Equal(new[] { "a" }, read.Overdue.Select(t => t.Id()).ToArray()); Assert.Equal(new[] { "b", "g" }, read.RowsByDay[Today].Select(t => t.Id()).ToArray());
    }

    [Fact]
    public void OverdueOrderStaysGlobalWhileDayRowsKeepSuppliedOrderAndDuplicateIDs()
    {
        var rows = new List<JsonObject> { Row_("dup", "2026-11-06"), Row_("middle", "2026-11-01"), Row_("dup", "2026-11-06"), Row_("future-a", Today), Row_("future-b", Today) };
        AssertLegacy(rows, Zone("UTC"));
        var read = new TaskDayGroupsRead(rows, Today, Zone("UTC"));
        ExactRows(read.Overdue, rows.Take(3).ToList());
        Assert.Equal(new[] { "future-a", "future-b" }, read.RowsByDay[Today].Select(t => t.Id()).ToArray());
    }

    [Fact]
    public void EmptyHorizonDaysAndFarFutureWorkRemainVisible()
    {
        var horizon = Enumerable.Range(7, 14).Select(d => $"2026-11-{d:00}").ToList();
        var rows = new List<JsonObject> { Row_("later", "2099-01-01") };
        AssertLegacy(rows, Zone("UTC"), horizon);
        Assert.Equal(horizon.Append("2099-01-01").ToArray(), new TaskDayGroupsRead(rows, Today, Zone("UTC")).UpcomingDays(horizon).ToArray());
        Assert.Equal(horizon.ToArray(), new TaskDayGroupsRead(new List<JsonObject>(), Today, Zone("UTC")).UpcomingDays(horizon).ToArray());
    }

    [Fact]
    public void TravelDSTUseTheExistingPlanningContract()
    {
        var rows = new List<JsonObject> { Timed("midnight"), Timed("fold", "2026-10-25", "2026-10-25T01:30:00Z"), Timed("gap", "2026-10-04", "2026-10-04T15:30:00Z") };
        foreach (var z in new[] { "UTC", "Europe/Copenhagen", "America/New_York", "Australia/Lord_Howe" }) AssertLegacy(rows, Zone(z));
        Assert.Single(new TaskDayGroupsRead(new List<JsonObject> { rows[0] }, Today, Zone("Europe/Copenhagen")).RowsByDay["2026-11-08"]);
    }

    [Fact]
    public void UnsupportedFixedFieldsAndFloatingDaysKeepExistingFallback()
    {
        var badZone = Timed("zone"); badZone["time_zone"] = "unknown";
        var badInstant = Timed("instant"); badInstant["scheduled_at"] = "invalid";
        var badClock = Timed("clock"); badClock["due_time"] = "32:90";
        AssertLegacy(new List<JsonObject> { badZone, badInstant, badClock, Row_("floating", "2026-11-08") }, Zone("Europe/Copenhagen"));
    }

    [Fact]
    public void HeadingsAndIndependentChildrenArePreservedWithoutNewCountingRules()
    {
        var heading = Row_("heading", "2026-11-06"); heading["is_heading"] = true;
        var child = Row_("subtask:root/child", Today); child["description"] = "Keep notes"; child["future"] = 9007199254740993L;
        var rows = new List<JsonObject> { heading, child }; AssertLegacy(rows, Zone("UTC"));
        var read = new TaskDayGroupsRead(rows, Today, Zone("UTC")); Assert.Equal(new[] { "heading" }, read.Overdue.Select(t => t.Id()).ToArray());
        ExactRows(read.RowsByDay[Today], new List<JsonObject> { child });
    }

    [Fact]
    public void FreshSourceClockAndZoneReadsDoNotMutatePriorValues()
    {
        var rows = new List<JsonObject> { Timed("a"), Row_("b", "2026-11-06") };
        var original = rows.Select(r => r.Clone()).ToList(); var old = new TaskDayGroupsRead(rows, Today, Zone("UTC"));
        rows[0] = rows[0].Clone(); rows[0]["due_date"] = "2026-11-10"; rows[0]["scheduled_at"] = null; rows[0]["title"] = "Edited";
        var edited = new TaskDayGroupsRead(rows, Today, Zone("UTC"));
        Assert.True(edited.RowsByDay.ContainsKey("2026-11-10")); ExactRows(old.RowsByDay[Today], new List<JsonObject> { original[0] });
        Assert.Equal(2, new TaskDayGroupsRead(original, "2026-11-08", Zone("UTC")).Overdue.Count);
        ExactRows(new TaskDayGroupsRead(original, Today, Zone("UTC")).RowsByDay[Today], old.RowsByDay[Today]);
    }

    [Fact]
    public void ManualPriorityOrderRemainsAnIndependentPerDayRead()
    {
        var a = Row_("a", Today); var b = Row_("b", Today); var c = Row_("c", Today); a["priority"] = 1; b["priority"] = 2; c["priority"] = 1;
        var read = new TaskDayGroupsRead(new List<JsonObject> { a, b, c }, Today, Zone("UTC")); var ids = new List<string> { "b", "c", "a" };
        ExactRows(DayPlacement.Arranged(read.RowsByDay[Today], ids), DayPlacement.Arranged(new List<JsonObject> { a, b, c }, ids));
        Assert.Equal(new[] { "c", "a", "b" }, DayPlacement.Arranged(read.RowsByDay[Today], ids).Select(t => t.Id()).ToArray());
    }
}

/// <summary>Port of TaskPlannedDayReadTests.swift (resolution counts included).</summary>
public class TaskPlannedDayReadTests
{
    static JsonObject Row_(string id = "a", string date = "2026-11-08", string time = "09:30", string zone = "UTC", string instant = "") => new()
    {
        ["id"] = id, ["due_date"] = date, ["due_time"] = time, ["time_zone"] = zone, ["scheduled_at"] = instant,
    };

    [Fact]
    public void EveryPlanningInputDistinguishesResolutionAndOtherFieldsStayCurrent()
    {
        var c = Zone("Europe/Copenhagen"); var read = new TaskPlannedDayRead(c);
        var original = Row_();
        Assert.Equal(TaskPlanner.PlannedDay(original, c), read.Day(original));
        var edited = original.Clone(); edited["title"] = "Latest title"; edited["completed"] = true; edited["id"] = "different"; edited["description"] = "Current full text";
        Assert.Equal(read.Day(original), read.Day(edited)); Assert.Equal(1, read.ResolutionCount);
        foreach (var (key, value) in new[] { ("due_date", "2026-11-09"), ("due_time", "23:30"), ("time_zone", "America/New_York"), ("scheduled_at", "2026-11-08T09:30:00Z") })
        {
            var r = original.Clone(); r[key] = value;
            Assert.Equal(TaskPlanner.PlannedDay(r, c), read.Day(r));
        }
        Assert.Equal(5, read.ResolutionCount);
    }

    [Fact]
    public void TravelFoldGapMalformedAndFloatingSchedulesMatchIndependentResolver()
    {
        var rows = new List<JsonObject>
        {
            Row_(), Row_(date: "2026-10-25", time: "02:30", zone: "Europe/Copenhagen", instant: "2026-10-25T01:30:00Z"),
            Row_(date: "2026-10-04", time: "02:15", zone: "Australia/Lord_Howe"), Row_(date: "2011-12-30", zone: "Pacific/Apia"), Row_(date: "invalid"),
            Row_(time: "invalid"), Row_(zone: "invalid"), Row_(date: "2026-11-08T00:00:00Z", time: "", zone: ""), Row_(date: "", time: "", zone: ""),
            Row_(time: "23:30", instant: "2026-11-08T23:30:00Z"), Row_(instant: "not an instant"),
        };
        foreach (var z in new[] { "UTC", "Europe/Copenhagen", "America/New_York", "Pacific/Auckland" })
        {
            var c = Zone(z); var read = new TaskPlannedDayRead(c);
            foreach (var r in rows.Concat(Enumerable.Reverse(rows))) Assert.Equal(TaskPlanner.PlannedDay(r, c), read.Day(r));
            Assert.Equal(rows.Count, read.ResolutionCount);
        }
    }

    [Fact]
    public void NewOperationCannotReuseAnotherZoneOrEditedSchedule()
    {
        var r = Row_(time: "23:30", instant: "2026-11-08T23:30:00Z");
        var first = new TaskPlannedDayRead(Zone("Europe/Copenhagen")); var second = new TaskPlannedDayRead(Zone("America/New_York"));
        Assert.Equal("2026-11-09", first.Day(r)); Assert.Equal("2026-11-08", second.Day(r));
        var edited = r.Clone(); edited["due_date"] = "2026-11-10"; edited["scheduled_at"] = null;
        Assert.Equal("2026-11-11", first.Day(edited));
        Assert.Equal(2, first.ResolutionCount); Assert.Equal(1, second.ResolutionCount);
    }

    [Fact]
    public void GroupedRowsKeepCurrentPayloadDuplicatesCompletionAndOrder()
    {
        var a = Row_("duplicate"); a["title"] = "First"; a["future"] = 9007199254740993L;
        var b = a.Clone(); b["title"] = "Second"; b["completed"] = true;
        var rows = new List<JsonObject> { a, Row_("before", date: "2026-11-07"), b, Row_("undated", date: "", time: "", zone: "") };
        var c = Zone("Europe/Copenhagen"); var today = "2026-11-08";
        var expected = new Dictionary<string, List<JsonObject>>(); var overdue = new List<JsonObject>();
        foreach (var r in rows)
        {
            var day = TaskPlanner.PlannedDay(r, c);
            if (!expected.TryGetValue(day, out var l)) expected[day] = l = new(); l.Add(r);
            if (!Row.Completed(r) && day.Length > 0 && string.CompareOrdinal(day, today) < 0) overdue.Add(r);
        }
        var result = new TaskDayGroupsRead(rows, today, c);
        Assert.Equal(expected.Keys.ToHashSet(), result.RowsByDay.Keys.ToHashSet());
        foreach (var (day, values) in expected)
        {
            Assert.Equal(values.Count, result.RowsByDay[day].Count);
            for (var i = 0; i < values.Count; i++) Assert.True(JsonNode.DeepEquals(values[i], result.RowsByDay[day][i]));
        }
        Assert.Equal(overdue.Count, result.Overdue.Count);
    }

    [Fact]
    public void RepeatedScheduleWorkloadResolvesDistinctSchedulesOnly()
    {
        var c = Zone("Europe/Copenhagen");
        var rows = Enumerable.Range(0, 500).Select(i => Row_("r" + i, date: $"2026-11-{8 + i % 14:00}")).ToList();
        var read = new TaskPlannedDayRead(c);
        Assert.Equal(rows.Select(r => TaskPlanner.PlannedDay(r, c)).ToArray(), rows.Select(r => read.Day(r)).ToArray());
        Assert.Equal(14, read.ResolutionCount);
    }
}
