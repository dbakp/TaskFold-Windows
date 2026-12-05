using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Taskfold.App.Views.Templates;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The bundled workflow starters in the template library: preview, save as an editable copy, search, and start a run.</summary>
internal static class WorkflowStarterSelfTests
{
    public static void Run() => Group("workflow starters", Starters);

    static Button? Starter(Visual root, string id) => First<Button>(root, b => b.Tag as string == "workflowStarter-" + id);

    static void Starters()
    {
        var host = Empty();
        var main = Main(host);
        _ = TemplateCommands.LibraryAsync(); Pump(6);
        var library = OpenDialogs().FirstOrDefault(w => w.Title == "Templates");
        Check(library is not null, "File > Templates opens the library");
        if (library is null) return;
        Check(All<Button>(library).Count(b => b.Tag is string t && t.StartsWith("workflowStarter-", StringComparison.Ordinal)) == 4, "The library lists the four starters");
        Check(HasText(library, "Ready-to-use workflows") && HasText(library, "Weekly reset") && HasText(library, "Clear loose ends and choose what matters next."), "Starters show their name and summary");
        Check(HasText(library, "No saved templates yet. Choose a starter below"), "An empty library points at the starters");

        var search = First<TextBox>(library, t => t.PlaceholderText == "Find a template")!;
        Type(search, "bookings");
        Check(All<Button>(library).Count(b => b.Tag is string t && t.StartsWith("workflowStarter-", StringComparison.Ordinal)) == 1 && Starter(library, "tripPreparation") is not null, "Search finds a starter by its summary");
        Check(!HasText(library, "Your templates"), "A starter-only search hides the empty Your templates section");
        Type(search, "no such workflow");
        Check(!All<Button>(library).Any(b => b.Tag is string t && t.StartsWith("workflowStarter-", StringComparison.Ordinal)) && HasText(library, "No results for"), "A search with no match says so");
        Type(search, "");

        var rowsBefore = host.Snapshot.Tables.Values.Sum(r => r.Count);
        Click(Starter(library, "weeklyReset")!);
        var review = OpenDialogs().FirstOrDefault(w => w.Title == "Review template");
        Check(review is not null, "Choosing a starter opens its review");
        if (review is null) return;
        Check(HasText(review, "Only this reusable definition will be added.") && HasText(review, "Clear the decks") && HasText(review, "Collect loose tasks"), "The review previews sections and tasks");
        Check(host.Snapshot.Tables.Values.Sum(r => r.Count) == rowsBefore && TemplateService.Library.Count == 0, "Previewing writes nothing");
        var name = First<TextBox>(review, t => t.PlaceholderText == "Template name")!;
        Check(name.Text == "Weekly reset", "The name defaults to the starter's name");
        Type(name, "My Monday reset");
        Click(ButtonNamed(review, "Add to templates")!);
        Check(Until(() => TemplateService.Library.Count == 1), "Add to templates saves one private template");
        var row = TemplateService.Library[0];
        Check(row.StrOr("name") == "My Monday reset" && row.Obj("document")!.Arr("tasks")!.Count == 6, "The saved copy has the new name and all six tasks");
        Check(host.Rows("tasks").Count == 0 && host.Rows("projects").Count == 0, "Saving a starter creates no projects or tasks");
        Pump(4);
        Check(HasText(library, "My Monday reset") && HasText(library, "Ready-to-use workflows"), "The library lists the saved copy and still offers the starters");

        var (ok, project) = Wait(TemplateService.UseAsync(row, "Week 49", "", new DateOnly(2026, 12, 7)));
        var tasks = host.Rows("tasks").Where(t => t.StrOr("project_id") == project).ToList();
        Check(ok && project is not null && host.Rows("projects").Any(p => p.Id() == project && p.StrOr("name") == "Week 49"), "Starting a run creates the project");
        Check(tasks.Count == 6 && host.Rows("sections").Count(s => s.StrOr("project_id") == project) == 2, "The run has six tasks in two sections");
        Check(tasks.All(t => t.IsNull("due_date") && t.IsNull("deadline_date") && !t.Bool("is_recurring") && !t.Bool("completed") && t.Int("duration_minutes") > 0), "A run invents no dates, repeats or completion, and keeps the estimates");
        Check(tasks.Any(t => t.StrOr("title") == "Choose three outcomes" && t.StrOr("description").StartsWith("Write down the few results", StringComparison.Ordinal)), "Notes carry into the run");
        Check(Wait(TemplateService.DeleteAsync(row)) && TemplateService.Library.Count == 0 && host.Rows("tasks").Count == 6, "Deleting the copy leaves the project, and the starters stay");
    }
}
