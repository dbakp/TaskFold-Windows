using System.Text.Json.Nodes;
using static Taskfold.Core.Tests.LT;

namespace Taskfold.Core.Tests;

/// <summary>Shared task builder of the ring tests (Record.task(user:createdAt:) of the Swift tests).</summary>
internal static class RingFixtures
{
    public static readonly TimeZoneInfo C = Zone();

    public static JsonObject Task(string id, int? minutes = null, string? project = "p", string? date = "2026-11-11", string? time = null, bool done = false, string created = "2026-11-01T09:00:00Z")
    {
        var row = new JsonObject
        {
            ["id"] = id, ["user_id"] = "owner", ["title"] = "Task " + id, ["description"] = "", ["completed"] = false, ["completion_version"] = 0, ["task_generation"] = "g",
            ["priority"] = 4, ["project_id"] = project, ["due_date"] = date, ["created_at"] = created, ["labels"] = new JsonArray(), ["comments"] = new JsonArray(),
            ["attachments"] = new JsonArray(), ["reminders"] = new JsonArray(), ["is_recurring"] = false,
        };
        if (time is not null) row["due_time"] = time;
        if (minutes is { } m) row["duration_minutes"] = m;
        if (done) { row["completed"] = true; row["completed_at"] = "2026-11-20T10:00:00Z"; }
        return row;
    }

    public static DateTimeOffset At(string day, string hhmm)
    {
        var p = hhmm.Split(':').Select(int.Parse).ToArray();
        return Civil.WallTime(Day(day), p[0], p[1], C)!.Value;
    }

    public static PlannerEvent Event(string id, string from, string to, string day = "2026-11-11", bool allDay = false)
        => new(id, "work", Title: id, Start: At(day, from), End: At(day, to), AllDay: allDay);
}

/// <summary>Port of CapacityRingTests.swift.</summary>
public class CapacityRingTests
{
    static CapacityRing Ring(IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent>? events = null, string day = "2026-11-11", WorkingHours? hours = null, bool noHours = false)
        => DayPlan.CapacityRing(tasks, events ?? new List<PlannerEvent>(), Day(day), noHours ? null : hours ?? new WorkingHours(), RingFixtures.C);

    static JsonObject T(string id, int? minutes = null, string date = "2026-11-11", bool done = false) => RingFixtures.Task(id, minutes, null, date, null, done);

    [Fact]
    public void PlannedAgainstFreeFitsWithoutOfferingFit()
    {
        var r = Ring(new List<JsonObject> { T("a", 120), T("b", 90), T("c", 60) }, new List<PlannerEvent> { RingFixtures.Event("m1", "10:00", "11:00"), RingFixtures.Event("m2", "14:00", "15:00") });
        Assert.Equal(270, r.PlannedMinutes); Assert.Equal(360, r.FreeMinutes);
        Assert.Equal("4h 30m planned · 6h free", r.Label);
        Assert.False(r.IsOver); Assert.False(r.OffersFit);
        Assert.Equal(0.75, r.Fraction, 0.001);
        Assert.Equal("Capacity: 4 hours 30 minutes planned, 6 hours free", r.AccessibilityLabel);
    }

    [Fact]
    public void OverCapacityOffersFitAndSpeaksTheOverage()
    {
        var r = Ring(new List<JsonObject> { T("a", 300), T("b", 240) }, new List<PlannerEvent> { RingFixtures.Event("m1", "09:00", "11:00") });
        Assert.Equal("9h planned · 6h free", r.Label);
        Assert.True(r.IsOver); Assert.True(r.OffersFit); Assert.Equal(180, r.OverMinutes); Assert.Equal(1, r.Fraction);
        Assert.Equal("Capacity: 9 hours planned, 6 hours free, 3 hours over", r.AccessibilityLabel);
    }

    [Fact]
    public void ExactlyFullIsNotOver()
    {
        var r = Ring(new List<JsonObject> { T("a", 480) });
        Assert.False(r.IsOver); Assert.False(r.OffersFit); Assert.Equal(1, r.Fraction);
    }

    [Fact]
    public void OnlyThatDaysOpenEstimatesCountAndMissingEstimatesAreNoted()
    {
        var r = Ring(new List<JsonObject> { T("a", 60), T("b"), T("c"), T("later", 600, "2026-11-12"), T("done", 600, done: true) });
        Assert.Equal(60, r.PlannedMinutes); Assert.Equal(2, r.UnestimatedCount);
        Assert.Equal("Capacity: 1 hour planned, 8 hours free, 2 tasks without estimates", r.AccessibilityLabel);
    }

    [Fact]
    public void AllDayAndOverlappingEventsDoNotDistortFreeTime()
    {
        var events = new List<PlannerEvent> { RingFixtures.Event("ooo", "00:00", "23:59", allDay: true), RingFixtures.Event("a", "09:00", "10:00"), RingFixtures.Event("b", "09:30", "10:30") };
        Assert.Equal(390, Ring(new List<JsonObject> { T("a", 60) }, events).FreeMinutes);
    }

    [Fact]
    public void DayWithoutWorkingHoursNeverOffersFit()
    {
        var off = Ring(new List<JsonObject> { T("a", 120, "2026-11-14") }, day: "2026-11-14");
        Assert.False(off.HasWorkingHours); Assert.False(off.OffersFit); Assert.Equal(0, off.Fraction);
        Assert.Equal("2h planned. Set working hours to see what fits.", off.Label);
        Assert.Equal("Capacity: 2 hours planned. Set working hours to see what fits.", off.AccessibilityLabel);
        Assert.False(Ring(new List<JsonObject> { T("a", 120) }, noHours: true).OffersFit);
    }

    [Fact]
    public void EmptyDayIsCalm()
    {
        var r = Ring(new List<JsonObject>());
        Assert.Equal("0m planned · 8h free", r.Label); Assert.Equal(0, r.Fraction); Assert.False(r.OffersFit);
    }
}

/// <summary>Port of TodayRingTests.swift. The week tests pass the calendar's first weekday (1 = Sunday) explicitly.</summary>
public class TodayRingTests
{
    static readonly TimeZoneInfo C = RingFixtures.C;
    static readonly WorkingHours AllDays = new(9 * 60, 15 * 60, Enumerable.Range(1, 7));

    static JsonObject T(string id, int? minutes = null, string project = "p", string date = "2026-11-11", string? time = null, bool done = false)
        => RingFixtures.Task(id, minutes, project, date, time, done);

    static TodayRing Ring(IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent>? events = null, WorkingHours? hours = null, bool noHours = false)
        => DayPlan.TodayRing(tasks, events ?? new List<PlannerEvent>(), Day("2026-11-11"), noHours ? null : hours ?? new WorkingHours(), C);

    static TodayRing RingFor(string day, IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent>? events = null, WorkingHours? hours = null, bool noHours = false)
        => DayPlan.Ring(Day(day), tasks, events ?? new List<PlannerEvent>(), noHours ? null : hours ?? new WorkingHours(), C);

    [Fact]
    public void SegmentsAreSizedByEstimateAgainstFreeCapacity()
    {
        var events = new List<PlannerEvent> { RingFixtures.Event("m1", "10:00", "11:00"), RingFixtures.Event("m2", "14:00", "15:00") };
        var r = Ring(new List<JsonObject>
        {
            T("a", 90, "focus"), T("b", 45, "work", done: true), T("c", 30, "home"), T("d", 30, "home"), T("e", 25, "home"), T("f", 30, "personal"),
        }, events);
        Assert.Equal(250, r.PlannedMinutes); Assert.Equal(45, r.DoneMinutes); Assert.Equal(360, r.FreeMinutes);
        Assert.Equal("4h 10m", r.Figure); Assert.Equal("of 6h", r.Capacity);
        Assert.Equal(new[] { "a", "b", "c", "d", "e", "f" }, r.Segments.Select(s => s.Id).ToArray());
        Assert.Equal(new[] { false, true, false, false, false, false }, r.Segments.Select(s => s.Done).ToArray());
        Assert.Equal(90.0 / 360, r.Segments[0].Length, 1e-9);
        Assert.Equal(90.0 / 360, r.Segments[1].Start, 1e-9);
        var last = r.Segments.Last();
        Assert.Equal(250.0 / 360, last.Start + last.Length, 1e-9);
        Assert.Equal(1, r.DoneCount); Assert.Equal(6, r.TaskCount);
        Assert.Equal("Today: 4 hours 10 minutes planned of 6 hours free, 45 minutes done. 1 of 6 tasks done", r.AccessibilityLabel);
    }

    [Fact]
    public void OverFullDayFillsTheWholeRing()
    {
        var r = Ring(new List<JsonObject> { T("a", 300), T("b", 300) });
        Assert.True(r.IsOver);
        Assert.Equal(1, r.Segments.Sum(s => s.Length), 1e-9);
    }

    [Fact]
    public void TimedTasksComeFirstByStartThenGivenOrder()
    {
        var r = Ring(new List<JsonObject> { T("late", 30, time: "15:00"), T("loose", 30), T("early", 30, time: "09:00") });
        Assert.Equal(new[] { "early", "late", "loose" }, r.Segments.Select(s => s.Id).ToArray());
    }

    [Fact]
    public void OnlyTodaysEstimatedTopLevelTasksBecomeSegments()
    {
        var r = Ring(new List<JsonObject> { T("today", 30), T("tomorrow", 30, date: "2026-11-12"), T("noEstimate"), T("done", 15, done: true) });
        Assert.Equal(new[] { "today", "done" }, r.Segments.Select(s => s.Id).ToArray());
        Assert.Equal(1, r.UnestimatedCount); Assert.Equal(3, r.TaskCount);
        Assert.EndsWith(", 1 without an estimate", r.AccessibilityLabel);
    }

    [Fact]
    public void WithoutWorkingHoursSegmentsShareTheCircleAndSaySo()
    {
        var r = Ring(new List<JsonObject> { T("a", 60), T("b", 30) }, noHours: true);
        Assert.False(r.HasWorkingHours); Assert.Null(r.Capacity);
        Assert.Equal(2.0 / 3, r.Segments[0].Length, 1e-9);
        Assert.Contains("Working hours not set", r.AccessibilityLabel);
    }

    [Fact]
    public void EmptyDayHasNoSegments()
    {
        var r = Ring(new List<JsonObject>());
        Assert.Empty(r.Segments); Assert.Equal("0m", r.Figure); Assert.Equal("of 8h", r.Capacity);
    }

    [Fact]
    public void RemainderIsOnlyTheUnplannedPartOfTheCircle()
    {
        var r = Ring(new List<JsonObject> { T("a", 120), T("b", 120) });
        Assert.Equal(0.5, r.Remainder.Start, 1e-9); Assert.Equal(0.5, r.Remainder.Length, 1e-9);
        Assert.Equal(0, Ring(new List<JsonObject> { T("a", 600) }).Remainder.Length, 1e-9);
        Assert.Equal(1, Ring(new List<JsonObject>()).Remainder.Length, 1e-9);
    }

    [Fact]
    public void MidpointIsWhereTheFoldLands()
    {
        var r = Ring(new List<JsonObject> { T("a", 120), T("b", 240) });
        Assert.Equal(60.0 / 480, r.Midpoint("a") ?? -1, 1e-9);
        Assert.Equal(240.0 / 480, r.Midpoint("b") ?? -1, 1e-9);
        Assert.Null(r.Midpoint("missing"));
    }

    // The ring on every list

    [Fact]
    public void RingForAnyDateMatchesTodayRingAndOnlyReadsThatDay()
    {
        var tasks = new List<JsonObject> { T("a", 60, date: "2026-11-12"), T("b", 30, date: "2026-11-12", done: true), T("c", 45, date: "2026-11-11") };
        var thursday = RingFor("2026-11-12", tasks, hours: AllDays);
        Assert.Equal(new[] { "a", "b" }, thursday.Segments.Select(s => s.Id).ToArray());
        Assert.Equal(90, thursday.PlannedMinutes); Assert.Equal(30, thursday.DoneMinutes); Assert.Equal(360, thursday.FreeMinutes);
        Assert.Equal(RingFor("2026-11-11", tasks, hours: AllDays), DayPlan.TodayRing(tasks, new List<PlannerEvent>(), Day("2026-11-11"), AllDays, C));
    }

    [Fact]
    public void MeetingsOnAnotherDayDoNotReduceThisDaysFreeTime()
    {
        var wednesdayMeeting = RingFixtures.Event("m", "10:00", "12:00");
        var thursday = RingFor("2026-11-12", new List<JsonObject> { T("a", 60, date: "2026-11-12") }, new List<PlannerEvent> { wednesdayMeeting }, AllDays);
        Assert.Equal(360, thursday.FreeMinutes);
    }

    [Fact]
    public void RingsForSeveralDaysSortTasksIntoTheirDays()
    {
        var days = new[] { "2026-11-11", "2026-11-12", "2026-11-13" }.Select(Day).ToList();
        var tasks = new List<JsonObject> { T("a", 60, date: "2026-11-12"), T("b", 30, date: "2026-11-13"), T("c", 15, date: "2026-11-12"), T("far", 99, date: "2026-12-01") };
        var rings = DayPlan.Rings(days, tasks, new List<PlannerEvent>(), AllDays, C);
        Assert.Empty(rings["2026-11-11"].Segments);
        Assert.Equal(new[] { "a", "c" }, rings["2026-11-12"].Segments.Select(s => s.Id).ToArray());
        Assert.Equal(30, rings["2026-11-13"].PlannedMinutes);
        Assert.False(rings.ContainsKey("2026-12-01"));
        Assert.Equal(rings["2026-11-12"], DayPlan.Ring(days[1], tasks, new List<PlannerEvent>(), AllDays, C));
    }

    [Fact]
    public void DayFigureWithinCapacityIsPlannedOfFree()
    {
        var r = RingFor("2026-11-11", new List<JsonObject> { T("a", 90), T("b", 45), T("c", 115) }, hours: AllDays);
        var figure = DayPlan.DayFigure(r, AllDays);
        Assert.Equal(new DayFigure("4h 10m", false, " of 6h"), figure);
        Assert.Equal("4h 10m of 6h", figure.Text);
        Assert.Equal(0, r.OverMinutes); Assert.Equal(0, r.OverflowFraction);
        Assert.Equal("Today 11 Nov: 4 hours 10 minutes planned of 6 hours free. 0 of 3 tasks done", DayPlan.DayRingLabel(r, "Today 11 Nov", AllDays));
    }

    [Fact]
    public void OverbookedDayClosesTheRingAndMeasuresTheOverflow()
    {
        var r = RingFor("2026-11-11", new List<JsonObject> { T("a", 240), T("b", 120), T("c", 90) }, hours: AllDays);
        Assert.Equal(450, r.PlannedMinutes); Assert.True(r.IsOver);
        Assert.Equal(90, r.OverMinutes);
        Assert.Equal(0.25, r.OverflowFraction, 1e-9);
        Assert.Equal(1, r.Segments.Sum(s => s.Length), 1e-9);
        var figure = DayPlan.DayFigure(r, AllDays);
        Assert.Equal("1h 30m over", figure.Lead); Assert.True(figure.LeadIsAlert);
        Assert.Equal("1h 30m over · 7h 30m of 6h", figure.Text);
        Assert.Equal("Monday: 7 hours 30 minutes planned of 6 hours free, 1 hour 30 minutes over. 0 of 3 tasks done", DayPlan.DayRingLabel(r, "Monday", AllDays));
        Assert.Equal("Monday: 7 hours 30 minutes planned of 6 hours free. 0 of 3 tasks done", r.AccessibilityLabelFor("Monday"));
    }

    [Fact]
    public void OverflowIsCappedAtOneFullTurn()
        => Assert.Equal(1, RingFor("2026-11-11", new List<JsonObject> { T("a", 900) }, hours: AllDays).OverflowFraction, 1e-9);

    [Fact]
    public void DayOffIsHoursSetButNotForThisDay()
    {
        var weekdaysOnly = new WorkingHours();
        var busy = RingFor("2026-11-14", new List<JsonObject> { T("a", 25, date: "2026-11-14") }, hours: weekdaysOnly);
        Assert.False(busy.HasWorkingHours);
        Assert.Equal(new DayFigure("", false, "Day off · 1 task"), DayPlan.DayFigure(busy, weekdaysOnly));
        var two = RingFor("2026-11-14", new List<JsonObject> { T("a", 25, date: "2026-11-14"), T("b", date: "2026-11-14") }, hours: weekdaysOnly);
        Assert.Equal("Day off · 2 tasks", DayPlan.DayFigure(two, weekdaysOnly).Text);
        var empty = RingFor("2026-11-14", new List<JsonObject>(), hours: weekdaysOnly);
        Assert.Equal("Day off", DayPlan.DayFigure(empty, weekdaysOnly).Text);
        Assert.Equal("Saturday 14 Nov: day off, 1 task", DayPlan.DayRingLabel(busy, "Saturday 14 Nov", weekdaysOnly));
        Assert.Equal(0, busy.OverMinutes);
        Assert.True(DayPlan.IsDayOff(busy, weekdaysOnly)); Assert.False(DayPlan.IsDayOff(busy, null));
        Assert.Empty(busy.Outline.Segments);
        Assert.Equal(1, busy.Outline.Remainder.Length, 1e-9);
    }

    [Fact]
    public void EmptyWorkingDayHasNoFigure()
    {
        var empty = RingFor("2026-11-12", new List<JsonObject>(), hours: AllDays);
        Assert.Equal(new DayFigure("", false, ""), DayPlan.DayFigure(empty, AllDays));
        Assert.Equal("", DayPlan.DayFigure(empty, AllDays).Text);
        Assert.Equal(1, empty.Remainder.Length, 1e-9);
        var unestimated = RingFor("2026-11-12", new List<JsonObject> { T("a", date: "2026-11-12") }, hours: AllDays);
        Assert.Equal("", DayPlan.DayFigure(unestimated, AllDays).Text);
        Assert.Equal("", DayPlan.DayFigure(RingFor("2026-11-12", new List<JsonObject>(), noHours: true), null).Text);
        var off = RingFor("2026-11-14", new List<JsonObject>(), hours: new WorkingHours());
        Assert.Equal("Day off", DayPlan.DayFigure(off, new WorkingHours()).Text);
    }

    [Fact]
    public void HoursNeverSetSaysPlannedInsteadOfDayOff()
    {
        var r = RingFor("2026-11-14", new List<JsonObject> { T("a", 90, date: "2026-11-14") }, noHours: true);
        Assert.Equal("1h 30m planned", DayPlan.DayFigure(r, null).Text);
    }

    // Project week (Monday-first = firstWeekday 2, Sunday-first = 1)

    [Fact]
    public void ProjectWeekRingIsThisProjectsEstimatedWorkDueThisWeek()
    {
        var tasks = new List<JsonObject>
        {
            T("mon", 60, "p", "2026-11-09", done: true), T("wed", 90, "p", "2026-11-11"), T("sun", 30, "p", "2026-11-15"), T("next", 120, "p", "2026-11-16"),
            T("last", 45, "p", "2026-11-08"), T("noEstimate", null, "p", "2026-11-10"), T("other", 150, "q", "2026-11-10"),
        };
        var w = DayPlan.ProjectWeekRing(tasks, "p", Day("2026-11-11"), C, 2)!;
        Assert.Equal(180, w.PlannedMinutes); Assert.Equal(60, w.DoneMinutes); Assert.Equal(330, w.WeekPlannedMinutes);
        Assert.Equal("1h", w.Figure); Assert.Equal("of 3h this week", w.Rest);
        Assert.Equal(new[] { "mon", "wed", "sun" }, w.Ring.Segments.Select(s => s.Id).ToArray());
        Assert.Equal(new[] { true, false, false }, w.Ring.Segments.Select(s => s.Done).ToArray());
        Assert.Equal(1, w.Ring.Segments.Sum(s => s.Length), 1e-9);
        Assert.Equal(0, w.Ring.Remainder.Length, 0.0005);
        Assert.Equal("About half of your planned week", w.ShareLine);
        Assert.Equal("This week: 1 hour done of 3 hours. About half of your planned week", w.AccessibilityLabel);
    }

    [Fact]
    public void ProjectWeekFollowsTheCalendarsFirstWeekday()
    {
        var tasks = new List<JsonObject> { T("sat", 30, "p", "2026-11-14"), T("sun", 60, "p", "2026-11-15") };
        Assert.Equal(90, DayPlan.ProjectWeekRing(tasks, "p", Day("2026-11-11"), C, 2)!.PlannedMinutes);
        Assert.Equal(30, DayPlan.ProjectWeekRing(tasks, "p", Day("2026-11-11"), C, 1)!.PlannedMinutes);
    }

    [Fact]
    public void ProjectWeekIsNilWhenNothingIsEstimatedThisWeek()
    {
        var tasks = new List<JsonObject> { T("a", null, "p", "2026-11-10"), T("b", 30, "p", "2026-11-20"), T("c", 30, "q", "2026-11-10") };
        Assert.Null(DayPlan.ProjectWeekRing(tasks, "p", Day("2026-11-11"), C, 2));
        Assert.Null(DayPlan.ProjectWeekRing(tasks, "", Day("2026-11-11"), C, 2));
    }

    [Fact]
    public void ProjectWeekShareReadsPlainly()
    {
        string? Line(int mine, int total) => new ProjectWeekRing(Ring(new List<JsonObject>()), mine, 0, total).ShareLine;
        Assert.Equal("A small part of your planned week", Line(5, 100));
        Assert.Equal("About a quarter of your planned week", Line(25, 100));
        Assert.Equal("About a third of your planned week", Line(33, 100));
        Assert.Equal("About two thirds of your planned week", Line(67, 100));
        Assert.Equal("Most of your planned week", Line(90, 100));
        Assert.Equal("Nearly all of your planned week", Line(98, 100));
        Assert.Equal("All of your planned week", Line(100, 100));
        Assert.Null(Line(0, 0));
    }
}

/// <summary>Port of DayRingHeroTests.swift (numbers follow the approved mockup: working hours 9:00-16:30).</summary>
public class DayRingHeroTests
{
    static readonly TimeZoneInfo C = RingFixtures.C;
    static readonly WorkingHours Hours = new(540, 990, Enumerable.Range(1, 7));
    static readonly DateOnly Friday = Day("2026-11-20");

    static JsonObject T(string id, int? minutes = null, string project = "work", string? date = "2026-11-20", string? time = null, bool done = false, string created = "2026-11-18T09:00:00Z")
        => RingFixtures.Task(id, minutes, project, date, time, done, created);

    static TodayRing Ring(IReadOnlyList<JsonObject> tasks, WorkingHours? hours = null) => DayPlan.TodayRing(tasks, new List<PlannerEvent>(), Friday, hours ?? Hours, C);

    static List<JsonObject> HeroDay() => new()
    {
        T("big", 60, "writing", time: "10:00", done: true), T("q4", 90, time: "13:00"), T("sketch", 45, "writing"), T("walk", 30, "health", done: true), T("plan", 45, "home"),
    };

    static List<JsonObject> OverDay() { var l = HeroDay(); l.Add(T("deck", 120)); l.Add(T("news", 45, "writing")); l.Add(T("board", 90, time: "15:00")); return l; }

    [Fact]
    public void HeroFigureWithinHours()
    {
        var hero = DayPlan.HeroFigure(Ring(HeroDay()));
        Assert.Equal(new DayFigure("4h 30m", false, " of 7h 30m"), hero.Figure);
        Assert.Equal("3h free · 1h 30m done", hero.Meta);
        Assert.False(hero.IsEmpty);
    }

    [Fact] public void HeroFigureLeavesDoneOutWhenNothingIsDone() => Assert.Equal("7h free", DayPlan.HeroFigure(Ring(new List<JsonObject> { T("a", 30) })).Meta);

    [Fact] public void HeroFigureWhenTheDayIsExactlyFull() => Assert.Equal("No free time left", DayPlan.HeroFigure(Ring(new List<JsonObject> { T("a", 450) })).Meta);

    [Fact]
    public void HeroFigureWithoutWorkingHours()
    {
        var r = DayPlan.TodayRing(new List<JsonObject> { T("a", 45, done: true) }, new List<PlannerEvent>(), Friday, new WorkingHours(weekdays: new int[0]), C);
        var hero = DayPlan.HeroFigure(r);
        Assert.Equal(new DayFigure("45m", false, " planned"), hero.Figure);
        Assert.Equal("45m done", hero.Meta);
    }

    [Fact]
    public void HeroFigureIsEmptyWithoutEstimates()
    {
        var hero = DayPlan.HeroFigure(Ring(new List<JsonObject> { T("a"), T("b", time: "10:00") }));
        Assert.True(hero.IsEmpty); Assert.Equal("", hero.Meta);
    }

    [Fact]
    public void HeroFigureWhenOverbooked()
    {
        var day = OverDay(); var r = Ring(day);
        Assert.Equal(525, r.PlannedMinutes); Assert.Equal(75, r.OverMinutes);
        var fix = DayPlan.OverflowFix(day, r, Friday, C);
        var hero = DayPlan.HeroFigure(r, DayPlan.OverflowSuggestion(fix));
        Assert.Equal(new DayFigure("1h 15m over", true, " · 8h 45m of 7h 30m"), hero.Figure);
        Assert.Equal("Move “Task deck” to tomorrow?", hero.Meta);
    }

    [Fact]
    public void OverflowFixPrefersTheSmallestSingleTaskThatIsBigEnough()
    {
        var tasks = OverDay(); tasks[^1] = T("board", 90);
        var r = Ring(tasks);
        Assert.Equal(75, r.OverMinutes);
        Assert.Equal(new[] { "board" }, DayPlan.OverflowFix(tasks, r, Friday, C).Select(t => t.Id()).ToArray());
    }

    [Fact]
    public void OverflowFixSkipsDoneTimedAndUnestimatedWork()
    {
        var shortHours = new WorkingHours(540, 900, Enumerable.Range(1, 7));
        var tasks = HeroDay(); tasks.AddRange(new[] { T("x", 45), T("y", 45, "home"), T("w", 45), T("v", 45), T("z") });
        var r = Ring(tasks, shortHours);
        Assert.Equal(90, r.OverMinutes);
        var fix = DayPlan.OverflowFix(tasks, r, Friday, C);
        Assert.DoesNotContain(fix, t => new[] { "big", "walk", "q4", "z" }.Contains(t.Id()));
        Assert.Equal(2, fix.Count);
        Assert.Equal(90, fix.Sum(t => Row.DurationMinutes(t) ?? 0));
    }

    [Fact]
    public void OverflowFixSwapsTheLastPickForTheSmallestThatStillCovers()
    {
        var tasks = new List<JsonObject> { T("a", 100), T("b", 60), T("c", 15), T("t", 385, time: "09:00") };
        var r = Ring(tasks);
        Assert.Equal(110, r.OverMinutes);
        Assert.Equal(new[] { "a", "c" }, DayPlan.OverflowFix(tasks, r, Friday, C).Select(t => t.Id()).ToArray());
    }

    [Fact]
    public void OverflowFixMovesEverythingMovableWhenThatIsStillNotEnough()
    {
        var tasks = new List<JsonObject> { T("a", 20), T("b", 10), T("t", 500, time: "09:00") };
        Assert.Equal(new[] { "a", "b" }, DayPlan.OverflowFix(tasks, Ring(tasks), Friday, C).Select(t => t.Id()).ToArray());
    }

    [Fact] public void OverflowFixIsEmptyWithinHours() => Assert.Empty(DayPlan.OverflowFix(HeroDay(), Ring(HeroDay()), Friday, C));

    [Fact]
    public void OverflowSuggestionAndToastCopy()
    {
        var a = T("a"); var b = T("b"); var c = T("c");
        Assert.Null(DayPlan.OverflowSuggestion(new List<JsonObject>()));
        Assert.Equal("Move “Task a” and “Task b” to tomorrow?", DayPlan.OverflowSuggestion(new List<JsonObject> { a, b }));
        Assert.Equal("Move 3 tasks to tomorrow?", DayPlan.OverflowSuggestion(new List<JsonObject> { a, b, c }));
        Assert.Equal("Moved “Task a” to tomorrow", DayPlan.OverflowFixToast(new List<JsonObject> { a }));
        Assert.Equal("Moved 2 tasks to tomorrow", DayPlan.OverflowFixToast(new List<JsonObject> { a, b }));
    }

    [Fact]
    public void DropPreviewAddsAGhostSegmentAndPreviewsTheFigures()
    {
        var r = Ring(HeroDay());
        var preview = DayPlan.DropPreview(r, "news", "writing", 45);
        Assert.Equal("Drop to plan · +45m → 5h 15m of 7h 30m", preview.Tooltip);
        Assert.Equal(new DayFigure("5h 15m", false, " of 7h 30m"), preview.Hero.Figure);
        Assert.Equal("2h 15m free after this", preview.Hero.Meta);
        Assert.Equal("news", preview.GhostId);
        Assert.Equal("news", preview.Ring.Segments.Last().Id); Assert.Equal("writing", preview.Ring.Segments.Last().ProjectId);
        Assert.Equal(270.0 / 450, preview.Ring.Segments.Last().Start, 1e-9);
        Assert.Equal(45.0 / 450, preview.Ring.Segments.Last().Length, 1e-9);
        Assert.Equal(315, preview.Ring.PlannedMinutes);
    }

    [Fact]
    public void DropPreviewThatOverbooksRescalesTheRing()
    {
        var preview = DayPlan.DropPreview(Ring(new List<JsonObject> { T("a", 420) }), "b", "home", 60);
        Assert.Equal("Drop to plan · +1h → 8h of 7h 30m", preview.Tooltip);
        Assert.Equal("30m over after this", preview.Hero.Meta);
        Assert.Equal(420.0 / 480, preview.Ring.Segments[0].Length, 1e-9);
        Assert.Equal(1, preview.Ring.Segments[1].Start + preview.Ring.Segments[1].Length, 1e-9);
        Assert.Equal(30, preview.Ring.OverMinutes);
    }

    [Fact]
    public void DropPreviewWithoutAnEstimateHasNoGhost()
    {
        var r = Ring(HeroDay());
        var preview = DayPlan.DropPreview(r, "x", "work", null);
        Assert.Null(preview.GhostId); Assert.Equal(r, preview.Ring);
        Assert.Equal("Drop to plan · no estimate yet", preview.Tooltip);
        Assert.Equal(DayPlan.HeroFigure(r), preview.Hero);
    }

    [Fact]
    public void AddingMatchesTheRingOfTheDayAfterTheDrop()
    {
        var after = Ring(HeroDay().Append(T("news", 45, "writing")).ToList());
        var added = Ring(HeroDay()).Adding("news", "writing", 45);
        Assert.Equal(after.PlannedMinutes, added.PlannedMinutes);
        Assert.Equal(after.Segments.Select(s => s.Id).ToArray(), added.Segments.Select(s => s.Id).ToArray());
        for (var i = 0; i < added.Segments.Count; i++) Assert.Equal(after.Segments[i].Length, added.Segments[i].Length, 1e-9);
    }

    [Fact]
    public void PlannedToastCopy()
    {
        Assert.Equal("Planned “Draft the newsletter intro” for today · 45m", DayPlan.PlannedToast("Draft the newsletter intro", 45));
        Assert.Equal("Planned “Call” for today", DayPlan.PlannedToast("Call", null));
    }

    [Fact]
    public void PlanCandidatesSortsTasksUnderTheThreeHeadings()
    {
        var tasks = new List<JsonObject>
        {
            T("today", 30), T("overdue-recent", date: "2026-11-17"), T("overdue-old", date: "2026-11-10"), T("tomorrow", 20, "home", "2026-11-21"), T("next-week", date: "2026-11-27"),
            T("new-undated", 15, "admin", null, created: "2026-11-19T09:00:00Z"), T("newer-undated", 45, "writing", null, created: "2026-11-20T08:00:00Z"),
            T("old-undated", 30, "admin", null, created: "2026-10-20T09:00:00Z"), T("done-undated", date: null, done: true),
        };
        var candidates = DayPlan.PlanCandidates(tasks, Friday, C);
        Assert.Equal(new[] { "newer-undated", "new-undated" }, candidates.Inbox.Select(t => t.Id()).ToArray());
        Assert.Equal(new[] { "tomorrow" }, candidates.Tomorrow.Select(t => t.Id()).ToArray());
        Assert.Equal(new[] { "old-undated", "overdue-old" }, candidates.Waiting.Select(t => t.Id()).ToArray());
        Assert.DoesNotContain(candidates.All, t => new[] { "today", "overdue-recent", "next-week", "done-undated" }.Contains(t.Id()));
    }

    [Fact]
    public void PlanCandidatesBoundaries()
    {
        var tasks = new List<JsonObject> { T("u14", date: null, created: "2026-11-05T22:59:00Z"), T("u13", date: null, created: "2026-11-07T09:00:00Z"), T("o7", date: "2026-11-13"), T("o6", date: "2026-11-14") };
        var candidates = DayPlan.PlanCandidates(tasks, Friday, C);
        Assert.Equal(new[] { "u14", "o7" }, candidates.Waiting.Select(t => t.Id()).ToArray());
        Assert.Equal(new[] { "u13" }, candidates.Inbox.Select(t => t.Id()).ToArray());
    }

    [Fact]
    public void PlanCandidatesLeaveOutSomedayChildrenAndHeadings()
    {
        var child = T("child", date: null); child["parent_id"] = "p";
        var heading = T("heading", date: null); heading["is_heading"] = true;
        var candidates = DayPlan.PlanCandidates(new List<JsonObject> { T("someday", date: null), child, heading, T("keep", date: null) }, Friday, C, new HashSet<string> { "someday" });
        Assert.Equal(new[] { "keep" }, candidates.All.Select(t => t.Id()).ToArray());
    }

    [Fact]
    public void PlanCandidatesAreCapped()
    {
        var tasks = Enumerable.Range(0, 12).Select(i => T("t" + i, date: "2026-11-21")).ToList();
        Assert.Equal(5, DayPlan.PlanCandidates(tasks, Friday, C, limit: 5).Tomorrow.Count);
        Assert.True(DayPlan.PlanCandidates(new List<JsonObject>(), Friday, C).IsEmpty);
    }
}
