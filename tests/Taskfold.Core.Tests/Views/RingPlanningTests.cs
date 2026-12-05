using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.LT;

namespace Taskfold.Core.Tests.Views;

/// <summary>"Plan Into the Ring" and "Fix it…": what a drop on the ring previews and writes, and what Fix it moves.</summary>
public class RingPlanningTests
{
    static readonly TimeZoneInfo C = RingFixtures.C;
    static readonly DateOnly Friday = Day("2026-11-13");
    const string Key = "2026-11-13";

    static JsonObject T(string id, int? minutes, string? date = Key, string project = "p", bool done = false, string? time = null)
        => RingFixtures.Task(id, minutes, project, date, time, done);

    static TodayRing Ring(IEnumerable<JsonObject> tasks) => DayPlan.TodayRing(tasks.ToList(), new List<PlannerEvent>(), Friday, new WorkingHours(), C);

    [Fact]
    public void Only_open_ordinary_tasks_not_already_planned_today_can_be_planned()
    {
        var tasks = new[] { T("a", 30, null), T("b", 30, Key), T("c", 30, "2026-11-14"), T("d", 30, null, done: true), T("a2", 20, "2026-11-01") };
        Assert.Equal(["a", "c", "a2"], RingPlanning.Plannable(["a", "b", "c", "d", "a2", "a", "missing"], tasks, Friday, C).Select(t => t.Id()).ToArray());
    }

    [Fact]
    public void Planning_one_task_moves_it_to_today_with_the_estimate_in_the_message()
    {
        var tasks = new[] { T("a", 45, null) };
        var plan = RingPlanning.PlanIntoToday(["a"], tasks, Friday, C)!;
        Assert.Equal("Planned “Task a” for today · 45m", plan.Toast);
        Assert.Equal("a", plan.FirstId);
        Assert.Equal(Key, plan.Edits.Single().Fields.Str("due_date"));
    }

    [Fact]
    public void Planning_several_tasks_is_one_plan_and_nothing_to_plan_is_null()
    {
        var tasks = new[] { T("a", 45, null), T("b", 15, "2026-11-14") };
        var plan = RingPlanning.PlanIntoToday(["a", "b"], tasks, Friday, C)!;
        Assert.Equal("Planned 2 tasks for today", plan.Toast);
        Assert.Equal(2, plan.Edits.Count);
        Assert.Null(RingPlanning.PlanIntoToday(["zzz"], tasks, Friday, C));
        Assert.Null(RingPlanning.PlanIntoToday(["x"], [T("x", 10, Key)], Friday, C));
    }

    [Fact]
    public void A_task_held_over_the_ring_previews_its_estimate_as_a_ghost_segment()
    {
        var existing = new[] { T("e", 120) };
        var ring = Ring(existing);
        var held = T("n", 45, null);
        var preview = RingPlanning.Preview(ring, [held])!;
        Assert.Equal("n", preview.GhostId);
        Assert.Equal(45, preview.AddedMinutes);
        Assert.Equal(ring.PlannedMinutes + 45, preview.Ring.PlannedMinutes);
        Assert.StartsWith("Drop to plan · +45m", preview.Tooltip);
        Assert.Null(RingPlanning.Preview(ring, []));
    }

    [Fact]
    public void Several_held_tasks_add_up_and_one_without_an_estimate_has_no_ghost()
    {
        var ring = Ring([T("e", 60)]);
        Assert.Equal(75, RingPlanning.Preview(ring, [T("a", 45, null), T("b", 30, null)])!.AddedMinutes);
        Assert.Null(RingPlanning.Preview(ring, [T("c", null, null)])!.GhostId);
    }

    static List<JsonObject> Overbooked() => [T("a", 300), T("b", 120), T("c", 90, time: null)];

    [Fact]
    public void Fix_it_suggests_the_smallest_set_and_moves_it_to_tomorrow()
    {
        var tasks = Overbooked();
        var ring = Ring(tasks);
        Assert.True(ring.OverMinutes > 0);
        var fix = RingPlanning.Fix(tasks, ring, Friday, C);
        Assert.NotEmpty(fix);
        var plan = RingPlanning.FixOverbooked(fix, At("2026-11-13", "10:00"), C)!;
        Assert.All(plan.Edits, e => Assert.Equal("2026-11-14", e.Fields.Str("due_date")));
        Assert.Equal(DayPlan.OverflowFixToast(fix), plan.Toast);
        var after = tasks.Select(t => plan.Edits.FirstOrDefault(e => e.RecordId == t.Id()) is { } e ? Merge(t, e.Fields) : t).ToList();
        Assert.True(Ring(after).OverMinutes < ring.OverMinutes);
    }

    [Fact]
    public void Fix_it_has_nothing_to_do_on_a_day_within_its_hours_or_with_no_tasks()
    {
        var tasks = new[] { T("a", 60) };
        Assert.Empty(RingPlanning.Fix(tasks, Ring(tasks), Friday, C));
        Assert.Null(RingPlanning.FixOverbooked([], At("2026-11-13", "10:00"), C));
    }

    static DateTimeOffset At(string day, string hhmm) => RingFixtures.At(day, hhmm);
}
