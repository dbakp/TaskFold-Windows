using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One project's access entry in the boundary.</summary>
public sealed record BoundaryProject(string Id, string? TeamId, string Role, bool Archived, bool CanSendTasks)
{
    public bool IsTeam => TeamId is not null;
}

/// <summary>
/// The server's answer to <c>taskfold_workspace_boundary</c>: which projects this account may see,
/// and an opaque access token. If the token changes while tables are being read, the read restarts.
/// This client is personal-workspace only, so team projects (entries with a <c>team_id</c>) and their
/// tasks are hidden locally. They are never touched on the server: absence from the local cache is
/// never turned into a delete.
/// </summary>
public sealed class WorkspaceBoundary
{
    public JsonObject Raw { get; }
    public string Account { get; }
    public string Token { get; }
    public IReadOnlyDictionary<string, BoundaryProject> Projects { get; }

    WorkspaceBoundary(JsonObject raw, string account, string token, Dictionary<string, BoundaryProject> projects)
    {
        Raw = raw; Account = account; Token = token; Projects = projects;
    }

    /// <summary>Projects this client may show and edit: those without a team.</summary>
    public IEnumerable<BoundaryProject> PersonalProjects => Projects.Values.Where(p => !p.IsTeam);
    public IEnumerable<BoundaryProject> TeamProjects => Projects.Values.Where(p => p.IsTeam);
    public bool IsTeamProject(string? id) => id is not null && Projects.TryGetValue(id, out var p) && p.IsTeam;

    /// <summary>Validates and wraps the boundary RPC response. Throws <see cref="FormatException"/> when it is not the protocol-1 shape.</summary>
    public static WorkspaceBoundary Parse(JsonObject raw, string account)
    {
        if (raw.Long("workspace_boundary_protocol") != 1) throw new FormatException("Unsupported workspace boundary protocol.");
        if (raw.Str("account") != account && !string.Equals(raw.Str("account"), account, StringComparison.OrdinalIgnoreCase)) throw new FormatException("The boundary belongs to another account.");
        var token = raw.Str("token") ?? "";
        if (token.Length != 64 || !token.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) throw new FormatException("Invalid boundary token.");
        var projects = new Dictionary<string, BoundaryProject>();
        foreach (var row in raw.Arr("projects") ?? throw new FormatException("Missing projects."))
        {
            if (row is not JsonObject p || p.Str("id") is not { Length: > 0 } id || p.Str("role") is not { } role) throw new FormatException("Invalid project entry.");
            projects[id] = new BoundaryProject(id, p.Str("team_id"), role, p.Bool("archived"), p.Bool("can_send_tasks"));
        }
        return new WorkspaceBoundary(raw, account, token, projects);
    }

    /// <summary>
    /// Client-side filtering after a read (the Mac's <c>TeamWorkspaceCache.filtering</c>, restricted to the
    /// personal workspace): projects in the boundary without a team; tasks in those projects, or personal
    /// tasks (no project) owned by this account; their sections and collaborators; profiles of the people involved.
    /// Row objects are shared with the input, not cloned.
    /// </summary>
    public Dictionary<string, List<JsonObject>> FilterPersonal(Dictionary<string, List<JsonObject>> tables)
    {
        var result = new Dictionary<string, List<JsonObject>>(tables);
        var allowed = new HashSet<string>(PersonalProjects.Select(p => p.Id));
        if (tables.TryGetValue("projects", out var projects)) result["projects"] = projects.Where(r => allowed.Contains(r.Id())).ToList();
        if (tables.TryGetValue("tasks", out var tasks))
            result["tasks"] = tasks.Where(r =>
            {
                var p = r.StrOr("project_id");
                return p.Length == 0 ? r.StrOr("user_id") == Account : allowed.Contains(p);
            }).ToList();
        foreach (var name in new[] { "sections", "project_collaborators" })
            if (tables.TryGetValue(name, out var rows)) result[name] = rows.Where(r => allowed.Contains(r.StrOr("project_id"))).ToList();
        var taskIds = new HashSet<string>((result.GetValueOrDefault("tasks") ?? new()).Select(r => r.Id()));
        if (tables.TryGetValue("task_dependencies", out var deps))
            result["task_dependencies"] = deps.Where(r => taskIds.Contains(r.StrOr("task_id")) && taskIds.Contains(r.StrOr("blocked_by_task_id"))).ToList();
        if (tables.TryGetValue("profiles", out var profiles))
        {
            var people = new HashSet<string> { Account };
            foreach (var name in new[] { "projects", "tasks", "project_collaborators" })
                foreach (var row in result.GetValueOrDefault(name) ?? new())
                    foreach (var key in new[] { "user_id", "assigned_to", "actor_id" })
                        if (row.Str(key) is { Length: > 0 } person) people.Add(person);
            result["profiles"] = profiles.Where(r => people.Contains(r.StrOr("user_id").Length == 0 ? r.Id() : r.StrOr("user_id"))).ToList();
        }
        return result;
    }
}

/// <summary>The outcome of a whole-workspace read.</summary>
public sealed class WorkspaceRead
{
    /// <summary>Rows after boundary filtering: what the local snapshot should hold.</summary>
    public required Dictionary<string, List<JsonObject>> Tables { get; init; }
    /// <summary>Rows exactly as the server returned them.</summary>
    public required Dictionary<string, List<JsonObject>> Raw { get; init; }
    /// <summary>Null when the server has no boundary function (a legacy server).</summary>
    public WorkspaceBoundary? Boundary { get; init; }
}
