using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Logic;

public class EditHistoryTests
{
    [Fact]
    public void Undo_moves_the_entry_to_redo_and_redo_moves_it_back()
    {
        var h = new EditHistory<int>();
        h.Record("a", 1); h.Record("b", 2);
        Assert.True(h.CanUndo); Assert.False(h.CanRedo); Assert.Equal("b", h.UndoLabel);

        Assert.True(h.TryBeginUndo(out var label, out var value));
        Assert.Equal(("b", 2), (label, value));
        h.CompleteUndo(label, value);
        Assert.Equal("a", h.UndoLabel); Assert.Equal("b", h.RedoLabel); Assert.True(h.CanRedo);

        Assert.True(h.TryBeginRedo(out label, out value));
        h.CompleteRedo(label, value);
        Assert.Equal("b", h.UndoLabel); Assert.False(h.CanRedo);
    }

    [Fact]
    public void A_new_edit_clears_redo()
    {
        var h = new EditHistory<int>();
        h.Record("a", 1);
        h.TryBeginUndo(out var l, out var v); h.CompleteUndo(l, v);
        Assert.True(h.CanRedo);
        h.Record("c", 3);
        Assert.False(h.CanRedo);
    }

    [Fact]
    public void A_failed_step_puts_the_entry_back()
    {
        var h = new EditHistory<int>();
        h.Record("a", 1);
        h.TryBeginUndo(out var l, out var v);
        Assert.False(h.CanUndo);
        h.RestoreUndo(l, v);
        Assert.Equal("a", h.UndoLabel); Assert.False(h.CanRedo);

        h.TryBeginUndo(out l, out v); h.CompleteUndo(l, v);
        h.TryBeginRedo(out l, out v);
        h.RestoreRedo(l, v);
        Assert.Equal("a", h.RedoLabel); Assert.False(h.CanUndo);
    }

    [Fact]
    public void Empty_stacks_give_nothing_and_clear_empties_both()
    {
        var h = new EditHistory<string>();
        Assert.False(h.TryBeginUndo(out _, out _)); Assert.False(h.TryBeginRedo(out _, out _));
        h.Record("a", "x"); h.TryBeginUndo(out var l, out var v); h.CompleteUndo(l, v); h.Record("b", "y");
        h.TryBeginUndo(out l, out v); h.CompleteUndo(l, v);
        h.Clear();
        Assert.False(h.CanUndo); Assert.False(h.CanRedo);
    }

    [Fact]
    public void ClearRedo_keeps_undo()
    {
        var h = new EditHistory<int>();
        h.Record("a", 1); h.Record("b", 2);
        h.TryBeginUndo(out var l, out var v); h.CompleteUndo(l, v);
        h.ClearRedo();
        Assert.False(h.CanRedo); Assert.Equal("a", h.UndoLabel);
    }

    [Fact]
    public void The_undo_stack_holds_thirty_entries()
    {
        var h = new EditHistory<int>();
        for (var i = 0; i < 40; i++) h.Record("e" + i, i);
        Assert.Equal(EditHistory<int>.Capacity, h.UndoCount);
        h.TryBeginUndo(out _, out var newest);
        Assert.Equal(39, newest);
    }

    static JsonObject Task(string id, string title) => new() { ["id"] = id, ["title"] = title, ["task_generation"] = 1 };

    [Fact]
    public void Rebuild_patches_against_the_current_row_with_fresh_ids()
    {
        var old = Task("t1", "Old");
        var edit = RowEdit.Patch(old, new JsonObject { ["title"] = "New" });
        var now = Task("t1", "Changed by sync"); now["task_generation"] = 2;

        var rebuilt = HistoryStep.Rebuild([edit], (_, _) => now).Single();

        Assert.NotEqual(edit.Id, rebuilt.Id);
        Assert.Equal("New", rebuilt.Fields["title"]!.GetValue<string>());
        Assert.Equal(2, rebuilt.Baseline!["task_generation"]!.GetValue<int>());
        Assert.Equal("Changed by sync", rebuilt.Before!["title"]!.GetValue<string>());
    }

    [Fact]
    public void Rebuild_deletes_with_the_current_row_and_inserts_with_a_new_id()
    {
        var row = Task("t1", "Gone");
        var delete = RowEdit.Delete(row);
        var current = Task("t1", "Edited"); 
        var rebuilt = HistoryStep.Rebuild([delete], (_, _) => current).Single();
        Assert.Equal(Mutation.Delete, rebuilt.Method);
        Assert.Equal("Edited", rebuilt.Before!["title"]!.GetValue<string>());
        Assert.NotEqual(delete.Id, rebuilt.Id);

        var insert = RowEdit.Insert(row);
        var again = HistoryStep.Rebuild([insert], (_, _) => null).Single();
        Assert.Equal(Mutation.Post, again.Method);
        Assert.Equal("t1", again.RecordId);
        Assert.NotEqual(insert.Id, again.Id);
    }

    [Fact]
    public void Rebuild_keeps_an_edit_whose_row_is_gone()
    {
        var edit = RowEdit.Patch(Task("t1", "x"), new JsonObject { ["title"] = "y" });
        Assert.Same(edit, HistoryStep.Rebuild([edit], (_, _) => null).Single());
    }
}
