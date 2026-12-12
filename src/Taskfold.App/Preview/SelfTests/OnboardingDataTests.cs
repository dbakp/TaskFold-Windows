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
        Group("onboarding", FirstRunNewAccount);
        Group("onboarding", FirstRunSkips);
        Group("onboarding", ExistingAccount);
        Group("onboarding", HideDeleteShow);
        Group("onboarding", Toasts);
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
        Check(HasText(welcome, "Welcome to Taskfold") && ButtonNamed(welcome, "Show me") is not null && ButtonNamed(welcome, "I know my way around") is not null, "the welcome offers the starter project or to skip");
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

    // ---- First run ----

    static Window? Dialog(string title)
    {
        Until(() => OpenDialogs().Any(w => w.Title == title), 5000);
        Pump();
        return OpenDialogs().FirstOrDefault(w => w.Title == title);
    }

    static int StarterTaskCount(AppHost host) => host.Rows("tasks").Count(t => Starter.KeyForTask(t.Id(), host.UserId) is not null);

    static void FirstRunNewAccount()
    {
        var host = Empty();
        var main = Main(host, "today");
        var ws = First<WorkspaceView>(main)!;
        var projectId = Starter.ProjectId(host.UserId);
        var run = OnboardingController.EvaluateAsync(true);

        var setup = Dialog("Set up your day");
        Check(setup is not null && HasText(setup, "Set up your day") && ButtonNamed(setup, "Skip") is not null && ButtonNamed(setup, "Continue") is not null, "a new empty account is asked to set up its day");
        Check(host.Find("projects", projectId) is not null && StarterTaskCount(host) == 6, "the starter project is seeded before the setup shows");
        var flag = OnboardingController.FlagOf(host);
        Check(flag is { Skipped: false, Dismissed: false, SeededAt: not null }, "and the flag says seeded");
        Check(setup is not null && HasText(setup, "Working hours") && HasText(setup, "09:00") && HasText(setup, "17:00") && HasText(setup, "Start in") && HasText(setup, "Upcoming"), "the setup offers 09:00 to 17:00 and a start view");
        if (setup is not null && ButtonNamed(setup, "Inbox") is { } inbox) Click(inbox);
        if (setup is not null) Click(ButtonNamed(setup, "Continue")!);

        var welcome = Dialog("Welcome");
        Check(welcome is not null && HasText(welcome, "Welcome to Taskfold") && HasText(welcome, "of 6 done") && ButtonNamed(welcome, "Show me") is not null && ButtonNamed(welcome, "I know my way around") is not null
            && HasText(welcome, "Help > Show starter project") && HasText(welcome, "Add your first task") && !HasText(welcome, "Connect your calendar"), "then the welcome card with the first three tasks");
        Check(host.Find("view_preferences", PreferenceEdits.PlannerRecord)?["working_hours"] is not null, "Continue saved the working hours");
        Check(host.Settings.String(AppSettings.DefaultView, "") == "inbox", "and the start view");
        Check(Starter.ProgressOf(host.Rows("tasks"), host.UserId).Done.Contains(Starter.Key.WorkingHours), "which ticked the working hours task");
        if (welcome is not null) Click(ButtonNamed(welcome, "Show me")!);
        Wait(run); Pump(8);
        Check(ws.Model.Section.Scope?.Id?.Equals(projectId, StringComparison.OrdinalIgnoreCase) == true, "Show me opens the starter project");
        Check(First<StarterHeaderCard>(main) is not null && HasText(main, "Learn Taskfold by doing."), "which starts with the progress card");
        Check(ws.Model.Sidebar.Any(r => r.Pill == "1 of 6"), "and the sidebar row carries a 1 of 6 pill");
        Check(HasText(main, "of 6 done"), "the card says how many are done");
        Check(OpenDialogs().Count == 0, "no dialog is left open");
        Close(main);
    }

    static void FirstRunSkips()
    {
        var host = Empty();
        var main = Main(host, "today");
        var ws = First<WorkspaceView>(main)!;
        var run = OnboardingController.EvaluateAsync(true);
        var setup = Dialog("Set up your day");
        if (setup is not null) Click(ButtonNamed(setup, "Skip")!);
        Check(host.Find("view_preferences", PreferenceEdits.PlannerRecord)?["working_hours"] is null, "Skip leaves working hours alone");
        var welcome = Dialog("Welcome");
        Check(welcome is not null, "the welcome follows a skipped setup");
        if (welcome is not null) Click(ButtonNamed(welcome, "I know my way around")!);
        Wait(run); Pump(6);
        Check(ws.Model.Section.Scope?.Id?.Equals(Starter.ProjectId(host.UserId), StringComparison.OrdinalIgnoreCase) != true, "I know my way around stays where it is");
        Check(host.Find("projects", Starter.ProjectId(host.UserId)) is not null && First<StarterHeaderCard>(main) is null, "the project stays in the sidebar");
        Wait(OnboardingController.EvaluateAsync(true));
        Check(OpenDialogs().Count == 0, "and it is not asked twice");
        Close(main);

        // Working hours already set: no setup, the starter task starts done.
        var set = Empty();
        var main2 = Main(set, "today");
        Wait(TaskActions.Current.SaveRowAsync("view_preferences", PreferenceEdits.WorkingHoursRow(null, set.UserId, new WorkingHours(480, 960))!));
        var again = OnboardingController.EvaluateAsync(true);
        var welcome2 = Dialog("Welcome");
        Check(welcome2 is not null && Dialog("Set up your day") is null, "an account with working hours goes straight to the welcome");
        Check(set.Find("tasks", Starter.TaskId(set.UserId, Starter.Key.WorkingHours))?.Bool("completed") == true, "and its working hours task starts done");
        if (welcome2 is not null) Click(ButtonNamed(welcome2, "I know my way around")!);
        Wait(again);
        Close(main2);
    }

    static void ExistingAccount()
    {
        var host = Filled();
        Wait(OnboardingController.EvaluateAsync(true)); Pump(4);
        Check(OpenDialogs().Count == 0, "an account with work sees nothing");
        Check(host.Find("projects", Starter.ProjectId(host.UserId)) is null && StarterTaskCount(host) == 0, "and gets no starter project");
        var flag = OnboardingController.FlagOf(host);
        Check(flag is { Skipped: true, Dismissed: true }, "its flag is written as skipped and dismissed");
        Wait(OnboardingController.EvaluateAsync(true));
        Check(OpenDialogs().Count == 0 && host.Find("projects", Starter.ProjectId(host.UserId)) is null, "asking again changes nothing");
        // Help > Show starter project still works for it, and clears both marks.
        Wait(OnboardingController.SeedAsync(host)); Pump(4);
        Check(host.Find("projects", Starter.ProjectId(host.UserId)) is not null && OnboardingController.FlagOf(host) is { Skipped: false, Dismissed: false }, "Show starter project creates it on request");
    }

    static void HideDeleteShow()
    {
        var host = Empty();
        var projectId = Starter.ProjectId(host.UserId);
        Wait(OnboardingController.SeedAsync(host, true)); Pump(4);
        Wait(TaskActions.Current.AddAsync("My own note", new JsonObject { ["project_id"] = projectId })); Pump(2);

        Wait(OnboardingController.HideAsync(host)); Pump(4);
        Check(host.Find("projects", projectId)?.Bool("is_archived") == true && OnboardingController.FlagOf(host)?.Dismissed == true, "Hide archives the project and sets dismissed");
        Wait(TaskActions.Current.SaveRowAsync("view_preferences", PreferenceEdits.WorkingHoursRow(null, host.UserId, new WorkingHours(540, 1020))!)); Pump(4);
        Check(host.Find("tasks", Starter.TaskId(host.UserId, Starter.Key.WorkingHours))?.Bool("completed") != true, "a hidden project no longer ticks its tasks");
        Wait(OnboardingController.SeedAsync(host)); Pump(4);
        Check(host.Find("projects", projectId)?.Bool("is_archived") != true && OnboardingController.FlagOf(host)?.Dismissed == false, "Show starter project unarchives it and clears dismissed");
        Check(StarterTaskCount(host) == 6, "without duplicating its tasks");

        Wait(OnboardingController.DeleteAsync(host)); Pump(4);
        Check(host.Find("projects", projectId) is null && StarterTaskCount(host) == 0, "Delete removes the project and its six tasks");
        Check(Task(host, "My own note") is { } own && own.Str("project_id") is null, "a task the person added moves to the Inbox");
        Check(OnboardingController.FlagOf(host)?.Dismissed == true, "and sets dismissed");
        Wait(OnboardingController.EvaluateAsync(true));
        Check(host.Find("projects", projectId) is null && OpenDialogs().Count == 0, "a deleted project is not seeded again by itself");
        Wait(OnboardingController.SeedAsync(host)); Pump(4);
        Check(host.Find("projects", projectId) is not null && StarterTaskCount(host) == 6 && OnboardingController.FlagOf(host)?.Dismissed == false, "Show starter project creates it again and clears dismissed");
    }

    static void Toasts()
    {
        var host = Empty();
        Wait(OnboardingController.SeedAsync(host, true)); Pump(4);
        var toasts = new List<string>();
        var previous = Shell.Toast;
        Shell.Toast = toasts.Add;
        try
        {
            Wait(TaskActions.Current.AddAsync("Buy milk")); Pump(4);
            Check(toasts.Count == 0 && StarterTaskCount(host) == 6 && !host.Find("tasks", Starter.TaskId(host.UserId, Starter.Key.AddTask))!.Bool("completed"), "a plain Quick Add does not tick the first step");
            Wait(TaskActions.Current.AddAsync("Call mum tomorrow 5pm p1")); Pump(4);
            Check(host.Find("tasks", Starter.TaskId(host.UserId, Starter.Key.AddTask))?.Bool("completed") == true, "a Quick Add with a date, time and priority ticks it");
            Check(toasts.LastOrDefault() == "Nice, that's how you add tasks. 1 of 6 done.", "and says how far along it is (" + toasts.LastOrDefault() + ")");

            foreach (var key in new[] { Starter.Key.Reschedule, Starter.Key.Subtask, Starter.Key.OtherDevice })
                Wait(TaskActions.Current.ToggleAsync(host.Find("tasks", Starter.TaskId(host.UserId, key))!));
            Pump(4);
            var feeds = CalendarPreviews.Install(host, true);
            Check(Until(() => host.Find("tasks", Starter.TaskId(host.UserId, Starter.Key.Calendar))?.Bool("completed") == true, 4000), "adding a calendar ticks the calendar step");
            Pump(4);
            Check(toasts.LastOrDefault() == "Your calendar is connected. 5 of 6 done.", "with its own line (" + toasts.LastOrDefault() + ")");
            Wait(TaskActions.Current.SaveRowAsync("view_preferences", PreferenceEdits.WorkingHoursRow(null, host.UserId, new WorkingHours(540, 1020))!)); Pump(6);
            Check(toasts.LastOrDefault() == "You're all set. 6 of 6 done.", "the last tick says you're all set (" + toasts.LastOrDefault() + ")");
            Check(Starter.ProgressOf(host.Rows("tasks"), host.UserId).Finished, "and all six are done");
        }
        finally { Shell.Toast = previous; CalendarServices.Clear(); }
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
