using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;

namespace Taskfold.App.Features;

/// <summary>
/// The Mac's Task menu for the selection: Reschedule (today, tomorrow, this weekend, next week, remove date), Priority and Move to Project, and
/// Indent / Outdent / Make it a task for the selected row. They act on the selected list rows, else on the task open in a card (Board, Calendar),
/// and each one ends in the usual toast with Undo.
/// </summary>
public static class SelectionCommandsFeature
{
    public static void Register()
    {
        // Ctrl+Alt+T (today) is the Calendar's "Today in Calendar" while a calendar is on screen; the list has its own Ctrl+T.
        Shell.Add("task.schedule.today", "Schedule today", "Task", "Ctrl+Alt+T", () => Schedule(() => AppHost.Current.Today), HasTargets, separator: true);
        Shell.Add("task.schedule.tomorrow", "Schedule tomorrow", "Task", "Ctrl+Alt+Shift+T", () => Schedule(() => AppHost.Current.Today.AddDays(1)), HasTargets);
        Shell.Add("task.schedule.weekend", "Schedule this weekend", "Task", null, () => Schedule(() => TaskActions.Current.DateWordDay("this weekend")), () => HasTargets() && TaskActions.Current.DateWordDay("this weekend") is not null);
        Shell.Add("task.schedule.nextweek", "Schedule next week", "Task", null, () => Schedule(() => TaskActions.Current.DateWordDay("next week")), () => HasTargets() && TaskActions.Current.DateWordDay("next week") is not null);
        Shell.Add("task.schedule.none", "Remove date", "Task", null, () => Schedule(() => null), HasTargets);
        for (var p = 1; p <= 4; p++)
        {
            var level = p;
            // No Ctrl+Alt+digit: those are the layouts. The list keeps Ctrl+1..4.
            Shell.Add("task.priority." + p, p == 4 ? "Clear priority" : "Set priority " + p, "Task", null, () => _ = On(t => TaskActions.Current.PriorityAsync(t, level)), HasTargets, separator: p == 1);
        }
        Shell.Add("task.move", "Move to project…", "Task", null, () => Workspace?.OpenMoveMenu(), HasTargets);
    }

    static WorkspaceView? Workspace => Shell.Window?.GetVisualDescendants().OfType<WorkspaceView>().FirstOrDefault();

    static bool HasTargets() => Workspace is { } w && w.CommandTargets().Count > 0;

    static Task On(Func<System.Collections.Generic.IReadOnlyList<System.Text.Json.Nodes.JsonObject>, Task> run) => Workspace?.RunOnTargets(run) ?? Task.CompletedTask;

    static void Schedule(Func<DateOnly?> day) => _ = On(t => TaskActions.Current.ScheduleAsync(t, day()));

    /// <summary>The single task Indent, Outdent and Make it a task act on: the one selected row, else the task in the open card.</summary>
    internal static string? SingleTarget() => Workspace?.CommandTargets() is [var one] ? one.Id() : null;
}
