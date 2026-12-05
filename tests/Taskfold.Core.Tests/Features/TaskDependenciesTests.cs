using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of TaskDependenciesTests.swift (pure parts).</summary>
public class TaskDependenciesTests
{
    static JsonObject Task(string id, string? title = null, bool completed = false) => R.O(("id", id), ("user_id", "owner"), ("title", title ?? "Task " + id), ("completed", completed));
    static JsonObject Dep(string task, string blocker) => R.O(("id", TaskDependencies.Id(task, blocker)), ("user_id", "owner"), ("task_id", task), ("blocked_by_task_id", blocker));
    static List<DependencyEdge> Edges(params (string, string)[] pairs) => pairs.Select(p => new DependencyEdge(p.Item1, p.Item2)).ToList();

    [Fact] public void SelfBlockIsRejectedEvenWithDifferentCase() => Assert.Equal(DependencyRejection.SelfBlock, TaskDependencies.Rejection("A", "a", []));
    [Fact] public void DuplicateIsRejected() => Assert.Equal(DependencyRejection.Duplicate, TaskDependencies.Rejection("b", "a", Edges(("a", "b"))));
    [Fact] public void DirectCycleIsRejected() => Assert.Equal(DependencyRejection.Cycle, TaskDependencies.Rejection("b", "a", Edges(("b", "a"))));

    [Fact]
    public void TransitiveCycleIsRejected()
    {
        var chain = Edges(("b", "c"), ("c", "d"), ("d", "a"));
        Assert.Equal(DependencyRejection.Cycle, TaskDependencies.Rejection("b", "a", chain));
        Assert.Null(TaskDependencies.Rejection("z", "a", chain));
    }

    [Fact]
    public void DiamondIsNotACycle()
    {
        var diamond = Edges(("a", "b"), ("a", "c"), ("b", "d"));
        Assert.Null(TaskDependencies.Rejection("d", "c", diamond));
        Assert.Null(TaskDependencies.Rejection("c", "b", diamond));
    }

    [Fact]
    public void WalkTerminatesOnExistingLoopData()
    {
        var loop = Edges(("x", "y"), ("y", "x"));
        Assert.Null(TaskDependencies.Rejection("x", "a", loop));
        Assert.False(TaskDependencies.Reaches("x", "a", loop));
    }

    [Fact] public void EmptyIdentifiersAreUnavailable() => Assert.Equal(DependencyRejection.Unavailable, TaskDependencies.Rejection("", "a", []));

    [Fact]
    public void CapAllowsTenAndRejectsTheEleventh()
    {
        var current = new List<DependencyEdge>();
        for (var i = 1; i <= TaskDependencies.MaximumBlockers; i++)
        {
            Assert.Null(TaskDependencies.Rejection($"b{i}", "a", current));
            current.Add(new DependencyEdge("a", $"b{i}"));
        }
        Assert.Equal(10, TaskDependencies.MaximumBlockers);
        Assert.Equal(DependencyRejection.TooMany, TaskDependencies.Rejection("b11", "a", current));
        Assert.Null(TaskDependencies.Rejection("b1", "other", current));
    }

    [Fact]
    public void TaskIsHiddenUntilEveryBlockerIsCompleted()
    {
        var deps = new List<JsonObject> { Dep("a", "b"), Dep("a", "c") };
        Assert.Equal(["a"], TaskDependencies.BlockedTaskIds([Task("a"), Task("b"), Task("c", completed: true), Task("d")], deps));
        Assert.Empty(TaskDependencies.BlockedTaskIds([Task("a"), Task("b", completed: true), Task("c", completed: true), Task("d")], deps));
    }

    [Fact] public void DeletedOrUnreadableBlockerDoesNotHide() => Assert.Empty(TaskDependencies.BlockedTaskIds([Task("a")], [Dep("a", "ghost")]));

    [Fact]
    public void OneOpenBlockerAmongManyKeepsTheTaskHidden()
        => Assert.Equal(["a"], TaskDependencies.BlockedTaskIds([Task("a"), Task("b", completed: true), Task("c")], [Dep("a", "b"), Dep("a", "c")]));

    [Fact]
    public void IdentifiersCompareCaseInsensitively()
    {
        var blocked = TaskDependencies.BlockedTaskIds([Task("AAAA"), Task("BBBB")], [Dep("aaaa", "bbbb")]);
        Assert.Equal(["aaaa"], blocked);
        Assert.Equal(["CCCC"], TaskDependencies.Visible([Task("AAAA"), Task("CCCC")], blocked, false).Select(r => r.Id()));
    }

    [Fact]
    public void VisibilityFilterHonoursTheToggle()
    {
        var rows = new List<JsonObject> { Task("a"), Task("b") };
        Assert.Equal(["b"], TaskDependencies.Visible(rows, new HashSet<string> { "a" }, false).Select(r => r.Id()));
        Assert.Equal(["a", "b"], TaskDependencies.Visible(rows, new HashSet<string> { "a" }, true).Select(r => r.Id()));
        Assert.Equal(["a", "b"], TaskDependencies.Visible(rows, new HashSet<string>(), false).Select(r => r.Id()));
    }

    [Fact]
    public void MalformedAndSelfRowsAreIgnored()
    {
        var bad = new List<JsonObject> { R.O(("id", "1"), ("task_id", "a")), Dep("a", "a"), R.O(("id", "2"), ("task_id", ""), ("blocked_by_task_id", "b")) };
        Assert.Empty(TaskDependencies.Edges(bad));
        Assert.Empty(TaskDependencies.BlockedTaskIds([Task("a"), Task("b")], bad));
    }

    [Fact]
    public void UnreadableBlockerIsNamedGenerically()
    {
        var lines = TaskDependencies.BlockerLines("a", [Dep("a", "secret"), Dep("a", "b")], [Task("a"), Task("b", "Draft brief")]);
        Assert.Equal(["Draft brief", "a task you can't see"], lines.Select(l => l.Title).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(lines, l => l.Title.Contains("secret"));
        Assert.Equal(TaskDependencies.HiddenBlockerTitle, lines.First(l => !l.Readable).Title);
    }

    [Fact]
    public void IndicatorNeverNamesUnreadableBlockerAndIgnoresIt()
        => Assert.Null(TaskDependencies.Indicator(TaskDependencies.BlockerLines("a", [Dep("a", "secret")], [Task("a")]), null));

    [Fact]
    public void BlockerLinesOnlyCoverTheRequestedTask()
        => Assert.Single(TaskDependencies.BlockerLines("a", [Dep("a", "b"), Dep("c", "b")], [Task("a"), Task("b"), Task("c")]));

    [Fact]
    public void CandidatesExcludeSelfExistingBlockersAndLoops()
    {
        var tasks = new List<JsonObject> { Task("a", "Write report"), Task("b", "Write outline"), Task("c", "Write intro"), Task("d", "Write summary"), Task("e", "Done thing", true) };
        var deps = new List<JsonObject> { Dep("d", "a"), Dep("a", "b") };
        Assert.Equal(["c"], TaskDependencies.Candidates("a", "write", tasks, deps).Select(t => t.Id()));
        Assert.DoesNotContain("e", TaskDependencies.Candidates("a", "", tasks, deps).Select(t => t.Id()));
    }

    [Fact]
    public void CandidatesAreEmptyAtTheCap()
    {
        var blockers = Enumerable.Range(1, 10).Select(i => Task($"b{i}")).ToList();
        var deps = Enumerable.Range(1, 10).Select(i => Dep("a", $"b{i}")).ToList();
        Assert.Empty(TaskDependencies.Candidates("a", "task", new[] { Task("a"), Task("extra") }.Concat(blockers).ToList(), deps));
    }

    [Fact]
    public void RowIdentityIsStableAndOrdered()
    {
        Assert.Equal(TaskDependencies.Id("A", "B"), TaskDependencies.Id("a", "b"));
        Assert.NotEqual(TaskDependencies.Id("a", "b"), TaskDependencies.Id("b", "a"));
        Assert.True(FeatureSupport.IsUuid(TaskDependencies.Id("a", "b")));
        Assert.Equal("ce0284b4-b887-862e-8c93-ec68d0702ce2", TaskDependencies.Id("a", "b")); // value produced by the Swift implementation
    }

    [Fact]
    public void WaitingOnNormalisation()
    {
        Assert.Null(TaskDependencies.NormalizedWaitingOn("  \n\t "));
        Assert.Equal("Anna's reply", TaskDependencies.NormalizedWaitingOn("  Anna's \n  reply "));
        Assert.Equal(TaskDependencies.MaximumWaitingOnLength, TaskDependencies.NormalizedWaitingOn(new string('é', 300))!.EnumerateRunes().Count());
    }

    [Fact]
    public void IndicatorWordingForBlockedWaitingAndBoth()
    {
        var one = TaskDependencies.BlockerLines("a", [Dep("a", "b")], [Task("a"), Task("b", "Draft brief")]);
        Assert.Equal(new DependencyIndicator("lock", "Blocked by Draft brief"), TaskDependencies.Indicator(one, null));
        Assert.Equal(new DependencyIndicator("hourglass", "Waiting on Anna's reply"), TaskDependencies.Indicator([], "Anna's reply"));
        Assert.Equal("Blocked by Draft brief. Waiting on Anna", TaskDependencies.Indicator(one, "Anna")?.Label);
        var two = TaskDependencies.BlockerLines("a", [Dep("a", "b"), Dep("a", "c")], [Task("a"), Task("b"), Task("c")]);
        Assert.Equal("Blocked by 2 tasks", TaskDependencies.Indicator(two, "  ")?.Label);
        Assert.Null(TaskDependencies.Indicator([], null));
    }

    [Fact]
    public void CompletedBlockerNoLongerShowsAnIndicator()
        => Assert.Null(TaskDependencies.Indicator(TaskDependencies.BlockerLines("a", [Dep("a", "b")], [Task("a"), Task("b", completed: true)]), null));

    [Fact]
    public void IndexAgreesWithTheStandaloneFunctions()
    {
        var tasks = new List<JsonObject> { Task("a"), Task("b"), Task("c", completed: true), Task("d"), Task("e") };
        var deps = new List<JsonObject> { Dep("a", "b"), Dep("a", "c"), Dep("d", "c"), Dep("e", "ghost") };
        var index = new TaskDependencies.DependencyIndex(tasks, deps);
        Assert.Equal(TaskDependencies.BlockedTaskIds(tasks, deps), index.Blocked); Assert.Equal(["a"], index.Blocked);
        Assert.Equal(TaskDependencies.BlockerLines("a", deps, tasks), index.Lines("A"));
        Assert.Equal(["a task you can't see"], index.Lines("e").Select(l => l.Title));
        Assert.True(index.IsBlocked("A")); Assert.False(index.IsBlocked("d"));
    }

    [Fact]
    public void EmptyIndexHidesNothing()
    {
        Assert.Empty(TaskDependencies.DependencyIndex.Empty.Blocked);
        Assert.Empty(new TaskDependencies.DependencyIndex([R.O(("id", "a"))], []).Lines("a"));
    }

    [Fact]
    public void AddAndRemoveBuildStableRows()
    {
        var add = TaskDependencies.Add("A", "B", "owner", DateTimeOffset.FromUnixTimeSeconds(0));
        Assert.True(add.InsertOnly); Assert.Equal(TaskDependencies.Id("a", "b"), add.RecordId);
        Assert.Equal("1970-01-01T00:00:00Z", add.Fields.Str("created_at"));
        Assert.Equal("DELETE", TaskDependencies.Remove("a", "b").Method);
    }
}
