using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>The multi-day card columns: widths, which cards a day holds and their order, and what a drop on a day writes.</summary>
public class CalendarColumnsTests
{
    static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    static DateOnly D(string s) => DateOnly.Parse(s, System.Globalization.CultureInfo.InvariantCulture);

    static JsonObject Task(string id, string? due, int priority = 4, bool completed = false, string? time = null, bool heading = false)
    {
        var row = R.O(("id", id), ("title", "Task " + id), ("priority", priority), ("completed", completed), ("project_id", ""), ("user_id", "me"));
        if (due is not null) row["due_date"] = due;
        if (time is not null) row["due_time"] = time;
        if (heading) row["is_heading"] = true;
        return row;
    }

    static JsonObject Order(string day, params string[] ids) => R.O(("id", day), ("user_id", "me"), ("ids", new JsonArray(ids.Select(i => (JsonNode)i).ToArray())));

    static List<string> Ids(IEnumerable<JsonObject> rows) => rows.Select(r => r.Id()).ToList();

    // ---- Widths ----

    [Fact]
    public void TheDayOrderIsWrittenAsAnUpsertCarryingTheAccount()
    {
        var moved = Task("m", "2026-12-07", 3);
        var order = CalendarColumns.Drop(moved, D("2026-12-09"), [moved], [], "me", D("2026-12-07"), Utc).Single(c => c.Table == "view_orders");
        Assert.Equal(Mutation.Post, order.Method);
        Assert.Equal("me", order.Fields.Str("user_id"));
        Assert.Equal("2026-12-09", order.Fields.Str("id"));
    }

    [Fact]
    public void ColumnsShareTheWidthEquallyLessTheDividers()
    {
        var fit = CalendarColumns.Measure(1000, 7);
        Assert.Equal((1000 - 6) / 7.0, fit.ColumnWidth, 6);
        Assert.False(fit.Scrolls);
        Assert.False(fit.Compact);
    }

    [Fact]
    public void NarrowColumnsUseTheCompactCard()
    {
        var fit = CalendarColumns.Measure(900, 7);   // 127 wide: under 140
        Assert.True(fit.Compact); Assert.False(fit.Scrolls);
        Assert.False(CalendarColumns.Measure(900, 3).Compact);
        Assert.False(CalendarColumns.Measure(900, 5).Compact);   // 179 wide
    }

    [Fact]
    public void AWindowTooNarrowForTheMinimumScrollsTheWeekSideways()
    {
        var fit = CalendarColumns.Measure(560, 7);   // 79 each
        Assert.Equal(CalendarColumns.MinimumColumnWidth, fit.ColumnWidth);
        Assert.True(fit.Scrolls); Assert.True(fit.Compact);
        Assert.False(CalendarColumns.Measure(560, 3).Scrolls);
        Assert.Equal(CalendarColumns.MinimumColumnWidth, CalendarColumns.Measure(0, 5).ColumnWidth);
    }

    [Fact]
    public void ColumnAtFollowsThePointerAndTheScroll()
    {
        var fit = CalendarColumns.Measure(560, 7);   // 96 wide, 97 pitch
        Assert.Equal(0, CalendarColumns.ColumnAt(10, 0, fit, 7));
        Assert.Equal(1, CalendarColumns.ColumnAt(100, 0, fit, 7));
        Assert.Equal(3, CalendarColumns.ColumnAt(100, 200, fit, 7));
        Assert.Null(CalendarColumns.ColumnAt(-5, 0, fit, 7));
        Assert.Null(CalendarColumns.ColumnAt(800, 0, fit, 7));
    }

    // ---- Cards and their order ----

    [Fact]
    public void CardsAreTheDaysTasksOnlyAndNeverHeadings()
    {
        var tasks = new[] { Task("a", "2026-12-07"), Task("b", "2026-12-08"), Task("h", "2026-12-07", heading: true), Task("undated", null) };
        Assert.Equal(["a"], Ids(CalendarColumns.Cards(tasks, D("2026-12-07"), [], "UTC")));
    }

    [Fact]
    public void PriorityBandsComeFirstThenTheManualOrderThenSourceOrder()
    {
        var tasks = new[] { Task("low", "2026-12-07", 4), Task("urgent", "2026-12-07", 1), Task("mid-b", "2026-12-07", 3), Task("mid-a", "2026-12-07", 3), Task("extra", "2026-12-07", 3) };
        var cards = CalendarColumns.Cards(tasks, D("2026-12-07"), ["mid-a", "mid-b"], "UTC");
        Assert.Equal(["urgent", "mid-a", "mid-b", "extra", "low"], Ids(cards));
    }

    [Fact]
    public void OpenTasksComeBeforeCompletedOnesAndKeepTheirOrder()
    {
        var tasks = new[] { Task("done-first", "2026-12-07", 1, completed: true), Task("open-low", "2026-12-07", 4), Task("open-high", "2026-12-07", 2), Task("done-second", "2026-12-07", 3, completed: true) };
        Assert.Equal(["open-high", "open-low", "done-first", "done-second"], Ids(CalendarColumns.Cards(tasks, D("2026-12-07"), [], "UTC")));
    }

    [Fact]
    public void ManualOrderIsReadFromTheDaysViewOrderRow()
    {
        var rows = new[] { Order("2026-12-07", "x", "y"), Order("2026-12-08", "z") };
        Assert.Equal(["x", "y"], CalendarColumns.ManualOrder(rows, D("2026-12-07")));
        Assert.Empty(CalendarColumns.ManualOrder(rows, D("2026-12-09")));
    }

    [Fact]
    public void BuildMarksTodayAndSelectedAndCountsOnlyOpenTasks()
    {
        var tasks = new[] { Task("a", "2026-12-07"), Task("b", "2026-12-07", completed: true), Task("c", "2026-12-09") };
        var days = CalendarPeriods.Days(CalendarMode.ThreeDay, D("2026-12-07"), DayOfWeek.Monday);
        var columns = CalendarColumns.Build(days, tasks, [], D("2026-12-08"), D("2026-12-09"), "UTC");
        Assert.Equal(3, columns.Count);
        Assert.Equal([1, 0, 1], columns.Select(c => c.OpenCount));
        Assert.Equal([false, true, false], columns.Select(c => c.IsToday));
        Assert.Equal([false, false, true], columns.Select(c => c.IsSelected));
        Assert.Equal(2, columns[0].Cards.Count);   // the completed one is still shown, struck through
        Assert.Equal("1 task", columns[0].Summary); Assert.Equal("No tasks", columns[1].Summary);
        Assert.True(columns[0].ShowsCount(compact: false)); Assert.False(columns[0].ShowsCount(compact: true)); Assert.False(columns[1].ShowsCount(false));
    }

    [Fact]
    public void WeekColumnsStartOnTheChosenFirstWeekday()
    {
        Assert.Equal(D("2026-12-07"), CalendarPeriods.Days(CalendarMode.Week, D("2026-12-09"), DayOfWeek.Monday)[0]);
        Assert.Equal(D("2026-12-06"), CalendarPeriods.Days(CalendarMode.Week, D("2026-12-09"), DayOfWeek.Sunday)[0]);
        Assert.Equal(7, CalendarPeriods.Days(CalendarMode.Week, D("2026-12-09"), DayOfWeek.Sunday).Count);
        Assert.Equal(D("2026-12-09"), CalendarPeriods.Days(CalendarMode.FiveDay, D("2026-12-09"), DayOfWeek.Sunday)[0]);   // 3 and 5 days start at the anchor
    }

    // ---- Dropping on a day ----

    [Fact]
    public void DropMovesTheTaskToTheDayKeepingItsClockAndEndsItsBand()
    {
        var moved = Task("m", "2026-12-07", 3, time: "14:30");
        var tasks = new[] { moved, Task("p1", "2026-12-09", 1), Task("p3", "2026-12-09", 3), Task("p4", "2026-12-09", 4) };
        var orders = new[] { Order("2026-12-09", "p3", "p1", "p4") };
        var changes = CalendarColumns.Drop(moved, D("2026-12-09"), tasks, orders, "me", D("2026-12-07"), Utc);
        var patch = changes.First(c => c.Table == "tasks");
        Assert.Equal("2026-12-09", patch.Fields["due_date"]!.GetValue<string>());
        Assert.False(patch.Fields.ContainsKey("due_time"));   // the clock is unchanged
        var order = changes.Single(c => c.Table == "view_orders");
        Assert.Equal("2026-12-09", order.RecordId);
        // The order row lists the day in the app's order: P1 first, and the dropped P3 ends its own band (after p3, before p4).
        Assert.Equal(["p1", "p3", "m", "p4"], order.Fields["ids"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void DropIntoAnEmptyDayCreatesItsOrder()
    {
        var moved = Task("m", "2026-12-07");
        var changes = CalendarColumns.Drop(moved, D("2026-12-10"), [moved], [], "me", D("2026-12-07"), Utc);
        Assert.Equal(["m"], changes.Single(c => c.Table == "view_orders").Fields["ids"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void DropOnTheSameDayOnlyReordersToTheBandEnd()
    {
        var a = Task("a", "2026-12-07", 3); var b = Task("b", "2026-12-07", 3);
        var changes = CalendarColumns.Drop(a, D("2026-12-07"), [a, b], [Order("2026-12-07", "a", "b")], "me", D("2026-12-07"), Utc);
        Assert.DoesNotContain(changes, c => c.Table == "tasks");
        Assert.Equal(["b", "a"], changes.Single(c => c.Table == "view_orders").Fields["ids"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void CompletedTasksDoNotMoveAndDoNotCountInTheDestination()
    {
        var done = Task("d", "2026-12-07", completed: true);
        Assert.Empty(CalendarColumns.Drop(done, D("2026-12-09"), [done], [], "me", D("2026-12-07"), Utc));
        var moved = Task("m", "2026-12-07");
        var tasks = new[] { moved, Task("finished", "2026-12-09", completed: true) };
        var order = CalendarColumns.Drop(moved, D("2026-12-09"), tasks, [], "me", D("2026-12-07"), Utc).Single(c => c.Table == "view_orders");
        Assert.Equal(["m"], order.Fields["ids"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public void DroppingATaskThatIsInThisEveningRemovesItFromThere()
    {
        var moved = Task("m", "2026-12-07");
        var evening = Order("planning:evening:2026-12-07", "m");
        var changes = CalendarColumns.Drop(moved, D("2026-12-09"), [moved], [evening], "me", D("2026-12-07"), Utc);
        Assert.Contains(changes, c => c.Table == "view_orders" && c.RecordId != "2026-12-09");
    }

    [Fact]
    public void ADayThatIsNotARealDateWritesNothing() =>
        Assert.Empty(DayPlacement.Changes(Task("m", "2026-12-07"), "not-a-day", [], null, Utc));
}
