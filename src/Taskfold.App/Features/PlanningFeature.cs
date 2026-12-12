using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.BulkEdit;
using Taskfold.Core;

namespace Taskfold.App.Features;

/// <summary>
/// Registers the planning commands of a selection (Edit deadlines…, Edit estimates…) and Add multiple tasks…. The Mac has the first two in its
/// Task menu (Edit Deadlines… is Cmd+Option+Shift+D, here Ctrl+Alt+Shift+D) and the last in its File menu.
/// </summary>
public static class PlanningFeature
{
    public static void Register()
    {
        Shell.Add("bulk.deadlines", "Edit deadlines…", "Task", "Ctrl+Alt+Shift+D", () => _ = EditAsync(BulkPlanningField.Deadline), HasSelection, separator: true);
        Shell.Add("bulk.estimates", "Edit estimates…", "Task", null, () => _ = EditAsync(BulkPlanningField.Estimate), HasSelection);
        Shell.Add("bulk.complete", "Complete shared tasks…", "Task", null, () => TaskActions.Current.ReviewSharedCompletion(Selection()), HasSharedSelection);
        Shell.Add("bulk.assign", "Assign shared tasks…", "Task", null, () => TaskActions.Current.AssignShared(Selection()), HasSharedSelection);
        Shell.Add("bulk.delete", "Delete shared tasks…", "Task", null, () => _ = TaskActions.Current.DeleteOrReviewAsync(Selection()), HasSharedSelection);
        Shell.Add("task.addmultiple", "Add multiple tasks…", "File", null, () => _ = AddMultipleAsync(), () => AppHost.Current.Mode != AccountMode.SignedOut);
    }

    static WorkspaceView? Workspace => Shell.Window?.GetVisualDescendants().OfType<WorkspaceView>().FirstOrDefault();

    /// <summary>The tasks the commands act on: the selection of the list on screen, else the task open in the inspector.</summary>
    static IReadOnlyList<JsonObject> Selection()
    {
        if (Workspace is not { } workspace) return [];
        if (workspace.SelectedTasks is { Count: > 0 } selected) return selected;
        return workspace.OpenTaskId is { } id && AppHost.Current.Find("tasks", id) is { } open ? [open] : [];
    }

    static bool HasSelection() => Selection().Count > 0;

    /// <summary>Whether the selection holds shared (team) tasks, which the reviewed batch commands apply to.</summary>
    static bool HasSharedSelection() => Selection() is { Count: > 0 } tasks && TaskActions.Current.HasShared(tasks);

    static Task EditAsync(BulkPlanningField field) => EditAsync(field, Selection());

    /// <summary>Opens Edit deadlines / Edit estimates for these tasks (nothing when there are none).</summary>
    public static Task EditAsync(BulkPlanningField field, IReadOnlyList<JsonObject> tasks)
    {
        if (tasks.Count == 0) return Task.CompletedTask;
        return Shell.ShowDialogAsync(new BulkPlanningView(field, tasks, AppHost.Current.Today), field.Title(), 520, 680);
    }

    /// <summary>Opens Add multiple tasks, starting at what the list on screen implies.</summary>
    public static Task AddMultipleAsync() => Shell.ShowDialogAsync(new AddMultipleTasksView(Workspace?.ScopeDefaults()), "Add multiple tasks", 560, 680);
}
