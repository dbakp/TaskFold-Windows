using System.Text.Json.Nodes;
using Taskfold.Core;
using static Taskfold.Core.Tests.TT;

namespace Taskfold.Core.Tests;

/// <summary>
/// Pure parts of TaskDeletionTests.swift, adapted to <see cref="TaskTree.Inverse"/> where Swift uses EditHistory. Not ported:
/// the Snapshot/SyncConflict resolution tests and the Backend transport test.
/// </summary>
public class TaskDeletionTests
{
    static JsonObject Task(string title = "Next occurrence") => Obj(("id", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa"), ("user_id", "owner"), ("title", title), ("comments", Arr()));

    [Fact]
    public void UndoOfCreationCarriesOriginalWholeTaskAndRestoreIsCreateOnly()
    {
        var original = Task(); var create = RowEdit.Insert(original);
        var undo = TaskTree.Inverse([create], []).First();
        Assert.Equal("DELETE", undo.Method); SameRow(original, undo.Baseline!);
        var restore = TaskTree.Inverse([undo], [original]).First();
        Assert.Equal("POST", restore.Method); Assert.True(restore.InsertOnly);
        SameRow(original, restore.Fields);
    }

    [Fact]
    public void IndependentCompletionsHaveDifferentCreationProvenanceWithSameOccurrenceId()
    {
        var source = Task(); source["due_date"] = "2026-10-24"; source["is_recurring"] = true;
        source["recurrence_pattern"] = Obj(("type", "daily")); source["source_metadata"] = Obj(("future", 2));
        var now = DateTimeOffset.Parse("2026-10-24T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var a = TaskCompletion.Complete(source, [source], now, TimeZoneInfo.Utc); var b = TaskCompletion.Complete(source, [source], now, TimeZoneInfo.Utc);
        Assert.Equal(a[1].RecordId, b[1].RecordId);
        Assert.False(Row.Eq(a[1].Fields["source_metadata"], b[1].Fields["source_metadata"]));
        var metadata = a[1].Fields["source_metadata"]!.AsObject();
        SameNode(Num(2), metadata["future"]);
        Assert.Equal(a[0].Id.ToLowerInvariant(), metadata["taskfold_recurrence_v1"]!["action_id"]!.GetValue<string>());
        var undo = TaskTree.Inverse(a, [source]);
        SameNode(a[1].Fields["source_metadata"], undo.First().Baseline!["source_metadata"]);
    }
}
