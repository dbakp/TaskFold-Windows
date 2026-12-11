using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class OrganizeTests
{
    const string Me = "me";
    static JsonObject P(string id, string name, string? parent = null, int order = 0, bool archived = false, string user = Me)
        => R.O(("id", id), ("name", name), ("user_id", user), ("parent_id", parent), ("order_index", order), ("is_archived", archived));

    static List<JsonObject> Sample() => [P("a", "Alpha", order: 0), P("a1", "Alpha child", "a", 0), P("a2", "Alpha second", "a", 1), P("b", "Beta", order: 1), P("z", "Zed", order: 2, archived: true)];

    // ---- Outline and parent choices ----

    [Fact]
    public void OutlineNestsChildrenUnderParentsAndSplitsArchived()
    {
        var items = ProjectTree.Outline(Sample());
        Assert.Equal(new[] { "a", "a1", "a2", "b" }, items.Select(i => i.Id));
        Assert.Equal(new[] { 0, 1, 1, 0 }, items.Select(i => i.Depth));
        Assert.Equal(new[] { "z" }, ProjectTree.Outline(Sample(), archived: true).Select(i => i.Id));
    }

    [Fact]
    public void ParentChoicesExcludeTheProjectItsBranchAndArchivedProjects()
    {
        var all = Sample();
        var choices = ProjectTree.ParentChoices(all[0], Me, all).Select(i => i.Id).ToList();
        Assert.Equal(new[] { "b" }, choices);
        var child = ProjectTree.ParentChoices(all[1], Me, all).Select(i => i.Id).ToList();
        Assert.Equal(new[] { "a", "a2", "b" }, child);
    }

    [Fact]
    public void ParentChoicesAreEmptyForAProjectYouDoNotOwn()
    {
        var all = Sample(); all.Add(P("t", "Theirs", user: "other"));
        Assert.Empty(ProjectTree.ParentChoices(all.Last(), Me, all));
        Assert.DoesNotContain(ProjectTree.ParentChoices(all[3], Me, all), i => i.Id == "t");
    }

    [Fact]
    public void ValidateRejectsCyclesForeignParentsAndEmptyNames()
    {
        var all = Sample();
        var cyc = all[0].Clone(); cyc["parent_id"] = "a1";
        Assert.Equal("A project cannot be placed inside itself or one of its subprojects.", ProjectTree.Validate(cyc, all[0], Me, all));
        var self = all[3].Clone(); self["parent_id"] = "b";
        Assert.NotNull(ProjectTree.Validate(self, all[3], Me, all));
        var foreign = all[3].Clone(); foreign["parent_id"] = "missing";
        Assert.Equal("Choose an available parent project that you own.", ProjectTree.Validate(foreign, all[3], Me, all));
        var blank = all[3].Clone(); blank["name"] = "  ";
        Assert.Equal("Give the project a name.", ProjectTree.Validate(blank, all[3], Me, all));
        var ok = all[3].Clone(); ok["parent_id"] = "a";
        Assert.Null(ProjectTree.Validate(ok, all[3], Me, all));
        var rename = all[3].Clone(); rename["name"] = "Gamma";
        Assert.Null(ProjectTree.Validate(rename, all[3], "someone-else", all));
    }

    // ---- Ordering ----

    [Fact]
    public void ShiftingSwapsAmongSiblingsAndKeepsOtherPositions()
    {
        var all = Sample();
        var order = new ProjectTree.Ordering(all);
        Assert.Equal(new[] { "a1", "a2" }, order.Siblings("a1"));
        Assert.Equal(new[] { "a", "a2", "a1", "b", "z" }, order.Shifting("a1", 1));
        Assert.Equal(new[] { "b", "a1", "a2", "a", "z" }, order.Shifting("a", 1));
        Assert.Equal(new[] { "a", "a1", "a2", "b", "z" }, order.Shifting("a", -1));
        Assert.False(order.CanShift("a", -1)); Assert.True(order.CanShift("a", 1));
        var mutation = Assert.Single(order.Shift("b", -1));
        Assert.Equal(Mutation.Order, mutation.Method);
        Assert.Equal(new[] { "b", "a1", "a2", "a", "z" }, mutation.OrderIds);
        var even = new[] { P("x", "X", order: 0), P("y", "Y", order: 1) };
        Assert.Empty(new ProjectTree.Ordering(even).Shift("x", -1));
    }

    [Fact]
    public void ShiftingAProjectThatIsNotActiveIsStale()
        => Assert.Throws<StaleListException>(() => new ProjectTree.Ordering(Sample()).Shifting("z", 1));

    // ---- Deleting ----

    [Fact]
    public void DeletingAProjectMovesTasksToInboxDeletesSectionsAndFreesSubprojects()
    {
        var all = Sample();
        var tasks = new[] { R.Task("t1", ("project_id", "a"), ("section_id", "s1")), R.Task("t2", ("project_id", "a")), R.Task("t3", ("project_id", "b")) };
        var sections = new[] { R.Named("s1", "Plan", ("project_id", "a")), R.Named("s2", "Other", ("project_id", "b")) };
        var favorites = new[] { R.O(("id", "project:a")), R.O(("id", "project:b")) };
        var plan = ProjectDeletion.Plan(all[0], tasks, sections, all, favorites);
        Assert.Equal((2, 1, 2), (plan.Tasks, plan.Sections, plan.Subprojects));
        Assert.Equal("Its 2 tasks will move to the Inbox. Its 1 section will be deleted. Its 2 subprojects will stay, at the top level.", plan.Describe());
        var byTable = plan.Edits.GroupBy(e => e.Table).ToDictionary(g => g.Key, g => g.ToList());
        Assert.Equal(2, byTable["projects"].Count(e => e.Method == Mutation.Patch));
        Assert.All(byTable["projects"].Where(e => e.Method == Mutation.Patch), e => { Assert.Null(e.Fields["parent_id"]); Assert.False(e.Fields["ancestor_archived"]!.GetValue<bool>()); });
        Assert.Equal(new[] { "t1", "t2" }, byTable["tasks"].Select(e => e.RecordId));
        Assert.All(byTable["tasks"], e => { Assert.Null(e.Fields["project_id"]); Assert.Null(e.Fields["section_id"]); });
        Assert.Equal("s1", Assert.Single(byTable["sections"]).RecordId);
        Assert.Equal("project:a", Assert.Single(byTable["favorites"]).RecordId);
        Assert.Equal(Mutation.Delete, plan.Edits.Last().Method);
        Assert.Equal("a", plan.Edits.Last().RecordId);
    }

    [Fact]
    public void DeletingAProjectMovesParentsBeforeTheirSubtasks()
    {
        var all = Sample();
        // Subtasks listed before their parent, and a grandchild first of all.
        var tasks = new[] { R.Task("grand", ("project_id", "a"), ("parent_id", "child")), R.Task("child", ("project_id", "a"), ("parent_id", "top")), R.Task("top", ("project_id", "a")), R.Task("solo", ("project_id", "a")) };
        var plan = ProjectDeletion.Plan(all[0], tasks, [], all, []);
        Assert.Equal(new[] { "top", "solo", "child", "grand" }, plan.Edits.Where(e => e.Table == "tasks").Select(e => e.RecordId));
    }

    [Fact]
    public void DescribeHandlesAnEmptyProject()
        => Assert.Equal("It has no tasks.", new ProjectDeletion([], 0, 0, 0).Describe());

    [Fact]
    public void InverseRestoresDeletedRowsAndPatchedFields()
    {
        var all = Sample();
        var tasks = new[] { R.Task("t1", ("project_id", "b"), ("section_id", "s1")) };
        var plan = ProjectDeletion.Plan(all[3], tasks, [R.Named("s1", "Plan", ("project_id", "b"))], all, []);
        var inverse = OrganizeEdits.Inverse(plan.Edits);
        Assert.Equal(Mutation.Post, inverse[0].Method); Assert.Equal("projects", inverse[0].Table); Assert.Equal("b", inverse[0].RecordId);
        var back = inverse.Single(e => e.Table == "tasks");
        Assert.Equal("b", back.Fields["project_id"]!.GetValue<string>());
        Assert.Equal("s1", back.Fields["section_id"]!.GetValue<string>());
        Assert.Equal(plan.Edits.Count, inverse.Count);
    }

    [Fact]
    public void NonTaskEditsCarryFieldBaselinesOnly()
    {
        var edit = OrganizeEdits.Patch("projects", Sample()[0], new JsonObject { ["name"] = "X" });
        Assert.Equal("projects", edit.Table);
        Assert.Equal(new[] { "name" }, edit.Baseline!.Select(k => k.Key));
    }

    [Fact]
    public void DeletingALabelRemovesItFromTasksAndKeepsOthers()
    {
        var labels = new[] { R.Named("l1", "focus"), R.Named("l2", "errand") };
        var tasks = new[] { R.Task("t1", ("labels", R.A("l1", "l2"))), R.Task("t2", ("labels", R.A("l2"))), R.Task("t3", ("labels", R.A("l1"))) };
        var plan = LabelDeletion.Plan(labels[0], tasks, labels, [R.O(("id", "label:l1"))]);
        Assert.Equal(2, plan.Tasks);
        var t1 = plan.Edits.Single(e => e.RecordId == "t1");
        Assert.Equal(new[] { "l2" }, ((JsonArray)t1.Fields["labels"]!).Select(n => n!.GetValue<string>()));
        Assert.Empty(((JsonArray)plan.Edits.Single(e => e.RecordId == "t3").Fields["labels"]!));
        Assert.Contains(plan.Edits, e => e.Table == "favorites");
        Assert.Equal("l1", plan.Edits.Last().RecordId);
        Assert.Equal("It will be removed from 2 tasks. The tasks stay.", plan.Describe());
    }

    [Fact]
    public void DeletingASectionKeepsItsTasksInTheProject()
    {
        var tasks = new[] { R.Task("t1", ("project_id", "a"), ("section_id", "s1")), R.Task("t2", ("project_id", "a")) };
        var edits = SectionPlans.Delete(R.Named("s1", "Plan", ("project_id", "a")), tasks);
        Assert.Equal(new[] { "t1", "s1" }, edits.Select(e => e.RecordId));
        Assert.Null(edits[0].Fields["section_id"]);
        Assert.False(edits[0].Fields.ContainsKey("project_id"));
    }

    [Fact]
    public void SectionsAreCreatedAtTheEndAndMoveOnePlace()
    {
        var sections = new[] { R.O(("id", "s1"), ("project_id", "a"), ("order_index", 0)), R.O(("id", "s2"), ("project_id", "a"), ("order_index", 1)), R.O(("id", "s3"), ("project_id", "b"), ("order_index", 0)) };
        var row = SectionPlans.Create(Me, "a", " New ", sections);
        Assert.Equal("New", row.Str("name")); Assert.Equal(2, row.Int("order_index"));
        Assert.Equal(new[] { "s2", "s1" }, SectionPlans.Moved(sections, "a", "s1", 1));
        Assert.Equal(new[] { "s1", "s2" }, SectionPlans.Moved(sections, "a", "s1", -1));
    }

    [Fact]
    public void ArchivingIsANoOpWhenAlreadyInThatState()
    {
        var all = Sample();
        Assert.Null(ProjectArchive.Set(all[0], false));
        Assert.True(ProjectArchive.Set(all[0], true)!.Fields["is_archived"]!.GetValue<bool>());
        Assert.False(ProjectArchive.Set(all[4], false)!.Fields["is_archived"]!.GetValue<bool>());
    }

    // ---- Filters ----

    static FilterContext Context() => new()
    {
        Projects = [R.Named("work-id", "Work Admin", ("user_id", Me)), R.Named("home-id", "Home", ("user_id", Me))],
        Sections = [R.Named("s-id", "Next steps", ("project_id", "work-id"))], Labels = [R.Named("l-id", "waiting")], UserId = Me, Collaborators = [],
    };

    [Fact]
    public void CheckReportsValidAndInvalidExpressions()
    {
        var c = Context();
        var good = FilterEditing.Check("today & p1", c, false);
        Assert.True(good.Valid); Assert.Contains("priority 1", good.Summary, StringComparison.OrdinalIgnoreCase);
        var bad = FilterEditing.Check("project:\"Nope\"", c, false);
        Assert.False(bad.Valid); Assert.False(string.IsNullOrEmpty(bad.Error));
        Assert.False(FilterEditing.Check("   ", c, false).Valid);
        Assert.False(FilterEditing.Check("today AND (", c, false).Valid);
    }

    [Fact]
    public void ExpressionOfReadsTheStoredQueryBack()
    {
        var c = Context();
        var view = R.O(("id", "v"), ("query_ast", FilterRule.And(FilterRule.Pred("today"), FilterRule.Pred("priority", "1")).Document()));
        var text = FilterEditing.ExpressionOf(view, c);
        Assert.True(FilterEditing.Check(text, c, false).Valid);
        Assert.Equal("today", FilterEditing.ExpressionOf(null, c));
        Assert.Equal("", FilterEditing.ExpressionOf(R.O(("id", "v"), ("query_ast", "garbage")), c));
    }

    [Fact]
    public void MatchesCountsWhatTheSavedListWouldShow()
    {
        var c = Context();
        var tasks = new List<JsonObject>
        {
            R.Task("t1", ("due_date", "2026-12-05"), ("priority", 1), ("project_id", "work-id")), R.Task("t2", ("due_date", "2026-12-05"), ("priority", 3)),
            R.Task("t3", ("due_date", "2026-12-09"), ("priority", 1)), R.Task("t4", ("due_date", "2026-12-05"), ("priority", 1), ("completed", true)),
        };
        var source = new ListSource { Tasks = tasks, Projects = c.Projects, Sections = c.Sections, Labels = c.Labels, UserId = Me, Context = c };
        var rule = FilterEditing.Check("today & p1", c, false).Rule!;
        var open = FilterEditing.Matches(rule, false, source, "2026-12-05", "UTC", R.T("2026-12-05T10:00:00Z"));
        Assert.Equal(new[] { "t1" }, R.Ids(open));
        var all = FilterEditing.Matches(rule, true, source, "2026-12-05", "UTC", R.T("2026-12-05T10:00:00Z"));
        Assert.Equal(new[] { "t1", "t4" }.OrderBy(x => x), R.Ids(all).OrderBy(x => x));
    }

    [Fact]
    public void CompletionsSuggestKeywordsAndNames()
    {
        var c = Context();
        Assert.Contains(FilterCompletions.For("tod", 3, c), x => x.Replacement == "today");
        Assert.DoesNotContain(FilterCompletions.For("today", 5, c), x => x.Replacement == "today");
        var project = FilterCompletions.For("today & #wor", 12, c).Single();
        Assert.Equal("project:\"Work Admin\"", project.Replacement);
        Assert.Equal(("today & project:\"Work Admin\"", 28), FilterCompletions.Apply("today & #wor", project));
        Assert.Equal("label:\"waiting\"", FilterCompletions.For("@w", 2, c).Single().Replacement);
        Assert.Equal("section:\"Next steps\"", FilterCompletions.For("/ne", 3, c).Single().Replacement);
        Assert.Equal("project-tree:\"Home\"", FilterCompletions.For("##ho", 4, c).Single().Replacement);
        var typed = FilterCompletions.For("project:ho", 10, c).Single();
        Assert.Equal(0, typed.Start); Assert.Equal("project:\"Home\"", typed.Replacement);
        Assert.Equal(2, FilterCompletions.For("project:", 8, c).Count);
        var quoted = FilterCompletions.For("project:\"Wo", 11, c).Single();
        Assert.Equal(("project:\"Work Admin\"", 20), FilterCompletions.Apply("project:\"Wo", quoted));
        Assert.Empty(FilterCompletions.For("", 0, c));
    }

    [Fact]
    public void CompletionsSkipArchivedProjects()
    {
        var c = Context(); c.Projects.Add(R.Named("old", "Old stuff", ("is_archived", true)));
        Assert.DoesNotContain(FilterCompletions.For("#old", 4, c), x => x.Label == "Old stuff");
    }
}
