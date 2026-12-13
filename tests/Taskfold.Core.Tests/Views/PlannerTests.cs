using System.Text.Json.Nodes;
using Taskfold.Core;
using Xunit;

namespace Taskfold.Core.Tests.Views;

public class PlannerTests
{
    static readonly TimeZoneInfo Cph = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
    static readonly DateOnly Day = new(2026, 3, 10);

    static JsonObject Task(string id, string? at, int? minutes = null, int priority = 4) => new()
    {
        ["id"] = id, ["title"] = id, ["priority"] = priority, ["completed"] = false, ["created_at"] = "2026-01-01T00:00:00Z",
        ["scheduled_at"] = at, ["duration_minutes"] = minutes, ["due_date"] = Day.ToString("yyyy-MM-dd"),
    };

    [Fact]
    public void WorkingHoursInterval()
    {
        var hours = new WorkingHours(540, 1020, [1, 2, 3, 4, 5, 6, 7]);
        var r = hours.Interval(Day, Cph)!.Value;
        Assert.Equal(8 * 3600.0, r.Duration);
        Assert.Equal(9, TimeZoneInfo.ConvertTime(r.Start, Cph).Hour);
    }

    [Fact]
    public void WorkingHoursSkipDisabledWeekday()
    {
        var hours = new WorkingHours(540, 1020, [2]);   // Monday only
        Assert.Null(hours.Interval(Day, Cph));         // 2026-03-10 is a Tuesday
    }

    [Fact]
    public void DayBoundsOnSpringForwardIs23Hours()
        => Assert.Equal(23 * 3600.0, PlannerClock.Bounds(new DateOnly(2026, 3, 29), Cph).Duration);

    [Fact]
    public void RoundedUpSnapsToGrid()
    {
        var start = PlannerClock.Bounds(Day, Cph).Start;
        Assert.Equal(start.AddMinutes(10), DayPlan.RoundedUp(start.AddMinutes(6), start));
        Assert.Equal(start.AddMinutes(10), DayPlan.RoundedUp(start.AddMinutes(10), start));
    }

    [Fact]
    public void LanesReuseLowestFreeLane()
    {
        var a = new PlannerEvent("a", "c", "A", "Calendar", T(9, 0), T(10, 0)); var b = new PlannerEvent("b", "c", "B", "Calendar", T(9, 30), T(10, 30)); var c = new PlannerEvent("c", "c", "C", "Calendar", T(10, 0), T(11, 0));
        var items = PlannerTimelineItem.Layout([], [a, b, c], Day, Cph);
        Assert.Equal([0, 1, 0], items.OrderBy(i => i.Minute).ThenBy(i => i.Id).Select(i => i.Lane).ToArray());
        Assert.All(items, i => Assert.Equal(2, i.LaneCount));
    }

    static DateTimeOffset T(int h, int m) => CivilDay.WallTime(Day, h, m, Cph, false)!.Value;
}

public class SchedulePlanTests
{
    static readonly TimeZoneInfo Cph = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
    static readonly DateOnly Day = new(2026, 3, 10);
    static readonly WorkingHours Hours = new(540, 1020, [1, 2, 3, 4, 5, 6, 7]);
    static DateTimeOffset T(int h, int m) => CivilDay.WallTime(Day, h, m, Cph, false)!.Value;

    static JsonObject Task(string id, int? minutes, int priority = 4) => new()
    {
        ["id"] = id, ["title"] = id, ["priority"] = priority, ["completed"] = false, ["created_at"] = "2026-01-01T00:00:00Z",
        ["due_date"] = "2026-03-10", ["duration_minutes"] = minutes,
    };

    [Fact]
    public void PlacesFirstFitAtWorkStart()
    {
        var plan = SchedulePlan.Make([Task("a", 60)], [], Day, Hours, Cph);
        var b = Assert.Single(plan.Blocks);
        Assert.Equal(T(9, 0), b.Start); Assert.Equal(T(10, 0), b.End);
    }

    [Fact]
    public void KeepsBufferAroundMeetings()
    {
        var meeting = new PlannerEvent("m", "c", "Sync", "Calendar", T(9, 30), T(10, 0));
        var plan = SchedulePlan.Make([Task("a", 60)], [meeting], Day, Hours, Cph);
        Assert.Equal(T(10, 5), plan.Blocks[0].Start);
    }

    [Fact]
    public void PriorityOrdersPlacement()
    {
        var plan = SchedulePlan.Make([Task("low", 30, 4), Task("high", 30, 1)], [], Day, Hours, Cph);
        Assert.Equal(["high", "low"], plan.Blocks.Select(b => b.TaskId).ToArray());
    }

    [Fact]
    public void ReasonsForUnplaced()
    {
        var plan = SchedulePlan.Make([Task("none", null), Task("huge", 600)], [], Day, Hours, Cph);
        Assert.Equal(DayPlanSkip.NoEstimate, plan.DidntFit.Single(d => d.TaskId == "none").Reason);
        Assert.Equal(DayPlanSkip.LongerThanAnyGap, plan.DidntFit.Single(d => d.TaskId == "huge").Reason);
        Assert.Equal(SchedulePlan.PlanState.NothingFits, plan.State);
        var off = SchedulePlan.Make([Task("a", 30)], [], Day, null, Cph);
        Assert.Equal(DayPlanSkip.NoWorkingHours, off.DidntFit[0].Reason);
    }

    [Fact]
    public void EveningKeptUnlessAsked()
    {
        var evening = new HashSet<string> { "e" };
        var plan = SchedulePlan.Make([Task("e", 30)], [], Day, Hours, Cph, evening);
        Assert.Equal(DayPlanSkip.Evening, plan.DidntFit[0].Reason);
        var placed = SchedulePlan.Make([Task("e", 30)], [], Day, Hours, Cph, evening, placeEvening: true);
        Assert.True(placed.Blocks[0].Start >= T(17, 0));
    }

    [Fact]
    public void MovingSnapsAndClamps()
    {
        var plan = SchedulePlan.Make([Task("a", 60)], [], Day, Hours, Cph);
        Assert.Equal(T(9, 15), plan.Moving("a", T(9, 17)).Blocks[0].Start);
        Assert.Equal(T(9, 0), plan.Moving("a", T(7, 0)).Blocks[0].Start);
        Assert.Equal(T(16, 0), plan.Moving("a", T(20, 0)).Blocks[0].Start);
        Assert.Same(plan, plan.Moving("zzz", T(10, 0)));
    }

    [Fact]
    public void OverlapsAreFlaggedNotBlocked()
    {
        var plan = SchedulePlan.Make([Task("a", 60)], [], Day, Hours, Cph);
        var withMeeting = plan.WithEvents([new PlannerEvent("m", "c", "Vendor call", "Calendar", T(9, 30), T(10, 30))]);
        Assert.True(withMeeting.IsFlagged("a"));
        Assert.Equal("Overlaps Vendor call · Re-fit", withMeeting.OverlapNotice);
        Assert.Null(plan.OverlapNotice);
    }

    [Fact]
    public void RefitKeepsEarlierBlocksAndRemovedStayOut()
    {
        var tasks = new List<JsonObject> { Task("a", 60), Task("b", 60) };
        var plan = SchedulePlan.Make(tasks, [], Day, Hours, Cph);
        var refit = plan.Refitted(T(10, 0), tasks);
        Assert.Equal(["a", "b"], refit.Blocks.Select(b => b.TaskId).ToArray());
        var removed = plan.Removing("b").Refitted(T(10, 0), tasks);
        Assert.Equal(["a"], removed.Blocks.Select(b => b.TaskId).ToArray());
    }

    [Fact]
    public void HeadlineAndDuration()
    {
        var plan = SchedulePlan.Make([Task("a", 90)], [], Day, Hours, Cph);
        Assert.Equal($"Proposed: 1 block · 1h 30m · done by {TimeFormat.Short(new TimeOnly(10, 30))} · 6h 30m free left", plan.Headline);
        Assert.Equal("45m", SchedulePlan.Duration(45)); Assert.Equal("2h", SchedulePlan.Duration(120));
        Assert.Equal("Nothing to schedule today", SchedulePlan.Make([], [], Day, Hours, Cph).Headline);
    }

    [Fact]
    public void ApplyingWritesStarts()
    {
        var tasks = new List<JsonObject> { Task("a", 30) };
        var plan = SchedulePlan.Make(tasks, [], Day, Hours, Cph);
        var changes = plan.Changes(tasks);
        Assert.Single(changes);
        Assert.Equal("09:00", (string?)SchedulePlan.Applying(plan.AsFit, tasks, Cph)[0]["due_time"]);
    }
}

public class CalendarPeriodsTests
{
    [Fact]
    public void WeekStartsOnConfiguredWeekday()
    {
        var d = new DateOnly(2026, 12, 5); // Saturday
        Assert.Equal(new DateOnly(2026, 11, 30), CalendarPeriods.StartOfWeek(d, DayOfWeek.Monday));
        Assert.Equal(new DateOnly(2026, 11, 29), CalendarPeriods.StartOfWeek(d, DayOfWeek.Sunday));
    }

    [Fact]
    public void PagingAndDayCounts()
    {
        var d = new DateOnly(2026, 12, 5);
        Assert.Equal(new DateOnly(2026, 12, 8), CalendarPeriods.Shift(CalendarMode.ThreeDay, d, 1));
        Assert.Equal(new DateOnly(2026, 11, 1), CalendarPeriods.Shift(CalendarMode.Month, d, -1));
        Assert.Equal(new DateOnly(2027, 1, 1), CalendarPeriods.Shift(CalendarMode.Year, d, 1));
        Assert.Equal(5, CalendarPeriods.Days(CalendarMode.FiveDay, d, DayOfWeek.Monday).Count);
    }

    [Fact]
    public void MonthGridHasSixWeeks()
    {
        var days = CalendarPeriods.MonthDays(new DateOnly(2026, 12, 15), DayOfWeek.Monday);
        Assert.Equal(42, days.Count); Assert.Equal(new DateOnly(2026, 11, 30), days[0]);
        Assert.Equal(12, CalendarPeriods.YearMonths(2026, DayOfWeek.Monday).Count);
    }

    [Fact]
    public void OverflowAndInitials()
    {
        Assert.Equal((3, (string?)null), CalendarPeriods.Overflow(3, 3));
        Assert.Equal((2, "+3 more"), CalendarPeriods.Overflow(5, 3));
        Assert.Equal((1, "+1 more"), CalendarPeriods.Overflow(2, 1));
        Assert.Equal(["M", "T", "W", "T", "F", "S", "S"], CalendarPeriods.WeekdayInitials(DayOfWeek.Monday));
    }

    [Fact]
    public void Titles()
    {
        var d = new DateOnly(2026, 12, 5);
        Assert.Equal("December 2026", CalendarPeriods.Title(CalendarMode.Month, d, DayOfWeek.Monday));
        Assert.Equal("Dec 5, 2026", CalendarPeriods.Title(CalendarMode.Day, d, DayOfWeek.Monday));
        Assert.Equal("Nov 30 – Dec 6, 2026", CalendarPeriods.Title(CalendarMode.Week, d, DayOfWeek.Monday));
    }
}
