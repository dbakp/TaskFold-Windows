using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Daily;

/// <summary>Ported from the Mac TaskActivityTests (root ledger): local recording, the strict decoder, paging and the Insights/Pulse folds.</summary>
public class TaskActivityTests
{
    const string Account = "owner";
    const string Project = "11111111-1111-4111-8111-111111111111";
    const string TaskId = "22222222-2222-4222-8222-222222222222";
    const string Generation = "33333333-3333-4333-8333-333333333333";
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-06T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    static readonly TimeZoneInfo Zone = Civil.Zone("Europe/Copenhagen")!;

    static JsonObject Task(string id = TaskId, string project = Project) => new()
    {
        ["id"] = id, ["user_id"] = Account, ["project_id"] = project, ["title"] = "Useful work", ["description"] = "Private full notes",
        ["completed"] = false, ["completed_at"] = null, ["due_date"] = null, ["task_generation"] = Generation, ["completion_version"] = 0,
    };

    static Mutation Post(JsonObject row) => new() { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row.Clone() };
    static Mutation Patch(string id, JsonObject fields) => new() { Table = "tasks", RecordId = id, Method = Mutation.Patch, Fields = fields };
    static Mutation Delete(string id) => new() { Table = "tasks", RecordId = id, Method = Mutation.Delete };
    static string Stamp(DateTimeOffset t) => TaskActivity.Stamp(t);

    static void Record(Snapshot s, Mutation change, DateTimeOffset? at = null)
    {
        var before = s.Find("tasks", change.RecordId)?.Clone();
        s.Apply(change);
        TaskActivityRecorder.Record(s, change, before, s.Find("tasks", change.RecordId), Account, at ?? Now);
    }

    static Snapshot With(params JsonObject[] tasks) { var s = new Snapshot(); s.Tables["tasks"] = tasks.Select(t => t.Clone()).ToList(); return s; }

    static JsonObject Complete(Snapshot s, string id, DateTimeOffset at)
    {
        var change = Patch(id, new JsonObject { ["completed"] = true, ["completed_at"] = Stamp(at) });
        Record(s, change, at);
        return s.Rows(TaskActivity.Table).Last();
    }

    static void Reopen(Snapshot s, string id) => Record(s, Patch(id, new JsonObject { ["completed"] = false, ["completed_at"] = null }));

    static MomentumGoals Goals(string zone = "Europe/Copenhagen") => new MomentumGoals(zone) { DailyTarget = 5, WeeklyTarget = 20 }.Validated();

    static ActivityInsights Credit(Snapshot s, DateTimeOffset? at = null, MomentumGoals? goals = null, InsightsScope scope = InsightsScope.Mine, string? project = null, params string[] accessible)
        => ActivityInsights.Read(Account, s.RowsOf(TaskActivity.Table), s.RowsOf(TaskActivity.EpochTable), goals ?? Goals(), scope, project, accessible, 7, at ?? Now);

    static ProjectActivity Pulse(Snapshot s, string project = Project, DateTimeOffset? at = null, TimeZoneInfo? zone = null)
        => ProjectActivity.Read(project, s.RowsOf(TaskActivity.Table), s.RowsOf(TaskActivity.EpochTable), at ?? Now, zone ?? Zone);

    // ---------------------------------------------------------------- local recording and the decoder

    [Fact]
    public void LocalCompletionReopenAndRepeatedWritesHaveDistinctHistory()
    {
        var s = With(Task());
        Record(s, Patch(TaskId, new JsonObject { ["completed"] = true, ["completed_at"] = Stamp(Now) }));
        // A recurring task's next occurrence is a second row with a parent.
        var next = Task("44444444-4444-4444-8444-444444444444"); next["recurrence_parent_id"] = TaskId; next["due_date"] = "2026-10-07";
        Record(s, Post(next));
        var pulse = Pulse(s);
        Assert.Equal(1, pulse.Completions); Assert.Equal(1, pulse.Additions);
        var reopen = Patch(TaskId, new JsonObject { ["completed"] = false, ["completed_at"] = null });
        Record(s, reopen); Record(s, reopen); // Equivalent state replayed is not another transition.
        var restored = Snapshot.FromJson(s.ToJson());
        pulse = Pulse(restored);
        Assert.Equal(1, pulse.Reopens); Assert.Equal(1, pulse.Completions); Assert.Equal(3, pulse.Events.Count);
        Assert.Equal(3, pulse.Events.Select(e => e.Id).Distinct().Count());
        Assert.Equal(2, pulse.Events[0].CompletionVersion);
        Assert.DoesNotContain("Private full notes", restored.ToJson()["tables"]![TaskActivity.Table]!.ToJsonString());
    }

    [Fact]
    public void CompletionInstantAndRecordedInstantStaySeparateAndNotesProduceNoEvent()
    {
        var s = With(Task()); s.Tables[TaskActivity.EpochTable] = [];
        Record(s, Patch(TaskId, new JsonObject { ["description"] = "Changed notes" }));
        Assert.Empty(s.RowsOf(TaskActivity.Table)); Assert.Empty(s.RowsOf(TaskActivity.EpochTable));
        var earlier = Now.AddDays(-10);
        Record(s, Patch(TaskId, new JsonObject { ["completed"] = true, ["completed_at"] = Stamp(earlier) }));
        var e = TaskActivity.Parse(s.RowsOf(TaskActivity.Table)[0])!;
        Assert.Equal(Now, e.RecordedAt); Assert.Equal(earlier, e.EffectiveAt);
        Assert.Single(s.RowsOf(TaskActivity.EpochTable));
        Assert.Equal(Stamp(Now), s.RowsOf(TaskActivity.EpochTable)[0].Str("recorded_from"));
        Assert.Equal(1, Pulse(s).Completions);
    }

    [Fact]
    public void MovedAndRescheduledInOneWriteExplainChangingScopeWithoutChangingCompletedWork()
    {
        var done = Task(); done["completed"] = true; done["completed_at"] = Stamp(Now);
        var s = With(done);
        var added = Task(Guid.NewGuid().ToString()); Record(s, Post(added));
        var r = Pulse(s);
        Assert.Equal(1, r.Additions); Assert.Equal(0, r.Completions);
        Record(s, Patch(added.Id(), new JsonObject { ["project_id"] = "another", ["due_date"] = "2026-10-08" }));
        r = Pulse(s);
        Assert.Equal(1, r.MovedOut);
        Assert.Equal([ActivityKind.Moved, ActivityKind.Rescheduled], r.Events[0].Kinds);
        Assert.Equal(1, Pulse(s, "another").MovedIn);
    }

    [Fact]
    public void CompletedCreationNeverBackfillsCompletionAndDeletionRetainsMetadata()
    {
        var t = Task(); t["completed"] = true; t["completed_at"] = "2020-01-01T10:00:00Z";
        var s = new Snapshot();
        Record(s, Post(t));
        Assert.Equal([ActivityKind.Created], TaskActivity.Parse(s.RowsOf(TaskActivity.Table)[0])!.Kinds);
        Assert.Equal(0, Pulse(s).Completions);
        Record(s, Delete(TaskId));
        Assert.Equal(2, s.RowsOf(TaskActivity.Table).Count);
        Assert.Equal([ActivityKind.Deleted], TaskActivity.Parse(s.RowsOf(TaskActivity.Table)[1])!.Kinds);
    }

    [Theory]
    [InlineData("sequence")] [InlineData("version")] [InlineData("kind")] [InlineData("private")] [InlineData("missing")]
    [InlineData("date")] [InlineData("contradiction")] [InlineData("duplicate")]
    public void StrictDecoderRejectsMalformedHistoryAndReportsIncompleteCounts(string mode)
    {
        var s = new Snapshot(); Record(s, Post(Task()));
        var good = s.RowsOf(TaskActivity.Table)[0];
        Assert.NotNull(TaskActivity.Parse(good));
        var bad = good.Clone();
        switch (mode)
        {
            case "sequence": bad["sequence"] = 1.5; break;
            case "version": bad["completion_version"] = -1; break;
            case "kind": bad["kinds"] = new JsonArray("future"); break;
            case "private": bad["after_state"]!["description"] = "Private"; break;
            case "missing": bad["after_state"] = new JsonObject(); break;
            case "date": bad["recorded_at"] = "not a date"; break;
            case "contradiction": bad["kinds"] = new JsonArray("completed"); break;
            default: bad["kinds"] = new JsonArray("created", "created"); break;
        }
        Assert.Null(TaskActivity.Parse(bad));
        Assert.Equal(1, ProjectActivity.Read(Project, [good, bad], [], Now, Zone).Malformed);
    }

    [Fact]
    public void CalendarWindowCrossesDstAndCountsEventsOnceWithFutureClockExcluded()
    {
        var at = DateTimeOffset.Parse("2026-03-30T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var s = new Snapshot(); Record(s, Post(Task()), at);
        var row = s.RowsOf(TaskActivity.Table)[0];
        var future = row.Clone(); future["id"] = Guid.NewGuid().ToString(); future["sequence"] = 2; future["recorded_at"] = Stamp(at.AddSeconds(1));
        var r = ProjectActivity.Read(Project, [row, row.Clone(), future], s.RowsOf(TaskActivity.EpochTable), at, Zone);
        Assert.Equal(1, r.Additions); Assert.Equal(2, r.Events.Count);
        Assert.Equal(TimeSpan.FromDays(7) - TimeSpan.FromHours(1), r.End - r.Start);
        Assert.Equal("2026-03-24", Civil.Key(Civil.Today(r.Start, Zone)));
    }

    [Fact]
    public void SemanticTimeSpellingsDoNotCreateFalseReschedules()
    {
        var t = Task(); t["due_time"] = "10:00"; t["scheduled_at"] = "2026-10-06T10:00:00Z";
        var next = t.Clone(); next["due_time"] = "10:00:00"; next["scheduled_at"] = "2026-10-06T12:00:00+02:00";
        Assert.Empty(TaskActivity.Changes(TaskActivity.State(t), TaskActivity.State(next)));
    }

    [Fact]
    public void SequencePaginationRejectsNonAdvancingOrFractionalCursors()
    {
        var page = Enumerable.Range(1, 500).Select(i => new JsonObject { ["sequence"] = i }).ToList();
        Assert.Equal(500, TaskActivityPage.Cursor(page, 0));
        Assert.Contains("sequence=gt.500", TaskActivityPage.Query(500)); Assert.DoesNotContain("offset", TaskActivityPage.Query(500));
        Assert.Equal(900, TaskActivityPage.Cursor([new JsonObject { ["sequence"] = 900 }], 500));
        Assert.Throws<BackendException>(() => TaskActivityPage.Cursor([new JsonObject { ["sequence"] = 500 }], 500));
        Assert.Throws<BackendException>(() => TaskActivityPage.Cursor([new JsonObject { ["sequence"] = 501.5 }], 500));
        Assert.Throws<BackendException>(() => TaskActivityPage.Cursor([new JsonObject { ["sequence"] = -3 }], 0));
    }

    [Fact]
    public void ALocalWriteIsRecordedOncePerMutationId()
    {
        var s = With(Task());
        var change = Patch(TaskId, new JsonObject { ["completed"] = true, ["completed_at"] = Stamp(Now) });
        var before = s.Find("tasks", TaskId)!.Clone(); s.Apply(change);
        Assert.True(TaskActivityRecorder.Record(s, change, before, s.Find("tasks", TaskId), Account, Now));
        Assert.False(TaskActivityRecorder.Record(s, change, before, s.Find("tasks", TaskId), Account, Now));
        Assert.Single(s.RowsOf(TaskActivity.Table));
        Assert.Equal("local_commit", ActivityOperation.Parse(s.RowsOf(TaskActivity.Table)[0]["operation_context"])!.Origin);
        // Only task writes are recorded.
        Assert.False(TaskActivityRecorder.Record(s, new Mutation { Table = "projects", RecordId = "p" }, null, new JsonObject { ["id"] = "p" }, Account, Now));
    }

    // ---------------------------------------------------------------- Insights fold

    [Fact]
    public void DuplicateEventsAndLaterVersionReplayNeverDoubleCredit()
    {
        var s = With(Task());
        Complete(s, TaskId, Now.AddSeconds(-120));
        s.Rows(TaskActivity.Table).Add(s.Rows(TaskActivity.Table)[0].Clone());
        var reading = Credit(s);
        Assert.Equal(1, reading.Today); Assert.Single(reading.Credits); Assert.Equal(0, reading.Malformed);
        var replay = s.Rows(TaskActivity.Table)[0].Clone(); replay["id"] = Guid.NewGuid().ToString(); replay["sequence"] = 2;
        s.Rows(TaskActivity.Table).Add(replay);
        reading = Credit(s);
        Assert.Equal(1, reading.Today); Assert.Equal(0, reading.Malformed);
        Reopen(s, TaskId);
        var late = replay.Clone(); late["id"] = Guid.NewGuid().ToString(); late["sequence"] = 4; s.Rows(TaskActivity.Table).Add(late);
        Assert.Equal(0, Credit(s).Today);
    }

    [Fact]
    public void ReopenCorrectsTheOriginalDayAndRecompletionMovesCredit()
    {
        var s = With(Task());
        Complete(s, TaskId, Now.AddDays(-1));
        Assert.Equal(1, Credit(s).Week); Assert.Equal(0, Credit(s).Today);
        Reopen(s, TaskId);
        Assert.Equal(0, Credit(s).Week); Assert.Empty(Credit(s).Credits);
        Complete(s, TaskId, Now);
        var reading = Credit(s);
        Assert.Equal(1, reading.Today); Assert.Equal(1, reading.Week);
        Assert.Equal(0, reading.Days.First(d => d.Id == "2026-10-05").Count);
    }

    [Fact]
    public void CompletionTimeCorrectionRetainsCompletingActorAndProject()
    {
        var s = With(Task());
        Complete(s, TaskId, Now.AddDays(-1));
        Record(s, Patch(TaskId, new JsonObject { ["completed_at"] = Stamp(Now) }));
        s.Rows(TaskActivity.Table)[1]["actor_id"] = "collaborator";
        var reading = Credit(s);
        Assert.Equal(1, reading.Today); Assert.Equal(Account, reading.Credits[0].Actor);
        Record(s, Patch(TaskId, new JsonObject { ["project_id"] = "another-project" }));
        Assert.Equal(1, Credit(s, project: Project).Today);
        Assert.Equal(0, Credit(s, project: "another-project").Today);
    }

    [Fact]
    public void CompletedImportsAndTimeEditsDoNotInventHistoryAndDeletionKeepsRecordedCredit()
    {
        var imported = Task(); imported["completed"] = true; imported["completed_at"] = Stamp(Now.AddDays(-1));
        var s = new Snapshot();
        Record(s, Post(imported));
        Record(s, Patch(TaskId, new JsonObject { ["completed_at"] = Stamp(Now) }));
        Assert.Equal(0, Credit(s).Today);
        s = With(Task()); Complete(s, TaskId, Now);
        Record(s, Delete(TaskId));
        Assert.Equal(1, Credit(s).Today); Assert.Empty(s.Rows("tasks"));
    }

    [Fact]
    public void RecurringOccurrencesKeepDistinctCreditsAndUndoCorrectsOne()
    {
        var s = With(Task());
        Complete(s, TaskId, Now);
        var next = Task("55555555-5555-4555-8555-555555555555"); next["recurrence_parent_id"] = TaskId; next["task_generation"] = "66666666-6666-4666-8666-666666666666";
        Record(s, Post(next));
        Complete(s, next.Id(), Now);
        Assert.Equal(2, Credit(s).Today);
        Reopen(s, next.Id());
        var reading = Credit(s);
        Assert.Equal(1, reading.Today); Assert.Equal(TaskId, reading.Credits[0].TaskId);
        Assert.Equal(reading.Credits, Credit(Snapshot.FromJson(s.ToJson())).Credits);
    }

    [Fact]
    public void ScopeExcludesForeignWorkAndCountsAccessibleCollaboratorsExplicitly()
    {
        var s = With(Task());
        Complete(s, TaskId, Now);
        s.Rows(TaskActivity.Table)[0]["actor_id"] = "collaborator";
        Assert.Equal(0, Credit(s).Today); Assert.Equal(1, Credit(s, scope: InsightsScope.Workspace).Today);
        s.Rows(TaskActivity.Table)[0]["user_id"] = "another-owner";
        Assert.Equal(0, Credit(s, scope: InsightsScope.Workspace).Today);
        Assert.Equal(1, Credit(s, scope: InsightsScope.Workspace, accessible: [Project]).Today);
        s.Rows(TaskActivity.Table)[0]["actor_id"] = Account;
        Assert.Equal(1, Credit(s, accessible: [Project]).Today);
        s.Rows(TaskActivity.Table)[0]["actor_id"] = null;
        Assert.Equal(0, Credit(s, accessible: [Project]).Today);
    }

    [Fact]
    public void UnknownAndPartialHistoryNeverBecomesACompleteTrackingWindow()
    {
        var s = With(Task());
        Complete(s, TaskId, Now);
        var reading = Credit(s);
        Assert.True(reading.HasHistory); Assert.Equal(MomentumCoverage.Partial, reading.Days[^1].Coverage);
        Assert.Equal(MomentumCoverage.Untracked, reading.Days[^2].Coverage);
        s.Tables[TaskActivity.EpochTable] = [];
        var unknown = Credit(s);
        Assert.False(unknown.HasHistory); Assert.False(unknown.Reliable); Assert.Equal(0, unknown.Today);
        s.Tables[TaskActivity.EpochTable] = [new JsonObject { ["id"] = "current", ["recorded_from"] = Stamp(Now.AddSeconds(1)) }];
        Assert.False(Credit(s).Reliable); Assert.Equal(1, Credit(s).Malformed);
    }

    [Fact]
    public void LateBackdatedCompletionIsObservedWithPartialCoverageAndFutureEventsAreIgnored()
    {
        var s = With(Task());
        Record(s, Patch(TaskId, new JsonObject { ["completed"] = true, ["completed_at"] = Stamp(Now.AddDays(-1)) }));
        var r = Credit(s);
        Assert.Equal(1, r.Week); Assert.Equal(MomentumCoverage.Partial, r.Days.First(d => d.Id == "2026-10-05").Coverage);
        s.Rows(TaskActivity.Table)[0]["recorded_at"] = Stamp(Now.AddSeconds(1));
        Assert.Equal(0, Credit(s).Week);
    }

    [Fact]
    public void ConflictInRepeatedHistoryIdentityMarksCountsUnreliable()
    {
        var s = With(Task());
        Complete(s, TaskId, Now);
        var conflicting = s.Rows(TaskActivity.Table)[0].Clone(); conflicting["actor_id"] = "collaborator"; s.Rows(TaskActivity.Table).Add(conflicting);
        var reading = Credit(s);
        Assert.False(reading.Reliable); Assert.Equal(1, reading.Malformed); Assert.Equal(0, reading.Today);
    }

    [Fact]
    public void UsesTheSavedCivilZoneAndCalendarDaysAcrossDst()
    {
        var s = With(Task());
        var instant = DateTimeOffset.Parse("2026-10-25T23:30:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Complete(s, TaskId, instant.AddHours(-1));
        var cph = Credit(s, instant);
        Assert.Equal("2026-10-26", cph.Days[^1].Id); Assert.Equal(0, cph.Today); Assert.Equal(0, cph.Week);
        var utc = Credit(s, instant, Goals("UTC"));
        Assert.Equal("2026-10-25", utc.Days[^1].Id); Assert.Equal(1, utc.Today);
        // The autumn change makes 25 October 25 hours long in Copenhagen.
        var starts = Enumerable.Range(0, 3).Select(i => ActivityInsights.DayStart(new DateOnly(2026, 10, 24 + i), Zone)).ToList();
        Assert.Equal(TimeSpan.FromHours(24), starts[1] - starts[0]); Assert.Equal(TimeSpan.FromHours(25), starts[2] - starts[1]);
        var spring = DateTimeOffset.Parse("2026-03-30T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var empty = ActivityInsights.Read(Account, [], [], Goals(), at: spring);
        Assert.Equal(TimeSpan.FromHours(23), ActivityInsights.DayStart(new DateOnly(2026, 3, 30), Zone) - ActivityInsights.DayStart(new DateOnly(2026, 3, 29), Zone));
        Assert.Equal(7, empty.Days.Count);
    }

    [Fact]
    public void WeekStartAndRestDaysDoNotDiscardRecordedWork()
    {
        // 2026-10-04 is a Sunday: a rest day under the default weekdays, but its completion still counts.
        var s = With(Task());
        var sunday = DateTimeOffset.Parse("2026-10-04T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        Complete(s, TaskId, sunday);
        var r = Credit(s, Now.AddDays(-1));
        Assert.True(r.Days.First(d => d.Id == "2026-10-04").RestDay);
        Assert.Equal(1, r.Days.First(d => d.Id == "2026-10-04").Count);
        Assert.Equal(1, Credit(s, DateTimeOffset.Parse("2026-10-04T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture)).Week);
    }

    [Fact]
    public void InsightsReadingFromActivityFeedsMomentumWithCoverage()
    {
        var s = With(Task());
        Complete(s, TaskId, Now);
        var reading = InsightsReading.FromActivity(Account, s.RowsOf(TaskActivity.Table), s.RowsOf(TaskActivity.EpochTable), Goals(), [Project], Now);
        Assert.True(reading.HasHistory); Assert.True(reading.Reliable);
        Assert.Equal(1, reading.Today); Assert.Equal(1, reading.Total);
        Assert.Equal(Momentum.WindowDays, reading.Days.Count);
        Assert.Equal(MomentumCoverage.Partial, reading.Momentum.Days[^1].Coverage);
        Assert.NotNull(reading.Workspace); Assert.Equal(1, reading.Workspace!.Today);
        var none = InsightsReading.FromActivity(Account, [], [], Goals(), [], Now);
        Assert.False(none.HasHistory); Assert.False(none.Reliable); Assert.Equal(0, none.Total);
    }

    // ---------------------------------------------------------------- project pulse and timeline

    [Fact]
    public void TimelineGroupsEventsRecordedTogetherAndNamesTheActor()
    {
        var s = With(Task(), Task("77777777-7777-4777-8777-777777777777"));
        var op = Guid.NewGuid().ToString();
        foreach (var id in new[] { TaskId, "77777777-7777-4777-8777-777777777777" })
        {
            var change = Patch(id, new JsonObject { ["completed"] = true, ["completed_at"] = Stamp(Now) }); change.Id = Guid.NewGuid().ToString();
            Record(s, change);
        }
        foreach (var row in s.Rows(TaskActivity.Table)) row["operation_context"] = new ActivityOperation(op, ActivityOperation.ServerTransaction).Document();
        var pulse = Pulse(s);
        var groups = ActivityGroup.Reading(pulse.Timeline);
        Assert.Single(groups); Assert.Equal("Completed together", groups[0].Title); Assert.Equal(2, groups[0].Events.Count);
        var projects = new[] { new JsonObject { ["id"] = Project, ["name"] = "Studio" } };
        var tasks = s.Rows("tasks");
        Assert.Equal("You", ProjectActivity.Context(pulse.Timeline[0], Project, tasks, projects, [], Account).Actor);
        var other = pulse.Timeline[0]; s.Rows(TaskActivity.Table)[0]["actor_id"] = "collab";
        var named = ProjectActivity.Context(TaskActivity.Parse(s.Rows(TaskActivity.Table)[0])!, Project, tasks, projects, [new JsonObject { ["user_id"] = "collab", ["display_name"] = "Mira Holt" }], Account);
        Assert.Equal("Mira Holt", named.Actor); Assert.NotNull(named.Task);
        Assert.Equal("Name unavailable", ProjectActivity.Context(other, "elsewhere", tasks, projects, [], Account).Actor);
        Assert.Equal("Studio", ProjectActivity.Place(new JsonObject { ["project_id"] = Project }, projects));
        Assert.Equal("Inbox", ProjectActivity.Place(new JsonObject { ["project_id"] = null }, projects));
    }

    [Fact]
    public void AnEventForADeletedOrReincarnatedTaskLinksNoTask()
    {
        var s = With(Task());
        Complete(s, TaskId, Now);
        var projects = new[] { new JsonObject { ["id"] = Project, ["name"] = "Studio" } };
        var e = TaskActivity.Parse(s.Rows(TaskActivity.Table)[0])!;
        Assert.NotNull(ProjectActivity.Context(e, Project, s.Rows("tasks"), projects, [], Account).Task);
        var recreated = Task(); recreated["task_generation"] = "99999999-9999-4999-8999-999999999999";
        Assert.Null(ProjectActivity.Context(e, Project, [recreated], projects, [], Account).Task);
        Assert.Null(ProjectActivity.Context(e, Project, [], projects, [], Account).Task);
    }

    [Fact]
    public void ProjectPulseUsesTheLedgerForTheWeekAndKeepsCurrentCounts()
    {
        var s = With(Task());
        Complete(s, TaskId, Now);
        var project = new JsonObject { ["id"] = Project, ["name"] = "Studio" };
        var pulse = ProjectPulse.Read(project, s.Rows("tasks"), Now, Zone, s.RowsOf(TaskActivity.Table), s.RowsOf(TaskActivity.EpochTable));
        Assert.Equal(1, pulse.Total); Assert.Equal(1, pulse.Completed); Assert.Equal(1, pulse.Completed7); Assert.Equal(0, pulse.Added7);
        Assert.NotNull(pulse.Activity); Assert.True(pulse.Activity!.HasHistory); Assert.Equal(1, pulse.Last7[^1].Count);
        var bare = ProjectPulse.Read(project, s.Rows("tasks"), Now, Zone, [], []);
        Assert.False(bare.Activity!.HasHistory); Assert.Equal(0, bare.Completed7);
    }
}
