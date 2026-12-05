using System.Text.Json.Nodes;
using Xunit;

namespace Taskfold.Core.Tests;

public class CraftMomentsTests
{
    private const string Today = "2026-12-03";
    private static JsonObject Task(string id, int? minutes = null, string date = Today, string? time = null, bool done = false)
    {
        var o = new JsonObject { ["id"] = id, ["title"] = "Task " + id, ["due_date"] = date, ["completed"] = done };
        if (time is not null) o["due_time"] = time;
        if (minutes is not null) o["duration_minutes"] = minutes;
        return o;
    }
    // Stand-in for DayPlan.todayRing over today's tasks (planned minutes use the estimate, 0 without).
    private static CraftRing Ring(params JsonObject[] tasks)
    {
        var planned = tasks.Sum(t => t.Int("duration_minutes")); var done = tasks.Where(t => t.Bool("completed")).Sum(t => t.Int("duration_minutes"));
        return new CraftRing(planned, done, tasks.Length, tasks.Count(t => t.Bool("completed")));
    }
    private static DateTimeOffset? Start(JsonObject t) => t.Str("due_time") is { } s ? DateTimeOffset.Parse($"{t.Str("due_date")}T{s}:00+01:00", System.Globalization.CultureInfo.InvariantCulture) : null;
    private static string Clock(DateTimeOffset d) => d.ToString("H:mm", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void DayIsNotDoneWhileATaskIsOpenOrEmpty()
    {
        Assert.Null(CraftMoments.DayDone(Ring(Task("a", 60, done: true), Task("b", 30))));
        Assert.Null(CraftMoments.DayDone(Ring()));
    }

    [Fact]
    public void DayDoneFigureLine()
    {
        var done = CraftMoments.DayDone(Ring(Task("a", 60, done: true), Task("b", 90, done: true), Task("c", 120, done: true)))!;
        Assert.Equal("Day done", done.Lead);
        Assert.Equal(" · 4h 30m planned, 4h 30m done", done.Rest);
        Assert.Equal("Day done. 4 hours 30 minutes planned, 4 hours 30 minutes done", done.Spoken);
        Assert.Equal(" · 1 task done", CraftMoments.DayDone(Ring(Task("a", done: true)))!.Rest);
        Assert.Equal(" · 2 tasks done", CraftMoments.DayDone(Ring(Task("a", done: true), Task("b", done: true)))!.Rest);
    }

    [Fact]
    public void TomorrowLineNamesTheFirstTimedTask()
    {
        var plan = new List<JsonObject> { Task("a", date: "2026-12-04", time: "11:30"), Task("b", date: "2026-12-04", time: "09:00"), Task("c", date: "2026-12-04"), Task("d", date: "2026-12-04") };
        Assert.Equal("Tomorrow: 4 tasks, first at 9:00.", CraftMoments.TomorrowLine(plan, Start, Clock));
        Assert.Equal("Tomorrow: 1 task.", CraftMoments.TomorrowLine(new List<JsonObject> { Task("a", date: "2026-12-04") }, Start, Clock));
        Assert.Equal("Nothing is planned for tomorrow yet.", CraftMoments.TomorrowLine(new List<JsonObject>(), Start, Clock));
    }

    [Fact]
    public void TheRingClosesOnceADay()
    {
        Assert.Equal(new CraftRingClose(true, true, 2), CraftMoments.RingClose(true, Today, null, true));
        Assert.Null(CraftMoments.RingClose(true, Today, Today, true));
        Assert.NotNull(CraftMoments.RingClose(true, "2026-12-04", Today, true));
        Assert.Null(CraftMoments.RingClose(false, Today, null, true));
        Assert.Null(CraftMoments.RingClose(true, "", null, true));
        var quiet = CraftMoments.RingClose(true, Today, null, false)!;
        Assert.False(quiet.Sound); Assert.True(quiet.Animate);
        Assert.Equal(2, CraftMoments.RingClose(true, Today, null, true)!.GoalToastDelay);
        Assert.Equal("lastRingClose.u1", CraftMoments.RingCloseKey("u1"));
    }

    [Fact]
    public void StateTransitionClosesTheRing()
    {
        var before = Ring(Task("a", 60, done: true), Task("b", 30)); var after = Ring(Task("a", 60, done: true), Task("b", 30, done: true));
        Assert.Equal(new CraftRingClose(true, true, 2), CraftMoments.RingClose(before, Today, after, Today, null, true, true));
        Assert.False(CraftMoments.RingClose(before, Today, after, Today, null, false, true)!.Sound);
        var done = Ring(Task("a", 60, done: true)); var open = Ring(Task("a", 60));
        Assert.Null(CraftMoments.RingClose(null, null, done, Today, null, true, true));
        Assert.Null(CraftMoments.RingClose(Ring(), Today, done, Today, null, true, true));
        Assert.Null(CraftMoments.RingClose(open, "2026-12-02", done, Today, null, true, true));
        Assert.Null(CraftMoments.RingClose(open, Today, done, Today, null, true, false));
        Assert.Null(CraftMoments.RingClose(open, Today, done, Today, Today, true, true));
        Assert.Null(CraftMoments.RingClose(done, Today, done, Today, null, true, true));
        Assert.Null(CraftMoments.RingClose(open, Today, open, Today, null, true, true));
    }

    [Fact]
    public void FoldAndRingClosePlans()
    {
        var plan = CraftMoments.FoldPlan(false);
        Assert.Equal(CraftFoldKind.Rotate, plan.Kind); Assert.Equal(0.26, plan.Duration, 4); Assert.Equal(400, plan.Perspective);
        Assert.Equal(0, plan.Angle(0)); Assert.Equal(-90, plan.Angle(1)); Assert.True(plan.Angle(0.5) < 0 && plan.Angle(0.5) > -45);
        var fade = CraftMoments.FoldPlan(true);
        Assert.Equal(CraftFoldKind.Fade, fade.Kind); Assert.Equal(0.15, fade.Duration, 4); Assert.Equal(0, fade.Angle(0.5)); Assert.Equal(0, fade.Angle(1));
        var moving = CraftMoments.RingClosePlan(false);
        Assert.True(moving.UsesMovement); Assert.Equal(0.6, moving.CloseDuration, 4); Assert.Equal(0.3, moving.CheckDuration, 4); Assert.Equal(moving.CloseDuration, moving.CheckDelay);
        var still = CraftMoments.RingClosePlan(true);
        Assert.False(still.UsesMovement); Assert.True(still.CloseDuration < moving.CloseDuration);
    }

    [Fact]
    public void EmptyTodayShowsTheInboxLineOnlyWithInboxTasks()
    {
        var none = CraftMoments.EmptyToday(0, 0);
        Assert.Equal("A clear day.", none.Title); Assert.Equal("Nothing is due.", none.Line); Assert.False(none.OffersInbox); Assert.False(none.OffersSomeday);
        Assert.Equal("Nothing is due. 1 task in Inbox is waiting for a day.", CraftMoments.EmptyToday(1, 0).Line);
        var two = CraftMoments.EmptyToday(2, 3);
        Assert.Equal("Nothing is due. 2 tasks in Inbox are waiting for a day.", two.Line); Assert.True(two.OffersInbox); Assert.True(two.OffersSomeday);
    }
}
