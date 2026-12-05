using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of PomodoroTests.swift (pure parts).</summary>
public class PomodoroTests
{
    const string Task = "00000000-0000-4000-8000-0000000000aa";
    static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    static DateTimeOffset Later(double s) => T0.AddSeconds(s);
    static readonly PomodoroSettings Settings = new();
    static string Sid() => Guid.NewGuid().ToString("D");
    static FocusSession Session(int minutes = 25, DateTimeOffset? start = null, string? id = null) => FocusSession.Start(Task, minutes, start ?? T0, id);

    [Fact]
    public void DefaultsAreTheClassicRhythm()
    {
        Assert.Equal([25, 5, 15, 4], [Settings.WorkMinutes, Settings.ShortBreakMinutes, Settings.LongBreakMinutes, Settings.RoundsBeforeLongBreak]);
        Assert.False(Settings.AutoStart);
        Assert.Equal([25, 5, 15], [Settings.Minutes(PomodoroPhase.Work), Settings.Minutes(PomodoroPhase.ShortBreak), Settings.Minutes(PomodoroPhase.LongBreak)]);
    }

    [Fact]
    public void SettingsAreClamped()
    {
        var low = new PomodoroSettings(0, -4, 0, 1);
        Assert.Equal([1, 1, 1, 2], [low.WorkMinutes, low.ShortBreakMinutes, low.LongBreakMinutes, low.RoundsBeforeLongBreak]);
        var high = new PomodoroSettings(999, 999, 999, 99, true);
        Assert.Equal([180, 60, 120, 8], [high.WorkMinutes, high.ShortBreakMinutes, high.LongBreakMinutes, high.RoundsBeforeLongBreak]);
        Assert.True(high.AutoStart);
    }

    [Fact]
    public void AFullCycleHasThreeShortBreaksAndALongOne()
    {
        var cycle = PomodoroCycle.Start(Task, Sid());
        var phases = new List<PomodoroPhase> { cycle.Phase };
        for (var round = 1; round <= 4; round++)
        {
            Assert.Equal(round, cycle.Round);
            Assert.True(cycle.WorkEnded(Settings, T0));
            phases.Add(cycle.Phase); Assert.Equal(PomodoroStage.Ready, cycle.Stage);
            cycle.SkipBreak(Settings);
            phases.Add(cycle.Phase); Assert.Equal(PomodoroStage.Ready, cycle.Stage);
            cycle.BeginWork(Sid()); Assert.Equal(PomodoroStage.Running, cycle.Stage);
        }
        Assert.Equal([PomodoroPhase.Work, PomodoroPhase.ShortBreak, PomodoroPhase.Work, PomodoroPhase.ShortBreak, PomodoroPhase.Work, PomodoroPhase.ShortBreak, PomodoroPhase.Work, PomodoroPhase.LongBreak, PomodoroPhase.Work], phases);
        Assert.Equal(1, cycle.Round);
    }

    [Fact]
    public void TheLongBreakCadenceFollowsTheSetting()
    {
        var two = new PomodoroSettings(25, 5, 15, 2);
        var cycle = PomodoroCycle.Start(Task, Sid());
        cycle.WorkEnded(two, T0); Assert.Equal(PomodoroPhase.ShortBreak, cycle.Phase);
        cycle.SkipBreak(two); cycle.BeginWork(Sid());
        cycle.WorkEnded(two, T0); Assert.Equal(PomodoroPhase.LongBreak, cycle.Phase);
    }

    [Fact]
    public void WorkEndsOnlyOnceAndOnlyFromWork()
    {
        var cycle = PomodoroCycle.Start(Task, Sid());
        Assert.True(cycle.WorkEnded(Settings, T0)); Assert.False(cycle.WorkEnded(Settings, T0));
        var fresh = PomodoroCycle.Start(Task, Sid());
        fresh.SkipBreak(Settings); Assert.Equal(PomodoroPhase.Work, fresh.Phase);
        fresh.StartBreak(Settings, T0); Assert.Null(fresh.Clock);
    }

    [Fact]
    public void BreakTimerRunsPausesAndResumesWithoutLosingTime()
    {
        var cycle = PomodoroCycle.Start(Task, Sid());
        cycle.WorkEnded(Settings, T0); cycle.StartBreak(Settings, Later(10));
        Assert.Equal(PomodoroStage.Running, cycle.Stage); Assert.Equal(300, cycle.Clock!.DurationSeconds);
        cycle.PauseBreak(Later(70));
        Assert.Equal(PomodoroStage.Paused, cycle.Stage); Assert.Equal(240, cycle.Clock!.Remaining(Later(900)));
        cycle.ResumeBreak(Later(1000));
        Assert.Equal(140, cycle.Clock!.Remaining(Later(1100)));
        Assert.False(cycle.BreakEnded(Settings, Later(1100)));
        Assert.True(cycle.BreakEnded(Settings, Later(1240)));
        Assert.Equal(PomodoroPhase.Work, cycle.Phase); Assert.Equal(PomodoroStage.Ready, cycle.Stage); Assert.Equal(2, cycle.Round);
        Assert.False(cycle.BreakEnded(Settings, Later(1300)));
    }

    [Fact]
    public void LongBreakUsesItsOwnLength()
    {
        var cycle = new PomodoroCycle { TaskId = Task, Round = 4, Phase = PomodoroPhase.Work, Stage = PomodoroStage.Running, SessionId = Sid() };
        cycle.WorkEnded(Settings, T0); cycle.StartBreak(Settings, T0);
        Assert.Equal(PomodoroPhase.LongBreak, cycle.Phase); Assert.Equal(900, cycle.Clock!.DurationSeconds);
    }

    [Fact]
    public void AutoStartBeginsTheBreakWhenWorkEnded()
    {
        var auto = new PomodoroSettings(25, 5, 15, 4, true);
        var cycle = PomodoroCycle.Start(Task, Sid());
        cycle.WorkEnded(auto, T0);
        Assert.Equal(PomodoroStage.Running, cycle.Stage); Assert.Equal(180, cycle.Clock!.Remaining(Later(120)));
    }

    [Fact]
    public void LabelsAndSpokenText()
    {
        var cycle = new PomodoroCycle { TaskId = Task, Round = 2, Phase = PomodoroPhase.Work, Stage = PomodoroStage.Running };
        Assert.Equal("Work · 2 of 4", cycle.Label(4)); Assert.Equal("2 of 4", cycle.RoundText(4));
        Assert.Equal("Focus, work round 2 of 4, 14 minutes left", cycle.Spoken(4, 14 * 60));
        Assert.Equal("Focus, work round 2 of 4, 1 minute left", cycle.Spoken(4, 30));
        cycle.Phase = PomodoroPhase.ShortBreak; Assert.Equal("Break", cycle.Label(4));
        cycle.Phase = PomodoroPhase.LongBreak; Assert.Equal("Long break", cycle.Label(4));
        Assert.Equal("Focus, long break", cycle.Spoken(4, null));
    }

    [Fact]
    public void ReconcileMirrorsAPausedAndResumedSession()
    {
        var s = Session(); var cycle = PomodoroCycle.Start(Task, s.Id);
        var paused = s.Paused(Later(60));
        Assert.Equal(PomodoroStage.Paused, PomodoroCycle.Reconcile(cycle, paused, Settings, Later(61)).Cycle!.Stage);
        var resumed = paused.Resumed(Later(120));
        var outcome = PomodoroCycle.Reconcile(cycle, resumed, Settings, Later(121));
        Assert.Equal(PomodoroStage.Running, outcome.Cycle!.Stage); Assert.Null(outcome.Completed);
    }

    [Fact]
    public void RelaunchAfterTheWorkIntervalCountsOneRound()
    {
        var s = Session(); var cycle = PomodoroCycle.Start(Task, s.Id);
        var outcome = PomodoroCycle.Reconcile(cycle, s, Settings, Later(25 * 60 + 90));
        Assert.Equal(PomodoroPhase.ShortBreak, outcome.Cycle!.Phase); Assert.Equal(PomodoroStage.Ready, outcome.Cycle.Stage);
        Assert.Equal(s.Id, outcome.Completed!.SessionId); Assert.Equal(Task, outcome.Completed.TaskId); Assert.Equal(Later(25 * 60), outcome.Completed.End);
        var again = PomodoroCycle.Reconcile(outcome.Cycle, s, Settings, Later(25 * 60 + 100));
        Assert.Null(again.Completed); Assert.Equal(outcome.Cycle, again.Cycle);
    }

    [Fact]
    public void RelaunchMidBreakKeepsTheBreakClock()
    {
        var s = Session(); var cycle = PomodoroCycle.Start(Task, s.Id);
        cycle.WorkEnded(Settings, Later(1500)); cycle.StartBreak(Settings, Later(1500));
        var mid = PomodoroCycle.Reconcile(cycle, s, Settings, Later(1500 + 120));
        Assert.Equal(PomodoroPhase.ShortBreak, mid.Cycle!.Phase); Assert.Equal(180, mid.Cycle.Clock!.Remaining(Later(1620)));
        var over = PomodoroCycle.Reconcile(cycle, s, Settings, Later(1500 + 400));
        Assert.Equal(PomodoroPhase.Work, over.Cycle!.Phase); Assert.Equal(PomodoroStage.Ready, over.Cycle.Stage); Assert.Equal(2, over.Cycle.Round);
    }

    [Fact]
    public void AutoStartAcrossARelaunchSpendsTheBreakThatPassed()
    {
        var auto = new PomodoroSettings(25, 5, 15, 4, true);
        var s = Session(); var cycle = PomodoroCycle.Start(Task, s.Id);
        var outcome = PomodoroCycle.Reconcile(cycle, s, auto, Later(1500 + 480));
        Assert.Equal(PomodoroPhase.Work, outcome.Cycle!.Phase); Assert.Equal(2, outcome.Cycle.Round); Assert.Equal(PomodoroStage.Ready, outcome.Cycle.Stage);
        Assert.Equal(s.Id, outcome.Completed!.SessionId);
    }

    [Fact]
    public void EndingTheSessionEarlyEndsTheCycleWithoutCounting()
    {
        var s = Session(); var cycle = PomodoroCycle.Start(Task, s.Id);
        var outcome = PomodoroCycle.Reconcile(cycle, s.Stopped(Later(300)), Settings, Later(301));
        Assert.Null(outcome.Cycle); Assert.Null(outcome.Completed);
    }

    [Fact]
    public void EndingAFinishedSessionStillCountsTheRound()
    {
        var s = Session(); var cycle = PomodoroCycle.Start(Task, s.Id);
        var finished = s.Stopped(Later(1500));
        Assert.Equal(1_500_000, finished.ElapsedMilliseconds);
        Assert.NotNull(PomodoroCycle.Reconcile(cycle, finished, Settings, Later(1600)).Completed);
    }

    [Fact]
    public void AnotherDeviceReplacingTheSessionEndsTheCycle()
    {
        var mine = Session(); var theirs = Session(start: Later(100));
        var cycle = PomodoroCycle.Start(Task, mine.Id);
        Assert.Null(PomodoroCycle.Reconcile(cycle, theirs, Settings, Later(200)).Cycle);
        Assert.Null(PomodoroCycle.Reconcile(cycle, null, Settings, Later(200)).Cycle);
        var inBreak = cycle with { }; inBreak.WorkEnded(Settings, Later(1500)); inBreak.StartBreak(Settings, Later(1500));
        Assert.Null(PomodoroCycle.Reconcile(inBreak, Session(start: Later(1550)), Settings, Later(1560)).Cycle);
        Assert.NotNull(PomodoroCycle.Reconcile(inBreak, mine, Settings, Later(1560)).Cycle);
    }

    [Fact]
    public void AWaitingWorkRoundKeepsTheCycleWithoutASession()
    {
        var cycle = new PomodoroCycle { TaskId = Task, Round = 2, Phase = PomodoroPhase.Work, Stage = PomodoroStage.Ready };
        Assert.Equal(cycle, PomodoroCycle.Reconcile(cycle, null, Settings, T0).Cycle);
        Assert.Null(PomodoroCycle.Reconcile(null, null, Settings, T0).Cycle);
    }

    [Fact]
    public void ABackwardsClockNeverMakesNegativeProgress()
    {
        var clock = new PomodoroClock(5, Later(1000));
        Assert.Equal(300, clock.Remaining(Later(900))); Assert.Equal(0, clock.Elapsed(Later(900)));
        clock = clock.Paused(Later(900));
        Assert.Equal(0, clock.ElapsedMilliseconds); Assert.True(clock.ChangedAt >= clock.StartedAt);
        Assert.False(clock.Finished(Later(10_000_000)) && clock.IsRunning);
    }

    [Fact]
    public void AForwardJumpFinishesTheBreakAndNeverOverruns()
    {
        var clock = new PomodoroClock(5, T0);
        Assert.True(clock.Finished(Later(1_000_000)));
        Assert.Equal(300_000, clock.Elapsed(Later(1_000_000))); Assert.Equal(0, clock.Remaining(Later(1_000_000)));
        Assert.Equal(clock, clock.Resumed(Later(10)));
    }

    [Fact]
    public void RoundsAreCountedOncePerSessionTaskAndDay()
    {
        var tally = new PomodoroTally();
        Assert.True(tally.Record("S1", Task, "2026-11-11"));
        Assert.False(tally.Record("s1", Task, "2026-11-11"));
        Assert.True(tally.Record("s2", Task, "2026-11-11"));
        Assert.True(tally.Record("s3", "other", "2026-11-11"));
        Assert.True(tally.Record("s4", Task, "2026-11-12"));
        Assert.Equal(2, tally.Rounds(Task, "2026-11-11")); Assert.Equal(2, tally.Rounds(Task.ToUpperInvariant(), "2026-11-11"));
        Assert.Equal(3, tally.RoundsOn("2026-11-11")); Assert.Equal(0, tally.Rounds(Task, "2026-11-10"));
        Assert.Equal("1 work round", PomodoroTally.Spoken(1)); Assert.Equal("3 work rounds", PomodoroTally.Spoken(3));
    }

    [Fact]
    public void TheTallyStaysBounded()
    {
        var tally = new PomodoroTally();
        for (var i = 0; i < 200; i++) tally.Record($"s{i}", Task, $"2026-{1 + i / 28 % 12:00}-{1 + i % 28:00}");
        Assert.True(tally.Counted.Count <= PomodoroTally.KeepSessions);
        tally.Prune();
        Assert.True(tally.Days.Count <= PomodoroTally.KeepDays);
    }

    [Fact]
    public void FocusDocumentStillRejectsExtraFields()
    {
        var doc = Session().Document(); doc["phase"] = "work"; doc["round"] = 2;
        Assert.Throws<FocusFailure>(() => FocusSession.FromDocument(doc));
    }
}

/// <summary>Port of ActualTimeTests.swift.</summary>
public class ActualTimeTests
{
    const string Account = "11111111-1111-4111-8111-111111111111";
    const string Task = "22222222-2222-4222-8222-222222222222";
    static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    static FocusSession Session(string id = "33333333-3333-4333-8333-333333333333", int minutes = 25, DateTimeOffset? at = null) => FocusSession.Start(Task, minutes, at ?? T0, id);
    static List<JsonObject> Apply(Mutation? change, List<JsonObject> rows)
    {
        if (change is null) return rows;
        var row = change.Fields.Clone();
        return rows.Where(r => r.Id() != row.Id()).Append(row).ToList();
    }

    [Fact]
    public void RecordsStoppedSessionSeconds()
    {
        var stopped = Session().Stopped(T0.AddSeconds(20 * 60 + 10));
        var change = ActualTime.Recording(stopped, T0.AddSeconds(21 * 60), [], Account)!;
        Assert.Equal("view_orders", change.Table); Assert.Equal("POST", change.Method); Assert.Equal("actual:" + Task, change.RecordId);
        var rows = Apply(change, []);
        Assert.Equal(1210, ActualTime.Seconds(ActualTime.Entries(rows[0], Account)));
        Assert.Equal(new Dictionary<string, int> { [Task] = 1210 }, ActualTime.Totals(rows, Account));
    }

    [Fact]
    public void RunningSessionNotRecordedUntilItsTimeRunsOut()
    {
        var running = Session();
        Assert.Null(ActualTime.Recording(running, T0.AddSeconds(600), [], Account));
        var change = ActualTime.Recording(running, T0.AddSeconds(26 * 60), [], Account)!;
        Assert.Equal(25 * 60, ActualTime.Seconds(ActualTime.Entries(change.Fields, Account)));
    }

    [Fact]
    public void PausedResumedStoppedCountsOnce()
    {
        var rows = new List<JsonObject>();
        var paused = Session().Paused(T0.AddSeconds(600));
        rows = Apply(ActualTime.Recording(paused, T0.AddSeconds(601), rows, Account), rows);
        Assert.Equal(600, ActualTime.Totals(rows, Account)[Task]);
        Assert.Null(ActualTime.Recording(paused, T0.AddSeconds(900), rows, Account));
        var stopped = paused.Resumed(T0.AddSeconds(1000)).Stopped(T0.AddSeconds(1300));
        var change = ActualTime.Recording(stopped, T0.AddSeconds(1301), rows, Account)!;
        Assert.Equal("PATCH", change.Method);
        rows = Apply(change, rows);
        Assert.Single(ActualTime.Entries(rows[0], Account)); Assert.Equal(900, ActualTime.Totals(rows, Account)[Task]);
    }

    [Fact]
    public void SecondSessionAddsAndTinySessionsAreIgnored()
    {
        var rows = new List<JsonObject>();
        rows = Apply(ActualTime.Recording(Session().Stopped(T0.AddSeconds(600)), T0, rows, Account), rows);
        var b = Session("44444444-4444-4444-8444-444444444444", at: T0.AddSeconds(3600)).Stopped(T0.AddSeconds(3900));
        rows = Apply(ActualTime.Recording(b, T0, rows, Account), rows);
        Assert.Equal(900, ActualTime.Totals(rows, Account)[Task]);
        var accidental = Session("55555555-5555-4555-8555-555555555555", at: T0.AddSeconds(9000)).Stopped(T0.AddSeconds(9010));
        Assert.Null(ActualTime.Recording(accidental, T0, rows, Account));
    }

    [Fact]
    public void OtherAccountsRowsAreNeverReadOrWritten()
    {
        var foreign = R.O(("id", "actual:" + Task), ("user_id", "someone-else"), ("ids", R.A("s|1|600")));
        Assert.Empty(ActualTime.Totals([foreign], Account));
        var stopped = Session().Stopped(T0.AddSeconds(600));
        Assert.Throws<InvalidOperationException>(() => ActualTime.Recording(stopped, T0, [foreign], Account));
        Assert.Null(ActualTime.Recording(stopped, T0, [], ""));
    }

    [Fact]
    public void MalformedEntriesAndDuplicatesAreIgnored()
    {
        var ids = R.A("a|100|60", "a|200|90", "bad", "b|x|60", "c|5|0"); ids.Add(3); ids.Add("d|7|120");
        var row = R.O(("id", "actual:" + Task), ("user_id", Account), ("ids", ids));
        Assert.Equal(["a", "d"], ActualTime.Entries(row, Account).Select(e => e.SessionId));
        Assert.Equal(180, ActualTime.Totals([row], Account)[Task]);
    }

    [Fact]
    public void OldEntriesFoldIntoOneEarlierEntry()
    {
        var list = Enumerable.Range(0, ActualTime.MaxEntries + 10).Select(i => new ActualEntry($"s{i}", i, 60)).ToList();
        var folded = ActualTime.Folded(list);
        Assert.Equal(ActualTime.MaxEntries + 1, folded.Count);
        Assert.Equal(ActualTime.RollupId, folded[0].SessionId);
        Assert.Equal(ActualTime.Seconds(list), ActualTime.Seconds(folded));
        Assert.Equal(folded.Count, ActualTime.Folded(folded).Count);
        Assert.Equal(ActualTime.Seconds(list), ActualTime.Seconds(ActualTime.Folded(folded)));
    }

    [Fact]
    public void Wording()
    {
        Assert.Equal("Spent 1h 20m", ActualTime.SpentText(4800));
        Assert.Equal("Spent 1 hour 20 minutes", ActualTime.SpentSpoken(4800));
        Assert.Equal("Spent 45m", ActualTime.SpentText(45 * 60));
        Assert.Null(ActualTime.SpentText(29));
        Assert.Equal("Spent 1 hour", ActualTime.SpentSpoken(3600));
    }

    static string TaskIdOf(int i) => $"00000000-0000-4000-8000-{i:000000000000}";
    static JsonObject Done(int id, int? estimate, double daysAgo, bool completed = true)
    {
        var row = R.O(("id", TaskIdOf(id)), ("user_id", Account), ("completed", false));
        if (estimate is { } e) row["duration_minutes"] = e;
        if (completed) { row["completed"] = true; row["completed_at"] = Wire.Instant(T0.AddSeconds(-daysAgo * 86400)); }
        return row;
    }
    static EstimateAccuracy? Reading(List<JsonObject> tasks, Dictionary<int, int> minutes)
        => EstimateAccuracy.Reading(tasks, minutes.ToDictionary(p => TaskIdOf(p.Key), p => p.Value * 60), T0);

    [Fact]
    public void NothingIsShownBelowFiveTasks()
    {
        var tasks = Enumerable.Range(1, 4).Select(i => Done(i, 30, 2)).ToList();
        var result = Reading(tasks, new() { [1] = 40, [2] = 40, [3] = 40, [4] = 40 })!;
        Assert.False(result.IsReliable); Assert.Null(result.Message); Assert.Null(result.Detail); Assert.Null(result.DayHint(420));
        Assert.Null(Reading([], []));
    }

    [Fact]
    public void SaysTheEstimatesRunShort()
    {
        var tasks = Enumerable.Range(1, 5).Select(i => Done(i, 60, i)).ToList();
        var result = Reading(tasks, new() { [1] = 78, [2] = 78, [3] = 78, [4] = 78, [5] = 78 })!;
        Assert.Equal(5, result.Samples); Assert.Equal(1.3, result.Ratio, 3);
        Assert.Equal("Your estimates run about 30% short", result.Message);
        Assert.Equal("Based on 5 tasks you finished in the last 30 days with Focus time recorded.", result.Detail);
    }

    [Fact]
    public void SaysTheEstimatesRunLongOrClose()
    {
        var tasks = Enumerable.Range(1, 5).Select(i => Done(i, 60, 1)).ToList();
        Assert.Equal("Your estimates run about 50% long", Reading(tasks, new() { [1] = 30, [2] = 30, [3] = 30, [4] = 30, [5] = 30 })?.Message);
        Assert.Equal("Your estimates are close to the time tasks take", Reading(tasks, new() { [1] = 62, [2] = 58, [3] = 60, [4] = 61, [5] = 59 })?.Message);
    }

    [Fact]
    public void MedianIgnoresOneRunawayTask()
    {
        var tasks = Enumerable.Range(1, 5).Select(i => Done(i, 30, 1)).ToList();
        Assert.Equal("Your estimates are close to the time tasks take", Reading(tasks, new() { [1] = 30, [2] = 30, [3] = 30, [4] = 30, [5] = 600 })!.Message);
    }

    [Fact]
    public void OnlyFinishedEstimatedTasksFromTheLastThirtyDaysCount()
    {
        var tasks = Enumerable.Range(1, 5).Select(i => Done(i, 60, 3)).ToList();
        tasks.AddRange([Done(6, 60, 45), Done(7, null, 2), Done(8, 60, 0, false)]);
        var result = Reading(tasks, Enumerable.Range(1, 8).ToDictionary(i => i, _ => 90))!;
        Assert.Equal(5, result.Samples);
        var totals = tasks.Take(5).ToDictionary(t => t.Id(), _ => 30);
        Assert.Null(EstimateAccuracy.Reading(tasks, totals, T0));
    }

    [Fact]
    public void DayHintIsACaptionOnlyWhenReliableAndMeaningful()
    {
        var reliable = new EstimateAccuracy(6, 1.3);
        Assert.Equal("Based on your history, today may take ~7h 10m", reliable.DayHint(330));
        Assert.Equal("Based on your history, today may take about 7 hours 10 minutes", reliable.DayHintSpoken(330));
        Assert.Null(new EstimateAccuracy(4, 1.3).DayHint(330));
        Assert.Null(new EstimateAccuracy(6, 1.05).DayHint(330));
        Assert.Null(reliable.DayHint(0));
        Assert.Equal("Based on your history, today may take ~3h", new EstimateAccuracy(9, 9).DayHint(60));
    }
}
