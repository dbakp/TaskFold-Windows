using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class SyncAutoMergeTests
{
    /// <summary>A snapshot holding <paramref name="held"/> with <paramref name="pending"/> already applied and queued.</summary>
    static Snapshot Queue(JsonObject held, params Mutation[] pending)
    {
        var s = new Snapshot();
        s.Tables["tasks"] = [held];
        foreach (var m in pending) { s.Apply(m); s.Pending.Add(m); }
        return s;
    }

    static JsonObject Focus(int revision, string stateJson) => Fx.Obj("{\"id\":\"current\",\"user_id\":\"" + Fx.Account + "\",\"revision\":" + revision + ",\"action_id\":\"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa\",\"state\":" + stateJson + "}");
    static JsonObject Goals(string goalsJson) => Fx.Obj("{\"id\":\"insights\",\"user_id\":\"" + Fx.Account + "\",\"productivity_goals\":" + goalsJson + "}");

    static Mutation Edit(JsonObject held, JsonObject fields) => MutationCapture.ForPatch("tasks", held, fields);

    [Fact]
    public void AnEditAndAnUnrelatedRemoteChangeBothSurviveTheRebase()
    {
        var held = Fx.TaskRow("t1", "Old");
        var mine = Edit(held, new JsonObject { ["title"] = "Mine" });
        var snapshot = Queue(held, mine);
        var remote = Fx.TaskRow("t1", "Old"); remote["description"] = "Written elsewhere"; remote["task_generation"] = "gen-0";

        var plan = SyncAutoMerge.ResolvingTask(mine, remote, snapshot, 0)!;

        Assert.Equal(ConflictOutcome.Rebased, plan.Outcome);
        var row = plan.Snapshot.Find("tasks", "t1")!;
        Assert.Equal("Mine", row.Str("title"));
        Assert.Equal("Written elsewhere", row.Str("description"));
        var rebased = Assert.Single(plan.Snapshot.Pending);
        Assert.Equal(mine.Id, rebased.Id);
        Assert.Equal(1, rebased.Rebases);
        Assert.Equal("""{"title":"Old","task_generation":"gen-0"}""", rebased.Baseline!.ToJsonString());
    }

    [Fact]
    public void WhenBothSidesChangedTheSameFieldThisDevicesLatestEditWins()
    {
        var held = Fx.TaskRow("t1", "Old");
        var mine = Edit(held, new JsonObject { ["title"] = "Mine" });
        var snapshot = Queue(held, mine);
        var remote = Fx.TaskRow("t1", "Theirs");

        var plan = SyncAutoMerge.ResolvingTask(mine, remote, snapshot, 0)!;

        Assert.Equal(ConflictOutcome.Rebased, plan.Outcome);
        Assert.Equal("Mine", plan.Snapshot.Pending[0].Fields.Str("title"));
        Assert.Equal("Theirs", plan.Snapshot.Pending[0].Baseline!.Str("title")); // so the server accepts the resend
    }

    [Fact]
    public void LabelsMergeAsSetMembershipRatherThanLastWriterWins()
    {
        var held = Fx.TaskRow("t1"); held["labels"] = new JsonArray("a");
        var mine = Edit(held, new JsonObject { ["labels"] = new JsonArray("a", "b") });
        var snapshot = Queue(held, mine);
        var remote = Fx.TaskRow("t1"); remote["labels"] = new JsonArray("a", "c");

        var plan = SyncAutoMerge.ResolvingTask(mine, remote, snapshot, 0)!;

        Assert.Equal(["a", "c", "b"], plan.Snapshot.Pending[0].Fields.Arr("labels")!.Select(n => n!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void CommentsMergeItemByItemById()
    {
        var held = Fx.TaskRow("t1"); held["comments"] = Rec.Parse("""[{"id":"c1","text":"one"}]""");
        var mine = Edit(held, new JsonObject { ["comments"] = Rec.Parse("""[{"id":"c1","text":"one"},{"id":"c2","text":"mine"}]""") });
        var snapshot = Queue(held, mine);
        var remote = Fx.TaskRow("t1"); remote["comments"] = Rec.Parse("""[{"id":"c1","text":"one"},{"id":"c3","text":"theirs"}]""");

        var plan = SyncAutoMerge.ResolvingTask(mine, remote, snapshot, 0)!;

        var ids = plan.Snapshot.Pending[0].Fields.Arr("comments")!.Select(n => n!.AsObject().Id()).ToArray();
        Assert.Equal(["c1", "c3", "c2"], ids);
    }

    [Fact]
    public void ARebasedDeleteIsSentAgainAgainstTheSyncedRow()
    {
        var held = Fx.TaskRow("t1", "Old");
        var delete = MutationCapture.ForDelete("tasks", held);
        var snapshot = Queue(held, delete);
        var remote = Fx.TaskRow("t1", "Edited elsewhere");

        var plan = SyncAutoMerge.ResolvingTask(delete, remote, snapshot, 0)!;

        Assert.Equal(ConflictOutcome.Rebased, plan.Outcome);
        Assert.True(JsonNode.DeepEquals(remote, plan.Snapshot.Pending[0].Baseline));
        Assert.Equal(1, plan.Snapshot.Pending[0].Rebases);
    }

    [Fact]
    public void AfterFourRebasesTheSyncedVersionIsKeptSoSyncCanNeverStall()
    {
        Assert.Equal(4, SyncAutoMerge.AttemptLimit);
        var held = Fx.TaskRow("t1", "Old");
        var mine = Edit(held, new JsonObject { ["title"] = "Mine" });
        var snapshot = Queue(held, mine);
        var remote = Fx.TaskRow("t1", "Theirs");

        var plan = SyncAutoMerge.ResolvingTask(mine, remote, snapshot, SyncAutoMerge.AttemptLimit)!;

        Assert.Equal(ConflictOutcome.KeptSynced, plan.Outcome);
        Assert.Empty(plan.Snapshot.Pending);
        Assert.Equal("Theirs", plan.Snapshot.Find("tasks", "t1")!.Str("title"));
        Assert.True(SyncAutoMerge.Discards(mine, plan.Outcome));
    }

    [Fact]
    public void TheThirdRebaseIsStillAllowed()
    {
        var held = Fx.TaskRow("t1", "Old");
        var mine = Edit(held, new JsonObject { ["title"] = "Mine" });
        mine.Rebases = 3;
        var plan = SyncAutoMerge.ResolvingTask(mine, Fx.TaskRow("t1", "Theirs"), Queue(held, mine), 3)!;
        Assert.Equal(ConflictOutcome.Rebased, plan.Outcome);
        Assert.Equal(4, plan.Snapshot.Pending[0].Rebases);
    }

    [Fact]
    public void RebasingKeepsLaterQueuedEditsInOrder()
    {
        var held = Fx.TaskRow("t1", "Old");
        var first = Edit(held, new JsonObject { ["title"] = "One" });
        var afterFirst = Queue(held, first).Find("tasks", "t1")!;
        var second = Edit(afterFirst, new JsonObject { ["priority"] = 1 });
        var snapshot = Queue(held, first, second);

        var plan = SyncAutoMerge.ResolvingTask(first, Fx.TaskRow("t1", "Theirs"), snapshot, 0)!;

        Assert.Equal([first.Id, second.Id], plan.Snapshot.Pending.Select(m => m.Id).ToArray());
        var row = plan.Snapshot.Find("tasks", "t1")!;
        Assert.Equal("One", row.Str("title"));
        Assert.Equal(1, row.Long("priority"));
    }

    [Fact]
    public void RebasingACompletionShiftsTheCompletionVersionOfLaterOfflineUndos()
    {
        var held = Fx.TaskRow("t1");
        var complete = MutationCapture.ForPatch("tasks", held, new JsonObject { ["completed"] = true, ["completed_at"] = "2026-06-01T10:00:00Z" });
        var snapshot = Queue(held, complete);
        var reopen = MutationCapture.ForPatch("tasks", snapshot.Find("tasks", "t1")!, new JsonObject { ["completed"] = false, ["completed_at"] = null });
        snapshot.Apply(reopen); snapshot.Pending.Add(reopen);
        Assert.Equal(1, reopen.Baseline!.Long("completion_version"));

        // Meanwhile another device completed and reopened the task twice: the server counter is at 3.
        var remote = Fx.TaskRow("t1"); remote["completion_version"] = 3;

        var plan = SyncAutoMerge.ResolvingTask(complete, remote, snapshot, 0)!;

        Assert.Equal(ConflictOutcome.Rebased, plan.Outcome);
        Assert.Equal(3, plan.Snapshot.Pending[0].Baseline!.Long("completion_version"));
        Assert.Equal(4, plan.Snapshot.Pending[1].Baseline!.Long("completion_version")); // 1 + (4 - 1)
    }

    [Fact]
    public void ARebaseOnlyHandlesTaskPatchesAndDeletes()
    {
        var label = new Mutation { Table = "labels", RecordId = "l1", Method = Mutation.Patch, Fields = new JsonObject { ["name"] = "x" } };
        var snapshot = new Snapshot(); snapshot.Pending.Add(label);
        Assert.Null(SyncAutoMerge.ResolvingTask(label, new JsonObject { ["id"] = "l1" }, snapshot, 0));
        var held = Fx.TaskRow("t1");
        var mine = Edit(held, new JsonObject { ["title"] = "x" });
        Assert.Null(SyncAutoMerge.ResolvingTask(mine, Fx.TaskRow("other"), Queue(held, mine), 0)); // not that row
        Assert.Null(SyncAutoMerge.ResolvingTask(mine, Fx.TaskRow("t1"), new Snapshot(), 0));        // no longer queued
    }

    // ------------------------------------------------------------------ deletion wins

    [Fact]
    public void ARecordDeletedElsewhereDropsItsQueuedEditsAndTheRow()
    {
        var held = Fx.TaskRow("t1");
        var other = Fx.TaskRow("t2");
        var snapshot = Queue(held, Edit(held, new JsonObject { ["title"] = "x" }), Edit(held, new JsonObject { ["priority"] = 1 }));
        snapshot.Tables["tasks"].Add(other);
        var keep = Edit(other, new JsonObject { ["title"] = "kept" }); snapshot.Pending.Add(keep);

        var result = SyncAutoMerge.DroppingEdits("t1", snapshot);

        Assert.Equal([keep.Id], result.Pending.Select(m => m.Id).ToArray());
        Assert.Equal(["t2"], result.Tables["tasks"].Select(r => r.Id()).ToArray());
        Assert.Equal(3, snapshot.Pending.Count); // the input is untouched
    }

    [Fact]
    public void ALocalUndoOfADeleteSurvivesAsARecreation()
    {
        var held = Fx.TaskRow("t1");
        var staleEdit = Edit(held, new JsonObject { ["title"] = "stale" });
        var snapshot = Queue(held, staleEdit);
        var recreation = MutationCapture.ForSave("tasks", Fx.TaskRow("t1", "Brought back", generation: "regen"), null)!;
        snapshot.Pending.Add(recreation);

        var result = SyncAutoMerge.DroppingEdits("t1", snapshot);

        Assert.Equal([recreation.Id], result.Pending.Select(m => m.Id).ToArray());
        Assert.Single(result.Tables["tasks"]); // the row stays: it is being recreated
    }

    [Fact]
    public void DroppingMatchesIdsCaseInsensitively()
    {
        var held = Fx.TaskRow("ABC");
        var snapshot = Queue(held, Edit(held, new JsonObject { ["title"] = "x" }));
        var result = SyncAutoMerge.DroppingEdits("abc", snapshot);
        Assert.Empty(result.Pending);
        Assert.Empty(result.Tables["tasks"]);
    }

    // ------------------------------------------------------------------ other tables

    [Fact]
    public void AFocusConflictRequeuesThisDevicesStateOnTopOfTheSyncedRow()
    {
        var mine = MutationCapture.FocusSession(Fx.Account, new JsonObject { ["mine"] = true }, null);
        var snapshot = new Snapshot(); snapshot.Apply(mine); snapshot.Pending.Add(mine);
        var remote = Focus(5, """{"theirs":true}""");

        var plan = SyncAutoMerge.ResolvingFocus(mine, remote, snapshot, Fx.Account, 0)!;

        Assert.Equal(ConflictOutcome.Rebased, plan.Outcome);
        var next = Assert.Single(plan.Snapshot.Pending);
        Assert.Equal(6, next.Fields.Long("revision"));
        Assert.Equal(5, next.Baseline!.Long("revision"));
        Assert.Equal(1, next.Rebases);
        Assert.True(next.Fields.Obj("state")!.Bool("mine"));
    }

    [Fact]
    public void AFocusConflictPastTheLimitKeepsTheSyncedSession()
    {
        var mine = MutationCapture.FocusSession(Fx.Account, new JsonObject { ["mine"] = true }, null);
        var snapshot = new Snapshot(); snapshot.Pending.Add(mine);
        var remote = Focus(5, "null");
        var plan = SyncAutoMerge.ResolvingFocus(mine, remote, snapshot, Fx.Account, SyncAutoMerge.AttemptLimit)!;
        Assert.Equal(ConflictOutcome.KeptSynced, plan.Outcome);
        Assert.Empty(plan.Snapshot.Pending);
        Assert.Equal(5, plan.Snapshot.Find("focus_sessions", "current")!.Long("revision"));
    }

    [Fact]
    public void AGoalsConflictKeepsThisDevicesGoalsOverTheSyncedBaseline()
    {
        var held = Goals("""{"daily":3}""");
        var mine = MutationCapture.ProductivityGoals(Fx.Account, new JsonObject { ["daily"] = 5 }, held);
        var snapshot = new Snapshot(); snapshot.Tables["view_preferences"] = [held]; snapshot.Apply(mine); snapshot.Pending.Add(mine);
        var remote = Goals("""{"daily":4}""");

        var plan = SyncAutoMerge.ResolvingGoals(mine, remote, snapshot, Fx.Account, 0)!;

        Assert.Equal(ConflictOutcome.Rebased, plan.Outcome);
        Assert.Equal("""{"daily":4}""", plan.Snapshot.Pending[0].Baseline!.Obj("productivity_goals")!.ToJsonString());
        Assert.Equal("""{"daily":5}""", plan.Snapshot.Pending[0].Fields.Obj("productivity_goals")!.ToJsonString());
    }

    [Fact]
    public void ATemplateRemovedElsewhereStaysRemoved()
    {
        var edit = new Mutation { Table = "project_templates", RecordId = "tpl", Method = Mutation.Patch, Fields = new JsonObject { ["name"] = "x" }, Baseline = new JsonObject { ["name"] = "a", ["document"] = new JsonObject() } };
        var snapshot = new Snapshot(); snapshot.Pending.Add(edit);
        var plan = SyncAutoMerge.ResolvingTemplate(edit, null, snapshot, 0)!;
        Assert.Equal(ConflictOutcome.DroppedForDeletion, plan.Outcome);
        Assert.Empty(plan.Snapshot.Pending);
    }

    [Fact]
    public void ATemplateEditIsRebasedThenDroppedAfterTheLimit()
    {
        var edit = new Mutation { Table = "project_templates", RecordId = "tpl", Method = Mutation.Patch, Fields = new JsonObject { ["name"] = "x" }, Baseline = new JsonObject { ["name"] = "a", ["document"] = new JsonObject() } };
        var snapshot = new Snapshot(); snapshot.Pending.Add(edit);
        var remote = new JsonObject { ["id"] = "tpl", ["name"] = "b", ["document"] = new JsonObject() };
        var rebased = SyncAutoMerge.ResolvingTemplate(edit, remote, snapshot, 0)!;
        Assert.Equal(ConflictOutcome.Rebased, rebased.Outcome);
        Assert.Equal("b", rebased.Snapshot.Pending[0].Baseline!.Str("name"));
        var dropped = SyncAutoMerge.ResolvingTemplate(edit, remote, snapshot, SyncAutoMerge.AttemptLimit)!;
        Assert.Equal(ConflictOutcome.KeptSynced, dropped.Outcome);
        Assert.Empty(dropped.Snapshot.Pending);
    }

    [Fact]
    public void ARebaseNeverMutatesTheSnapshotItWasGiven()
    {
        var held = Fx.TaskRow("t1", "Old");
        var mine = Edit(held, new JsonObject { ["title"] = "Mine" });
        var snapshot = Queue(held, mine);
        var before = snapshot.ToJson().ToJsonString();
        SyncAutoMerge.ResolvingTask(mine, Fx.TaskRow("t1", "Theirs"), snapshot, 0);
        Assert.Equal(before, snapshot.ToJson().ToJsonString());
    }

    [Fact]
    public void RowKeysAreCaseInsensitiveOnTheId() => Assert.Equal("tasks/abc", SyncAutoMerge.Key(new Mutation { Table = "tasks", RecordId = "ABC" }));

    [Fact]
    public void OnlyKeptSyncedAndDeletionsDiscardQueuedWork()
    {
        var patch = new Mutation { Table = "tasks", RecordId = "t", Method = Mutation.Patch };
        var delete = new Mutation { Table = "tasks", RecordId = "t", Method = Mutation.Delete };
        Assert.False(SyncAutoMerge.Discards(patch, ConflictOutcome.Rebased));
        Assert.True(SyncAutoMerge.Discards(patch, ConflictOutcome.KeptSynced));
        Assert.True(SyncAutoMerge.Discards(delete, ConflictOutcome.Rebased));
    }

    // ------------------------------------------------------------------ the three-way merge itself

    [Fact]
    public void AnUnchangedLocalValueTakesTheRemoteOne() => Assert.Equal("remote", TaskEdit.KeepingLocal(JsonValue.Create("base"), JsonValue.Create("base"), JsonValue.Create("remote"))!.GetValue<string>());

    [Fact]
    public void AChangedLocalValueBeatsAChangedRemoteOne() => Assert.Equal("mine", TaskEdit.KeepingLocal(JsonValue.Create("base"), JsonValue.Create("mine"), JsonValue.Create("theirs"))!.GetValue<string>());

    [Fact]
    public void ObjectsMergeKeyByKey()
    {
        var merged = TaskEdit.KeepingLocal(Rec.Parse("""{"a":1,"b":1}"""), Rec.Parse("""{"a":2,"b":1}"""), Rec.Parse("""{"a":1,"b":9}"""))!;
        Assert.Equal("""{"a":2,"b":9}""", merged.ToJsonString());
    }

    [Fact]
    public void ArraysOfIdentifiedItemsMergeById()
    {
        var merged = TaskEdit.KeepingLocal(
            Rec.Parse("""[{"id":"1","v":1}]"""),
            Rec.Parse("""[{"id":"1","v":2}]"""),
            Rec.Parse("""[{"id":"1","v":1},{"id":"2","v":7}]"""))!;
        Assert.Equal("""[{"id":"1","v":2},{"id":"2","v":7}]""", merged.ToJsonString());
    }
}
