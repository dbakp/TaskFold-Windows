using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>
/// Drives the real model and write path against a throwaway local workspace (<c>--smoke-test --self-test</c>).
/// No window is shown and nothing leaves the machine.
/// </summary>
public static class SelfTest
{
    public static int Run()
    {
        var host = Fixtures.Host(Path.Combine(Path.GetTempPath(), "taskfold-selftest-" + Environment.ProcessId));
        var actions = TaskActions.Current;
        var model = new ShellModel(host);
        var failures = 0;
        void Check(bool ok, string what) { Console.WriteLine((ok ? "ok   " : "FAIL ") + what); if (!ok) failures++; }
        JsonObject? Task(string title) => host.Rows("tasks").FirstOrDefault(t => t.StrOr("title") == title);
        T Wait<T>(System.Threading.Tasks.Task<T> task) => task.GetAwaiter().GetResult();

        model.Navigate(ShellSection.Of(TaskScope.Today)); model.Refresh();
        Check(model.Rows.OfType<TaskLine>().Any(r => r.Title == "Water the plants"), "Today lists today's tasks");
        Check(model.Rows.OfType<HeaderRow>().Any(h => h.IsOverdue), "Today shows an Overdue header");
        Check(model.Sidebar.Any(r => r.Title == "Website relaunch" && r.HasPebble), "Sidebar lists projects");

        var added = Wait(actions.AddAsync("Email Priya tomorrow 3pm p1 #Home", new JsonObject()));
        Check(added is not null && added.StrOr("title") == "Email Priya", "Quick entry strips tokens from the title: " + added?.StrOr("title"));
        Check(added?.Int("priority") == 1, "Quick entry reads priority");
        Check(added?.Str("due_date") == Wire.Day(host.Today.AddDays(1)), "Quick entry reads the date");
        Check(added?.Str("due_time")?.StartsWith("15:00") == true, "Quick entry reads the time: " + added?.Str("due_time"));
        Check(added?.Str("project_id") == host.Rows("projects").First(p => p.StrOr("name") == "Home").Id(), "Quick entry reads the project");
        Check(added?.Str("scheduled_at") is null && added?.Str("time_zone") is null, "A floating time stays floating (no fixed instant)");

        var plants = Task("Water the plants")!;
        Wait(actions.ToggleAsync(plants).ContinueWith(_ => true));
        Check(Task("Water the plants")!.Bool("completed"), "Completing a task");
        Wait(actions.UndoAsync().ContinueWith(_ => true));
        Check(!Task("Water the plants")!.Bool("completed"), "Undo reopens it");

        var parent = Task("Review homepage copy")!;
        Wait(actions.ToggleAsync(parent).ContinueWith(_ => true));
        Check(Task("Tighten the hero headline")!.Bool("completed"), "Completing a parent completes open subtasks");
        Wait(actions.UndoAsync().ContinueWith(_ => true));
        Check(!Task("Tighten the hero headline")!.Bool("completed") && Task("Check alt text")!.Bool("completed"), "Undo restores each subtask's own state");

        Wait(actions.ScheduleAsync([Task("Plan week menu")!], host.Today));
        Check(Task("Plan week menu")!.Str("due_date") == Wire.Day(host.Today), "Rescheduling to today");
        Wait(actions.PriorityAsync([Task("Plan week menu")!], 2));
        Check(Task("Plan week menu")!.Int("priority") == 2, "Setting priority");
        Wait(actions.MoveAsync([Task("Plan week menu")!], null));
        Check(Task("Plan week menu")!.Str("project_id") is null, "Moving to Inbox");

        var before = host.Rows("tasks").Count;
        Wait(actions.DeleteAsync([Task("Review homepage copy")!]));
        Check(host.Rows("tasks").Count == before - 3, "Deleting a parent deletes its subtasks");
        Wait(actions.UndoAsync().ContinueWith(_ => true));
        Check(host.Rows("tasks").Count == before && Task("Check alt text")?.Str("parent_id") == Task("Review homepage copy")?.Id(), "Undo restores them");

        Wait(actions.SomedayAsync([Task("Read the typography book")!], true));
        model.Navigate(new ShellSection(SectionKind.Someday)); model.Refresh();
        Check(model.Rows.OfType<TaskLine>().Any(r => r.Title == "Read the typography book"), "Someday lists parked tasks");
        model.Navigate(ShellSection.Of(TaskScope.Inbox)); model.Refresh();
        Check(!model.Rows.OfType<TaskLine>().Any(r => r.Title == "Read the typography book"), "Parked tasks leave the Inbox");

        var project = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
        model.Navigate(ShellSection.Of(TaskScope.Project(project.Id()))); model.Refresh();
        Check(model.Rows.OfType<HeaderRow>().Any(h => h.Title == "Design") && model.Rows.OfType<HeaderRow>().Any(h => h.Title == "Launch"), "Project view groups by section");
        var first = model.Rows.OfType<TaskLine>().First();
        Check(first.OrderKey.Length > 0, "Project rows carry a hand-order key");

        model.SearchText = "dentist"; 
        model.Navigate(ShellSection.Of(TaskScope.All)); model.SearchText = "dentist";
        Check(model.Rows.OfType<TaskLine>().Count() == 1, "Searching a list filters it");

        // A fresh host reading the same folder sees the same data (persistence).
        var again = AppHost.Create(new AppPaths(host.Paths.Root)); again.OpenLocal();
        Check(again.Rows("tasks").Any(t => t.StrOr("title") == "Email Priya"), "Local workspace persists to disk");

        SelfTests.CloudFeatures.Run(Check);

        try { Directory.Delete(host.Paths.Root, true); } catch { }
        Console.WriteLine($"{failures} failure(s) in the list-model checks.");

        // Feature areas: the real view classes in the off-screen app.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        SelfTests.AllTests.Run();
        var total = failures + SelfTests.Qa.Failures;
        Console.WriteLine($"{SelfTests.Qa.Checks} view checks in {watch.Elapsed.TotalSeconds:0.0}s.");
        try { Directory.Delete(SelfTests.Qa.Root, true); } catch { }
        Console.WriteLine(total == 0 ? "Self test passed." : $"Self test: {total} failure(s).");
        return total == 0 ? 0 : 1;
    }
}
