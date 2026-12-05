using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.TT;

namespace Taskfold.Core.Tests;

/// <summary>
/// Pure parts of TaskGenerationTests.swift. Not ported: the reminder, widget, backup and Snapshot.mergeRemote/SyncConflict
/// assertions (DueReminder, WidgetCompletion, WorkspaceBackup and the sync types do not exist in the C# core).
/// </summary>
public class TaskGenerationTests
{
    const string Owner = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";

    static JsonObject Task()
    {
        var row = NewTask(Owner);
        row["id"] = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
        row["title"] = "A restored task"; row["due_date"] = "2026-10-25";
        row["due_time"] = "09:00"; row["time_zone"] = "Europe/Copenhagen";
        return row;
    }

    [Fact]
    public void RestoredSameIdGetsAFreshGeneration()
    {
        var old = Task();
        var post = new RowEdit { RecordId = old.Id(), Method = "POST", Fields = old.Clone() };
        var restored = TaskGenerationRules.Restoring(post, null).Fields;
        Assert.Equal(old.Id(), restored.Id()); Assert.False(Row.Eq(old["task_generation"], restored["task_generation"]));
        SameNode(Num(0), restored["completion_version"]);
        Assert.True(TaskGenerationRules.Restoring(post, null).InsertOnly);
        // An existing row keeps its identity.
        Assert.Same(post, TaskGenerationRules.Restoring(post, old));
    }

    [Fact]
    public void BackupStyleEditOfAnExistingTaskCapturesItsGeneration()
    {
        var current = Task(); current["title"] = "Newer title";
        var edit = Patch(current.Id(), Obj(("title", "From backup")));
        var captured = CompletionRevision.Capturing(edit, current);
        SameNode(current["task_generation"], captured.Baseline!["task_generation"]);
    }

    [Fact]
    public void OldQueuedEditAndDeleteDoNotOverlayRecreatedRemoteWork()
    {
        var old = Task(); var remote = Task(); remote["title"] = "Work from the other device";
        remote["task_generation"] = Guid.NewGuid().ToString();
        var edit = CompletionRevision.Capturing(Patch(old.Id(), Obj(("title", "Offline old title"))), old);
        var deletion = RowEdit.Delete(old);
        Assert.False(TaskGenerationRules.PermitsLocalAction(edit, remote));
        Assert.False(TaskGenerationRules.PermitsLocalAction(deletion, remote));
        Assert.True(TaskGenerationRules.PermitsLocalAction(edit, old));
    }

    [Fact]
    public void NewCreationIdentitySurvivesQueueRetryAndImmutableEdits()
    {
        var fields = Task(); fields.Remove("task_generation");
        var raw = new RowEdit { RecordId = fields.Id(), Method = "POST", Fields = fields };
        var captured = CompletionRevision.Capturing(raw, null);
        var again = CompletionRevision.Capturing(raw, null);
        SameRow(captured.Fields, again.Fields);
        SameNode(Row.Str(raw.Id.ToLowerInvariant()), captured.Fields["task_generation"]);
        var queued = Mutation.FromJson(captured.ToMutation().ToJson());
        SameRow(captured.Fields, queued.Fields); Assert.True(queued.InsertOnly);
        var row = queued.Fields.Clone();
        var edited = CompletionRevision.Applying(Obj(("task_generation", Guid.NewGuid().ToString()), ("title", "Rename")), row);
        SameNode(row["task_generation"], edited["task_generation"]);
    }
}
