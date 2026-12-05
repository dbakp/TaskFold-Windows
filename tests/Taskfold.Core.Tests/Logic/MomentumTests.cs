using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

/// <summary>
/// Port of MomentumTests.swift. Skipped: the DEBUG-only PreparedInsights fixture test (needs the activity-ledger fold,
/// Snapshot and TaskActivity types that do not exist here) and the UserDefaults suite plumbing (replaced by MemoryMomentumStore).
/// </summary>
public class MomentumTests
{
    // Wednesday 14 October 2026, midday UTC.
    static readonly DateTimeOffset Now = TaskPlanning.Instant("2026-10-14T12:00:00Z")!.Value;
    static DateTimeOffset At(string s) => TaskPlanning.Instant(s)!.Value;

    static MomentumGoals Goals(string zone = "UTC", int daily = 5, int weekly = 0, int[]? active = null, int weekStart = 2)
    {
        var value = new MomentumGoals("UTC") { DailyTarget = daily, WeeklyTarget = weekly, ActiveWeekdays = (active ?? [1, 2, 3, 4, 5, 6, 7]).ToHashSet(), WeekStart = weekStart, TimeZone = zone };
        return value.Validated();
    }
    static int[] Range(int a, int b) => Enumerable.Range(a, b - a + 1).ToArray();

    /// <summary>Oldest first; the last count is today (at <paramref name="at"/>, in the goals' zone).</summary>
    static List<MomentumDayInput> Days(int[] counts, MomentumGoals goals, DateTimeOffset? at = null, Dictionary<int, MomentumCoverage>? coverage = null)
    {
        var today = Civil.Today(at ?? Now, goals.Zone);
        return counts.Select((count, index) =>
        {
            var date = Civil.AddDays(today, -(counts.Length - 1 - index))!.Value;
            return new MomentumDayInput(Civil.Key(date), date, count, coverage is not null && coverage.TryGetValue(index, out var c) ? c : MomentumCoverage.Recorded,
                !goals.ActiveWeekdays.Contains(Civil.Weekday(date) + 1));
        }).ToList();
    }
    static List<MomentumDay> States(int[] counts, MomentumGoals goals, DateTimeOffset? at = null, Dictionary<int, MomentumCoverage>? coverage = null)
        => Momentum.DayStates(Days(counts, goals, at, coverage), goals, at ?? Now);
    static (MomentumStreak Current, MomentumStreak Longest) Daily(int[] counts, MomentumGoals goals, DateTimeOffset? at = null, Dictionary<int, MomentumCoverage>? coverage = null)
        => Momentum.DailyStreaks(States(counts, goals, at, coverage));
    static int[] Repeat(int v, int n) => Enumerable.Repeat(v, n).ToArray();
    static MomentumReading Reading(int[] counts, MomentumGoals g) => new(Days(counts, g), counts.Sum(), false);

    // MARK: Daily streaks

    [Fact]
    public void StreakCountsConsecutiveMetDaysEndingToday()
    {
        var result = Daily([0, 5, 6, 5, 9], Goals());
        Assert.Equal(4, result.Current.Length); Assert.Null(result.Current.Since); Assert.Equal(4, result.Longest.Length);
    }

    [Fact]
    public void TodayNotYetDoneEndsTheStreakYesterdayWithoutBreakingIt()
    {
        var g = Goals();
        Assert.Equal(3, Daily([5, 5, 5, 2], g).Current.Length);
        Assert.Equal(3, Daily([5, 5, 5, 0], g).Current.Length);
        Assert.Equal(4, Daily([5, 5, 5, 5], g).Current.Length);
        Assert.Equal(MomentumDayState.Pending, States([5, 2], g).Last().State);
    }

    [Fact]
    public void AMissedDayBreaksTheCurrentStreakButLongestRemembersEarlierRuns()
    {
        var g = Goals();
        var result = Daily([5, 5, 5, 5, 0, 5, 5], g);
        Assert.Equal(2, result.Current.Length); Assert.Equal(4, result.Longest.Length);
        Assert.Equal(5, Daily([0, 5, 5, 0, 5, 5, 5, 5, 5], g).Longest.Length);
    }

    [Fact]
    public void RestDaysNeitherBreakNorExtendTheStreak()
    {
        var g = Goals(active: Range(2, 6));
        var monday = At("2026-10-12T09:00:00Z");
        Assert.Equal(5, Daily([5, 5, 5, 5, 5, 0, 0, 0], g, monday).Current.Length);
        Assert.Equal(6, Daily([5, 5, 5, 5, 5, 3, 4, 5], g, monday).Current.Length);
        Assert.Equal(MomentumDayState.Rest, States([5, 5, 5, 5, 5, 3, 4, 0], g, monday)[5].State);
    }

    [Fact]
    public void VacationDaysAreSkippedAndPastVacationStaysExcluded()
    {
        var g = Goals();
        g.VacationRanges = [new VacationRange("2026-10-11", "2026-10-12")];
        Assert.Equal(5, Daily([5, 5, 5, 0, 0, 5, 5], g).Current.Length);
        Assert.Equal(MomentumDayState.Vacation, States([5, 5, 5, 0, 0, 5, 5], g)[3].State);
        Assert.Equal(2, Daily([5, 5, 5, 0, 0, 5, 5], Goals()).Current.Length);
    }

    [Fact]
    public void OpenEndedVacationFreezesTheStreakAtItsValue()
    {
        var g = Goals(); g.VacationFrom = "2026-10-12";
        Assert.Equal(4, Daily([5, 5, 5, 5, 0, 0, 0], g).Current.Length);
        Assert.Equal(MomentumDayState.Vacation, States([5, 5, 5, 5, 0, 0, 0], g).Last().State);
    }

    [Fact]
    public void UntrackedHistoryEndsTheComputableStreakWithASinceDate()
    {
        var g = Goals();
        var cov = new Dictionary<int, MomentumCoverage> { [0] = MomentumCoverage.Untracked, [1] = MomentumCoverage.Untracked };
        var result = Daily([0, 0, 5, 5, 5], g, coverage: cov);
        Assert.Equal(3, result.Current.Length);
        Assert.Equal(Days([0, 0, 5, 5, 5], g)[2].Date, result.Current.Since);
        Assert.Equal(3, result.Longest.Length); Assert.NotNull(result.Longest.Since);
        Assert.Null(Daily([5, 0, 5, 5], g).Current.Since);
    }

    [Fact]
    public void PartialDayCountsAsMetOnlyWhenTheRecordedCountMeetsTheTarget()
    {
        var g = Goals();
        Assert.Equal(4, Daily([5, 5, 5, 5], g, coverage: new() { [1] = MomentumCoverage.Partial }).Current.Length);
        Assert.Equal(1, Daily([5, 5, 4, 5], g, coverage: new() { [2] = MomentumCoverage.Partial }).Current.Length);
        Assert.Equal(MomentumDayState.Missed, States([5, 4, 5], g, coverage: new() { [1] = MomentumCoverage.Partial })[1].State);
    }

    [Fact]
    public void NoDailyGoalMeansNoStreaksAndNoChip()
    {
        var g = Goals(daily: 0, weekly: 10);
        var summary = Momentum.Summary(Reading([5, 5, 5], g), g, Now);
        Assert.False(summary.HasDailyGoal); Assert.Equal(0, summary.DailyStreak.Length); Assert.Null(summary.Score); Assert.Null(summary.ChipText);
    }

    [Fact]
    public void StreakChipNeedsAtLeastTwoDays()
    {
        var g = Goals();
        Assert.Null(Momentum.Summary(Reading([0, 5], g), g, Now).ChipText);
        Assert.Equal("7-day streak", Momentum.Summary(Reading(Repeat(5, 7), g), g, Now).ChipText);
    }

    // MARK: Time zones, DST and week starts

    [Fact]
    public void StreakIsContinuousAcrossSpringAndAutumnDaylightSavingChanges()
    {
        var spring = Goals("America/New_York");
        var springNow = At("2026-03-12T15:00:00Z");
        var springDays = Days(Repeat(5, 10), spring, springNow);
        Assert.Contains(springDays, d => d.Id == "2026-03-08");
        Assert.Equal(10, springDays.Select(d => d.Id).Distinct().Count());
        Assert.Equal(10, Daily(Repeat(5, 10), spring, springNow).Current.Length);
        var autumn = Goals("Europe/Copenhagen");
        var autumnNow = At("2026-10-28T11:00:00Z");
        Assert.Equal(8, Daily(Repeat(5, 8), autumn, autumnNow).Current.Length);
        Assert.Contains(Days(Repeat(5, 8), autumn, autumnNow), d => d.Id == "2026-10-25");
    }

    [Fact]
    public void VacationRangesUseCivilDaysInTheSavedZone()
    {
        var g = Goals("Pacific/Auckland");
        g.VacationRanges = [new VacationRange("2026-10-13", "2026-10-13")];
        Assert.True(g.IsOnVacation("2026-10-13")); Assert.False(g.IsOnVacation("2026-10-14"));
        var instant = At("2026-10-13T20:00:00Z"); // already 14 October in Auckland
        Assert.IsType<VacationStatus.Off>(g.VacationStatusAt(instant));
    }

    // The weekly tests use a 21-day window ending Wednesday 14 October 2026, so index i is 24 September + i.
    [Fact]
    public void WeeklyStreakFollowsSundayAndMondayWeekStarts()
    {
        var c = Repeat(0, 21);
        c[10] = 10; c[11] = 10; // Sunday 4 Oct and Monday 5 Oct
        var monday = Goals(weekly: 10, weekStart: 2); var sunday = Goals(weekly: 10, weekStart: 1);
        Assert.Equal(2, Momentum.WeeklyStreaks(States(c, monday), monday, Now).Current.Length);
        Assert.Equal(1, Momentum.WeeklyStreaks(States(c, sunday), sunday, Now).Current.Length);
    }

    [Fact]
    public void WeeklyStreakCurrentWeekCountsOnlyOnceMetAndRestDayWorkCounts()
    {
        var g = Goals(weekly: 10, active: Range(2, 6));
        var c = Repeat(0, 21);
        c[9] = 10; // Saturday 3 October: a rest day, but weekly goals include it
        var result = Momentum.WeeklyStreaks(States(c, g), g, Now);
        Assert.Equal(1, result.Longest.Length);
        Assert.Equal(0, result.Current.Length);
        c[20] = 10;
        result = Momentum.WeeklyStreaks(States(c, g), g, Now);
        Assert.Equal(1, result.Current.Length);
    }

    [Fact]
    public void WeeklyStreakUsesExactWeeksForAKnownHistory()
    {
        var g = Goals(weekly: 10);
        var c = Repeat(0, 21);
        c[5] = 10; c[12] = 10; // 29 Sep and 6 Oct
        Assert.Equal(2, Momentum.WeeklyStreaks(States(c, g), g, Now).Current.Length);
        c[12] = 0;
        var broken = Momentum.WeeklyStreaks(States(c, g), g, Now);
        Assert.Equal(0, broken.Current.Length); Assert.Equal(1, broken.Longest.Length);
        c[20] = 10;
        Assert.Equal(1, Momentum.WeeklyStreaks(States(c, g), g, Now).Current.Length);
    }

    [Fact]
    public void WeeklyStreakStopsAtTheFirstWeekHistoryCannotJudge()
    {
        var g = Goals(weekly: 10);
        var c = Repeat(0, 21);
        c[5] = 10; c[12] = 10;
        var untracked = Enumerable.Range(0, 4).ToDictionary(i => i, _ => MomentumCoverage.Untracked);
        var result = Momentum.WeeklyStreaks(States(c, g, coverage: untracked), g, Now);
        Assert.Equal(2, result.Current.Length);
        Assert.Equal(Days(c, g)[4].Date, result.Current.Since); // since Monday 28 September
        var off = Goals(weekly: 0);
        Assert.Equal(0, Momentum.WeeklyStreaks(States(c, off), off, Now).Current.Length);
    }

    // MARK: Score

    [Fact]
    public void ScoreIsExponentiallyWeightedAndScaledToOneHundred()
    {
        var g = Goals();
        Assert.Equal(67, Momentum.Score(States(Repeat(5, 7), g)));
        Assert.Equal(100, Momentum.Score(States(Repeat(8, 7), g)));
        Assert.Equal(100, Momentum.Score(States(Repeat(50, 3), g)));
        Assert.Null(Momentum.Score(States([0], g)));
        var missYesterday = Momentum.Score(States([5, 5, 5, 5, 5, 5, 0, 0], g))!.Value;
        var missLongAgo = Momentum.Score(States([0, 5, 5, 5, 5, 5, 5, 0], g))!.Value;
        Assert.True(missYesterday < missLongAgo);
    }

    [Fact]
    public void ScoreHalfLifeIsSevenDays()
    {
        var g = Goals();
        var value = Momentum.Score(States([0, 0, 0, 0, 0, 0, 0, 0, 8], g).Select((day, index) => index != 1 && index != 8 ? day with { State = MomentumDayState.Rest, Target = null } : day).ToList());
        Assert.Equal(67, value);
    }

    [Fact]
    public void ScoreIgnoresRestVacationPendingAndIncompleteDaysAndNeverPunishesOverdue()
    {
        var g = Goals(active: Range(2, 6));
        g.VacationRanges = [new VacationRange("2026-10-05", "2026-10-06")];
        var monday = At("2026-10-12T09:00:00Z");
        Assert.Equal(67, Momentum.Score(States([0, 0, 5, 5, 5, 0, 0, 2], g, monday)));
        Assert.Equal(67, Momentum.Score(States([2, 5, 5], Goals(), coverage: new() { [0] = MomentumCoverage.Partial })));
    }

    // MARK: Levels

    [Fact]
    public void LevelBoundariesAndProgress()
    {
        Assert.Equal(["Starting", "Steady", "Focused", "Flowing", "Unstoppable", "Luminous"], Momentum.LevelNames);
        foreach (var (points, name) in new[] { (0, "Starting"), (49, "Starting"), (50, "Steady"), (249, "Steady"), (250, "Focused"), (999, "Focused"), (1000, "Flowing"), (2499, "Flowing"), (2500, "Unstoppable"), (4999, "Unstoppable"), (5000, "Luminous"), (90000, "Luminous") })
            Assert.Equal(name, Momentum.Level(points, 0).Name);
        var steady = Momentum.Level(150, 0);
        Assert.Equal(0.5, steady.Progress, 4); Assert.Equal(100, steady.Remaining); Assert.Equal("Focused", steady.Next?.Name);
        var top = Momentum.Level(6000, 0);
        Assert.Equal(1, top.Progress); Assert.Null(top.Next); Assert.Null(top.Remaining);
        Assert.Equal(0, Momentum.Level(0, 0).Progress);
    }

    [Fact]
    public void StreakMilestonesAddAModestBonusButCompletionsDriveLevels()
    {
        Assert.Equal("Starting", Momentum.Level(45, 6).Name);
        Assert.Equal("Steady", Momentum.Level(45, 7).Name);
        Assert.Equal(10 + 40 + 150 + 500, Momentum.Level(0, 365).Points);
        Assert.Equal(0, Momentum.Level(-4, 0).Points);
    }

    // MARK: Vacation document

    [Fact]
    public void VacationFieldsRoundTripWithoutBumpingVersionAndUnknownFieldsSurvive()
    {
        var g = Goals();
        g.VacationFrom = "2026-10-10"; g.VacationUntil = "2026-10-20";
        g.VacationRanges = [new VacationRange("2026-08-01", "2026-08-10")];
        var obj = g.Document();
        Assert.Equal(1, Row.NumberOf(obj["version"]));
        Assert.Equal("2026-10-10", obj.Str("vacation_from")); Assert.Equal("2026-10-20", obj.Str("vacation_until"));
        obj["something_new"] = "kept";
        var decoded = new MomentumGoals(Rec.Parse(Rec.Text(obj)));
        Assert.Equal("2026-10-10", decoded.VacationFrom); Assert.Equal("2026-10-20", decoded.VacationUntil);
        Assert.Equal(g.VacationRanges, decoded.VacationRanges);
        Assert.Equal("kept", decoded.Document().Str("something_new"));
        var open = g.Copy(); open.VacationUntil = null;
        Assert.False(open.Document().ContainsKey("vacation_until"));
        Assert.Null(new MomentumGoals(open.Document()).VacationUntil);
    }

    [Fact]
    public void OlderDocumentsWithoutVacationFieldsStillLoad()
    {
        var loaded = new MomentumGoals(Goals().Document());
        Assert.Null(loaded.VacationFrom); Assert.Empty(loaded.VacationRanges); Assert.IsType<VacationStatus.Off>(loaded.VacationStatusAt(Now));
        Assert.False(loaded.Document().ContainsKey("vacation_ranges"));
    }

    [Fact]
    public void MalformedVacationDataIsIgnoredAndNeverDiscardsTheGoals()
    {
        JsonObject Entry(string from, string until) => new() { ["from"] = from, ["until"] = until };
        var cases = new List<Dictionary<string, JsonNode?>>
        {
            new() { ["vacation_from"] = "not a date" },
            new() { ["vacation_from"] = "2026-02-30" },
            new() { ["vacation_from"] = "2026-10-10", ["vacation_until"] = "2026-10-01" },
            new() { ["vacation_until"] = "2026-10-01" },
            new() { ["vacation_from"] = 5 },
            new() { ["vacation_ranges"] = "nope" },
            new() { ["vacation_ranges"] = new JsonArray(Entry("2026-09-02", "2026-09-01")) },
        };
        foreach (var extra in cases)
        {
            var doc = Goals().Document();
            foreach (var (k, v) in extra) doc[k] = v;
            var loaded = new MomentumGoals(doc);
            Assert.Equal(5, loaded.DailyTarget); Assert.Null(loaded.VacationFrom); Assert.Empty(loaded.VacationRanges);
            Assert.IsType<VacationStatus.Off>(loaded.VacationStatusAt(Now));
            Assert.False(loaded.Document().ContainsKey("vacation_from"));
        }
    }

    [Fact]
    public void OverlappingStoredRangesKeepTheEarlierAndTheCapKeepsTheNewestTen()
    {
        JsonObject Entry(string from, string until) => new() { ["from"] = from, ["until"] = until };
        var doc = Goals().Document();
        doc["vacation_ranges"] = new JsonArray(Entry("2026-05-01", "2026-05-10"), Entry("2026-05-05", "2026-05-12"), Entry("2026-06-01", "2026-06-02"));
        var overlapping = new MomentumGoals(doc);
        Assert.Equal([new VacationRange("2026-05-01", "2026-05-10"), new VacationRange("2026-06-01", "2026-06-02")], overlapping.VacationRanges);
        var many = new JsonArray(); foreach (var m in Enumerable.Range(1, 12)) many.Add(Entry($"2026-{m:00}-01", $"2026-{m:00}-03"));
        var doc2 = Goals().Document(); doc2["vacation_ranges"] = many;
        var capped = new MomentumGoals(doc2);
        Assert.Equal(10, capped.VacationRanges.Count); Assert.Equal("2026-03-01", capped.VacationRanges.First().From);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(Rec.Text(capped.Document())) < 4096);
    }

    [Fact]
    public void BuiltValuesAreValidatedWithTheExistingMessageStyle()
    {
        var g = Goals();
        g.VacationFrom = "2026-10-10"; g.VacationUntil = "2026-10-01";
        Assert.Contains("vacation", Assert.Throws<MomentumFailureException>(() => g.Validated()).Message);
        g.VacationUntil = null; g.VacationRanges = [new VacationRange("2026-10-05", "2026-10-12")];
        Assert.Throws<MomentumFailureException>(() => g.Validated()); // overlaps the open-ended current vacation
        g.VacationRanges = [new VacationRange("2026-10-01", "2026-10-05")];
        g.Validated();
        g.VacationRanges = Enumerable.Range(0, 11).Select(i => new VacationRange($"2026-0{1 + i % 9}-0{1 + i / 9}", $"2026-0{1 + i % 9}-0{1 + i / 9}")).ToList();
        Assert.Throws<MomentumFailureException>(() => g.Validated());
    }

    [Fact]
    public void StartingAndEndingVacationArchivesHistoryAndTurnsOffAfterTheEndDate()
    {
        var g = Goals();
        g.StartVacation("2026-10-16", Now);
        Assert.Equal(new VacationStatus.On("2026-10-14", "2026-10-16"), g.VacationStatusAt(Now));
        g.StartVacation(null, Now);
        Assert.Equal(new VacationStatus.On("2026-10-14", null), g.VacationStatusAt(Now));
        g.StartVacation("2026-10-15", Now);
        var later = At("2026-10-17T09:00:00Z");
        Assert.IsType<VacationStatus.Off>(g.VacationStatusAt(later)); Assert.True(g.IsOnVacation("2026-10-15"));
        g.StartVacation(null, later);
        Assert.Equal([new VacationRange("2026-10-14", "2026-10-15")], g.VacationRanges);
        Assert.Equal(new VacationStatus.On("2026-10-17", null), g.VacationStatusAt(later));
        var end = At("2026-10-20T09:00:00Z");
        g.EndVacation(end);
        Assert.IsType<VacationStatus.Off>(g.VacationStatusAt(end));
        Assert.True(g.IsOnVacation("2026-10-19")); Assert.False(g.IsOnVacation("2026-10-20"));
        Assert.Equal(2, g.VacationRanges.Count); g.Validated();
        var same = Goals();
        same.StartVacation(null, Now); same.EndVacation(Now);
        Assert.Empty(same.VacationRanges); Assert.Null(same.VacationFrom);
        var reject = Goals();
        Assert.Throws<MomentumFailureException>(() => reject.StartVacation("2026-10-01", Now));
        Assert.Null(reject.VacationFrom);
    }

    [Fact]
    public void ScheduledVacationDoesNotFreezeYet()
    {
        var g = Goals(); g.VacationFrom = "2026-10-20";
        Assert.Equal(new VacationStatus.Scheduled("2026-10-20", null), g.VacationStatusAt(Now));
        Assert.Equal(MomentumDayState.Met, States([5, 5], g).Last().State);
    }

    [Fact]
    public void KeepingKnownFieldsTakesTheDraftsVacationOverTheRemote()
    {
        var remote = Goals(); remote.VacationFrom = "2026-10-01";
        var mine = Goals(); mine.DailyTarget = 6; mine.VacationFrom = "2026-10-12"; mine.VacationUntil = "2026-10-18";
        var merged = new MomentumGoals(MomentumGoals.KeepingKnownFields(mine.Document(), remote.Document()));
        Assert.Equal("2026-10-12", merged.VacationFrom); Assert.Equal("2026-10-18", merged.VacationUntil); Assert.Equal(6, merged.DailyTarget);
        var ended = new MomentumGoals(MomentumGoals.KeepingKnownFields(Goals().Document(), remote.Document()));
        Assert.Null(ended.VacationFrom);
    }

    // MARK: Milestones

    static MomentumSummary Summary(int streak, int total, MomentumGoals g, VacationStatus? vacation = null)
        => Momentum.Summary(Reading([5], g), g, Now) with
        {
            DailyStreak = new MomentumStreak(streak, null), Level = Momentum.Level(total, streak), Vacation = vacation ?? new VacationStatus.Off(), Reliable = true,
        };

    [Fact]
    public void StreakMilestoneFiresOnceOnTheCompletionThatMeetsTheGoal()
    {
        var g = Goals(); var defaults = new MemoryMomentumStore();
        foreach (var length in new[] { 7, 30, 100, 365 })
        {
            var suite = new MemoryMomentumStore();
            Assert.Equal(MomentumMilestone.Streak(length), MomentumCelebration.Milestone(Summary(length, 20, g), g, 5, "me", Now, suite));
            Assert.Null(MomentumCelebration.Milestone(Summary(length, 20, g), g, 5, "me", Now, suite));
        }
        foreach (var length in new[] { 1, 2, 6, 8, 29 }) Assert.Null(MomentumCelebration.Milestone(Summary(length, 20, g), g, 5, "me", Now, defaults));
        Assert.Null(MomentumCelebration.Milestone(Summary(7, 20, g), g, 6, "me", Now, defaults));
        var next = new MemoryMomentumStore();
        _ = MomentumCelebration.Milestone(Summary(7, 20, g), g, 5, "me", Now, next);
        Assert.Equal(MomentumMilestone.Streak(30), MomentumCelebration.Milestone(Summary(30, 20, g), g, 5, "me", Now.AddSeconds(86400), next));
    }

    [Fact]
    public void LevelUpFiresOncePerLevelAndTheFirstReadOnlyRecords()
    {
        var g = Goals(); var d = new MemoryMomentumStore();
        Assert.Null(MomentumCelebration.Milestone(Summary(0, 400, g), g, 1, "me", Now, d)); // first read: silent
        Assert.Null(MomentumCelebration.Milestone(Summary(0, 999, g), g, 1, "me", Now, d));
        Assert.Equal(MomentumMilestone.Level("Flowing"), MomentumCelebration.Milestone(Summary(0, 1000, g), g, 1, "me", Now, d));
        Assert.Null(MomentumCelebration.Milestone(Summary(0, 1000, g), g, 1, "me", Now, d));
        Assert.Null(MomentumCelebration.Milestone(Summary(0, 999, g), g, 1, "me", Now, d));
        Assert.Null(MomentumCelebration.Milestone(Summary(0, 999, g), g, 1, "other", Now, d));
    }

    [Fact]
    public void AStreakOutranksALevelUpOnTheSameCompletionAndVacationSilencesBoth()
    {
        var g = Goals(); var d = new MemoryMomentumStore();
        _ = MomentumCelebration.Milestone(Summary(0, 10, g), g, 1, "me", Now, d);
        Assert.Equal(MomentumMilestone.Streak(7), MomentumCelebration.Milestone(Summary(7, 60, g), g, 5, "me", Now, d));
        var quiet = new MemoryMomentumStore();
        _ = MomentumCelebration.Milestone(Summary(0, 10, g), g, 1, "me", Now, quiet);
        Assert.Null(MomentumCelebration.Milestone(Summary(7, 60, g, new VacationStatus.On("2026-10-14", null)), g, 5, "me", Now, quiet));
        Assert.Equal("7-day streak", MomentumMilestone.Streak(7).Title); Assert.Equal("Level up", MomentumMilestone.Level("Steady").Title);
    }

    // MARK: Whole history

    [Fact]
    public void SummaryCombinesStreaksScoreLevelAndTheLastSevenDays()
    {
        var g = Goals(weekly: 20);
        var summary = Momentum.Summary(Reading(Repeat(5, 8), g), g, Now);
        Assert.Equal(8, summary.DailyStreak.Length); Assert.Equal(8, summary.LongestDailyStreak.Length); Assert.Equal(7, summary.Week.Count);
        Assert.Equal(Enumerable.Repeat(MomentumDayState.Met, 7), summary.Week.Select(d => d.State));
        Assert.Equal(40, summary.TotalCompletions); Assert.Equal(50, summary.Level.Points); Assert.Equal("Steady", summary.Level.Name); Assert.Equal(67, summary.Score);
        Assert.IsType<VacationStatus.Off>(summary.Vacation); Assert.Equal("8-day streak", summary.ChipText);
    }

    [Fact]
    public void DayStatesCoverMetMissedRestVacationAndPending()
    {
        var g = Goals(active: Range(2, 6));
        g.VacationRanges = [new VacationRange("2026-10-07", "2026-10-07")];
        var monday = At("2026-10-12T09:00:00Z");
        var result = States([5, 0, 0, 5, 0, 0, 1], g, monday).Select(d => d.State).ToList();
        Assert.Equal([MomentumDayState.Met, MomentumDayState.Vacation, MomentumDayState.Missed, MomentumDayState.Met, MomentumDayState.Rest, MomentumDayState.Rest, MomentumDayState.Pending], result);
    }
}
