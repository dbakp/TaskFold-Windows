using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

public enum TeamWorkflowVisibility { Team, Private }

public static class TeamWorkflowVisibilities
{
    public static string Wire(this TeamWorkflowVisibility v) => v == TeamWorkflowVisibility.Team ? "team" : "private";
    public static string Title(this TeamWorkflowVisibility v) => v == TeamWorkflowVisibility.Team ? "Team" : "Private";
    public static TeamWorkflowVisibility? Parse(string? wire) => wire switch { "team" => TeamWorkflowVisibility.Team, "private" => TeamWorkflowVisibility.Private, _ => null };
}

/// <summary>Validators shared by the shared-workflow run types (the Mac's <c>TeamProjectValue</c> where the run uses it).</summary>
public static class TeamWorkflowValue
{
    public const string InvalidMessage = "Review this workflow and its destination again before creating it.";
    public const string PlanInvalidMessage = "The template or destination changed. Review the workflow again before creating it.";
    public const string ProjectsInvalidMessage = "Project access couldn’t be verified. Reload your projects.";
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);
    public static BackendException PlanInvalid => new(BackendErrorKind.InvalidRequest, PlanInvalidMessage);
    public static BackendException ProjectsInvalid => new(BackendErrorKind.InvalidRequest, ProjectsInvalidMessage);

    public static string Id(JsonNode? raw) => raw is JsonValue v && v.TryGetValue<string>(out var s) && TeamValue.IsId(s) ? s : throw Invalid;
    public static string? OptionalId(JsonNode? raw) => raw is null ? null : Id(raw);
    public static double Revision(JsonNode? raw) => TeamTemplateValue.Number(raw) is { } n && double.IsFinite(n) && Math.Floor(n) == n && n >= 1 && n <= 9_007_199_254_740_991 ? n : throw Invalid;
    public static bool IsNull(JsonNode? raw) => raw is null;
    public static int Bytes(JsonNode node) => Encoding.UTF8.GetByteCount(node.ToJsonString(Rec.Compact));

    /// <summary>A task's labels in a shared run: null, or at most 256 non-empty names of at most 1024 UTF-8 bytes (the Mac's <c>TeamTaskLabelsDraft.supported</c>).</summary>
    public static bool LabelsSupported(JsonNode? raw)
        => raw is null || raw is JsonArray a && a.Count <= 256 && a.All(l => l is JsonValue v && v.TryGetValue<string>(out var t) && t.Length > 0 && Encoding.UTF8.GetByteCount(t) <= 1024);

    public static bool Same(JsonNode? a, JsonNode? b) => (a is null && b is null) || Rec.Same(a, b);
}

/// <summary>
/// One project of the team as the project list shows it (the Mac's <c>TeamProjectAccess</c>, limited to what a shared run needs). The
/// context is part of the value: it is never reused in another account, server or team. A creator id never implies these permissions.
/// </summary>
public sealed record TeamWorkflowProject(string Id, string Team, string Account, string Origin, double Revision, double TeamRevision, bool Active, bool SetupPaused,
    TeamProjectRole Role, TeamWorkflowVisibility Visibility, string? Folder, string? Name, bool? Archived, bool? ParentUnavailable, string? Parent)
{
    public bool BelongsTo(string account, string origin, string team) => Account == account && Origin == origin && Team == team;

    internal static TeamWorkflowProject Parse(JsonObject row, double teamRevision, bool active, bool paused, string account, string origin, string team)
    {
        var role = row.Str("role") switch { "manager" => TeamProjectRole.Manager, "editor" => TeamProjectRole.Editor, "viewer" => TeamProjectRole.Viewer, _ => (TeamProjectRole?)null };
        var visibility = TeamWorkflowVisibilities.Parse(row.Str("visibility"));
        if (row["id"] is not JsonValue idv || !idv.TryGetValue<string>(out var id) || !TeamValue.IsId(id) || row.Str("team_id") != team || role is null || visibility is null
            || !TeamTemplateValue.Bool(row["can_edit_tasks"], out var edit) || edit || !TeamTemplateValue.Bool(row["can_manage_access"], out var manage) || manage != (role == TeamProjectRole.Manager)) throw TeamWorkflowValue.ProjectsInvalid;
        bool? archived = null; bool? unavailable = null; string? parent = null;
        var stateKeys = new[] { "project_state_protocol", "is_archived", "ancestor_archived" };
        if (!stateKeys.All(k => !row.ContainsKey(k)))
        {
            if (!TeamTemplateValue.Is(row["project_state_protocol"], 1) || !TeamTemplateValue.Bool(row["is_archived"], out var own) || !TeamTemplateValue.Bool(row["ancestor_archived"], out var inherited)) throw TeamWorkflowValue.ProjectsInvalid;
            archived = own || inherited;
        }
        var hierarchyKeys = new[] { "project_hierarchy_protocol", "parent_id", "parent_unavailable" };
        if (!hierarchyKeys.All(k => !row.ContainsKey(k)))
        {
            if (!TeamTemplateValue.Is(row["project_hierarchy_protocol"], 1) || !TeamTemplateValue.Bool(row["parent_unavailable"], out var gone)) throw TeamWorkflowValue.ProjectsInvalid;
            try { parent = TeamWorkflowValue.OptionalId(row["parent_id"]); } catch (BackendException) { throw TeamWorkflowValue.ProjectsInvalid; }
            if (parent == id || (gone && parent is not null)) throw TeamWorkflowValue.ProjectsInvalid;
            unavailable = gone;
        }
        string? folder;
        try { folder = TeamWorkflowValue.OptionalId(row["folder_id"]); } catch (BackendException) { throw TeamWorkflowValue.ProjectsInvalid; }
        double revision;
        try { revision = TeamWorkflowValue.Revision(row["revision"]); } catch (BackendException) { throw TeamWorkflowValue.ProjectsInvalid; }
        return new TeamWorkflowProject(id, team, account, origin, revision, teamRevision, active, paused, role.Value, visibility.Value, folder,
            TeamOrganizationDetail.Member.Identity(row["name"]), archived, unavailable, parent);
    }
}

/// <summary>One page of the team's projects, in id order, with a continuation cursor.</summary>
public sealed class TeamWorkflowProjectPage
{
    public string Account { get; }
    public string Origin { get; }
    public string Team { get; }
    public IReadOnlyList<TeamWorkflowProject> Projects { get; }
    public string? Next { get; }
    public double TeamRevision { get; }
    public bool Active { get; }
    public bool SetupPaused { get; }

    public TeamWorkflowProjectPage(JsonObject root, string account, string origin, string team, string? after = null, int limit = 50)
    {
        if (!TeamValue.IsId(account) || !TeamValue.IsId(team) || !TeamTemplateValue.Is(root["protocol"], 1) || root.Str("account") != account || root.Str("team_id") != team
            || root.Str("team_state") is not ("active" or "archived") || !TeamTemplateValue.Bool(root["setup_paused"], out var paused)
            || limit is < 1 or > 100 || (after is not null && !TeamValue.IsId(after)) || !TeamTemplateValue.Bool(root["task_writes_enabled"], out var writes) || writes
            || root["projects"] is not JsonArray values || values.Count > limit) throw TeamWorkflowValue.ProjectsInvalid;
        double revision;
        try { revision = TeamWorkflowValue.Revision(root["team_revision"]); } catch (BackendException) { throw TeamWorkflowValue.ProjectsInvalid; }
        var active = root.Str("team_state") == "active";
        var rows = values.Select(v => v is JsonObject o ? TeamWorkflowProject.Parse(o, revision, active, paused, account, origin, team) : throw TeamWorkflowValue.ProjectsInvalid).ToList();
        var ids = rows.Select(r => r.Id).ToList();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count || !ids.SequenceEqual(ids.Order(StringComparer.Ordinal)) || (after is not null && ids.Any(i => string.CompareOrdinal(i, after) <= 0))) throw TeamWorkflowValue.ProjectsInvalid;
        string? cursor;
        try { cursor = TeamWorkflowValue.OptionalId(root["next_cursor"]); } catch (BackendException) { throw TeamWorkflowValue.ProjectsInvalid; }
        if (cursor is not null && (rows.Count != limit || cursor != ids[^1])) throw TeamWorkflowValue.ProjectsInvalid;
        Account = account; Origin = origin; Team = team; Projects = rows; Next = cursor; TeamRevision = revision; Active = active; SetupPaused = paused;
    }
}

/// <summary>A shared workflow's template tree is sent as nested <c>subtasks</c>; the server creates every node as a child row (the Mac's <c>TeamWorkflowTree</c>).</summary>
public static class TeamWorkflowTree
{
    public static List<JsonObject> Nodes(JsonNode? value)
    {
        var result = new List<JsonObject>(); var ids = new HashSet<string>();
        void Walk(JsonNode? node, int depth)
        {
            if (node is not JsonArray rows) throw TeamTaskEditScope.Invalid;
            if (rows.Count > 0 && depth > 24) throw TeamTaskEditScope.Invalid;
            foreach (var row in rows)
            {
                if (row is not JsonObject fields || fields["id"] is not JsonValue v || !v.TryGetValue<string>(out var id) || id.Length == 0 || Encoding.UTF8.GetByteCount(id) > 128 || !ids.Add(id) || result.Count >= 1000) throw TeamTaskEditScope.Invalid;
                result.Add(fields);
                if (fields["subtasks"] is { } children) Walk(children, depth + 1);
            }
        }
        Walk(value, 1);
        return result;
    }
}

/// <summary>Where a workflow comes from: one of the person's own templates, or a reviewed team template.</summary>
public sealed class TeamWorkflowSource
{
    public JsonObject? Personal { get; }
    public TeamTemplateDetail? Shared { get; }
    TeamWorkflowSource(JsonObject? personal, TeamTemplateDetail? shared) { Personal = personal; Shared = shared; }
    public static TeamWorkflowSource FromPersonal(JsonObject row) => new(row, null);
    public static TeamWorkflowSource FromShared(TeamTemplateDetail detail) => new(null, detail);
    public bool IsShared => Shared is not null;
    public JsonObject Document => Personal is not null ? (JsonObject)(Personal["document"] ?? throw TeamWorkflowValue.PlanInvalid) : Shared!.Document;
    public string Id => Personal?.Str("id") ?? Shared!.Metadata.Id;
    public string Name => Personal?.Str("name") ?? Shared!.Metadata.Name;
    public bool Same(TeamWorkflowSource other)
        => (Personal is not null && other.Personal is not null && Rec.Same(Personal, other.Personal)) || (Shared is not null && Shared.Equals(other.Shared));
}

/// <summary>Where the work goes: a new project (with its visibility, folder and optional parent) or an existing one.</summary>
public sealed class TeamWorkflowDestination
{
    public TeamWorkflowProject? Project { get; }
    public TeamWorkflowVisibility Visibility { get; }
    public string? Folder { get; }
    public TeamWorkflowProject? Parent { get; }
    public bool IsNew => Project is null;
    TeamWorkflowDestination(TeamWorkflowProject? project, TeamWorkflowVisibility visibility, string? folder, TeamWorkflowProject? parent) { Project = project; Visibility = visibility; Folder = folder; Parent = parent; }
    public static TeamWorkflowDestination NewProject(TeamWorkflowVisibility visibility, string? folder = null, TeamWorkflowProject? parent = null) => new(null, visibility, folder, parent);
    public static TeamWorkflowDestination Existing(TeamWorkflowProject project) => new(project, TeamWorkflowVisibility.Team, null, null);
    public bool Same(TeamWorkflowDestination other) => Project == other.Project && Visibility == other.Visibility && Folder == other.Folder && Parent == other.Parent;
}

/// <summary>One group of created tasks in its list order: a project and optional section, with the task ids in order.</summary>
public sealed record TeamWorkflowOrder(string Project, string? Section, IReadOnlyList<string> Tasks)
{
    public string Key => "group:" + Project + ":" + (Section ?? "none");
}

/// <summary>
/// The frozen preview of a shared workflow run (the Mac's <c>TeamWorkflowRunPlan</c>): content rows, deliberately not personal mutations,
/// so a caller cannot commit a partial shared run through the personal writer. The service re-checks live authority.
/// </summary>
public sealed class TeamWorkflowRunPlan
{
    public const string HeadingClientUnavailableMessage = "Creating shared workflows with headings isn’t available in this app version. Your template is unchanged.";
    public const string HeadingWorkspaceUnavailableMessage = "Headings aren’t available in this shared workspace yet. Your template is unchanged.";
    public const string RepeatingChecklistMessage = "Repeating checklist items need a newer shared-workflow format. The template is unchanged.";
    static readonly HashSet<string> ChildFields = ["is_heading", "id", "title", "description", "completed", "completed_at", "priority", "due_date", "due_time", "deadline_date", "duration_minutes", "time_zone", "labels", "subtasks"];

    public string Account { get; }
    public string Origin { get; }
    public TeamOrganization Team { get; }
    public TeamWorkflowSource Source { get; }
    public bool SupportsHeadings { get; }
    public TeamWorkflowDestination Destination { get; }
    public string Run { get; }
    public IReadOnlyList<JsonObject> Projects { get; }
    public IReadOnlyList<JsonObject> Sections { get; }
    public IReadOnlyList<JsonObject> Tasks { get; }
    public IReadOnlyList<TeamWorkflowOrder> Orders { get; }
    public ProjectTemplate Definition { get; }
    /// <summary>The name given to a new project (trimmed); empty for an existing destination.</summary>
    public string Name { get; }

    /// <summary>"1 project · 3 sections · 12 tasks · 4 checklist items · 2 headings", skipping what is zero.</summary>
    public string ContentsSummary
    {
        get
        {
            int roots = 0, checklist = 0, headings = 0;
            foreach (var row in Tasks)
            {
                if (ProjectTemplate.KindOf(row) == "heading") headings++; else roots++;
                foreach (var child in SafeNodes(row["subtasks"])) { if (ProjectTemplate.KindOf(child) == "heading") headings++; else checklist++; }
            }
            var groups = new (int Count, string Noun)[] { (Projects.Count, "project"), (Sections.Count, "section"), (roots, "task"), (checklist, "checklist item"), (headings, "heading") };
            return string.Join(" · ", groups.Where(g => g.Count > 0).Select(g => g.Count.ToString(CultureInfo.InvariantCulture) + " " + g.Noun + (g.Count == 1 ? "" : "s")));
        }
    }

    static List<JsonObject> SafeNodes(JsonNode? tree) { try { return TeamWorkflowTree.Nodes(tree); } catch (BackendException) { return []; } }
    public override string ToString() => "Private shared workflow run preview";

    public TeamWorkflowRunPlan(TeamWorkflowSource source, string account, string origin, TeamOrganization team, TeamWorkflowDestination destination, string name,
        DateOnly? start = null, string? run = null, DateTimeOffset? createdAt = null, bool supportsHeadings = false, ProjectTemplateHooks? hooks = null)
    {
        try { TeamOrganizationValue.Scope(account, origin); } catch (BackendException) { throw TeamWorkflowValue.PlanInvalid; }
        run = (run ?? Rec.NewId()).ToLowerInvariant();
        var created = createdAt ?? DateTimeOffset.UtcNow;
        if (team.Archived || !TeamValue.IsId(run)) throw TeamWorkflowValue.PlanInvalid;
        if (source.Personal is { } personal)
        {
            if (!TeamValue.IsId(personal.Id()) || personal.Str("user_id") != account || personal.ContainsKey("team_id") && personal["team_id"] is not null) throw TeamWorkflowValue.PlanInvalid;
        }
        else if (source.Shared!.Scope.Account != account || source.Shared.Scope.Origin != origin) throw TeamWorkflowValue.PlanInvalid;
        ProjectTemplate definition;
        try { definition = new ProjectTemplate(source.Document, hooks); } catch (FeatureFailure) { throw TeamWorkflowValue.PlanInvalid; }
        if (definition.RequiresHeadingSupport && !supportsHeadings) throw TeamWorkflowValue.PlanInvalid;
        string target;
        if (destination.IsNew)
        {
            if (definition.Kind != ProjectTemplateKind.Project || team.Role == TeamOrganizationRole.Guest || (destination.Folder is not null && !TeamValue.IsId(destination.Folder))) throw TeamWorkflowValue.PlanInvalid;
            if (destination.Parent is { } parent
                && !(parent.BelongsTo(account, origin, team.Id) && parent.Role == TeamProjectRole.Manager && parent.Active && !parent.SetupPaused && parent.TeamRevision == team.Revision
                    && parent.Archived == false && parent.ParentUnavailable == false)) throw TeamWorkflowValue.PlanInvalid;
            name = name.Trim();
            if (!TeamOrganizationValue.ValidName(name)) throw TeamWorkflowValue.PlanInvalid;
            target = "";
        }
        else
        {
            var access = destination.Project!;
            if (definition.Kind == ProjectTemplateKind.Project || !access.BelongsTo(account, origin, team.Id) || !access.Active || access.SetupPaused || access.TeamRevision != team.Revision
                || access.Role == TeamProjectRole.Viewer || access.Archived != false || access.ParentUnavailable != false) throw TeamWorkflowValue.PlanInvalid;
            target = access.Id; name = "";
        }
        List<Mutation> changes;
        try { changes = definition.Instantiate(account, name.Length > 0 ? name : "Workflow", target, start, null, run, nestSubtasks: true, now: created); }
        catch (FeatureFailure) { throw TeamWorkflowValue.PlanInvalid; }
        var stamp = created.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        JsonObject Task(JsonObject row, JsonObject original, bool child)
        {
            if (child && original.Bool("is_recurring")) throw new BackendException(BackendErrorKind.InvalidRequest, RepeatingChecklistMessage);
            row = row.Clone();
            var labels = new JsonArray((original.Arr("labels") ?? []).Select(l => l is JsonObject o ? o["name"]?.DeepClone() : null).ToArray());
            if (!TeamWorkflowValue.LabelsSupported(labels)) throw TeamWorkflowValue.PlanInvalid;
            row["labels"] = labels;
            row["created_at"] = stamp;
            var kids = (row.Arr("subtasks") ?? []).OfType<JsonObject>().ToList(); var originals = (original.Arr("subtasks") ?? []).OfType<JsonObject>().ToList();
            if (kids.Count != originals.Count) throw TeamWorkflowValue.PlanInvalid;
            row["subtasks"] = new JsonArray(kids.Zip(originals, (k, o) => (JsonNode?)Task(k, o, true)).ToArray());
            if (child) foreach (var key in row.Select(p => p.Key).Where(k => !ChildFields.Contains(k)).ToList()) row.Remove(key);
            return row;
        }

        var projectRows = new List<JsonObject>(); var sectionRows = new List<JsonObject>(); var taskRows = new List<JsonObject>(); var orderRows = new List<TeamWorkflowOrder>();
        var sourceIndex = 0;
        foreach (var change in changes)
        {
            var row = change.Fields.Clone();
            switch (change.Table)
            {
                case "projects":
                    if (!destination.IsNew) throw TeamWorkflowValue.PlanInvalid;
                    row["team_id"] = team.Id; row["visibility"] = destination.Visibility.Wire();
                    projectRows.Add(row); break;
                case "sections": sectionRows.Add(row); break;
                case "tasks":
                    if (sourceIndex >= definition.Tasks.Count) throw TeamWorkflowValue.PlanInvalid;
                    row = Task(row, definition.Tasks[sourceIndex], false);
                    var scope = Scope(account, origin, team.Id, row.StrOr("project_id"), supportsHeadings);
                    var nonce = WorkspaceBackup.StableId("template-checklist:" + run, row.Id());
                    var mutation = new Mutation { Id = nonce, Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row.Clone(), InsertOnly = true };
                    _ = scope.LifecycleBody(mutation);
                    _ = TeamWorkflowTree.Nodes(mutation.Fields["subtasks"] ?? new JsonArray());
                    taskRows.Add(mutation.Fields.Clone()); sourceIndex++; break;
                case "view_orders":
                    var ids = (row.Arr("ids") ?? []).Select(i => i?.GetValue<string>() ?? "").ToList();
                    if (ids.Count == 0 || taskRows.FirstOrDefault(t => t.Id() == ids[0]) is not { } first) throw TeamWorkflowValue.PlanInvalid;
                    orderRows.Add(new TeamWorkflowOrder(first.StrOr("project_id"), first["section_id"] is null ? null : first.StrOr("section_id"), ids)); break;
                case "labels": break; // Shared labels are inline names, never catalog writes.
                default: throw TeamWorkflowValue.PlanInvalid;
            }
        }
        if (sourceIndex != definition.Tasks.Count) throw TeamWorkflowValue.PlanInvalid;
        // A one-task template has no personal order mutation; its shared command still needs an explicit append group.
        if (definition.Kind == ProjectTemplateKind.Task && taskRows.Count > 0) orderRows = [new TeamWorkflowOrder(taskRows[0].StrOr("project_id"), null, [taskRows[0].Id()])];
        var identities = projectRows.Concat(sectionRows).Concat(taskRows).Select(r => r.Id()).ToList();
        if (identities.Distinct(StringComparer.Ordinal).Count() != identities.Count || !identities.All(TeamValue.IsId) || identities.Any(i => i == target)
            || TeamWorkflowValue.Bytes(new JsonArray(projectRows.Concat(sectionRows).Concat(taskRows).Select(r => (JsonNode?)r.Clone()).ToArray())) > 2_000_000) throw TeamWorkflowValue.PlanInvalid;
        Account = account; Origin = origin; Team = team; Source = source; SupportsHeadings = definition.RequiresHeadingSupport; Destination = destination; Run = run; Name = name;
        Projects = projectRows; Sections = sectionRows; Tasks = taskRows; Orders = orderRows; Definition = definition;
    }

    internal static TeamTaskEditScope Scope(string account, string origin, string team, string project, bool headings)
        => new(account, origin, team, project) { TaskTypesProtocol = headings ? 1 : null, TaskTypeLifecycleProtocol = headings ? 1 : null };

    /// <summary>Freezes the actor's existing group orders with the reviewed rows. The caller must save this exact envelope before sending it.</summary>
    public JsonObject RequestBody(IReadOnlyDictionary<string, List<string>> baseOrders)
    {
        var keys = Orders.Select(o => o.Key).ToList();
        var taskIds = Tasks.Select(t => t.Id()).ToHashSet();
        if (keys.Distinct().Count() != keys.Count || !baseOrders.Keys.ToHashSet().SetEquals(keys)
            || baseOrders.Values.Any(v => v.Count > 10000 || v.Distinct().Count() != v.Count || !v.All(TeamValue.IsId) || v.Any(taskIds.Contains))) throw TeamWorkflowValue.PlanInvalid;
        var source = Source.Personal is { } personal
            ? new JsonObject { ["kind"] = "personal", ["id"] = personal.Id(), ["team_id"] = null, ["revision"] = null, ["document"] = Source.Document.DeepClone() }
            : new JsonObject { ["kind"] = "shared", ["id"] = Source.Shared!.Metadata.Id, ["team_id"] = Source.Shared.Scope.Team, ["revision"] = Source.Shared.Metadata.Revision, ["document"] = Source.Document.DeepClone() };
        var target = new JsonObject { ["project_id"] = null, ["revision"] = null, ["visibility"] = null, ["folder_id"] = null, ["parent_id"] = null, ["parent_revision"] = null };
        if (Destination.IsNew)
        {
            target["mode"] = "new"; target["visibility"] = Destination.Visibility.Wire(); target["folder_id"] = Destination.Folder;
            target["parent_id"] = Destination.Parent?.Id; target["parent_revision"] = Destination.Parent?.Revision;
        }
        else { target["mode"] = "project"; target["project_id"] = Destination.Project!.Id; target["revision"] = Destination.Project.Revision; }
        var body = new JsonObject
        {
            ["team_id"] = Team.Id, ["team_revision"] = Team.Revision, ["request_id"] = Run, ["source"] = source, ["destination"] = target,
            ["projects"] = new JsonArray(Projects.Select(p => (JsonNode?)p.Clone()).ToArray()), ["sections"] = new JsonArray(Sections.Select(p => (JsonNode?)p.Clone()).ToArray()),
            ["tasks"] = new JsonArray(Tasks.Select(p => (JsonNode?)p.Clone()).ToArray()),
            ["orders"] = new JsonArray(Orders.Select(o => (JsonNode?)new JsonObject
            {
                ["project_id"] = o.Project, ["section_id"] = o.Section, ["base_ids"] = Rec.ArrayOf(baseOrders[o.Key]), ["task_ids"] = Rec.ArrayOf(o.Tasks),
            }).ToArray()),
        };
        if (SupportsHeadings) body["workflow_types_protocol"] = 1;
        if (TeamWorkflowValue.Bytes(body) > 4_200_000) throw TeamWorkflowValue.PlanInvalid;
        return body;
    }

    /// <summary>Compares the complete fresh review, not just a project id. The service rechecks live authority itself.</summary>
    public void Verify(TeamWorkflowSource source, TeamOrganization team, TeamWorkflowDestination destination)
    {
        if (!Source.Same(source) || Team != team || !Destination.Same(destination)) throw TeamWorkflowValue.PlanInvalid;
    }
}

/// <summary>The saved-request vault entry for one shared workflow run.</summary>
public sealed class TeamWorkflowRunReceipt(JsonObject raw) : IEquatable<TeamWorkflowRunReceipt>
{
    public JsonObject Raw { get; } = raw;
    public bool Replayed => Raw["replayed"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    public bool Equals(TeamWorkflowRunReceipt? other) => other is not null && Rec.Same(Raw, other.Raw);
    public override bool Equals(object? obj) => Equals(obj as TeamWorkflowRunReceipt);
    public override int GetHashCode() => Raw.Str("request_id")?.GetHashCode() ?? 0;
}

/// <summary>
/// The reviewed request of one shared workflow run (the Mac's <c>TeamWorkflowRunCommand</c>): saved before sending and replayed
/// unchanged. The whole body is validated again here, whether it was just planned or read back from the vault.
/// </summary>
public sealed class TeamWorkflowRunCommand : IEquatable<TeamWorkflowRunCommand>
{
    public const string StoragePrefix = "team-workflow-run-command-v1.";
    public const int MaximumStoredBytes = 4_300_000;
    public static BackendException Invalid => TeamWorkflowValue.Invalid;
    static readonly HashSet<string> ProjectKeys = ["id", "user_id", "name", "description", "color", "parent_id", "order_index", "is_archived", "team_id", "visibility"];
    static readonly HashSet<string> SectionKeys = ["id", "user_id", "name", "project_id", "order_index"];
    static readonly HashSet<string> ChildKeys = ["is_heading", "id", "title", "description", "completed", "completed_at", "priority", "due_date", "due_time", "deadline_date", "duration_minutes", "time_zone", "labels", "subtasks"];

    public string Account { get; }
    public string Origin { get; }
    public JsonObject Body { get; }
    public string Id => Body.Str("request_id")!;
    public string Team => Body.Str("team_id")!;

    public static TeamWorkflowRunCommand From(TeamWorkflowRunPlan plan, IReadOnlyDictionary<string, List<string>> baseOrders, ProjectTemplateHooks? hooks = null)
        => new(plan.Account, plan.Origin, plan.RequestBody(baseOrders), hooks);

    public TeamWorkflowRunCommand(string account, string origin, JsonObject body, ProjectTemplateHooks? hooks = null)
    {
        try { TeamOrganizationValue.Scope(account, origin); } catch (BackendException) { throw Invalid; }
        var keys = new HashSet<string> { "team_id", "request_id", "team_revision", "source", "destination", "projects", "sections", "tasks", "orders" };
        if (body.ContainsKey("workflow_types_protocol")) keys.Add("workflow_types_protocol");
        if (!keys.SetEquals(body.Select(p => p.Key)) || TeamWorkflowValue.Bytes(body) > 4_200_000) throw Invalid;
        var team = TeamWorkflowValue.Id(body["team_id"]); _ = TeamWorkflowValue.Id(body["request_id"]); _ = TeamWorkflowValue.Revision(body["team_revision"]);
        if (body["source"] is not JsonObject source || !TeamTemplateValue.Keys(source, "kind", "id", "team_id", "revision", "document") || source["document"] is not JsonObject document) throw Invalid;
        _ = TeamWorkflowValue.Id(source["id"]);
        ProjectTemplate definition;
        try { definition = new ProjectTemplate(document, hooks); } catch (FeatureFailure) { throw Invalid; }
        if (definition.RequiresHeadingSupport ? !TeamTemplateValue.Is(body["workflow_types_protocol"], 1) : body.ContainsKey("workflow_types_protocol")) throw Invalid;
        switch (source.Str("kind"))
        {
            case "personal": if (source["team_id"] is not null || source["revision"] is not null) throw Invalid; break;
            case "shared": _ = TeamWorkflowValue.Id(source["team_id"]); _ = TeamWorkflowValue.Revision(source["revision"]); break;
            default: throw Invalid;
        }
        if (body["destination"] is not JsonObject target || !TeamTemplateValue.Keys(target, "mode", "project_id", "revision", "visibility", "folder_id", "parent_id", "parent_revision")) throw Invalid;
        bool creating;
        switch (target.Str("mode"))
        {
            case "new":
                creating = true;
                if (definition.Kind != ProjectTemplateKind.Project || target["project_id"] is not null || target["revision"] is not null || target.Str("visibility") is not ("team" or "private")) throw Invalid;
                _ = TeamWorkflowValue.OptionalId(target["folder_id"]);
                if (TeamWorkflowValue.OptionalId(target["parent_id"]) is not null) _ = TeamWorkflowValue.Revision(target["parent_revision"]);
                else if (target["parent_revision"] is not null) throw Invalid;
                break;
            case "project":
                creating = false;
                if (definition.Kind == ProjectTemplateKind.Project || new[] { "visibility", "folder_id", "parent_id", "parent_revision" }.Any(k => target[k] is not null)) throw Invalid;
                _ = TeamWorkflowValue.Id(target["project_id"]); _ = TeamWorkflowValue.Revision(target["revision"]);
                break;
            default: throw Invalid;
        }
        var projects = Rows(body["projects"], 1000); var sections = Rows(body["sections"], 5000); var tasks = Rows(body["tasks"], 5000);
        if (projects.Count != (creating ? definition.Projects.Count : 0) || sections.Count != definition.Sections.Count || tasks.Count != definition.Tasks.Count
            || projects.Count + sections.Count + tasks.Count is < 1 or > 2000) throw Invalid;
        var projectIds = new HashSet<string>(); var sectionIds = new HashSet<string>(); var taskIds = new HashSet<string>();
        foreach (var row in projects)
        {
            var id = TeamWorkflowValue.Id(row["id"]);
            if (!row.Select(p => p.Key).All(ProjectKeys.Contains) || !projectIds.Add(id) || row.Str("user_id") != account || row.Str("team_id") != team
                || !TeamWorkflowValue.Same(row["visibility"], target["visibility"]) || !(row["is_archived"] is JsonValue av && av.TryGetValue<bool>(out var archived) && !archived)
                || !(row["parent_id"] is null || projectIds.Contains(row.Str("parent_id") ?? "")) || row.Str("parent_id") == id) throw Invalid;
            _ = NameOf(row["name"]);
        }
        var targets = creating ? projectIds : [target.Str("project_id")!];
        foreach (var row in sections)
        {
            var id = TeamWorkflowValue.Id(row["id"]);
            if (!row.Select(p => p.Key).All(SectionKeys.Contains) || !sectionIds.Add(id) || row.Str("user_id") != account || !targets.Contains(row.Str("project_id") ?? "")) throw Invalid;
            _ = NameOf(row["name"]);
        }
        var allowed = TeamTaskEditScope.Fields.Concat(["id", "user_id", "project_id", "task_generation", "completion_version", "created_at", "completed_at", "attachments", "comments", "reminders", "recurrence_end_date", "subtasks"]).ToHashSet();
        foreach (var row in tasks)
        {
            var id = TeamWorkflowValue.Id(row["id"]); _ = TeamWorkflowValue.Id(row["task_generation"]);
            var title = row.Str("title");
            if (!row.Select(p => p.Key).All(allowed.Contains) || title is null || title.Trim().Length == 0 || title.Length > 10000 || !taskIds.Add(id) || row.Str("user_id") != account
                || !targets.Contains(row.Str("project_id") ?? "") || !(row["completed"] is JsonValue cv && cv.TryGetValue<bool>(out var done) && !done) || !TeamTemplateValue.Is(row["completion_version"], 0)
                || !(row["section_id"] is null || sections.Any(s => TeamWorkflowValue.Same(s["id"], row["section_id"]) && TeamWorkflowValue.Same(s["project_id"], row["project_id"])))
                || !TeamWorkflowValue.LabelsSupported(row["labels"]) || new[] { "assigned_to", "completed_at" }.Any(k => row[k] is not null)
                || new[] { "attachments", "comments" }.Any(k => row[k] is not null && !(row[k] is JsonArray ea && ea.Count == 0))) throw Invalid;
            var scope = TeamWorkflowRunPlan.Scope(account, origin, team, row.Str("project_id")!, definition.RequiresHeadingSupport);
            var mutation = new Mutation { Id = Rec.NewId(), Table = "tasks", RecordId = id, Method = Mutation.Post, Fields = row.Clone(), InsertOnly = true };
            try { _ = scope.LifecycleBody(mutation); } catch (BackendException) { throw Invalid; }
            List<JsonObject> children;
            try { children = TeamWorkflowTree.Nodes(row["subtasks"] ?? new JsonArray()); } catch (BackendException) { throw Invalid; }
            foreach (var child in children)
            {
                var childTitle = child.Str("title");
                if (!child.Select(p => p.Key).All(ChildKeys.Contains) || !(child["completed"] is JsonValue chv && chv.TryGetValue<bool>(out var childDone) && !childDone) || child["completed_at"] is not null
                    || childTitle is null || childTitle.Trim().Length == 0 || !TeamWorkflowValue.LabelsSupported(child["labels"])) throw Invalid;
            }
        }
        if (definition.RequiresHeadingSupport && !definition.Tasks.Zip(tasks, SameTypes).All(x => x)) throw Invalid;
        if (projectIds.Overlaps(sectionIds) || projectIds.Overlaps(taskIds) || sectionIds.Overlaps(taskIds)) throw Invalid;
        var orders = Rows(body["orders"], 5000);
        var grouped = new HashSet<string>(); var ordered = new HashSet<string>();
        foreach (var order in orders)
        {
            if (!TeamTemplateValue.Keys(order, "project_id", "section_id", "base_ids", "task_ids")) throw Invalid;
            var project = TeamWorkflowValue.Id(order["project_id"]); var section = TeamWorkflowValue.OptionalId(order["section_id"]);
            if (!targets.Contains(project) || !grouped.Add(project + ":" + (section ?? "none")) || order["base_ids"] is not JsonArray baseIds || baseIds.Count > 10000
                || baseIds.Select(b => b?.ToString()).Distinct().Count() != baseIds.Count || order["task_ids"] is not JsonArray added || added.Count == 0) throw Invalid;
            foreach (var value in baseIds) if (taskIds.Contains(TeamWorkflowValue.Id(value))) throw Invalid;
            foreach (var value in added)
            {
                var id = TeamWorkflowValue.Id(value);
                if (!ordered.Add(id) || !taskIds.Contains(id) || !tasks.Any(t => t.Str("id") == id && t.Str("project_id") == project && (section is null ? t["section_id"] is null : t.Str("section_id") == section))) throw Invalid;
            }
        }
        if (!ordered.SetEquals(taskIds)) throw Invalid;
        Account = account; Origin = origin; Body = (JsonObject)body.DeepClone();
    }

    static bool SameTypes(JsonObject source, JsonObject row)
    {
        var a = (source.Arr("subtasks") ?? []).OfType<JsonObject>().ToList(); var b = (row.Arr("subtasks") ?? []).OfType<JsonObject>().ToList();
        return TeamWorkflowValue.Same(source["is_heading"], row["is_heading"]) && a.Count == b.Count && a.Zip(b, SameTypes).All(x => x);
    }

    static List<JsonObject> Rows(JsonNode? raw, int limit) => raw is JsonArray a && a.Count <= limit ? a.Select(n => n as JsonObject ?? throw Invalid).ToList() : throw Invalid;
    static string NameOf(JsonNode? raw) => raw is JsonValue v && v.TryGetValue<string>(out var s) && TeamOrganizationValue.ValidName(s) ? s : throw Invalid;

    public string ToJson() => new JsonObject { ["account"] = Account, ["origin"] = Origin, ["body"] = Body.Clone() }.ToJsonString(Rec.Compact);

    public static TeamWorkflowRunCommand FromJson(string json, ProjectTemplateHooks? hooks = null)
    {
        try
        {
            var o = Rec.ParseObject(json);
            if (!TeamTemplateValue.Keys(o, "account", "origin", "body") || o["body"] is not JsonObject body || o.Str("account") is not { } account || o.Str("origin") is not { } origin) throw Invalid;
            return new TeamWorkflowRunCommand(account, origin, body, hooks);
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidOperationException) { throw Invalid; }
    }

    /// <summary>The receipt, only when it matches this command exactly: the same request, projects, sections and tasks (id, generation, project).</summary>
    public TeamWorkflowRunReceipt Confirmed(JsonObject raw)
    {
        var expected = new JsonArray(Body.Arr("tasks")!.Select(t => (JsonNode?)new JsonObject { ["id"] = t!["id"]!.DeepClone(), ["generation"] = t["task_generation"]!.DeepClone(), ["project_id"] = t["project_id"]!.DeepClone() }).ToArray());
        var keys = new HashSet<string> { "run_protocol", "account", "team_id", "request_id", "projects", "sections", "tasks", "replayed" };
        if (Body.ContainsKey("workflow_types_protocol"))
        {
            keys.Add("workflow_types_protocol");
            if (!TeamTemplateValue.Is(raw["workflow_types_protocol"], 1)) throw Invalid;
        }
        JsonArray Ids(string key) => new(Body.Arr(key)!.Select(r => (JsonNode?)r!["id"]!.DeepClone()).ToArray());
        if (!keys.SetEquals(raw.Select(p => p.Key)) || !TeamTemplateValue.Is(raw["run_protocol"], 1) || raw.Str("account") != Account || raw.Str("team_id") != Team || raw.Str("request_id") != Id
            || !Rec.Same(raw["projects"], Ids("projects")) || !Rec.Same(raw["sections"], Ids("sections")) || !Rec.Same(raw["tasks"], expected) || !TeamTemplateValue.Bool(raw["replayed"], out _)) throw Invalid;
        return new TeamWorkflowRunReceipt((JsonObject)raw.DeepClone());
    }

    public bool Equals(TeamWorkflowRunCommand? other) => other is not null && Account == other.Account && Origin == other.Origin && Rec.Same(Body, other.Body);
    public override bool Equals(object? obj) => Equals(obj as TeamWorkflowRunCommand);
    public override int GetHashCode() => Id.GetHashCode();
    public override string ToString() => "Private shared workflow request";
}

/// <summary>The network side of a shared run, behind an interface so screens, previews and tests never reach the hosted service.</summary>
public interface ITeamWorkflowRunService
{
    string Account { get; }
    string Origin { get; }
    Task<string> FenceAsync(CancellationToken ct = default);
    Task<TeamOrganizationOverview> OverviewAsync(CancellationToken ct = default);
    Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default);
    Task<TeamWorkflowProjectPage> ProjectPageAsync(string team, string? after = null, CancellationToken ct = default);
    /// <summary>One of the person's own templates, read for a run: <c>{id, user_id, name, document}</c>.</summary>
    Task<JsonObject> PersonalSourceAsync(string id, CancellationToken ct = default);
    /// <summary>The person's current order of every group the plan appends to, keyed <c>group:{project}:{section|none}</c>.</summary>
    Task<Dictionary<string, List<string>>> BaseOrdersAsync(TeamWorkflowRunPlan plan, CancellationToken ct = default);
    Task<TeamWorkflowRunReceipt> RunAsync(TeamWorkflowRunCommand command, CancellationToken ct = default);
    /// <summary>True when this workspace accepts heading rows in shared work (boundary <c>task_types_protocol</c> and <c>task_type_lifecycle_protocol</c> are 1).</summary>
    Task<bool> SupportsHeadingsAsync(CancellationToken ct = default);
}

/// <summary>
/// The hosted run, as the Mac's <c>Backend.workflowRun</c>: <c>POST /rest/v1/rpc/taskfold_team_workflow_run</c> with <c>{"_body": body}</c>, an answer of at most
/// 1 MB, no caching. A refusal other than sign-in is reported as <see cref="TeamWorkflowValue.Invalid"/>, never with server text.
/// </summary>
public sealed class TeamWorkflowRunClient : ITeamWorkflowRunService
{
    public const string Function = "taskfold_team_workflow_run";
    public const int MaximumBytes = 1_000_000;
    public const int SourceLimit = 3_000_000;
    public const int OrdersLimit = 4_200_000;
    readonly Backend _backend;
    readonly ProjectTemplateHooks? _hooks;
    public string Account { get; }
    public string Origin { get; }

    public TeamWorkflowRunClient(Backend backend, ProjectTemplateHooks? hooks = null)
    {
        _backend = backend; _hooks = hooks;
        Account = (backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;
        Origin = TeamRpc.Origin(backend);
    }

    void CheckAccount(string account, string origin)
    {
        if (_backend.Session?.User.Id != account || origin != TeamRpc.Origin(_backend)) throw new OperationCanceledException("The account or server changed.");
    }

    static BackendException TooLarge => new(BackendErrorKind.Rejected, "The shared workflow response is too large. Your saved request is unchanged.");

    public async Task<string> FenceAsync(CancellationToken ct = default)
    {
        try { return (await _backend.GetBoundaryAsync(ct).ConfigureAwait(false)).Token; }
        catch (BackendException e) when (e.Kind is BackendErrorKind.WorkspaceUnavailable or BackendErrorKind.WorkspaceServiceIncomplete) { throw new TeamWorkspaceUnavailable(); }
    }

    public async Task<bool> SupportsHeadingsAsync(CancellationToken ct = default)
    {
        var raw = (await _backend.GetBoundaryAsync(ct).ConfigureAwait(false)).Raw;
        return raw.Long("task_types_protocol") == 1 && raw.Long("task_type_lifecycle_protocol") == 1;
    }

    public Task<TeamOrganizationOverview> OverviewAsync(CancellationToken ct = default) => new TeamOrganizationClient(_backend).OverviewAsync(ct);
    public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => new TeamOrganizationClient(_backend).DetailAsync(team, ct);

    public async Task<TeamWorkflowProjectPage> ProjectPageAsync(string team, string? after = null, CancellationToken ct = default)
    {
        if (!TeamValue.IsId(team) || (after is not null && !TeamValue.IsId(after))) throw TeamWorkflowValue.ProjectsInvalid;
        var body = new JsonObject { ["team_id"] = team, ["limit"] = 50 };
        if (after is not null) body["after"] = after;
        CheckAccount(Account, Origin);
        JsonObject raw;
        try { raw = await TeamRpc.CallAsync(_backend, "taskfold_team_projects", TeamRpc.Action("list", body), Account, 1_000_000, ct).ConfigureAwait(false); }
        catch (BackendException e) when (e.Kind is BackendErrorKind.AuthRequired or BackendErrorKind.Offline or BackendErrorKind.Transient) { throw; }
        catch (BackendException) { throw TeamWorkflowValue.ProjectsInvalid; }
        return new TeamWorkflowProjectPage(raw, Account, Origin, team, after);
    }

    async Task<string> GetAsync(string path, int limit, CancellationToken ct)
    {
        CheckAccount(Account, Origin);
        var generation = _backend.SessionGeneration;
        var text = await _backend.RequestAsync(HttpMethod.Get, path, null, true, CloudWire.NoStore, ct).ConfigureAwait(false);
        if (generation != _backend.SessionGeneration) throw new OperationCanceledException("The account changed.");
        if (Encoding.UTF8.GetByteCount(text) > limit) throw TooLarge;
        return text;
    }

    public async Task<JsonObject> PersonalSourceAsync(string id, CancellationToken ct = default)
    {
        if (!TeamValue.IsId(id)) throw TeamWorkflowValue.Invalid;
        var text = await GetAsync($"/rest/v1/project_templates?select=id,user_id,name,document&id=eq.{id}&user_id=eq.{Account}&limit=1", SourceLimit, ct).ConfigureAwait(false);
        try
        {
            if (Rec.Parse(text) is not JsonArray { Count: 1 } rows || rows[0] is not JsonObject row || !TeamTemplateValue.Keys(row, "id", "user_id", "name", "document") || row.Str("id") != id || row.Str("user_id") != Account) throw TeamWorkflowValue.Invalid;
            _ = new ProjectTemplate(row["document"], _hooks);
            return row;
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or FeatureFailure) { throw TeamWorkflowValue.Invalid; }
    }

    public async Task<Dictionary<string, List<string>>> BaseOrdersAsync(TeamWorkflowRunPlan plan, CancellationToken ct = default)
    {
        if (plan.Account != Account || plan.Origin != Origin) throw new OperationCanceledException("The account or server changed.");
        var keys = plan.Orders.Select(o => o.Key).ToList();
        if (keys.Distinct().Count() != keys.Count) throw TeamWorkflowValue.Invalid;
        var result = keys.ToDictionary(k => k, _ => new List<string>()); var seen = new HashSet<string>(); long received = 0;
        for (var start = 0; start < keys.Count; start += 50)
        {
            var batch = keys.Skip(start).Take(50).ToList();
            var list = string.Join(",", batch.Select(k => "\"" + k + "\""));
            var text = await GetAsync($"/rest/v1/view_orders?select=user_id,id,ids&user_id=eq.{Account}&id=in.({Uri.EscapeDataString(list)})&limit=50", OrdersLimit, ct).ConfigureAwait(false);
            received += Encoding.UTF8.GetByteCount(text);
            if (received > OrdersLimit) throw TeamWorkflowValue.Invalid;
            try
            {
                if (Rec.Parse(text) is not JsonArray rows || rows.Count > batch.Count) throw TeamWorkflowValue.Invalid;
                foreach (var node in rows)
                {
                    if (node is not JsonObject row || !TeamTemplateValue.Keys(row, "id", "user_id", "ids") || row.Str("user_id") != Account || row.Str("id") is not { } id || !batch.Contains(id) || !seen.Add(id)
                        || row["ids"] is not JsonArray ids || ids.Count > 10000) throw TeamWorkflowValue.Invalid;
                    var names = ids.Select(TeamWorkflowValue.Id).ToList();
                    if (names.Distinct().Count() != names.Count) throw TeamWorkflowValue.Invalid;
                    result[id] = names;
                }
            }
            catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw TeamWorkflowValue.Invalid; }
        }
        return result;
    }

    public async Task<TeamWorkflowRunReceipt> RunAsync(TeamWorkflowRunCommand command, CancellationToken ct = default)
    {
        CheckAccount(command.Account, command.Origin);
        JsonObject raw;
        try { raw = await TeamRpc.CallAsync(_backend, Function, new JsonObject { ["_body"] = command.Body.DeepClone() }, command.Account, MaximumBytes, ct).ConfigureAwait(false); }
        catch (BackendException e) when (e.Kind == BackendErrorKind.AuthRequired || e.Code == "28000") { throw; }
        catch (BackendException e) when (e.Kind is BackendErrorKind.Offline or BackendErrorKind.Transient) { throw; }
        catch (BackendException e) when (e.Kind == BackendErrorKind.Rejected && e.Code is null && e.Message.Contains("too large", StringComparison.Ordinal)) { throw TooLarge; }
        catch (BackendException) { throw TeamWorkflowValue.Invalid; }
        return command.Confirmed(raw);
    }
}

/// <summary>Sends shared workflow runs with the Mac's recovery rules (<c>TeamWorkflowRunModel</c>); a lost reply keeps the original request.</summary>
public sealed class TeamWorkflowRunModel(ITeamWorkflowRunService service, TeamCommandVault vault, Func<bool>? current = null, ProjectTemplateHooks? hooks = null)
{
    readonly Func<bool> _current = current ?? (() => true);
    bool _closed;

    public string Account => service.Account;
    public string Origin => service.Origin;
    public TeamWorkflowRunCommand? Pending { get; private set; }
    public bool RecoveryLoaded { get; private set; }
    public bool Busy { get; private set; }
    public string? Message { get; private set; }
    public string? Success { get; private set; }
    public TeamWorkflowRunReceipt? Receipt { get; private set; }
    public bool Current => !_closed && _current();

    public void Close() { _closed = true; Pending = null; RecoveryLoaded = false; Message = null; Success = null; Receipt = null; }

    void Recover()
    {
        RecoveryLoaded = false; Pending = null;
        var saved = vault.Pending(Account, Origin);
        Pending = saved is null ? null : TeamWorkflowRunCommand.FromJson(saved, hooks);
        RecoveryLoaded = true;
    }

    void Check() { if (!Current) throw new OperationCanceledException(); }

    public Task LoadAsync() => PerformAsync(() => { Recover(); return Task.CompletedTask; });

    public Task SendAsync(TeamWorkflowRunCommand command, Func<bool> canAuthor) => PerformAsync(async () =>
    {
        Recover();
        if (Pending is not null || command.Account != Account || command.Origin != Origin || !canAuthor()) throw TeamWorkflowRunCommand.Invalid;
        vault.Begin(Account, Origin, command.ToJson()); Check();
        Pending = command;
        if (!canAuthor()) throw TeamWorkflowRunCommand.Invalid;
        await FinishAsync().ConfigureAwait(false);
    });

    public Task RetryAsync(TeamWorkflowRunCommand reviewed) => PerformAsync(async () =>
    {
        Recover();
        if (!reviewed.Equals(Pending)) throw TeamWorkflowRunCommand.Invalid;
        await FinishAsync().ConfigureAwait(false);
    });

    /// <summary>Stopping retry does not cancel a change the service already accepted.</summary>
    public Task StopRetryingAsync(TeamWorkflowRunCommand reviewed) => PerformAsync(() =>
    {
        Recover();
        if (!reviewed.Equals(Pending)) throw TeamWorkflowRunCommand.Invalid;
        vault.Clear(Account, Origin, reviewed.ToJson()); Check();
        Recover();
        return Task.CompletedTask;
    });

    async Task FinishAsync()
    {
        var command = Pending ?? throw TeamWorkflowRunCommand.Invalid;
        Check();
        var result = await service.RunAsync(command).ConfigureAwait(false); Check();
        if (!command.Confirmed(result.Raw).Equals(result)) throw TeamWorkflowRunCommand.Invalid;
        Receipt = result;
        vault.Clear(Account, Origin, command.ToJson()); Check();
        Pending = null;
        Success = result.Replayed ? "Original workflow confirmed. Its tasks may have changed since then." : "Workflow created";
        Recover();
    }

    async Task PerformAsync(Func<Task> action)
    {
        if (Busy || _closed) return;
        if (!_current()) { Close(); return; }
        Busy = true; Message = null; Success = null; Receipt = null;
        try { Check(); await action().ConfigureAwait(false); Check(); }
        catch (Exception error)
        {
            if (!Current) { Close(); Busy = false; return; }
            Message = Receipt is not null ? "The change was confirmed. Refresh the workspace before creating another workflow."
                : error is BackendException { Kind: BackendErrorKind.AuthRequired } ? "Sign in again before retrying your saved workflow request."
                : Pending is not null ? "This change couldn’t be confirmed. Your original request is saved. Review the saved workflow before retrying; stopping retry won’t undo a change already made."
                : "Your saved workflow request couldn’t be opened or prepared. Nothing new was sent.";
        }
        Busy = false;
    }
}

/// <summary>Stages a complete destination catalog behind the workspace fence (the Mac's <c>TeamWorkflowDestinations</c>).</summary>
public sealed class TeamWorkflowDestinations(ITeamWorkflowRunService service, Func<bool>? current = null)
{
    readonly Func<bool> _current = current ?? (() => true);
    long _attempt;

    public TeamOrganizationOverview? Overview { get; private set; }
    public TeamOrganizationDetail? Organization { get; private set; }
    public IReadOnlyList<TeamWorkflowProject> Projects { get; private set; } = [];
    public bool Loading { get; private set; }
    public string? Message { get; private set; }

    public void Invalidate() { Interlocked.Increment(ref _attempt); Overview = null; Organization = null; Projects = []; Loading = false; Message = null; }

    public async Task LoadAsync(string? team = null, CancellationToken ct = default)
    {
        Invalidate();
        if (!_current()) return;
        var id = Interlocked.Read(ref _attempt);
        Loading = true;
        void Check() { if (id != Interlocked.Read(ref _attempt) || !_current()) throw new OperationCanceledException(); }
        try
        {
            var before = await service.FenceAsync(ct).ConfigureAwait(false); Check();
            if (before.Length != 64 || !before.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) throw TeamWorkflowValue.Invalid;
            var overview = await service.OverviewAsync(ct).ConfigureAwait(false); Check();
            if (overview.Account != service.Account || overview.Origin != service.Origin || !overview.Enabled) throw TeamWorkflowValue.Invalid;
            TeamOrganizationDetail? organization = null; var projects = new List<TeamWorkflowProject>();
            if (team is not null)
            {
                if (!overview.Teams.Any(t => t.Id == team && !t.Archived)) throw TeamWorkflowValue.Invalid;
                var detail = await service.TeamAsync(team, ct).ConfigureAwait(false); Check();
                if (detail.Account != service.Account || detail.Origin != service.Origin || !overview.Teams.Contains(detail.Team) || detail.Team.Archived) throw TeamWorkflowValue.Invalid;
                organization = detail;
                string? cursor = null;
                do
                {
                    var page = await service.ProjectPageAsync(team, cursor, ct).ConfigureAwait(false); Check();
                    if (page.Account != service.Account || page.Origin != service.Origin || page.Team != team || page.TeamRevision != detail.Team.Revision || !page.Active || page.SetupPaused
                        || projects.Count + page.Projects.Count > 1000) throw TeamWorkflowValue.Invalid;
                    projects.AddRange(page.Projects);
                    if (projects.Select(p => p.Id).Distinct().Count() != projects.Count) throw TeamWorkflowValue.Invalid;
                    cursor = page.Next;
                    if (cursor is not null && page.Projects.Count == 0) throw TeamWorkflowValue.Invalid;
                } while (cursor is not null);
            }
            var after = await service.FenceAsync(ct).ConfigureAwait(false); Check();
            if (before != after) throw new BackendException(BackendErrorKind.WorkspaceChanged, "Team access changed while reading. Try again.");
            Overview = overview; Organization = organization; Projects = projects;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (id != Interlocked.Read(ref _attempt)) return;
            if (_current()) Message = e is BackendException { Kind: BackendErrorKind.AuthRequired } ? "Sign in again to choose a shared destination." : "Destinations couldn’t be verified. Refresh to try again.";
        }
        if (id == Interlocked.Read(ref _attempt)) Loading = false;
    }

    /// <summary>A destination that may receive work: named, active, not paused, not read-only, and neither archived nor under an unavailable parent.</summary>
    public static bool Editable(TeamWorkflowProject project)
        => project.Name is not null && project.Active && !project.SetupPaused && project.Role != TeamProjectRole.Viewer && project.Archived == false && project.ParentUnavailable == false;
}
