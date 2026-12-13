using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.BulkEdit;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Keyboard routing (function keys, typing versus shortcuts), the capture card (drafts, double adds, scroll), selection and the batch editor.</summary>
internal static class KeyboardSelfTests
{
    public static void Run()
    {
        Group("keyboard routing", Routing);
        Group("capture", Capture);
        Group("selection", Selection);
        Group("batch editor", Batch);
    }

    static WorkspaceView Workspace(MainWindow window) => First<WorkspaceView>(window)!;
    static ListBox List(WorkspaceView ws) => ws.FindControl<ListBox>("TaskList")!;
    static TextBox Box(WorkspaceView ws) => ws.FindControl<TextBox>("CaptureBox")!;
    static System.Collections.Generic.List<TaskLine> Chosen(WorkspaceView ws) => List(ws).SelectedItems!.OfType<TaskLine>().ToList();

    static void Choose(WorkspaceView ws, params string[] ids)
    {
        var list = List(ws);
        list.SelectedItems!.Clear();
        foreach (var row in ws.Model.Rows.OfType<TaskLine>().Where(r => ids.Contains(r.Id))) list.SelectedItems.Add(row);
        Pump();
        if (list.SelectedItems.OfType<object>().FirstOrDefault() is { } first && list.ContainerFromItem(first) is { } c) c.Focus();
        Pump();
    }

    static void Routing()
    {
        var host = Filled();
        var window = Main(host, "all");
        var ws = Workspace(window);
        var rows = ws.Model.Rows.OfType<TaskLine>().Where(r => !r.Completed && r.Depth == 0).Take(3).ToList();

        // F1 and F2 reach their commands (no modifier).
        var help = Shell.Commands.First(c => c.Id == "help.help");
        var helpRuns = 0;
        Shell.Commands[Shell.Commands.IndexOf(help)] = help with { Run = () => helpRuns++ };
        Press(window, Key.F1);
        Check(helpRuns == 1, "F1 runs Help (it used to be dropped before the shortcuts were looked at)");
        Shell.Commands[Shell.Commands.FindIndex(c => c.Id == "help.help")] = help;

        Choose(ws, rows[0].Id);
        Press(window, Key.F2);
        Check(Until(() => ws.PopoverIsOpen && ws.OpenTaskId == rows[0].Id), "F2 with a task selected opens its card");
        Check(window.FocusManager?.GetFocusedElement() is TextBox title && ws.PopoverCard!.IsVisualAncestorOf(title), "and puts the caret in the title");
        Press(window, Key.Escape);
        Check(!ws.PopoverIsOpen, "(closed)");

        // Typing wins over the app-level undo.
        Choose(ws, rows[1].Id);
        Press(window, Key.Space);
        var done = host.Find("tasks", rows[1].Id)!.Bool("completed");
        Check(done && TaskActions.Current.CanUndo, "(a change that can be undone)");
        ws.NewTask(); Pump();
        var box = Box(ws);
        Check(Until(() => window.FocusManager?.GetFocusedElement() == box), "the capture box has the keyboard");
        Type(box, "typing here");
        Press(window, Key.Z, KeyModifiers.Control);
        Check(host.Find("tasks", rows[1].Id)!.Bool("completed"), "Ctrl+Z in the capture box does not undo the last task change");
        Press(window, Key.Y, KeyModifiers.Control);
        Press(window, Key.Z, KeyModifiers.Control | KeyModifiers.Shift);
        Check(host.Find("tasks", rows[1].Id)!.Bool("completed"), "nor do Ctrl+Y or Ctrl+Shift+Z there");
        Press(window, Key.Escape);
        ws.Focus(); Pump();
        Press(window, Key.Z, KeyModifiers.Control);
        Check(!host.Find("tasks", rows[1].Id)!.Bool("completed"), "Ctrl+Z in the list still undoes it");

        // A box that takes several lines keeps Ctrl+Enter (the comment composer sends with it) instead of "Complete task".
        Choose(ws, rows[2].Id);
        Press(window, Key.Enter);
        Check(Until(() => ws.PopoverIsOpen), "(card open)");
        var notes = ws.PopoverCard is { } card ? card.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.AcceptsReturn && t.IsEffectivelyVisible) : null;
        if (notes is null) Check(false, "the card has a multi-line box");
        else
        {
            notes.Focus(); Pump();
            Press(window, Key.Enter, KeyModifiers.Control);
            Check(!host.Find("tasks", rows[2].Id)!.Bool("completed"), "Ctrl+Enter in a multi-line box does not complete the task");
        }
        ws.ClosePopover(); Pump();
        Close(window);
    }

    static void Capture()
    {
        var host = Filled();
        var window = Main(host, "inbox");
        var ws = Workspace(window);
        var key = ws.Model.Section.Key;

        // Esc keeps what was typed; it comes back with "Draft restored" and a Clear link.
        ws.NewTask(); Pump();
        Type(Box(ws), "Call the dentist");
        Press(window, Key.Escape);
        Check(!ws.FindControl<Border>("CaptureCard")!.IsVisible && ws.CaptureDraft(key) == "Call the dentist", "Esc closes the capture and keeps the text as the draft");
        ws.NewTask(); Pump();
        Check(Box(ws).Text == "Call the dentist" && ws.FindControl<Button>("CaptureClear")!.IsVisible && ws.FindControl<TextBlock>("CaptureHint")!.Text!.StartsWith("Draft restored", StringComparison.Ordinal), "reopening restores it with the Draft restored hint and Clear");

        // Another section keeps the draft of this one; coming back restores it.
        ws.Model.Navigate(ShellSection.Of(TaskScope.Today)); Pump();
        Check(ws.CaptureDraft(key) == "Call the dentist" && !ws.FindControl<Border>("CaptureCard")!.IsVisible, "navigating away keeps the draft of the list it was typed in");
        ws.NewTask(); Pump();
        Check((Box(ws).Text ?? "") == "", "another list does not get it");
        ws.Model.Navigate(ShellSection.Of(TaskScope.Inbox)); Pump();
        ws.NewTask(); Pump();
        Check(Box(ws).Text == "Call the dentist", "back in the first list the draft is there");

        // Clear drops it.
        Click(ws.FindControl<Button>("CaptureClear")!);
        Check((Box(ws).Text ?? "") == "" && ws.CaptureDraft(key) is null, "Clear drops the draft");

        // A quick second Enter does not add the task twice.
        var before = host.Rows("tasks").Count(t => t.StrOr("title") == "Water the ferns");
        Type(Box(ws), "Water the ferns");
        var first = ws.CommitCapture(true);
        var second = ws.CommitCapture(true);
        Wait(first); Wait(second); Pump();
        Check(host.Rows("tasks").Count(t => t.StrOr("title") == "Water the ferns") == before + 1, "two quick Enters add the task once");
        Check((Box(ws).Text ?? "") == "" && ws.CaptureDraft(key) is null, "the box is empty and no draft is left");

        // Adding with the button leaves no draft; Cancel drops the text.
        Type(Box(ws), "Never mind this");
        Click(ButtonNamed(ws, "Cancel")!);
        Check(ws.CaptureDraft(key) is null, "Cancel throws the text away");

        Close(window);

        // The list keeps its place when capture opens.
        window = Main(Filled(), "all");
        ws = Workspace(window);
        window.Height = 300; Pump(6);
        var scroll = ws.FindControl<ScrollViewer>("ListScroll")!;
        var max = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        Check(max > 30, "the list scrolls in a short window (" + max + ")");
        if (max > 30)
        {
            scroll.Offset = new Vector(0, 6); Pump();
            ws.NewTask(); Pump(6);
            Check(Math.Abs(scroll.Offset.Y - 6) < 1, "New task does not jump to the top when the card is in view (offset " + scroll.Offset.Y + ")");
            Press(window, Key.Escape);
            scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height); Pump();
            var low = scroll.Offset.Y;
            ws.NewTask(); Pump(6);
            Check(scroll.Offset.Y < low, "from the bottom the card is brought into view (" + low + " to " + scroll.Offset.Y + ")");
            Press(window, Key.Escape);
        }
        Close(window);

        // A double-click on a day header opens capture and leaves the header as it was.
        var host2 = Filled();
        var window2 = Main(host2, "upcoming");
        var ws2 = Workspace(window2);
        var header = ws2.Model.Rows.OfType<HeaderRow>().FirstOrDefault(h => h.Day is not null);
        if (header is null) Check(false, "Upcoming has a day header");
        else
        {
            var collapsed = ws2.Model.CollapsedHeaders.Contains("list:" + header.Id);
            ws2.PressHeader(header, 1); Pump();
            Check(ws2.Model.CollapsedHeaders.Contains("list:" + header.Id) != collapsed, "a single click on a header collapses or expands it");
            ws2.PressHeader(header, 2); Pump();
            Check(ws2.Model.CollapsedHeaders.Contains("list:" + header.Id) == collapsed && ws2.FindControl<Border>("CaptureCard")!.IsVisible, "a double-click opens capture and the header is as it was");
        }

        // The message strip waits while the pointer is on it.
        Shell.Toast?.Invoke("Saved"); Pump();
        var strip = ws2.FindControl<Border>("Strip")!;
        Check(strip.IsVisible && ws2.StripTimer.IsEnabled, "the strip is up with its timer running");
        var at = strip.TranslatePoint(new Point(8, 8), window2)!.Value;
        window2.MouseMove(at); Pump();
        Check(!ws2.StripTimer.IsEnabled, "it stops counting down while the pointer is on it");
        window2.MouseMove(new Point(at.X, 4)); Pump();
        Check(ws2.StripTimer.IsEnabled, "and counts again once the pointer leaves");
        Close(window2);
    }

    static void Selection()
    {
        var host = Filled();
        var window = Main(host, "upcoming");
        var ws = Workspace(window);
        var list = List(ws);

        // Header rows are not tasks: no focus, no selection, no hover wash, and the arrows pass over them.
        var header = ws.Model.Rows.OfType<HeaderRow>().FirstOrDefault();
        if (header is null) Check(false, "Upcoming has a header row");
        else
        {
            var container = list.ContainerFromItem(header) as ListBoxItem;
            Check(container is not null && !container.Focusable && container.Classes.Contains("inert"), "a header row cannot take the keyboard and is styled inert");
        }
        var tasks = ws.Model.Rows.OfType<TaskLine>().ToList();
        Choose(ws, tasks[0].Id);
        var ok = true;
        for (var i = 0; i < Math.Min(8, tasks.Count + 2); i++)
        {
            Press(window, Key.Down);
            if (Chosen(ws).Count != 1 || list.SelectedItems!.OfType<object>().Any(x => x is not TaskLine)) ok = false;
            if (window.FocusManager?.GetFocusedElement() is Control { DataContext: not TaskLine and not null } f && list.IsVisualAncestorOf(f)) ok = false;
        }
        Check(ok, "walking down the list only ever selects and focuses tasks");
        list.SelectedItems!.Clear();
        foreach (var item in ws.Model.Rows.Take(Math.Min(6, ws.Model.Rows.Count))) list.SelectedItems.Add(item);
        Pump();
        Check(list.SelectedItems.OfType<object>().All(x => x is TaskLine), "a range over headers keeps only the tasks selected");

        // Backspace never deletes; Delete does; Ctrl+D duplicates the whole selection.
        var all = ws.Model.Rows.OfType<TaskLine>().Take(2).ToList();
        Choose(ws, all[0].Id);
        var count = host.Rows("tasks").Count;
        Press(window, Key.Back);
        Check(host.Rows("tasks").Count == count && host.Find("tasks", all[0].Id) is not null, "Backspace does not delete the selection");
        Choose(ws, all.Select(r => r.Id).ToArray());
        Press(window, Key.D, KeyModifiers.Control);
        Check(Until(() => host.Rows("tasks").Count == count + 2), "Ctrl+D duplicates every selected task (" + (host.Rows("tasks").Count - count) + " new)");
        Press(window, Key.Z, KeyModifiers.Control);
        Check(Until(() => host.Rows("tasks").Count == count), "and one Undo takes all the copies back");

        // Esc with nothing open clears the selection.
        Choose(ws, all[0].Id);
        Press(window, Key.Escape);
        Check(Chosen(ws).Count == 0, "Esc with no card open clears the selection");
        Close(window);

        // The Delete key (not Backspace) removes.
        var host2 = Filled();
        var window2 = Main(host2, "all");
        var ws2 = Workspace(window2);
        var one = ws2.Model.Rows.OfType<TaskLine>().First(r => r.Depth == 0);
        Choose(ws2, one.Id);
        Press(window2, Key.Delete);
        Check(host2.Find("tasks", one.Id) is null, "Delete removes the selected task");
        Close(window2);
    }

    static void Batch()
    {
        var host = Filled();
        var window = Main(host, "all");
        var ws = Workspace(window);
        var rows = ws.Model.Rows.OfType<TaskLine>().Where(r => !r.Completed && r.Depth == 0).Take(3).ToList();
        var ids = rows.Select(r => r.Id).ToArray();
        // Make the tasks differ in priority and put them in the same project.
        Wait(TaskActions.Current.PriorityAsync([host.Find("tasks", ids[0])!], 1));
        Wait(TaskActions.Current.PriorityAsync([host.Find("tasks", ids[1])!], 2));
        Wait(TaskActions.Current.PriorityAsync([host.Find("tasks", ids[2])!], 4));
        Pump();
        Choose(ws, ids);
        Press(window, Key.Enter);
        Check(Until(() => ws.BatchIsOpen && ws.BatchEditorView is not null), "Enter with several tasks selected opens the batch editor");
        var editor = ws.BatchEditorView!;
        Check(Texts(editor).Contains("3 tasks"), "it is titled \"3 tasks\"");
        Check(editor.RowText("Priority").StartsWith("Mixed", StringComparison.Ordinal) && editor.RowText("Priority").Contains("P1") && editor.RowText("Priority").Contains("P2"), "Priority says Mixed with what the tasks have (" + editor.RowText("Priority") + ")");
        Check(new[] { "When", "Deadline", "Priority", "Project", "Tags" }.All(l => editor.RowButton(l) is not null), "it has When, Deadline, Priority, Project and Tags");

        // One choice applies to all three, as one undoable step.
        var priority = editor.PriorityMenu(editor.Tasks).Items.OfType<MenuItem>().First(m => (m.Header as string) == "Priority 3");
        priority.Command!.Execute(null);
        Check(Until(() => ids.All(id => host.Find("tasks", id)!.Int("priority") == 3)), "Priority 3 sets all the tasks");
        Check(Until(() => editor.RowText("Priority") == "P3"), "and the row now shows the shared value");
        var tomorrow = editor.WhenMenu(editor.Tasks).Items.OfType<MenuItem>().First(m => (m.Header as string) == "Tomorrow");
        tomorrow.Command!.Execute(null);
        Check(Until(() => ids.All(id => host.Find("tasks", id)!.Str("due_date") == Wire.Day(host.Today.AddDays(1)))), "Tomorrow plans all of them");
        Check(Until(() => editor.RowText("When").Contains("Tomorrow", StringComparison.Ordinal)), "When shows Tomorrow (" + editor.RowText("When") + ")");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(ids.All(id => host.Find("tasks", id)!.Str("due_date") != Wire.Day(host.Today.AddDays(1))) && ids.All(id => host.Find("tasks", id)!.Int("priority") == 3), "one Undo takes back the planning of all three (and only that)");

        // Tags: add a label to all, one step.
        var label = host.Rows("labels").First(); var labelsBefore = ids.Select(id => string.Join(",", host.Find("tasks", id)!.Strings("labels"))).ToList();
        Wait(editor.SetLabelAsync(editor.Tasks, label.Id(), label.StrOr("name"), true)); Pump();
        Check(ids.All(id => host.Find("tasks", id)!.Strings("labels").Contains(label.Id())), "a label is added to every task");
        Check(editor.RowText("Tags").Contains(label.StrOr("name")), "Tags lists it");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(ids.Select(id => string.Join(",", host.Find("tasks", id)!.Strings("labels"))).SequenceEqual(labelsBefore), "one Undo puts every task's labels back as they were");

        // Esc closes it; one selected task opens the single editor as before.
        Press(window, Key.Escape);
        Check(!ws.BatchIsOpen && !ws.PopoverIsOpen, "Esc closes the batch editor");
        Choose(ws, ids[0]);
        Press(window, Key.Enter);
        Check(Until(() => ws.PopoverIsOpen && !ws.BatchIsOpen && ws.OpenTaskId == ids[0]), "one task still opens its own card");
        Close(window);
    }
}
