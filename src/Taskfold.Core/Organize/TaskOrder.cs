using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Task ordering shared by the edits that move or copy whole task trees.</summary>
public static class TaskOrder
{
    /// <summary>
    /// Each parent before its subtasks, otherwise the original order. The server refuses to move a subtask out of its
    /// parent's project, and a parent's move already carries its subtasks.
    /// </summary>
    public static List<JsonObject> ParentsFirst(List<JsonObject> tasks)
    {
        var known = tasks.Select(t => t.Id().ToLowerInvariant()).ToHashSet();
        int Depth(JsonObject t, int guard = 0)
        {
            var parent = t.StrOr("parent_id").ToLowerInvariant();
            if (parent.Length == 0 || !known.Contains(parent) || guard > 12) return 0;
            var p = tasks.First(x => x.Id().ToLowerInvariant() == parent);
            return 1 + Depth(p, guard + 1);
        }
        return tasks.OrderBy(t => Depth(t)).ToList();
    }
}
