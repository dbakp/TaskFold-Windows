using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Outcome of inviting someone: the created invitation row's id and whether the email went out.</summary>
public sealed record InviteResult(string? InvitationId, bool EmailSent, string Message);

/// <summary>
/// Network calls for personal-project sharing, byte for byte what the Mac sends (CollaboratorsView, InvitationsView,
/// Workspace.refreshMemberDirectory, Backend.send for scoped assignment).
/// </summary>
public sealed class CollaborationClient(Backend backend, TimeProvider? time = null)
{
    readonly TimeProvider _time = time ?? backend.Time;

    string Account => (backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;

    /// <summary>
    /// Invites by email: <c>POST /rest/v1/project_collaborators</c> (<c>Prefer: return=representation</c>) then
    /// <c>POST /functions/v1/send-invitation-email</c>. A failed email leaves the invitation in place and is reported in the result.
    /// </summary>
    public async Task<InviteResult> InviteAsync(string projectId, string email, CancellationToken ct = default)
    {
        var invitee = email.Trim();
        var created = await backend.RequestAsync(HttpMethod.Post, "/rest/v1/project_collaborators", ProjectCollaboration.InviteBody(projectId, invitee, Account), true, CloudWire.ReturnRepresentation, ct).ConfigureAwait(false);
        string? id = null;
        try { id = Rec.Parse(created) is JsonArray a ? a.OfType<JsonObject>().FirstOrDefault()?.Id() : null; }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { }
        if (string.IsNullOrEmpty(id)) id = null;
        try
        {
            await backend.RequestAsync(HttpMethod.Post, "/functions/v1/send-invitation-email", ProjectCollaboration.InvitationEmailBody(id, invitee), true, null, ct).ConfigureAwait(false);
            return new InviteResult(id, true, "Invitation sent.");
        }
        catch (BackendException)
        {
            return new InviteResult(id, false, "Invitation created, but its email could not be delivered. The invite is available in Taskfold.");
        }
    }

    /// <summary><c>POST rpc/get_project_collaborators_safe {"_project_id"}</c>: the collaborator rows with names and photos.</summary>
    public async Task<List<JsonObject>> ListCollaboratorsAsync(string projectId, CancellationToken ct = default)
        => CloudWire.Rows(await backend.RequestAsync(HttpMethod.Post, "/rest/v1/rpc/get_project_collaborators_safe", new JsonObject { ["_project_id"] = projectId }, true, null, ct).ConfigureAwait(false));

    /// <summary>
    /// <c>POST rpc/taskfold_project_members {"_project_id"}</c>: people who can receive tasks in the project, each marked
    /// <c>status = "accepted"</c> as the Mac does.
    /// </summary>
    public async Task<List<JsonObject>> ListMembersAsync(string projectId, CancellationToken ct = default)
    {
        var people = CloudWire.Rows(await backend.RequestAsync(HttpMethod.Post, "/rest/v1/rpc/taskfold_project_members", new JsonObject { ["_project_id"] = projectId }, true, null, ct).ConfigureAwait(false));
        foreach (var p in people) p["status"] = "accepted";
        return people;
    }

    /// <summary>Accepts or declines: <c>PATCH project_collaborators?id=eq.{id}</c> with <c>{status[, accepted_at]}</c>.</summary>
    public Task RespondAsync(string invitationId, bool accept, CancellationToken ct = default)
        => backend.RequestAsync(HttpMethod.Patch, "/rest/v1/project_collaborators?id=eq." + CloudWire.Id(invitationId), ProjectCollaboration.ResponseBody(accept, _time.GetUtcNow()), true, null, ct);

    /// <summary>Removes a collaborator (owner): <c>DELETE project_collaborators?id=eq.{membershipId}</c>.</summary>
    public Task RemoveAsync(string membershipId, CancellationToken ct = default)
        => backend.RequestAsync(HttpMethod.Delete, "/rest/v1/project_collaborators?id=eq." + CloudWire.Id(membershipId), null, true, null, ct);

    /// <summary>Leaves a project: <c>DELETE project_collaborators?project_id=eq.{p}&amp;user_id=eq.{me}</c>.</summary>
    public Task LeaveAsync(string projectId, CancellationToken ct = default)
        => backend.RequestAsync(HttpMethod.Delete, $"/rest/v1/project_collaborators?project_id=eq.{CloudWire.Id(projectId)}&user_id=eq.{CloudWire.Id(Account)}", null, true, null, ct);

    /// <summary>
    /// Sends a task assignment edit the way Backend.send does: a fenced edit (see <see cref="ProjectCollaboration.IsScoped"/>) goes to
    /// <c>rpc/taskfold_assign_task_scoped</c>, anything else to <c>rpc/taskfold_patch_task</c>; both take <c>{_id,_base,_changes}</c>.
    /// The answer must be the same task and, for a fenced edit, still in the fenced project and generation with the requested assignee.
    /// </summary>
    public async Task<JsonObject> SendAssignmentAsync(Mutation change, CancellationToken ct = default)
    {
        if (change.Table != "tasks" || change.Method != Mutation.Patch || change.Baseline is null || !change.Fields.All(f => change.Baseline.ContainsKey(f.Key)))
            throw BackendException.ConflictLocal("This older queued edit needs review before replacing synced values.");
        var scoped = ProjectCollaboration.IsScoped(change);
        var body = new JsonObject { ["_id"] = change.RecordId, ["_base"] = change.Baseline.Clone(), ["_changes"] = change.Fields.Clone() };
        var path = "/rest/v1/rpc/" + (scoped ? "taskfold_assign_task_scoped" : "taskfold_patch_task");
        var saved = CloudWire.Object(await backend.RequestAsync(HttpMethod.Post, path, body, true, null, ct).ConfigureAwait(false));
        if (!string.Equals(saved.Id(), change.RecordId, StringComparison.OrdinalIgnoreCase))
            throw new BackendException(BackendErrorKind.Unconfirmed, "The server did not confirm this edit. Your change is saved on this device.");
        if (scoped && (!ProjectCollaboration.PermitsScope(change, saved) || !ProjectCollaboration.SameIdentity(saved["assigned_to"], change.Fields["assigned_to"])))
            throw new BackendException(BackendErrorKind.Unconfirmed, "The server did not confirm this assignment. Your choice is saved on this device.");
        return saved;
    }
}
