using System.Text.Json.Nodes;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// Which team a task's files belong to. The files themselves (list, open, save a copy, add, upload recovery) are
/// <see cref="TaskAttachmentsPanel"/>, which replaced the earlier modal dialog.
/// </summary>
public static class TaskFilesView
{
    /// <summary>The team a task's project belongs to, or null (private and shared projects have no file storage).</summary>
    public static TaskFileTarget? TargetOf(JsonObject task, AppHost host)
    {
        if (task.Str("project_id") is not { Length: > 0 } pid || host.Find("projects", pid) is not { } project || project.Str("team_id") is not { Length: > 0 } team) return null;
        var target = new TaskFileTarget(team.ToLowerInvariant(), pid.ToLowerInvariant(), task.Id().ToLowerInvariant(), task.StrOr("task_generation").ToLowerInvariant());
        return TaskFileTarget.TryParse(target.ToJson());
    }
}
