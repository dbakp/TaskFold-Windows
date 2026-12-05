using System.Globalization;
using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

/// <summary>Port of the card-assembly half of BriefingTests.swift: when each card shows, what it says, agreement with the ring.</summary>
public class BriefingCardsTests
{
    const string Account = "owner";
    const string Thu = "2026-12-03";
    static readonly TimeZoneInfo Zone = Civil.Zone("Europe/Copenhagen")!;
    // Apple's en_GB prints "9:30"; .NET's en-GB prints "09:30", so the 24-hour test locale pins the pattern.
    static readonly CultureInfo En = Gb();
    static CultureInfo Gb() { var c = (CultureInfo)CultureInfo.GetCultureInfo("en-GB").Clone(); c.DateTimeFormat.ShortTimePattern = "H:mm"; return c; }

    static DateTimeOffset At(string day, string hhmm)
    {
        var p = hhmm.Split(':').Select(int.Parse).ToArray();
        return Civil.WallTime(Civil.Parse(day)!.Value, p[0], p[1], Zone)!.Value;
    }

    static JsonObject Task(string id, int? minutes = null, int priority = 4, string? date = null, Dictionary<string, JsonNode?>? extra = null)
    {
        var row = new JsonObject { ["id"] = id, ["user_id"] = Account, ["created_at"] = "2026-11-01T09:00:00Z", ["completed"] = false, ["title"] = "Task " + id, ["priority"] = priority, ["due_date"] = date ?? Thu };
        if (minutes is not null) row["duration_minutes"] = minutes;
        if (extra is not null) foreach (var (k, v) in extra) row[k] = v;
        return row;
    }

    static PlannerEvent Meeting(string id, string from, string to, bool allDay = false, string day = Thu)
        => new(id, "work", id, "Work", At(day, from), At(day, to), allDay);

    // Three meetings (150 minutes) against 9:00 to 17:00 (480 working minutes): 5h 30m free.
    static List<PlannerEvent> Meetings => [Meeting("a", "09:30", "10:00"), Meeting("b", "11:00", "12:30"), Meeting("c", "15:30", "16:00")];

    static BriefingInputs Inputs(string time, List<JsonObject>? tasks = null, List<PlannerEvent>? events = null, bool connected = true, DayPlanState? state = null,
        bool dismissed = false, bool vacation = false, int done = 0, WorkingHours? hours = null, bool noHours = false, ISet<string>? shared = null, string day = Thu)
        => new()
        {
            Tasks = tasks ?? [Task("a", 60), Task("b", 45)], Events = events ?? Meetings, CalendarConnected = connected,
            Hours = noHours ? null : hours ?? new WorkingHours(), State = state ?? new DayPlanState(day), Dismissed = dismissed, Vacation = vacation,
            CompletedToday = done, SharedTaskIds = shared ?? new HashSet<string>(), Now = At(day, time), Zone = Zone, Culture = En,
        };

    static BriefingOutcome Outcome(string time, List<JsonObject>? tasks = null, List<PlannerEvent>? events = null, bool connected = true, DayPlanState? state = null,
        bool dismissed = false, bool vacation = false, int done = 0, WorkingHours? hours = null, bool noHours = false, ISet<string>? shared = null, string day = Thu)
        => Briefing.Outcome(Inputs(time, tasks, events, connected, state, dismissed, vacation, done, hours, noHours, shared, day));

    [Fact]
    public void MorningCardShowsAtEightAndNotAfterTwelve()
    {
        var eight = new WorkingHours(8 * 60, 16 * 60);
        Assert.NotNull(Outcome("08:00", hours: eight).Morning);
        Assert.NotNull(Outcome("11:59", hours: eight).Morning);
        Assert.Equal(BriefingHidden.PastMorning, Outcome("12:00", hours: eight).Hidden);
        Assert.Equal(BriefingHidden.PastMorning, Outcome("12:30", hours: eight).Hidden);
        Assert.NotNull(Outcome("11:59", noHours: true).Morning);
        Assert.Equal(BriefingHidden.PastMorning, Outcome("12:30", noHours: true).Hidden);
        Assert.NotNull(Outcome("12:30").Morning);
        Assert.Equal(BriefingHidden.PastMorning, Outcome("13:00").Hidden);
    }

    [Fact]
    public void ACardNeverShowsOnAnAlreadyPlannedDay()
    {
        var state = new DayPlanState(Thu) { Planned = true, PlannedIds = ["a"] };
        Assert.Equal(BriefingHidden.Planned, Outcome("08:00", state: state).Hidden);
    }

    [Fact]
    public void NotTodayStaysDismissedUntilTomorrow()
    {
        Assert.Equal(BriefingHidden.Dismissed, Outcome("08:00", dismissed: true).Hidden);
        Assert.NotNull(Outcome("08:00", day: "2026-12-04", tasks: [Task("a", 60, date: "2026-12-04")]).Morning);
    }

    [Fact]
    public void TheCardOffersAtMostOneDropAndHidesTheLineWhenNoneQualifies()
    {
        var both = new List<JsonObject> { Task("a", 30), Task("x", date: "2026-11-20"), Task("y", date: "2026-11-02") };
        Assert.Equal("y", Outcome("08:00", tasks: both).Morning?.Drop?.TaskId);
        Assert.Null(Outcome("08:00").Morning?.Drop);
        Assert.Null(Outcome("08:00", tasks: [Task("y", date: "2026-11-02")], shared: new HashSet<string> { "y" }).Morning?.Drop);
    }

    [Fact]
    public void FitLineSaysHowMuchRoomIsLeft()
    {
        var card = Outcome("08:00", tasks: [Task("a", 120), Task("b", 90), Task("c", 75)]).Morning!;
        Assert.Equal("3 planned, 4h 45m · fits with 45m to spare", card.Plan.Text);
        Assert.Equal(BriefingTone.Normal, card.Plan.Tone);
        Assert.Equal("3 planned, 4 hours 45 minutes, fits with 45 minutes to spare", card.Plan.Spoken);
        Assert.Equal(["3 planned"], card.Plan.Segments.Where(s => s.Strong).Select(s => s.Text));
    }

    [Fact]
    public void FitLineTurnsAmberWhenPlannedTimeExceedsFreeTime()
    {
        var plan = Outcome("08:00", tasks: [Task("a", 240), Task("b", 90), Task("c", 75)]).Morning!.Plan;
        Assert.Equal(BriefingTone.Warning, plan.Tone);
        Assert.Equal("3 planned, 6h 45m · about 1h 15m more than your free time", plan.Text);
        Assert.Equal("3 planned, 6 hours 45 minutes, about 1 hour 15 minutes more than your free time", plan.Spoken);
        Assert.Equal(["about 1h 15m more than your free time"], plan.Segments.Where(s => s.Alert).Select(s => s.Text));
        Assert.All(Outcome("08:00", tasks: [Task("a", 60)]).Morning!.Plan.Segments, s => Assert.False(s.Alert));
    }

    [Fact]
    public void FitLineAtExactlyFullIsNotAmber()
    {
        var plan = Outcome("08:00", tasks: [Task("a", 330)]).Morning!.Plan;
        Assert.Equal(BriefingTone.Normal, plan.Tone);
        Assert.Equal("1 planned, 5h 30m · fits exactly", plan.Text);
    }

    [Fact]
    public void FitLineWithoutEstimatesOrWithSomeMissing()
    {
        Assert.Equal("3 planned · no estimates yet", Outcome("08:00", tasks: [Task("a"), Task("b"), Task("c")]).Morning!.Plan.Text);
        Assert.Equal("2 planned, 1h · fits with 4h 30m to spare · 1 without an estimate", Outcome("08:00", tasks: [Task("a", 60), Task("b")]).Morning!.Plan.Text);
        Assert.Equal("3 planned, 1h · fits with 4h 30m to spare · 2 without an estimate", Outcome("08:00", tasks: [Task("a", 60), Task("b"), Task("c")]).Morning!.Plan.Text);
    }

    [Fact]
    public void FitLineWithoutWorkingHoursOnlyStatesThePlannedTime()
        => Assert.Equal("1 planned, 1h", Outcome("08:00", tasks: [Task("a", 60)], noHours: true).Morning!.Plan.Text);

    static void AssertAgrees(List<JsonObject> tasks, bool connected, bool noHours = false)
    {
        var hours = noHours ? null : new WorkingHours();
        var card = Outcome("08:00", tasks: tasks, connected: connected, noHours: noHours).Morning!;
        var ring = DayPlan.TodayRing(tasks, connected ? Meetings : [], Civil.Parse(Thu)!.Value, hours, Zone);
        Assert.Equal(ring.PlannedMinutes, card.PlannedMinutes);
        Assert.Equal(ring.HasWorkingHours ? ring.FreeMinutes : null, card.FreeMinutes);
        Assert.Equal(ring.OverMinutes, card.OverMinutes);
        if (card.FreeMinutes is not { } free) return;
        if (ring.OverMinutes > 0)
        {
            Assert.Contains($"about {DayPlan.Duration(ring.OverMinutes)} more than your free time", card.Plan.Text);
            Assert.Equal(BriefingTone.Warning, card.Plan.Tone);
        }
        else if (free > ring.PlannedMinutes && ring.PlannedMinutes > 0)
            Assert.Contains($"fits with {DayPlan.Duration(free - ring.PlannedMinutes)} to spare", card.Plan.Text);
        var agenda = card.Agenda?.Text ?? "";
        Assert.Contains(connected ? $"{DayPlan.Duration(free)} free" : $"{DayPlan.Duration(free)} of working hours", agenda);
    }

    [Fact]
    public void CardFiguresEqualTheRingWithAndWithoutTheCalendarAndWhenOverbooked()
    {
        List<JsonObject> fits = [Task("a", 120), Task("b", 90), Task("c", 75)];
        List<JsonObject> over = [Task("a", 240), Task("b", 90), Task("c", 75)];
        AssertAgrees(fits, true); AssertAgrees(fits, false); AssertAgrees(over, true); AssertAgrees(over, false);
        AssertAgrees([Task("a"), Task("b")], true);
        AssertAgrees(fits, true, noHours: true);
        Assert.Equal("8h of working hours", Outcome("08:00", tasks: fits, connected: false).Morning!.Agenda!.Text);
        Assert.Equal("3 planned, 4h 45m · fits with 3h 15m to spare", Outcome("08:00", tasks: fits, connected: false).Morning!.Plan.Text);
    }

    [Fact]
    public void CardCountsTheSameTasksAsTheRingWhenSomeAreAlreadyDone()
    {
        var done = Task("done", 60); done["completed"] = true;
        var tasks = new List<JsonObject> { Task("a", 60), Task("b", 30), done };
        var card = Outcome("08:00", tasks: tasks).Morning!;
        var ring = DayPlan.TodayRing(tasks, Meetings, Civil.Parse(Thu)!.Value, new WorkingHours(), Zone);
        Assert.Equal(ring.PlannedMinutes, card.PlannedMinutes);
        Assert.Equal("3 planned, 2h 30m · fits with 3h to spare", card.Plan.Text);
    }

    [Fact]
    public void AgendaLineCountsMeetingsAndFreeTime()
    {
        var line = Outcome("08:00").Morning!.Agenda!;
        Assert.Equal("3 meetings, first at 9:30 · 5h 30m free", line.Text);
        Assert.Equal("3 meetings, first at 9:30, 5 hours 30 minutes free", line.Spoken);
        Assert.Equal(["3 meetings", "5h 30m free"], line.Segments.Where(s => s.Strong).Select(s => s.Text));
        Assert.Equal("1 meeting, first at 10:00 · 7h free", Outcome("08:00", events: [Meeting("only", "10:00", "11:00")]).Morning!.Agenda!.Text);
        Assert.Equal("No meetings · 8h free", Outcome("08:00", events: []).Morning!.Agenda!.Text);
    }

    [Fact]
    public void AllDayEventsAreNeitherMeetingsNorBusyTime()
    {
        Assert.Equal("1 meeting, first at 13:00 · 7h free", Outcome("08:00", events: [Meeting("holiday", "00:00", "23:59", allDay: true), Meeting("call", "13:00", "14:00")]).Morning!.Agenda!.Text);
        Assert.Equal("No meetings · 8h free", Outcome("08:00", events: [Meeting("holiday", "00:00", "23:59", allDay: true)]).Morning!.Agenda!.Text);
    }

    [Fact]
    public void OnlyTodaysEventsCountAndTheFirstMeetingIsTheEarliest()
    {
        var other = new PlannerEvent("yesterday", "w", "x", "x", At("2026-12-02", "08:00"), At("2026-12-02", "09:00"));
        var next = new PlannerEvent("tomorrow", "w", "x", "x", At("2026-12-04", "08:00"), At("2026-12-04", "09:00"));
        Assert.Equal("3 meetings, first at 9:30 · 5h 30m free", Outcome("08:00", events: [other, next, .. Meetings]).Morning!.Agenda!.Text);
        Assert.Equal("No meetings · 8h free", Outcome("08:00", events: [other, next]).Morning!.Agenda!.Text);
        var reversed = Meetings; reversed.Reverse();
        Assert.Equal("3 meetings, first at 9:30 · 5h 30m free", Outcome("08:00", events: reversed).Morning!.Agenda!.Text);
    }

    [Fact]
    public void WithoutCalendarAccessTheAgendaFallsBackToWorkingHours()
    {
        var line = Outcome("08:00", connected: false).Morning!.Agenda!;
        Assert.Equal("8h of working hours", line.Text);
        Assert.Equal("8 hours of working hours", line.Spoken);
        Assert.Equal("1 planned, 1h · fits with 7h to spare", Outcome("08:00", tasks: [Task("a", 60)], connected: false).Morning!.Plan.Text);
        Assert.Null(Outcome("08:00", connected: false, noHours: true).Morning!.Agenda);
    }

    [Fact]
    public void TwelveHourLocalesKeepTheirClock()
    {
        var input = Inputs("08:00");
        var text = Briefing.Outcome(new BriefingInputs
        {
            Tasks = input.Tasks, Events = input.Events, Hours = input.Hours, State = input.State, Now = input.Now, Zone = Zone, Culture = CultureInfo.GetCultureInfo("en-US"),
        }).Morning!.Agenda!.Text;
        Assert.StartsWith("3 meetings, first at 9:30", text);
        Assert.Contains("AM", text.ToUpperInvariant());
    }

    [Fact]
    public void ADayOffHasNoFreeTimeToCount()
    {
        const string saturday = "2026-12-05";
        var card = Outcome("08:00", tasks: [Task("a", date: saturday)], events: [Meeting("x", "10:00", "11:00", day: saturday)], day: saturday).Morning!;
        Assert.Equal("1 meeting, first at 10:00", card.Agenda!.Text);
    }

    [Fact]
    public void TitleNamesTheWeekday()
    {
        Assert.Equal("Thursday at a glance", Outcome("08:00").Morning!.Title);
        Assert.Equal("Friday at a glance", Briefing.Title(At("2026-12-04", "08:00"), Zone));
        Assert.Equal(Thu, Outcome("08:00").Morning!.Day);
    }

    [Fact]
    public void ThePrimaryButtonFollowsTheEstimates()
    {
        Assert.Equal(BriefingAction.ScheduleMyDay, Outcome("08:00").Morning!.Action);
        Assert.Equal("Schedule My Day", Outcome("08:00").Morning!.ActionTitle);
        var none = Outcome("08:00", tasks: [Task("a"), Task("b")]).Morning!;
        Assert.Equal(BriefingAction.PlanMyDay, none.Action); Assert.Equal("Plan My Day", none.ActionTitle);
        var timed = Task("t", 30); timed["due_time"] = "10:00"; timed["time_zone"] = "Europe/Copenhagen";
        Assert.Equal(BriefingAction.PlanMyDay, Outcome("08:00", tasks: [timed]).Morning!.Action);
    }

    [Fact]
    public void NothingPlannedAndNothingOverdueShowsNoCard()
    {
        Assert.Equal(BriefingHidden.NothingToBrief, Outcome("08:00", tasks: []).Hidden);
        Assert.Equal(BriefingHidden.NothingToBrief, Outcome("08:00", tasks: [Task("later", date: "2026-12-10")]).Hidden);
        Assert.NotNull(Outcome("08:00", tasks: [Task("late", date: "2026-12-01")]).Morning);
        Assert.Equal("Nothing planned yet", Outcome("08:00", tasks: [Task("late", date: "2026-12-01")]).Morning!.Plan.Text);
        Assert.Null(Outcome("08:00", tasks: [Task("late", date: "2026-12-01")]).Morning!.Drop);
    }

    [Fact]
    public void VacationModeShowsNoCards()
    {
        Assert.Equal(BriefingHidden.Vacation, Outcome("08:00", vacation: true).Hidden);
        Assert.Equal(BriefingHidden.Vacation, Outcome("18:00", vacation: true).Hidden);
    }

    [Fact]
    public void CompletedAndHeadingTasksNeverEnterTheCard()
    {
        var done = Task("done", 60); done["completed"] = true;
        var heading = Task("h"); heading["is_heading"] = true;
        Assert.Equal(BriefingHidden.NothingToBrief, Outcome("08:00", tasks: [done, heading]).Hidden);
    }

    [Fact]
    public void WrapUpShowsAfterWorkingHoursWithOpenPlannedTasksAndGoesAfterShutdown()
    {
        var tasks = new List<JsonObject> { Task("open1", 45), Task("open2", 60) };
        var card = Outcome("18:00", tasks: tasks, done: 5).WrapUp!;
        Assert.Equal("Wrap up the day", card.Title); Assert.Equal("5 done · 2 still open", card.Detail); Assert.Equal("Shut Down", card.Action);
        Assert.Equal("Wrap up the day. 5 done, 2 still open", card.Spoken);
        Assert.Equal(Thu, card.Day);
        Assert.Equal(BriefingHidden.ShutDown, Outcome("18:00", tasks: tasks, state: new DayPlanState(Thu) { ShutDown = true }, done: 5).Hidden);
    }

    [Fact]
    public void WrapUpWaitsForTheEndOfWorkingHours()
    {
        var tasks = new List<JsonObject> { Task("a"), Task("b") };
        Assert.Null(Outcome("16:59", tasks: tasks).WrapUp);
        Assert.NotNull(Outcome("17:00", tasks: tasks).WrapUp);
        Assert.NotNull(Outcome("18:00", tasks: tasks, noHours: true).WrapUp);
        Assert.Null(Outcome("17:30", tasks: tasks, noHours: true).WrapUp);
    }

    [Fact]
    public void WrapUpNeedsOpenPlannedWork()
    {
        Assert.Equal(BriefingHidden.NothingOpen, Outcome("18:00", tasks: [], done: 4).Hidden);
        var done = Task("d"); done["completed"] = true;
        Assert.Equal(BriefingHidden.NothingOpen, Outcome("18:00", tasks: [done], done: 1).Hidden);
        Assert.Equal(BriefingHidden.NothingOpen, Outcome("18:00", tasks: [Task("tomorrow", date: "2026-12-04")]).Hidden);
        var state = new DayPlanState(Thu) { Planned = true, PlannedIds = ["carried"] };
        Assert.Equal(1, Outcome("18:00", tasks: [Task("carried", date: "2026-12-02")], state: state).WrapUp?.Open);
        Assert.Equal(BriefingHidden.NothingOpen, Outcome("18:00", tasks: [Task("carried", date: "2026-12-02")]).Hidden);
    }

    [Fact]
    public void WrapUpCountsOnlyOpenTasksAndIsNotDismissible()
    {
        Assert.Equal("0 done · 3 still open", Outcome("18:00", tasks: [Task("a"), Task("b"), Task("c")]).WrapUp!.Detail);
        Assert.Equal(0, Outcome("18:00", tasks: [Task("a")], done: -2).WrapUp!.Done);
        Assert.NotNull(Outcome("18:00", tasks: [Task("a")], dismissed: true).WrapUp);
    }

    [Fact]
    public void OnlyOneCardAtATime()
    {
        var result = Outcome("11:30", tasks: [Task("a", 30)], hours: new WorkingHours(6 * 60, 11 * 60));
        Assert.NotNull(result.WrapUp); Assert.Null(result.Morning);
        foreach (var time in new[] { "06:00", "08:00", "11:59", "12:30", "13:00", "16:59", "17:00", "21:00" })
        {
            var o = Outcome(time, tasks: [Task("a", 30)]);
            Assert.False(o.Morning is not null && o.WrapUp is not null, time);
        }
    }

    [Fact]
    public void TheCardReadsAsOneGroup()
    {
        var tasks = new List<JsonObject> { Task("a", 120), Task("b", 90), Task("c", 75), Task("old", date: "2026-11-24") };
        Assert.Equal("Thursday at a glance. 3 meetings, first at 9:30, 5 hours 30 minutes free. 3 planned, 4 hours 45 minutes, fits with 45 minutes to spare. Consider dropping Task old. Overdue for 9 days",
            Outcome("08:00", tasks: tasks).Morning!.Spoken);
        Assert.Equal("Consider dropping an untitled task. Overdue for 8 days", new BriefingDrop("x", "", 8).Spoken);
    }

    [Fact]
    public void TheCutoffFollowsTheTimeZone()
    {
        var tokyo = Civil.Zone("Asia/Tokyo")!;
        var now = Civil.WallTime(new DateOnly(2026, 12, 3), 11, 30, tokyo)!.Value;
        Assert.True(Briefing.IsBeforeCutoff(now, null, tokyo));
        Assert.False(Briefing.IsBeforeCutoff(now.AddMinutes(45), null, tokyo));
    }

    [Fact]
    public void ADayOffUsesNoonAndTheEighteenHundredFallback()
    {
        const string saturday = "2026-12-05";
        var tasks = new List<JsonObject> { Task("a", date: saturday) };
        Assert.NotNull(Outcome("11:00", tasks: tasks, day: saturday).Morning);
        Assert.Equal(BriefingHidden.PastMorning, Outcome("12:00", tasks: tasks, day: saturday).Hidden);
        Assert.NotNull(Outcome("18:00", tasks: tasks, day: saturday).WrapUp);
    }
}
