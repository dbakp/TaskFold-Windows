using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Local tasks that can move into a newly signed-in account (the Mac's <c>LocalWorkspaceTransfer</c>). Starter rows are left out
/// and every row gets a new id, so the same PC can feed more than one account.
/// </summary>
public sealed class LocalWorkspaceTransfer
{
    /// <summary>The creates to apply to the account's workspace, parents before children.</summary>
    public List<Mutation> Mutations { get; init; } = [];
    /// <summary>Tasks moved.</summary>
    public int TaskCount { get; init; }
    /// <summary>Projects moved.</summary>
    public int ProjectCount { get; init; }
    /// <summary>Nothing to move.</summary>
    public bool IsEmpty => TaskCount == 0 && ProjectCount == 0;

    /// <summary>"12 tasks and 2 projects".</summary>
    public string Summary
    {
        get
        {
            static string Part(int n, string one) => $"{n} {one}{(n == 1 ? "" : "s")}";
            if (ProjectCount == 0) return Part(TaskCount, "task");
            if (TaskCount == 0) return Part(ProjectCount, "project");
            return Part(TaskCount, "task") + " and " + Part(ProjectCount, "project");
        }
    }

    /// <summary>Plans the copy. Labels the account already has (name to id) are not duplicated; tasks point at the existing label.</summary>
    public static LocalWorkspaceTransfer Plan(Snapshot local, string localAccount, string account, IReadOnlyDictionary<string, string>? existingLabels = null, Func<string>? makeId = null)
    {
        makeId ??= Rec.NewId;
        existingLabels ??= new Dictionary<string, string>();
        var seedProjects = local.RowsOf("projects").Where(p => p.Id().ToLowerInvariant() == Onboarding.ProjectId(localAccount)).Select(p => p.Id().ToLowerInvariant()).ToHashSet();
        var projects = local.RowsOf("projects").Where(p => !seedProjects.Contains(p.Id().ToLowerInvariant())).ToList();
        var tasks = local.RowsOf("tasks").Where(t => !seedProjects.Contains(t.StrOr("project_id").ToLowerInvariant()) && Onboarding.KeyForTask(t.Id(), localAccount) is null).ToList();
        var sections = local.RowsOf("sections").Where(s => !seedProjects.Contains(s.StrOr("project_id").ToLowerInvariant())).ToList();
        var labels = local.RowsOf("labels").Where(l => !existingLabels.ContainsKey(l.StrOr("name"))).ToList();
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in projects.Concat(sections).Concat(labels).Concat(tasks)) ids[row.Id()] = makeId();
        foreach (var l in local.RowsOf("labels")) if (existingLabels.TryGetValue(l.StrOr("name"), out var existing)) ids[l.Id()] = existing;

        List<Mutation> Move(string table, IEnumerable<JsonObject> rows) => rows.Select(row =>
        {
            var copy = row.Clone();
            var id = ids.TryGetValue(row.Id(), out var mapped) ? mapped : makeId();
            copy["id"] = id; copy["user_id"] = account;
            foreach (var field in new[] { "project_id", "section_id", "parent_id" })
            {
                var old = row.StrOr(field);
                if (old.Length > 0) copy[field] = ids.TryGetValue(old, out var next) ? next : null;
            }
            if (table == "tasks") copy["task_generation"] = Rec.NewId();
            // Labels on tasks refer to label ids; follow the new ids (labels that already existed by name keep no link).
            if (table == "tasks" && copy["labels"] is JsonArray ls)
                copy["labels"] = Rec.ArrayOf(ls.Select(l => l?.GetValue<string>() ?? "").Select(l => ids.TryGetValue(l, out var n) ? n : l).Where(l => l.Length > 0));
            return new Mutation { Table = table, RecordId = id, Method = Mutation.Post, Fields = copy };
        }).ToList();

        return new LocalWorkspaceTransfer
        {
            Mutations = [.. Move("projects", projects), .. Move("labels", labels), .. Move("sections", sections), .. Move("tasks", OrderParentsFirst(tasks))],
            TaskCount = tasks.Count, ProjectCount = projects.Count,
        };
    }

    static List<JsonObject> OrderParentsFirst(List<JsonObject> tasks)
    {
        var known = tasks.Select(t => t.Id().ToLowerInvariant()).ToHashSet();
        var depth = new Dictionary<string, int>();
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
