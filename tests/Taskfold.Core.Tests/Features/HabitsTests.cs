using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>
/// Port of HabitsTests.swift. Histories are produced by <see cref="Complete"/>, a faithful stand-in for the Swift
/// completion path (mark the open occurrence done, create the successor with <c>recurrence_parent_id</c> = root and the
/// next due day after the completion), so a series' history is recoverable from task rows alone.
/// </summary>
public class HabitsTests
{
    const string Account = "owner";
    static HabitCalendar Cal(string zone = "Europe/Copenhagen", DayOfWeek first = DayOfWeek.Monday) => new(TimeZoneInfo.FindSystemTimeZoneById(zone), first);
    static DateTimeOffset Day(string text, HabitCalendar c) => Habits.StartOfDay(DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture), c.Zone);
    static DateTimeOffset At(string text, HabitCalendar c, int hour = 9) => Day(text, c).AddHours(hour);
    static string Add(string text, int n) => Wire.Day(DateOnly.ParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture).AddDays(n));

    static JsonObject Series(string type = "daily", int interval = 1, int[]? days = null, string start = "", bool from = false, params (string, JsonNode?)[] extra)
    {
        var row = R.O(("id", "00000000-0000-4000-8000-000000000001"), ("user_id", Account), ("title", "Read 20 pages"), ("completed", false), ("priority", 4),
            ("created_at", "2026-01-01T09:00:00Z"), ("due_date", start), ("is_recurring", true));
        var pattern = new JsonObject { ["type"] = type, ["interval"] = interval };
        if (days is not null) { var a = new JsonArray(); foreach (var d in days) a.Add(d); pattern["daysOfWeek"] = a; }
        if (from) pattern["fromCompletion"] = true;
        row["recurrence_pattern"] = pattern;
        foreach (var (k, v) in extra) row[k] = v?.DeepClone();
        return row;
    }

    static HashSet<string> HS(params string[] xs) => xs.ToHashSet();
    static int succ;
    static void Complete(List<JsonObject> tasks, DateTimeOffset when, HabitCalendar c)
    {
        var open = tasks.Where(t => !t.Bool("completed")).OrderBy(t => t.StrOr("due_date"), StringComparer.Ordinal).First();
        var zone = Habits.TaskZone(open, c.Zone);
        var completionDay = DateOnly.ParseExact(Habits.DayKey(when, zone), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var next = HabitRecurrence.Next(open, zone, completionDay);
        open["completed"] = true; open["completed_at"] = Wire.Instant(when);
        if (next is not { } n) return;
        var s = open.Clone();
        s["id"] = $"10000000-0000-4000-8000-{++succ:000000000000}"; s["completed"] = false; s["completed_at"] = null;
        s["due_date"] = Wire.Day(n); s["recurrence_parent_id"] = Habits.Root(open);
        tasks.Add(s);
    }

    static HabitReading Read(List<JsonObject> tasks, string today, HabitCalendar c, params HabitVacationRange[] vacations)
        => Habits.Read(Habits.Root(tasks[0]), tasks, c, At(today, c, 12), vacations)!;
    static HabitDayState[] States(HabitReading r) => r.Week.Select(d => d.State).ToArray();
    static JsonObject Order(string[] ids, string user = "owner") => R.O(("id", Habits.Key), ("user_id", user), ("ids", R.A(ids)));

    [Fact]
    public void SeriesIdentityFollowsTheRecurrenceRoot()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-02") };
        Complete(tasks, At("2026-11-02", c), c);
        Assert.Equal(2, tasks.Count);
        var root = tasks[0].Id();
        Assert.Equal(root, Habits.Root(tasks[0])); Assert.Equal(root, Habits.Root(tasks[1]));
        Complete(tasks, At("2026-11-03", c), c);
        Assert.Equal([root], tasks.Select(Habits.Root).Distinct());
        Assert.Equal(3, Habits.Family(root, tasks).Count);
        Assert.Equal("2026-11-04", Habits.OpenOccurrence(root, tasks)?.Str("due_date"));
    }

    [Fact]
    public void EligibilityNeedsARepeatingOwnedOrdinaryTask()
    {
        Assert.False(Habits.Eligible(R.Task("p", ("user_id", Account)), Account));
        Assert.True(Habits.Eligible(Series(start: "2026-11-02"), Account));
        Assert.False(Habits.Eligible(Series(start: "2026-11-02"), "someone-else"));
        Assert.False(Habits.Eligible(Series(start: "2026-11-02", extra: ("is_heading", true)), Account));
        Assert.False(Habits.Eligible(Series("nonsense", start: "2026-11-02"), Account));
        Assert.False(Habits.Eligible(Series(start: "2026-11-02"), ""));
    }

    [Fact]
    public void SetTrackedWritesOneOrderedRowAndIsIdempotent()
    {
        var task = Series(start: "2026-11-02");
        var add = Habits.SetTracked(task, true, [task], [], Account);
        Assert.Single(add);
        Assert.Equal(("view_orders", "planning:habits", "POST"), (add[0].Table, add[0].RecordId, add[0].Method));
        Assert.Equal([task.Id()], add[0].Fields.Strings("ids")); Assert.Equal(Account, add[0].Fields.Str("user_id"));
        var row = add[0].Fields.Clone();
        Assert.Empty(Habits.SetTracked(task, true, [task], [row], Account));
        var remove = Habits.SetTracked(task, false, [task], [row], Account);
        Assert.Equal("PATCH", remove[0].Method); Assert.Empty(remove[0].Fields.Strings("ids"));
        Assert.Empty(Habits.SetTracked(task, false, [task], [], Account));
    }

    [Fact]
    public void TrackingAnIneligibleTaskIsRefusedAndAnotherWorkspaceRowIsNotTouched()
    {
        var plain = R.Task("p", ("user_id", Account));
        Assert.Throws<FeatureFailure>(() => Habits.SetTracked(plain, true, [plain], [], Account));
        var task = Series(start: "2026-11-02");
        Assert.Throws<FeatureFailure>(() => Habits.SetTracked(task, true, [task], [Order([], "another")], Account));
    }

    [Fact]
    public void TheKeyAndListFitTheServerLimits()
    {
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Habits.Key) <= 300);
        Assert.True(Habits.MaxHabits <= 10_000);
        Assert.StartsWith("planning:", Habits.Key);
    }

    [Fact]
    public void PruningDropsDeletedFinishedAndNonRepeatingSeriesKeepingOrder()
    {
        var c = Cal();
        var a = new List<JsonObject> { Series(start: "2026-11-02") };
        var b = Series(start: "2026-11-02"); b["id"] = "00000000-0000-4000-8000-000000000002";
        var gone = Series(start: "2026-11-02"); gone["id"] = "00000000-0000-4000-8000-000000000003"; gone["is_recurring"] = false;
        Complete(a, At("2026-11-02", c), c);
        var tasks = a.Concat([b, gone]).ToList();
        var ids = new[] { gone.Id(), b.Id(), "deleted-task", a[0].Id(), b.Id() };
        Assert.Equal([b.Id(), a[0].Id()], Habits.Pruned(ids, tasks, Account));
        Assert.Empty(Habits.Pruned([b.Id()], tasks, "other"));
        var write = Habits.SetTracked(b, true, tasks, [Order(ids)], Account);
        Assert.Equal([b.Id(), a[0].Id()], write[0].Fields.Strings("ids"));
    }

    [Fact]
    public void ReorderKeepsUnknownIdsOutAndMissingOnesAtTheEnd()
    {
        var b = Series(start: "2026-11-02"); b["id"] = "00000000-0000-4000-8000-000000000002";
        var a = Series(start: "2026-11-02");
        var changes = Habits.Reorder([b.Id(), "ghost"], [a, b], [Order([a.Id(), b.Id()])], Account);
        Assert.Equal([b.Id(), a.Id()], changes[0].Fields.Strings("ids"));
        Assert.Empty(Habits.Reorder([a.Id(), b.Id()], [a, b], [Order([a.Id(), b.Id()])], Account));
    }

    [Fact]
    public void ScheduleSummaries()
    {
        Assert.Equal("Every day", Habits.ScheduleSummary(Series(start: "2026-11-02")));
        Assert.Equal("Every 3 days", Habits.ScheduleSummary(Series(interval: 3, start: "2026-11-02")));
        Assert.Equal("Every weekday", Habits.ScheduleSummary(Series("weekly", days: [1, 2, 3, 4, 5], start: "2026-11-02")));
        Assert.Equal("Every weekend", Habits.ScheduleSummary(Series("weekly", days: [6, 0], start: "2026-11-02")));
        Assert.Equal("Every Mon, Wed, Fri", Habits.ScheduleSummary(Series("weekly", days: [1, 3, 5], start: "2026-11-02")));
        Assert.Equal("Every 2 weeks on Tue", Habits.ScheduleSummary(Series("weekly", interval: 2, days: [2], start: "2026-11-02")));
        Assert.Equal("Every week", Habits.ScheduleSummary(Series("weekly", start: "2026-11-02")));
    }

    [Fact]
    public void ScheduledDaysSkipDaysTheRuleDoesNotHit()
    {
        var c = Cal();
        var weekdays = Habits.ScheduledDays(Series("weekly", days: [1, 2, 3, 4, 5], start: "2026-11-02"), "2026-11-02", "2026-11-15", c);
        Assert.Equal(10, weekdays.Count); Assert.DoesNotContain("2026-11-07", weekdays); Assert.DoesNotContain("2026-11-08", weekdays);
        Assert.Equal(HS("2026-11-02", "2026-11-04", "2026-11-06", "2026-11-09", "2026-11-11", "2026-11-13"),
            Habits.ScheduledDays(Series("weekly", days: [1, 3, 5], start: "2026-11-02"), "2026-11-02", "2026-11-15", c));
        Assert.Equal(HS("2026-11-02", "2026-11-04", "2026-11-06", "2026-11-08"), Habits.ScheduledDays(Series(interval: 2, start: "2026-11-02"), "2026-11-02", "2026-11-09", c));
        Assert.Equal(HS("2026-11-02"), Habits.ScheduledDays(Series(interval: 3, start: "2026-11-02", from: true), "2026-11-02", "2026-11-30", c));
        Assert.Equal(HS("2026-11-02", "2026-11-03", "2026-11-04"), Habits.ScheduledDays(Series(start: "2026-11-02", extra: ("recurrence_end_date", "2026-11-04")), "2026-11-02", "2026-11-30", c));
        Assert.Empty(Habits.ScheduledDays(Series(start: "2026-11-02"), "2026-11-10", "2026-11-02", c));
    }

    [Fact]
    public void DailyStreakCountsConsecutiveDaysAndTodayPendingNeverBreaksIt()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-02") };
        for (var d = 2; d <= 6; d++) Complete(tasks, At($"2026-11-0{d}", c), c);
        var reading = Read(tasks, "2026-11-07", c);
        Assert.Equal(5, reading.CurrentStreak.Length); Assert.Equal(HabitDayState.Pending, reading.Week[^1].State);
        Assert.False(reading.DoneToday); Assert.True(reading.ScheduledToday); Assert.True(reading.CanCheckIn);
        Assert.Equal(tasks[^1].Id(), reading.OccurrenceId);
        Complete(tasks, At("2026-11-07", c), c);
        var done = Read(tasks, "2026-11-07", c);
        Assert.Equal(6, done.CurrentStreak.Length); Assert.True(done.DoneToday); Assert.False(done.CanCheckIn); Assert.Equal(6, done.BestStreak.Length);
    }

    [Fact]
    public void AMissedDayEndsTheStreakButNotTheBest()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-02") };
        for (var d = 2; d <= 5; d++) Complete(tasks, At($"2026-11-0{d}", c), c);
        Complete(tasks, At("2026-11-07", c), c);
        var reading = Read(tasks, "2026-11-08", c);
        Assert.Equal(new HabitStreak(1, null), reading.CurrentStreak); Assert.Equal(4, reading.BestStreak.Length);
        Assert.Equal(HabitDayState.Missed, reading.Week.First(d => d.Id == "2026-11-06").State);
    }

    [Fact]
    public void WeekdayHabitSkipsTheWeekendWithoutBreakingTheStreak()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series("weekly", days: [1, 2, 3, 4, 5], start: "2026-11-02") };
        foreach (var d in new[] { "2026-11-02", "2026-11-03", "2026-11-04", "2026-11-05", "2026-11-06", "2026-11-09", "2026-11-10" }) Complete(tasks, At(d, c), c);
        var reading = Read(tasks, "2026-11-11", c);
        Assert.Equal(7, reading.CurrentStreak.Length);
        Assert.Equal([HabitDayState.Done, HabitDayState.Done, HabitDayState.NotScheduled, HabitDayState.NotScheduled, HabitDayState.Done, HabitDayState.Done, HabitDayState.Pending], States(reading));
        Assert.Equal("Every weekday", reading.Schedule);
        var saturday = Read(tasks, "2026-11-14", c);
        Assert.False(saturday.ScheduledToday); Assert.False(saturday.CanCheckIn);
        Assert.Equal(HabitDayState.NotScheduled, saturday.Week[^1].State); Assert.Equal(0, saturday.CurrentStreak.Length);
    }

    [Fact]
    public void MissingAScheduledWeekdayBreaksAWeekdayStreak()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series("weekly", days: [1, 3, 5], start: "2026-11-02") };
        Complete(tasks, At("2026-11-02", c), c); Complete(tasks, At("2026-11-04", c), c); Complete(tasks, At("2026-11-09", c), c);
        var reading = Read(tasks, "2026-11-10", c);
        Assert.Equal(1, reading.CurrentStreak.Length); Assert.Equal(2, reading.BestStreak.Length);
    }

    [Fact]
    public void ACompletionCountsForTheDayItHappenedWhenThatDayIsScheduled()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-02") };
        Complete(tasks, At("2026-11-02", c), c); Complete(tasks, At("2026-11-05", c), c);
        var states = Read(tasks, "2026-11-06", c).Week.ToDictionary(d => d.Id, d => d.State);
        Assert.Equal(HabitDayState.Done, states["2026-11-05"]);
        Assert.Equal(HabitDayState.Missed, states["2026-11-03"]); Assert.Equal(HabitDayState.Missed, states["2026-11-04"]);
    }

    [Fact]
    public void AnEarlyCompletionCountsForTheDayItWasDue()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series("weekly", days: [1, 3, 5], start: "2026-11-02") };
        Complete(tasks, At("2026-11-02", c), c); Complete(tasks, At("2026-11-03", c), c);
        var reading = Read(tasks, "2026-11-04", c);
        var states = reading.Week.ToDictionary(d => d.Id, d => d.State);
        Assert.Equal(HabitDayState.Done, states["2026-11-04"]); Assert.Equal(HabitDayState.NotScheduled, states["2026-11-03"]);
        Assert.Equal(2, reading.CurrentStreak.Length);
    }

    [Fact]
    public void HistoryBeforeTheFirstOccurrenceIsUntrackedAndStreaksReportSince()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-05") };
        Complete(tasks, At("2026-11-05", c), c); Complete(tasks, At("2026-11-06", c), c);
        var reading = Read(tasks, "2026-11-07", c);
        Assert.Equal("2026-11-05", reading.TrackedSince);
        Assert.Equal([HabitDayState.Untracked, HabitDayState.Untracked, HabitDayState.Untracked, HabitDayState.Untracked, HabitDayState.Done, HabitDayState.Done, HabitDayState.Pending], States(reading));
        Assert.Equal(new HabitStreak(2, "2026-11-05"), reading.CurrentStreak); Assert.Equal("2026-11-05", reading.BestStreak.Since);
        Assert.Equal(2, reading.MonthScheduled); Assert.Equal(100, reading.MonthRate);
        Assert.Equal("2-day streak, since 2026-11-05", Habits.StreakText(reading.CurrentStreak, x => x));
    }

    [Fact]
    public void AMissEndsAStreakWithoutASinceDate()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-01") };
        Complete(tasks, At("2026-11-01", c), c); Complete(tasks, At("2026-11-04", c), c);
        Assert.Equal(new HabitStreak(1, null), Read(tasks, "2026-11-05", c).CurrentStreak);
    }

    [Fact]
    public void ABrandNewHabitHasNoStreakAndTodayPending()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-07") };
        var reading = Read(tasks, "2026-11-07", c);
        Assert.Equal(HabitStreak.None, reading.CurrentStreak); Assert.Equal(HabitStreak.None, reading.BestStreak);
        Assert.Equal(HabitDayState.Pending, reading.Week[^1].State); Assert.Null(reading.MonthRate); Assert.Empty(reading.Recent);
    }

    [Fact]
    public void VacationFreezesStreaksAndStillCountsACheckIn()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-02") };
        Complete(tasks, At("2026-11-02", c), c); Complete(tasks, At("2026-11-03", c), c); Complete(tasks, At("2026-11-07", c), c);
        var vacation = new HabitVacationRange("2026-11-04", "2026-11-06");
        var frozen = Read(tasks, "2026-11-08", c, vacation);
        var states = frozen.Week.ToDictionary(d => d.Id, d => d.State);
        Assert.Equal(HabitDayState.Vacation, states["2026-11-04"]); Assert.Equal(HabitDayState.Vacation, states["2026-11-06"]);
        Assert.Equal(3, frozen.CurrentStreak.Length);
        Assert.Equal(1, Read(tasks, "2026-11-08", c).CurrentStreak.Length);
        var during = new List<JsonObject> { Series(start: "2026-11-02") };
        Complete(during, At("2026-11-02", c), c); Complete(during, At("2026-11-03", c), c); Complete(during, At("2026-11-04", c), c);
        var r = Read(during, "2026-11-05", c, new HabitVacationRange("2026-11-03", "2026-11-04"));
        Assert.Equal(HabitDayState.Done, r.Week.First(d => d.Id == "2026-11-04").State); Assert.Equal(3, r.CurrentStreak.Length);
    }

    [Fact]
    public void VacationDaysAreOutOfTheMonthRate()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-02") };
        Complete(tasks, At("2026-11-02", c), c);
        var reading = Read(tasks, "2026-11-06", c, new HabitVacationRange("2026-11-03", "2026-11-04"));
        Assert.Equal(1, reading.MonthDone); Assert.Equal(2, reading.MonthScheduled); Assert.Equal(50, reading.MonthRate);
    }

    [Fact]
    public void MonthRateCountsOnlyScheduledJudgedDaysThisMonth()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series("weekly", days: [1, 3, 5], start: "2026-10-26") };
        foreach (var d in new[] { "2026-10-26", "2026-10-28", "2026-10-30", "2026-11-02" }) Complete(tasks, At(d, c), c);
        var reading = Read(tasks, "2026-11-09", c);
        Assert.Equal(1, reading.MonthDone); Assert.Equal(3, reading.MonthScheduled); Assert.Equal(33, reading.MonthRate);
    }

    [Fact]
    public void HeatmapIsTwelveWeeksOfSevenDaysEndingThisWeek()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-08-24") };
        for (var o = 0; o < 30; o++) Complete(tasks, At(Add("2026-08-24", o), c), c);
        var reading = Read(tasks, "2026-11-11", c);
        Assert.Equal(12, reading.Heatmap.Count); Assert.All(reading.Heatmap, w => Assert.Equal(7, w.Days.Count));
        Assert.Equal("2026-11-09", reading.Heatmap[^1].Id); Assert.Equal("2026-08-24", reading.Heatmap[0].Id);
        Assert.Equal([HabitDayState.Missed, HabitDayState.Missed, HabitDayState.Pending, HabitDayState.Future, HabitDayState.Future, HabitDayState.Future, HabitDayState.Future], reading.Heatmap[^1].Days.Select(d => d.State));
        Assert.All(reading.Heatmap[0].Days, d => Assert.Equal(HabitDayState.Done, d.State));
        Assert.Equal("Week of 24 Aug: 7 of 7 scheduled days done", reading.Heatmap[0].Summary);
        Assert.Equal("Week of 9 Nov: 0 of 2 scheduled days done, today still to do", reading.Heatmap[^1].Summary);
    }

    [Fact]
    public void HeatmapFollowsTheWeekStartAndTheEarlierWeeksAreUntracked()
    {
        var tasks = new List<JsonObject> { Series(start: "2026-11-04") };
        var sunday = Read(tasks, "2026-11-11", Cal(first: DayOfWeek.Sunday));
        Assert.Equal("2026-11-08", sunday.Heatmap[^1].Id);
        Assert.Equal(Day("2026-11-08", Cal()), sunday.Heatmap[^1].Days[0].Date);
        Assert.All(sunday.Heatmap[0].Days, d => Assert.Equal(HabitDayState.Untracked, d.State));
        Assert.EndsWith("not tracked yet", sunday.Heatmap[0].Summary);
        var notScheduled = Read([Series("weekly", days: [1], start: "2026-11-02")], "2026-11-13", Cal());
        Assert.Equal("Week of 9 Nov: 0 of 1 scheduled day done", notScheduled.Heatmap[^1].Summary);
    }

    [Fact]
    public void DaysAreKeyedInTheCalendarZoneAcrossTheClockChange()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-10-23") };
        foreach (var d in new[] { "2026-10-23", "2026-10-24", "2026-10-25", "2026-10-26" }) Complete(tasks, At(d, c, 23), c);
        var reading = Read(tasks, "2026-10-27", c);
        Assert.Equal(4, reading.CurrentStreak.Length);
        Assert.Equal(["2026-10-21", "2026-10-22", "2026-10-23", "2026-10-24", "2026-10-25", "2026-10-26", "2026-10-27"], reading.Week.Select(d => d.Id));
        Assert.Equal(["2026-10-26", "2026-10-25", "2026-10-24", "2026-10-23"], reading.Recent.Select(r => r.Day));
    }

    [Fact]
    public void ALateEveningCheckInDoesNotSlideIntoTheNextDayInAnotherZone()
    {
        var tokyo = Cal("Asia/Tokyo"); var tasks = new List<JsonObject> { Series(start: "2026-11-02") };
        Complete(tasks, At("2026-11-02", tokyo, 23).AddSeconds(1800), tokyo);
        var reading = Read(tasks, "2026-11-03", tokyo);
        Assert.Equal("2026-11-02", reading.Recent[0].Day); Assert.Equal(1, reading.CurrentStreak.Length);
    }

    [Fact]
    public void TheSpringForwardDayKeepsAllSevenDaysDistinct()
    {
        var ny = Cal("America/New_York"); var tasks = new List<JsonObject> { Series(start: "2026-03-05") };
        foreach (var d in new[] { "2026-03-05", "2026-03-06", "2026-03-07", "2026-03-08", "2026-03-09" }) Complete(tasks, At(d, ny, 20), ny);
        var reading = Read(tasks, "2026-03-10", ny);
        Assert.Equal(7, reading.Week.Select(d => d.Id).Distinct().Count()); Assert.Equal(5, reading.CurrentStreak.Length);
    }

    [Fact]
    public void TodaySummaryCountsHabitsDueOrDoneToday()
    {
        var c = Cal();
        var a = new List<JsonObject> { Series(start: "2026-11-09") };
        var b = Series(start: "2026-11-09"); b["id"] = "00000000-0000-4000-8000-000000000002";
        var later = Series(start: "2026-11-12"); later["id"] = "00000000-0000-4000-8000-000000000003";
        var tasks = a.Concat([b, later]).ToList();
        Assert.Null(Habits.Today([], tasks, "2026-11-09", c));
        Assert.Equal(new Habits.TodaySummary(0, 2), Habits.Today([a[0].Id(), b.Id(), later.Id()], tasks, "2026-11-09", c));
        Complete(a, At("2026-11-09", c), c); tasks = a.Concat([b, later]).ToList();
        var summary = Habits.Today([a[0].Id(), b.Id(), later.Id()], tasks, "2026-11-09", c);
        Assert.Equal(new Habits.TodaySummary(1, 2), summary); Assert.Equal("Habits 1/2", summary!.Label);
        Assert.Null(Habits.Today([later.Id()], tasks, "2026-11-09", c));
    }

    [Fact]
    public void RecentCompletionsAreNewestFirstAndBounded()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-09-01") };
        for (var o = 0; o < 40; o++) Complete(tasks, At(Add("2026-09-01", o), c), c);
        var reading = Read(tasks, "2026-10-12", c);
        Assert.Equal(Habits.RecentLimit, reading.Recent.Count); Assert.Equal("2026-10-10", reading.Recent[0].Day);
        Assert.Equal(reading.Recent.Select(r => r.CompletedAt).OrderByDescending(x => x), reading.Recent.Select(r => r.CompletedAt));
    }

    [Fact]
    public void SpokenSummaryNamesTheStreakAndToday()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-10-27") };
        for (var o = 0; o < 12; o++) Complete(tasks, At(Add("2026-10-27", o), c), c);
        Assert.Equal("Read 20 pages, 12-day streak, done today", Habits.Spoken(Read(tasks, "2026-11-07", c)));
        Assert.Equal("Read 20 pages, 12-day streak, not done today", Habits.Spoken(Read(tasks, "2026-11-08", c)));
        Assert.Equal("Read 20 pages, no streak yet, not scheduled today", Habits.Spoken(Read([Series("weekly", days: [1], start: "2026-11-02")], "2026-11-04", c)));
    }

    [Fact]
    public void AFinishedSeriesStillReadsButCannotCheckIn()
    {
        var c = Cal(); var tasks = new List<JsonObject> { Series(start: "2026-11-02", extra: ("recurrence_end_date", "2026-11-03")) };
        Complete(tasks, At("2026-11-02", c), c); Complete(tasks, At("2026-11-03", c), c);
        Assert.Null(Habits.OpenOccurrence(tasks[0].Id(), tasks));
        var reading = Read(tasks, "2026-11-04", c);
        Assert.Null(reading.OccurrenceId); Assert.False(reading.CanCheckIn);
        Assert.Empty(Habits.Pruned([tasks[0].Id()], tasks, Account));
    }

    [Fact]
    public void AnUnknownSeriesReadsAsNothing() => Assert.Null(Habits.Read("nope", [Series(start: "2026-11-02")], Cal(), DateTimeOffset.UtcNow));

    [Fact]
    public void LongHistoriesStayBounded()
    {
        var tasks = new List<JsonObject> { Series(start: "2024-01-01") };
        var reading = Read(tasks, "2026-11-11", Cal());
        Assert.Equal(12, reading.Heatmap.Count); Assert.True(reading.Week.Count <= 7); Assert.NotNull(reading.TrackedSince);
    }
}
