using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class SnapshotSyncTests
{
    static Snapshot With(string table, params JsonObject[] rows)
    {
        var s = new Snapshot();
        s.Tables[table] = rows.ToList();
        return s;
    }

    static Mutation Post(string table, JsonObject fields) => new() { Table = table, RecordId = fields.Id(), Method = Mutation.Post, Fields = fields };
    static Mutation Patch(string table, string id, JsonObject fields, JsonObject? baseline = null) => new() { Table = table, RecordId = id, Method = Mutation.Patch, Fields = fields, Baseline = baseline };
    static Mutation Delete(string table, string id) => new() { Table = table, RecordId = id, Method = Mutation.Delete };
    static Dictionary<string, List<JsonObject>> Remote(string table, params JsonObject[] rows) => new() { [table] = rows.ToList() };

    static JsonObject Label(string id, string name = "L") => new() { ["id"] = id, ["user_id"] = Fx.Account, ["name"] = name };

    [Fact]
    public void APostAddsTheRowAsACopyOfTheFields()
    {
        var snapshot = new Snapshot();
        var fields = Label("l1");
        snapshot.Apply(Post("labels", fields));
        fields["name"] = "changed afterwards";
        Assert.Equal("L", snapshot.Find("labels", "l1")!.Str("name"));
    }

    [Fact]
    public void APatchLaysFieldsOverTheHeldRowWithoutMutatingIt()
    {
        var held = Label("l1", "Old");
        var snapshot = With("labels", held);
        snapshot.Apply(Patch("labels", "l1", new JsonObject { ["name"] = "New" }));
        Assert.Equal("New", snapshot.Find("labels", "l1")!.Str("name"));
        Assert.Equal("Old", held.Str("name"));
        Assert.NotSame(held, snapshot.Find("labels", "l1"));
    }

    [Fact]
    public void ApplyOnAShallowCopyLeavesTheOriginalSnapshotAlone()
    {
        var original = With("labels", Label("l1", "Old"));
        var copy = original.ShallowCopy();
        copy.Apply(Patch("labels", "l1", new JsonObject { ["name"] = "New" }));
        copy.Apply(Post("labels", Label("l2")));
        copy.Apply(Delete("labels", "l1"));
        Assert.Equal(["l1"], original.Tables["labels"].Select(r => r.Id()).ToArray());
        Assert.Equal("Old", original.Find("labels", "l1")!.Str("name"));
        Assert.Equal(["l2"], copy.Tables["labels"].Select(r => r.Id()).ToArray());
    }

    [Fact]
    public void APatchOfARowThisDeviceDoesNotHoldChangesNothing()
    {
        var snapshot = new Snapshot();
        snapshot.Apply(Patch("labels", "ghost", new JsonObject { ["name"] = "x" }));
        Assert.Empty(snapshot.RowsOf("labels"));
    }

    [Fact]
    public void ADeleteRemovesTheRow()
    {
        var snapshot = With("labels", Label("l1"), Label("l2"));
        snapshot.Apply(Delete("labels", "l1"));
        Assert.Equal(["l2"], snapshot.Tables["labels"].Select(r => r.Id()).ToArray());
    }

    [Fact]
    public void DeletingATaskAlsoRemovesItsDependencyLinks()
    {
        var snapshot = With("tasks", Fx.TaskRow("a"), Fx.TaskRow("b"), Fx.TaskRow("c"));
        snapshot.Tables["task_dependencies"] =
        [
            new JsonObject { ["id"] = "d1", ["task_id"] = "a", ["blocked_by_task_id"] = "b" },
            new JsonObject { ["id"] = "d2", ["task_id"] = "b", ["blocked_by_task_id"] = "c" },
            new JsonObject { ["id"] = "d3", ["task_id"] = "c", ["blocked_by_task_id"] = "a" },
        ];
        snapshot.Apply(new Mutation { Table = "tasks", RecordId = "a", Method = Mutation.Delete });
        Assert.Equal(["d2"], snapshot.Tables["task_dependencies"].Select(r => r.Id()).ToArray());
    }

    [Fact]
    public void ANewTaskAlwaysStartsAtCompletionVersionZero()
    {
        var snapshot = new Snapshot();
        var fields = Fx.TaskRow("t1"); fields["completion_version"] = 7;
        snapshot.Apply(Post("tasks", fields));
        Assert.Equal(0, snapshot.Find("tasks", "t1")!.Long("completion_version"));
    }

    [Fact]
    public void AnInsertOnlyPostNeverOverwritesAHeldRow()
    {
        var snapshot = With("tasks", Fx.TaskRow("t1", "Held"));
        var insert = Post("tasks", Fx.TaskRow("t1", "Replacement")); insert.InsertOnly = true;
        snapshot.Apply(insert);
        Assert.Equal("Held", snapshot.Find("tasks", "t1")!.Str("title"));
    }

    [Fact]
    public void ACompletionEditPredictsTheNextServerCounter()
    {
        var snapshot = With("tasks", Fx.TaskRow("t1"));
        snapshot.Apply(MutationCapture.ForPatch("tasks", snapshot.Find("tasks", "t1")!, new JsonObject { ["completed"] = true, ["completed_at"] = "2026-06-01T10:00:00Z" }));
        Assert.Equal(1, snapshot.Find("tasks", "t1")!.Long("completion_version"));
    }

    [Fact]
    public void AnEditRecordedAgainstAnotherIncarnationIsIgnored()
    {
        var snapshot = With("tasks", Fx.TaskRow("t1", "Current", generation: "g-new"));
        var stale = MutationCapture.ForPatch("tasks", Fx.TaskRow("t1", "Old", generation: "g-old"), new JsonObject { ["title"] = "Stale edit" });
        snapshot.Apply(stale);
        Assert.Equal("Current", snapshot.Find("tasks", "t1")!.Str("title"));
    }

    [Fact]
    public void LegacySubtasksNeverEnterTheSnapshot()
    {
        var snapshot = new Snapshot();
        var fields = Fx.TaskRow("t1"); fields["subtasks"] = new JsonArray();
        snapshot.Apply(Post("tasks", fields));
        Assert.False(snapshot.Find("tasks", "t1")!.ContainsKey("subtasks"));
        var remote = Fx.TaskRow("t2"); remote["subtasks"] = new JsonArray();
        snapshot.MergeRemote(Remote("tasks", remote));
        Assert.False(snapshot.Find("tasks", "t2")!.ContainsKey("subtasks"));
    }

    [Fact]
    public void OrderingRenumbersAllRowsOfTheScope()
    {
        var snapshot = With("projects", new JsonObject { ["id"] = "a", ["order_index"] = 0 }, new JsonObject { ["id"] = "b", ["order_index"] = 1 }, new JsonObject { ["id"] = "c", ["order_index"] = 2 });
        snapshot.Apply(MutationCapture.Order("projects", ["c", "a"]));
        var order = snapshot.Tables["projects"].ToDictionary(r => r.Id(), r => r.Long("order_index"));
        Assert.Equal(0, order["c"]);
        Assert.Equal(1, order["a"]);
        Assert.Equal(2, order["b"]); // rows the command did not name follow in their old order
    }

    [Fact]
    public void ASectionOrderingOnlyTouchesItsProject()
    {
        var snapshot = With("sections",
            new JsonObject { ["id"] = "s1", ["project_id"] = "p1", ["order_index"] = 0 },
            new JsonObject { ["id"] = "s2", ["project_id"] = "p1", ["order_index"] = 1 },
            new JsonObject { ["id"] = "x", ["project_id"] = "p2", ["order_index"] = 5 });
        snapshot.Apply(MutationCapture.Order("sections", ["s2", "s1"], "p1"));
        Assert.Equal(0, snapshot.Find("sections", "s2")!.Long("order_index"));
        Assert.Equal(5, snapshot.Find("sections", "x")!.Long("order_index"));
    }

    [Fact]
    public void AnInvalidOrderingChangesNothing()
    {
        var snapshot = With("projects", new JsonObject { ["id"] = "a", ["order_index"] = 9 });
        snapshot.Apply(new Mutation { Table = "projects", RecordId = "a", Method = Mutation.Order, OrderIds = ["a", "a"] });
        Assert.Equal(9, snapshot.Find("projects", "a")!.Long("order_index"));
    }

    // ------------------------------------------------------------------ acknowledge

    [Fact]
    public void AcknowledgingRemovesTheWriteAndInstallsTheServersRow()
    {
        var snapshot = With("labels", Label("l1", "Local"));
        var write = Patch("labels", "l1", new JsonObject { ["name"] = "Local" });
        snapshot.Pending.Add(write);
        var saved = Label("l1", "Local"); saved["server_note"] = "added by the server";
        snapshot.Acknowledge(write, saved);
        Assert.Empty(snapshot.Pending);
        Assert.Equal("added by the server", snapshot.Find("labels", "l1")!.Str("server_note"));
    }

    [Fact]
    public void AcknowledgingReplaysLaterQueuedWritesToTheSameRecord()
    {
        var snapshot = With("labels", Label("l1", "A"));
        var first = Patch("labels", "l1", new JsonObject { ["name"] = "B" });
        var second = Patch("labels", "l1", new JsonObject { ["name"] = "C" });
        snapshot.Pending.AddRange([first, second]);
        snapshot.Acknowledge(first, Label("l1", "B"));
        Assert.Equal([second.Id], snapshot.Pending.Select(m => m.Id).ToArray());
        Assert.Equal("C", snapshot.Find("labels", "l1")!.Str("name"));
    }

    [Fact]
    public void AcknowledgingADeleteLeavesTheRowGone()
    {
        var snapshot = With("labels", Label("l1"));
        var write = Delete("labels", "l1");
        snapshot.Apply(write); snapshot.Pending.Add(write);
        snapshot.Acknowledge(write, null);
        Assert.Empty(snapshot.Pending);
        Assert.Empty(snapshot.RowsOf("labels"));
    }

    [Fact]
    public void AcknowledgingAnOrderingInstallsTheServersWholeOrderedTable()
    {
        var snapshot = With("projects", new JsonObject { ["id"] = "a", ["order_index"] = 0 }, new JsonObject { ["id"] = "b", ["order_index"] = 1 });
        var order = MutationCapture.Order("projects", ["b", "a"]);
        snapshot.Apply(order); snapshot.Pending.Add(order);
        var saved = new JsonObject { ["organization_order_rows"] = new JsonArray(new JsonObject { ["id"] = "b", ["order_index"] = 0, ["server"] = true }, new JsonObject { ["id"] = "a", ["order_index"] = 1 }) };
        snapshot.Acknowledge(order, saved);
        Assert.Empty(snapshot.Pending);
        Assert.True(snapshot.Find("projects", "b")!.Bool("server"));
    }

    // ------------------------------------------------------------------ merge

    [Fact]
    public void AReadReplacesHeldRowsAndDropsOnesTheServerNoLongerHas()
    {
        var snapshot = With("labels", Label("l1"), Label("gone"));
        snapshot.MergeRemote(Remote("labels", Label("l1", "Server"), Label("l3")));
        Assert.Equal(["l1", "l3"], snapshot.Tables["labels"].Select(r => r.Id()).ToArray());
        Assert.Equal("Server", snapshot.Find("labels", "l1")!.Str("name"));
    }

    [Fact]
    public void AnUnchangedRowKeepsItsObjectIdentity()
    {
        var held = Label("l1");
        var snapshot = With("labels", held);
        snapshot.MergeRemote(Remote("labels", Label("l1")));
        Assert.Same(held, snapshot.Tables["labels"][0]);
    }

    [Fact]
    public void TablesTheReadDidNotReturnAreKept()
    {
        var snapshot = With("labels", Label("l1"));
        snapshot.MergeRemote(Remote("projects", Fx.Project("p1")));
        Assert.Single(snapshot.Tables["labels"]);
        Assert.Single(snapshot.Tables["projects"]);
    }

    [Fact]
    public void PendingWritesAreReplayedOverTheFreshRead()
    {
        var snapshot = With("tasks", Fx.TaskRow("t1", "Local edit"));
        snapshot.Pending.Add(MutationCapture.ForPatch("tasks", Fx.TaskRow("t1", "Server"), new JsonObject { ["title"] = "Local edit" }));
        snapshot.MergeRemote(Remote("tasks", Fx.TaskRow("t1", "Server")));
        Assert.Equal("Local edit", snapshot.Find("tasks", "t1")!.Str("title"));
    }

    [Fact]
    public void AQueuedCreationSurvivesAReadThatDoesNotHaveItYet()
    {
        var snapshot = new Snapshot();
        var create = MutationCapture.ForSave("tasks", MutationCapture.NewTask(Fx.Account), null)!;
        snapshot.Apply(create); snapshot.Pending.Add(create);
        snapshot.MergeRemote(Remote("tasks", Fx.TaskRow("other")));
        Assert.Equal(2, snapshot.Tables["tasks"].Count);
        Assert.NotNull(snapshot.Find("tasks", create.RecordId));
    }

    [Fact]
    public void AQueuedDeleteKeepsTheRowHiddenWhenTheReadStillHasIt()
    {
        var snapshot = With("labels", Label("l1"));
        var delete = Delete("labels", "l1");
        snapshot.Apply(delete); snapshot.Pending.Add(delete);
        snapshot.MergeRemote(Remote("labels", Label("l1")));
        Assert.Empty(snapshot.Tables["labels"]);
    }

    [Fact]
    public void AnEditToARowDeletedElsewhereDoesNotResurrectIt()
    {
        var snapshot = With("labels", Label("l1"));
        var edit = Patch("labels", "l1", new JsonObject { ["name"] = "x" });
        snapshot.Pending.Add(edit);
        snapshot.MergeRemote(Remote("labels"));
        Assert.Empty(snapshot.Tables["labels"]);
    }

    [Fact]
    public void ProfilesAreKeyedByUserId()
    {
        var snapshot = With("profiles", new JsonObject { ["user_id"] = "u1", ["display_name"] = "Old" });
        snapshot.MergeRemote(Remote("profiles", new JsonObject { ["user_id"] = "u1", ["display_name"] = "New" }, new JsonObject { ["user_id"] = "u2", ["display_name"] = "Other" }));
        Assert.Equal(2, snapshot.Tables["profiles"].Count);
        Assert.Equal("New", snapshot.Tables["profiles"][0].Str("display_name"));
    }

    [Fact]
    public void AMutationCopyIsIndependentOfTheOriginal()
    {
        var m = Patch("labels", "l1", new JsonObject { ["name"] = "x" }, new JsonObject { ["name"] = "w" });
        var copy = m.Copy();
        copy.Fields["name"] = "changed"; copy.Baseline!["name"] = "changed";
        Assert.Equal("x", m.Fields.Str("name"));
        Assert.Equal("w", m.Baseline!.Str("name"));
        Assert.Equal(m.Id, copy.Id);
    }

    [Fact]
    public void TheSnapshotAndItsQueueRoundTripThroughJson()
    {
        var snapshot = With("labels", Label("l1"));
        var m = Patch("labels", "l1", new JsonObject { ["name"] = "x" }, new JsonObject { ["name"] = "L" });
        m.Rebases = 2;
        snapshot.Pending.Add(m);
        var back = Snapshot.FromJson(Rec.ParseObject(snapshot.ToJson().ToJsonString()));
        Assert.Equal(m.Id, back.Pending[0].Id);
        Assert.Equal(2, back.Pending[0].Rebases);
        Assert.Equal("L", back.Pending[0].Baseline!.Str("name"));
        Assert.Equal("l1", back.Find("labels", "l1")!.Id());
    }
}
