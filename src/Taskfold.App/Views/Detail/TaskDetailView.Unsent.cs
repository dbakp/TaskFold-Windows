using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// Data safety of the editor: what is typed and not yet saved is kept on this device (<see cref="UnsentKeeper"/>) until the save is confirmed, and
/// every open editor (the pop-up, the expanded view, task windows) can be flushed together before the app quits.
/// </summary>
public sealed partial class TaskDetailView
{
    static readonly List<TaskDetailView> Live = [];

    // Checkpoints a second after typing stops (the title and notes also have their own, faster save timer).
    readonly DispatcherTimer _draftTimer = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    bool _draftRestored;

    void StartUnsentKeeping()
    {
        _draftTimer.Tick += (_, _) => { _draftTimer.Stop(); Checkpoint(); };
        void Typed() { if (!_syncing) { _draftTimer.Stop(); _draftTimer.Start(); } }
        _title.TextChanged += (_, _) => Typed();
        _notes.TextChanged += (_, _) => Typed();
        _commentBox.TextChanged += (_, _) => Typed();
        _convBox.TextChanged += (_, _) => Typed();
        AttachedToVisualTree += (_, _) => { if (!Live.Contains(this)) Live.Add(this); Dispatcher.UIThread.Post(RestoreCommentDraft); };
        DetachedFromVisualTree += (_, _) => { _draftTimer.Stop(); Live.Remove(this); Checkpoint(); };
    }

    /// <summary>
    /// Writes every pending title, notes and field edit of every open editor (the pop-up, the expanded view, task windows) now. Used before the app
    /// quits, when the window hides, and when the session ends: nothing waits for the field to lose focus.
    /// </summary>
    public static void FlushAll()
    {
        foreach (var view in Live.ToArray())
        {
            try
            {
                view.Flush();
                if (view._waitingBox.IsKeyboardFocusWithin) view.SaveWaiting();   // only a box being typed in: an untouched one would clear the stored value
            }
            catch (Exception) { /* one editor failing must not stop the others */ }
        }
    }

    /// <summary>Re-reads every open editor against the saved rows: a copy whose save landed is dropped, text still pending (and an unsent comment) is kept.</summary>
    public static void CheckpointAll()
    {
        foreach (var view in Live.ToArray())
            try { view.Checkpoint(); } catch (Exception) { }
    }

    /// <summary>The text of the unsent comment, from whichever comment box holds one (a comment being edited is not a new comment).</summary>
    string? UnsentComment()
    {
        if (!string.IsNullOrWhiteSpace(_commentBox.Text)) return _commentBox.Text;
        if (_convEditing is null && !string.IsNullOrWhiteSpace(_convBox.Text)) return _convBox.Text;
        return null;
    }

    /// <summary>Keeps (or drops) the copy of what is typed and not yet saved, judged against the task as it is saved now.</summary>
    internal void Checkpoint()
    {
        if (Task is not { } task || TeamReadOnly || Host.Mode == AccountMode.SignedOut) return;
        var stored = task.StrOr("title");
        var title = _title.Text ?? "";
        var typedTitle = (_titleDirty || title != _titleBaseline) && title.Trim().Length > 0 && title.Trim() != stored.Trim();
        var notes = _notes.Text ?? "";
        var typedNotes = (_notesDirty || notes != _notesBaseline) && notes != task.StrOr("description");
        var edit = new UnsentEdit(_id, stored, typedTitle ? title : null, typedNotes ? notes : null, UnsentComment(), DateTimeOffset.UtcNow);
        if (edit.IsEmpty) UnsentKeeper.Clear(Host, _id); else UnsentKeeper.Keep(Host, edit);
    }

    /// <summary>
    /// Saves the typed title and notes, keeping a copy until the save is confirmed. When the save is refused the copy stays and the person is told where it is.
    /// </summary>
    async Task SaveTypedAsync(JsonObject task, JsonObject fields)
    {
        var comment = UnsentComment();
        UnsentKeeper.Keep(Host, new UnsentEdit(_id, task.StrOr("title"), fields["title"]?.GetValue<string>(), fields["description"]?.GetValue<string>(), comment, DateTimeOffset.UtcNow));
        var saved = false;
        try { saved = await Actions.RunAsync([RowEdit.Patch(task, fields)]); }
        catch (Exception) { /* reported below */ }
        if (saved) Checkpoint();
        else Shell.Toast?.Invoke("Your edit could not be saved. A copy is kept under Back up and restore, Unsent task edits.");
    }

    /// <summary>An unsent comment kept from an earlier session comes back into the empty comment box when the task opens again.</summary>
    void RestoreCommentDraft()
    {
        if (_draftRestored || Host.Mode == AccountMode.SignedOut) return;
        _draftRestored = true;
        try
        {
            if (UnsentKeeper.Vault(Host)?.UnsentFor(_id) is not { Comment: { } comment } || string.IsNullOrWhiteSpace(comment)) return;
            var box = SharedTask ? _convBox : _commentBox;
            if (!string.IsNullOrEmpty(box.Text)) return;
            box.Text = comment;
        }
        catch (Exception) { /* a draft that cannot be read is listed under Back up and restore */ }
    }
}
