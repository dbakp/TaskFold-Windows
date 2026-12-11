using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of LayoutGridTests.swift.</summary>
public class LayoutGridTests
{
    static DateOnly D(string s) => DateOnly.Parse(s, System.Globalization.CultureInfo.InvariantCulture);

    static JsonObject Task(string id, string? due = null, int priority = 4, bool completed = false, string? time = null, string project = "", params (string, JsonNode?)[] extra)
    {
        var row = R.O(("id", id), ("title", "Task " + id), ("priority", priority), ("completed", completed), ("project_id", project));
        if (due is not null) row["due_date"] = due;
        if (time is not null) row["due_time"] = time;
        foreach (var (k, v) in extra) row[k] = v?.DeepClone();
        return row;
    }

    static MonthGrid Build(string month, IEnumerable<JsonObject> tasks, string today, DayOfWeek first = DayOfWeek.Sunday, string zone = "UTC")
        => MonthGrid.Build(D(month), tasks, D(today), first, zone);

    [Fact]
    public void LayoutMatrixMatchesTheSpec()
    {
        Assert.Equal(["list", "board", "calendar"], TaskLayout.Available(TaskScope.Project("p")));
        Assert.Equal(["list", "board", "calendar"], TaskLayout.Available(TaskScope.Upcoming));
        Assert.Equal(["list", "board"], TaskLayout.Available(TaskScope.Today));
        Assert.Equal(["list", "board"], TaskLayout.Available(TaskScope.Label("l")));
        Assert.Equal(["list", "board"], TaskLayout.Available(TaskScope.Inbox));
        Assert.Equal(["list"], TaskLayout.Available(TaskScope.All));
        Assert.Equal(["list"], TaskLayout.Available(TaskScope.Completed));
    }

    [Fact]
    public void SavedFiltersNeverOfferCalendar()
    {
        Assert.Equal(["list", "board"], TaskLayout.Available(TaskScope.Saved("v")));
        Assert.Equal("list", TaskLayout.Resolved("calendar", TaskScope.Saved("v")));
    }

    [Fact]
    public void InvalidStoredValueShowsListWithoutBeingRewritten()
    {
        Assert.Equal("list", TaskLayout.Resolved("calendar", TaskScope.Today));
        Assert.Equal("list", TaskLayout.Resolved("board", TaskScope.Completed));
        Assert.Equal("list", TaskLayout.Resolved("garbage", TaskScope.Project("p")));
        Assert.Equal("calendar", TaskLayout.Resolved("calendar", TaskScope.Project("p")));
        Assert.Equal("board", TaskLayout.Resolved("board", TaskScope.Inbox));
    }

    [Fact]
    public void OverflowShowsThreeTitlesThenPlusN()
    {
        Assert.Equal(0, MonthGrid.OverflowOf(0).Extra);
        Assert.Equal(0, MonthGrid.OverflowOf(3).Extra);
        Assert.Equal(3, MonthGrid.OverflowOf(4).Shown);
        Assert.Equal(1, MonthGrid.OverflowOf(4).Extra);
        Assert.Equal(8, MonthGrid.OverflowOf(10, 2).Extra);
    }

    [Fact]
    public void UndatedFooterWording()
    {
        Assert.Null(MonthGrid.UndatedFooterFor(0));
        Assert.Equal("1 task without a date", MonthGrid.UndatedFooterFor(1));
        Assert.Equal("3 tasks without a date", MonthGrid.UndatedFooterFor(3));
    }

    [Fact]
    public void November2026WithSundayStart()
    {
        var grid = Build("2026-11-15", [], "2026-11-11");
        Assert.Equal("Sun", grid.WeekdaySymbols.First());
        Assert.Equal(5, grid.Weeks.Count);
        Assert.All(grid.Weeks, w => Assert.Equal(7, w.Count));
        Assert.Equal("2026-11-01", grid.Weeks[0][0].Id);
        Assert.Equal("2026-11-30", grid.Weeks[4][1].Id);
        Assert.Equal(30, grid.Cells.Count(c => c.InMonth));
        Assert.Equal(["2026-11-11"], grid.Cells.Where(c => c.IsToday).Select(c => c.Id));
    }

    [Fact]
    public void MondayStartShiftsTheLeadingDaysAndHeader()
    {
        var grid = Build("2026-11-15", [], "2026-11-11", DayOfWeek.Monday);
        Assert.Equal("Mon", grid.WeekdaySymbols.First());
        Assert.Equal("Sun", grid.WeekdaySymbols.Last());
        Assert.Equal("2026-10-26", grid.Weeks[0][0].Id);
        Assert.False(grid.Weeks[0][0].InMonth);
        Assert.Equal("2026-11-01", grid.Weeks[0][6].Id);
        Assert.Equal(6, grid.Weeks.Count);
    }

    [Fact]
    public void FebruaryOnASundayStartFitsFourWeeks()
    {
        Assert.Equal(4, Build("2026-02-10", [], "2026-02-10").Weeks.Count);
        Assert.Equal(29, Build("2028-02-10", [], "2028-02-10").Cells.Count(c => c.InMonth));
    }

    [Fact]
    public void TasksLandOnTheirDueDayWithOverflowAndOverdue()
    {
        var tasks = Enumerable.Range(1, 5).Select(i => Task("a" + i, "2026-11-20")).Concat([Task("old", "2026-11-05"), Task("done", "2026-11-05", completed: true)]).ToList();
        var grid = Build("2026-11-01", tasks, "2026-11-11");
        var busy = grid.CellFor("2026-11-20")!;
        Assert.Equal(5, busy.Tasks.Count); Assert.Equal(3, busy.VisibleTasks.Count); Assert.Equal(2, busy.Overflow); Assert.Equal(0, busy.OverdueCount);
        var past = grid.CellFor("2026-11-05")!;
        Assert.Equal(1, past.OverdueCount);
        Assert.True(past.IsOverdue(tasks[5]));
        Assert.False(past.IsOverdue(tasks[6]));
    }

    [Fact]
    public void CellOrderIsPriorityThenTimeThenSourceOrder()
    {
        var tasks = new[] { Task("low", "2026-11-12"), Task("late", "2026-11-12", 2, time: "15:00"), Task("early", "2026-11-12", 2, time: "08:00"), Task("urgent", "2026-11-12", 1) };
        Assert.Equal(["urgent", "early", "late", "low"], R.Ids(Build("2026-11-01", tasks, "2026-11-11").CellFor("2026-11-12")!.Tasks));
    }

    [Fact]
    public void UndatedTasksAreCountedNotPlaced()
    {
        var tasks = new[] { Task("a"), Task("b"), Task("c"), Task("d", completed: true), Task("e", "2026-11-02") };
        var grid = Build("2026-11-01", tasks, "2026-11-11");
        Assert.Equal(3, grid.UndatedCount);
        Assert.Equal("3 tasks without a date", grid.UndatedFooter);
        Assert.Equal(["e"], R.Ids(grid.Cells.SelectMany(c => c.Tasks)));
    }

    [Fact]
    public void RecurringTaskShowsOnlyItsNextOccurrence()
    {
        var weekly = Task("weekly", "2026-11-18", extra: [("is_recurring", true), ("recurrence_pattern", R.O(("type", "weekly"), ("interval", 1)))]);
        Assert.Equal(["2026-11-18"], Build("2026-11-01", [weekly], "2026-11-11").Cells.Where(c => c.Tasks.Count > 0).Select(c => c.Id));
    }

    [Fact]
    public void DuplicateRowsAppearOnce()
    {
        var one = Task("same", "2026-11-12");
        Assert.Single(Build("2026-11-01", [one, one], "2026-11-11").CellFor("2026-11-12")!.Tasks);
    }

    [Theory]
    [InlineData("2026-03-15", "2026-03-08", DayOfWeek.Sunday, "America/New_York")]
    [InlineData("2026-10-15", "2026-10-25", DayOfWeek.Monday, "Europe/Copenhagen")]
    [InlineData("2026-09-15", "2026-09-15", DayOfWeek.Sunday, "America/Santiago")]
    public void DaylightSavingMonthsKeepEveryDayOnce(string month, string today, DayOfWeek first, string zone)
    {
        var grid = Build(month, [Task("x", today)], today, first, zone);
        var ids = grid.Cells.Select(c => c.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Single(grid.CellFor(today)!.Tasks);
        Assert.True(grid.CellFor(today)!.IsToday);
        Assert.Equal(DateTime.DaysInMonth(D(month).Year, D(month).Month), ids.Count(i => i.StartsWith(month[..7])));
    }

    [Fact]
    public void FallBackMonthLeadsWithPreviousMonday()
    {
        Assert.Equal("2026-09-28", Build("2026-10-15", [], "2026-10-25", DayOfWeek.Monday, "Europe/Copenhagen").Cells.First().Id);
    }

    [Fact]
    public void MonthShifting()
    {
        Assert.Equal("2027-01-01", DayNames.Key(MonthGrid.Shifted(D("2026-12-20"), 1)));
        Assert.Equal("2025-12-01", DayNames.Key(MonthGrid.Shifted(D("2026-01-20"), -1)));
    }

    [Fact]
    public void BusyDaysIgnoreCompletedAndUndated()
    {
        Assert.Equal(["2026-11-12"], MonthGrid.BusyDays([Task("a", "2026-11-12"), Task("b", "2026-11-13", completed: true), Task("c")], "UTC"));
    }

    [Fact]
    public void UpcomingHasSevenDayColumnsAndNoOverdueWhenNothingIsLate()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-GB");
        List<LayoutColumn> columns;
        try { columns = UpcomingColumns.Build([Task("a", "2026-11-12")], D("2026-11-11"), "UTC"); }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
        Assert.Equal(7, columns.Count);
        Assert.Equal(LayoutColumnKind.OfDay("2026-11-11"), columns[0].Kind);
        Assert.Equal(["Today", "Tomorrow", "Friday", "Saturday", "Sunday", "Monday", "Tuesday"], columns.Select(c => c.Title));
        Assert.Equal(["a"], R.Ids(columns[1].Tasks));
        Assert.Equal("11 Nov", columns[0].Subtitle);
    }

    [Fact]
    public void DayDetailUsesTheListsDayThenAbbreviatedMonthFormat()
    {
        var gb = System.Globalization.CultureInfo.GetCultureInfo("en-GB");
        Assert.Equal("9 Dec", UpcomingColumns.DayDetail("2026-12-09", gb));
        Assert.Equal("9 Dec", UpcomingColumns.DayDetail("2026-12-09", System.Globalization.CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("31 Dec", UpcomingColumns.DayDetail("2026-12-31", gb));
        // The list header is the same detail behind a weekday.
        Assert.Equal("Wed 9 Dec", DayFormat.WeekdayDayMonth(new DateOnly(2026, 12, 9), gb));
        Assert.Null(UpcomingColumns.DayDetail("not a day", gb));
    }

    [Fact]
    public void UpcomingPutsOverdueFirstAndKeepsCompletedPastWorkOut()
    {
        var tasks = new[] { Task("late2", "2026-11-09"), Task("late1", "2026-11-02"), Task("doneLate", "2026-11-03", completed: true), Task("today", "2026-11-11") };
        var columns = UpcomingColumns.Build(tasks, D("2026-11-11"), "UTC");
        Assert.Equal(LayoutColumnKind.Overdue, columns[0].Kind);
        Assert.Equal(["late1", "late2"], R.Ids(columns[0].Tasks));
        Assert.Equal(8, columns.Count);
        Assert.Equal(["today"], R.Ids(columns[1].Tasks));
    }

    [Fact]
    public void UpcomingAppendsLaterDaysThatHoldWorkAndSkipsUndated()
    {
        var columns = UpcomingColumns.Build([Task("far", "2026-12-24"), Task("nodate"), Task("near", "2026-11-14")], D("2026-11-11"), "UTC");
        Assert.Equal(8, columns.Count);
        Assert.Equal(LayoutColumnKind.OfDay("2026-12-24"), columns.Last().Kind);
        Assert.Equal(["far"], R.Ids(columns.Last().Tasks));
        Assert.DoesNotContain(columns.SelectMany(c => c.Tasks), t => t.Id() == "nodate");
    }

    [Fact]
    public void UpcomingKeepsTimeOfDayTasksOnTheirDay()
    {
        var columns = UpcomingColumns.Build([Task("timed", "2026-11-13", time: "09:30")], D("2026-11-11"), "UTC");
        Assert.Equal(["timed"], R.Ids(columns.First(c => c.Kind == LayoutColumnKind.OfDay("2026-11-13")).Tasks));
    }

    [Fact]
    public void UpcomingAcrossSpringForwardHasSevenDistinctDays()
    {
        var columns = UpcomingColumns.Build([], D("2026-03-05"), "America/New_York");
        Assert.Equal(["day:2026-03-05", "day:2026-03-06", "day:2026-03-07", "day:2026-03-08", "day:2026-03-09", "day:2026-03-10", "day:2026-03-11"], columns.Select(c => c.Id));
    }

    [Fact]
    public void ProjectColumnsPutInboxFirstThenProjectOrder()
    {
        var projects = new[] { R.Named("b", "Beta"), R.Named("a", "Alpha"), R.Named("empty", "Empty") };
        var tasks = new[] { Task("1", project: "a"), Task("2", project: "b"), Task("3"), Task("4", project: "b"), Task("5", project: "gone") };
        var columns = ProjectColumns.Build(tasks, projects);
        Assert.Equal(["Inbox", "Beta", "Alpha", "Shared project"], columns.Select(c => c.Title));
        Assert.Equal(["2", "4"], R.Ids(columns[1].Tasks));
        Assert.Equal(LayoutColumnKind.OfProject("b"), columns[1].Kind);
    }

    [Fact]
    public void OpenCountSkipsCompletedAndHeadings()
    {
        var column = new LayoutColumn { Id = "x", Title = "x", Tasks = [Task("a"), Task("b", completed: true), Task("h", extra: [("is_heading", true)])] };
        Assert.Equal(1, column.OpenCount);
    }
}
