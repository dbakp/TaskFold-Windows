using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Who may see a team project (the Mac's <c>TeamProjectVisibility</c>): everyone on the team, or only people given access.</summary>
public enum TeamProjectVisibility { Team, Private }

/// <summary>Whether a team's projects are live or read-only because the team is archived (the Mac's <c>TeamProjectState</c>).</summary>
public enum TeamProjectState { Active, Archived }

public static class TeamProjectRoles
{
    public static string Wire(this TeamProjectRole role) => role.ToString().ToLowerInvariant();
    public static string Title(this TeamProjectRole role) => role.ToString();
    public static TeamProjectRole? Parse(string? wire) => TeamCompletionRoles.Parse(wire);
    public static readonly IReadOnlyList<TeamProjectRole> All = [TeamProjectRole.Manager, TeamProjectRole.Editor, TeamProjectRole.Viewer];
}

public static class TeamProjectVisibilities
{
    public static string Wire(this TeamProjectVisibility v) => v == TeamProjectVisibility.Team ? "team" : "private";
    public static TeamProjectVisibility? Parse(string? wire) => wire switch { "team" => TeamProjectVisibility.Team, "private" => TeamProjectVisibility.Private, _ => null };
}

/// <summary>The project was revoked or removed (the Mac's <c>TeamProjectAccessUnavailable</c>, answered as PT404).</summary>
public sealed class TeamProjectAccessUnavailable() : Exception("This project is no longer available to your account.");

/// <summary>Strict reads of JSON values: a string "3" is never the number 3, and a missing key is never JSON null.</summary>
internal static class TeamProjectJson
{
    public static bool TryNumber(JsonNode? node, out double value)
    {
        value = 0;
        return node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
            && double.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    /// <summary>A finite integer revision from 1 to 2^53-1 (the Mac's <c>TeamProjectValue.revision</c>).</summary>
    public static double Revision(JsonNode? node)
        => TryNumber(node, out var n) && n >= 1 && n <= 9_007_199_254_740_991 && Math.Floor(n) == n ? n : throw TeamValue.Invalid;

    public static bool IsNumber(JsonNode? node, double expected) => TryNumber(node, out var n) && n == expected;
    public static bool IsString(JsonNode? node, string expected) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() == expected;

    public static bool TryBool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue v) return false;
        switch (v.GetValueKind()) { case JsonValueKind.True: value = true; return true; case JsonValueKind.False: return true; default: return false; }
    }

    public static bool IsBool(JsonNode? node, bool expected) => TryBool(node, out var b) && b == expected;

    /// <summary>JSON null that is present on the row (an absent key is not null).</summary>
    public static bool IsNullValue(JsonObject row, string key) => row.TryGetPropertyValue(key, out var v) && v is null;

    /// <summary>An integer count from 1 to 1000 (a reviewed branch size).</summary>
    public static bool Count(JsonNode? node, out int count)
    {
        count = 0;
        if (!TryNumber(node, out var n) || n < 1 || n > 1000 || Math.Floor(n) != n) return false;
        count = (int)n; return true;
    }

    /// <summary>Equal as the Mac's JSON equality sees it: same kind, same string, same number, same boolean, both null.</summary>
    public static bool Same(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (TryNumber(a, out var x)) return TryNumber(b, out var y) && x == y;
        if (a is JsonValue av && b is JsonValue bv && av.GetValueKind() != JsonValueKind.Number && bv.GetValueKind() != JsonValueKind.Number) return Rec.Same(a, b);
        return false;
    }
}

/// <summary>The team half of every project answer: protocol, account, team, the team's state and revision, and whether setup is paused.</summary>
internal readonly record struct TeamProjectContext(double Revision, TeamProjectState State, bool Paused)
{
    public static TeamProjectContext Read(JsonObject root, string account, string team)
    {
        if (!TeamValue.IsId(account) || !TeamValue.IsId(team) || !TeamProjectJson.IsNumber(root["protocol"], 1)
            || !TeamProjectJson.IsString(root["account"], account) || !TeamProjectJson.IsString(root["team_id"], team)
            || root.Str("team_state") is not ("active" or "archived") || !TeamProjectJson.TryBool(root["setup_paused"], out var paused)) throw TeamValue.Invalid;
        return new TeamProjectContext(TeamProjectJson.Revision(root["team_revision"]), root.Str("team_state") == "archived" ? TeamProjectState.Archived : TeamProjectState.Active, paused);
    }
}

/// <summary>A project's own and inherited archive state. Absence means an older service, never an invented active project.</summary>
public sealed record TeamProjectArchiveState(bool Own, bool Inherited)
{
    public bool Effective => Own || Inherited;
    public string Title => Inherited ? (Own ? "Archived · parent also archived" : "Archived with parent") : Own ? "Archived" : "Active";

    /// <summary>Null when the row carries none of the three keys; invalid when it carries some or the wrong values.</summary>
    public static TeamProjectArchiveState? Read(JsonObject row)
    {
        string[] keys = ["project_state_protocol", "is_archived", "ancestor_archived"];
        if (keys.All(k => !row.ContainsKey(k))) return null;
        if (!TeamProjectJson.IsNumber(row["project_state_protocol"], 1) || !TeamProjectJson.TryBool(row["is_archived"], out var own) || !TeamProjectJson.TryBool(row["ancestor_archived"], out var inherited)) throw TeamValue.Invalid;
        return new TeamProjectArchiveState(own, inherited);
    }
}

/// <summary>Where a project sits: its parent (never itself), or an unavailable parent the person may not see.</summary>
public sealed record TeamProjectHierarchy(string? Parent, bool ParentUnavailable)
{
    public static TeamProjectHierarchy? Read(JsonObject row, string project)
    {
        if (new[] { "project_hierarchy_protocol", "parent_id", "parent_unavailable" }.All(k => !row.ContainsKey(k))) return null;
        if (!TeamProjectJson.IsNumber(row["project_hierarchy_protocol"], 1) || !TeamProjectJson.TryBool(row["parent_unavailable"], out var unavailable)) throw TeamValue.Invalid;
        var parent = TeamValue.OptionalId(row, "parent_id");
        if (parent == project || (unavailable && parent is not null)) throw TeamValue.Invalid;
        return new TeamProjectHierarchy(parent, unavailable);
    }
}

/// <summary>
/// What the service says the person may do in one team project (the Mac's <c>TeamProjectAccess</c>). Context is part of the value: a caller
/// must not reuse it in another account, server or workspace. A creator id never implies any of these permissions, and task editing is
/// never inferred (<see cref="CanEditTasks"/> is always false here; the service must say false too).
/// </summary>
public sealed record TeamProjectAccess
{
    public string Id { get; }
    public string Team { get; }
    public string Account { get; }
    public string Origin { get; }
    public double Revision { get; }
    public double TeamRevision { get; }
    public TeamProjectState State { get; }
    public bool SetupPaused { get; }
    public TeamProjectRole Role { get; }
    public TeamProjectVisibility Visibility { get; }
    public string? Folder { get; }
    public bool CanManageAccess { get; }
    public string? Name { get; }
    public TeamProjectArchiveState? Archive { get; }
    public TeamProjectHierarchy? Hierarchy { get; }
    public bool CanEditTasks => false;

    /// <summary>A project detail answer: team context plus the project row; the row must be <paramref name="project"/>.</summary>
    public TeamProjectAccess(JsonObject detail, string account, string origin, string team, string project)
        : this(detail, TeamProjectContext.Read(detail, account, team), account, origin, team)
    {
        if (Id != project) throw TeamValue.Invalid;
    }

    internal TeamProjectAccess(JsonObject row, TeamProjectContext context, string account, string origin, string team)
    {
        var id = row.Str("id");
        var role = TeamProjectRoles.Parse(row.Str("role"));
        var visibility = TeamProjectVisibilities.Parse(row.Str("visibility"));
        if (!TeamValue.IsId(id) || !TeamProjectJson.IsString(row["team_id"], team) || role is null || visibility is null
            || !TeamProjectJson.IsBool(row["can_edit_tasks"], false) || !TeamProjectJson.TryBool(row["can_manage_access"], out var manage) || manage != (role == TeamProjectRole.Manager)) throw TeamValue.Invalid;
        Archive = TeamProjectArchiveState.Read(row);
        Hierarchy = TeamProjectHierarchy.Read(row, id!);
        Id = id!; Team = team; Account = account; Origin = origin;
        Revision = TeamProjectJson.Revision(row["revision"]); TeamRevision = context.Revision;
        Folder = TeamValue.OptionalId(row, "folder_id");
        Role = role.Value; Visibility = visibility.Value; State = context.State; SetupPaused = context.Paused; CanManageAccess = manage;
        Name = TeamOrganizationDetail.Member.Identity(row["name"]);
    }

    public bool Belongs(string account, string origin, string team) => Account == account && Origin == origin && Team == team;

    /// <summary>The name shown for a project, or a short reference when it has none the person may see.</summary>
    public string Title => Name ?? "Project " + Id[^8..];
}

/// <summary>One page of the projects a person can see in a team: at most 100 rows, sorted by id, with a cursor that must continue exactly after the last row.</summary>
public sealed class TeamProjectPage
{
    public string Account { get; }
    public string Origin { get; }
    public string Team { get; }
    public IReadOnlyList<TeamProjectAccess> Projects { get; }
    public string? Next { get; }
    public double TeamRevision { get; }
    public TeamProjectState State { get; }
    public bool SetupPaused { get; }

    public TeamProjectPage(JsonObject root, string account, string origin, string team, string? after, int limit = 50)
    {
        var context = TeamProjectContext.Read(root, account, team);
        if (limit is < 1 or > 100 || (after is not null && !TeamValue.IsId(after)) || !TeamProjectJson.IsBool(root["task_writes_enabled"], false)
            || root["projects"] is not JsonArray values || values.Count > limit) throw TeamValue.Invalid;
        var rows = values.Select(v => v is JsonObject row ? new TeamProjectAccess(row, context, account, origin, team) : throw TeamValue.Invalid).ToList();
        var ids = rows.Select(r => r.Id).ToList();
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count || !ids.SequenceEqual(ids.Order(StringComparer.Ordinal)) || (after is not null && !ids.All(i => string.CompareOrdinal(i, after) > 0))) throw TeamValue.Invalid;
        var cursor = TeamValue.OptionalId(root, "next_cursor");
        if (cursor is not null && !(rows.Count == limit && cursor == ids[^1])) throw TeamValue.Invalid;
        Account = account; Origin = origin; Team = team; Projects = rows; Next = cursor;
        TeamRevision = context.Revision; State = context.State; SetupPaused = context.Paused;
    }
}
