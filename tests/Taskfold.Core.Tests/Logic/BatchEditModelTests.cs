using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class BatchEditModelTests
{
    static JsonObject Task(string id, int priority = 4, string? due = null, string? time = null, string? deadline = null, string project = "", params string[] labels)
    {
        var t = new JsonObject { ["id"] = id, ["priority"] = priority, ["due_date"] = due, ["due_time"] = time, ["deadline_date"] = deadline, ["project_id"] = project };
        var array = new JsonArray();
        foreach (var l in labels) array.Add(l);
        t["labels"] = array;
        return t;
    }

    static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void ASharedValueIsShownOnceAndDifferingValuesAreMixed()
    {
        var same = BatchEditModel.Priority([Task("a", 1), Task("b", 1)]);
        Assert.False(same.IsMixed);
        Assert.Equal("P1", same.Text);

        var mixed = BatchEditModel.Priority([Task("a", 4), Task("b", 2), Task("c", 1)]);
        Assert.True(mixed.IsMixed);
        Assert.Equal("Mixed  · P1, P2, None", mixed.Text);
    }

    [Fact]
    public void NothingSetIsNone()
    {
        var summary = BatchEditModel.Deadline([Task("a"), Task("b")], Day);
        Assert.True(summary.IsNone);
        Assert.Equal("None", summary.Text);
    }

    [Fact]
    public void WhenCountsAnUndatedTaskAsADifferentValueAndKeepsTheHintShort()
    {
        var tasks = new[] { Task("a", due: "2026-12-01"), Task("b"), Task("c", due: "2026-12-02", time: "09:30:00"), Task("d", due: "2026-12-03"), Task("e", due: "2026-12-04") };
        var summary = BatchEditModel.When(tasks, Day, System.Globalization.CultureInfo.GetCultureInfo("en-GB"));
        Assert.True(summary.IsMixed);
        Assert.Equal("Mixed  · 2026-12-01, 2026-12-02 09:30, 2026-12-03", summary.Text);
    }

    [Fact]
    public void WhenShowsTheTimeInTheRegionalPatternLikeTheRestOfTheApp()
    {
        var tasks = new[] { Task("a", due: "2026-12-01", time: "09:30:00"), Task("b", due: "2026-12-01", time: "09:30:00") };
        Assert.Equal("2026-12-01 09.30", BatchEditModel.When(tasks, Day, System.Globalization.CultureInfo.GetCultureInfo("da-DK")).Text);
    }

    [Fact]
    public void ProjectsAreTheDistinctProjectIds()
    {
        Assert.Single(BatchEditModel.Projects([Task("a", project: "p1"), Task("b", project: "P1")]));
        Assert.Equal(2, BatchEditModel.Projects([Task("a", project: "p1"), Task("b")]).Count);
    }

    [Fact]
    public void LabelsSplitIntoThoseOnEveryTaskAndThoseOnSome()
    {
        var tasks = new[] { Task("a", labels: ["x", "y"]), Task("b", labels: ["x"]), Task("c", labels: ["x", "z"]) };
        var labels = BatchEditModel.Labels(tasks, ["z", "y", "x", "unused"]);
        Assert.Equal(new[] { "x" }, labels.Shared);
        Assert.Equal(new[] { ("z", 1), ("y", 1) }, labels.Partial);
    }

    [Fact]
    public void LabelPatchAddsAndRemovesOnlyWhereItChangesSomething()
    {
        var has = Task("a", labels: ["x"]);
        var lacks = Task("b");
        Assert.Null(BatchEditModel.LabelPatch(has, "x", true));
        Assert.Null(BatchEditModel.LabelPatch(lacks, "x", false));
        Assert.Equal(new[] { "x", "y" }, BatchEditModel.LabelPatch(has, "y", true)!["labels"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Empty(BatchEditModel.LabelPatch(has, "x", false)!["labels"]!.AsArray());
    }

    [Fact]
    public void TitleAndStripTextRead()
    {
        Assert.Equal("4 tasks", BatchEditModel.Title(4));
        Assert.Equal("Added #deep-work to 3 tasks", BatchEditModel.LabelSummary("deep-work", true, 3));
        Assert.Equal("Removed #deep-work from 1 task", BatchEditModel.LabelSummary("deep-work", false, 1));
    }
}
