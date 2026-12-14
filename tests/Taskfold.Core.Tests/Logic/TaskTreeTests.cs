using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.TT;

namespace Taskfold.Core.Tests;

/// <summary>Port of TaskTreeTests.swift (the TaskCache test is skipped: the cache type is not ported).</summary>
public class TaskTreeTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    static JsonObject R(string id, string? parent = null, double? order = null, string? project = "p", string? section = null, string user = "u",
        bool completed = false, string? title = null, string created = "2026-01-01T00:00:00Z", params (string, JsonNode?)[] extra)
    {
        var o = Obj(("id", id), ("user_id", user), ("title", title ?? id), ("completed", completed), ("created_at", created),
            ("task_generation", "gen-" + id), ("completion_version", 0), ("project_id", project), ("section_id", section),
            ("parent_id", parent), ("child_order", order.HasValue ? Num(order.Value) : null));
        foreach (var (k, v) in extra) o[k] = v;
        return o;
    }

    static List<JsonObject> Apply(List<TreeEdit> list, List<JsonObject> tasks) => TaskTree.Apply(TaskTree.Edits(list, tasks), tasks);
    static List<JsonObject> Chain(int count) => Enumerable.Range(0, count).Select(i => R("c" + i, i == 0 ? null : "c" + (i - 1), i == 0 ? null : 1)).ToList();
    static List<JsonObject> Sample() => [R("root"), R("b", "root", 2), R("a", "root", 1), R("a1", "a", 1), R("a2", "a", 2), R("other")];
    static RowEdit Tree(string id, params (string, JsonNode?)[] f) => Patch(id, Obj(f));

    // index
    [Fact]
    public void ChildrenSortByOrderThenCreatedThenId()
    {
        var tasks = new List<JsonObject>
        {
            R("p"), R("z", "p", 1, created: "2026-01-02T00:00:00Z"), R("y", "p", 1, created: "2026-01-01T00:00:00Z"),
            R("x", "p", 1, created: "2026-01-01T00:00:00Z"), R("w", "p", 0.5), R("n", "p"),
        };
        Assert.Equal(["w", "x", "y", "z", "n"], Ids(new TaskTree(tasks).Children("p")));
    }

    [Fact]
    public void ParentDepthDescendantsBreadcrumb()
    {
        var tree = new TaskTree(Sample());
        Assert.Equal("a", tree.ParentId("a1")); Assert.Null(tree.ParentId("root"));
        Assert.Equal(2, tree.Depth("a2")); Assert.Equal(0, tree.Depth("root"));
        Assert.Equal(["a", "a1", "a2", "b"], Ids(tree.Descendants("root")));
        Assert.Equal(["root", "a"], Ids(tree.Breadcrumb("a1")));
        Assert.Equal(2, tree.Height("root"));
        Assert.Equal(["root", "other"], Ids(tree.Roots));
    }

    [Fact]
    public void IdsAreCaseInsensitiveAndOrphansAreRoots()
    {
        var tree = new TaskTree([R("AA"), R("bb", "aa", 1), R("cc", "missing", 1)]);
        Assert.Equal(["bb"], Ids(tree.Children("aa")));
        Assert.Equal(["AA", "cc"], Ids(tree.Roots)); Assert.Null(tree.ParentId("cc"));
    }

    [Fact]
    public void CycleAndSelfParentDoNotHang()
    {
        var tree = new TaskTree([R("a", "b", 1), R("b", "a", 1), R("s", "s", 1)]);
        Assert.True(tree.Descendants("a").Count <= 2);
        Assert.Single(tree.Ancestors("a"));
        Assert.Null(tree.ParentId("s"));
    }

    [Fact]
    public void ChildProgressCountsAllDescendantsAndSkipsHeadings()
    {
        var tasks = new List<JsonObject>
        {
            R("p"), R("c1", "p", 1, completed: true), R("c2", "p", 2), R("h", "p", 3, extra: ("is_heading", true)), R("g", "c2", 1, completed: true),
        };
        var tree = new TaskTree(tasks);
        Assert.Equal((2, 3), tree.ChildProgress("p")); Assert.Equal((1, 2), tree.DirectChildProgress("p"));
        Assert.Equal((0, 0), tree.ChildProgress("g"));
    }

    // validation
    static void AssertFails(List<RowEdit> changes, List<JsonObject> tasks, TaskTreeFailureCode code)
        => Assert.Equal(code, Assert.Throws<TaskTreeException>(() => TaskTree.Validate(changes, tasks)).Code);

    [Fact]
    public void ValidateRejectsMissingParentSelfParentAndCycle()
    {
        AssertFails([Tree("other", ("parent_id", "ghost"), ("child_order", 1))], Sample(), TaskTreeFailureCode.MissingParent);
        Assert.Equal("23503", new TaskTreeException(TaskTreeFailureCode.MissingParent, "", "").ServerCode);
        AssertFails([Tree("other", ("parent_id", "other"))], Sample(), TaskTreeFailureCode.SelfParent);
        AssertFails([Tree("root", ("parent_id", "a1"), ("child_order", 1))], Sample(), TaskTreeFailureCode.Cycle);
        TaskTree.Validate([Tree("other", ("parent_id", "a1"), ("child_order", 1))], Sample());
    }

    [Fact]
    public void ValidateAllowsTenAncestorsAndRejectsEleven()
    {
        var tasks = Chain(11); // c0 root ... c10 has ten ancestors
        TaskTree.Validate([Tree("c10", ("child_order", 2))], tasks);
        var deeper = tasks.Append(R("extra")).ToList();
        AssertFails([Tree("extra", ("parent_id", "c10"), ("child_order", 1))], deeper, TaskTreeFailureCode.TooDeep);
    }

    [Fact]
    public void ValidateCountsTheMovedSubtreesHeight()
    {
        var tasks = Chain(8).Concat([R("x"), R("y", "x", 1), R("z", "y", 1), R("w", "z", 1)]).ToList();
        // x's subtree is 3 levels tall; c7 has 7 ancestors, so x at depth 8 puts w at depth 11.
        AssertFails([Tree("x", ("parent_id", "c7"), ("child_order", 1))], tasks, TaskTreeFailureCode.TooDeep);
        TaskTree.Validate([Tree("x", ("parent_id", "c6"), ("child_order", 1))], tasks);
    }

    [Fact]
    public void ValidateRequiresSameProjectSectionOrUser()
    {
        var tasks = new List<JsonObject>
        {
            R("p", section: "s1"), R("q", section: "s2"), R("n1", project: null), R("n2", project: null), R("n3", project: null, user: "other"), R("pj", project: "p2"),
        };
        AssertFails([Tree("q", ("parent_id", "p"), ("child_order", 1))], tasks, TaskTreeFailureCode.DifferentContainer);
        AssertFails([Tree("pj", ("parent_id", "p"), ("child_order", 1))], tasks, TaskTreeFailureCode.DifferentContainer);
        TaskTree.Validate([Tree("n2", ("parent_id", "n1"), ("child_order", 1))], tasks);
        AssertFails([Tree("n3", ("parent_id", "n1"), ("child_order", 1))], tasks, TaskTreeFailureCode.DifferentContainer);
    }

    [Fact]
    public void ValidateJudgesTheStateAfterAWholeBatch()
    {
        // A parent created in the same batch, and a parent and its child moving together.
        var create = RowEdit.Insert(R("new"));
        TaskTree.Validate([create, Tree("other", ("parent_id", "new"), ("child_order", 1))], Sample());
        TaskTree.Validate(new[] { "root", "a", "a1", "a2", "b" }.Select(id => Patch(id, Obj(("section_id", "s9")))).ToList(), Sample());
    }

    [Fact]
    public void ParentMoveCascadesButAChildAloneCannotLeave()
    {
        TaskTree.Validate([Tree("root", ("project_id", "p2"), ("section_id", "s2"))], Sample());
        AssertFails([Tree("a", ("project_id", "p2"))], Sample(), TaskTreeFailureCode.DifferentContainer);
    }

    [Fact]
    public void DeletingAParentNeedsItsChildren()
    {
        AssertFails([Delete("a")], Sample(), TaskTreeFailureCode.ChildrenRemain);
        TaskTree.Validate(TaskTree.DeletionExpansion("a", Sample()), Sample());
        TaskTree.Validate([Delete("other")], Sample());
    }

    [Fact]
    public void ChangesThatCannotAffectStructureAreSkipped()
    {
        TaskTree.Validate([Tree("a1", ("title", "x"))], [R("a1", "ghost", 1)]);
        TaskTree.Validate([Tree("a", ("parent_id", null), ("child_order", null))], [R("a")]);
    }

    // fractional ordering
    [Fact]
    public void MidpointAndAppend()
    {
        Assert.Equal(1, TaskTree.Midpoint(null, null)); Assert.Equal(3, TaskTree.Midpoint(2, null));
        Assert.Equal(1, TaskTree.Midpoint(null, 2)); Assert.Equal(1.5, TaskTree.Midpoint(1, 2));
        Assert.Equal(3, new TaskTree(Sample()).NextOrder("root")); Assert.Equal(1, new TaskTree(Sample()).NextOrder("other"));
    }

    [Fact]
    public void MoveBetweenSiblingsUsesTheMidpoint()
    {
        var tasks = new List<JsonObject> { R("p"), R("a", "p", 1), R("b", "p", 2), R("m") };
        var result = new TaskTree(tasks).Move("m", "p", TreePosition.After("a"));
        Assert.Equal([new TreeEdit("m", Obj(("parent_id", "p"), ("child_order", 1.5)))], result);
        Assert.Equal(["a", "m", "b"], Ids(new TaskTree(Apply(result, tasks)).Children("p")));
        SameNode(Num(0), new TaskTree(tasks).Move("m", "p", TreePosition.First)[0].Fields["child_order"]);
        SameNode(Num(3), new TaskTree(tasks).Move("m", "p", TreePosition.Last)[0].Fields["child_order"]);
        SameNode(Num(1.5), new TaskTree(tasks).Move("m", "p", TreePosition.Before("b"))[0].Fields["child_order"]);
    }

    [Fact]
    public void CrowdedNeighboursRenumberEverySibling()
    {
        var tasks = new List<JsonObject> { R("p"), R("a", "p", 1), R("b", "p", 1 + 1e-9), R("c", "p", 5), R("m") };
        var plan = new TaskTree(tasks).Move("m", "p", TreePosition.After("a"));
        Assert.Equal(new HashSet<string> { "m", "b", "c" }, plan.Select(e => e.Id).ToHashSet());
        var after = new TaskTree(Apply(plan, tasks));
        Assert.Equal(["a", "m", "b", "c"], Ids(after.Children("p")));
        Assert.Equal<double?>([1, 2, 3, 4], after.Children("p").Select(TaskTree.ChildOrder).ToList());
    }

    [Fact]
    public void RootsHaveNoChildOrder()
    {
        var plan = new TaskTree(Sample()).MakeTask("a");
        Assert.Equal([new TreeEdit("a", Obj(("parent_id", null), ("child_order", null)))], plan);
    }

    // indent / outdent / make a task
    [Fact]
    public void IndentMakesTheTaskTheLastChildOfItsPreviousSibling()
    {
        var tree = new TaskTree(Sample());
        var plan = tree.Indent("b");
        Assert.Equal([new TreeEdit("b", Obj(("parent_id", "a"), ("child_order", 3)))], plan);
        Assert.Equal(["a1", "a2", "b"], Ids(new TaskTree(Apply(plan, Sample())).Children("a")));
        Assert.Equal(TaskTreeFailureCode.NoPreviousSibling, Assert.Throws<TaskTreeException>(() => tree.Indent("a")).Code);
        // A root takes its previous displayed root.
        var root = tree.Indent("other", "root");
        SameNode(Row.Str("root"), root[0].Fields["parent_id"]); SameNode(Num(3), root[0].Fields["child_order"]);
    }

    [Fact]
    public void IndentRefusesToGoPastTenLevels()
    {
        var tasks = Chain(11).Append(R("s")).ToList();
        var withSibling = tasks.Select(t => t.Id() == "c10" ? R("c10", "c9", 2) : t).Append(R("c10a", "c9", 1)).ToList();
        Assert.Equal(TaskTreeFailureCode.TooDeep, Assert.Throws<TaskTreeException>(() => new TaskTree(withSibling).Indent("c10")).Code);
    }

    [Fact]
    public void OutdentBecomesTheNextSiblingOfItsOldParent()
    {
        var tasks = Sample();
        var plan = new TaskTree(tasks).Outdent("a1");
        Assert.Single(plan); SameNode(Row.Str("root"), plan[0].Fields["parent_id"]); SameNode(Num(1.5), plan[0].Fields["child_order"]);
        Assert.Equal(["a", "a1", "b"], Ids(new TaskTree(Apply(plan, tasks)).Children("root")));
        var toRoot = new TaskTree(tasks).Outdent("a");
        Assert.Equal([new TreeEdit("a", Obj(("parent_id", null), ("child_order", null)))], toRoot);
        Assert.Equal(TaskTreeFailureCode.NotNested, Assert.Throws<TaskTreeException>(() => new TaskTree(tasks).Outdent("root")).Code);
    }

    [Fact]
    public void MakeItATaskKeepsItsSubtree()
    {
        var after = new TaskTree(Apply(new TaskTree(Sample()).MakeTask("a"), Sample()));
        Assert.Null(after.ParentId("a")); Assert.Equal(["a1", "a2"], Ids(after.Children("a")));
        Assert.Equal(TaskTreeFailureCode.NotNested, Assert.Throws<TaskTreeException>(() => new TaskTree(Sample()).MakeTask("other")).Code);
    }

    [Fact]
    public void MovingAParentInsideItsOwnSubtreeFails()
        => Assert.Equal(TaskTreeFailureCode.Cycle, Assert.Throws<TaskTreeException>(() => new TaskTree(Sample()).Move("root", "a1")).Code);

    [Fact]
    public void EditsBecomeMutationsWithBaselines()
    {
        var list = TaskTree.Edits([new TreeEdit("b", Obj(("child_order", 9)))], Sample());
        Assert.Equal("PATCH", list[0].Method);
        SameNode(Num(2), list[0].Baseline!["child_order"]); SameNode(Row.Str("gen-b"), list[0].Baseline!["task_generation"]);
    }

    // project and section moves
    [Fact]
    public void CascadeLocalMovesDescendantsAndClearsAssignees()
    {
        var tasks = Sample(); tasks[3] = R("a1", "a", 1, extra: ("assigned_to", "someone"));
        var plan = TaskTree.CascadeLocal([Tree("root", ("project_id", "p2"), ("section_id", "s2"))], tasks);
        Assert.Equal(new HashSet<string> { "a", "a1", "a2", "b" }, plan.Select(e => e.Id).ToHashSet());
        var a1 = plan.First(e => e.Id == "a1");
        SameNode(Row.Str("p2"), a1.Fields["project_id"]); SameNode(Row.Str("s2"), a1.Fields["section_id"]);
        Assert.True(a1.Fields.ContainsKey("assigned_to")); Assert.Null(a1.Fields["assigned_to"]);
        Assert.False(plan.First(e => e.Id == "a").Fields.ContainsKey("assigned_to"));
        Assert.Empty(TaskTree.CascadeLocal([Tree("root", ("title", "x"))], tasks));
        var sectionOnly = TaskTree.CascadeLocal([Tree("root", ("section_id", "s3"))], tasks);
        Assert.False(sectionOnly[0].Fields.ContainsKey("project_id")); Assert.False(sectionOnly[0].Fields.ContainsKey("assigned_to"));
    }

    [Fact]
    public void MovingAChildToAnotherProjectDetachesItAndMovesItsSubtree()
    {
        var plan = new TaskTree(Sample()).MoveToProject("a", "p2", null);
        var result = Apply(plan, Sample());
        Assert.Equal(new HashSet<string> { "a", "a1", "a2" }, plan.Select(e => e.Id).ToHashSet());
        var tree = new TaskTree(result);
        Assert.Null(tree.ParentId("a")); Assert.Equal("p2", tree.Task("a1")!.StrOr("project_id")); Assert.Equal(2, tree.Children("a").Count);
        TaskTree.Validate(TaskTree.Edits(plan, Sample()), Sample());
        // A root move keeps no parent edit.
        Assert.False(new TaskTree(Sample()).MoveToProject("root", "p2", null)[0].Fields.ContainsKey("parent_id"));
    }

    // completion
    static TreeCompletionPlan CompletedPlan(string id, List<JsonObject> tasks)
        => TaskTree.PlanCompletion(tasks.First(t => t.Id() == id), tasks, Now, TimeZoneInfo.Utc)!;

    [Fact]
    public void CompletingAParentCompletesOpenDescendantsOnly()
    {
        var tasks = Sample(); tasks[2] = R("a", "root", 1, completed: true);
        tasks.Add(R("h", "root", 9, extra: ("is_heading", true)));
        var plan = CompletedPlan("root", tasks);
        Assert.Equal(new HashSet<string> { "a1", "a2", "b" }, plan.Cascaded.ToHashSet());
        Assert.Equal("root", plan.Edits[0].RecordId);
        var after = TaskTree.Apply(plan.Edits, tasks);
        foreach (var id in new[] { "root", "a1", "a2", "b" }) Assert.True(Row.Completed(after.First(t => t.Id() == id)), id);
        Assert.False(Row.Completed(after.First(t => t.Id() == "h"))); Assert.False(Row.Completed(after.First(t => t.Id() == "other")));
        var stamp = plan.Edits[0].Fields["completed_at"];
        Assert.NotNull(stamp);
        Assert.True(plan.Edits.Skip(1).All(e => Row.Eq(e.Fields["completed_at"], stamp)));
    }

    [Fact]
    public void UndoOfACascadeRestoresEveryRecordExactly()
    {
        var tasks = Sample();
        var plan = CompletedPlan("root", tasks);
        var after = TaskTree.Apply(plan.Edits, tasks);
        var restored = TaskTree.Apply(plan.Inverse, after);
        SameRows(Normalized(tasks), Normalized(restored));
        Assert.Equal(plan.Edits.Count, plan.Inverse.Count);
    }

    [Fact]
    public void ReopeningAChildReopensCompletedAncestors()
    {
        var tasks = Sample().Select(t => t.Id() is "root" or "a" or "a1"
            ? R(t.Id(), t.StrOr("parent_id").Length == 0 ? null : t.StrOr("parent_id"), TaskTree.ChildOrder(t), completed: true) : t).ToList();
        var plan = CompletedPlan("a1", tasks);
        Assert.Equal(new HashSet<string> { "a", "root" }, plan.Cascaded.ToHashSet());
        var after = TaskTree.Apply(plan.Edits, tasks);
        Assert.False(Row.Completed(after.First(t => t.Id() == "a1"))); Assert.False(Row.Completed(after.First(t => t.Id() == "a"))); Assert.False(Row.Completed(after.First(t => t.Id() == "root")));
        Assert.Equal(tasks.Select(Row.Completed), TaskTree.Apply(plan.Inverse, after).Select(Row.Completed));
    }

    [Fact]
    public void CompletingAChildLeavesItsParentAlone()
    {
        var plan = CompletedPlan("a1", Sample());
        Assert.Equal(["a1"], plan.Edits.Select(e => e.RecordId).ToList()); Assert.Empty(plan.Cascaded);
    }

    [Fact]
    public void CompletionEntryPointReturnsTheSharedPlanShape()
    {
        var tasks = Sample();
        var plan = TaskTree.Completion(tasks[0], tasks, Now, TimeZoneInfo.Utc)!;
        Assert.Equal(Ids(tasks.Where(t => t.Id() is "a" or "a1" or "a2" or "b")).OrderBy(x => x), plan.Cascaded.OrderBy(x => x));
        var heading = R("hd", extra: ("is_heading", true));
        Assert.Null(TaskTree.Completion(heading, [heading], Now, TimeZoneInfo.Utc));
    }

    static List<JsonObject> Recurring(List<JsonObject> tasks) => tasks.Select(t =>
        t.Id() == "root" ? R("root", extra: [("is_recurring", true), ("recurrence_pattern", Obj(("type", "daily"))), ("due_date", "2026-10-31")]) :
        t.Id() == "a1" ? R("a1", "a", 1, extra: [("due_date", "2026-11-02"), ("comments", Arr("c"))]) : t).ToList();

    [Fact]
    public void RecurringParentCreatesDeterministicSuccessorChildrenParentFirst()
    {
        var tasks = Recurring(Sample());
        var plan = CompletedPlan("root", tasks); var again = CompletedPlan("root", tasks);
        var posts = plan.Edits.Where(e => e.Method == "POST").ToList();
        Assert.Equal(5, posts.Count); // successor + a, a1, a2, b
        var successor = posts[0];
        Assert.NotEqual("root", successor.RecordId);
        Assert.Equal(posts.Select(p => p.RecordId), again.Edits.Where(e => e.Method == "POST").Select(p => p.RecordId));
        Assert.Equal(5, posts.Select(p => p.RecordId).Distinct().Count());
        SameNode(Row.Str(successor.RecordId), posts[1].Fields["parent_id"]);
        var a = posts.First(p => p.Fields.StrOr("title") == "a"); var a1 = posts.First(p => p.Fields.StrOr("title") == "a1");
        SameNode(Row.Str(a.RecordId), a1.Fields["parent_id"]);
        Assert.True(posts.FindIndex(p => p.RecordId == a.RecordId) < posts.FindIndex(p => p.RecordId == a1.RecordId));
        SameNode(Row.Flag(false), a1.Fields["completed"]); SameNode(Arr(), a1.Fields["comments"]);
        Assert.True(a1.InsertOnly);
        // The copies keep their own reminders; the automatic default is only for a time the user just gave.
        Assert.All(posts.Skip(1), p => Assert.False(p.ApplyReminderDefaults));
        Assert.Equal(TaskTree.SuccessorChildId(successor.RecordId, "a1"), a1.RecordId);
        // The new tree validates against the old one.
        TaskTree.Validate(plan.Edits, tasks);
        var after = new TaskTree(TaskTree.Apply(plan.Edits, tasks));
        Assert.Equal(4, after.Descendants(successor.RecordId).Count); Assert.Equal(0, after.Descendants(successor.RecordId).Count(Row.Completed));
    }

    [Fact]
    public void SuccessorChildrenShiftTheirDatesWithTheParent()
    {
        var tasks = Recurring(Sample());
        var plan = CompletedPlan("root", tasks);
        var successorDue = plan.Edits.First(e => e.Method == "POST").Fields.StrOr("due_date");
        Assert.True(string.CompareOrdinal(successorDue, "2026-10-31") > 0);
        var a1 = plan.Edits.First(e => e.Method == "POST" && e.Fields.StrOr("title") == "a1");
        Assert.True(string.CompareOrdinal(a1.Fields.StrOr("due_date"), "2026-11-02") > 0);
    }

    [Fact]
    public void RecurringUndoDeletesSuccessorsChildrenFirstAndIsExact()
    {
        var tasks = Recurring(Sample());
        var plan = CompletedPlan("root", tasks);
        var after = TaskTree.Apply(plan.Edits, tasks);
        var deletes = plan.Inverse.Where(e => e.Method == "DELETE").ToList();
        Assert.Equal(5, deletes.Count);
        Assert.Equal(plan.Edits.First(e => e.Method == "POST").RecordId, deletes[^1].RecordId); // the successor parent is deleted last
        Assert.All(deletes, d => Assert.NotNull(d.Baseline));
        var tree = new TaskTree(after);
        for (var index = 0; index < deletes.Count; index++)
        {
            var later = deletes.Skip(index + 1).Select(d => d.RecordId).ToHashSet();
            Assert.True(tree.Descendants(deletes[index].RecordId).All(d => !later.Contains(d.Id())), "children go before their parent");
        }
        SameRows(Normalized(tasks), Normalized(TaskTree.Apply(plan.Inverse, after)));
    }

    [Fact]
    public void SuccessorRowsAreIdempotent()
    {
        var tasks = Recurring(Sample());
        var first = CompletedPlan("root", tasks);
        var existing = tasks.Concat(first.Edits.Where(e => e.Method == "POST" && !e.Fields.StrOr("title").StartsWith("root")).Select(e => e.Fields.Clone())).ToList();
        var successor = first.Edits.First(e => e.Method == "POST");
        Assert.Empty(TaskTree.SuccessorRows(tasks[0], successor, existing, null, Now, TimeZoneInfo.Utc));
    }

    // deletion
    [Fact]
    public void DeletionExpansionIsDeepestFirstWithFullBaselines()
    {
        var list = TaskTree.DeletionExpansion("root", Sample());
        Assert.Equal("root", list[^1].RecordId);
        Assert.Equal(new HashSet<string> { "root", "a", "a1", "a2", "b" }, list.Select(e => e.RecordId).ToHashSet());
        var tree = new TaskTree(Sample());
        var depths = list.Select(e => tree.Depth(e.RecordId)).ToList();
        Assert.Equal(depths.OrderByDescending(d => d), depths);
        foreach (var change in list) { Assert.Equal("DELETE", change.Method); SameRow(Sample().First(t => t.Id() == change.RecordId), change.Baseline!); }
        Assert.Empty(TaskTree.DeletionExpansion("nope", Sample()));
        Assert.Equal(["other"], TaskTree.DeletionExpansion("other", Sample()).Select(e => e.RecordId).ToList());
    }

    [Fact]
    public void DeletionUndoRecreatesParentFirstAndRestoresEverything()
    {
        var undo = TaskTree.DeletionUndo("root", Sample());
        Assert.Equal("root", undo[0].RecordId);
        Assert.All(undo, u => { Assert.Equal("POST", u.Method); Assert.True(u.InsertOnly); });
        var tree = new TaskTree(Sample());
        var depths = undo.Select(u => tree.Depth(u.RecordId)).ToList();
        Assert.Equal(depths.OrderBy(d => d), depths);
        var deleted = TaskTree.Apply(TaskTree.DeletionExpansion("root", Sample()), Sample());
        Assert.Equal(["other"], Ids(deleted));
        var restored = TaskTree.Apply(undo, deleted).OrderBy(r => r.Id(), StringComparer.Ordinal).ToList();
        SameRows(Sample().OrderBy(r => r.Id(), StringComparer.Ordinal), restored);
        TaskTree.Validate(undo, deleted);
    }

    [Fact]
    public void InverseOfPatchRestoresPreviousValues()
    {
        var change = Tree("b", ("title", "new"), ("child_order", 7), ("missing_before", "x"));
        var back = TaskTree.Inverse([change], Sample());
        Assert.Single(back);
        SameNode(Row.Str("b"), back[0].Fields["title"]); SameNode(Num(2), back[0].Fields["child_order"]);
        Assert.True(back[0].Fields.ContainsKey("missing_before")); Assert.Null(back[0].Fields["missing_before"]);
    }
}
