using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.BulkEdit;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Data-safety checks: completing a mixed selection, re-clicking a lingering task, and capture / tray / quick add never losing typed text.</summary>
internal static class DataSafetySelfTests
{
    public static void Run()
    {
        Group("datasafety", Selection);
        Group("datasafety", Linger);
        Group("datasafety", Capture);
        Group("datasafety", Tray);
        Group("datasafety", QuickAdd);
        Group("datasafety", Attachments);
        Group("datasafety", TitleBaseline);
        Group("datasafety", CaptureHidden);
        Group("datasafety", LingerStep);
        Group("datasafety", PrefillInFlight);
        Group("datasafety", Guards);
        Group("datasafety", SelectionTree);
    }

    static List<JsonObject> Free(AppHost host, int count, params string[] except)
    {
        var rows = host.Rows("tasks");
        return rows.Where(t => !t.Bool("completed") && !t.Bool("is_recurring") && !t.Bool("is_heading") && t.Str("parent_id") is null
                && !rows.Any(k => k.Str("parent_id") == t.Id()) && !except.Contains(t.Id())).Take(count).ToList();
    }

    static JsonObject Now(AppHost host, JsonObject t) => host.Find("tasks", t.Id())!;

    static void Settle() { Until(() => !CompletionLinger.Any, 5000); Pump(); }

    static void Selection()
    {
        var host = Filled();
        var actions = TaskActions.Current;
        CompletionLinger.Clear();
        var two = Free(host, 3);
        var (a, b, c) = (two[0], two[1], two[2]);

        // One done, one open: Complete completes the open one and leaves the done one done, as ONE undo step.
        Wait(actions.ToggleAsync(a)); Settle();
        Check(Now(host, a).Bool("completed"), "the first task is done");
        actions.ClearHistory();
        Wait(actions.CompleteSelectionAsync([Now(host, a), Now(host, b)])); Settle();
        Check(Now(host, a).Bool("completed") && Now(host, b).Bool("completed"), "a mixed selection completes: the done task is NOT reopened");
        Check(actions.UndoLabel == ConfirmationText.Completed([b.StrOr("title")]), "the step names only the task that changed (" + actions.UndoLabel + ")");
        Wait(actions.UndoAsync()); Settle();
        Check(!Now(host, b).Bool("completed") && Now(host, a).Bool("completed"), "one Undo takes back the whole step");
        Check(!actions.CanUndo, "and it was a single step");
        Wait(actions.RedoAsync()); Settle();
        Check(Now(host, b).Bool("completed"), "Redo completes it again");

        // Everything done: reopen all, again as one step.
        actions.ClearHistory();
        Wait(actions.CompleteSelectionAsync([Now(host, a), Now(host, b)])); Settle();
        Check(!Now(host, a).Bool("completed") && !Now(host, b).Bool("completed"), "when all are done the command reopens all");
        Wait(actions.UndoAsync()); Settle();
        Check(Now(host, a).Bool("completed") && Now(host, b).Bool("completed") && !actions.CanUndo, "one Undo re-completes both");

        // The batch editor is one step too.
        actions.ClearHistory();
        var editor = new BatchEditor(host, [a.Id(), b.Id(), c.Id()], () => { });
        Wait(editor.ToggleAsync()); Settle();
        Check(Now(host, a).Bool("completed") && Now(host, b).Bool("completed") && Now(host, c).Bool("completed"), "the batch editor completes the open task and keeps the done ones");
        Wait(actions.UndoAsync()); Settle();
        Check(!Now(host, c).Bool("completed") && Now(host, a).Bool("completed") && !actions.CanUndo, "the batch editor's completion is one Undo step");

        // The right-click menu follows the same rule.
        actions.ClearHistory();
        var menu = TaskMenu.Build(host, [Now(host, a), Now(host, c)], Now(host, a), null, new TaskMenuOptions { Keys = "list" });
        var complete = menu.Items.OfType<MenuItem>().First(m => m.Header as string is "Complete" or "Mark as not done");
        Check(complete.Header as string == "Complete", "a mixed selection offers Complete, not Mark as not done");
        complete.Command!.Execute(null);
        Check(Until(() => Now(host, c).Bool("completed")), "the menu's Complete completes the open task");
        Settle();
        Check(Now(host, a).Bool("completed"), "and keeps the done one");

        // The menu re-reads the task when it opens.
        var d = Free(host, 1)[0];
        var control = new Border();
        var attached = TaskMenu.Attach(control, host, d);
        Check(TaskMenu.Refresh(attached).Items.OfType<MenuItem>().Any(m => m.Header as string == "Complete"), "an open task's menu offers Complete");
        Wait(actions.ToggleAsync(d)); Settle();
        var items = TaskMenu.Refresh(attached).Items.OfType<MenuItem>().Select(m => m.Header as string).ToList();
        Check(items.Contains("Mark as not done") && !items.Contains("Complete"), "after it was completed the same menu says Mark as not done");
    }

    static void Linger()
    {
        var host = Filled();
        var actions = TaskActions.Current;
        CompletionLinger.Clear();
        var was = CompletionLinger.LingerSeconds;
        CompletionLinger.LingerSeconds = 600;
        try
        {
            var open = Free(host, 3);
            var (a, b, c) = (open[0], open[1], open[2]);
            actions.ClearHistory();
            Wait(actions.ToggleAsync(a)); Pump();
            Wait(actions.ToggleAsync(b)); Pump();
            Check(CompletionLinger.IsLingering(a.Id()) && CompletionLinger.IsLingering(b.Id()), "both completed tasks linger");
            Wait(actions.ToggleAsync(Now(host, a))); Pump();
            Check(!Now(host, a).Bool("completed"), "re-clicking A reopens A");
            Check(Now(host, b).Bool("completed"), "and B stays done (a different task's completion was not undone)");
            Check(CompletionLinger.IsLingering(b.Id()), "B still lingers");

            // Undo of one task's step does not end another task's linger.
            Wait(actions.ToggleAsync(c)); Pump();
            Check(CompletionLinger.IsLingering(c.Id()) && CompletionLinger.IsLingering(b.Id()), "B and C linger");
            Wait(actions.UndoAsync()); Pump();
            Check(!Now(host, c).Bool("completed") && !CompletionLinger.IsLingering(c.Id()), "Undo reopens C and ends its linger");
            Check(CompletionLinger.IsLingering(b.Id()) && Now(host, b).Bool("completed"), "B keeps lingering");

            // Its own step on top is still undone as before (Redo is armed).
            actions.ClearHistory();
            Wait(actions.ToggleAsync(c)); Pump();
            Wait(actions.ToggleAsync(Now(host, c))); Pump();
            Check(!Now(host, c).Bool("completed") && actions.CanRedo, "re-clicking the newest completion undoes that step");
        }
        finally { CompletionLinger.LingerSeconds = was; CompletionLinger.Clear(); }
    }

    static Task Gate(TaskCompletionSource gate) => gate.Task;

    static void Capture()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var box = ws.FindControl<TextBox>("CaptureBox")!;
        try
        {
            // A line that throws is a failed line: the text comes back, nothing crashes.
            ws.NewTask(); Pump(4);
            TaskActions.AddHook = text => text.StartsWith("bad", StringComparison.Ordinal) ? throw new InvalidOperationException("boom") : System.Threading.Tasks.Task.CompletedTask;
            ws.CaptureComposer.State.Set(new JsonObject { ["priority"] = 2 });
            Type(box, "bad line\ngood line");
            Wait(ws.CommitCapture(false)); Pump();
            Check(Task(host, "good line") is not null, "the good line was added");
            Check((box.Text ?? "") == "bad line" && ws.FindControl<Border>("CaptureCard")!.IsVisible, "the failed line is back in the box and the card stays open (" + box.Text + ")");
            Check(!ws.CaptureComposer.State.IsEmpty, "its picked values are kept for it");
            Check(Task(host, "good line")!.Int("priority", 4) == 2, "the added line used the picked priority");

            // Text typed during a slow add is kept next to the restored failed line.
            var gate = new TaskCompletionSource();
            TaskActions.AddHook = async _ => { await Gate(gate); throw new InvalidOperationException("late failure"); };
            Type(box, "first");
            var commit = ws.CommitCapture(false);
            Check((box.Text ?? "") == "", "the box is cleared while it saves");
            Type(box, "typed meanwhile");
            gate.SetResult();
            Wait(commit); Pump();
            Check((box.Text ?? "") == "typed meanwhile\nfirst", "failed text is appended to what was typed meanwhile, never dropped (" + box.Text?.Replace("\n", "|") + ")");
            Press(window, Key.Escape); Pump();
            Check(ws.CaptureDraft("today") is not null || (box.Text ?? "") == "", "closing keeps it as a draft");
        }
        finally { TaskActions.AddHook = null; }
        Close(window);
    }

    static void Tray()
    {
        var host = Filled(Fixtures.AddPlanning);
        var flyout = TrayFlyout.ForPreview();
        flyout.Show(); Pump(6);
        var box = flyout.FindControl<TextBox>("AddBox")!;
        try
        {
            TaskActions.AddHook = _ => throw new InvalidOperationException("boom");
            box.Focus(); Type(box, "Tray lost");
            Press(flyout, Key.Enter); Pump();
            Check(Until(() => (box.Text ?? "") == "Tray lost"), "a tray add that fails puts the text back (" + box.Text + ")");
            Check(Task(host, "Tray lost") is null, "and added nothing");
        }
        finally { TaskActions.AddHook = null; }
        flyout.Close(); Pump();
    }

    static void QuickAdd()
    {
        var host = Filled(Fixtures.AddPlanning);
        var gate = new TaskCompletionSource();
        QuickAddWindow.ResetDrafts();
        try
        {
            // Closed while the add is in flight: no draft is left behind after it succeeds.
            QuickAddWindow.Open(); Pump(4);
            var window = QuickAddWindow.Current!;
            var box = window.FindControl<TextBox>("Box")!;
            TaskActions.AddHook = _ => Gate(gate);
            Type(box, "Slow task");
            Press(window, Key.Enter); Pump();
            window.Close(); Pump();
            Check(QuickAddWindow.Drafts.Contains("Slow task"), "closing during the add keeps the text as a draft for now");
            gate.SetResult();
            Check(Until(() => Task(host, "Slow task") is not null), "the add finishes");
            Pump();
            Check(!QuickAddWindow.Drafts.Contains("Slow task"), "and the draft is cleared, so the task is not offered again");
            QuickAddWindow.Open(); Pump(4);
            Check((QuickAddWindow.Current!.FindControl<TextBox>("Box")!.Text ?? "") == "", "the next quick add opens empty");
            Close(QuickAddWindow.Current);

            // Text typed while a keep-open add saves survives it.
            gate = new TaskCompletionSource();
            TaskActions.AddHook = _ => Gate(gate);
            QuickAddWindow.Open(); Pump(4);
            window = QuickAddWindow.Current!; box = window.FindControl<TextBox>("Box")!;
            Type(box, "Keep open one");
            Press(window, Key.Enter, KeyModifiers.Control); Pump();
            Type(box, "Next one");
            gate.SetResult();
            Check(Until(() => Task(host, "Keep open one") is not null), "the first task is added");
            Pump();
            Check((box.Text ?? "") == "Next one", "text typed during the add is kept (" + box.Text + ")");
            Close(window);
            TaskActions.AddHook = null;
            QuickAddWindow.ResetDrafts();

            // Open(title) on an open window never overwrites typed text without a trace.
            QuickAddWindow.Open(); Pump(4);
            window = QuickAddWindow.Current!; box = window.FindControl<TextBox>("Box")!;
            Type(box, "Half written thought");
            QuickAddWindow.Open("From a link"); Pump(4);
            Check((box.Text ?? "") == "From a link", "the prefill shows");
            Check(QuickAddWindow.Drafts.Contains("Half written thought"), "the overwritten text was saved as a draft");
            Close(window);
            QuickAddWindow.Open(); Pump(4);
            Check(QuickAddWindow.Current!.FindControl<TextBox>("Box")!.Text == "From a link" || QuickAddWindow.Drafts.Contains("Half written thought") || QuickAddWindow.Current.FindControl<TextBox>("Box")!.Text == "Half written thought", "neither text is lost");
            Close(QuickAddWindow.Current);
        }
        finally { TaskActions.AddHook = null; QuickAddWindow.ResetDrafts(); }
    }

    // ---- Attachments: every launch point checks the allow-list ----

    static void Attachments()
    {
        var wasSuppressed = Platform.ExternalOpen.Suppressed;
        var oldToast = Shell.Toast;
        var toasts = new List<string>();
        Platform.ExternalOpen.Suppressed = true;
        Platform.ExternalOpen.Requests.Clear();
        Shell.Toast = toasts.Add;
        try
        {
            var bytes = new byte[] { 1, 2, 3, 4 };
            JsonObject Data(string name) => new() { ["name"] = name, ["type"] = "application/octet-stream", ["url"] = "data:application/octet-stream;base64," + Convert.ToBase64String(bytes) };
            bool Launched(string name) => Platform.ExternalOpen.Requests.Any(r => r.EndsWith(name, StringComparison.OrdinalIgnoreCase));
            bool FolderShown() => Platform.ExternalOpen.Requests.Any(Directory.Exists);

            // A comment's data: attachment that is not an image goes through the same check.
            Wait(CommentImageSupport.OpenAsync(Data("run.exe")));
            Check(!Launched("run.exe"), "a data: attachment named run.exe is never launched");
            Check(FolderShown() && toasts.Any(t => t.Contains("not opened from here")), "its folder is shown instead, with a message (" + string.Join("|", toasts) + ")");
            Platform.ExternalOpen.Requests.Clear();
            Wait(CommentImageSupport.OpenAsync(Data("Setup.cmd.")));
            Check(!Launched("Setup.cmd.") && !Launched("Setup.cmd"), "a name with a trailing dot is not launched either");
            Platform.ExternalOpen.Requests.Clear();
            Wait(CommentImageSupport.OpenAsync(Data("notes.pdf")));
            Check(Launched("notes.pdf"), "a pdf is still opened in its default app");

            // The image preview's "Open in default app" and the team files panel use the same rule.
            Platform.ExternalOpen.Requests.Clear(); toasts.Clear();
            Wait(CommentImageSupport.OpenInDefaultAppAsync("picture.scr", bytes));
            Check(!Launched("picture.scr"), "Open in default app never launches a program saved under an image's name");
            Platform.ExternalOpen.Requests.Clear();
            Wait(AttachmentsPanelSeams.DefaultOpen("tool.bat", bytes));
            Check(!Launched("tool.bat"), "a team file named tool.bat is not launched");
            Check(FolderShown(), "its folder is shown");
            Platform.ExternalOpen.Requests.Clear();
            Wait(AttachmentsPanelSeams.DefaultOpen("plan.docx", bytes));
            Check(Launched("plan.docx"), "a team document opens");
            Platform.ExternalOpen.Requests.Clear();
            Wait(AttachmentsPanelSeams.DefaultOpen("bundle.zip", bytes));
            Check(Launched("bundle.zip"), "a zip is on the allow-list");
        }
        finally
        {
            foreach (var r in Platform.ExternalOpen.Requests.ToList())
            {
                try
                {
                    var dir = Directory.Exists(r) ? r : Path.GetDirectoryName(r);
                    if (dir is not null && (dir.Contains("Taskfold-files", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(dir).StartsWith("taskfold-attachment-", StringComparison.Ordinal))) Directory.Delete(dir, true);
                }
                catch (Exception) { }
            }
            Platform.ExternalOpen.Requests.Clear();
            Platform.ExternalOpen.Suppressed = wasSuppressed;
            Shell.Toast = oldToast;
        }
    }

    // ---- Title and notes: dirty means "different from what was loaded" ----

    static void TitleBaseline()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var row = ws.Model.Rows.OfType<Models.TaskLine>().First(r => r.Depth == 0);
        ws.OpenTask(row.Id, false); Pump(8);
        var view = ws.PopoverEditor!;
        string Stored() => host.Find("tasks", row.Id)!.StrOr("title");
        void Elsewhere(JsonObject fields) { TaskActions.Current.PatchAsync(host.Find("tasks", row.Id)!, fields, "Sync").GetAwaiter().GetResult(); Pump(6); }

        // Type a character and delete it: the box is as loaded again, so an outside change is taken and survives leaving the field.
        var original = Stored();
        view.TitleBox.Text = original + "x"; Pump(2);
        view.TitleBox.Text = original; Pump(2);
        Elsewhere(new JsonObject { ["title"] = "Changed elsewhere" });
        Check(view.TitleBox.Text == "Changed elsewhere", "type + delete, then an outside change: the box follows it (" + view.TitleBox.Text + ")");
        view.Flush(); Pump(4);
        Check(Stored() == "Changed elsewhere", "and leaving the field keeps the outside title (" + Stored() + ")");

        // A trailing space is saved trimmed, and the saved text is the new baseline: a later outside change is not refused or overwritten.
        view.TitleBox.Text = "Mine "; Pump(2);
        view.Flush(); Pump(6);
        Check(Stored() == "Mine", "the trailing space is trimmed on save (" + Stored() + ")");
        Elsewhere(new JsonObject { ["title"] = "Other" });
        Check(view.TitleBox.Text == "Other", "after a save, an outside change shows in the box (" + view.TitleBox.Text + ")");
        view.Flush(); Pump(4);
        Check(Stored() == "Other", "and is not overwritten by the old text on blur (" + Stored() + ")");

        // Still true while the user really types.
        view.TitleBox.Text = "Typed"; Pump(2);
        Elsewhere(new JsonObject { ["title"] = "Newer" });
        Check(view.TitleBox.Text == "Typed", "typed text still wins over an outside change");
        view.Flush(); Pump(4);
        Check(Stored() == "Typed", "and is saved");

        // Notes follow the same rule.
        var notes = host.Find("tasks", row.Id)!.StrOr("description");
        view.NotesBox.Text = notes + "z"; Pump(2);
        view.NotesBox.Text = notes; Pump(2);
        Elsewhere(new JsonObject { ["description"] = "Notes changed elsewhere" });
        Check(view.NotesBox.Text == "Notes changed elsewhere", "notes: type + delete, then an outside change: the box follows it (" + view.NotesBox.Text + ")");
        view.Flush(); Pump(4);
        Check(host.Find("tasks", row.Id)!.StrOr("description") == "Notes changed elsewhere", "notes: the outside text survives leaving the field");
        view.NotesBox.Text = "My notes"; Pump(2);
        view.Flush(); Pump(6);
        Elsewhere(new JsonObject { ["description"] = "More elsewhere" });
        Check(view.NotesBox.Text == "More elsewhere", "notes: after a save an outside change shows (" + view.NotesBox.Text + ")");
        view.Flush(); Pump(4);
        Check(host.Find("tasks", row.Id)!.StrOr("description") == "More elsewhere", "notes: and is not overwritten on blur");
        ws.ClosePopover(); Pump(4);
        Close(window);
    }

    // ---- Capture: a failed line goes back to the list it was typed in ----

    static void CaptureHidden()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var box = ws.FindControl<TextBox>("CaptureBox")!;
        try
        {
            ws.NewTask(); Pump(4);
            var gate = new TaskCompletionSource();
            TaskActions.AddHook = async _ => { await Gate(gate); throw new InvalidOperationException("late failure"); };
            Type(box, "Lost line");
            var commit = ws.CommitCapture(false);
            Press(window, Key.Escape); Pump();
            Check(!ws.FindControl<Border>("CaptureCard")!.IsVisible, "the card was closed while the add was in flight");
            gate.SetResult();
            Wait(commit); Pump();
            Check(ws.CaptureDraft("today") == "Lost line", "the failed line is kept as the draft of its list (" + ws.CaptureDraft("today") + ")");
            Check((box.Text ?? "") == "", "and is not parked in a hidden box");
            ws.NewTask(); Pump(4);
            Check((box.Text ?? "") == "Lost line", "opening the card again brings it back");
        }
        finally { TaskActions.AddHook = null; }
        Close(window);
    }

    // ---- Linger: the step belongs to the completion that recorded it ----

    static void LingerStep()
    {
        var host = Filled();
        var actions = TaskActions.Current;
        CompletionLinger.Clear();
        var was = CompletionLinger.LingerSeconds;
        CompletionLinger.LingerSeconds = 600;
        try
        {
            var open = Free(host, 2);
            var (a, b) = (open[0], open[1]);
            actions.ClearHistory();
            // Two completions started together: each keeps its own step.
            var first = actions.ToggleAsync(a);
            var second = actions.ToggleAsync(b);
            Wait(first); Wait(second); Pump();
            Check(Now(host, a).Bool("completed") && Now(host, b).Bool("completed"), "both are done");
            Wait(actions.ToggleAsync(Now(host, a))); Pump();
            Check(!Now(host, a).Bool("completed"), "re-clicking A reopens A");
            Check(Now(host, b).Bool("completed"), "and B stays done (A was not given B's step)");
        }
        finally { CompletionLinger.LingerSeconds = was; CompletionLinger.Clear(); }
    }

    // ---- Quick add: a prefill during a keep-open add leaves no duplicate draft ----

    static void PrefillInFlight()
    {
        var host = Filled(Fixtures.AddPlanning);
        var gate = new TaskCompletionSource();
        QuickAddWindow.ResetDrafts();
        try
        {
            TaskActions.AddHook = _ => Gate(gate);
            QuickAddWindow.Open(); Pump(4);
            var window = QuickAddWindow.Current!; var box = window.FindControl<TextBox>("Box")!;
            Type(box, "Keep open and prefill");
            Press(window, Key.Enter, KeyModifiers.Control); Pump();
            QuickAddWindow.Open("From a link"); Pump(4);
            gate.SetResult();
            Check(Until(() => Task(host, "Keep open and prefill") is not null), "the add finishes");
            Pump();
            Check(!QuickAddWindow.Drafts.Contains("Keep open and prefill"), "the text that was added is not left behind as a draft (" + string.Join("|", QuickAddWindow.Drafts) + ")");
            Close(window);
        }
        finally { TaskActions.AddHook = null; QuickAddWindow.ResetDrafts(); }
    }

    // ---- Handlers that cannot throw out of an async void ----

    static void Guards()
    {
        var reported = new List<string>();
        var threw = false;
        try { Wait(Platform.UiGuard.Run(() => throw new InvalidOperationException("boom"), "Test", reported.Add)); }
        catch (Exception) { threw = true; }
        Check(!threw, "a handler's failure never escapes the guard");
        Check(reported.Count == 1 && reported[0].Length > 0, "the failure is reported to the user (" + string.Join("|", reported) + ")");
        reported.Clear();
        Wait(Platform.UiGuard.Run(() => System.Threading.Tasks.Task.CompletedTask, "Test", reported.Add));
        Check(reported.Count == 0, "nothing is reported when it works");
    }

    // ---- Selection: a subtask picked together with its parent is completed once ----

    static JsonObject AddRow(TaskActions actions, string title, JsonObject defaults)
    {
        var add = actions.AddAsync(title, defaults);
        Wait(add);
        return add.Result!;
    }

    static void SelectionTree()
    {
        var host = Filled();
        var actions = TaskActions.Current;
        CompletionLinger.Clear();
        var seen = new List<Mutation>();
        void Record(IReadOnlyList<Mutation> m) => seen.AddRange(m);
        var today = Wire.Day(host.Today);
        var parent = AddRow(actions, "Tree parent", new JsonObject { ["due_date"] = today });
        var child = AddRow(actions, "Tree child", new JsonObject { ["parent_id"] = parent.Id() });
        var repeating = AddRow(actions, "Tree repeating child", new JsonObject
        {
            ["parent_id"] = parent.Id(), ["due_date"] = today, ["is_recurring"] = true,
            ["recurrence_pattern"] = new JsonObject { ["type"] = "daily", ["interval"] = 1 },
        });
        Check(Now(host, repeating).Bool("is_recurring"), "the repeating subtask exists");
        actions.ClearHistory();
        TaskActions.Sent += Record;
        try { Wait(actions.CompleteSelectionAsync([Now(host, child), Now(host, repeating), Now(host, parent)])); Settle(); }
        finally { TaskActions.Sent -= Record; }
        Check(Now(host, parent).Bool("completed") && Now(host, child).Bool("completed") && Now(host, repeating).Bool("completed"), "parent and both subtasks are done");
        foreach (var task in new[] { child, repeating })
            Check(seen.Count(m => m.Table == "tasks" && m.Method == Mutation.Patch && m.RecordId == task.Id()) == 1, task.StrOr("title") + " is changed once, not twice");
        Check(host.Rows("tasks").Count(t => t.StrOr("recurrence_parent_id") == repeating.Id()) == 0, "the covered repeating subtask got no next occurrence of its own");
        Wait(actions.UndoAsync()); Settle();
        Check(!Now(host, parent).Bool("completed") && !Now(host, child).Bool("completed") && !Now(host, repeating).Bool("completed") && !actions.CanUndo, "one Undo takes the whole step back");

        // Parent first gives the same result.
        actions.ClearHistory(); seen.Clear();
        TaskActions.Sent += Record;
        try { Wait(actions.CompleteSelectionAsync([Now(host, parent), Now(host, child)])); Settle(); }
        finally { TaskActions.Sent -= Record; }
        Check(Now(host, parent).Bool("completed") && Now(host, child).Bool("completed"), "parent first: both done");
        Check(seen.Count(m => m.Table == "tasks" && m.Method == Mutation.Patch && m.RecordId == child.Id()) == 1, "parent first: the subtask is changed once");
    }
}
