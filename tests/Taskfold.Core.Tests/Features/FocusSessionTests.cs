using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Port of FocusSessionTests.swift (clock, strict documents, guarded writes, conflicts, extend) and FocusFinishTests.swift (finish event and receipt).</summary>
public class FocusSessionTests
{
    const string Account = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    const string TaskId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_791_273_600);
    static FocusSession Session(int minutes = 25) => FocusSession.Start(TaskId, minutes, Start);
    static JsonObject Row(FocusSession? s, JsonObject? current = null) => FocusSessionChange.Make(s, current, Account).Fields;
    static JsonObject TaskRow() => R.O(("id", TaskId), ("user_id", Account), ("title", "A useful task"), ("completed", false));

    [Fact]
    public void ElapsedUsesDurableUtcClock()
    {
        var value = Session();
        var restored = FocusSession.FromDocument(Rec.ParseObject(Rec.Text(value.Document())));
        Assert.Equal(value, restored);
        Assert.Equal(1438.875, restored.Remaining(Start.AddSeconds(61.125)), 3);
        Assert.Equal(Start.AddSeconds(1500), restored.EndDate);
        Assert.Equal(0, restored.Elapsed(Start.AddSeconds(-3600)));
        Assert.Equal(1_500_000, restored.Elapsed(Start.AddSeconds(86400)));
    }

    [Fact]
    public void PauseResumeExcludesPausedTime()
    {
        var paused = Session().Paused(Start.AddSeconds(30.125));
        Assert.Equal(1469.875, paused.Remaining(Start.AddSeconds(3600)), 3);
        var resumed = FocusSession.FromDocument(paused.Document()).Resumed(Start.AddSeconds(3600));
        var second = resumed.Paused(Start.AddSeconds(3620.250));
        Assert.Equal(50_375, second.ElapsedMilliseconds);
        Assert.Null(second.EndDate);
        Assert.Throws<FocusFailure>(() => second.Paused(Start));
    }

    [Fact]
    public void FinishedTimerCannotResumeAndStopTwiceFails()
    {
        var value = Session(1); var finished = Start.AddSeconds(61);
        Assert.True(value.Finished(finished)); Assert.Equal(0, value.Remaining(finished));
        var paused = value.Paused(finished);
        Assert.Throws<FocusFailure>(() => paused.Resumed(finished));
        var stopped = value.Stopped(finished);
        Assert.Equal(FocusStatus.Stopped, stopped.Status); Assert.Equal(60_000, stopped.ElapsedMilliseconds);
        Assert.Throws<FocusFailure>(() => stopped.Stopped(finished));
        var change = FocusSessionChange.Make(stopped, null, Account);
        var snap = new Snapshot(); snap.Tables["tasks"] = [TaskRow()];
        FocusSessionChange.Apply(snap, change);
        Assert.True(Rec.Same(TaskRow(), snap.Rows("tasks")[0]));
    }

    [Fact]
    public void BackwardClockNeverLosesElapsedOrMovesCommandTimeBack()
    {
        var pause = Session().Paused(Start.AddSeconds(60));
        var resumed = pause.Resumed(Start.AddSeconds(10));
        Assert.Equal(pause.ChangedAt, resumed.ChangedAt);
        Assert.Equal(60_000, resumed.Elapsed(Start.AddSeconds(40)));
        Assert.Equal(70_000, resumed.Elapsed(Start.AddSeconds(70)));
        Assert.Throws<FocusFailure>(() => resumed.Paused(DateTimeOffset.FromUnixTimeSeconds(-1)));
    }

    [Fact]
    public void StrictDocumentsRejectBadShapes()
    {
        var value = Session().Document();
        (string, JsonNode?)[] cases =
        [
            ("duration_seconds", 61), ("duration_seconds", 10860), ("elapsed_ms", -1), ("elapsed_ms", 1_500_001), ("elapsed_ms", 1e200), ("status", "unknown"),
            ("running_since_ms", null), ("changed_at_ms", 0), ("task_id", "not-an-id"), ("extra", true),
        ];
        foreach (var (key, bad) in cases)
        {
            var fields = value.Clone(); fields[key] = bad;
            Assert.Throws<FocusFailure>(() => FocusSession.FromDocument(fields));
        }
        var missing = value.Clone(); missing.Remove("elapsed_ms");
        Assert.Throws<FocusFailure>(() => FocusSession.FromDocument(missing));
        var paused = Session().Paused(Start).Document(); paused["running_since_ms"] = 0;
        Assert.Throws<FocusFailure>(() => FocusSession.FromDocument(paused));
        foreach (var m in new[] { 0, 181, int.MaxValue }) Assert.Throws<FocusFailure>(() => Session(m));
        Assert.Throws<FocusFailure>(() => FocusSession.Start(TaskId, 25, DateTimeOffset.FromUnixTimeSeconds(-5)));
    }

    [Fact]
    public void DocumentHasExactlyEightKeys()
    {
        var doc = Session().Document();
        Assert.Equal(["session_id", "task_id", "duration_seconds", "elapsed_ms", "started_at_ms", "changed_at_ms", "running_since_ms", "status"], doc.Select(p => p.Key).ToArray());
        Assert.Equal(1_791_273_600_000, doc.Long("started_at_ms"));
    }

    [Fact]
    public void CommandsRetainRevisionAcrossPauseStopClearAndNewStart()
    {
        var a = Row(Session());
        var b = Row(Session().Paused(Start), a);
        var c = Row(null, b);
        var restart = FocusSessionChange.Make(Session(), c, Account);
        Assert.Equal(4, restart.Fields.Long("revision"));
        Assert.Equal(3, restart.Baseline!.Long("revision"));
        Assert.True(Rec.Same(c["action_id"], restart.Baseline!["action_id"]));
        Assert.True(FocusSessionChange.Valid(restart, Account));
        Assert.False(FocusSessionChange.Valid(restart, "other"));
        Assert.Throws<FocusFailure>(() => FocusSessionChange.Make(Session(), c, "other"));
        var bad = Mutation.FromJson(restart.ToJson()); bad.Baseline = null; Assert.False(FocusSessionChange.Valid(bad, Account));
        bad = Mutation.FromJson(restart.ToJson()); bad.Method = "PATCH"; Assert.False(FocusSessionChange.Valid(bad, Account));
        bad = Mutation.FromJson(restart.ToJson()); bad.Fields["revision"] = 1; Assert.False(FocusSessionChange.Valid(bad, Account));
        bad = Mutation.FromJson(restart.ToJson()); bad.Fields["action_id"] = c["action_id"]!.DeepClone(); Assert.False(FocusSessionChange.Valid(bad, Account));
    }

    [Fact]
    public void ConflictUseSyncedDropsDependentTimerCommandsAndKeepsOtherWork()
    {
        var first = FocusSessionChange.Make(Session(), null, Account);
        var second = FocusSessionChange.Make(Session().Paused(Start.AddSeconds(60)), first.Fields, Account);
        var edit = new Mutation { Table = "tasks", RecordId = TaskId, Method = "PATCH", Fields = R.O(("description", "Later work")) };
        var remote = Row(Session(45));
        var conflict = new FocusSyncConflict(first, remote);
        var original = new Snapshot { Pending = [first, edit, second] };
        original.Tables[FocusSessionChange.Table] = [second.Fields.Clone()];
        var synced = conflict.Resolving(original, Account, false)!;
        Assert.Equal([edit.Id], synced.Pending.Select(m => m.Id));
        Assert.True(Rec.Same(remote, synced.Tables[FocusSessionChange.Table][0]));
        Assert.Null(conflict.Resolving(original, "other", false));
        Assert.Null(conflict.Resolving(new Snapshot(), Account, false));
    }

    [Fact]
    public void ConflictKeepThisDeviceRebasesOneGuardedCommand()
    {
        var first = FocusSessionChange.Make(Session(), null, Account);
        var last = FocusSessionChange.Make(Session().Paused(Start.AddSeconds(12.125)), first.Fields, Account);
        var remote = Row(Session(45));
        var original = new Snapshot { Pending = [first, last] };
        original.Tables[FocusSessionChange.Table] = [last.Fields.Clone()];
        var next = new FocusSyncConflict(first, remote).Resolving(original, Account, true)!;
        Assert.Single(next.Pending);
        Assert.True(Rec.Same(FocusSessionChange.Baseline(remote), next.Pending[0].Baseline));
        Assert.True(Rec.Same(last.Fields["state"], next.Pending[0].Fields["state"]));
        Assert.NotEqual(first.Fields.Str("action_id"), next.Pending[0].Fields.Str("action_id"));
        Assert.NotEqual(last.Fields.Str("action_id"), next.Pending[0].Fields.Str("action_id"));
        Assert.True(FocusSessionChange.Valid(next.Pending[0], Account));
        var broken = original.Clone(); broken.Pending[1].Baseline = FocusSessionChange.Baseline(null);
        Assert.Null(new FocusSyncConflict(first, remote).Resolving(broken, Account, true));
    }

    [Fact]
    public void EmptySyncedSlotIsValidAndResolvesFirstStart()
    {
        var change = FocusSessionChange.Make(Session(), null, Account);
        var remote = FocusSessionChange.EmptyRow(Account);
        Assert.True(FocusSessionChange.ValidRow(remote, Account));
        var snap = new Snapshot { Pending = [change] }; snap.Tables["tasks"] = [TaskRow()];
        var next = new FocusSyncConflict(change, remote).Resolving(snap, Account, false)!;
        Assert.Empty(next.Pending); Assert.True(Rec.Same(TaskRow(), next.Tables["tasks"][0]));
        Assert.Null(FocusSessionChange.Session(next.Tables[FocusSessionChange.Table][0], Account));
    }

    [Fact]
    public void RowValidationRejectsMalformedRevisions()
    {
        foreach (var v in new double[] { -1, 1.5, 1e200 })
        {
            var row = Row(Session(45)); row["revision"] = v;
            Assert.False(FocusSessionChange.ValidRow(row, Account));
        }
    }

    [Fact]
    public void ExtendingARunningSessionAddsMinutesAndKeepsProgress()
    {
        var later = Start.AddSeconds(600);
        var more = Session().Extended(5, later);
        Assert.Equal(1800, more.DurationSeconds);
        Assert.Equal(1200, more.Remaining(later), 3);
        Assert.Equal(Start.AddSeconds(1800), more.EndDate);
        Assert.Equal(more, FocusSession.FromDocument(more.Document()));
    }

    [Fact]
    public void ExtendingAPausedSessionKeepsItPaused()
    {
        var paused = Session().Paused(Start.AddSeconds(300)); var later = Start.AddSeconds(900);
        var more = paused.Extended(5, later);
        Assert.Equal(FocusStatus.Paused, more.Status); Assert.Null(more.RunningSince);
        Assert.Equal(1500, more.Remaining(later), 3);
        Assert.Equal(more, FocusSession.FromDocument(more.Document()));
    }

    [Fact]
    public void ExtendingRefusesEndedFinishedAndOversizedSessions()
    {
        var value = Session(175);
        Assert.Throws<FocusFailure>(() => value.Extended(6, Start));
        Assert.Equal(10_800, value.Extended(5, Start).DurationSeconds);
        Assert.Throws<FocusFailure>(() => value.Extended(0, Start));
        Assert.Throws<FocusFailure>(() => value.Stopped(Start.AddSeconds(5)).Extended(5, Start.AddSeconds(6)));
        Assert.Throws<FocusFailure>(() => Session(1).Extended(5, Start.AddSeconds(61)));
    }

    [Fact]
    public void CheckpointFreezesARunningSession()
    {
        var cp = Session().Checkpoint(Start.AddSeconds(30.125));
        Assert.Equal(FocusStatus.Paused, cp.Status); Assert.Equal(30_125, cp.ElapsedMilliseconds);
    }

    // FocusFinishTests.swift (pure parts; the notification-center and scheduler tests belong to the Reminders port).
    static readonly DateTimeOffset FinishNow = DateTimeOffset.FromUnixTimeMilliseconds(1_791_281_600_125);
    static JsonObject FinishTask() => R.O(("id", TaskId), ("title", "A useful step"), ("completed", false), ("completion_version", 0), ("description", "Private notes"));
    static FocusFinishEvent Event(JsonObject row, List<JsonObject>? tasks = null) => FocusFinish.Event(row, tasks ?? [FinishTask()], Account)!;

    [Fact]
    public void TimestampFinishRoundsUpToSecond()
    {
        var start = FocusSession.Start(TaskId, 25, FinishNow); var state = Row(start); var first = Event(state);
        Assert.Equal(Math.Ceiling(start.EndDate!.Value.ToUnixTimeMilliseconds() / 1000.0), first.Date.ToUnixTimeSeconds());
        Assert.True(first.Date >= start.EndDate && first.Date - start.EndDate < TimeSpan.FromSeconds(1));
        Assert.Equal(first, Event(Rec.ParseObject(Rec.Text(state))));
        var paused = start.Paused(FinishNow.AddSeconds(10.625)); var pauseRow = Row(paused, state);
        Assert.Null(FocusFinish.Event(pauseRow, [FinishTask()], Account));
        var resumed = paused.Resumed(FinishNow.AddSeconds(70)); var next = Event(Row(resumed, pauseRow));
        Assert.Equal(Math.Ceiling(resumed.EndDate!.Value.ToUnixTimeMilliseconds() / 1000.0), next.Date.ToUnixTimeSeconds());
        Assert.NotEqual(first.Signature, next.Signature);
    }

    [Fact]
    public void PauseStopClearMissingCompletedOrForeignStateCannotAlert()
    {
        var start = FocusSession.Start(TaskId, 1, FinishNow); var state = Row(start);
        foreach (var s in new[] { start.Paused(FinishNow), start.Stopped(FinishNow) }) Assert.Null(FocusFinish.Event(Row(s, state), [FinishTask()], Account));
        Assert.Null(FocusFinish.Event(null, [FinishTask()], Account));
        Assert.Null(FocusFinish.Event(state, [], Account));
        var done = FinishTask(); done["completed"] = true;
        Assert.Null(FocusFinish.Event(state, [done], Account));
        Assert.Null(FocusFinish.Event(state, [FinishTask()], Account, conflict: true));
        Assert.Null(FocusFinish.Event(state, [FinishTask()], Account, available: false));
        Assert.Null(FocusFinish.Event(state, [FinishTask()], "other"));
        var bad = state.Clone(); bad["revision"] = 1.5; Assert.Null(FocusFinish.Event(bad, [FinishTask()], Account));
    }

    [Fact]
    public void ReceiptIsInvalidatedByCompletionAndRevisionButNotTitle()
    {
        var start = FocusSession.Start(TaskId, 1, FinishNow); var state = Row(start); var first = Event(state);
        var old = FocusFinishReceipt.From(Account, first.TaskId, first.SessionId, first.Signature)!;
        Assert.False(old.Valid(Account, first, first.Date.AddMilliseconds(-1)));
        Assert.True(old.Valid(Account, first, first.Date));
        Assert.False(old.Valid("other", first, first.Date));
        var renamed = FinishTask(); renamed["title"] = "Renamed";
        Assert.True(old.Valid(Account, Event(state, [renamed]), first.Date));
        renamed["completion_version"] = 2;
        Assert.False(old.Valid(Account, Event(state, [renamed]), first.Date));
        Assert.False(old.Valid(Account, Event(Row(start, state)), first.Date));
        var replacement = FocusSession.Start(TaskId, 1, FinishNow);
        Assert.False(old.Valid(Account, Event(Row(replacement, state)), first.Date));
    }

    [Fact]
    public void ReceiptAndBodyAreBounded()
    {
        var state = Row(FocusSession.Start(TaskId, 1, FinishNow));
        var huge = FinishTask(); huge["title"] = string.Concat(Enumerable.Repeat("café", 1000));
        var finish = Event(state, [huge]);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(finish.Body) < 1100); Assert.DoesNotContain("Private notes", finish.Body);
        Assert.Null(FocusFinishReceipt.From(new string('x', 257), TaskId, finish.SessionId, finish.Signature));
        Assert.Null(FocusFinishReceipt.From(Account, TaskId, finish.SessionId, "invalid"));
        Assert.Equal(64, finish.Signature.Length);
    }
}
