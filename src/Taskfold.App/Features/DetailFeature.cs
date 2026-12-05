using Taskfold.App.Services;
using Taskfold.App.Views.Detail;

namespace Taskfold.App.Features;

/// <summary>Registers the task detail editor and its Task-menu commands with the shell.</summary>
public static class DetailFeature
{
    public static void Register()
    {
        Shell.Detail = id => new TaskDetailView(id);

        static bool Open() => TaskDetailView.Current is not null;
        Shell.Add("detail.complete", "Complete Task", "Task", "Ctrl+Enter", () => TaskDetailView.Current?.Complete(), Open);
        Shell.Add("detail.duplicate", "Duplicate Task", "Task", "Ctrl+Shift+D", () => TaskDetailView.Current?.Duplicate(), Open, separator: true);
        Shell.Add("detail.someday", "Move to Someday", "Task", null, () => TaskDetailView.Current?.ToggleSomeday(), Open);
        Shell.Add("detail.title", "Rename Task", "Task", "F2", () => TaskDetailView.Current?.FocusTitle(), Open);
        Shell.Add("detail.delete", "Delete Task…", "Task", null, () => TaskDetailView.Current?.RequestDelete(), Open, separator: true);
    }
}
