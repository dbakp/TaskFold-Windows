using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Taskfold.App.Views.Organize;

/// <summary>What a person may do in a shared project. Personal-project sharing on the server has one non-owner role (Editor).</summary>
public enum ShareRole { Owner, Editor, Viewer }

/// <summary>Where a membership stands.</summary>
public enum ShareStatus { Pending, Accepted, Declined }

/// <summary>One row of the member list: an accepted member or an invitation.</summary>
public sealed record ShareMember(string Id, string Name, string Email, ShareRole Role, ShareStatus Status, bool IsYou = false);

/// <summary>An invitation addressed to the signed-in person.</summary>
public sealed record ProjectInvitation(string Id, string ProjectId, string ProjectName, string InvitedBy);

/// <summary>The outcome of a collaboration call; <see cref="Message"/> is shown to the person when it failed.</summary>
public sealed record ShareResult(bool Ok, string? Message = null)
{
    public static readonly ShareResult Success = new(true);
    public static ShareResult Fail(string message) => new(false, message);
}

/// <summary>
/// The collaboration API the Share and Invitations dialogs talk to. The Core port of the collaboration client is pending;
/// until it exists the app uses <see cref="UnavailableCollaboration"/>. Implement this over the real backend and assign it to
/// <see cref="CollaborationServices.Current"/> at startup.
/// </summary>
public interface ICollaboration
{
    /// <summary>False while sharing cannot work (the dialogs show <see cref="UnavailableReason"/> and disable their controls).</summary>
    bool Available { get; }
    /// <summary>Why sharing is not available, in a sentence for the person.</summary>
    string UnavailableReason { get; }
    /// <summary>Whether a view-only role can be offered. Personal projects have a single non-owner role on the server.</summary>
    bool OffersViewerRole => true;

    /// <summary>Owner, accepted members and pending invitations of a project.</summary>
    Task<IReadOnlyList<ShareMember>> MembersAsync(string projectId, CancellationToken cancel = default);
    /// <summary>Invitations waiting for the signed-in person.</summary>
    Task<IReadOnlyList<ProjectInvitation>> InvitationsAsync(CancellationToken cancel = default);
    /// <summary>Invites by email (owner only).</summary>
    Task<ShareResult> InviteAsync(string projectId, string email, ShareRole role, CancellationToken cancel = default);
    /// <summary>Changes a member's role (owner only).</summary>
    Task<ShareResult> ChangeRoleAsync(string projectId, string memberId, ShareRole role, CancellationToken cancel = default);
    /// <summary>Removes a member or cancels an invitation (owner only).</summary>
    Task<ShareResult> RemoveAsync(string projectId, string memberId, CancellationToken cancel = default);
    /// <summary>The signed-in person leaves a project they were invited to.</summary>
    Task<ShareResult> LeaveAsync(string projectId, CancellationToken cancel = default);
    /// <summary>Accepts or declines an invitation.</summary>
    Task<ShareResult> RespondAsync(string invitationId, bool accept, CancellationToken cancel = default);
}

/// <summary>Holds the collaboration implementation in use.</summary>
public static class CollaborationServices
{
    public static ICollaboration Current { get; set; } = new UnavailableCollaboration();
}

/// <summary>The stand-in until the real client is connected: every call reports that sharing is not available yet.</summary>
public class UnavailableCollaboration : ICollaboration
{
    public const string Message = "Sharing is not available yet.";

    public bool Available => false;
    public virtual string UnavailableReason => Message;

    public Task<IReadOnlyList<ShareMember>> MembersAsync(string projectId, CancellationToken cancel = default) => Task.FromResult<IReadOnlyList<ShareMember>>([]);
    public Task<IReadOnlyList<ProjectInvitation>> InvitationsAsync(CancellationToken cancel = default) => Task.FromResult<IReadOnlyList<ProjectInvitation>>([]);
    public Task<ShareResult> InviteAsync(string projectId, string email, ShareRole role, CancellationToken cancel = default) => Task.FromResult(ShareResult.Fail(Message));
    public Task<ShareResult> ChangeRoleAsync(string projectId, string memberId, ShareRole role, CancellationToken cancel = default) => Task.FromResult(ShareResult.Fail(Message));
    public Task<ShareResult> RemoveAsync(string projectId, string memberId, CancellationToken cancel = default) => Task.FromResult(ShareResult.Fail(Message));
    public Task<ShareResult> LeaveAsync(string projectId, CancellationToken cancel = default) => Task.FromResult(ShareResult.Fail(Message));
    public Task<ShareResult> RespondAsync(string invitationId, bool accept, CancellationToken cancel = default) => Task.FromResult(ShareResult.Fail(Message));
}
