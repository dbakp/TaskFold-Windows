using System.Text.Json.Nodes;
using Taskfold.Core.Tests.Logic;
using static Taskfold.Core.Tests.TT;

namespace Taskfold.Core.Tests;

/// <summary>
/// The whole write path of a completion: <see cref="TaskCompletion"/> / <see cref="TaskTree"/> edits ->
/// <see cref="RowEdit.ToMutation"/> -> <see cref="MutationCapture.Prepare"/> -> <see cref="SnapshotSyncExtensions.Apply"/>.
/// </summary>
public class EditPipelineTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-24T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    static JsonObject Plain(string id, bool completed = false) => Obj(
        ("id", id), ("user_id", "owner"), ("title", id), ("completed", completed), ("completed_at", completed ? "2026-10-20T08:00:00Z" : null),
        ("completion_version", completed ? 3 : 2), ("task_generation", "11111111-1111-4111-8111-111111111111"), ("priority", 4),
        ("created_at", "2026-10-01T12:00:00Z"), ("is_recurring", false), ("comments", Arr()), ("labels", Arr()));

    static long V(JsonNode? n) => (long)Row.NumberOf(n)!.Value;

    static Snapshot Hold(params JsonObject[] rows) => new() { Tables = { ["tasks"] = rows.Select(r => r.Clone()).ToList() } };

    /// <summary>Runs edits through the queue pipeline and returns the prepared mutations (applied to <paramref name="snapshot"/>).</summary>
    static List<Mutation> Run(IEnumerable<RowEdit> edits, Snapshot snapshot)
    {
        var prepared = new List<Mutation>();
        foreach (var edit in edits)
        {
            var mutation = MutationCapture.Prepare(edit.ToMutation(), snapshot.Find("tasks", edit.RecordId));
            snapshot.Apply(mutation);
            prepared.Add(mutation);
        }
        return prepared;
    }

    [Fact]
    public void CompletingAPlainTaskCarriesAGenerationAndCompletionBaselineAndBumpsTheLocalRevision()
    {
        var task = Plain("t1"); var snapshot = Hold(task);
        var edits = TaskCompletion.Toggle(task, [task], Now, Utc);
        var patch = Assert.Single(Run(edits, snapshot));
        Assert.Equal(Mutation.Patch, patch.Method);
        Assert.Equal(new HashSet<string> { "completed", "completed_at" }, patch.Fields.Select(f => f.Key).ToHashSet());
        Assert.False(patch.InsertOnly);
        Assert.Equal(edits[0].Id, patch.Id);
        var baseline = patch.Baseline!;
        Assert.False(baseline["completed"]!.GetValue<bool>());
        Assert.Null(baseline["completed_at"]);
        Assert.Equal(2, V(baseline["completion_version"]));
        Assert.Equal("11111111-1111-4111-8111-111111111111", baseline["task_generation"]!.GetValue<string>());
        var row = snapshot.Find("tasks", "t1")!;
        Assert.True(row["completed"]!.GetValue<bool>());
        Assert.Equal(Civil.Stamp(Now), row["completed_at"]!.GetValue<string>());
        Assert.Equal(3, V(row["completion_version"]));
        Assert.Equal("11111111-1111-4111-8111-111111111111", row["task_generation"]!.GetValue<string>());
    }

    [Fact]
    public void ReopeningRestoresOpenStateAndAdvancesTheRevision()
    {
        var task = Plain("t1", completed: true); var snapshot = Hold(task);
        var patch = Assert.Single(Run(TaskCompletion.Toggle(task, [task], Now, Utc), snapshot));
        Assert.Equal(3, V(patch.Baseline!["completion_version"]));
        Assert.Equal("2026-10-20T08:00:00Z", patch.Baseline["completed_at"]!.GetValue<string>());
        var row = snapshot.Find("tasks", "t1")!;
        Assert.False(row["completed"]!.GetValue<bool>());
        Assert.Null(row["completed_at"]);
        Assert.Equal(4, V(row["completion_version"]));
    }

    [Fact]
    public void CompletingARecurringTaskInsertsOneDeterministicInsertOnlySuccessor()
    {
        var task = Plain("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
        task["due_date"] = "2026-10-24"; task["is_recurring"] = true;
        task["recurrence_pattern"] = Obj(("type", "daily"), ("interval", 1));
        var snapshot = Hold(task);
        var edits = TaskCompletion.Toggle(task, [task], Now, Utc);
        Assert.Equal(2, edits.Count);
        var again = TaskCompletion.Toggle(task, [task], Now.AddMinutes(1), Utc);
        Assert.Equal(edits[1].RecordId, again[1].RecordId);   // same occurrence, same id on every device

        var prepared = Run(edits, snapshot);
        var patch = prepared[0]; var post = prepared[1];
        Assert.Equal(Mutation.Patch, patch.Method); Assert.NotNull(patch.Baseline);
        Assert.Equal(Mutation.Post, post.Method); Assert.True(post.InsertOnly);
        Assert.Equal(edits[1].RecordId, post.RecordId);
        Assert.Equal(0, V(post.Fields["completion_version"]));
        Assert.False(string.IsNullOrEmpty(post.Fields["task_generation"]?.GetValue<string>()));
        Assert.Equal(2, snapshot.Rows("tasks").Count);
        var successor = snapshot.Find("tasks", post.RecordId)!;
        Assert.Equal("2026-10-25", successor["due_date"]!.GetValue<string>());
        Assert.False(successor["completed"]!.GetValue<bool>());
        Assert.True(snapshot.Find("tasks", task.Id())!["completed"]!.GetValue<bool>());

        // A retry of the insert-only write never overwrites the row that exists now.
        successor["title"] = "Edited elsewhere";
        snapshot.Apply(post);
        Assert.Equal("Edited elsewhere", snapshot.Find("tasks", post.RecordId)!["title"]!.GetValue<string>());
        Assert.Equal(2, snapshot.Rows("tasks").Count);
    }

    [Fact]
    public void CompletingAParentWithOpenSubtasksCompletesThemAllWithPatchBaselines()
    {
        var parent = Plain("parent");
        var a = Plain("a"); a["parent_id"] = "parent";
        var b = Plain("b"); b["parent_id"] = "parent";
        var done = Plain("c", completed: true); done["parent_id"] = "parent";
        var rows = new[] { parent, a, b, done };
        var snapshot = Hold(rows);
        var plan = TaskTree.PlanCompletion(parent, rows, Now, Utc)!;
        var prepared = Run(plan.Edits, snapshot);
        Assert.Equal(3, prepared.Count);
        Assert.All(prepared, m => { Assert.Equal(Mutation.Patch, m.Method); Assert.Equal(2, V(m.Baseline!["completion_version"])); Assert.NotNull(m.Baseline["task_generation"]); });
        foreach (var id in new[] { "parent", "a", "b" })
        {
            var row = snapshot.Find("tasks", id)!;
            Assert.True(row["completed"]!.GetValue<bool>()); Assert.Equal(3, V(row["completion_version"]));
            Assert.Equal(Civil.Stamp(Now), row["completed_at"]!.GetValue<string>());
        }
        // The already completed child is left alone.
        Assert.Equal(3, V(snapshot.Find("tasks", "c")!["completion_version"]));
        Assert.Equal("2026-10-20T08:00:00Z", snapshot.Find("tasks", "c")!["completed_at"]!.GetValue<string>());
    }
}
