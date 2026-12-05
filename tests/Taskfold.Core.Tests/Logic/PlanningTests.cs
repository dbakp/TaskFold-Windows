using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Taskfold.Core.Tests.LT;

namespace Taskfold.Core.Tests;

/// <summary>Port of DayOrderPreparationTests.swift (the first two tests; the third is an opt-in timing report).</summary>
public class DayOrderPreparationTests
{
    /// <summary>Frozen pre-change ordering: manual rank first, then stable priority bands.</summary>
    static List<JsonObject> Legacy(IReadOnlyList<JsonObject> rows, IReadOnlyList<string> ids)
        => DayPlacement.Ordered(rows, ids).Select((r, i) => (r, i)).OrderBy(x => Row.Priority(x.r)).ThenBy(x => x.i).Select(x => x.r).ToList();

    static JsonObject Row_(string id, JsonNode? priority, int marker) => new()
    {
        ["id"] = id, ["priority"] = priority, ["title"] = $"Task {marker}", ["future"] = new JsonObject { ["position"] = marker },
        ["subtasks"] = new JsonArray(new JsonObject { ["id"] = $"child-{marker}", ["title"] = "Keep exact child" }),
    };

    static void SameRows(IReadOnlyList<JsonObject> a, IReadOnlyList<JsonObject> b)
    {
        Assert.Equal(a.Count, b.Count);
        for (var i = 0; i < a.Count; i++) Assert.True(JsonNode.DeepEquals(a[i], b[i]), $"row {i}");
    }

    [Fact]
    public void PriorityBandsManualAnchorsAndStableDuplicateRows()
    {
        var rows = new List<JsonObject> { Row_("a", 3, 0), Row_("b", 1, 1), Row_("a", 3, 2), Row_("c", 1, 3), Row_("", 4, 4) };
        var ids = new List<string> { "a", "missing", "c", "a", "b" };
        var result = DayPlacement.Arranged(rows, ids);
        Assert.Equal(new[] { "Task 3", "Task 1", "Task 0", "Task 2", "Task 4" }, result.Select(r => Row.Title(r)).ToArray());
        SameRows(result, Legacy(rows, ids));
    }

    [Fact]
    public void MixedMalformedValuesAndMutationSequencesKeepEveryExactRow()
    {
        JsonNode?[] priorities = { null, -3, 0, 1, 4, 99, "2", new JsonObject { ["future"] = true } };
        var names = new[] { "same", "", "Café", "Café" };
        var rows = Enumerable.Range(0, 192).Select(i => Row_(i % 5 == 4 ? "task-" + i : names[i % 5], priorities[i % priorities.Length]?.DeepClone(), i)).ToList();
        for (var pass = 0; pass < 36; pass++)
        {
            var ids = pass % 3 == 0 ? new List<string>() : new List<string> { "deleted", "same", "Café", "", "same", "task-7", "Café" };
            var actual = DayPlacement.Arranged(rows, ids);
            SameRows(actual, Legacy(rows, ids)); Assert.Equal(rows.Count, actual.Count);
            switch (pass % 6)
            {
                case 0: rows.Reverse(); break;
                case 1: rows[pass % rows.Count]["priority"] = priorities[(pass + 1) % priorities.Length]?.DeepClone(); break;
                case 2: rows[pass % rows.Count]["title"] = "Edited " + pass; break;
                case 3: rows.RemoveAt(pass % rows.Count); break;
                case 4: rows.Add(Row_("new-" + pass, 2, pass + 1000)); break;
                default: rows = rows.Select(r => r.Clone()).ToList(); break;
            }
        }
        Assert.Empty(DayPlacement.Arranged(new List<JsonObject>(), new List<string> { "stale" }));
    }
}

/// <summary>Port of the pure parts of PlanningTests.swift (DueReminder, Snapshot encoding and QuickEntry parts are skipped).</summary>
public class PlanningScheduleTests
{
    static JsonObject Fixed(string instant = "2026-10-25T01:30:00Z") => new()
    {
        ["id"] = "task", ["due_date"] = "2026-10-25", ["due_time"] = "02:30", ["time_zone"] = "Europe/Copenhagen", ["scheduled_at"] = instant,
        ["deadline_date"] = "2026-10-30", ["duration_minutes"] = 25,
    };

    [Fact]
    public void BothDSTFoldsRetainTheirExactInstantAcrossTravel()
    {
        foreach (var time in new[] { "2026-10-25T00:30:00Z", "2026-10-25T01:30:00Z" })
            Assert.Equal(Instant(time), TaskPlanning.Start(Fixed(time), Zone("America/New_York")));
    }

    [Fact]
    public void FloatingTimeStaysAtNineInEachCalendar()
    {
        var task = new JsonObject { ["due_date"] = "2026-10-05", ["due_time"] = "09:00" };
        var cph = Zone(); var ny = Zone("America/New_York");
        Assert.Equal(9, PlannerClock.Clock(TaskPlanning.Start(task, cph)!.Value, cph).Hour);
        Assert.Equal(9, PlannerClock.Clock(TaskPlanning.Start(task, ny)!.Value, ny).Hour);
        Assert.NotEqual(TaskPlanning.Start(task, cph), TaskPlanning.Start(task, ny));
    }

    [Fact]
    public void RescheduleRebuildsInstantAndLeavesDeadlineAndDurationAlone()
    {
        var task = Fixed();
        var changes = TaskPlanning.Fields(new JsonObject { ["due_date"] = "2026-10-26" }, task, Zone("America/New_York"));
        Assert.Equal("2026-10-26T01:30:00Z", changes["scheduled_at"]!.GetValue<string>());
        Assert.False(changes.ContainsKey("deadline_date")); Assert.False(changes.ContainsKey("duration_minutes"));
        Assert.Equal("2026-10-30", Merge(task, changes).StrOr("deadline_date"));
    }

    [Fact]
    public void NewRecurringOccurrenceClearsOneOffDeadlineAndKeepsEstimate()
    {
        var next = TaskPlanning.NextOccurrence(Fixed(), Day("2026-10-26"), Zone("UTC"));
        Assert.Null(next["deadline_date"]); Assert.Equal(25, Row.DurationMinutes(next));
        Assert.Equal("2026-10-26T01:30:00Z", next.StrOr("scheduled_at"));
    }

    [Fact]
    public void LegacyRowsAndNegativeEstimatesReadSafely()
    {
        var old = new JsonObject { ["id"] = "old", ["title"] = "Legacy", ["due_date"] = null };
        Assert.Null(Row.Deadline(old)); Assert.Null(Row.DurationMinutes(old));
        Assert.Null(Row.DurationMinutes(new JsonObject { ["duration_minutes"] = -10 }));
    }
}

/// <summary>Port of EveningSomedayTests.swift. Skipped: the Quick Add token tests and the widget payload test (QuickEntry and WidgetProjection are not part of the C# logic); a regex test covers the shared token patterns.</summary>
public class EveningSomedayTests
{
    const string Account = "owner";
    static readonly TimeZoneInfo C = Zone();

    static JsonObject Task(string id, string? due = null, bool completed = false, string created = "2026-10-01T09:00:00Z", params (string, JsonNode?)[] extra)
    {
        var row = new JsonObject
        {
            ["id"] = id, ["user_id"] = Account, ["title"] = "Task " + id, ["description"] = "", ["completed"] = completed, ["completion_version"] = 0, ["task_generation"] = "g",
            ["priority"] = 4, ["project_id"] = null, ["due_date"] = due, ["created_at"] = created, ["labels"] = new JsonArray(), ["comments"] = new JsonArray(),
            ["attachments"] = new JsonArray(), ["reminders"] = new JsonArray(), ["is_recurring"] = false,
        };
        foreach (var (k, v) in extra) row[k] = v;
        return row;
    }

    static JsonObject Order(string key, string[] ids, string user = "owner", params (string, JsonNode?)[] extra)
    {
        var o = new JsonObject { ["id"] = key, ["user_id"] = user, ["ids"] = new JsonArray(ids.Select(i => (JsonNode)i).ToArray()) };
        foreach (var (k, v) in extra) o[k] = v;
        return o;
    }

    /// <summary>Applies edits to a (tasks, view_orders) pair like Snapshot.apply.</summary>
    sealed class Store
    {
        public List<JsonObject> Tasks; public List<JsonObject> Rows;
        public Store(List<JsonObject> tasks, List<JsonObject>? rows = null) { Tasks = tasks; Rows = rows ?? new(); }
        public void Apply(IEnumerable<RowEdit> edits)
        {
            foreach (var e in edits)
            {
                if (e.Table == "view_orders") Rows = ViewOrderKeys.Apply(Rows, e);
                else Tasks = Tasks.Select(t => t.Id() == e.RecordId ? Merge(t, e.Fields) : t).ToList();
            }
        }
        public string[]? Ids(string key) => Rows.FirstOrDefault(r => r.Id() == key)?.Arr("ids")?.Select(n => n!.GetValue<string>()).ToArray();
    }

    static DateTimeOffset At(string iso) => Instant(iso);

    // Expiry and zones

    [Fact]
    public void EveningIsValidOnlyForItsDayAndExpiresAtMidnight()
    {
        var rows = new List<JsonObject> { Order("planning:evening:2026-10-07", new[] { "a", "b" }) };
        var lastSecond = Planning.Day(At("2026-10-07T21:59:59Z"), C); var midnight = Planning.Day(At("2026-10-07T22:00:00Z"), C);
        Assert.Equal("2026-10-07", lastSecond); Assert.Equal("2026-10-08", midnight);
        Assert.Equal(new[] { "a", "b" }, Planning.State(rows, Account, lastSecond).Evening.ToArray());
        var next = Planning.State(rows, Account, midnight);
        Assert.Empty(next.Evening); Assert.Equal(new[] { "planning:evening:2026-10-07" }, next.ExpiredEveningKeys.ToArray());
    }

    [Fact]
    public void ExpiredEveningTaskShowsInTodayOrOverdueAsUsualWithNoRescheduling()
    {
        var state = Planning.State(new List<JsonObject> { Order("planning:evening:2026-10-07", new[] { "a" }) }, Account, "2026-10-08");
        var rows = new List<JsonObject> { Task("a", "2026-10-07"), Task("b", "2026-10-08") };
        var split = Planning.Partition(rows, state, C);
        Assert.Equal(new[] { "a", "b" }, split.Regular.Select(t => t.Id()).ToArray()); Assert.Empty(split.Evening);
        Assert.Equal("2026-10-07", rows[0].StrOr("due_date"));
    }

    [Fact]
    public void DayFollowsTheCalendarZoneForTheSameInstant()
    {
        var instant = At("2026-10-07T12:30:00Z");
        Assert.Equal("2026-10-08", Planning.Day(instant, Zone("Pacific/Auckland")));
        Assert.Equal("2026-10-07", Planning.Day(instant, Zone("America/Los_Angeles")));
        var rows = new List<JsonObject> { Order("planning:evening:2026-10-08", new[] { "a" }) };
        Assert.Equal(new[] { "a" }, Planning.State(rows, Account, Planning.Day(instant, Zone("Pacific/Auckland"))).Evening.ToArray());
        Assert.Empty(Planning.State(rows, Account, Planning.Day(instant, Zone("America/Los_Angeles"))).Evening);
    }

    [Fact]
    public void DaylightSavingDaysRolloverOnTheCivilDay()
    {
        Assert.Equal("2026-03-28", Planning.Day(At("2026-03-28T22:59:59Z"), C));
        Assert.Equal("2026-03-29", Planning.Day(At("2026-03-28T23:00:00Z"), C));
        Assert.Equal("2026-03-29", Planning.Day(At("2026-03-29T21:59:59Z"), C));
        Assert.Equal("2026-03-30", Planning.Day(At("2026-03-29T22:00:00Z"), C));
        Assert.Equal("2026-10-25", Planning.Day(At("2026-10-25T22:59:59Z"), C));
        Assert.Equal("2026-10-26", Planning.Day(At("2026-10-25T23:00:00Z"), C));
    }

    [Fact]
    public void WritingRemovesExpiredRowsButKeepsUnknownAndForeignKeys()
    {
        var rows = new List<JsonObject>
        {
            Order("planning:evening:2026-10-06", new[] { "x" }), Order("planning:evening:2026-10-07", new[] { "a" }, "someone-else"), Order("planning:future-thing", new[] { "q" }),
            Order("planning:evening:not-a-day", new[] { "z" }), Order("planning:evening:2026-10-08", new[] { "a" }),
        };
        var changes = Planning.MoveToEvening(new[] { "a" }, new List<JsonObject> { Task("a", "2026-10-08") }, rows, Account, "2026-10-08", C);
        Assert.Equal(new[] { "planning:evening:2026-10-06" }, changes.Where(c => c.Method == "DELETE").Select(c => c.RecordId).ToArray());
        Assert.DoesNotContain(changes, c => new[] { "planning:future-thing", "planning:evening:not-a-day", "planning:evening:2026-10-07" }.Contains(c.RecordId));
    }

    // Moving, ordering, pruning

    [Fact]
    public void MovingToEveningKeepsTheDueDateAndOrdersManually()
    {
        var tasks = new List<JsonObject> { Task("a", "2026-10-08"), Task("b", "2026-10-07"), Task("c", "2026-10-08") };
        var store = new Store(tasks);
        store.Apply(Planning.MoveToEvening(new[] { "a", "b" }, tasks, new List<JsonObject>(), Account, "2026-10-08", C));
        Assert.Equal(new[] { "a", "b" }, store.Ids("planning:evening:2026-10-08"));
        store.Apply(Planning.MoveToEvening(new[] { "c" }, tasks, store.Rows, Account, "2026-10-08", C, before: "a"));
        Assert.Equal(new[] { "c", "a", "b" }, store.Ids("planning:evening:2026-10-08"));
        store.Apply(Planning.ReorderEvening(new[] { "b", "c", "a" }, tasks, store.Rows, Account, "2026-10-08", C));
        Assert.Equal(new[] { "b", "c", "a" }, store.Ids("planning:evening:2026-10-08"));
        Assert.Equal(new[] { "2026-10-08", "2026-10-07", "2026-10-08" }, store.Tasks.Select(t => t.StrOr("due_date")).ToArray());
        var state = Planning.State(store.Rows, Account, "2026-10-08");
        var split = Planning.Partition(tasks, state, C);
        Assert.Equal(new[] { "b", "c", "a" }, split.Evening.Select(t => t.Id()).ToArray()); Assert.Empty(split.Regular);
    }

    [Fact]
    public void OnlyOpenTasksDueTodayOrEarlierQualifyForEvening()
    {
        var reference = LegacySubtaskIds.Reference(new[] { "a", "k" });
        var tasks = new List<JsonObject>
        {
            Task("future", "2026-10-09"), Task("undated"), Task("done", "2026-10-08", true), Task("heading", "2026-10-08", extra: ("is_heading", true)), Task(reference, "2026-10-08"),
        };
        foreach (var id in new[] { "future", "undated", "done", "heading", reference })
            Assert.ThrowsAny<Exception>(() => Planning.MoveToEvening(new[] { id }, tasks, new List<JsonObject>(), Account, "2026-10-08", C));
    }

    [Fact]
    public void PruningDropsDeletedCompletedRescheduledAndDuplicateIDs()
    {
        var state = new PlanningState("2026-10-08") { Evening = new() { "a", "gone", "done", "later", "a" }, Someday = new() { "s", "dated", "gone" } };
        var tasks = new List<JsonObject> { Task("a", "2026-10-08"), Task("done", "2026-10-08", true), Task("later", "2026-10-12"), Task("s"), Task("dated", "2026-10-09") };
        Assert.Equal(new[] { "a" }, Planning.Pruned(PlanningSlot.Evening, state.Evening, tasks, state, C).ToArray());
        Assert.Equal(new[] { "s" }, Planning.Pruned(PlanningSlot.Someday, state.Someday, tasks, state, C).ToArray());
    }

    [Fact]
    public void WritesPersistThePrunedList()
    {
        var rows = new List<JsonObject> { Order("planning:evening:2026-10-08", new[] { "gone", "a" }) };
        var tasks = new List<JsonObject> { Task("a", "2026-10-08"), Task("b", "2026-10-08") };
        var changes = Planning.MoveToEvening(new[] { "b" }, tasks, rows, Account, "2026-10-08", C);
        Assert.True(Same(new JsonArray("a", "b"), changes.Last().Fields["ids"])); Assert.Equal("PATCH", changes.Last().Method);
    }

    // Someday

    [Fact]
    public void MoveToSomedayClearsTheScheduleFilesTheTaskAndDropsEvening()
    {
        var tasks = new List<JsonObject> { Task("a", "2026-10-08", extra: ("due_time", "09:00")), Task("b", "2026-10-08") };
        var rows = new List<JsonObject> { Order("planning:evening:2026-10-08", new[] { "a", "b" }) };
        var store = new Store(tasks, rows);
        store.Apply(Planning.MoveToSomeday(new[] { "a" }, tasks, rows, Account, "2026-10-08", C));
        var moved = store.Tasks.First(t => t.Id() == "a");
        Assert.Null(moved["due_date"]); Assert.Null(moved["due_time"]);
        Assert.Equal(new[] { "a" }, store.Ids("planning:someday")); Assert.Equal(new[] { "b" }, store.Ids("planning:evening:2026-10-08"));
        var state = Planning.State(store.Rows, Account, "2026-10-08");
        Assert.Equal(new[] { "a" }, Planning.SomedayTasks(store.Tasks, state, C).Select(t => t.Id()).ToArray());
        Assert.True(Planning.Hides(moved, state.Someday.ToHashSet()));
        Assert.False(Planning.Hides(store.Tasks.First(t => t.Id() == "b"), state.Someday.ToHashSet()));
    }

    [Fact]
    public void NewestSomedayFirstAndRepeatingTasksStayScheduled()
    {
        var tasks = new List<JsonObject> { Task("a", "2026-10-08"), Task("b"), Task("r", "2026-10-08", extra: ("is_recurring", true)) };
        var rows = new List<JsonObject> { Order("planning:someday", new[] { "b" }) };
        var changes = Planning.MoveToSomeday(new[] { "a", "r" }, tasks, rows, Account, "2026-10-08", C);
        Assert.True(Same(new JsonArray("a", "b"), changes.Last().Fields["ids"]));
        Assert.DoesNotContain(changes, c => c.RecordId == "r");
        Assert.ThrowsAny<Exception>(() => Planning.MoveToSomeday(new[] { "r" }, tasks, rows, Account, "2026-10-08", C));
    }

    [Fact]
    public void SchedulingAnywhereReleasesSomedayEvenWithoutCleanup()
    {
        var state = new PlanningState("2026-10-08") { Someday = new() { "a", "b" } };
        var tasks = new List<JsonObject> { Task("a", "2026-10-20"), Task("b") };
        Assert.Equal(new[] { "b" }, Planning.SomedayTasks(tasks, state, C).Select(t => t.Id()).ToArray());
        Assert.False(Planning.Hides(tasks[0], state.Someday.ToHashSet()));
        Assert.Empty(Planning.SomedayTasks(new List<JsonObject> { Task("b", completed: true) }, state, C));
    }

    [Fact]
    public void RemovalAfterSchedulingWritesThePrunedList()
    {
        var tasks = new List<JsonObject> { Task("a"), Task("b") };
        var rows = new List<JsonObject> { Order("planning:someday", new[] { "a", "b" }) };
        var changes = Planning.RemoveFromSomeday(new[] { "a" }, tasks, rows, Account, "2026-10-08", C);
        Assert.True(Same(new JsonArray("b"), changes.First().Fields["ids"]));
        Assert.Empty(Planning.RemoveFromSomeday(new[] { "zzz" }, tasks, rows, Account, "2026-10-08", C));
    }

    [Fact]
    public void CompletedEveningTasksStillCountAsCompletedWork()
    {
        var state = new PlanningState("2026-10-08") { Evening = new() { "a" } };
        var row = Task("a", "2026-10-08"); row["completed"] = true;
        Assert.False(Planning.IsEvening(row, state, C)); Assert.True(Row.Completed(row));
    }

    // Review

    [Fact]
    public void ReviewIsWeeklyAndOnlyForItemsOlderThanThirtyDays()
    {
        var now = At("2026-11-11T10:00:00Z");
        var old = Task("old", created: "2026-09-01T09:00:00Z"); var fresh = Task("fresh", created: "2026-11-01T09:00:00Z");
        Assert.Equal(new[] { "old" }, Planning.Review(new[] { old, fresh }, now, null, C)!.StaleIds.ToArray());
        Assert.Null(Planning.Review(new[] { fresh }, now, null, C));
        Assert.Null(Planning.Review(new[] { old }, now, At("2026-11-06T10:00:00Z"), C));
        Assert.NotNull(Planning.Review(new[] { old }, now, At("2026-11-04T09:59:00Z"), C));
        Assert.Equal("1 idea has been here for over a month.", Planning.Review(new[] { old }, now, null, C)!.Message);
    }

    // Limits

    [Fact]
    public void ThreeHundredSomedayTasksFitInOneRow()
    {
        var tasks = Enumerable.Range(0, 300).Select(_ => Task(Guid.NewGuid().ToString(), created: "2026-01-01T00:00:00Z")).ToList();
        var store = new Store(tasks);
        for (var chunk = 0; chunk < 300; chunk += 50)
            store.Apply(Planning.MoveToSomeday(tasks.Skip(chunk).Take(50).Select(t => t.Id()).ToList(), store.Tasks, store.Rows, Account, "2026-10-08", C));
        Assert.Equal(300, store.Ids("planning:someday")!.Length);
        var bytes = System.Text.Encoding.UTF8.GetByteCount(store.Rows.First(r => r.Id() == "planning:someday")["ids"]!.ToJsonString());
        Assert.True(bytes < 16 * 1024); Assert.True(bytes > 4096);
    }

    [Fact]
    public void AListBeyondTheServerLimitIsRefusedNotTruncated()
    {
        var many = Enumerable.Range(0, Planning.MaxIds).Select(i => "id" + i).ToArray();
        var tasks = new List<JsonObject> { Task("new", "2026-10-08") }; tasks.AddRange(many.Select(i => Task(i)));
        var rows = new List<JsonObject> { Order("planning:someday", many) };
        var error = Assert.ThrowsAny<Exception>(() => Planning.MoveToSomeday(new[] { "new" }, tasks, rows, Account, "2026-10-08", C));
        Assert.Contains("Someday is full", error.Message);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Planning.SomedayKey) <= Planning.MaxKeyBytes);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Planning.EveningKey("2026-10-08")) <= Planning.MaxKeyBytes);
    }

    // Compatibility

    [Fact]
    public void EditsCarryOnlyTheOrderColumnsAndPreserveUnknownRowFields()
    {
        var rows = new List<JsonObject> { Order("planning:someday", new[] { "b" }, "owner", ("future_field", "keep"), ("updated_at", "2026-10-07T00:00:00Z")) };
        var tasks = new List<JsonObject> { Task("a", "2026-10-08"), Task("b") };
        var changes = Planning.MoveToSomeday(new[] { "a" }, tasks, rows, Account, "2026-10-08", C);
        var list = changes.Last();
        Assert.Equal(new HashSet<string> { "id", "user_id", "ids" }, list.Fields.Select(k => k.Key).ToHashSet()); Assert.Equal("view_orders", list.Table);
        var store = new Store(tasks, rows); store.Apply(changes);
        var row = store.Rows.First(r => r.Id() == "planning:someday");
        Assert.Equal("keep", row.StrOr("future_field")); Assert.Equal("2026-10-07T00:00:00Z", row.StrOr("updated_at"));
        Assert.Equal(new[] { "a", "b" }, store.Ids("planning:someday"));
    }

    [Fact]
    public void OlderClientAndMalformedDocumentsReadSafely()
    {
        var rows = new List<JsonObject>
        {
            new() { ["id"] = "planning:someday", ["user_id"] = Account, ["ids"] = new JsonArray("a", 5, null, "a", "", "b") },
            new() { ["id"] = "planning:evening:2026-10-08", ["user_id"] = Account, ["ids"] = "oops" },
            new() { ["id"] = "planning:other", ["user_id"] = Account },
        };
        var state = Planning.State(rows, Account, "2026-10-08");
        Assert.Equal(new[] { "a", "b" }, state.Someday.ToArray()); Assert.Empty(state.Evening);
        Assert.Empty(Planning.State(rows, "other", "2026-10-08").Someday);
        Assert.Equal(new PlanningState("2026-10-08"), Planning.State(new List<JsonObject>(), Account, "2026-10-08"));
    }

    [Fact]
    public void AnotherAccountsRowIsNeverOverwritten()
    {
        var rows = new List<JsonObject> { Order("planning:someday", new[] { "x" }, "someone-else") };
        Assert.ThrowsAny<Exception>(() => Planning.MoveToSomeday(new[] { "a" }, new List<JsonObject> { Task("a", "2026-10-08") }, rows, Account, "2026-10-08", C));
        Assert.ThrowsAny<Exception>(() => Planning.MoveToSomeday(new[] { "a" }, new List<JsonObject> { Task("a", "2026-10-08") }, new List<JsonObject>(), "", "2026-10-08", C));
    }

    [Fact]
    public void NewTaskIsFiledInTheSameCommitAsItsCreation()
    {
        var created = Task("n", "2026-10-08");
        var evening = Planning.FilingNewTask(created, PlanningSlot.Evening, new List<JsonObject>(), new List<JsonObject>(), Account, "2026-10-08", C);
        Assert.Equal("planning:evening:2026-10-08", evening.Last().RecordId); Assert.True(Same(new JsonArray("n"), evening.Last().Fields["ids"]));
        var someday = Planning.FilingNewTask(Task("m"), PlanningSlot.Someday, new List<JsonObject> { Task("old") }, new List<JsonObject> { Order("planning:someday", new[] { "old" }) }, Account, "2026-10-08", C);
        Assert.True(Same(new JsonArray("m", "old"), someday.Last().Fields["ids"]));
    }

    [Fact]
    public void SlotTitlesAndTokenPatternsMatchTheQuickAddContract()
    {
        Assert.Equal("This Evening", PlanningSlot.Evening.Title()); Assert.Equal("Someday", PlanningSlot.Someday.Title());
        var evening = new Regex(Planning.EveningPattern, RegexOptions.IgnoreCase); var someday = new Regex(Planning.SomedayPattern, RegexOptions.IgnoreCase);
        foreach (var yes in new[] { "Call Sam this evening p2", "This Evening: pack the bag", "Wrap gifts THIS  EVENING" }) Assert.Matches(evening, yes);
        foreach (var no in new[] { "Read this eveningish", "Brief evening", "Read https://site.test/this/evening" }) Assert.DoesNotMatch(evening, no);
        Assert.Matches(someday, "Learn the cello someday");
        foreach (var no in new[] { "Read somedays", "Read https://site.test/someday" }) Assert.DoesNotMatch(someday, no);
        var cleared = Planning.ClearedSchedule();
        Assert.Equal(new[] { "due_date", "due_time", "scheduled_at", "time_zone" }, cleared.Select(k => k.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray());
        Assert.All(cleared, kv => Assert.Null(kv.Value));
    }
}
