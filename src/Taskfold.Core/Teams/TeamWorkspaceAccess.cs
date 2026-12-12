using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A person's role in a team project (the Mac's <c>TeamProjectRole</c>).</summary>
public enum TeamProjectRole { Manager, Editor, Viewer }

/// <summary>
/// What the workspace boundary allows for team projects: which projects belong to which team, the person's role in each, and whether a
/// queued write may be sent (the Mac's <c>TeamWorkspaceCache.canSend</c> and <c>TeamTaskEditorDraft</c> rules). Pure and testable; it
/// holds no session. A creator id never grants anything: only the role the service reported.
/// </summary>
public sealed class TeamWorkspaceAccess
{
    public const string ViewerMessage = "You can read this team project but not change it.";
    public const string UnavailableMessage = "Project access changed. Your draft is still here; reopen the task before saving.";
    public const string CompletionMessage = "This shared task changed before it could be completed. Refresh the list and try again.";
    public const string NeedsOwnActionMessage = "This change needs its own team action. Your draft is still here; no fields have been saved.";

    readonly WorkspaceBoundary _boundary;
    readonly Dictionary<string, string> _knownTeams = new();

    public string Origin { get; }
    public WorkspaceBoundary Boundary => _boundary;
    public string Account => _boundary.Account;

    /// <param name="boundary">The latest boundary.</param>
    /// <param name="origin">The backend origin the account is signed in to.</param>
    /// <param name="pending">Queued writes: a project that held a team edit stays a team project even after access is lost.</param>
    public TeamWorkspaceAccess(WorkspaceBoundary boundary, string origin, IEnumerable<Mutation>? pending = null)
    {
        _boundary = boundary; Origin = origin;
        foreach (var p in boundary.TeamProjects) _knownTeams[p.Id] = p.TeamId!;
        foreach (var m in pending ?? [])
        {
            if (TeamTaskEditScope.Of(m) is { } s && s.Account == boundary.Account && s.Origin == origin) _knownTeams.TryAdd(s.Project, s.Team);
            var commands = new List<TeamCompletion>();
            if (m.Completion is { } one) commands.Add(one);
            if (m.Batch is { } group) commands.AddRange(group.Completions);
            foreach (var c in commands)
                if (c.Scope.Account == boundary.Account && c.Scope.Origin == origin) { _knownTeams.TryAdd(c.Scope.Project, c.Scope.Team); _knownTeams.TryAdd(c.SeriesProject, c.Scope.Team); }
            foreach (var item in m.Batch?.Items ?? [])
                if (TeamTaskEditScope.Of(item) is { } s2 && s2.Account == boundary.Account && s2.Origin == origin) _knownTeams.TryAdd(s2.Project, s2.Team);
        }
    }

    public string? TeamOf(string? projectId) => projectId is not null && _knownTeams.TryGetValue(projectId, out var t) ? t : null;
    public bool IsTeamProject(string? projectId) => TeamOf(projectId) is not null;

    public TeamProjectRole? RoleOf(string? projectId)
        => projectId is not null && _boundary.Projects.TryGetValue(projectId, out var p) && p.IsTeam
            ? p.Role switch { "manager" => TeamProjectRole.Manager, "editor" => TeamProjectRole.Editor, "viewer" => TeamProjectRole.Viewer, _ => null } : null;

    public bool TeamIsActive(string team)
        => _boundary.Raw.Arr("teams")?.OfType<JsonObject>().Any(t => t.Str("id") == team && t.Str("state") == "active") == true;

    /// <summary>
    /// Whether tasks in this team project may be edited here: team editing on, the boundary says the person can send tasks, the project and
    /// team are active, and the role is manager or editor.
    /// </summary>
    public bool CanEditTasks(string? projectId)
        => TeamFeatureFlags.Current.TeamsEnabled && projectId is not null && _boundary.Projects.TryGetValue(projectId, out var p) && p.IsTeam
            && p.CanSendTasks && !p.Archived && p.Role is "manager" or "editor" && TeamIsActive(p.TeamId!);

    /// <summary>The reason a team project's tasks cannot be edited, or null when they can.</summary>
    public string? ReadOnlyReason(string? projectId)
    {
        if (!IsTeamProject(projectId)) return null;
        if (CanEditTasks(projectId)) return null;
        return RoleOf(projectId) == TeamProjectRole.Viewer ? ViewerMessage : UnavailableMessage;
    }

    /// <summary>The scope captured for a new edit in a team project, or null when the project is not editable.</summary>
    public TeamTaskEditScope? ScopeFor(string? projectId)
    {
        if (!CanEditTasks(projectId)) return null;
        return new TeamTaskEditScope(_boundary.Account, Origin, _boundary.Projects[projectId!].TeamId!, projectId!)
        {
            TaskTypesProtocol = _boundary.Raw.Long("task_types_protocol") == 1 ? 1 : null,
            TaskTypeLifecycleProtocol = _boundary.Raw.Long("task_type_lifecycle_protocol") == 1 ? 1 : null,
        };
    }

    bool ScopeAllowed(TeamTaskEditScope s)
        => s.Account == _boundary.Account && s.Origin == Origin && _boundary.Projects.TryGetValue(s.Project, out var p) && p.TeamId == s.Team && p.CanSendTasks;

    /// <summary>A completion needs its task's project to allow sending and its series project to belong to the same team.</summary>
    bool CompletionAllowed(TeamCompletion c)
        => ScopeAllowed(c.Scope) && _boundary.Projects.TryGetValue(c.SeriesProject, out var series) && series.TeamId == c.Scope.Team;

    /// <summary>The Mac's <c>canSend</c>: a scoped write needs the project still to allow sending for that team; an unscoped write must not touch a team project.</summary>
    public bool CanSend(Mutation change, Snapshot snapshot)
    {
        if (change.Completion is { } command) return CompletionAllowed(command);
        if (change.Batch is { } batch)
            return batch.Count > 0 && batch.Account == _boundary.Account && batch.Origin == Origin
                && (batch.IsCompletion ? batch.Completions.All(CompletionAllowed) : batch.Items.All(i => CanSend(i, snapshot)));
        if (change.Method is Mutation.TeamComplete or Mutation.TeamBatch) return false;
        if (TeamTaskEditScope.Of(change) is { } scope) return ScopeAllowed(scope);
        if (change.TeamScope is not null) return false;
        if (change.Table is not ("projects" or "tasks" or "sections" or "project_collaborators")) return true;
        var existing = snapshot.RowsOf(change.Table).FirstOrDefault(r => r.Id() == change.RecordId);
        var projects = change.Table == "projects" ? new[] { change.RecordId } : new[] { change.Fields.Str("project_id"), change.Baseline?.Str("project_id"), existing?.Str("project_id") };
        return !projects.Any(IsTeamProject);
    }

    /// <summary>A patch that only clears completion (the Mac reopens a shared task with a scoped edit; the completion command owns marking one done).</summary>
    static bool IsReopen(Mutation change)
        => change.Fields.Count > 0 && change.Fields.All(f => f.Key is "completed" or "completed_at") && change.Fields["completed"] is JsonValue v
           && v.GetValueKind() == System.Text.Json.JsonValueKind.False && change.Fields["completed_at"] is null;

    /// <summary>
    /// Prepares a write for the queue. Personal writes pass through unchanged. A write inside a team project becomes a scoped team write when
    /// the person may edit there and it only touches fields the team edit RPC accepts; otherwise <paramref name="refusal"/> says why and null is returned.
    /// </summary>
    public Mutation? Scope(Mutation change, JsonObject? existing, string account, out string? refusal)
    {
        refusal = null;
        if (change.Table != "tasks") return change;
        var destination = change.Fields.Str("project_id");
        var current = existing?.Str("project_id") ?? change.Baseline?.Str("project_id");
        var project = destination ?? current;
        if (!IsTeamProject(project) && !IsTeamProject(current)) return change;
        if (existing is not null && change.Fields.ContainsKey("project_id") && (existing.Str("project_id") ?? "") != (destination ?? ""))
        { refusal = "Use “Move shared task…” to move work in or out of a team project."; return null; }
        if (!CanEditTasks(project)) { refusal = ReadOnlyReason(project); return null; }
        if (change.TeamScope is not null) return change;
        if (change.Method == Mutation.Patch && change.Fields.Any(f => !TeamTaskEditScope.EditableFields.Contains(f.Key)) && !IsReopen(change))
        {
            // Completing a shared task is its own command (TeamQueue.Route turns the checkbox into one before this point); reopening is a plain scoped edit.
            refusal = change.Fields.ContainsKey("completed") || change.Fields.ContainsKey("completed_at") ? CompletionMessage : NeedsOwnActionMessage;
            return null;
        }
        if (change.Method == Mutation.Order) { refusal = NeedsOwnActionMessage; return null; }
        if (change.Method == Mutation.Post && !change.InsertOnly) { refusal = NeedsOwnActionMessage; return null; }
        var copy = change.Copy();
        ScopeFor(project)!.Attach(copy);
        return copy;
    }
}

/// <summary>
/// When an inspector's autosave should wait (the Mac's <c>InspectorTextSave</c>). A team task's title and notes commit when the field is left,
/// on Enter, on switching tasks, on closing the inspector and on exit, because every team save is its own reviewed edit and webhook.
/// Other fields (date, priority, assignee...) are discrete edits and save at once; personal tasks keep the debounce.
/// </summary>
public static class InspectorTextSave
{
    public static readonly IReadOnlySet<string> TextKeys = new HashSet<string> { "title", "description" };

    public static bool DefersAutosave(bool isTeamTask, bool textFieldFocused, IReadOnlySet<string> changedKeys)
        => isTeamTask && textFieldFocused && changedKeys.Count > 0 && changedKeys.All(TextKeys.Contains);
}
