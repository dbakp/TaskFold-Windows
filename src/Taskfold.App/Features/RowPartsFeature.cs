using System.Linq;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views;

namespace Taskfold.App.Features;

/// <summary>The keyboard way to a row's hover actions: "Change date…" opens the date popover of the selected task (the menu key opens its "…" menu).</summary>
public static class RowPartsFeature
{
    public static void Register()
        => Shell.Add("task.date", "Change date…", "Task", "Ctrl+Shift+T", () => Workspace?.OpenDateForSelection(), () => Workspace is { SelectedTasks.Count: 1 });

    static WorkspaceView? Workspace => Shell.Window?.GetVisualDescendants().OfType<WorkspaceView>().FirstOrDefault();
}
