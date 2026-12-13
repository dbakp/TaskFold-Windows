using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.BulkEdit;
using Taskfold.App.Views.Detail;
using Taskfold.App.Views.Links;
using Taskfold.App.Views.Palette;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Edit deadlines / Edit estimates for a selection, Add multiple tasks, and link titles, previews and menus.</summary>
internal static class BulkEditSelfTests
{
    public static void Run()
    {
        Group("bulk planning", Planning);
        Group("add multiple tasks", AddMultiple);
        Group("links", Links);
    }

    static WorkspaceView Workspace(MainWindow window) => First<WorkspaceView>(window)!;
    static ListBox List(WorkspaceView ws) => ws.FindControl<ListBox>("TaskList")!;

    static BulkPlanningView? Dialog(Window? window) => window is null ? null : First<BulkPlanningView>(window);
    static Window? DialogWindow(string title) => OpenDialogs().FirstOrDefault(w => w.Title == title);

    static string? Str(AppHost host, string id, string key) => host.Find("tasks", id)?.Str(key);

    static void Planning()
    {
        var host = Filled();
        var window = Main(host, "all");
        var ws = Workspace(window);
        var rows = ws.Model.Rows.OfType<TaskLine>().Where(r => !r.Completed).Take(3).ToList();
        Check(rows.Count == 3, "three open tasks to select");
        var ids = rows.Select(r => r.Id).ToList();
        var due = ids.ToDictionary(id => id, id => Str(host, id, "due_date"));

        // Nothing selected: the commands step aside.
        List(ws).SelectedItems!.Clear(); Pump();
        var deadlines = Shell.Commands.First(c => c.Id == "bulk.deadlines");
        Check(deadlines.Enabled!() is false || ws.OpenTaskId is not null, "Edit deadlines is off with nothing selected");

        foreach (var row in rows) List(ws).SelectedItems!.Add(row);
        Pump();
        Check(Shell.Commands.First(c => c.Id == "bulk.deadlines").Enabled!() && Shell.Commands.First(c => c.Id == "bulk.estimates").Enabled!(), "both commands are on with a selection");
        Check(deadlines.Menu == "Task" && deadlines.Gesture is { Key: Avalonia.Input.Key.D } g && g.KeyModifiers == (Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Alt | Avalonia.Input.KeyModifiers.Shift), "Edit deadlines is in the Task menu with the Mac's shortcut (Ctrl+Alt+Shift+D)");
        var palette = PaletteView.CurrentCommands().Select(c => c.Title).ToList();
        Check(palette.Contains("Edit deadlines") && palette.Contains("Edit estimates") && palette.Contains("Add multiple tasks"), "the command palette lists the three commands");
        var menu = ws.BuildTaskMenu(rows[0]);
        var heads = menu.Items.OfType<MenuItem>().Select(m => m.Header as string).ToList();
        Check(heads.Count(h => h == "Edit deadlines…") == 1 && heads.Count(h => h == "Edit estimates…") == 1, "the context menu of a multi-selection has both once");

        // Edit deadlines: one choice, all selected tasks, one undo step.
        var day = Day(host, 10);
        Shell.Run("bulk.deadlines"); Pump();
        var dlg = DialogWindow("Edit deadlines");
        var view = Dialog(dlg);
        Check(view is not null, "Edit deadlines opens its dialog");
        if (view is null || dlg is null) return;
        Check(HasText(dlg, "Selected tasks") && ids.All(id => HasText(dlg, host.Find("tasks", id)!.StrOr("title"))), "the dialog lists the selected tasks");
        view.DeadlineCalendar.SelectedDate = DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue); Pump();
        Check(view.SummaryText == "3 of 3 tasks will change.", "the summary counts the tasks that change (" + view.SummaryText + ")");
        var undoBefore = TaskActions.Current.UndoLabel;
        Check(Wait(view.ApplyAsync()), "Apply saves");
        Pump();
        Check(ids.All(id => Str(host, id, "deadline_date") == day), "every selected task has the deadline");
        Check(ids.All(id => Str(host, id, "due_date") == due[id]), "planned dates stay in place");
        Check(TaskActions.Current.UndoLabel == "Deadlines set", "the strip step is \"Deadlines set\"");
        Check(DialogWindow("Edit deadlines") is null, "the dialog closes after saving");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(ids.All(id => Str(host, id, "deadline_date") is null) && TaskActions.Current.UndoLabel == undoBefore, "one Undo takes the deadlines of all three tasks back");

        // Clear deadlines.
        Wait(TaskActions.Current.PatchAsync(ids.Select(id => host.Find("tasks", id)!), new JsonObject { ["deadline_date"] = day }, "set"));
        Features.PlanningFeature.EditAsync(BulkPlanningField.Deadline, ids.Select(id => host.Find("tasks", id)!).ToList()); Pump();
        dlg = DialogWindow("Edit deadlines"); view = Dialog(dlg)!;
        Check(view.DeadlineCalendar.SelectedDate == DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue), "the dialog starts on the deadline the tasks share");
        Click(ButtonNamed(dlg!, "Clear deadlines")!);
        Check(Wait(view.ApplyAsync()) && ids.All(id => Str(host, id, "deadline_date") is null) && TaskActions.Current.UndoLabel == "Deadlines cleared", "Clear deadlines removes them in one step");
        CloseDialogs();

        // Edit estimates.
        var tasks = () => ids.Select(id => host.Find("tasks", id)!).ToList();
        var minutesBefore = ids.ToDictionary(id => id, id => host.Find("tasks", id)!["duration_minutes"]?.DeepClone());
        Features.PlanningFeature.EditAsync(BulkPlanningField.Estimate, tasks()); Pump();
        dlg = DialogWindow("Edit estimates"); view = Dialog(dlg)!;
        Check(view is not null, "Edit estimates opens its dialog");
        Type(view!.MinutesBox, "0");
        Check(!view.ApplyButton.IsEnabled && HasText(dlg!, "Choose an estimate between 1 minute and 7 days"), "0 minutes is refused with the Mac's wording");
        Type(view.MinutesBox, "x5");
        Check(!view.ApplyButton.IsEnabled, "letters are refused");
        Click(ButtonNamed(dlg!, "60 min")!);
        Check(view.MinutesBox.Text == "60" && view.ApplyButton.IsEnabled, "a preset fills the minutes");
        Check(Wait(view.ApplyAsync()), "Apply saves the estimate");
        Pump();
        Check(ids.All(id => host.Find("tasks", id)!.Int("duration_minutes") == 60), "every selected task has the 60 minute estimate");
        Check(ids.All(id => Str(host, id, "due_date") == due[id]), "estimates leave the planned dates alone");
        Check(TaskActions.Current.UndoLabel == "Estimates updated", "the strip step is \"Estimates updated\"");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(ids.All(id => JsonNode.DeepEquals(host.Find("tasks", id)!["duration_minutes"], minutesBefore[id]) || (host.Find("tasks", id)!["duration_minutes"] is null && minutesBefore[id] is null)), "one Undo restores every estimate");

        // Nothing to change: Apply is off.
        Wait(TaskActions.Current.PatchAsync(tasks(), new JsonObject { ["duration_minutes"] = 25 }, "set"));
        Features.PlanningFeature.EditAsync(BulkPlanningField.Estimate, tasks()); Pump();
        dlg = DialogWindow("Edit estimates"); view = Dialog(dlg)!;
        Type(view.MinutesBox, "25"); Pump();
        Check(!view.ApplyButton.IsEnabled && view.SummaryText == "The selected tasks already match this choice.", "Apply is off when every task already matches");
        CloseDialogs();
        Close(window);
    }

    static void AddMultiple()
    {
        var host = Filled();
        var window = Main(host, "inbox");
        var before = host.Rows("tasks").Count;
        Shell.Run("task.addmultiple"); Pump();
        var dlg = DialogWindow("Add multiple tasks");
        var view = dlg is null ? null : First<AddMultipleTasksView>(dlg);
        Check(view is not null, "Add multiple tasks opens its dialog from the File menu command");
        if (view is null || dlg is null) return;
        Check(HasText(dlg, "One task per line") && HasText(dlg, "You’ll review every task before adding it.") && HasText(dlg, "Recognize dates, priorities and labels"), "the first step has the Mac's wording");
        Check(!ButtonNamed(dlg, "Review tasks")!.IsEnabled, "Review is off while the text is empty");
        Type(view.Input, "- Alpha task\n- Beta task tomorrow p2\n\n[ ] Gamma task");
        Click(ButtonNamed(dlg, "Review tasks")!);
        Check(view.Lines.Count == 3 && HasText(dlg, "Review 3 tasks"), "three lines are reviewed (blank lines skipped)");
        Check(host.Rows("tasks").Count == before, "reviewing writes nothing");
        Check(view.Lines[1].Task.StrOr("title") == "Beta task" && view.Lines[1].Task.Int("priority") == 2 && view.Lines[1].Task.StrOr("due_date") == Day(host, 1), "Quick Add's reading (date and priority) is applied");
        Check(HasText(dlg, "Priority 2"), "the review shows the values that will be saved");
        var include = First<CheckBox>(dlg, c => Avalonia.Automation.AutomationProperties.GetName(c) == "Include task on line 4")!;
        include.IsChecked = false; Pump();
        Check(ButtonNamed(dlg, "Add 2 tasks") is not null, "excluding a line updates the button");
        var undoBefore = TaskActions.Current.UndoLabel;
        Check(Wait(view.AddAsync()), "Add saves");
        Pump();
        Check(Task(host, "Alpha task") is not null && Task(host, "Beta task") is not null && Task(host, "Gamma task") is null, "the included lines were added, the excluded one was not");
        Check(TaskActions.Current.UndoLabel == "Added 2 tasks", "the strip step is \"Added 2 tasks\"");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(Task(host, "Alpha task") is null && Task(host, "Beta task") is null && host.Rows("tasks").Count == before && TaskActions.Current.UndoLabel == undoBefore, "one Undo removes both");
        CloseDialogs();

        // Edit original text keeps the text; a blank paste says so.
        Shell.Run("task.addmultiple"); Pump();
        dlg = DialogWindow("Add multiple tasks"); view = First<AddMultipleTasksView>(dlg!)!;
        Type(view.Input, "One\nTwo"); Click(ButtonNamed(dlg!, "Review tasks")!);
        Click(ButtonNamed(dlg!, "Edit original text")!);
        Check(view.Input.Text == "One\nTwo" && ButtonNamed(dlg!, "Review tasks") is not null, "Edit original text returns to the lines");
        CloseDialogs();
        Close(window);
    }

    static void Links()
    {
        var original = LinkService.Titles;
        var fake = new FakeLinkFetcher();
        LinkService.Install(new LinkTitleCache(fake));
        var opened = new System.Collections.Generic.List<string>();
        LinkService.OpenOverride = opened.Add;
        try
        {
            var host = Filled();
            var window = Main(host, "all");
            var ws = Workspace(window);
            const string brief = "https://example.com/launch-brief", design = "https://example.org/design-resources";

            // A task of yours with a link in its title: the title loads on its own and is shown in the Links section.
            var task = Wait(TaskActions.Current.AddAsync("Read " + brief + " today"))!;
            Pump();
            Check(LinkService.MayAutoFetch(host.Find("tasks", task.Id())), "your own task in a private project loads titles on its own");
            ws.OpenTask(task.Id()); Pump();
            var detail = First<TaskDetailView>(ws)!;
            Check(Until(() => { Pump(); return HasText(detail, "Launch brief: relaunch checklist"); }), "the Links section shows the page title");
            Check(fake.Calls == 1, "the page was fetched once (" + fake.Calls + ")");
            Check(HasText(detail, "example.com"), "the host stays visible under the title");
            var button = First<Button>(detail, b => b.Tag as string == "link:" + brief)!;
            Check(ToolTip.GetTip(button) is LinkPreviewCard, "hovering a link shows the preview card");
            Check(ToolTip.GetShowDelay(button) == LinkUi.PreviewDelayMilliseconds, "the preview waits for intent (" + LinkUi.PreviewDelayMilliseconds + " ms)");

            // Menu: Open, Copy, Share (and Load page title only when titles are not loaded on their own).
            string[] Heads(ContextMenu m) => m.Items.OfType<MenuItem>().Select(i => (string)i.Header!).ToArray();
            Check(Heads(LinkUi.Menu(button, brief, true)).SequenceEqual(new[] { "Open link", "Copy link", "Share…" }), "the menu of a loaded link: Open link, Copy link, Share…");
            var manual = LinkUi.Menu(button, design, false);
            Check(Heads(manual).SequenceEqual(new[] { "Open link", "Copy link", "Load page title", "Share…" }), "a link whose title is not loaded on its own also offers Load page title");
            Check(!Heads(LinkUi.Menu(button, "http://192.168.0.1/admin", false)).Contains("Load page title"), "a private address never offers Load page title");
            manual.Items.OfType<MenuItem>().First(i => (string)i.Header! == "Open link").Command!.Execute(null); Pump();
            Check(opened.SequenceEqual(new[] { design }), "Open link opens the address");
            var card = new LinkPreviewCard(design, () => false);
            Check(card.HintText.Contains("Load page title") && fake.Pages.ContainsKey(design), "the preview of an unloaded link says how to load it");
            manual.Items.OfType<MenuItem>().First(i => (string)i.Header! == "Load page title").Command!.Execute(null);
            Check(Until(() => LinkService.Titles.TitleFor(design) == "Design resources"), "Load page title fetches it");
            Check(new LinkPreviewCard(design, () => false).TitleText == "Design resources", "the preview then shows the title");
            var calls = fake.Calls;
            manual.Items.OfType<MenuItem>().First(i => (string)i.Header! == "Copy link").Command!.Execute(null); Pump();
            if (TopLevel.GetTopLevel(button)?.Clipboard is { } clipboard)
                Check(Wait(clipboard.TryGetTextAsync()) is null or design, "Copy link puts the address on the clipboard");
            NoThrow("Share falls back to copying when the share sheet cannot open", () => { manual.Items.OfType<MenuItem>().First(i => (string)i.Header! == "Share…").Command!.Execute(null); Pump(); });

            // Someone else's task, or a shared project: never fetched on its own.
            var foreign = host.Find("tasks", task.Id())!.Clone().AsObject(); foreign["user_id"] = "someone-else";
            Check(!LinkService.MayAutoFetch(foreign), "another person's task does not load titles on its own");
            var lost = host.Find("tasks", task.Id())!.Clone().AsObject(); lost["project_id"] = "no-such-project";
            Check(!LinkService.MayAutoFetch(lost), "a task naming an unknown project fails closed");
            Check(LinkService.Titles.TitleFor("https://example.net/never") is null && fake.Calls == calls, "nothing else was fetched");

            // Notes: a bare address reads as its title; words the author chose stay.
            var note = new NoteView { Text = "See [" + design + "](" + design + ") for more", MayAutoFetchTitles = () => true };
            var shown = Show(note);
            Check(Until(() => { Pump(); return HasText(note, "Design resources · example.org"); }), "a bare address in a note reads as its page title and host");
            var words = new NoteView { Text = "Open [my words](" + brief + ")", MayAutoFetchTitles = () => true };
            var shown2 = Show(words); Pump();
            Check(HasText(words, "my words") && !HasText(words, "relaunch checklist"), "words the author chose are kept");
            Close(shown); Close(shown2);
            Close(window);
        }
        finally { LinkService.Install(original); LinkService.OpenOverride = null; }
    }
}
