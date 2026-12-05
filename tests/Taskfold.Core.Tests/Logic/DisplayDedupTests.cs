using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.TT;

namespace Taskfold.Core.Tests;

/// <summary>Port of DisplayDedupTests.swift (TaskTreeDisplay: outline, flat rows, counts).</summary>
public class DisplayDedupTests
{
    static JsonObject R(string id, string? parent = null, double? order = null, bool completed = false, string? due = null, bool heading = false)
    {
        var o = Obj(("id", id), ("title", "T-" + id), ("completed", completed), ("project_id", "p"), ("user_id", "u"));
        if (parent is not null) o["parent_id"] = parent;
        if (order is { } v) o["child_order"] = Num(v);
        if (due is not null) o["due_date"] = due;
        if (heading) o["is_heading"] = true;
        return o;
    }

    static List<JsonObject> Rows() => [R("r1"), R("c1", "r1", 1, due: "2026-11-16"), R("c2", "r1", 2, completed: true), R("g1", "c1", 1, due: "2026-11-17"), R("r2"), R("h", "r2", 1, heading: true)];

    [Fact]
    public void OutlineNestsChildrenUnderRootsDepthFirst()
    {
        var outline = TaskTreeDisplay.Outline(Rows());
        Assert.Equal(["r1", "c1", "g1", "c2", "r2", "h"], outline.Select(o => o.Record.Id()).ToList());
        Assert.Equal([0, 1, 2, 1, 0, 1], outline.Select(o => o.Depth).ToList());
        Assert.Equal([true, true, false, false, true, false], outline.Select(o => o.HasChildren).ToList());
    }

    [Fact]
    public void OutlineHidesCollapsedSubtreesAndCompletedRows()
    {
        var collapsed = TaskTreeDisplay.Outline(Rows(), new HashSet<string> { "R1" });
        Assert.Equal(["r1", "r2", "h"], collapsed.Select(o => o.Record.Id()).ToList()); Assert.True(collapsed[0].IsCollapsed);
        Assert.Equal(["r1", "c1", "g1", "r2", "h"], TaskTreeDisplay.Outline(Rows(), includeCompleted: false).Select(o => o.Record.Id()).ToList());
        Assert.False(TaskTreeDisplay.Outline(Rows(), new HashSet<string> { "c2" })[3].IsCollapsed, "a leaf cannot collapse");
    }

    [Fact]
    public void OutlineNeverShowsARowTwice()
    {
        var duplicated = Rows().Concat([R("c1", "r1", 1), R("R1")]);
        var ids = TaskTreeDisplay.Outline(duplicated).Select(o => o.Record.Id()).ToList();
        Assert.Equal(ids.Count, ids.Select(i => i.ToLowerInvariant()).Distinct().Count());
        Assert.Equal(["r1", "c1", "g1", "c2", "r2", "h"], ids);
    }

    [Fact]
    public void OrphansAppearAtTheTopLevel()
        => Assert.Equal([0, 0], TaskTreeDisplay.Outline([R("a"), R("lost", "gone", 1)]).Select(o => o.Depth).ToList());

    [Fact]
    public void FlatListsShowEveryDatedTaskOnceWithItsBreadcrumb()
    {
        var rows = Rows(); var tree = new TaskTree(rows);
        var matches = new List<JsonObject> { rows[3], rows[1], rows[3], rows[0] };
        var flat = TaskTreeDisplay.Flat(matches, tree, datedOnly: true);
        Assert.Equal(["g1", "c1"], flat.Select(f => f.Record.Id()).ToList());
        Assert.Equal(["r1", "c1"], Ids(flat[0].Breadcrumb)); Assert.Equal("T-r1 › T-c1", flat[0].BreadcrumbText);
        Assert.Equal("↳ T-c1", flat[0].ParentLine); Assert.Equal("↳ T-r1", flat[1].ParentLine);
        var undated = TaskTreeDisplay.Flat(rows, tree);
        Assert.Equal(6, undated.Count); Assert.Null(undated[0].ParentLine); Assert.Equal("", undated[0].BreadcrumbText);
    }

    [Fact]
    public void FlatListKeepsAParentAndItsChildBothWhenBothMatch()
    {
        var rows = Rows();
        Assert.Equal(["r1", "c1"], TaskTreeDisplay.Flat([rows[0], rows[1]], new TaskTree(rows)).Select(f => f.Record.Id()).ToList());
    }

    [Fact]
    public void DeduplicatedIsCaseInsensitiveAndKeepsTheFirst()
        => Assert.Equal(["A", "b"], Ids(TaskTreeDisplay.Deduplicated([R("A"), R("a"), R("b"), Obj(("title", "no id"))])));

    [Fact]
    public void CountsIncludeSubtasksAndSeparateHeadings()
    {
        var rows = Rows();
        var counts = TaskTreeDisplay.Count(rows);
        Assert.Equal(new TaskTreeDisplay.Counts(4, 1, 1), counts);
        Assert.Equal(5, counts.Total);
        Assert.Equal(5, TaskTreeDisplay.Count(rows.Concat(rows)).Total); // duplicates count once
        var tree = new TaskTree(rows);
        Assert.Equal(3, TaskTreeDisplay.OpenCount("r1", tree)); Assert.Equal(1, TaskTreeDisplay.OpenCount("r2", tree));
        Assert.Equal(0, TaskTreeDisplay.OpenCount("nope", tree));
    }
}
