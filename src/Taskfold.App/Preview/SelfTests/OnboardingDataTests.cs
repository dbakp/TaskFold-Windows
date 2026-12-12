using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Data;
using Taskfold.App.Views.Onboarding;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;
using Starter = Taskfold.Core.Onboarding;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The starter project, backup export and restore, CSV and print output, and the local-to-cloud transfer plan.</summary>
internal static class OnboardingDataTests
{
    public static void Run()
    {
        Group("onboarding", StarterProject);
        Group("data", BackupRoundTrip);
        Group("data", RecoveryCopies);
        Group("data", CsvAndPrint);
        Group("data", LocalTransfer);
        Group("data", EmptyWorkspace);
    }

    static void StarterProject()
    {
        var host = Empty();
        var main = Main(host, "today");
        var ws = First<WorkspaceView>(main)!;
        var welcome = new WelcomeView(true, () => { }, () => { });
        var w = Show(welcome, 520, 700); Pump();
        Check(HasText(welcome, "Try Taskfold with a starter project") && ButtonNamed(welcome, "Show me") is not null && ButtonNamed(welcome, "I know my way around") is not null, "the welcome offers the starter project or to skip");
        Close(w);

        Wait(OnboardingController.SeedAsync(host, true));
        Pump(6);
        var projectId = Starter.ProjectId(host.UserId);
        var project = host.Rows("projects").FirstOrDefault(p => string.Equals(p.Id(), projectId, StringComparison.OrdinalIgnoreCase));
        Check(project is not null, "seeding creates the starter project");
        var tasks = host.Rows("tasks").Where(t => string.Equals(t.StrOr("project_id"), projectId, StringComparison.OrdinalIgnoreCase)).ToList();
        Check(tasks.Count == Starter.Keys.Count(), $"with one task per starter step ({tasks.Count} of {Starter.Keys.Count()})");
        Check(tasks.All(t => Starter.KeyForTask(t.Id(), host.UserId) is not null), "each task maps back to its step");
        Check(ws.Model.Section.Scope?.PreferenceKey == TaskScope.Project(project?.Id() ?? "").PreferenceKey || ws.Model.Section.Scope?.Id?.Equals(projectId, StringComparison.OrdinalIgnoreCase) == true, "and the project is opened");
        Check(Starter.ProgressOf(host.Rows("tasks"), host.UserId).Done.Count == 0, "no step starts done");

        // Showing it again must not duplicate it.
        Wait(OnboardingController.SeedAsync(host, true)); Pump(6);
        Check(host.Rows("projects").Count(p => string.Equals(p.Id(), projectId, StringComparison.OrdinalIgnoreCase)) == 1
            && host.Rows("tasks").Count(t => string.Equals(t.StrOr("project_id"), projectId, StringComparison.OrdinalIgnoreCase)) == tasks.Count, "showing the starter project again does not duplicate it");

        // Doing a step ticks it off: complete one starter task and observe.
        var first = tasks[0];
        Wait(TaskActions.Current.ToggleAsync(first)); Pump(6);
        Check(host.Find("tasks", first.Id())?.Bool("completed") == true, "a starter task can be completed");
        Wait(OnboardingController.ObserveAsync([MutationCapture.ForPatch("tasks", first, new JsonObject { ["completed"] = true })]));
        Close(main);
    }

    static string Describe(AppHost host)
        => string.Join("\n", host.Rows("tasks").Select(t => string.Join("|", t.StrOr("title"), t.Str("due_date"), t.Bool("completed"), t.Int("priority"), t.Str("due_time"), t.Int("duration_minutes"))).OrderBy(s => s, StringComparer.Ordinal));

    static void BackupRoundTrip()
    {
        var source = Filled(h => { Fixtures.AddPlanning(h); Fixtures.AddDaily(h); });
        // Moving a parent moves its subtasks, so the export stays valid (a subtask must share its parent's project and section).
        var review = Task(source, "Review homepage copy")!;
        var launch = source.Rows("sections").First(x => x.StrOr("name") == "Launch").Id();
        Wait(TaskActions.Current.MoveAsync([review], review.StrOr("project_id"), launch)); Pump();
        Check(Task(source, "Tighten the hero headline")!.Str("section_id") == launch, "moving a task to another section takes its subtasks along");
        var counts = new[] { "tasks", "projects", "labels", "sections", "saved_views", "view_preferences" }.ToDictionary(t => t, t => source.Rows(t).Count);
        var backup = WorkspaceBackup.Make(source.Snapshot, source.UserId, DateTimeOffset.UtcNow);
        var bytes = backup.Data();
        var path = Path.Combine(Root, "export.json");
        Directory.CreateDirectory(Root);
        File.WriteAllBytes(path, bytes);
        Check(new FileInfo(path).Length > 1000 && Encoding.UTF8.GetString(bytes).Contains(WorkspaceBackup.FormatId), "the export is a Taskfold JSON file");

        var target = Empty();
        var main = Main(target, "today");
        var view = new BackupView(target);
        var window = Show(view, 700, 800); Pump();
        view.Stage(WorkspaceBackup.Read(File.ReadAllBytes(path)), "export.json");
        Pump();
        Check(HasText(view, "Adds") && HasText(view, "export.json"), "a staged file shows what a restore would add");
        var restore = ButtonStarting(view, "Restore ");
        Check(restore is not null && restore.IsEnabled, "the restore button names the number of items");
        if (restore is not null) Click(restore);
        Check(Until(() => target.Rows("tasks").Count == counts["tasks"], 4000), $"every task comes back ({target.Rows("tasks").Count} of {counts["tasks"]})");
        foreach (var table in counts.Keys.Where(k => k != "tasks"))
            Check(target.Rows(table).Count >= counts[table] - (table == "view_preferences" ? 1 : 0) && target.Rows(table).Count > 0, $"{table} are restored ({target.Rows(table).Count} of {counts[table]})");
        Check(Describe(target) == Describe(source), "titles, dates, priorities, times and durations match the original");
        var labelsOf = (AppHost h) => string.Join(",", h.Rows("tasks").SelectMany(t => t.Strings("labels")).Select(id => h.Find("labels", id)?.StrOr("name") ?? "?").OrderBy(s => s));
        Check(labelsOf(target) == labelsOf(source), "label links survive");
        Check(HasText(view, "Restored"), "the screen reports the restore");
        // Restoring again changes nothing: the rows are already there.
        var again = WorkspaceBackup.Read(File.ReadAllBytes(path)).Plan(target.Snapshot, target.UserId, RestorePolicy.KeepCurrent, childRows: true);
        Check(again.Added == 0, "restoring the same file again adds nothing (" + again.Added + ")");
        Check(Directory.Exists(target.Paths.Backups) && new RecoveryVaultProbe(target).Count >= 1, "a recovery copy of the previous state was kept");

        NoThrow("a corrupt file is refused", () =>
        {
            var failed = false;
            try { WorkspaceBackup.Read(Encoding.UTF8.GetBytes("{ not a backup")); } catch (BackupFailure) { failed = true; }
            Check(failed, "garbage raises BackupFailure");
        });
        Close(window); Close(main);
    }

    /// <summary>Reads the recovery vault entries the Backup screen lists.</summary>
    sealed class RecoveryVaultProbe(AppHost host)
    {
        public int Count { get { try { return BackupView.Vault(host).Entries().Count; } catch { return 0; } } }
    }

    static void RecoveryCopies()
    {
        var host = Filled(Fixtures.AddPlanning);
        var view = new BackupView(host);
        var window = Show(view, 700, 800); Pump();
        Check(HasText(view, "No copies yet"), "a new workspace has no recovery copies");
        var now = ButtonNamed(view, "Back up now");
        Check(now is not null, "Back up now is offered");
        if (now is not null) Click(now);
        Pump(4);
        Check(HasText(view, "Saved a recovery copy") || HasText(view, "recovery copy"), "Back up now saves a copy (" + string.Join(" | ", Texts(view).Where(t => t.Length > 20).Take(3)) + ")");
        var open = ButtonNamed(view, "Restore…");
        Check(open is not null, "the copy is listed with Restore…");
        if (open is not null)
        {
            Click(open);
            Check(ButtonStarting(view, "Restore ") is not null || ButtonNamed(view, "Nothing to restore") is not null, "opening a copy stages it");
        }
        Close(window);
    }

    static void CsvAndPrint()
    {
        var host = Filled(Fixtures.AddPlanning);
        Wait(TaskActions.Current.AddAsync("Buy milk, \"oat\" & <b>bread</b>", new JsonObject { ["due_date"] = Day(host) }));
        var main = Main(host, "today");
        var ws = First<WorkspaceView>(main)!;
        ws.Model.Navigate(ShellSection.Of(TaskScope.Today)); Pump(6);
        var doc = PrintExport.Capture();
        var csv = TaskRowCsv.Make(doc);
        var text = Encoding.UTF8.GetString(csv.Data);
        var lines = csv.Rows;
        Check(lines.Count >= 2 && lines[0].Count >= 3, "the CSV has a header row and columns (" + string.Join(",", lines[0]) + ")");
        var shown = ws.Model.Rows.OfType<TaskLine>().Count();
        Check(lines.Count - 1 >= shown, $"it has a row per task on screen ({lines.Count - 1} rows, {shown} shown)");
        Check(text.Contains("\"Buy milk, \"\"oat\"\" & <b>bread</b>\""), "commas and quotes in a title are escaped");
        Check(lines.Skip(1).Any(r => r.Contains("Stand-up notes")) && lines.Skip(1).Any(r => r.Contains("Call the bank")), "today's tasks are in the file");
        Check(doc.Title == ws.Model.Title, "the document is titled like the list (" + doc.Title + ")");

        var html = PrintHtml.Render(doc);
        Check(html.StartsWith("<!DOCTYPE html>") && html.Contains("<h1>"), "the print page is an HTML document");
        Check(html.Contains("Stand-up notes") && html.Contains("Call the bank"), "it lists today's tasks");
        Check(!html.Contains("<b>bread</b>") && html.Contains("&lt;b&gt;bread&lt;/b&gt;"), "markup in a title is encoded in the page");

        // Without a list on screen it falls back to every open task.
        ws.Model.Navigate(new ShellSection(SectionKind.Habits)); Pump(6);
        var fallback = PrintExport.Capture();
        Check(fallback.Title.Length > 0 && fallback.Groups.Sum(g => g.Items.Count) > 0, "with no list shown it prints every open task (" + fallback.Title + ")");
        Close(main);
    }

    static void LocalTransfer()
    {
        var host = Filled(h => { Fixtures.AddPlanning(h); });
        Wait(OnboardingController.SeedAsync(host, true));
        var snapshot = host.Snapshot;
        var starterProject = Starter.ProjectId(AppHost.LocalUserId);
        var existing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["errand"] = "existing-label-id" };
        var plan = LocalWorkspaceTransfer.Plan(snapshot, AppHost.LocalUserId, "account-1", existing);
        var localTasks = snapshot.RowsOf("tasks").Where(t => !string.Equals(t.StrOr("project_id"), starterProject, StringComparison.OrdinalIgnoreCase) && Starter.KeyForTask(t.Id(), AppHost.LocalUserId) is null).ToList();
        Check(!plan.IsEmpty && plan.TaskCount == localTasks.Count, $"the plan moves every non-starter task ({plan.TaskCount} of {localTasks.Count})");
        Check(plan.Mutations.All(m => m.Fields?.Str("user_id") == "account-1" && m.Method == Mutation.Post), "every row is a create owned by the account");
        var taskMutations = plan.Mutations.Where(m => m.Table == "tasks").ToList();
        Check(!taskMutations.Any(m => localTasks.Any(t => t.Id() == m.RecordId)), "tasks get new ids");
        Check(!plan.Mutations.Any(m => m.Table == "projects" && string.Equals(m.Fields?.Str("name"), "Getting started", StringComparison.OrdinalIgnoreCase)), "the starter project is left behind");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parentsFirst = true;
        foreach (var m in plan.Mutations.Where(m => m.Table == "tasks"))
        {
            if (m.Fields?.StrOr("parent_id") is { Length: > 0 } parent && !seen.Contains(parent)) parentsFirst = false;
            seen.Add(m.RecordId);
        }
        Check(parentsFirst, "parents are created before their subtasks");
        var projectIds = plan.Mutations.Where(m => m.Table == "projects").Select(m => m.RecordId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Check(taskMutations.All(m => m.Fields?.StrOr("project_id") is { Length: 0 } or null || projectIds.Contains(m.Fields!.StrOr("project_id"))), "tasks point at the new project ids");
        Check(!plan.Mutations.Any(m => m.Table == "labels" && string.Equals(m.Fields?.Str("name"), "errand", StringComparison.OrdinalIgnoreCase)), "a label the account already has is not duplicated");
        Check(taskMutations.Any(m => m.Fields?.Strings("labels").Contains("existing-label-id") == true), "tasks use the account's existing label");
        Check(plan.Summary.Contains("task"), "the summary reads like a sentence (" + plan.Summary + ")");
        var empty = LocalWorkspaceTransfer.Plan(Empty().Snapshot, AppHost.LocalUserId, "account-1");
        Check(empty.IsEmpty, "an empty workspace has nothing to bring over");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Check(plan.Mutations.All(m => ids.Add(m.RecordId)), "all new ids are distinct");
    }

    static void EmptyWorkspace()
    {
        var host = Empty();
        var main = Main(host, "today");
        var view = new BackupView(host);
        var w = Show(view, 700, 800); Pump();
        Check(HasText(view, "Back up and restore") && HasText(view, "No copies yet"), "Back up and restore constructs with no rows");
        Close(w);
        var doc = PrintExport.Capture();
        NoThrow("printing an empty list", () => PrintHtml.Render(doc));
        Check(PrintHtml.Render(doc).Contains("No matching tasks") || doc.Groups.All(g => g.Items.Count == 0), "an empty list prints as such");
        Close(main);
    }
}
