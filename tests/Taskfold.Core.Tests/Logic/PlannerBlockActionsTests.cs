using System.Text.Json.Nodes;
using Taskfold.Core;
using Xunit;

namespace Taskfold.Core.Tests.Logic;

public class PlannerBlockActionsTests
{
    static readonly TimeZoneInfo Cph = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");

    static JsonObject Task(string id, string title, string? date = "2026-03-10", string? time = null, int? minutes = null, string? project = null, bool done = false, bool heading = false) => new()
    {
        ["id"] = id, ["title"] = title, ["due_date"] = date, ["due_time"] = time, ["duration_minutes"] = minutes, ["project_id"] = project,
        ["completed"] = done, ["is_heading"] = heading, ["time_zone"] = null, ["scheduled_at"] = null,
    };

    static JsonObject Project(string id, string name) => new() { ["id"] = id, ["name"] = name };

    [Fact]
    public void CatalogListsOpenOrdinaryTasksOnly()
    {
        var tasks = new[] { Task("a", "Write report"), Task("b", "Done thing", done: true), Task("c", "A heading", heading: true), Task("d", "Call Sam") };
        var page = PlannerTaskCatalog.Search(tasks, [], [], "", 40, Cph);
        Assert.Equal(2, page.Total);
        Assert.DoesNotContain(page.Options, o => o.Id is "b" or "c");
    }

    [Fact]
    public void CatalogSearchesTitleAndProjectAndPages()
    {
        var tasks = new[] { Task("a", "Write report", project: "p1"), Task("b", "Call Sam", project: "p2"), Task("c", "Sam's report", project: "p2") };
        var projects = new[] { Project("p1", "Website"), Project("p2", "Home") };
        Assert.Equal(["c"], PlannerTaskCatalog.Search(tasks, projects, [], "sam report", 40, Cph).Options.Select(o => o.Id));
        Assert.Equal(["b", "c"], PlannerTaskCatalog.Search(tasks, projects, [], "home", 40, Cph).Options.Select(o => o.Id).OrderBy(x => x));
        var page = PlannerTaskCatalog.Search(tasks, projects, [], "", 1, Cph);
        Assert.Single(page.Options); Assert.Equal(3, page.Total);
        Assert.Equal("Inbox", PlannerTaskCatalog.Search([Task("z", "Loose")], [], [], "", 5, Cph).Options[0].Location);
    }

    [Fact]
    public void CatalogPutsUntimedTasksFirst()
    {
        var tasks = new[] { Task("a", "Aaa", time: "09:00", minutes: 30), Task("b", "Bbb") };
        Assert.Equal(["b", "a"], PlannerTaskCatalog.Search(tasks, [], [], "", 40, Cph).Options.Select(o => o.Id));
    }

    [Fact]
    public void NudgeMovesByFifteenMinutesAndHasNothingToMoveWithoutATime()
    {
        var task = Task("a", "A", time: "09:00");
        var fields = PlannerBlockActions.NudgeFields(task, 15, Cph)!;
        Assert.Equal("09:15", fields["due_time"]!.GetValue<string>());
        Assert.Equal("08:45", PlannerBlockActions.NudgeFields(task, -15, Cph)!["due_time"]!.GetValue<string>());
        Assert.Null(PlannerBlockActions.NudgeFields(Task("b", "B"), 15, Cph));
    }

    [Fact]
    public void NudgeCrossesMidnightIntoTheNextDay()
    {
        var fields = PlannerBlockActions.NudgeFields(Task("a", "A", time: "23:50"), 15, Cph)!;
        Assert.Equal("2026-03-11", fields["due_date"]!.GetValue<string>());
        Assert.Equal("00:05", fields["due_time"]!.GetValue<string>());
    }

    [Fact]
    public void RemoveTimeKeepsTheDayAndClearsTheClock()
    {
        var fields = PlannerBlockActions.RemoveTimeFields(Task("a", "A", time: "09:00"), new DateOnly(2026, 3, 12));
        Assert.Equal("2026-03-10", fields["due_date"]!.GetValue<string>());
        Assert.Null(fields["due_time"]); Assert.Null(fields["time_zone"]); Assert.Null(fields["scheduled_at"]);
        Assert.True(fields.ContainsKey("due_time"));
    }

    [Fact]
    public void ResizeStepsTheEstimateAndRefusesWithoutOne()
    {
        Assert.Equal(45, PlannerBlockActions.ResizeFields(Task("a", "A", time: "09:00", minutes: 30), 15)!["duration_minutes"]!.GetValue<long>());
        Assert.Equal(1, PlannerBlockActions.ResizeFields(Task("a", "A", time: "09:00", minutes: 5), -15)!["duration_minutes"]!.GetValue<long>());
        Assert.Null(PlannerBlockActions.ResizeFields(Task("a", "A", time: "09:00"), 15));
    }

    [Fact]
    public void ScheduleSavesStartFixedZoneAndEstimate()
    {
        var task = Task("a", "A");
        var start = new DateTimeOffset(2026, 3, 10, 14, 30, 40, TimeSpan.FromHours(1));
        Assert.True(PlannerBlockActions.TrySchedule(task, start, false, 45, Cph, out var floating, out _));
        Assert.Equal("14:30", floating!["due_time"]!.GetValue<string>());
        Assert.Null(floating["time_zone"]);
        Assert.Equal(45, floating["duration_minutes"]!.GetValue<long>());
        Assert.True(PlannerBlockActions.TrySchedule(task, start, true, null, Cph, out var fixedFields, out _));
        Assert.Equal("Europe/Copenhagen", fixedFields!["time_zone"]!.GetValue<string>());
        Assert.NotNull(fixedFields["scheduled_at"]);
        Assert.True(fixedFields.ContainsKey("duration_minutes")); Assert.Null(fixedFields["duration_minutes"]);
        Assert.False(PlannerBlockActions.TrySchedule(task, start, false, 20000, Cph, out _, out var error));
        Assert.Contains("1 minute and 7 days", error);
    }
}
