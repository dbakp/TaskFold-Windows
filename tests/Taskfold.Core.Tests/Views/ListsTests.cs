using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Built-in lists: TaskDayGroupsReadTests and TaskNavigationCountsTests ports plus list rules.</summary>
public class ListsTests
{
    const string Today = "2026-11-07";

    static JsonObject Row(string id, string day, bool done = false) => R.O(("id", id), ("title", "Task " + id), ("due_date", day), ("completed", done), ("priority", 4));

    static JsonObject Timed(string id, string day = "2026-11-07", string instant = "2026-11-07T23:30:00Z")
    {
        var r = Row(id, day); r["due_time"] = "23:30"; r["time_zone"] = "UTC"; r["scheduled_at"] = instant; return r;
    }

    static ListSource Source(params JsonObject[] tasks) => new() { Tasks = tasks.ToList(), UserId = "owner" };
    static ListQuery Q(TaskScope scope, string zone = "UTC", string today = Today) => new() { Scope = scope, Today = today, TimeZone = zone, Sort = "manual" };

    // ---- TaskDayGroupsReadTests ----

    [Fact]
    public void MixedOpenCompletedMissingAndUnusualDaysKeepSections()
    {
        var rows = new[] { Row("a", "2026-11-05"), Row("b", Today), Row("c", "2026-11-04", true), Row("d", ""), Row("e", "2026-11-08", true), Row("f", "unknown"), Row("g", Today, true) };
        var read = new TaskDayGroups(rows, Today, "UTC");
        Assert.Equal(["a"], R.Ids(read.Overdue));
        Assert.Equal(["b", "g"], R.Ids(read.RowsByDay[Today]));
        Assert.Equal(["d"], R.Ids(read.RowsByDay[""]));
    }

    [Fact]
    public void OverdueOrderStaysGlobalWhileDayRowsKeepSuppliedOrderAndDuplicateIds()
    {
        var rows = new[] { Row("dup", "2026-11-06"), Row("middle", "2026-11-01"), Row("dup", "2026-11-06"), Row("future-a", Today), Row("future-b", Today) };
        var read = new TaskDayGroups(rows, Today, "UTC");
        Assert.Equal(rows.Take(3), read.Overdue);
        Assert.Equal(["future-a", "future-b"], R.Ids(read.RowsByDay[Today]));
    }

    [Fact]
    public void EmptyHorizonDaysAndFarFutureWorkRemainVisible()
    {
        var horizon = Enumerable.Range(7, 14).Select(d => $"2026-11-{d:00}").ToList();
        Assert.Equal(horizon.Append("2099-01-01"), new TaskDayGroups([Row("later", "2099-01-01")], Today, "UTC").UpcomingDays(horizon));
        Assert.Equal(horizon, new TaskDayGroups([], Today, "UTC").UpcomingDays(horizon));
    }

    [Fact]
    public void TravelDstAndFixedFieldsUseThePlanningContract()
    {
        Assert.Single(new TaskDayGroups([Timed("midnight")], Today, "Europe/Copenhagen").RowsByDay["2026-11-08"]);
        Assert.Single(new TaskDayGroups([Timed("midnight")], Today, "UTC").RowsByDay[Today]);
        var badZone = Timed("zone"); badZone["time_zone"] = "unknown";
        var badInstant = Timed("instant"); badInstant["scheduled_at"] = "invalid";
        var badClock = Timed("clock"); badClock["due_time"] = "32:90";
        var read = new TaskDayGroups([badZone, badInstant, badClock, Row("floating", "2026-11-08")], Today, "Europe/Copenhagen");
        Assert.Equal(["zone", "clock"], R.Ids(read.RowsByDay[Today]));
        Assert.Equal(["instant", "floating"], R.Ids(read.RowsByDay["2026-11-08"]));
    }

    [Fact]
    public void FreshClockReadsDoNotMutatePriorValues()
    {
        var rows = new List<JsonObject> { Timed("a"), Row("b", "2026-11-06") };
        var old = new TaskDayGroups(rows, Today, "UTC");
        var edited = rows.Select(r => r.Clone()).ToList(); edited[0]["due_date"] = "2026-11-10"; edited[0]["scheduled_at"] = null;
        Assert.NotNull(new TaskDayGroups(edited, Today, "UTC").RowsByDay.GetValueOrDefault("2026-11-10"));
        Assert.Single(old.RowsByDay[Today]);
        Assert.Equal(2, new TaskDayGroups(rows, "2026-11-08", "UTC").Overdue.Count);
    }

    [Fact]
    public void ManualPriorityOrderIsAnIndependentPerDayRead()
    {
        var a = Row("a", Today); a["priority"] = 1; var b = Row("b", Today); b["priority"] = 2; var c = Row("c", Today); c["priority"] = 1;
        var read = new TaskDayGroups([a, b, c], Today, "UTC");
        Assert.Equal(["c", "a", "b"], R.Ids(TaskLists.Arranged(read.RowsByDay[Today], ["b", "c", "a"])));
    }

    // ---- Sidebar counts (TaskNavigationCountsTests) ----

    static JsonObject Task(string id, string project = "p", string[]? labels = null, bool done = false, bool heading = false)
        => R.O(("id", id), ("user_id", "owner"), ("title", id), ("project_id", project), ("labels", R.A(labels ?? [])), ("completed", done), ("is_heading", heading));

    [Fact]
    public void LabelAliasesAreAUnionAndPreserveDuplicateNamesCaseAndLiteralValues()
    {
        var labels = new[] { R.Named("a", "Urgent"), R.Named("b", "Urgent"), R.Named("Urgent", "Other"), R.Named("lower", "urgent"), R.Named("empty", "") };
        var rows = new[] { Task("one", labels: ["a", "Urgent", "Urgent"]), Task("two", labels: ["b", "urgent"]), Task("three", labels: [""]), Task("done", labels: ["Urgent"], done: true), Task("inbox", project: "") };
        var src = Source(rows); src.Labels = labels.ToList();
        var counts = TaskLists.Sidebar(src, Q(TaskScope.Today));
        Assert.Equal(1, counts.Label("a")); Assert.Equal(2, counts.Label("b")); Assert.Equal(1, counts.Label("Urgent"));
        Assert.Equal(1, counts.Label("lower")); Assert.Equal(1, counts.Label("empty")); Assert.Equal(1, counts.Project(""));
        Assert.Equal(0, counts.Label("missing")); Assert.Equal(4, counts.Total);
    }

    [Fact]
    public void CompletionMoveAndArchiveChangeCounts()
    {
        var src = Source(Task("one", labels: ["a"]), Task("two", project: "other"));
        src.Labels = [R.Named("a", "A")];
        Assert.Equal(2, TaskLists.Sidebar(src, Q(TaskScope.Today)).Total);
        src.Projects = [R.Named("p", "P", ("is_archived", true)), R.Named("other", "Other")];
        var archived = TaskLists.Sidebar(src, Q(TaskScope.Today));
        Assert.Equal(1, archived.Total); Assert.Equal(0, archived.Project("p")); Assert.Equal(1, archived.Project("other")); Assert.Equal(0, archived.Label("a"));
        src.Tasks[1]["completed"] = true;
        Assert.Equal(0, TaskLists.Sidebar(src, Q(TaskScope.Today)).Total);
    }

    [Fact]
    public void HeadingsAreNotCounted()
    {
        Assert.Equal(1, TaskLists.Sidebar(Source(Task("h", heading: true), Task("t")), Q(TaskScope.Today)).Total);
    }

    [Fact]
    public void SidebarInboxTodayOverdueAndAssigned()
    {
        var inboxDone = Task("c", "", done: true);
        var someday = Task("sd", "");
        var tasks = new[] { Task("i1", ""), someday, inboxDone, Row("late", "2026-11-05"), Row("today", Today), Row("future", "2026-11-09") };
        tasks[3]["assigned_to"] = "OWNER";
        var src = Source(tasks);
        src.ViewOrders = [R.O(("id", "planning:someday"), ("user_id", "owner"), ("ids", R.A("sd")))];
        var c = TaskLists.Sidebar(src, Q(TaskScope.Today));
        Assert.Equal(4, c.Inbox); // i1 plus the three dated rows, which carry no project; the Someday row and the completed row are out
        Assert.Equal(2, c.TodayTotal); Assert.Equal(1, c.TodayOverdue); Assert.Equal(1, c.TodayRemaining);
        Assert.Equal(1, c.Assigned);
    }

    // ---- List rules ----

    [Fact]
    public void InboxExcludesSomedayAndFiledTasks()
    {
        var src = Source(Task("a", ""), Task("b", ""), Task("c", "proj"));
        src.ViewOrders = [R.O(("id", "planning:someday"), ("user_id", "owner"), ("ids", R.A("b")))];
        Assert.Equal(["a"], R.Ids(TaskLists.Inbox(src, Q(TaskScope.Inbox))));
        src.Tasks[1]["due_date"] = "2026-11-10";
        Assert.Equal(["a", "b"], R.Ids(TaskLists.Inbox(src, Q(TaskScope.Inbox))).Order());
        src.ViewOrders[0]["user_id"] = "someone-else";
        src.Tasks[1].Remove("due_date");
        Assert.Equal(2, TaskLists.Inbox(src, Q(TaskScope.Inbox)).Count);
    }

    [Fact]
    public void TodayHasOverdueTodayAndEveningSections()
    {
        var tasks = new[] { Row("late", "2026-11-05"), Row("late-eve", "2026-11-04"), Row("now", Today), Row("now-eve", Today), Row("later", "2026-11-09"), Row("done", Today, true), Row("none", "") };
        var src = Source(tasks);
        var sections = TaskLists.Today(src, Q(TaskScope.Today), ["now-eve", "later", "late-eve"]);
        Assert.Equal(["Overdue", Today, "planning:evening"], sections.Select(s => s.Id));
        Assert.Equal(["late"], R.Ids(sections[0].Tasks));
        Assert.Equal(["now"], R.Ids(sections[1].Tasks));
        Assert.Equal(["now-eve", "late-eve"], R.Ids(sections[2].Tasks));
        Assert.Equal("This Evening", sections[2].Title);
        Assert.Equal(["late", "late-eve", "now", "now-eve"], R.Ids(TaskLists.Matching(src, Q(TaskScope.Today))).Order());
    }

    [Fact]
    public void TodayAppliesPriorityBandsAndManualOrderPerDay()
    {
        var a = Row("a", Today); var b = Row("b", Today); var c = Row("c", Today); c["priority"] = 1;
        var src = Source(a, b, c);
        src.ViewOrders = [R.O(("id", Today), ("ids", R.A("b", "a")))];
        Assert.Equal(["c", "b", "a"], R.Ids(TaskLists.Today(src, Q(TaskScope.Today))[1].Tasks));
        var q = Q(TaskScope.Today); q.Sort = "title";
        Assert.Equal(["a", "b", "c"], R.Ids(TaskLists.Today(src, q)[1].Tasks));
    }

    [Fact]
    public void BlockedTasksHideFromTodayAndUpcomingUnlessShown()
    {
        var src = Source(Row("blocked", Today), Row("free", Today));
        src.BlockedIds = new HashSet<string> { "blocked" };
        Assert.Equal(["free"], R.Ids(TaskLists.Matching(src, Q(TaskScope.Today))));
        Assert.Equal(["free"], R.Ids(TaskLists.Matching(src, Q(TaskScope.Upcoming))));
        var q = Q(TaskScope.Today); q.ShowBlocked = true;
        Assert.Equal(2, TaskLists.Matching(src, q).Count);
        Assert.Equal(2, TaskLists.Matching(src, Q(TaskScope.All)).Count);
    }

    [Fact]
    public void UpcomingGroupsDaysWithOverdueFirst()
    {
        var src = Source(Row("late", "2026-11-01"), Row("d9", "2026-11-09"), Row("far", "2027-01-01"), Row("none", ""));
        var sections = TaskLists.Upcoming(src, Q(TaskScope.Upcoming), new DateOnly(2026, 11, 7));
        Assert.Equal("Overdue", sections[0].Id);
        Assert.Equal(["late"], R.Ids(sections[0].Tasks));
        Assert.Equal(1 + 14 + 1, sections.Count);
        Assert.Equal("2026-11-07", sections[1].Id);
        Assert.Equal(["d9"], R.Ids(sections.First(s => s.Id == "2026-11-09").Tasks));
        Assert.Equal("2027-01-01", sections.Last().Id);
    }

    [Fact]
    public void AllTasksSkipArchivedProjectsAndHonourCompletedAndPriority()
    {
        var a = Task("a"); var b = Task("b", "arch"); var c = Task("c", done: true); var d = Task("d"); d["priority"] = 1;
        var src = Source(a, b, c, d); src.Projects = [R.Named("p", "P"), R.Named("arch", "Arch", ("is_archived", true))];
        Assert.Equal(["d", "a"], R.Ids(TaskLists.AllTasks(src, Q(TaskScope.All))));
        var q = Q(TaskScope.All); q.IncludeCompleted = true;
        Assert.Equal(3, TaskLists.AllTasks(src, q).Count);
        q.Priority = 1;
        Assert.Equal(["d"], R.Ids(TaskLists.AllTasks(src, q)));
    }

    [Fact]
    public void CompletedListsOnlyCompletedAndGroupsByCompletionDay()
    {
        var a = Task("a", done: true); a["completed_at"] = "2026-11-06T23:30:00Z";
        var b = Task("b", done: true); b["completed_at"] = "2026-11-07T08:00:00Z";
        var c = Task("c", done: true); c["completed_at"] = "2026-11-07T12:00:00Z";
        var d = Task("d", done: true);
        var open = Task("open");
        var src = Source(a, b, c, d, open);
        Assert.Equal(4, TaskLists.CompletedTasks(src, Q(TaskScope.Completed)).Count);
        var groups = TaskLists.CompletedByDay(src, Q(TaskScope.Completed, "UTC"));
        Assert.Equal(["2026-11-07", "2026-11-06", "Earlier"], groups.Select(g => g.Title));
        Assert.Equal(["c", "b"], R.Ids(groups[0].Tasks));
        var copenhagen = TaskLists.CompletedByDay(src, Q(TaskScope.Completed, "Europe/Copenhagen"));
        Assert.Equal(["2026-11-07", "Earlier"], copenhagen.Select(g => g.Title)); // 23:30Z on the 6th is already the 7th in Copenhagen
        Assert.Equal(["c", "b", "a"], R.Ids(copenhagen[0].Tasks));
    }

    [Fact]
    public void AssignedToMeMatchesCaseInsensitivelyWithSearchAndCompleted()
    {
        var a = Task("a"); a["assigned_to"] = "Owner"; a["title"] = "Café plan";
        var b = Task("b", done: true); b["assigned_to"] = "owner";
        var c = Task("c"); c["assigned_to"] = "other";
        var src = Source(a, b, c);
        Assert.Equal(["a"], R.Ids(TaskLists.AssignedToMe(src, new ListQuery())));
        Assert.Equal(["a", "b"], R.Ids(TaskLists.AssignedToMe(src, new ListQuery { IncludeCompleted = true })));
        Assert.Equal(["a"], R.Ids(TaskLists.AssignedToMe(src, new ListQuery { Text = "cafe" })));
    }

    [Fact]
    public void SortOptionsOrderRows()
    {
        var a = Task("a"); a["title"] = "Item 10"; a["due_date"] = "2026-11-09"; a["duration_minutes"] = 30; a["deadline_date"] = "2026-12-01";
        var b = Task("b"); b["title"] = "item 9"; b["due_date"] = ""; b["duration_minutes"] = 15;
        var c = Task("c"); c["title"] = "Élan"; c["due_date"] = "2026-11-08"; c["deadline_date"] = "2026-11-30";
        var src = Source(a, b, c);
        List<string> Run(string sort) { var q = Q(TaskScope.All); q.Sort = sort; return R.Ids(TaskLists.AllTasks(src, q)); }
        Assert.Equal(["c", "b", "a"], Run("title"));
        Assert.Equal(["c", "a", "b"], Run("date"));
        Assert.Equal(["c", "a", "b"], Run("deadline"));
        Assert.Equal(["b", "a", "c"], Run("duration"));
        Assert.Equal(["Default Order", "Due Date", "Title", "Deadline", "Estimate"], SortOptions.Choices.Select(x => x.Title));
    }

    [Fact]
    public void TitleSortIsNaturalCaseAndAccentInsensitive()
    {
        var shuffled = new[] { "Item 10", "Élan", "item 9" };
        Assert.Equal(["Élan", "item 9", "Item 10"], shuffled.OrderBy(s => s, Comparer<string>.Create(TaskLists.StandardCompare)));
        Assert.True(TaskLists.StandardCompare("item 9", "Item 10") < 0);
        Assert.True(TaskLists.StandardCompare("elan", "Élan") == 0);
    }

    [Fact]
    public void LabelListMatchesIdOrLegacyName()
    {
        var src = Source(Task("a", labels: ["l1"]), Task("b", labels: ["Home"]), Task("c", labels: ["x"]));
        src.Labels = [R.Named("l1", "Home")];
        var sections = TaskLists.Label(src, Q(TaskScope.Label("l1")), "l1");
        Assert.Equal(["a", "b"], R.Ids(sections[0].Tasks).Order());
    }

    [Fact]
    public void ProjectListHasUnsectionedThenSectionsWithHeadingsAndManualOrder()
    {
        var h = Task("h", heading: true); h["section_id"] = "s1";
        var t1 = Task("t1"); t1["section_id"] = "s1"; var t2 = Task("t2"); t2["section_id"] = "s1"; var loose = Task("loose"); var other = Task("other", "other");
        var child = Task("child"); child["section_id"] = "s1"; child["parent_id"] = "t1";
        var src = Source(h, t1, t2, loose, other, child);
        src.Sections = [R.Named("s2", "Second", ("project_id", "p"), ("order_index", 1)), R.Named("s1", "First", ("project_id", "p"), ("order_index", 0)), R.Named("sx", "Other", ("project_id", "other"))];
        src.ViewOrders = [R.O(("id", "group:p:s1"), ("ids", R.A("t2", "t1")))];
        var sections = TaskLists.Project(src, Q(TaskScope.Project("p")), "p");
        Assert.Equal(["none", "s1", "s2"], sections.Select(s => s.Id));
        Assert.Equal(["loose"], R.Ids(sections[0].Tasks));
        Assert.Equal(["t2", "t1", "h"], R.Ids(sections[1].Tasks)); // ranked ids first, the unranked heading after them
        Assert.Equal(4, sections[1].Counted!.Count);
        Assert.DoesNotContain(sections[1].Tasks, t => t.Id() == "child");
        Assert.Empty(sections[2].Tasks);
    }

    [Fact]
    public void SavedFilterUsesTheRuleAndIncludeCompleted()
    {
        var work = Task("a", "p1"); work["priority"] = 1; var low = Task("b", "p1"); var done = Task("c", "p1", done: true); done["priority"] = 1;
        var src = Source(work, low, done);
        src.Projects = [R.Named("p1", "One")];
        var rule = FilterRule.Pred("priority", "1");
        src.SavedViews = [R.O(("id", "v"), ("name", "Hot"), ("query_ast", rule.Document()), ("include_completed", false))];
        Assert.Equal(["a"], R.Ids(TaskLists.Matching(src, Q(TaskScope.Saved("v")))));
        src.SavedViews[0]["include_completed"] = true;
        Assert.Equal(["a", "c"], R.Ids(TaskLists.Matching(src, Q(TaskScope.Saved("v")))).Order());
        var groups = TaskLists.SavedFilter(src, Q(TaskScope.Saved("v")), "v", "project");
        Assert.Equal(["One"], groups.Select(g => g.Title));
        Assert.Empty(TaskLists.Matching(src, Q(TaskScope.Saved("missing"))));
        src.SavedViews.Add(R.O(("id", "bad"), ("query_ast", R.O(("version", 1)))));
        Assert.Empty(TaskLists.Matching(src, Q(TaskScope.Saved("bad"))));
    }

    [Fact]
    public void SearchMatchesTitleAndNotes()
    {
        var a = Task("a"); a["title"] = "Buy MILK"; var b = Task("b"); b["description"] = "ask about milk"; var c = Task("c");
        var q = Q(TaskScope.All); q.Text = "milk";
        Assert.Equal(["a", "b"], R.Ids(TaskLists.AllTasks(Source(a, b, c), q)).Order());
    }

    [Fact]
    public void UpcomingSelectedDayAndFocusProjects()
    {
        var src = Source(Row("a", "2026-11-09"), Row("b", "2026-11-10"));
        var q = Q(TaskScope.Upcoming); q.SelectedDay = "2026-11-10";
        Assert.Equal(["b"], R.Ids(TaskLists.Matching(src, q)));
        q = Q(TaskScope.All); q.FocusProjects = new HashSet<string> { "zzz" };
        Assert.Empty(TaskLists.Matching(src, q));
    }
}
