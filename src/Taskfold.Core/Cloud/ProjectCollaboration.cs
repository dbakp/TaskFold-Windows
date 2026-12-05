using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Personal-project collaboration, pure parts (Collaboration.swift, Views/Editors.swift CollaboratorsView and
/// InvitationsView, Models.swift TaskAssignment): invitation rows, the roster, pending invitations and the
/// assignment routing that decides when a task edit goes through <c>taskfold_assign_task_scoped</c>.
/// </summary>
public static class ProjectCollaboration
{
    static readonly StringComparer NameOrder = StringComparer.Create(CultureInfo.InvariantCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    /// <summary>The row an owner inserts to invite someone: <c>{project_id, invited_email, invited_by}</c> (email trimmed, otherwise as typed).</summary>
    public static JsonObject InviteBody(string projectId, string email, string inviterId)
        => new() { ["project_id"] = projectId, ["invited_email"] = email.Trim(), ["invited_by"] = inviterId };

    /// <summary>Body of the <c>send-invitation-email</c> call: only the invitation id when the insert returned a row, else the typed email.</summary>
    public static JsonObject InvitationEmailBody(string? invitationId, string email)
        => invitationId is { Length: > 0 } ? new JsonObject { ["invitationId"] = invitationId } : new JsonObject { ["inviteeEmail"] = email.Trim() };

    /// <summary>Body of the accept/decline PATCH: <c>{status}</c>, plus <c>accepted_at</c> (UTC, whole seconds) on accept.</summary>
    public static JsonObject ResponseBody(bool accept, DateTimeOffset now)
    {
        var body = new JsonObject { ["status"] = accept ? "accepted" : "declined" };
        if (accept) body["accepted_at"] = Wire.Instant(now);
        return body;
    }

    /// <summary>Invitations waiting for this account: pending rows addressed to its id or (case-insensitively) its email.</summary>
    public static List<JsonObject> PendingInvitations(IEnumerable<JsonObject> collaboratorRows, string userId, string email)
        => collaboratorRows.Where(r => r.StrOr("status") == "pending"
            && (r.StrOr("user_id") == userId || string.Equals(r.StrOr("invited_email"), email, StringComparison.OrdinalIgnoreCase))).ToList();

    /// <summary>Tasks assigned to the signed-in account ("Assigned to me"). Ids compare case-insensitively.</summary>
    public static List<JsonObject> AssignedToMe(IEnumerable<JsonObject> activeTasks, string userId)
        => activeTasks.Where(t => string.Equals(t.StrOr("assigned_to"), userId, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>
    /// Who a task can be assigned to (TaskAssignment.members): the owner plus accepted collaborators, keyed by person id.
    /// A missing name falls back to the invited email or "Project collaborator"; the current user's own profile
    /// name and photo win, and the owner who has no name is shown as "You" to themselves.
    /// </summary>
    public static List<JsonObject> Members(JsonObject project, IEnumerable<JsonObject> collaborators, string currentUser, JsonObject profile)
    {
        var owner = project.StrOr("user_id");
        var people = new Dictionary<string, JsonObject>();
        if (owner.Length > 0) people[owner] = new JsonObject { ["id"] = owner, ["display_name"] = "Project owner", ["display_name_is_fallback"] = true };
        foreach (var person in collaborators)
        {
            if (person.StrOr("status") != "accepted" || person.StrOr("user_id").Length == 0) continue;
            var id = person.StrOr("user_id");
            var member = person.Clone();
            member["id"] = id;
            if (member.StrOr("display_name").Length == 0)
            {
                member["display_name_is_fallback"] = true;
                member["display_name"] = person.StrOr("invited_email").Length == 0 ? "Project collaborator" : person.StrOr("invited_email");
            }
            people[id] = member;
        }
        if (people.TryGetValue(currentUser, out var me))
        {
            if (profile.StrOr("display_name").Trim().Length > 0)
            {
                me["display_name_is_fallback"] = false;
                me["display_name"] = profile["display_name"]?.DeepClone();
            }
            else if (me.StrOr("display_name") == "Project owner") me["display_name"] = "You";
            if (profile.StrOr("avatar_url").Length > 0) me["avatar_url"] = profile["avatar_url"]?.DeepClone();
        }
        return people.Values.OrderBy(p => p.StrOr("display_name"), NameOrder).ToList();
    }

    /// <summary>
    /// The collaborator list shown in the sharing sheet: server rows with names and photos filled in from the
    /// member directory, plus a synthetic owner row (<c>id = "owner:" + project id</c>) when the owner has no row.
    /// </summary>
    public static List<JsonObject> Roster(JsonObject project, IEnumerable<JsonObject> collaborators, IEnumerable<JsonObject> directory, JsonObject accountIdentity, string currentUser)
    {
        var rows = collaborators.Select(r => r.Clone()).ToList();
        var identities = directory.Select(p => p.StrOr("user_id") == currentUser ? accountIdentity : p).ToList();
        var isOwner = project.StrOr("user_id") == currentUser;
        if (!identities.Any(p => p.StrOr("user_id") == currentUser)
            && (isOwner || collaborators.Any(c => c.StrOr("user_id") == currentUser && c.StrOr("status") == "accepted")))
            identities.Add(accountIdentity);
        foreach (var row in rows.Where(r => r.StrOr("status") == "accepted"))
        {
            var identity = identities.FirstOrDefault(p => p.StrOr("user_id") == row.StrOr("user_id"));
            if (identity is null) continue;
            foreach (var key in new[] { "display_name", "avatar_url" })
                if (identity.StrOr(key).Length > 0) row[key] = identity[key]?.DeepClone();
        }
        var ownerId = project.StrOr("user_id");
        if (!rows.Any(r => r.StrOr("user_id") == ownerId) && identities.FirstOrDefault(p => p.StrOr("user_id") == ownerId) is { } ownerIdentity)
        {
            var o = ownerIdentity.Clone();
            o["id"] = "owner:" + project.Id(); o["role"] = "owner"; o["status"] = "accepted";
            rows.Insert(0, o);
        }
        return rows;
    }

    /// <summary>The line under a collaborator's name: status capitalised, then the role.</summary>
    public static string StatusLine(JsonObject person)
    {
        var status = person.StrOr("status");
        return (status.Length == 0 ? "" : char.ToUpperInvariant(status[0]) + status[1..]) + " · " + person.StrOr("role");
    }

    /// <summary>The name shown for a collaborator: display name, else the invited email.</summary>
    public static string DisplayName(JsonObject person) => person.StrOr("display_name").Length == 0 ? person.StrOr("invited_email") : person.StrOr("display_name");

    // ------------------------------------------------------------------ assignment routing

    /// <summary>The "assigned collaborator" fallback the Mac shows when a person cannot be resolved.</summary>
    public const string UnknownAssignee = "Assigned collaborator";

    /// <summary>Two identities are the same when both are UUIDs that parse equal (any spelling), else when they are exactly equal.</summary>
    public static bool SameIdentity(JsonNode? a, JsonNode? b)
    {
        if (a is JsonValue x && b is JsonValue y && x.TryGetValue<string>(out var s) && y.TryGetValue<string>(out var t) && Guid.TryParse(s, out var g) && Guid.TryParse(t, out var h)) return g == h;
        return Rec.Same(a, b);
    }

    /// <summary>
    /// A no-op <c>project_id</c> next to <c>assigned_to</c> on a task PATCH is a server-checked context fence:
    /// when this returns true the Mac sends the edit to <c>taskfold_assign_task_scoped</c> instead of <c>taskfold_patch_task</c>.
    /// Requires a baseline carrying the same project id (a JSON null counts) and a <c>task_generation</c>.
    /// </summary>
    public static bool IsScoped(Mutation change)
    {
        if (change.Table != "tasks" || change.Method != Mutation.Patch || !change.Fields.ContainsKey("assigned_to")) return false;
        if (!change.Fields.TryGetPropertyValue("project_id", out var project) || change.Baseline is not { } baseline) return false;
        if (!baseline.TryGetPropertyValue("project_id", out var original) || !baseline.ContainsKey("task_generation")) return false;
        return SameIdentity(project, original);
    }

    /// <summary>Whether <c>current</c> (the server's answer) is still in the project and generation the edit was fenced to; true for an unfenced edit.</summary>
    public static bool PermitsScope(Mutation change, JsonObject current)
    {
        if (!IsScoped(change)) return true;
        return SameIdentity(change.Fields["project_id"], current["project_id"]) && SameIdentity(change.Baseline!["task_generation"], current["task_generation"]);
    }

    /// <summary>Message of the failure raised when a fenced assignment no longer matches the task.</summary>
    public const string StaleMoveMessage = "This task moved or was replaced. Reopen it before applying this saved action. Your task is unchanged.";

    /// <summary>
    /// Splits a task edit that touches <c>project_id</c> and/or <c>assigned_to</c> into the writes the Mac queues:
    /// a move clears the assignee (and the section unless given) and a following fenced assignment carries the new person;
    /// an assignment alone is fenced with the task's current project and generation. Throws <see cref="InvalidOperationException"/>
    /// for a stale fence or for assigning an Inbox task to anyone but its owner.
    /// </summary>
    public static List<Mutation> AssignmentMutations(Mutation change, JsonObject? existing)
    {
        if (IsScoped(change))
        {
            if (existing is null || !PermitsScope(change, existing)) throw new InvalidOperationException(StaleMoveMessage);
            return [change];
        }
        if (change.Table != "tasks" || change.Method != Mutation.Patch || existing is null) return [change];
        if (!change.Fields.TryGetPropertyValue("project_id", out var project) || SameIdentity(project, existing["project_id"]))
        {
            if (!change.Fields.ContainsKey("assigned_to")) return [change];
            var assignment = change.Copy();
            assignment.Fields["project_id"] = existing["project_id"]?.DeepClone();
            if (assignment.Baseline is { } b)
            {
                if (!b.ContainsKey("project_id")) b["project_id"] = existing["project_id"]?.DeepClone();
                if (!b.ContainsKey("task_generation")) b["task_generation"] = existing["task_generation"]?.DeepClone();
            }
            if (!PermitsScope(assignment, existing)) throw new InvalidOperationException(StaleMoveMessage);
            return [assignment];
        }
        var move = change.Copy();
        move.Fields["assigned_to"] = null;
        if (!move.Fields.ContainsKey("section_id")) move.Fields["section_id"] = null;
        move.Fields.Remove("subtasks"); move.Baseline?.Remove("subtasks");
        if (move.Baseline is { } mb)
            foreach (var field in new[] { "assigned_to", "section_id" })
                if (move.Fields.ContainsKey(field) && !mb.ContainsKey(field)) mb[field] = existing[field]?.DeepClone();
        if (change.Fields.TryGetPropertyValue("assigned_to", out var person) && Rec.Text(person) is { } text && text != "null" && text != "\"\"")
        {
            var projectIsNull = project is null;
            if (projectIsNull && !SameIdentity(person, existing["user_id"]))
                throw new InvalidOperationException("Inbox tasks can only be assigned to the task’s owner. Your task is unchanged.");
            var follow = new Mutation
            {
                Table = "tasks", RecordId = change.RecordId, Method = Mutation.Patch,
                Fields = new JsonObject { ["assigned_to"] = person?.DeepClone(), ["project_id"] = project?.DeepClone() },
                Baseline = new JsonObject { ["assigned_to"] = null, ["project_id"] = project?.DeepClone(), ["task_generation"] = existing["task_generation"]?.DeepClone() },
            };
            return [move, follow];
        }
        return [move];
    }
}
