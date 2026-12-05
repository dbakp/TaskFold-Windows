using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>
/// <see cref="ICollaboration"/> over the Core <see cref="CollaborationClient"/>. The server has two roles for a personal project, owner and
/// collaborator; collaborator is shown as "Can edit". Viewing-only sharing does not exist for personal projects, so it is refused plainly.
/// Invitations are the pending <c>project_collaborators</c> rows the sync already holds, exactly as on the Mac.
/// </summary>
public sealed class CoreCollaboration : ICollaboration
{
    public const string SignedOutReason = "Sign in to share projects";
    public const string ViewerRefusal = "People you invite can view and edit this project's tasks. View-only sharing is not available.";

    static AppHost Host => AppHost.Current;

    public bool Available => CloudServices.Available;
    public string UnavailableReason => Available ? "" : SignedOutReason;
    public bool OffersViewerRole => false;

    static ShareResult Failed(Exception e) => ShareResult.Fail(CloudServices.Say(e));

    public async Task<IReadOnlyList<ShareMember>> MembersAsync(string projectId, CancellationToken cancel = default)
    {
        if (!Available) return [];
        var project = Host.Find("projects", projectId) ?? throw new FeatureFailure("This project is no longer available.");
        var me = Host.UserId;
        var rows = await CloudServices.Collaboration.ListCollaboratorsAsync(projectId, cancel);
        List<JsonObject> directory = [];
        try { directory = await CloudServices.Collaboration.ListMembersAsync(projectId, cancel); MemberDirectory.Seed(projectId, directory); }
        catch (OperationCanceledException) { throw; }
        catch { /* names fall back to the emails already on the rows */ }
        var profile = Host.Find("profiles", me);
        var identity = new JsonObject { ["user_id"] = me, ["display_name"] = profile?.StrOr("display_name") ?? "", ["avatar_url"] = profile?.StrOr("avatar_url") ?? "" };
        var roster = ProjectCollaboration.Roster(project, rows, directory, identity, me);
        return roster.Where(r => r.StrOr("status") != "declined").Select(r => Map(r, me)).ToList();
    }

    static ShareMember Map(JsonObject person, string me)
    {
        var role = person.StrOr("role") == "owner" ? ShareRole.Owner : ShareRole.Editor;
        var status = person.StrOr("status") switch { "accepted" => ShareStatus.Accepted, "declined" => ShareStatus.Declined, _ => ShareStatus.Pending };
        var email = person.StrOr("invited_email");
        return new ShareMember(person.Id(), person.StrOr("display_name"), email, role, status, string.Equals(person.StrOr("user_id"), me, StringComparison.OrdinalIgnoreCase));
    }

    public Task<IReadOnlyList<ProjectInvitation>> InvitationsAsync(CancellationToken cancel = default)
    {
        var host = Host;
        var email = host.Email ?? "";
        IReadOnlyList<ProjectInvitation> list = ProjectCollaboration.PendingInvitations(host.Rows("project_collaborators"), host.UserId, email)
            .Select(r => new ProjectInvitation(r.Id(), r.StrOr("project_id"), host.Find("projects", r.StrOr("project_id"))?.StrOr("name") is { Length: > 0 } n ? n : "Project invitation", ""))
            .ToList();
        return Task.FromResult(list);
    }

    public async Task<ShareResult> InviteAsync(string projectId, string email, ShareRole role, CancellationToken cancel = default)
    {
        if (!Available) return ShareResult.Fail(SignedOutReason);
        if (role == ShareRole.Viewer) return ShareResult.Fail(ViewerRefusal);
        try
        {
            var result = await CloudServices.Collaboration.InviteAsync(projectId, email, cancel);
            return result.EmailSent ? ShareResult.Success : ShareResult.Fail(result.Message);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return Failed(e); }
    }

    public Task<ShareResult> ChangeRoleAsync(string projectId, string memberId, ShareRole role, CancellationToken cancel = default)
        => Task.FromResult(role == ShareRole.Editor ? ShareResult.Success : ShareResult.Fail(ViewerRefusal));

    public async Task<ShareResult> RemoveAsync(string projectId, string memberId, CancellationToken cancel = default)
    {
        if (!Available) return ShareResult.Fail(SignedOutReason);
        if (memberId.StartsWith("owner:", StringComparison.Ordinal)) return ShareResult.Fail("The owner cannot be removed.");
        try { await CloudServices.Collaboration.RemoveAsync(memberId, cancel); Host.SyncNow(); return ShareResult.Success; }
        catch (Exception e) when (e is not OperationCanceledException) { return Failed(e); }
    }

    public async Task<ShareResult> LeaveAsync(string projectId, CancellationToken cancel = default)
    {
        if (!Available) return ShareResult.Fail(SignedOutReason);
        try { await CloudServices.Collaboration.LeaveAsync(projectId, cancel); Host.SyncNow(); return ShareResult.Success; }
        catch (Exception e) when (e is not OperationCanceledException) { return Failed(e); }
    }

    public async Task<ShareResult> RespondAsync(string invitationId, bool accept, CancellationToken cancel = default)
    {
        if (!Available) return ShareResult.Fail(SignedOutReason);
        try { await CloudServices.Collaboration.RespondAsync(invitationId, accept, cancel); Host.SyncNow(); return ShareResult.Success; }
        catch (Exception e) when (e is not OperationCanceledException) { return Failed(e); }
    }
}
