using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The interactive chip bar (decline, picked values, pickers), the destination footer and the Enter behaviour of the quick-add composers.</summary>
internal static class ComposerSelfTests
{
    public static void Run()
    {
        Group("composer quick add", QuickAdd);
        Group("composer capture", Capture);
    }

    static Button? ById(Avalonia.Visual root, string prefix) => All<Button>(root).FirstOrDefault(b => (AutomationProperties.GetAutomationId(b) ?? "").StartsWith(prefix, StringComparison.Ordinal));

    static void QuickAdd()
    {
        var host = Filled(Fixtures.AddPlanning);
        QuickAddWindow.Open(); Pump(6);
        var window = QuickAddWindow.Current!;
        var box = window.FindControl<TextBox>("Box")!;
        var chips = window.Composer;
        Type(box, "Call Sam tomorrow p1 #Home @errand");
        Check(chips.Chips.Where(c => c.IsSet).Select(c => c.Kind).OrderBy(k => k).SequenceEqual(["date", "label", "priority", "project"]), "typing shows a chip for the date, priority, label and project (" + string.Join(",", chips.Chips.Select(c => c.Kind + (c.IsSet ? "" : "?"))) + ")");
        Check(chips.Highlight.Spans.Count >= 4, "the words are marked in the field (" + chips.Highlight.Spans.Count + ")");

        // The x on a chip keeps its words as plain title text.
        var x = ById(window, "decline-label:");
        Check(x is not null, "the label chip has an x");
        if (x is not null) Click(x);
        Check(chips.State.Declined.Contains("labels") && !chips.Chips.Any(c => c.Kind == "label" && c.IsSet), "declining the label removes its chip");
        Check(!chips.Highlight.Spans.Any(s => box.Text!.Substring(s.Start, s.Length) == "@errand"), "and the word is no longer marked");
        Check(chips.Entry!.Title.Contains("@errand"), "the words stay in the title (" + chips.Entry.Title + ")");

        // A value picked by hand wins over the typed one.
        chips.State.Set(new JsonObject { ["priority"] = 3 });
        Check(chips.Chips.Single(c => c.Kind == "priority").Text == "P3" && chips.Entry!.Title.Contains("p1"), "a picked priority beats the typed p1, which stays as text");

        // Clicking a chip opens its picker.
        var dateChip = ById(window, "chip-date");
        Check(dateChip is not null, "the date chip is a button");
        if (dateChip is not null) { Click(dateChip); Check(chips.IsPicking, "clicking the date chip opens its picker"); }
        Press(window, Key.Escape);

        Press(window, Key.Enter);
        Check(Until(() => host.Rows("tasks").Any(t => t.StrOr("title").StartsWith("Call Sam", StringComparison.Ordinal))), "Enter adds the task");
        var task = host.Rows("tasks").First(t => t.StrOr("title").StartsWith("Call Sam", StringComparison.Ordinal));
        Check(task.StrOr("title").Contains("@errand") && task.StrOr("title").Contains("p1"), "saved with the declined and overridden words in the title (" + task.StrOr("title") + ")");
        Check(task.Int("priority", 4) == 3 && task.Str("due_date") == Day(host, 1) && task.Str("project_id") == Project(host, "Home")!.Id(), "saved with the picked priority and the typed date and project");
        Check(Until(() => !window.IsVisible), "Enter closes the window");

        // Ctrl+Enter keeps it open and forgets the decisions.
        QuickAddWindow.Open(); Pump(4);
        window = QuickAddWindow.Current!;
        box = window.FindControl<TextBox>("Box")!;
        window.Composer.State.Set(new JsonObject { ["priority"] = 2 });
        Type(box, "Water the ferns");
        Check(window.FindControl<TextBlock>("DestinationLead")!.Text == "Adds to" && window.FindControl<TextBlock>("Destination")!.Text == "Inbox", "the footer says where the task goes (Adds to Inbox)");
        Press(window, Key.Enter, KeyModifiers.Control);
        Check(Until(() => Task(host, "Water the ferns") is not null) && Task(host, "Water the ferns")!.Int("priority", 4) == 2, "Ctrl+Enter adds with the picked priority");
        Check(window.IsVisible && window.Composer.State.IsEmpty, "and keeps the window open with the decisions forgotten");
        Close(window);
    }

    static void Capture()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = First<WorkspaceView>(window)!;
        var box = ws.FindControl<TextBox>("CaptureBox")!;
        var footer = ws.FindControl<TextBlock>("CaptureDestination")!;
        var strip = ws.FindControl<TextBlock>("StripText")!;

        ws.NewTask(); Pump(4);
        Check(footer.Text == "Adds to Inbox \u00B7 Today", "Today's capture says where it goes (" + footer.Text + ")");
        Type(box, "Call Sam 3pm p1");
        var chips = ws.CaptureComposer;
        Check(chips.Chips.Any(c => c.Kind == "priority" && c.Text == "P1") && chips.Chips.Any(c => c.Kind == "date" && c.Text.StartsWith("Today", StringComparison.Ordinal)), "typing shows chips in the capture card");
        var x = ById(ws, "decline-priority");
        if (x is not null) Click(x);
        Check(chips.Entry!.Title.Contains("p1") && !chips.Chips.Any(c => c.Kind == "priority" && c.IsSet), "declining p1 keeps it in the title");

        // Enter adds, closes the card, confirms and selects the new task.
        Press(window, Key.Enter);
        Check(Until(() => Task(host, "Call Sam p1") is not null), "Enter adds the task with p1 as text (" + string.Join("|", host.Rows("tasks").Select(t => t.StrOr("title")).Where(t => t.StartsWith("Call", StringComparison.Ordinal))) + ")");
        Check(Until(() => !ws.FindControl<Border>("CaptureCard")!.IsVisible), "Enter closes the card");
        Check(strip.Text == "Added to Inbox" && ws.FindControl<Border>("Strip")!.IsVisible, "the strip says Added to Inbox (" + strip.Text + ")");
        var id = Task(host, "Call Sam p1")!.Id();
        Check(Until(() => ws.Model.Rows.OfType<Models.TaskLine>().Any(r => r.Id == id)), "the new row is in the list");
        Check(Until(() => ws.FindControl<ListBox>("TaskList")!.SelectedItems?.OfType<Models.TaskLine>().Any(r => r.Id == id) == true), "and selected");
        Check(Until(() => ws.Model.Rows.OfType<Models.TaskLine>().FirstOrDefault(r => r.Id == id) is { } added && ws.FindControl<ListBox>("TaskList")!.ContainerFromItem(added) is not null), "and scrolled into view, even when it lands below the visible rows");

        // Ctrl+Enter keeps the card open for the next one.
        ws.NewTask(); Pump(4);
        Type(box, "Second task");
        Press(window, Key.Enter, KeyModifiers.Control);
        Check(Until(() => Task(host, "Second task") is not null), "Ctrl+Enter adds");
        Check(ws.FindControl<Border>("CaptureCard")!.IsVisible && (box.Text ?? "") == "", "and leaves the card open and empty");

        // A project list says so, and a picked project beats the list's.
        ws.Model.Navigate(ShellSection.Of(TaskScope.Project(Project(host, "Website relaunch")!.Id()))); Pump(6);
        ws.NewTask(); Pump(4);
        Check(footer.Text == "Adds to Website relaunch", "a project list's capture says Adds to the project (" + footer.Text + ")");
        ws.CaptureComposer.State.Set(new JsonObject { ["project_id"] = Project(host, "Home")!.Id() });
        Check(footer.Text == "Adds to Home", "a picked project changes the footer (" + footer.Text + ")");
        Press(window, Key.Escape);
        Close(window);
    }
}
