using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>The nine project administration actions (the Mac's <c>TeamProjectCommand.Action</c>).</summary>
public enum TeamProjectAction { Create, Settings, Rename, Archive, Unarchive, Move, CreateSubproject, SetAccess, ResetAccess }

public static class TeamProjectActions
{
    /// <summary>The <c>_action</c> the service receives (and the <c>operation</c> of a review).</summary>
    public static string Wire(this TeamProjectAction a) => a switch
    {
        TeamProjectAction.Create => "create", TeamProjectAction.Settings => "settings", TeamProjectAction.Rename => "rename", TeamProjectAction.Archive => "archive",
        TeamProjectAction.Unarchive => "unarchive", TeamProjectAction.Move => "move", TeamProjectAction.CreateSubproject => "create_subproject",
        TeamProjectAction.SetAccess => "set_access", _ => "reset_access",
    };

    public static TeamProjectAction? FromWire(string? wire) => Enum.GetValues<TeamProjectAction>().Cast<TeamProjectAction?>().FirstOrDefault(a => a!.Value.Wire() == wire);

    public static string Title(this TeamProjectAction a) => a switch
    {
        TeamProjectAction.Move => "Move project", TeamProjectAction.CreateSubproject => "New subproject", TeamProjectAction.Rename => "Rename project", TeamProjectAction.Archive => "Archive project",
        TeamProjectAction.Unarchive => "Reopen project", TeamProjectAction.Create => "New project", TeamProjectAction.Settings => "Project settings", TeamProjectAction.SetAccess => "Project access",
        _ => "Reset to team permissions",
    };

    public static string Success(this TeamProjectAction a) => a switch
    {
        TeamProjectAction.Move => "Project moved", TeamProjectAction.CreateSubproject => "Subproject created", TeamProjectAction.Create => "Project created", TeamProjectAction.Settings => "Project settings saved",
        TeamProjectAction.Rename => "Project renamed", TeamProjectAction.Archive => "Project archived", TeamProjectAction.Unarchive => "Project reopened", _ => "Project access updated",
    };

    public static bool Creation(this TeamProjectAction a) => a is TeamProjectAction.Create or TeamProjectAction.CreateSubproject;
    public static bool Hierarchical(this TeamProjectAction a) => a is TeamProjectAction.Move or TeamProjectAction.CreateSubproject;
    public static bool Structural(this TeamProjectAction a) => a is TeamProjectAction.Archive or TeamProjectAction.Unarchive;
}

/// <summary>
/// The server's review of an archive or reopen: exactly which branch of the project tree is affected, as a count and a token. It carries no
/// private child names or task data (the Mac's <c>TeamProjectStructureReview</c>).
/// </summary>
public sealed record TeamProjectStructureReview
{
    public string Account { get; }
    public string Origin { get; }
    public string Team { get; }
    public string Project { get; }
    public TeamProjectAction Action { get; }
    public double Revision { get; }
    public double TeamRevision { get; }
    public string Token { get; }
    public int Count { get; }
    public TeamProjectArchiveState Archive { get; }

    /// <summary>A 64-character lower-case hex digest.</summary>
    public static bool ValidToken(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public TeamProjectStructureReview(JsonObject raw, string account, string origin, string team, string project, TeamProjectAction action)
    {
        TeamOrganizationValue.Scope(account, origin);
        var invalid = TeamProjectCommand.Invalid;
        if (!action.Structural() || !TeamValue.IsId(team) || !TeamValue.IsId(project) || !TeamProjectJson.IsNumber(raw["protocol"], 1) || !TeamProjectJson.IsString(raw["account"], account)
            || !TeamProjectJson.IsString(raw["team_id"], team) || !TeamProjectJson.IsString(raw["id"], project) || !TeamProjectJson.IsString(raw["operation"], action.Wire())
            || !ValidToken(raw.Str("tree_token")) || !TeamProjectJson.Count(raw["affected_count"], out var count)) throw invalid;
        var archive = TeamProjectArchiveState.Read(raw);
        if (archive is null || archive.Own == (action == TeamProjectAction.Archive) || (action == TeamProjectAction.Unarchive && archive.Inherited)) throw invalid;
        Account = account; Origin = origin; Team = team; Project = project; Action = action;
        Token = raw.Str("tree_token")!; Count = count; Archive = archive;
        Revision = TeamProjectJson.Revision(raw["revision"]); TeamRevision = TeamProjectJson.Revision(raw["team_revision"]);
    }
}

/// <summary>
/// The exact source branch and destination as verified by the service, for a move or a new subproject. The review carries no hidden ancestor
/// names and is not itself a pending write (the Mac's <c>TeamProjectHierarchyReview</c>).
/// </summary>
public sealed record TeamProjectHierarchyReview
{
    public string Account { get; }
    public string Origin { get; }
    public string Team { get; }
    public string Project { get; }
    public TeamProjectAction Action { get; }
    public double? Revision { get; }
    public double TeamRevision { get; }
    public string? Parent { get; }
    public double? ParentRevision { get; }
    public string Token { get; }
    public int Count { get; }
    public bool DestinationArchived { get; }
    public bool Archived { get; }

    public TeamProjectHierarchyReview(JsonObject raw, string account, string origin, string team, string project, TeamProjectAction action)
    {
        TeamOrganizationValue.Scope(account, origin);
        var invalid = TeamProjectCommand.Invalid;
        if (!action.Hierarchical() || !TeamValue.IsId(team) || !TeamValue.IsId(project) || !TeamProjectJson.IsNumber(raw["protocol"], 1) || !TeamProjectJson.IsNumber(raw["project_hierarchy_protocol"], 1)
            || !TeamProjectJson.IsString(raw["account"], account) || !TeamProjectJson.IsString(raw["team_id"], team) || !TeamProjectJson.IsString(raw["id"], project) || !TeamProjectJson.IsString(raw["operation"], action.Wire())
            || !TeamProjectStructureReview.ValidToken(raw.Str("tree_token")) || !TeamProjectJson.Count(raw["affected_count"], out var count)
            || !TeamProjectJson.TryBool(raw["destination_archived"], out var destinationArchived) || !TeamProjectJson.TryBool(raw["is_archived"], out var archived)) throw invalid;
        var parent = TeamValue.OptionalId(raw, "parent_id");
        if (parent == project || (action == TeamProjectAction.CreateSubproject && !(parent is not null && count == 1 && !archived))) throw invalid;
        if (parent is null)
        {
            if (!TeamProjectJson.IsNullValue(raw, "parent_revision") || destinationArchived) throw invalid;
            ParentRevision = null;
        }
        else ParentRevision = TeamProjectJson.Revision(raw["parent_revision"]);
        if (action == TeamProjectAction.CreateSubproject)
        {
            if (!TeamProjectJson.IsNullValue(raw, "revision")) throw invalid;
            Revision = null;
        }
        else Revision = TeamProjectJson.Revision(raw["revision"]);
        Account = account; Origin = origin; Team = team; Project = project; Action = action;
        Parent = parent; Token = raw.Str("tree_token")!; Count = count; DestinationArchived = destinationArchived; Archived = archived;
        TeamRevision = TeamProjectJson.Revision(raw["team_revision"]);
    }

    /// <summary>The reviewed fields a command carries.</summary>
    public JsonObject CommandFields() => new()
    {
        ["parent_id"] = Parent, ["parent_revision"] = ParentRevision, ["tree_token"] = Token, ["affected_count"] = Count,
        ["destination_archived"] = DestinationArchived, ["is_archived"] = Archived,
    };
}

/// <summary>What a project command did, as the service confirmed it (the answer, kept whole so a retry can be compared with it).</summary>
public sealed class TeamProjectCommandReceipt(JsonObject raw) : IEquatable<TeamProjectCommandReceipt>
{
    public JsonObject Raw { get; } = raw;
    public string Project => Raw.StrOr("id");
    public bool Equals(TeamProjectCommandReceipt? other) => other is not null && Rec.Same(Raw, other.Raw);
    public override bool Equals(object? obj) => Equals(obj as TeamProjectCommandReceipt);
    public override int GetHashCode() => Project.GetHashCode();
}

/// <summary>
/// A project administration request (the Mac's <c>TeamProjectCommand</c>). It never enters the task queue and a retry sends the same reviewed
/// body, never a rebased edit. The body is validated on creation and on every read from storage; it expires after 15 minutes.
/// </summary>
public sealed class TeamProjectCommand : IEquatable<TeamProjectCommand>
{
    public const string StoragePrefix = "team-project-command-v1.";
    static readonly Regex Stamp = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,6})?Z$", RegexOptions.CultureInvariant);
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, "Review this project change again before sending it.");

    public string Account { get; }
    public string Origin { get; }
    public TeamProjectAction Action { get; }
    public JsonObject Body { get; }

    public string Id => Body.StrOr("request_id");
    public string Team => Body.StrOr("team_id");
    public string Project => Body.StrOr("project_id");
    public DateTimeOffset Issued => CloudText.Date(Body["issued_at"]) ?? throw Invalid;
    public DateTimeOffset Expires => Issued.AddSeconds(900);
    public bool CanRetry => Retryable(DateTimeOffset.UtcNow);
    public bool Retryable(DateTimeOffset now) => Issued <= now.AddSeconds(60) && Expires >= now;

    /// <summary>Builds a command from the person's choices and the reviews the service answered; a review for another account, project, action or revision is refused.</summary>
    public static TeamProjectCommand Create(string account, string origin, TeamProjectAction action, string team, string project, double teamRevision, double? revision = null,
        string? name = null, TeamProjectVisibility? visibility = null, string? folder = null, string? user = null, TeamProjectRole? role = null,
        TeamProjectStructureReview? review = null, TeamProjectHierarchyReview? hierarchy = null, string? requestId = null, DateTimeOffset? issuedAt = null)
    {
        if (folder is not null && visibility is null) throw Invalid;
        var body = new JsonObject
        {
            ["team_id"] = team, ["project_id"] = project, ["team_revision"] = teamRevision,
            ["request_id"] = (requestId ?? Rec.NewId()).ToLowerInvariant(), ["issued_at"] = TeamOrganizationCommand.Instant(issuedAt ?? DateTimeOffset.UtcNow),
        };
        if (revision is { } r) body["revision"] = r;
        if (name is not null) body["name"] = name.Trim();
        if (visibility is { } v) { body["visibility"] = v.Wire(); body["folder_id"] = folder; }
        if (user is not null) body["user_id"] = user;
        if (role is { } ro) body["role"] = ro.Wire();
        if (review is not null)
        {
            if (!action.Structural() || review.Account != account || review.Origin != origin || review.Team != team || review.Project != project || review.Action != action
                || review.TeamRevision != teamRevision || review.Revision != revision) throw Invalid;
            body["tree_token"] = review.Token; body["affected_count"] = review.Count;
        }
        if (hierarchy is not null)
        {
            if (!action.Hierarchical() || hierarchy.Account != account || hierarchy.Origin != origin || hierarchy.Team != team || hierarchy.Project != project || hierarchy.Action != action
                || hierarchy.TeamRevision != teamRevision || hierarchy.Revision != revision) throw Invalid;
            foreach (var (key, value) in hierarchy.CommandFields()) body[key] = value?.DeepClone();
        }
        return new TeamProjectCommand(account, origin, action, body);
    }

    public TeamProjectCommand(string account, string origin, TeamProjectAction action, JsonObject body)
    {
        TeamOrganizationValue.Scope(account, origin);
        var keys = new HashSet<string> { "team_id", "project_id", "team_revision", "request_id", "issued_at" };
        if (!action.Creation())
        {
            keys.Add("revision");
            if (TeamProjectJson.Revision(body["revision"]) >= 9_007_199_254_740_991) throw Invalid;
        }
        if (action.Creation() || action == TeamProjectAction.Rename) { keys.Add("name"); TeamOrganizationValue.Name(body["name"]); }
        if (action.Creation() || action == TeamProjectAction.Settings)
        {
            keys.UnionWith(["visibility", "folder_id"]);
            if (TeamProjectVisibilities.Parse(body.Str("visibility")) is null) throw Invalid;
            TeamValue.OptionalId(body, "folder_id");
        }
        else if (action is TeamProjectAction.SetAccess or TeamProjectAction.ResetAccess) { keys.Add("user_id"); TeamOrganizationValue.Id(body["user_id"]); }
        if (action.Structural())
        {
            keys.UnionWith(["tree_token", "affected_count"]);
            if (!TeamProjectStructureReview.ValidToken(body.Str("tree_token")) || !TeamProjectJson.Count(body["affected_count"], out _)) throw Invalid;
        }
        if (action.Hierarchical())
        {
            keys.UnionWith(["parent_id", "parent_revision", "tree_token", "affected_count", "destination_archived", "is_archived"]);
            var parent = TeamValue.OptionalId(body, "parent_id");
            if (parent == body.Str("project_id") || (action == TeamProjectAction.CreateSubproject && parent is null)
                || !TeamProjectJson.TryBool(body["destination_archived"], out var destinationArchived) || !TeamProjectJson.TryBool(body["is_archived"], out var archived)
                || !TeamProjectStructureReview.ValidToken(body.Str("tree_token")) || !TeamProjectJson.Count(body["affected_count"], out var count)) throw Invalid;
            if (parent is null) { if (!TeamProjectJson.IsNullValue(body, "parent_revision") || destinationArchived) throw Invalid; }
            else TeamProjectJson.Revision(body["parent_revision"]);
            if (action == TeamProjectAction.CreateSubproject && (count != 1 || archived)) throw Invalid;
        }
        if (action == TeamProjectAction.SetAccess) { keys.Add("role"); if (TeamProjectRoles.Parse(body.Str("role")) is null) throw Invalid; }
        if (!keys.SetEquals(body.Select(p => p.Key)) || Encoding.UTF8.GetByteCount(body.ToJsonString(Rec.Compact)) > 16_384
            || body.Str("issued_at") is not { } stamp || !Stamp.IsMatch(stamp)) throw Invalid;
        _ = CloudText.Date(body["issued_at"]) ?? throw Invalid;
        TeamProjectJson.Revision(body["team_revision"]);
        foreach (var key in new[] { "team_id", "project_id", "request_id" }) TeamOrganizationValue.Id(body[key]);
        Account = account; Origin = origin; Action = action; Body = body.Clone();
    }

    /// <summary>The stored form: <c>{account, origin, action, body}</c>.</summary>
    public string ToJson() => new JsonObject { ["account"] = Account, ["origin"] = Origin, ["action"] = Action.Wire(), ["body"] = Body.Clone() }.ToJsonString(Rec.Compact);

    public static TeamProjectCommand FromJson(string json)
    {
        try
        {
            var o = Rec.ParseObject(json);
            return new TeamProjectCommand(o.StrOr("account"), o.StrOr("origin"), TeamProjectActions.FromWire(o.Str("action")) ?? throw Invalid, o.Obj("body") ?? throw Invalid);
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw Invalid; }
    }

    /// <summary>
    /// Checks the service's answer against what was asked (same account, team, project and request, the team revision, the project revision exactly
    /// one higher, and for an archive, reopen, move or new subproject the reviewed state and count) and returns the receipt.
    /// </summary>
    public TeamProjectCommandReceipt Confirmed(JsonObject raw)
    {
        if (!TeamProjectJson.IsNumber(raw["protocol"], 1) || !TeamProjectJson.IsString(raw["account"], Account) || !TeamProjectJson.Same(raw["team_id"], Body["team_id"])
            || !TeamProjectJson.Same(raw["id"], Body["project_id"]) || !TeamProjectJson.Same(raw["request_id"], Body["request_id"]) || !TeamProjectJson.Same(raw["team_revision"], Body["team_revision"])) throw Invalid;
        var expected = Action.Creation() ? 1 : TeamProjectJson.Revision(Body["revision"]) + 1;
        if (TeamProjectJson.Revision(raw["revision"]) != expected) throw Invalid;
        if (Action.Structural())
        {
            var state = TeamProjectArchiveState.Read(raw);
            if (state is null || state.Own != (Action == TeamProjectAction.Archive) || (state.Inherited && Action != TeamProjectAction.Archive) || !TeamProjectJson.Same(raw["affected_count"], Body["affected_count"])) throw Invalid;
        }
        if (Action.Hierarchical())
        {
            if (!TeamProjectJson.IsNumber(raw["project_hierarchy_protocol"], 1) || !raw.ContainsKey("parent_id") || !TeamProjectJson.Same(raw["parent_id"], Body["parent_id"])
                || !TeamProjectJson.Same(raw["affected_count"], Body["affected_count"]) || !TeamProjectJson.Same(raw["is_archived"], Body["is_archived"])
                || !TeamProjectJson.Same(raw["ancestor_archived"], Body["destination_archived"])) throw Invalid;
        }
        return new TeamProjectCommandReceipt(raw.Clone());
    }

    public bool Equals(TeamProjectCommand? other) => other is not null && Account == other.Account && Origin == other.Origin && Action == other.Action && Rec.Same(Body, other.Body);
    public override bool Equals(object? obj) => Equals(obj as TeamProjectCommand);
    public override int GetHashCode() => HashCode.Combine(Account, Origin, Action, Id);
    public override string ToString() => "Private project administration request";
}

/// <summary>
/// One project as a manager sees it: the access row plus, for a manager, every eligible member and each explicit grant. Anyone else gets neither
/// list and the answer is refused if it carries them (the Mac's <c>TeamProjectManagementDetail</c>).
/// </summary>
public sealed class TeamProjectManagementDetail
{
    public TeamProjectAccess Access { get; }
    public IReadOnlyList<TeamOrganizationDetail.Member> Members { get; }
    public IReadOnlyDictionary<string, TeamProjectRole> Grants { get; }

    public TeamProjectManagementDetail(JsonObject raw, string account, string origin, string team, string project)
    {
        Access = new TeamProjectAccess(raw, account, origin, team, project);
        if (Access.CanManageAccess)
        {
            var members = TeamOrganizationValue.Rows(raw["eligible_members"], 500).Select(row =>
            {
                var role = TeamOrganizationRoles.Parse(row.Str("role"));
                if (role is null || row.ContainsKey("verified_email")) throw TeamValue.Invalid;
                return new TeamOrganizationDetail.Member(TeamOrganizationValue.Id(row["user_id"]), role.Value, TeamOrganizationDetail.Member.Identity(row["display_name"]));
            }).ToList();
            TeamOrganizationValue.Unique(members, m => m.Id);
            if (!members.Any(m => m.Id == account)) throw TeamValue.Invalid;
            var grants = new Dictionary<string, TeamProjectRole>();
            foreach (var row in TeamOrganizationValue.Rows(raw["grants"], 500))
            {
                var id = TeamOrganizationValue.Id(row["user_id"]);
                if (grants.ContainsKey(id) || TeamProjectRoles.Parse(row.Str("role")) is not { } granted) throw TeamValue.Invalid;
                grants[id] = granted;
            }
            Members = members; Grants = grants;
        }
        else
        {
            if (raw.ContainsKey("eligible_members") || raw.ContainsKey("grants")) throw TeamValue.Invalid;
            Members = []; Grants = new Dictionary<string, TeamProjectRole>();
        }
    }

    /// <summary>The role a member holds in this project: managers through their team role, otherwise an explicit grant, otherwise the team default.</summary>
    public TeamProjectRole? Effective(TeamOrganizationDetail.Member member)
    {
        if (member.Role.DirectoryVisible()) return TeamProjectRole.Manager;
        if (Grants.TryGetValue(member.Id, out var granted)) return granted;
        return member.Role == TeamOrganizationRole.Member && Access.Visibility == TeamProjectVisibility.Team ? TeamProjectRole.Editor : null;
    }

    public bool Editable => Access.CanManageAccess && Access.State == TeamProjectState.Active && !Access.SetupPaused;

    public bool CanReset(TeamOrganizationDetail.Member member)
    {
        if (!Access.CanManageAccess || !Members.Contains(member) || member.Role.DirectoryVisible() || !Grants.TryGetValue(member.Id, out var role)) return false;
        return Editable || Access.Visibility == TeamProjectVisibility.Private || member.Role == TeamOrganizationRole.Guest || role == TeamProjectRole.Manager;
    }

    public IReadOnlyList<TeamProjectRole> Roles(TeamOrganizationDetail.Member member)
    {
        if (!Editable || !Members.Contains(member) || member.Role.DirectoryVisible()) return [];
        return member.Role == TeamOrganizationRole.Guest ? [TeamProjectRole.Editor, TeamProjectRole.Viewer] : [TeamProjectRole.Manager, TeamProjectRole.Editor, TeamProjectRole.Viewer];
    }

    public string ResetDescription(TeamOrganizationDetail.Member member)
        => member.Role == TeamOrganizationRole.Member && Access.Visibility == TeamProjectVisibility.Team ? "Their team membership will give them Editor access." : "They will lose access to this project.";
}

/// <summary>
/// Presentation filtering only (the Mac's <c>TeamProjectMoveOptions</c>); the service verifies the complete private branch. A paginated, fenced
/// catalog must be fully loaded before destinations are offered.
/// </summary>
public static class TeamProjectMoveOptions
{
    public static IReadOnlyList<TeamProjectAccess> Destinations(TeamProjectAccess source, IReadOnlyList<TeamProjectAccess> projects)
    {
        if (!source.CanManageAccess || source.State != TeamProjectState.Active || source.SetupPaused || source.Hierarchy is null) return [];
        var known = new Dictionary<string, TeamProjectAccess>();
        foreach (var p in projects) known.TryAdd(p.Id, p);
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        return projects.Where(candidate =>
        {
            if (!candidate.Belongs(source.Account, source.Origin, source.Team) || candidate.TeamRevision != source.TeamRevision || !candidate.CanManageAccess
                || candidate.State != TeamProjectState.Active || candidate.SetupPaused || candidate.Hierarchy is null || candidate.Id == source.Id || candidate.Id == source.Hierarchy.Parent) return false;
            var cursor = candidate.Id; var visited = new HashSet<string>();
            while (cursor is not null)
            {
                if (cursor == source.Id || !visited.Add(cursor) || visited.Count > 20) return false;
                cursor = known.TryGetValue(cursor, out var next) ? next.Hierarchy?.Parent : null;
            }
            return true;
        }).OrderBy(p => p, Comparer<TeamProjectAccess>.Create((a, b) =>
        {
            var c = compare.Compare(a.Name ?? a.Id, b.Name ?? b.Id, CompareOptions.IgnoreCase | CompareOptions.IgnoreKanaType | CompareOptions.IgnoreWidth | CompareOptions.NumericOrdering);
            return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id);
        })).ToList();
    }
}

/// <summary>The network side of project management, behind an interface so screens, previews and tests never reach the hosted service.</summary>
public interface ITeamProjectManagementService
{
    string Account { get; }
    string Origin { get; }
    /// <summary>The workspace boundary token (64 hex characters): the same token before and after a read proves nothing changed meanwhile.</summary>
    Task<string> FenceAsync(CancellationToken ct = default);
    Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default);
    Task<TeamProjectPage> PageAsync(string team, string? after = null, CancellationToken ct = default);
    Task<TeamProjectManagementDetail> DetailAsync(string team, string project, CancellationToken ct = default);
    Task<TeamProjectStructureReview> StructureReviewAsync(string team, string project, TeamProjectAction action, CancellationToken ct = default);
    Task<TeamProjectHierarchyReview> HierarchyReviewAsync(string team, string project, string? parent, TeamProjectAction action, CancellationToken ct = default);
    Task<TeamProjectCommandReceipt> CommandAsync(TeamProjectCommand command, CancellationToken ct = default);
}

/// <summary>
/// The hosted implementation, the Mac's <c>Backend.teamProject*</c>: <c>POST /rest/v1/rpc/taskfold_team_projects</c> with
/// <c>{"_action": list|get|review_structure|review_hierarchy|&lt;command&gt;, "_body": {...}}</c>, answers bounded to 1 MB. Sign-in (28000) and a
/// revoked project (PT404) keep their meaning; any other refusal is "access couldn't be verified"; a lost connection stays a transport failure.
/// </summary>
public sealed class TeamProjectManagementClient : ITeamProjectManagementService
{
    public const string Function = "taskfold_team_projects";
    public const int MaximumBytes = 1_000_000;
    public const int PageSize = 50;
    readonly Backend _backend;

    public string Account { get; }
    public string Origin { get; }

    public TeamProjectManagementClient(Backend backend)
    {
        _backend = backend;
        Account = (backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;
        Origin = TeamRpc.Origin(backend);
    }

    /// <summary>The Mac's per-function error mapping for <c>taskfold_team_projects</c>.</summary>
    public static Exception Translate(BackendException e)
    {
        if (e.Code == "28000" || e.Kind == BackendErrorKind.AuthRequired) return new BackendException(BackendErrorKind.AuthRequired, TeamMessages.SignInAgain, e.StatusCode, e.Code);
        if (e.Code == "PT404") return new TeamProjectAccessUnavailable();
        if (e.Kind is BackendErrorKind.Offline or BackendErrorKind.Transient) return e;
        return TeamValue.Invalid;
    }

    async Task<JsonObject> CallAsync(string action, JsonObject body, string? origin, CancellationToken ct)
    {
        if (origin is not null && origin != Origin) throw new OperationCanceledException("The server changed.");
        try { return await TeamRpc.CallAsync(_backend, Function, TeamRpc.Action(action, body), Account, MaximumBytes, ct).ConfigureAwait(false); }
        catch (BackendException e) { throw Translate(e); }
    }

    public async Task<string> FenceAsync(CancellationToken ct = default)
    {
        try { return (await _backend.GetBoundaryAsync(ct).ConfigureAwait(false)).Token; }
        catch (BackendException e) when (e.Kind is BackendErrorKind.WorkspaceUnavailable or BackendErrorKind.WorkspaceServiceIncomplete) { throw new TeamWorkspaceUnavailable(); }
    }

    public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => new TeamOrganizationClient(_backend).DetailAsync(team, ct);

    public async Task<TeamProjectPage> PageAsync(string team, string? after = null, CancellationToken ct = default)
    {
        if (!TeamValue.IsId(team) || (after is not null && !TeamValue.IsId(after))) throw TeamValue.Invalid;
        var body = new JsonObject { ["team_id"] = team, ["limit"] = PageSize };
        if (after is not null) body["after"] = after;
        return new TeamProjectPage(await CallAsync("list", body, null, ct).ConfigureAwait(false), Account, Origin, team, after);
    }

    public async Task<TeamProjectManagementDetail> DetailAsync(string team, string project, CancellationToken ct = default)
    {
        if (!TeamValue.IsId(team) || !TeamValue.IsId(project)) throw TeamValue.Invalid;
        return new TeamProjectManagementDetail(await CallAsync("get", new JsonObject { ["team_id"] = team, ["project_id"] = project }, null, ct).ConfigureAwait(false), Account, Origin, team, project);
    }

    public async Task<TeamProjectStructureReview> StructureReviewAsync(string team, string project, TeamProjectAction action, CancellationToken ct = default)
    {
        if (!action.Structural() || !TeamValue.IsId(team) || !TeamValue.IsId(project)) throw TeamProjectCommand.Invalid;
        var raw = await CallAsync("review_structure", new JsonObject { ["team_id"] = team, ["project_id"] = project, ["operation"] = action.Wire() }, null, ct).ConfigureAwait(false);
        return new TeamProjectStructureReview(raw, Account, Origin, team, project, action);
    }

    public async Task<TeamProjectHierarchyReview> HierarchyReviewAsync(string team, string project, string? parent, TeamProjectAction action, CancellationToken ct = default)
    {
        if (!action.Hierarchical() || !TeamValue.IsId(team) || !TeamValue.IsId(project) || (parent is not null && !TeamValue.IsId(parent))) throw TeamProjectCommand.Invalid;
        var body = new JsonObject { ["team_id"] = team, ["project_id"] = project, ["parent_id"] = parent, ["operation"] = action.Wire() };
        var reviewed = new TeamProjectHierarchyReview(await CallAsync("review_hierarchy", body, null, ct).ConfigureAwait(false), Account, Origin, team, project, action);
        if (reviewed.Parent != parent) throw TeamProjectCommand.Invalid;
        return reviewed;
    }

    public async Task<TeamProjectCommandReceipt> CommandAsync(TeamProjectCommand command, CancellationToken ct = default)
    {
        if (command.Account != Account) throw new OperationCanceledException("The account changed.");
        return command.Confirmed(await CallAsync(command.Action.Wire(), command.Body, command.Origin, ct).ConfigureAwait(false));
    }
}

/// <summary>
/// The presentation state of the project screens (the Mac's <c>TeamProjectBrowser</c>). No partial page or directory is ever published, no
/// recipient names are cached, and no account or access change is accepted while paginated reads are in flight: the workspace token is read
/// before and after, and a different token discards everything. Ephemeral: nothing it holds is written to disk.
/// </summary>
public sealed class TeamProjectBrowser
{
    public const string SignInMessage = "Sign in again to view this team’s projects.";
    public const string RefreshMessage = "Project details couldn’t be refreshed. Try again when you’re connected.";

    readonly string _account, _origin, _team;
    readonly Func<bool> _current;
    readonly Func<Task<string>> _fence;
    readonly Func<Task<TeamOrganizationDetail>> _readTeam;
    readonly Func<string?, Task<TeamProjectPage>> _page;
    readonly Func<string, Task<TeamProjectManagementDetail>> _detail;
    long _attempt;

    public TeamOrganizationDetail? Team { get; private set; }
    public IReadOnlyList<TeamProjectAccess> Projects { get; private set; } = [];
    public TeamProjectManagementDetail? Detail { get; private set; }
    public bool Loading { get; private set; }
    public bool SetupPaused { get; private set; } = true;
    public string? Message { get; private set; }
    /// <summary>True when the service says teams do not exist for this account (the gate is off): the screen shows <see cref="TeamMessages.Unavailable"/>, not an error.</summary>
    public bool Unavailable { get; private set; }

    public TeamProjectBrowser(string account, string origin, string team, Func<bool> current, Func<Task<string>> fence, Func<Task<TeamOrganizationDetail>> readTeam,
        Func<string?, Task<TeamProjectPage>> page, Func<string, Task<TeamProjectManagementDetail>> detail)
    {
        _account = account; _origin = origin; _team = team; _current = current; _fence = fence; _readTeam = readTeam; _page = page; _detail = detail;
    }

    /// <summary>A browser over a service.</summary>
    public static TeamProjectBrowser For(ITeamProjectManagementService service, string team, Func<bool>? current = null)
        => new(service.Account, service.Origin, team, current ?? (() => true), () => service.FenceAsync(), () => service.TeamAsync(team), after => service.PageAsync(team, after), project => service.DetailAsync(team, project));

    public void Invalidate()
    {
        Interlocked.Increment(ref _attempt);
        Team = null; Projects = []; Detail = null; Loading = false; SetupPaused = true; Message = null; Unavailable = false;
    }

    bool Fresh(long id) => id == Interlocked.Read(ref _attempt) && _current();

    public async Task RefreshAsync(string? project = null)
    {
        Invalidate();
        if (!_current()) return;
        var id = Interlocked.Read(ref _attempt);
        Loading = true;
        void Check() { if (!Fresh(id)) throw new OperationCanceledException(); }
        try
        {
            var before = await _fence().ConfigureAwait(false); Check();
            if (!TeamProjectStructureReview.ValidToken(before)) throw TeamValue.Invalid;
            var team = await _readTeam().ConfigureAwait(false); Check();
            if (team.Account != _account || team.Origin != _origin || team.Team.Id != _team) throw TeamValue.Invalid;
            var rows = new List<TeamProjectAccess>(); TeamProjectManagementDetail? selected = null; bool? paused = null;
            var state = team.Team.Archived ? TeamProjectState.Archived : TeamProjectState.Active;
            if (project is not null)
            {
                selected = await _detail(project).ConfigureAwait(false); Check();
                if (!selected.Access.Belongs(_account, _origin, _team) || selected.Access.Id != project || selected.Access.TeamRevision != team.Team.Revision || selected.Access.State != state) throw TeamValue.Invalid;
            }
            else
            {
                string? cursor = null;
                do
                {
                    var result = await _page(cursor).ConfigureAwait(false); Check();
                    if (result.Account != _account || result.Origin != _origin || result.Team != _team || result.TeamRevision != team.Team.Revision || result.State != state || rows.Count + result.Projects.Count > 1000) throw TeamValue.Invalid;
                    if (paused is not null && paused != result.SetupPaused) throw TeamValue.Invalid;
                    paused = result.SetupPaused;
                    rows.AddRange(result.Projects); cursor = result.Next;
                    if (rows.Count >= 1000 && cursor is not null) throw TeamValue.Invalid;
                } while (cursor is not null);
                TeamOrganizationValue.Unique(rows, r => r.Id);
                if (!rows.Select(r => r.Id).SequenceEqual(rows.Select(r => r.Id).Order(StringComparer.Ordinal))) throw TeamValue.Invalid;
            }
            var after = await _fence().ConfigureAwait(false); Check();
            if (before != after) throw new BackendException(BackendErrorKind.WorkspaceChanged, TeamMessages.RefreshFailed);
            Team = team; Projects = rows; Detail = selected; SetupPaused = selected?.Access.SetupPaused ?? paused ?? true;
        }
        catch (Exception e)
        {
            if (!Fresh(id)) return;
            Unavailable = e is TeamWorkspaceUnavailable;
            Message = e switch
            {
                TeamWorkspaceUnavailable => TeamMessages.Unavailable,
                BackendException { Kind: BackendErrorKind.AuthRequired } => SignInMessage,
                TeamProjectAccessUnavailable => new TeamProjectAccessUnavailable().Message,
                _ => RefreshMessage,
            };
        }
        if (id == Interlocked.Read(ref _attempt)) Loading = false;
    }
}

/// <summary>
/// Sends project commands with the Mac's recovery rules (<c>TeamProjectCommandModel</c>): the reviewed command is saved before it is sent, retried
/// unchanged, and cleared only once the service confirmed it. Only one command can be saved at a time, and a reply that arrives after the screen
/// closed or the account changed never clears the saved request.
/// </summary>
public sealed class TeamProjectCommandModel(ITeamProjectManagementService service, TeamCommandVault vault, Func<bool>? isCurrent = null)
{
    readonly Func<bool> _isCurrent = isCurrent ?? (() => true);
    bool _closed;

    public string Account => service.Account;
    public string Origin => service.Origin;
    public TeamProjectCommand? Pending { get; private set; }
    public bool Busy { get; private set; }
    public string? Message { get; private set; }
    public string? Success { get; private set; }
    public TeamProjectCommandReceipt? Receipt { get; private set; }
    public TeamProjectAction? AppliedAction { get; private set; }
    public bool Current => !_closed && _isCurrent();

    public void Close() { _closed = true; Pending = null; Message = null; Success = null; Receipt = null; AppliedAction = null; }

    /// <summary>Forgets the last outcome (message, success, receipt) when the person moves to another page; a saved request is untouched.</summary>
    public void DismissNotices() { if (!Busy) { Message = null; Success = null; Receipt = null; AppliedAction = null; } }

    void Check() { if (!Current) throw new OperationCanceledException(); }

    void Recover()
    {
        var saved = vault.Pending(Account, Origin);
        Check();
        Pending = saved is null ? null : TeamProjectCommand.FromJson(saved);
    }

    public Task LoadAsync() => PerformAsync(() => { Recover(); return Task.CompletedTask; });

    public Task SendAsync(TeamProjectCommand command, DateTimeOffset? now = null) => PerformAsync(async () =>
    {
        var at = now ?? DateTimeOffset.UtcNow;
        Recover();
        if (command.Account != Account || command.Origin != Origin || !command.Retryable(at) || Pending is not null) throw TeamProjectCommand.Invalid;
        vault.Begin(Account, Origin, command.ToJson());
        Check();
        Pending = command;
        await FinishAsync(at).ConfigureAwait(false);
    });

    public Task RetryAsync(DateTimeOffset? now = null)
    {
        var reviewed = Pending;
        if (reviewed is null) return Task.CompletedTask;
        return PerformAsync(async () =>
        {
            Recover();
            if (!reviewed.Equals(Pending)) throw new TeamOrganizationCommandFailure("review_changed");
            await FinishAsync(now ?? DateTimeOffset.UtcNow).ConfigureAwait(false);
        });
    }

    public Task ClearReviewedRequestAsync(TeamProjectCommand reviewed) => PerformAsync(() =>
    {
        Recover();
        if (!reviewed.Equals(Pending)) throw TeamProjectCommand.Invalid;
        vault.Clear(Account, Origin, reviewed.ToJson());
        Check();
        Recover();
        return Task.CompletedTask;
    });

    async Task FinishAsync(DateTimeOffset now)
    {
        var command = Pending ?? throw TeamProjectCommand.Invalid;
        if (!command.Retryable(now)) throw new TeamOrganizationCommandFailure("expired");
        Check();
        var result = await service.CommandAsync(command).ConfigureAwait(false);
        Check();
        if (!command.Confirmed(result.Raw).Equals(result)) throw TeamProjectCommand.Invalid;
        vault.Clear(Account, Origin, command.ToJson());
        Check();
        Pending = null; AppliedAction = command.Action; Receipt = result; Success = command.Action.Success();
        Recover();
    }

    async Task PerformAsync(Func<Task> action)
    {
        if (!Current || Busy) return;
        Busy = true; Message = null; Success = null; Receipt = null; AppliedAction = null;
        try { Check(); await action().ConfigureAwait(false); Check(); }
        catch (Exception error)
        {
            if (!Current) return;
            Message = Receipt is not null ? "The change was confirmed. Refresh project details before making another change."
                : error is TeamOrganizationCommandFailure failure ? failure.Message
                : error is BackendException { Kind: BackendErrorKind.AuthRequired } ? "Sign in again before retrying your saved project request."
                : Pending is not null ? "This request couldn’t be confirmed. Check the latest project details before trying again; the request won’t be replaced automatically."
                : "The project request couldn’t be opened or prepared. Try again.";
        }
        finally { Busy = false; }
    }
}
