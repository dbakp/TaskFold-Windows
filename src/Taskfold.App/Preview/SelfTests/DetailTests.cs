using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The task inspector when the task changes or disappears underneath it (another device, an undo, a delete elsewhere).</summary>
internal static class DetailTests
{
    public static void Run() => Group("detail", Vanishing);

    static bool Shows(Control root, string title) => All<TextBox>(root).Any(b => b.Text == title);

    static void Vanishing()
    {
        var host = Filled(Fixtures.AddPlanning);
        var main = Main(host, "today");
        var task = Task(host, "Call the bank")!;
        Shell.OpenTask!(task.Id()); Pump(8);
        Check(Shows(main, "Call the bank"), "the inspector shows the opened task");
        // Opened the way Enter does, the title has the keyboard and keeps what is typed; hand the keyboard back to the list so elsewhere-changes show.
        First<WorkspaceView>(main)!.Focus(); Pump(4);

        // Changed elsewhere: the open inspector follows.
        Wait(TaskActions.Current.PatchAsync(task, new JsonObject { ["title"] = "Call the bank again" }));
        Check(host.Find("tasks", task.Id())?.StrOr("title") == "Call the bank again", "the title was changed in the data");
        Pump(8);
        Check(Until(() => Shows(main, "Call the bank again")), "a title changed elsewhere appears in the open inspector (open " + First<WorkspaceView>(main)!.PopoverIsOpen + ", " + string.Join("|", All<TextBox>(main).Select(b => b.Text)) + ")");

        // Completed elsewhere.
        var current = host.Find("tasks", task.Id())!;
        Wait(TaskActions.Current.ToggleAsync(current)); Pump(8);
        Check(host.Find("tasks", task.Id())?.Bool("completed") == true, "completing the open task works");
        NoThrow("the inspector survives the task being completed", () => Pump(8));

        // Deleted elsewhere: the inspector closes or empties, and the app keeps working.
        var other = Task(host, "Sync with design")!;
        Shell.OpenTask!(other.Id()); Pump(8);
        Check(Shows(main, "Sync with design"), "another task opens in the inspector");
        Wait(TaskActions.Current.DeleteAsync([host.Find("tasks", other.Id())!])); Pump(10);
        Check(host.Find("tasks", other.Id()) is null, "the task is deleted");
        Check(Until(() => !Shows(main, "Sync with design")), "the inspector no longer shows a deleted task");
        NoThrow("the list still works after the delete", () => { First<WorkspaceView>(main)!.Model.Navigate(ShellSection.Of(TaskScope.Upcoming)); Pump(6); });
        // Undo brings it back and it can be opened again.
        Shell.Run("edit.undo"); Pump(8);
        Check(Until(() => host.Find("tasks", other.Id()) is not null), "Undo restores the deleted task");
        Shell.OpenTask!(other.Id()); Pump(8);
        Check(Shows(main, "Sync with design"), "and it opens again");
        // Opening an id that does not exist is harmless.
        NoThrow("opening a missing task is harmless", () => { Shell.OpenTask!("00000000-0000-4000-8000-00000000dead"); Pump(6); });
        Close(main);
    }
}
