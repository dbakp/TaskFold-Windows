using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// One undoable action. <see cref="Undo"/> reverses it and <see cref="Redo"/> re-applies it (planned edits); a shared-task action carries
/// <see cref="Team"/> headers instead (reversing those again reverses the reversal, so the same headers serve both directions).
/// </summary>
public sealed record HistoryStep(IReadOnlyList<RowEdit> Undo, IReadOnlyList<RowEdit> Redo, IReadOnlyList<Mutation>? Team = null)
{
    public bool IsTeam => Team is { Count: > 0 };


    /// <summary>
    /// Rebuilds planned edits against the rows as they are now (a sync may have changed them since the step was recorded): patches and deletes get
    /// fresh baselines, every write a fresh action id so a replay is never mistaken for the original.
    /// </summary>
    public static List<RowEdit> Rebuild(IEnumerable<RowEdit> edits, Func<string, string, JsonObject?> find)
    {
        var result = new List<RowEdit>();
        foreach (var e in edits)
        {
            RowEdit copy;
            var now = e.Method is Mutation.Patch or Mutation.Delete ? find(e.Table, e.RecordId) : null;
            if (e.Method == Mutation.Patch && now is not null) copy = RowEdit.Patch(now, e.Fields.Clone());
            else if (e.Method == Mutation.Delete && now is not null) copy = RowEdit.Delete(now);
            else if (e.Method == Mutation.Post) copy = RowEdit.Insert((e.After ?? e.Fields).Clone());
            else { result.Add(e); continue; }
            copy.Table = e.Table;
            result.Add(copy);
        }
        return result;
    }
}

/// <summary>
/// The undo and redo stacks (the Mac's <c>undoStack</c>/<c>redoStack</c>): a new edit is pushed on the undo side and clears redo, undoing moves the
/// entry to the redo side, redoing moves it back. Capped at <see cref="Capacity"/> entries, oldest dropped first.
/// </summary>
public sealed class EditHistory<T>
{
    public const int Capacity = 30;

    readonly List<(string Label, T Value)> _undo = [];
    readonly List<(string Label, T Value)> _redo = [];

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? UndoLabel => _undo.Count > 0 ? _undo[^1].Label : null;
    public string? RedoLabel => _redo.Count > 0 ? _redo[^1].Label : null;
    public int UndoCount => _undo.Count;
    public int RedoCount => _redo.Count;

    /// <summary>A new edit was made: it becomes the next Undo and anything that could have been redone is gone.</summary>
    public void Record(string label, T value)
    {
        _undo.Add((label, value));
        if (_undo.Count > Capacity) _undo.RemoveAt(0);
        _redo.Clear();
    }

    /// <summary>An edit that cannot be undone was made: older redo entries no longer apply.</summary>
    public void ClearRedo() => _redo.Clear();

    public void Clear() { _undo.Clear(); _redo.Clear(); }

    /// <summary>The newest undo entry without taking it (false when there is none).</summary>
    public bool TryPeekUndo(out T value)
    {
        if (_undo.Count == 0) { value = default!; return false; }
        value = _undo[^1].Value;
        return true;
    }

    /// <summary>Takes the newest undo entry. Follow with <see cref="CompleteUndo"/> when it was applied, or <see cref="RestoreUndo"/> when it was not.</summary>
    public bool TryBeginUndo(out string label, out T value) => Pop(_undo, out label, out value);
    public void CompleteUndo(string label, T redoValue) => Push(_redo, label, redoValue);
    public void RestoreUndo(string label, T value) => Push(_undo, label, value);

    public bool TryBeginRedo(out string label, out T value) => Pop(_redo, out label, out value);
    public void CompleteRedo(string label, T undoValue) => Push(_undo, label, undoValue);
    public void RestoreRedo(string label, T value) => Push(_redo, label, value);

    static bool Pop(List<(string Label, T Value)> stack, out string label, out T value)
    {
        if (stack.Count == 0) { label = ""; value = default!; return false; }
        (label, value) = stack[^1];
        stack.RemoveAt(stack.Count - 1);
        return true;
    }

    static void Push(List<(string Label, T Value)> stack, string label, T value)
    {
        stack.Add((label, value));
        if (stack.Count > Capacity) stack.RemoveAt(0);
    }
}
