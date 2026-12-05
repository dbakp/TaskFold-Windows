using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class MutationCaptureTests
{
    static readonly TimeProvider Clock = new ManualTimeProvider();
    const string RootId = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    const string Generation = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";

    /// <summary>The recurring root task of the Swift CompletionRevisionTests.</summary>
    static JsonObject Root(int version = 0)
    {
        var task = Fx.TaskRow(RootId, "Recurring review", generation: Generation);
        task["due_date"] = "2026-10-06";
        task["completion_version"] = version;
        task["is_recurring"] = true;
        task["recurrence_pattern"] = Rec.Parse("""{"type":"daily","interval":1}""");
        return task;
    }

    static JsonObject With(JsonObject row, params (string Key, JsonNode? Value)[] changes)
    {
        var copy = row.Clone();
        foreach (var (k, v) in changes) copy[k] = v;
        return copy;
    }

    // ------------------------------------------------------------------ new rows

    [Fact]
    public void ANewTaskCarriesTheFullDefaultFieldSet()
    {
        var row = MutationCapture.NewTask(Fx.Account, "p1", new DateOnly(2026, 6, 15), Clock);
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", row.Id());
        Assert.Equal(Fx.Account, row.Str("user_id"));
        Assert.Equal("p1", row.Str("project_id"));
        Assert.Equal("2026-06-15", row.Str("due_date"));
        Assert.Equal("", row.Str("title"));
        Assert.False(row.Bool("completed"));
        Assert.Equal(0, row.Long("completion_version"));
        Assert.Equal(4, row.Long("priority"));
        Assert.Equal("2026-06-01T12:00:00Z", row.Str("created_at"));
        foreach (var key in new[] { "labels", "comments", "attachments", "reminders" }) Assert.Empty(row.Arr(key)!);
        Assert.False(row.Bool("is_recurring"));
    }

    [Fact]
    public void ASavedNewTaskIsAnInsertOnlyPostWhoseGenerationIsTheMutationId()
    {
        var row = MutationCapture.NewTask(Fx.Account);
        row["title"] = "Buy milk";
        var m = MutationCapture.ForSave("tasks", row, null, time: Clock)!;
        Assert.Equal(Mutation.Post, m.Method);
        Assert.True(m.InsertOnly);
        Assert.Equal(m.Id.ToLowerInvariant(), m.Fields.Str("task_generation"));
        Assert.Equal(0, m.Fields.Long("completion_version"));
        Assert.Equal(row.Id(), m.RecordId);
        Assert.Null(m.Baseline);
    }

    [Fact]
    public void ANewTaskKeepsAnExplicitGeneration()
    {
        var row = MutationCapture.NewTask(Fx.Account); row["task_generation"] = "mine";
        Assert.Equal("mine", MutationCapture.ForSave("tasks", row, null)!.Fields.Str("task_generation"));
    }

    [Fact]
    public void ANewNonTaskRowIsAPlainPostWithoutGuards()
    {
        var m = MutationCapture.ForSave("labels", Fx.Obj("""{"id":"l1","user_id":"u","name":"Home"}"""), null)!;
        Assert.Equal(Mutation.Post, m.Method);
        Assert.False(m.InsertOnly);
        Assert.Null(m.Baseline);
    }

    // ------------------------------------------------------------------ edits

    [Fact]
    public void AnEditCarriesOnlyChangedFieldsAndTheirBaseline()
    {
        var held = Fx.TaskRow("t1", "Old", generation: "g1");
        var m = MutationCapture.ForSave("tasks", With(held, ("title", "New"), ("priority", 1)), held, held)!;
        Assert.Equal(Mutation.Patch, m.Method);
        Assert.False(m.InsertOnly);
        Assert.Equal("""{"title":"New","priority":1}""", m.Fields.ToJsonString());
        Assert.Equal("""{"title":"Old","priority":4,"task_generation":"g1"}""", m.Baseline!.ToJsonString());
    }

    [Fact]
    public void NothingChangedMeansNoMutation()
    {
        var held = Fx.TaskRow("t1");
        Assert.Null(MutationCapture.ForSave("tasks", held.Clone(), held, held));
    }

    [Fact]
    public void ServerOwnedFieldsCanNeverBecomeAnEdit()
    {
        var held = Fx.TaskRow("t1", generation: "g1");
        var edited = With(held, ("completion_version", 9), ("task_generation", "g2"), ("subtasks", new JsonArray()));
        Assert.Null(MutationCapture.ForSave("tasks", edited, held, held));
        var project = Fx.Obj("""{"id":"p","user_id":"u","name":"A","ancestor_archived":false}""");
        Assert.Null(MutationCapture.ForSave("projects", With(project, ("ancestor_archived", true)), project, project));
    }

    [Fact]
    public void TheDiffIsAgainstTheEditorsBaselineNotTheLiveRow()
    {
        // Another device changed the title to "Remote" while the editor still showed "Old".
        var opened = Fx.TaskRow("t1", "Old");
        var live = Fx.TaskRow("t1", "Remote");
        var m = MutationCapture.ForSave("tasks", With(opened, ("title", "Mine")), live, opened)!;
        Assert.Equal("Old", m.Baseline!.Str("title"));
        Assert.Equal("Mine", m.Fields.Str("title"));
    }

    [Fact]
    public void ANonTaskEditBaselineHoldsJustTheChangedKeys()
    {
        var project = Fx.Obj("""{"id":"p","user_id":"u","name":"A","color":"red"}""");
        var m = MutationCapture.ForSave("projects", With(project, ("name", "B")), project, project)!;
        Assert.Equal("""{"name":"B"}""", m.Fields.ToJsonString());
        Assert.Equal("""{"name":"A"}""", m.Baseline!.ToJsonString());
    }

    [Fact]
    public void ATemplateEditCarriesTheWholeRowAsItsBaseline()
    {
        var tpl = Fx.Obj("""{"id":"t","user_id":"u","name":"A","document":{"v":1}}""");
        var m = MutationCapture.ForSave("project_templates", With(tpl, ("name", "B")), tpl, tpl)!;
        Assert.True(JsonNode.DeepEquals(tpl, m.Baseline));
    }

    [Fact]
    public void ADueTimeEditRecomputesTheScheduledInstant()
    {
        var held = Fx.TaskRow("t1");
        held["scheduled_at"] = null;
        var edited = With(held, ("due_date", "2026-06-15"), ("due_time", "09:30:00"), ("time_zone", "UTC"));
        var m = MutationCapture.ForSave("tasks", edited, held, held)!;
        Assert.Equal("2026-06-15T09:30:00Z", m.Fields.Str("scheduled_at"));
        Assert.True(m.Baseline!.ContainsKey("scheduled_at")); // the server compares it too
    }

    [Fact]
    public void ClearingADueTimeClearsTheScheduledInstant()
    {
        var held = With(Fx.TaskRow("t1"), ("due_date", "2026-06-15"), ("due_time", "09:30:00"), ("time_zone", "UTC"), ("scheduled_at", "2026-06-15T09:30:00Z"));
        var m = MutationCapture.ForSave("tasks", With(held, ("due_time", null)), held, held)!;
        Assert.Null(m.Fields["scheduled_at"]);
        Assert.True(m.Fields.ContainsKey("scheduled_at"));
    }

    // ------------------------------------------------------------------ deletes, prepare

    [Fact]
    public void ATaskDeleteBaselineIsTheCompleteLastReadRow()
    {
        var held = With(Fx.TaskRow("t1"), ("x_unknown", 7));
        var m = MutationCapture.ForDelete("tasks", held);
        Assert.Equal(Mutation.Delete, m.Method);
        Assert.True(JsonNode.DeepEquals(held, m.Baseline));
        Assert.NotSame(held, m.Baseline);
    }

    [Fact]
    public void ADeleteOfAnOrdinaryRowHasNoBaseline() => Assert.Null(MutationCapture.ForDelete("labels", Fx.Obj("""{"id":"l1"}""")).Baseline);

    [Fact]
    public void PrepareFillsAMissingBaselineFromTheCurrentRow()
    {
        var held = Fx.TaskRow("t1", "Old", generation: "g1");
        var raw = new Mutation { Table = "tasks", RecordId = "t1", Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "New" } };
        var m = MutationCapture.Prepare(raw, held);
        Assert.Equal("""{"title":"Old","task_generation":"g1"}""", m.Baseline!.ToJsonString());
        Assert.Null(raw.Baseline); // the input is never mutated
    }

    [Fact]
    public void PrepareFillsADeleteBaselineWithTheWholeRow()
    {
        var held = Fx.TaskRow("t1");
        var m = MutationCapture.Prepare(new Mutation { Table = "tasks", RecordId = "t1", Method = Mutation.Delete }, held);
        Assert.True(JsonNode.DeepEquals(held, m.Baseline));
    }

    [Fact]
    public void PrepareIsIdempotent()
    {
        var held = Fx.TaskRow("t1", generation: "g1");
        var once = MutationCapture.Prepare(new Mutation { Table = "tasks", RecordId = "t1", Method = Mutation.Patch, Fields = new JsonObject { ["completed"] = true } }, held);
        var twice = MutationCapture.Prepare(once, held);
        Assert.Equal(once.ToJson().ToJsonString(), twice.ToJson().ToJsonString());
    }

    [Fact]
    public void PrepareDropsTheLegacySubtasksColumn()
    {
        var held = Fx.TaskRow("t1");
        var m = MutationCapture.Prepare(new Mutation { Table = "tasks", RecordId = "t1", Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "x", ["subtasks"] = new JsonArray() }, Baseline = new JsonObject { ["title"] = "", ["subtasks"] = new JsonArray(), ["task_generation"] = "gen-0" } }, held);
        Assert.False(m.Fields.ContainsKey("subtasks"));
        Assert.False(m.Baseline!.ContainsKey("subtasks"));
    }

    // ------------------------------------------------------------------ other commands

    [Fact]
    public void OrderingRejectsDuplicatesAndSectionsWithoutAProject()
    {
        Assert.Throws<ArgumentException>(() => MutationCapture.Order("projects", ["a", "a"]));
        Assert.Throws<ArgumentException>(() => MutationCapture.Order("sections", ["a", "b"]));
        Assert.Throws<ArgumentException>(() => MutationCapture.Order("tasks", ["a"]));
        Assert.Throws<ArgumentException>(() => MutationCapture.Order("projects", []));
        var ok = MutationCapture.Order("sections", ["a", "b"], "p1");
        Assert.Equal("a", ok.RecordId);
        Assert.Equal("p1", ok.OrderProject);
    }

    [Fact]
    public void AFocusSessionBumpsTheRevisionFromTheHeldRow()
    {
        var held = Fx.Obj("""{"id":"current","user_id":"u","revision":4,"action_id":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","state":null}""");
        var m = MutationCapture.FocusSession(Fx.Account, new JsonObject { ["k"] = 1 }, held);
        Assert.Equal(5, m.Fields.Long("revision"));
        Assert.Equal("""{"revision":4,"action_id":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"}""", m.Baseline!.ToJsonString());
        Assert.NotEqual(held.Str("action_id"), m.Fields.Str("action_id"));
        Assert.True(Backend.ValidFocus(m, Fx.Account));
        Assert.True(Backend.ValidFocus(MutationCapture.FocusSession(Fx.Account, null, null), Fx.Account));
    }

    [Fact]
    public void GoalsAreAPostWhenNoRowExistsAndAPatchOtherwise()
    {
        Assert.Equal(Mutation.Post, MutationCapture.ProductivityGoals(Fx.Account, new JsonObject(), null).Method);
        var held = Fx.Obj("""{"id":"insights","user_id":"u","productivity_goals":{"daily":3}}""");
        var m = MutationCapture.ProductivityGoals(Fx.Account, new JsonObject { ["daily"] = 5 }, held);
        Assert.Equal(Mutation.Patch, m.Method);
        Assert.Equal("""{"daily":3}""", m.Baseline!.Obj("productivity_goals")!.ToJsonString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1441)]
    public void SnoozeMinutesAreBounded(int minutes) => Assert.Throws<ArgumentOutOfRangeException>(() => MutationCapture.ReminderSnooze(Fx.Account, minutes, null));

    [Theory]
    [InlineData(-2)]
    [InlineData(10081)]
    public void AutomaticOffsetsAreBounded(int minutes) => Assert.Throws<ArgumentOutOfRangeException>(() => MutationCapture.ReminderAutomatic(Fx.Account, minutes, null));

    // ------------------------------------------------------------------ ported from the Mac CompletionRevisionTests

    [Fact]
    public void PredictionCanonicalizesInstantsAndNeverBumpsForUnrelatedOrConfirmedEdits()
    {
        var task = Root(4); task["completed"] = true; task["completed_at"] = "2026-10-06T12:00:00Z";
        Assert.Equal(4, TaskCompletionRevision.Applying(new JsonObject { ["completed_at"] = "2026-10-06T14:00:00+02:00" }, task).Long("completion_version"));
        Assert.Equal(4, TaskCompletionRevision.Applying(new JsonObject { ["title"] = "New title" }, task).Long("completion_version"));
        var reopened = TaskCompletionRevision.Applying(new JsonObject { ["completed"] = false, ["completed_at"] = null }, task);
        Assert.Equal(5, reopened.Long("completion_version"));
        Assert.Equal(8, TaskCompletionRevision.Applying(new JsonObject { ["completed"] = false, ["completed_at"] = null, ["completion_version"] = 8 }, task).Long("completion_version"));
    }

    [Fact]
    public void CapturingPreservesAnExplicitStaleBaselineAndAServerOwnedFieldCannotBecomeAnEdit()
    {
        var task = Root(8);
        var change = new Mutation { Table = "tasks", RecordId = RootId, Method = Mutation.Patch, Fields = new JsonObject { ["completed"] = true, ["completion_version"] = 0 } };
        var captured = TaskCompletionRevision.Capturing(change, task);
        Assert.Equal(8, captured.Baseline!.Long("completion_version"));
        Assert.False(captured.Fields.ContainsKey("completion_version"));

        change.Baseline = new JsonObject { ["completed"] = false, ["completion_version"] = 4 };
        Assert.Equal(4, TaskCompletionRevision.Capturing(change, task).Baseline!.Long("completion_version"));

        var legacy = task.Clone(); legacy.Remove("completion_version");
        change.Baseline = null;
        Assert.Equal(0, TaskCompletionRevision.Capturing(change, legacy).Baseline!.Long("completion_version"));
    }

    [Fact]
    public void TheEditorBaselineKeepsTheOriginalRevisionAfterARemoteCompletionAndReopen()
    {
        var original = Root(0); var refreshed = Root(2);
        var fields = new JsonObject { ["completed"] = true, ["completed_at"] = "2026-10-06T12:00:00Z" };
        var baseline = TaskCompletionRevision.EditBaseline(fields, original);
        var edit = new Mutation { Table = "tasks", RecordId = RootId, Method = Mutation.Patch, Fields = fields, Baseline = baseline };
        Assert.Equal(0, TaskCompletionRevision.Capturing(edit, refreshed).Baseline!.Long("completion_version"));
        Assert.False(TaskCompletionRevision.EditBaseline(new JsonObject { ["title"] = "New title" }, original).ContainsKey("completion_version"));
        var legacy = original.Clone(); legacy.Remove("completion_version");
        Assert.Equal(0, TaskCompletionRevision.EditBaseline(fields, legacy).Long("completion_version"));
    }

    [Fact]
    public void AnAcknowledgementReplaysALaterOfflineReopenWithoutADoubleIncrementAndSurvivesARelaunch()
    {
        var task = Root(); task["is_recurring"] = false;
        var snapshot = new Snapshot(); snapshot.Tables["tasks"] = [task];
        var complete = MutationCapture.ForPatch("tasks", task, new JsonObject { ["completed"] = true, ["completed_at"] = "2026-10-06T12:00:00Z" });
        snapshot.Apply(complete); snapshot.Pending.Add(complete);
        var local = snapshot.Find("tasks", RootId)!;
        Assert.Equal(1, local.Long("completion_version"));

        var reopen = MutationCapture.ForPatch("tasks", local, new JsonObject { ["completed"] = false, ["completed_at"] = null });
        Assert.Equal(1, reopen.Baseline!.Long("completion_version"));
        snapshot.Apply(reopen); snapshot.Pending.Add(reopen);

        var confirmed = TaskCompletionRevision.Applying(complete.Fields, task);
        confirmed["description"] = "Independent synced note";
        snapshot.Acknowledge(complete, confirmed);

        var relaunched = Snapshot.FromJson(snapshot.ToJson());
        Assert.Equal([reopen.Id], relaunched.Pending.Select(m => m.Id).ToArray());
        var row = relaunched.Find("tasks", RootId)!;
        Assert.False(row.Bool("completed"));
        Assert.Equal(2, row.Long("completion_version"));
        Assert.Equal("Independent synced note", row.Str("description"));

        var replay = new Snapshot(); replay.Pending = [complete, reopen];
        replay.MergeRemote(new Dictionary<string, List<JsonObject>> { ["tasks"] = [confirmed] });
        Assert.Equal(2, replay.Find("tasks", RootId)!.Long("completion_version"));
    }

    [Fact]
    public void ACreateOnlyReplayNeverOverwritesAnExistingRemoteSuccessor()
    {
        var successor = MutationCapture.NewTask(Fx.Account); successor["title"] = "Next occurrence";
        var create = MutationCapture.ForSave("tasks", successor, null)!;
        var snapshot = new Snapshot(); snapshot.Tables["tasks"] = [Root()];
        snapshot.Apply(create); snapshot.Pending.Add(create);

        var remote = create.Fields.Clone(); remote["title"] = "Other device work"; remote["completion_version"] = 6;
        snapshot.MergeRemote(new Dictionary<string, List<JsonObject>> { ["tasks"] = [Root(), remote] });
        Assert.Equal("Other device work", snapshot.Tables["tasks"][^1].Str("title"));
        Assert.Equal(6, snapshot.Tables["tasks"][^1].Long("completion_version"));

        snapshot.Acknowledge(create, remote);
        Assert.Equal("Other device work", snapshot.Tables["tasks"][^1].Str("title"));
        Assert.Empty(snapshot.Pending);
    }

    [Fact]
    public void AnActionRecordedAgainstAnEarlierIncarnationOfATaskNeverAppliesToItsReplacement()
    {
        var recreated = Fx.TaskRow("t1", "Recreated", generation: "new-gen");
        var stale = MutationCapture.ForPatch("tasks", Fx.TaskRow("t1", "Old", generation: "old-gen"), new JsonObject { ["title"] = "Edit of the old one" });
        Assert.False(TaskGeneration.PermitsLocalAction(stale, recreated));
        Assert.True(TaskGeneration.PermitsLocalAction(stale, Fx.TaskRow("t1", generation: "old-gen")));
        Assert.True(TaskGeneration.PermitsLocalAction(stale, null));
    }
}
