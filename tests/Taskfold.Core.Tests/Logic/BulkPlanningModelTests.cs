using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class BulkPlanningModelTests
{
    static JsonObject Task(string id, string? deadline = null, object? minutes = null, string? due = null, string? time = null)
    {
        var t = new JsonObject { ["id"] = id, ["title"] = "Task " + id, ["deadline_date"] = deadline, ["due_date"] = due, ["due_time"] = time };
        t["duration_minutes"] = minutes switch { null => null, int i => JsonValue.Create(i), double d => JsonValue.Create(d), string s => JsonValue.Create(s), _ => null };
        return t;
    }

    [Fact]
    public void ChangedCountCountsOnlyTasksThatDiffer()
    {
        var tasks = new[] { Task("a", "2026-11-12"), Task("b", "2026-11-13"), Task("c") };
        var fields = BulkPlanningField.Deadline.Fields("2026-11-12", "", false);
        Assert.Equal(2, BulkPlanningModel.ChangedCount(tasks, fields));
        Assert.Equal(new[] { "b", "c" }, BulkPlanningModel.Changing(tasks, fields).Select(t => t.Id()));
        Assert.Equal(0, BulkPlanningModel.ChangedCount(new[] { Task("a") }, BulkPlanningField.Deadline.Fields(null, "", true)));
    }

    [Fact]
    public void EstimateChangeComparesNumbersNotText()
    {
        var tasks = new[] { Task("a", minutes: 30), Task("b", minutes: 45) };
        Assert.Equal(1, BulkPlanningModel.ChangedCount(tasks, BulkPlanningField.Estimate.Fields(null, "30", false)));
        Assert.Equal(2, BulkPlanningModel.ChangedCount(tasks, BulkPlanningField.Estimate.Fields(null, "", true)) );
    }

    [Fact]
    public void SharedValueStartsTheDialogOnWhatTheTasksAlreadyHave()
    {
        Assert.Equal(new DateOnly(2026, 11, 12), BulkPlanningModel.SharedDeadline(new[] { Task("a", "2026-11-12"), Task("b", "2026-11-12") }));
        Assert.Null(BulkPlanningModel.SharedDeadline(new[] { Task("a", "2026-11-12"), Task("b") }));
        Assert.Equal(45, BulkPlanningModel.SharedMinutes(new[] { Task("a", minutes: 45), Task("b", minutes: 45) }));
        Assert.Null(BulkPlanningModel.SharedMinutes(new[] { Task("a", minutes: 45), Task("b", minutes: 30) }));
        Assert.Null(BulkPlanningModel.SharedMinutes(new[] { Task("a", minutes: 0) }));
        Assert.Null(BulkPlanningModel.SharedMinutes(new[] { Task("a", minutes: 2.5) }));
    }

    [Fact]
    public void CurrentValuesReadLikeTheMac()
    {
        Assert.Equal("No deadline", BulkPlanningModel.CurrentValue(Task("a"), BulkPlanningField.Deadline));
        Assert.Equal("Deadline · 12 Nov 2026", BulkPlanningModel.CurrentValue(Task("a", "2026-11-12"), BulkPlanningField.Deadline));
        Assert.Equal("No estimate", BulkPlanningModel.CurrentValue(Task("a"), BulkPlanningField.Estimate));
        Assert.Equal("Estimate · 30 min", BulkPlanningModel.CurrentValue(Task("a", minutes: 30), BulkPlanningField.Estimate));
        Assert.Equal("Estimate needs review", BulkPlanningModel.CurrentValue(Task("a", minutes: 99999), BulkPlanningField.Estimate));
        Assert.Equal("No planned date", BulkPlanningModel.Planned(Task("a")));
        Assert.Equal("Planned · 12 Nov 2026 · 09:30", BulkPlanningModel.Planned(Task("a", due: "2026-11-12", time: "09:30:00")));
    }

    [Fact]
    public void SummaryAndLabels()
    {
        Assert.Equal("2 of 3 tasks will change.", BulkPlanningModel.ChangeSummary(2, 3, true));
        Assert.Equal("1 of 1 task will change.", BulkPlanningModel.ChangeSummary(1, 1, true));
        Assert.Equal("The selected tasks already match this choice.", BulkPlanningModel.ChangeSummary(0, 3, true));
        Assert.Equal("Deadlines set", BulkPlanningModel.Label(BulkPlanningField.Deadline, false));
        Assert.Equal("Deadlines cleared", BulkPlanningModel.Label(BulkPlanningField.Deadline, true));
        Assert.Equal("Estimates updated", BulkPlanningModel.Label(BulkPlanningField.Estimate, false));
        Assert.Equal("Estimates cleared", BulkPlanningModel.Label(BulkPlanningField.Estimate, true));
    }

    [Theory]
    [InlineData("0", false)] [InlineData("1", true)] [InlineData("10080", true)] [InlineData("10081", false)]
    [InlineData("", false)] [InlineData("abc", false)] [InlineData("-5", false)] [InlineData(" 25 ", true)]
    public void MinutesProblem(string text, bool ok) => Assert.Equal(ok, BulkPlanningModel.MinutesProblem(text) is null);
}
