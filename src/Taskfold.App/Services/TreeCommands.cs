using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>Indent, outdent and "Make it a task" for one task by id: what the card's menu, the list's keys and the Task menu all run.</summary>
public static class TreeCommands
{
    static AppHost Host => AppHost.Current;

    public static bool CanOutdent(string id) => Host.Find("tasks", id) is { } t && !string.IsNullOrEmpty(t.Str("parent_id"));

    public static bool CanIndent(string id)
    {
        if (Host.Find("tasks", id) is not { } task || task.Bool("completed")) return false;
        var tree = new TaskTree(Host.Rows("tasks"));
        if (tree.ParentId(id) is { } parent) return tree.ChildIds(parent).FindIndex(c => TaskTree.Key(c) == TaskTree.Key(id)) > 0;
        return PreviousRoot(task) is not null;
    }

    /// <summary>The root above this one in the visible order (same project and section, still open), which an indent nests under.</summary>
    public static string? PreviousRoot(JsonObject task)
    {
        var ids = DetailHooks.VisibleTaskIds?.Invoke();
        if (ids is null) return null;
        var tree = new TaskTree(Host.Rows("tasks"));
        string? previous = null;
        foreach (var id in ids)
        {
            if (string.Equals(id, task.Id(), StringComparison.OrdinalIgnoreCase)) return previous;
            if (Host.Find("tasks", id) is not { } row || tree.ParentId(id) is not null || row.Bool("completed")) continue;
            if (row.StrOr("project_id") == task.StrOr("project_id") && row.StrOr("section_id") == task.StrOr("section_id")) previous = id;
        }
        return null;
    }

    static async Task RunAsync(string label, Func<TaskTree, System.Collections.Generic.List<TreeEdit>> make)
    {
        try
        {
            var all = Host.Rows("tasks");
            var edits = TaskTree.Edits(make(new TaskTree(all)), all);
            await TaskActions.Current.RunAsync(edits, label, TaskTree.Inverse(edits, all));
        }
        catch (TaskTreeException e) { Shell.Toast?.Invoke(e.Message); }
    }

    /// <summary>Nests the task under the one above it.</summary>
    public static Task IndentAsync(string id)
        => Host.Find("tasks", id) is { } t && CanIndent(id)
            ? RunAsync("Indented task", tree => tree.Indent(id, tree.ParentId(id) is null ? PreviousRoot(t) : null))
            : Task.CompletedTask;

    /// <summary>Moves the task up one level.</summary>
    public static Task OutdentAsync(string id) => CanOutdent(id) ? RunAsync("Outdented task", tree => tree.Outdent(id)) : Task.CompletedTask;

    /// <summary>Detaches the task from its parent, keeping its own subtasks.</summary>
    public static Task MakeTaskAsync(string id) => CanOutdent(id) ? RunAsync("Made it a task", tree => tree.MakeTask(id)) : Task.CompletedTask;
}
