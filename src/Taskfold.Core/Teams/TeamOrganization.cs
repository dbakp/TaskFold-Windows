using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Organization roles never imply permission to read or edit a project (the Mac's <c>TeamOrganizationRole</c>).</summary>
public enum TeamOrganizationRole { Owner, Admin, Member, Guest }

public static class TeamOrganizationRoles
{
    public static string Wire(this TeamOrganizationRole role) => role.ToString().ToLowerInvariant();
    public static string Title(this TeamOrganizationRole role) => role.ToString();
    /// <summary>Owners and admins see the member directory, invitations and folders management.</summary>
    public static bool DirectoryVisible(this TeamOrganizationRole role) => role is TeamOrganizationRole.Owner or TeamOrganizationRole.Admin;

    public static TeamOrganizationRole? Parse(string? wire) => wire switch
    {
        "owner" => TeamOrganizationRole.Owner, "admin" => TeamOrganizationRole.Admin, "member" => TeamOrganizationRole.Member, "guest" => TeamOrganizationRole.Guest, _ => null,
    };
}

/// <summary>Validators for organization answers and commands (the Mac's <c>TeamOrganizationValue</c>).</summary>
public static class TeamOrganizationValue
{
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, TeamMessages.DetailsInvalid);

    public static string Id(JsonNode? value)
        => value is JsonValue v && v.TryGetValue<string>(out var s) && TeamValue.IsId(s) ? s : throw Invalid;

    /// <summary>A team or folder name: not blank, at most 100 scalars and 400 UTF-8 bytes, no control characters.</summary>
    public static bool ValidName(string? name)
        => name is not null && name.Trim().Length > 0 && CloudText.Scalars(name) <= 100 && Encoding.UTF8.GetByteCount(name) <= 400 && !CloudText.HasControl(name);

    public static string Name(JsonNode? value)
        => value is JsonValue v && v.TryGetValue<string>(out var s) && ValidName(s) ? s : throw Invalid;

    public static DateTimeOffset Date(JsonNode? value) => CloudText.Date(value) ?? throw Invalid;

    public static List<JsonObject> Rows(JsonNode? value, int limit)
    {
        if (value is not JsonArray a || a.Count > limit) throw Invalid;
        return a.Select(n => n as JsonObject ?? throw Invalid).ToList();
    }

    public static void Unique<T>(IEnumerable<T> values, Func<T, string> key)
    {
        var list = values.Select(key).ToList();
        if (list.Distinct(StringComparer.Ordinal).Count() != list.Count) throw Invalid;
    }

    /// <summary>The account must be a canonical id and the origin a plain https origin (no path, query, user or fragment).</summary>
    public static void Scope(string account, string origin)
    {
        if (!TeamValue.IsId(account) || CloudText.Origin(origin) != origin) throw Invalid;
    }

    /// <summary>An email as the Mac accepts it: 3 to 254 scalars, exactly one "@" with text on both sides, no control or white space.</summary>
    public static bool ValidEmail(string value)
    {
        var parts = value.Split('@');
        return CloudText.Scalars(value) is >= 3 and <= 254 && parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0
            && !CloudText.HasControl(value) && !value.Any(char.IsWhiteSpace);
    }
}

public sealed record TeamOrganization(string Id, string Name, TeamOrganizationRole Role, bool Archived, double Revision)
{
    public static TeamOrganization Parse(JsonObject row)
    {
        var id = TeamOrganizationValue.Id(row["id"]);
        var name = TeamOrganizationValue.Name(row["name"]);
        var role = TeamOrganizationRoles.Parse(row.Str("role")) ?? throw TeamOrganizationValue.Invalid;
        var state = row.Str("state");
        if (state is not ("active" or "archived")) throw TeamOrganizationValue.Invalid;
        return new TeamOrganization(id, name, role, state == "archived", TeamValue.Revision(row["revision"]));
    }
}

public sealed record TeamOrganizationInvitation(string Id, string Team, string Name, TeamOrganizationRole Role, DateTimeOffset Expires, double Revision)
{
    public static TeamOrganizationInvitation Parse(JsonObject row)
    {
        var role = TeamOrganizationRoles.Parse(row.Str("role"));
        if (role is null or TeamOrganizationRole.Owner) throw TeamOrganizationValue.Invalid;
        return new TeamOrganizationInvitation(TeamOrganizationValue.Id(row["id"]), TeamOrganizationValue.Id(row["team_id"]), TeamOrganizationValue.Name(row["team_name"]),
            role.Value, TeamOrganizationValue.Date(row["expires_at"]), TeamValue.Revision(row["team_revision"]));
    }
}

/// <summary>The "Your teams" list: teams, invitations addressed to this account, and whether setup is enabled on the service.</summary>
public sealed class TeamOrganizationOverview
{
    public string Account { get; }
    public string Origin { get; }
    /// <summary>The server-side gate (<c>team_config.enabled</c>). False means team setup is paused; existing teams stay readable.</summary>
    public bool Enabled { get; }
    public IReadOnlyList<TeamOrganization> Teams { get; }
    public IReadOnlyList<TeamOrganizationInvitation> Invitations { get; }

    public bool CanAccept(TeamOrganizationInvitation invitation, DateTimeOffset now)
        => Enabled && Invitations.Contains(invitation) && invitation.Expires > now && !Teams.Any(t => t.Id == invitation.Team);

    public TeamOrganizationOverview(JsonObject list, JsonObject invitations, string account, string origin)
    {
        TeamOrganizationValue.Scope(account, origin);
        if (list["enabled"] is not JsonValue e || !e.TryGetValue<bool>(out var enabled) || invitations["enabled"] is not JsonValue f || !f.TryGetValue<bool>(out var other) || other != enabled)
            throw TeamOrganizationValue.Invalid;
        Teams = TeamOrganizationValue.Rows(list["teams"], 100).Select(TeamOrganization.Parse).ToList();
        Invitations = TeamOrganizationValue.Rows(invitations["invitations"], 100).Select(TeamOrganizationInvitation.Parse).ToList();
        TeamOrganizationValue.Unique(Teams, t => t.Id);
        TeamOrganizationValue.Unique(Invitations, i => i.Id);
        TeamOrganizationValue.Unique(Invitations, i => i.Team);
        Account = account; Origin = origin; Enabled = enabled;
    }
}

/// <summary>One team with its folders and, for owners and admins, members, invitations and a pending ownership transfer.</summary>
public sealed class TeamOrganizationDetail
{
    public sealed record Folder(string Id, string Name, int Position);

    /// <summary>A profile name is self-authored presentation. Only the service supplies a confirmed email; neither takes part in authorization.</summary>
    public sealed record Member(string Id, TeamOrganizationRole Role, string? DisplayName = null, string? VerifiedEmail = null)
    {
        public string Title(string account) => Id == account ? "You" : DisplayName ?? VerifiedEmail ?? "Member " + Id[^8..];
        public string Reference => VerifiedEmail ?? "Account " + Id[^8..];
        public string Subtitle(string account)
        {
            if (VerifiedEmail is not null) return Title(account) == VerifiedEmail ? "Confirmed email" : VerifiedEmail;
            return DisplayName is null ? "Profile not shared" : Reference;
        }

        /// <summary>A display name (or email) as the Mac accepts it, else null: trimmed, bounded, no control or bidirectional override characters.</summary>
        public static string? Identity(JsonNode? value, bool email = false)
        {
            if (value is null) return null;
            if (value is not JsonValue v || !v.TryGetValue<string>(out var text)) return null;
            if (text != text.Trim() || text.Length == 0 || CloudText.Scalars(text) > (email ? 254 : 100) || Encoding.UTF8.GetByteCount(text) > (email ? 1016 : 400)) return null;
            foreach (var rune in text.EnumerateRunes())
            {
                var control = System.Text.Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format;
                if (control && (email || rune.Value is not (0x200C or 0x200D))) return null;
                if (rune.Value is >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x2069) return null;
            }
            if (email && (!TeamOrganizationValue.ValidEmail(text) || text.Any(char.IsWhiteSpace))) return null;
            return text;
        }
    }

    public sealed record Invitation(string Id, string Email, TeamOrganizationRole Role, DateTimeOffset Expires);
    public sealed record Transfer(string Id, string Target, DateTimeOffset Expires);

    public string Account { get; }
    public string Origin { get; }
    public TeamOrganization Team { get; }
    public IReadOnlyList<Folder> Folders { get; }
    public IReadOnlyList<Member> Members { get; }
    public IReadOnlyList<Invitation> Invitations { get; }
    public Transfer? PendingTransfer { get; }

    public TeamOrganizationDetail(JsonObject raw, string team, string account, string origin)
    {
        TeamOrganizationValue.Scope(account, origin);
        Team = TeamOrganization.Parse(raw);
        if (Team.Id != team) throw TeamOrganizationValue.Invalid;
        if (Team.Role == TeamOrganizationRole.Guest)
        {
            if (raw.ContainsKey("folders")) throw TeamOrganizationValue.Invalid;
            Folders = [];
        }
        else
        {
            var folders = TeamOrganizationValue.Rows(raw["folders"], 200).Select(row =>
            {
                if (SharedWire.Integer(row["position"]) is not { } position || position > 1_000_000) throw TeamOrganizationValue.Invalid;
                return new Folder(TeamOrganizationValue.Id(row["id"]), TeamOrganizationValue.Name(row["name"]), (int)position);
            }).ToList();
            TeamOrganizationValue.Unique(folders, f => f.Id);
            var sorted = folders.OrderBy(f => f.Position).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
            if (!folders.SequenceEqual(sorted)) throw TeamOrganizationValue.Invalid;
            Folders = folders;
        }
        if (Team.Role.DirectoryVisible())
        {
            var members = TeamOrganizationValue.Rows(raw["members"], 500).Select(row =>
            {
                var role = TeamOrganizationRoles.Parse(row.Str("role")) ?? throw TeamOrganizationValue.Invalid;
                return new Member(TeamOrganizationValue.Id(row["user_id"]), role, Member.Identity(row["display_name"]), Member.Identity(row["verified_email"], email: true));
            }).ToList();
            TeamOrganizationValue.Unique(members, m => m.Id);
            if (members.Count(m => m.Role == TeamOrganizationRole.Owner) != 1 || members.FirstOrDefault(m => m.Id == account)?.Role != Team.Role) throw TeamOrganizationValue.Invalid;
            Members = members;
            var invitations = TeamOrganizationValue.Rows(raw["invitations"], 100).Select(row =>
            {
                var email = row.Str("email");
                var role = TeamOrganizationRoles.Parse(row.Str("role"));
                if (email is null || CloudText.Scalars(email) is < 3 or > 254 || !email.Contains('@') || CloudText.HasControl(email) || role is null or TeamOrganizationRole.Owner) throw TeamOrganizationValue.Invalid;
                return new Invitation(TeamOrganizationValue.Id(row["id"]), email, role.Value, TeamOrganizationValue.Date(row["expires_at"]));
            }).ToList();
            TeamOrganizationValue.Unique(invitations, i => i.Id);
            TeamOrganizationValue.Unique(invitations, i => i.Email);
            Invitations = invitations;
        }
        else
        {
            if (raw.ContainsKey("members") || raw.ContainsKey("invitations")) throw TeamOrganizationValue.Invalid;
            Members = []; Invitations = [];
        }
        if (raw.TryGetPropertyValue("transfer", out var transfer) && transfer is not null)
        {
            if (transfer is not JsonObject row) throw TeamOrganizationValue.Invalid;
            var target = TeamOrganizationValue.Id(row["target_id"]);
            if (Team.Role != TeamOrganizationRole.Owner && target != account) throw TeamOrganizationValue.Invalid;
            PendingTransfer = new Transfer(TeamOrganizationValue.Id(row["id"]), target, TeamOrganizationValue.Date(row["expires_at"]));
        }
        Account = account; Origin = origin;
    }
}

/// <summary>What a team command did, as the service confirmed it.</summary>
public sealed record TeamOrganizationCommandReceipt(string Team, double Revision, string? Folder = null, string? Invitation = null, string? Transfer = null);

public enum TeamOrganizationAction
{
    Create, Rename, Archive, Unarchive, Delete, Invite, Leave, FolderCreate, FolderRename, FolderRemove, RevokeInvitation, AcceptInvitation, DeclineInvitation,
    ChangeRole, RemoveMember, TransferOffer, TransferAccept, TransferCancel,
}

public static class TeamOrganizationActions
{
    /// <summary>The <c>_action</c> the service receives.</summary>
    public static string Wire(this TeamOrganizationAction a) => a switch
    {
        TeamOrganizationAction.Create => "create", TeamOrganizationAction.Rename => "rename", TeamOrganizationAction.Archive => "archive", TeamOrganizationAction.Unarchive => "unarchive",
        TeamOrganizationAction.Delete => "delete", TeamOrganizationAction.Invite => "invite", TeamOrganizationAction.Leave => "leave",
        TeamOrganizationAction.FolderCreate => "folder_create", TeamOrganizationAction.FolderRename => "folder_rename", TeamOrganizationAction.FolderRemove => "folder_remove",
        TeamOrganizationAction.RevokeInvitation => "revoke_invitation", TeamOrganizationAction.AcceptInvitation => "accept_invitation", TeamOrganizationAction.DeclineInvitation => "decline_invitation",
        TeamOrganizationAction.ChangeRole => "change_role", TeamOrganizationAction.RemoveMember => "remove_member",
        TeamOrganizationAction.TransferOffer => "transfer_offer", TeamOrganizationAction.TransferAccept => "transfer_accept", _ => "transfer_cancel",
    };

    public static TeamOrganizationAction? FromWire(string? wire) => Enum.GetValues<TeamOrganizationAction>().Cast<TeamOrganizationAction?>().FirstOrDefault(a => a!.Value.Wire() == wire);

    public static string Title(this TeamOrganizationAction a) => a switch
    {
        TeamOrganizationAction.Create => "Create team", TeamOrganizationAction.Rename => "Rename team", TeamOrganizationAction.Archive => "Archive team", TeamOrganizationAction.Unarchive => "Reopen team",
        TeamOrganizationAction.Delete => "Delete team", TeamOrganizationAction.Invite => "Invite to team", TeamOrganizationAction.Leave => "Leave team",
        TeamOrganizationAction.FolderCreate => "New folder", TeamOrganizationAction.FolderRename => "Rename folder", TeamOrganizationAction.FolderRemove => "Remove folder",
        TeamOrganizationAction.RevokeInvitation => "Revoke invitation", TeamOrganizationAction.AcceptInvitation => "Join team", TeamOrganizationAction.DeclineInvitation => "Decline invitation",
        TeamOrganizationAction.ChangeRole => "Change role", TeamOrganizationAction.RemoveMember => "Remove member",
        TeamOrganizationAction.TransferOffer => "Offer ownership", TeamOrganizationAction.TransferAccept => "Accept ownership", _ => "Cancel ownership offer",
    };

    public static string Success(this TeamOrganizationAction a) => a switch
    {
        TeamOrganizationAction.Create => "Team created", TeamOrganizationAction.Rename => "Team renamed", TeamOrganizationAction.Archive => "Team archived", TeamOrganizationAction.Unarchive => "Team reopened",
        TeamOrganizationAction.Delete => "Team deleted", TeamOrganizationAction.Invite => "Invitation created", TeamOrganizationAction.Leave => "You left the team",
        TeamOrganizationAction.FolderCreate => "Folder created", TeamOrganizationAction.FolderRename => "Folder renamed", TeamOrganizationAction.FolderRemove => "Folder removed",
        TeamOrganizationAction.RevokeInvitation => "Invitation revoked", TeamOrganizationAction.AcceptInvitation => "You joined the team", TeamOrganizationAction.DeclineInvitation => "Invitation declined",
        TeamOrganizationAction.ChangeRole => "Role updated", TeamOrganizationAction.RemoveMember => "Member removed",
        TeamOrganizationAction.TransferOffer => "Ownership offered", TeamOrganizationAction.TransferAccept => "Ownership accepted", _ => "Ownership offer cancelled",
    };

    public static bool NeedsName(this TeamOrganizationAction a) => a is TeamOrganizationAction.Create or TeamOrganizationAction.Rename or TeamOrganizationAction.FolderCreate or TeamOrganizationAction.FolderRename;
    public static bool NeedsFolder(this TeamOrganizationAction a) => a is TeamOrganizationAction.FolderRename or TeamOrganizationAction.FolderRemove;
    public static bool NeedsUser(this TeamOrganizationAction a) => a is TeamOrganizationAction.ChangeRole or TeamOrganizationAction.RemoveMember or TeamOrganizationAction.TransferOffer;
    public static bool NeedsInvitation(this TeamOrganizationAction a) => a is TeamOrganizationAction.RevokeInvitation or TeamOrganizationAction.AcceptInvitation or TeamOrganizationAction.DeclineInvitation;
    public static bool NeedsRole(this TeamOrganizationAction a) => a is TeamOrganizationAction.Invite or TeamOrganizationAction.ChangeRole;
    /// <summary>Allowed while team setup is paused (the server gate is off).</summary>
    public static bool AllowedWhilePaused(this TeamOrganizationAction a) => a is TeamOrganizationAction.Delete or TeamOrganizationAction.Leave or TeamOrganizationAction.RemoveMember or TeamOrganizationAction.RevokeInvitation
        or TeamOrganizationAction.DeclineInvitation or TeamOrganizationAction.TransferOffer or TeamOrganizationAction.TransferAccept or TeamOrganizationAction.TransferCancel;
    public static bool AllowedWhileArchived(this TeamOrganizationAction a) => a == TeamOrganizationAction.Unarchive || a.AllowedWhilePaused();
}

/// <summary>
/// An administration request (the Mac's <c>TeamOrganizationCommand</c>). It never enters the task queue and a retry sends the same
/// reviewed body, never a rebased edit. The body is validated on creation and on every read from storage; it expires after 15 minutes.
/// </summary>
public sealed class TeamOrganizationCommand : IEquatable<TeamOrganizationCommand>
{
    static readonly Regex Stamp = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,6})?Z$", RegexOptions.CultureInvariant);
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, "Review this team change again before sending it.");

    public string Account { get; }
    public string Origin { get; }
    public TeamOrganizationAction Action { get; }
    public JsonObject Body { get; }
    /// <summary>The team state this change was reviewed against ("active" or "archived").</summary>
    public string ReviewedState { get; }

    public string ResultState => Action == TeamOrganizationAction.Delete ? "deleted" : Action == TeamOrganizationAction.Archive ? "archived"
        : Action is TeamOrganizationAction.Create or TeamOrganizationAction.Unarchive ? "active" : ReviewedState;
    public string Team => Body.StrOr("team_id");
    public string Id => Body.StrOr("request_id");
    public string? Name => Body.Str("name");
    public string? Email => Body.Str("email");
    public DateTimeOffset Issued => CloudText.Date(Body["issued_at"]) ?? throw Invalid;
    public DateTimeOffset Expires => Issued.AddSeconds(900);
    public bool Retryable(DateTimeOffset now) => Issued <= now.AddSeconds(60) && Expires >= now;

    /// <summary>The wire time the Mac writes: UTC with milliseconds.</summary>
    public static string Instant(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static TeamOrganizationCommand Create(string account, string origin, TeamOrganizationAction action, string? team = null, double? revision = null, string? name = null,
        string? folder = null, string? email = null, TeamOrganizationRole? role = null, string? user = null, string? invitation = null, string? transfer = null,
        string? state = null, string? id = null, DateTimeOffset? now = null)
    {
        var body = new JsonObject
        {
            ["team_id"] = team ?? Rec.NewId(),
            ["request_id"] = (id ?? Rec.NewId()).ToLowerInvariant(),
            ["issued_at"] = Instant(now ?? DateTimeOffset.UtcNow),
        };
        if (revision is { } r) body["revision"] = r;
        if (name is not null) body["name"] = name.Trim();
        if (folder is not null) body["folder_id"] = folder;
        if (email is not null) body["email"] = email.Trim().ToLowerInvariant();
        if (role is { } ro) body["role"] = ro.Wire();
        if (user is not null) body["user_id"] = user;
        if (invitation is not null) body["invitation_id"] = invitation;
        if (transfer is not null) body["transfer_id"] = transfer;
        return new TeamOrganizationCommand(account, origin, action, body, state);
    }

    public TeamOrganizationCommand(string account, string origin, TeamOrganizationAction action, JsonObject body, string? state = null)
    {
        TeamOrganizationValue.Scope(account, origin);
        state ??= action == TeamOrganizationAction.Unarchive ? "archived" : "active";
        if (state is not ("active" or "archived") || (state == "archived" && !action.AllowedWhileArchived()) || (action == TeamOrganizationAction.Unarchive && state != "archived")) throw Invalid;
        var fields = new HashSet<string> { "team_id", "request_id", "issued_at" };
        if (action != TeamOrganizationAction.Create) fields.Add("revision");
        if (action.NeedsName()) fields.Add("name");
        if (action.NeedsFolder()) fields.Add("folder_id");
        if (action.NeedsUser()) fields.Add("user_id");
        if (action.NeedsInvitation()) fields.Add("invitation_id");
        if (action.NeedsRole()) fields.Add("role");
        if (action == TeamOrganizationAction.Invite) fields.Add("email");
        if (action == TeamOrganizationAction.TransferAccept) fields.Add("transfer_id");
        if (!fields.SetEquals(body.Select(p => p.Key)) || Encoding.UTF8.GetByteCount(body.ToJsonString(Rec.Compact)) > 16_384) throw Invalid;
        var ids = new List<string> { "team_id", "request_id" };
        if (action.NeedsFolder()) ids.Add("folder_id");
        if (action.NeedsUser()) ids.Add("user_id");
        if (action.NeedsInvitation()) ids.Add("invitation_id");
        if (action == TeamOrganizationAction.TransferAccept) ids.Add("transfer_id");
        foreach (var key in ids) TeamOrganizationValue.Id(body[key]);
        if (body.Str("issued_at") is not { } stamp || !Stamp.IsMatch(stamp) || CloudText.Date(body["issued_at"]) is null) throw Invalid;
        if (action != TeamOrganizationAction.Create)
        {
            var revision = TeamValue.Revision(body["revision"]);
            if (revision > 9_007_199_254_740_990) throw Invalid;
        }
        if (action.NeedsName())
        {
            var name = TeamOrganizationValue.Name(body["name"]);
            if (name != name.Trim()) throw Invalid;
        }
        if (action.NeedsRole() && body.Str("role") is not ("admin" or "member" or "guest")) throw Invalid;
        if (action == TeamOrganizationAction.Invite && (body.Str("email") is not { } email || !TeamOrganizationValue.ValidEmail(email))) throw Invalid;
        Account = account; Origin = origin; Action = action; Body = body.Clone(); ReviewedState = state;
    }

    /// <summary>The stored form: <c>{account, origin, action, body, reviewedState}</c>.</summary>
    public string ToJson() => new JsonObject { ["account"] = Account, ["origin"] = Origin, ["action"] = Action.Wire(), ["body"] = Body.Clone(), ["reviewedState"] = ReviewedState }.ToJsonString(Rec.Compact);

    public static TeamOrganizationCommand FromJson(string json)
    {
        try
        {
            var o = Rec.ParseObject(json);
            return new TeamOrganizationCommand(o.StrOr("account"), o.StrOr("origin"), TeamOrganizationActions.FromWire(o.Str("action")) ?? throw Invalid, o.Obj("body") ?? throw Invalid, o.Str("reviewedState"));
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw Invalid; }
    }

    /// <summary>
    /// Checks the service's answer against what was asked (same team, the state this action leads to, revision exactly one higher, and the
    /// ids a create, invite or ownership offer must return) and returns the receipt.
    /// </summary>
    public TeamOrganizationCommandReceipt Confirmed(JsonObject raw)
    {
        if (!Rec.Same(raw["id"], Body["team_id"]) || raw.Str("state") != ResultState) throw Invalid;
        var revision = TeamValue.Revision(raw["revision"]);
        var expected = Action == TeamOrganizationAction.Create ? 1 : TeamValue.Revision(Body["revision"]) + 1;
        if (revision != expected) throw Invalid;
        return new TeamOrganizationCommandReceipt(Team, revision,
            Action == TeamOrganizationAction.FolderCreate ? TeamOrganizationValue.Id(raw["folder_id"]) : null,
            Action == TeamOrganizationAction.Invite ? TeamOrganizationValue.Id(raw["invitation_id"]) : null,
            Action == TeamOrganizationAction.TransferOffer ? TeamOrganizationValue.Id(raw["transfer_id"]) : null);
    }

    public bool Equals(TeamOrganizationCommand? other)
        => other is not null && Account == other.Account && Origin == other.Origin && Action == other.Action && ReviewedState == other.ReviewedState && Rec.Same(Body, other.Body);
    public override bool Equals(object? obj) => Equals(obj as TeamOrganizationCommand);
    public override int GetHashCode() => HashCode.Combine(Account, Origin, Action, Id);
    public override string ToString() => "Private team administration request";
}

/// <summary>
/// What the person's own role allows, for the screens only (the Mac's <c>TeamOrganizationAdministration</c>). The service rechecks every
/// request against its live role, revision, invitation and ownership records.
/// </summary>
public sealed record TeamOrganizationAdministration(TeamOrganizationDetail Detail, bool Enabled)
{
    public bool Allows(TeamOrganizationAction action, TeamOrganizationDetail.Member? member = null, TeamOrganizationDetail.Invitation? invitation = null, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        var team = Detail.Team; var role = team.Role;
        if (!(Enabled || action.AllowedWhilePaused()) || (team.Archived && !action.AllowedWhileArchived())) return false;
        switch (action)
        {
            case TeamOrganizationAction.Create or TeamOrganizationAction.AcceptInvitation or TeamOrganizationAction.DeclineInvitation: return false;
            case TeamOrganizationAction.Rename or TeamOrganizationAction.FolderCreate or TeamOrganizationAction.FolderRename or TeamOrganizationAction.FolderRemove or TeamOrganizationAction.Invite:
                return role.DirectoryVisible();
            case TeamOrganizationAction.Archive: return role == TeamOrganizationRole.Owner && !team.Archived;
            case TeamOrganizationAction.Unarchive: return role == TeamOrganizationRole.Owner && team.Archived;
            case TeamOrganizationAction.Delete: return role == TeamOrganizationRole.Owner;
            case TeamOrganizationAction.TransferCancel: return role == TeamOrganizationRole.Owner && Detail.PendingTransfer is not null;
            case TeamOrganizationAction.Leave: return role != TeamOrganizationRole.Owner;
            case TeamOrganizationAction.RevokeInvitation:
                if (invitation is null || !Detail.Invitations.Contains(invitation) || invitation.Expires <= now) return false;
                return role == TeamOrganizationRole.Owner || (role == TeamOrganizationRole.Admin && invitation.Role != TeamOrganizationRole.Admin);
            case TeamOrganizationAction.ChangeRole or TeamOrganizationAction.RemoveMember:
                if (member is null || !Detail.Members.Contains(member) || member.Id == Detail.Account || member.Role == TeamOrganizationRole.Owner) return false;
                return role == TeamOrganizationRole.Owner || (role == TeamOrganizationRole.Admin && member.Role != TeamOrganizationRole.Admin);
            case TeamOrganizationAction.TransferOffer:
                if (member is null || !Detail.Members.Contains(member) || member.Id == Detail.Account || member.Role is not (TeamOrganizationRole.Admin or TeamOrganizationRole.Member)) return false;
                return role == TeamOrganizationRole.Owner;
            case TeamOrganizationAction.TransferAccept:
                return role is TeamOrganizationRole.Admin or TeamOrganizationRole.Member && Detail.PendingTransfer?.Target == Detail.Account && Detail.PendingTransfer.Expires > now;
        }
        return false;
    }

    public IReadOnlyList<TeamOrganizationRole> AssignableRoles
        => Detail.Team.Role == TeamOrganizationRole.Owner ? [TeamOrganizationRole.Admin, TeamOrganizationRole.Member, TeamOrganizationRole.Guest] : [TeamOrganizationRole.Member, TeamOrganizationRole.Guest];
}

/// <summary>The reason a failed administration command shows (the Mac's <c>TeamOrganizationCommandFailure</c>).</summary>
public sealed class TeamOrganizationCommandFailure(string code) : Exception(Describe(code))
{
    public string Code { get; } = code;

    public static string Describe(string code) => code switch
    {
        "review_changed" => "Your saved request changed in another window. Review it before retrying.",
        "expired" => "This saved request has expired. Refresh and review the team before clearing it. Clearing does not undo a change that may already have been made.",
        "PT409" => "The team or this review changed. Refresh the team before reviewing another change. Your saved request is kept.",
        "PT404" or "42501" => "This team or action is no longer available to your account. Your saved request is kept.",
        "PT503" or "PGRST202" => "Team setup is paused or unavailable. Your saved request is kept.",
        "PT429" or "54000" => "The team has reached an administration limit. Your saved request is kept.",
        "22023" => "This team request needs a new review. Your saved request is kept.",
        _ => "The result couldn’t be confirmed. Retry the saved request or review the latest team details.",
    };
}

/// <summary>The network side of the organization, behind an interface so screens, previews and tests never reach the hosted service.</summary>
public interface ITeamOrganizationService
{
    string Account { get; }
    string Origin { get; }
    Task<TeamOrganizationOverview> OverviewAsync(CancellationToken ct = default);
    Task<TeamOrganizationDetail> DetailAsync(string team, CancellationToken ct = default);
    Task<TeamOrganizationCommandReceipt> CommandAsync(TeamOrganizationCommand command, CancellationToken ct = default);
}

/// <summary>
/// The hosted implementation, byte for byte the Mac's <c>Backend.teamOrganization*</c>: <c>POST /rest/v1/rpc/taskfold_teams</c> with
/// <c>{"_action": list|invitations|get|&lt;command&gt;, "_body": {...}}</c>. Reads send <c>{}</c> (list, invitations) or <c>{"team_id"}</c> (get).
/// </summary>
public sealed class TeamOrganizationClient : ITeamOrganizationService
{
    public const string Function = "taskfold_teams";
    public const int MaximumBytes = 4_000_000;
    readonly Backend _backend;

    public string Account { get; }
    public string Origin { get; }

    public TeamOrganizationClient(Backend backend)
    {
        _backend = backend;
        Account = (backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;
        Origin = TeamRpc.Origin(backend);
    }

    async Task<JsonObject> ReadAsync(string action, JsonObject body, CancellationToken ct)
    {
        try { return await TeamRpc.CallAsync(_backend, Function, TeamRpc.Action(action, body), Account, MaximumBytes, ct).ConfigureAwait(false); }
        catch (BackendException e) when (e.Kind == BackendErrorKind.AuthRequired || e.Code == "28000") { throw; }
        catch (BackendException e) when (e.Kind is not (BackendErrorKind.Offline or BackendErrorKind.Transient)) { throw TeamValue.Invalid; }
    }

    public async Task<TeamOrganizationOverview> OverviewAsync(CancellationToken ct = default)
    {
        var generation = _backend.SessionGeneration;
        var list = await ReadAsync("list", new JsonObject(), ct).ConfigureAwait(false);
        var invitations = await ReadAsync("invitations", new JsonObject(), ct).ConfigureAwait(false);
        if (generation != _backend.SessionGeneration) throw new OperationCanceledException();
        return new TeamOrganizationOverview(list, invitations, Account, Origin);
    }

    public async Task<TeamOrganizationDetail> DetailAsync(string team, CancellationToken ct = default)
    {
        if (!TeamValue.IsId(team)) throw TeamOrganizationValue.Invalid;
        return new TeamOrganizationDetail(await ReadAsync("get", new JsonObject { ["team_id"] = team }, ct).ConfigureAwait(false), team, Account, Origin);
    }

    public async Task<TeamOrganizationCommandReceipt> CommandAsync(TeamOrganizationCommand command, CancellationToken ct = default)
    {
        if (!command.Retryable(DateTimeOffset.UtcNow)) throw TeamOrganizationCommand.Invalid;
        if (command.Account != Account || command.Origin != Origin) throw new OperationCanceledException();
        JsonObject raw;
        try { raw = await TeamRpc.CallAsync(_backend, Function, TeamRpc.Action(command.Action.Wire(), command.Body), command.Account, MaximumBytes, ct).ConfigureAwait(false); }
        catch (BackendException e) when (e.Code == "28000" || e.Kind == BackendErrorKind.AuthRequired) { throw; }
        catch (BackendException e) when (e.Kind is BackendErrorKind.Offline or BackendErrorKind.Transient) { throw new TeamOrganizationCommandFailure(""); }
        catch (BackendException e) { throw new TeamOrganizationCommandFailure(e.Code ?? ""); }
        catch (TeamWorkspaceUnavailable) { throw new TeamOrganizationCommandFailure("PGRST202"); }
        return command.Confirmed(raw);
    }
}

/// <summary>
/// The presentation state of the organization screens (the Mac's <c>TeamOrganizationBrowser</c>). Ephemeral: nothing it holds is written
/// to disk, and an account change or a newer refresh discards an answer that arrives late.
/// </summary>
public sealed class TeamOrganizationBrowser(ITeamOrganizationService service, Func<bool>? current = null)
{
    readonly Func<bool> _current = current ?? (() => true);
    long _request;

    public TeamOrganizationOverview? Overview { get; private set; }
    public TeamOrganizationDetail? Detail { get; private set; }
    public bool SetupEnabled { get; private set; }
    public bool Loading { get; private set; }
    public string? Message { get; private set; }
    /// <summary>True when the service says teams do not exist for this account (the gate is off); the screen shows <see cref="TeamMessages.Unavailable"/> with no retry error.</summary>
    public bool Unavailable { get; private set; }

    public void Invalidate() { Interlocked.Increment(ref _request); Overview = null; Detail = null; SetupEnabled = false; Message = null; Loading = false; Unavailable = false; }

    public async Task RefreshAsync(string? team = null, CancellationToken ct = default)
    {
        Invalidate();
        if (!_current()) return;
        var attempt = Interlocked.Read(ref _request);
        Loading = true;
        try
        {
            if (team is not null)
            {
                var enrollment = await service.OverviewAsync(ct).ConfigureAwait(false);
                if (!Fresh(attempt) || enrollment.Account != service.Account || enrollment.Origin != service.Origin) { Stale(attempt); return; }
                var value = await service.DetailAsync(team, ct).ConfigureAwait(false);
                if (!Fresh(attempt) || value.Account != service.Account || value.Origin != service.Origin || value.Team.Id != team) { Stale(attempt); return; }
                Detail = value; SetupEnabled = enrollment.Enabled;
            }
            else
            {
                var value = await service.OverviewAsync(ct).ConfigureAwait(false);
                if (!Fresh(attempt) || value.Account != service.Account || value.Origin != service.Origin) { Stale(attempt); return; }
                Overview = value; SetupEnabled = value.Enabled;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (!Fresh(attempt)) { Stale(attempt); return; }
            Unavailable = e is TeamWorkspaceUnavailable;
            Message = TeamMessages.ForReadFailure(e);
        }
        if (attempt == Interlocked.Read(ref _request)) Loading = false;
    }

    bool Fresh(long attempt) => attempt == Interlocked.Read(ref _request) && _current();
    void Stale(long attempt) { if (attempt == Interlocked.Read(ref _request)) Invalidate(); }
}

/// <summary>
/// Sends administration commands with the Mac's recovery rules (<c>TeamOrganizationCommandModel</c>): the reviewed command is saved before it
/// is sent, retried unchanged, and cleared only once the service confirmed it. Only one command can be saved at a time.
/// </summary>
public sealed class TeamOrganizationCommandModel(ITeamOrganizationService service, TeamCommandVault vault, Func<bool>? isCurrent = null)
{
    readonly Func<bool> _isCurrent = isCurrent ?? (() => true);
    bool _closed;

    public string Account => service.Account;
    public string Origin => service.Origin;
    public TeamOrganizationCommand? Pending { get; private set; }
    public bool Busy { get; private set; }
    public string? Message { get; private set; }
    public string? Success { get; private set; }
    public TeamOrganizationCommandReceipt? Receipt { get; private set; }
    public TeamOrganizationAction? AppliedAction { get; private set; }
    public bool Current => !_closed && _isCurrent();

    public void Close() { _closed = true; Pending = null; Message = null; Success = null; Receipt = null; AppliedAction = null; }

    void Recover()
    {
        var saved = vault.Pending(Account, Origin);
        Pending = saved is null ? null : TeamOrganizationCommand.FromJson(saved);
    }

    public Task LoadAsync() => PerformAsync(() => { Recover(); return Task.CompletedTask; });

    public Task SendAsync(TeamOrganizationCommand command, DateTimeOffset? now = null) => PerformAsync(async () =>
    {
        var at = now ?? DateTimeOffset.UtcNow;
        Recover();
        if (command.Account != Account || command.Origin != Origin || !command.Retryable(at) || Pending is not null) throw TeamOrganizationCommand.Invalid;
        vault.Begin(Account, Origin, command.ToJson());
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

    public Task ClearReviewedRequestAsync(TeamOrganizationCommand reviewed) => PerformAsync(() =>
    {
        Recover();
        if (!reviewed.Equals(Pending)) throw TeamOrganizationCommand.Invalid;
        vault.Clear(Account, Origin, reviewed.ToJson());
        Recover();
        return Task.CompletedTask;
    });

    async Task FinishAsync(DateTimeOffset now)
    {
        var command = Pending ?? throw TeamOrganizationCommand.Invalid;
        if (!command.Retryable(now)) throw new TeamOrganizationCommandFailure("expired");
        var result = await service.CommandAsync(command).ConfigureAwait(false);
        var verified = new JsonObject { ["id"] = result.Team, ["revision"] = result.Revision, ["state"] = command.ResultState };
        if (result.Folder is { } f) verified["folder_id"] = f;
        if (result.Invitation is { } i) verified["invitation_id"] = i;
        if (result.Transfer is { } t) verified["transfer_id"] = t;
        if (command.Confirmed(verified) != result) throw TeamOrganizationCommand.Invalid;
        vault.Clear(Account, Origin, command.ToJson());
        Pending = null; AppliedAction = command.Action; Receipt = result; Success = command.Action.Success();
        Recover();
    }

    async Task PerformAsync(Func<Task> action)
    {
        if (!Current || Busy) return;
        Busy = true; Message = null; Success = null; Receipt = null; AppliedAction = null;
        try { await action().ConfigureAwait(false); }
        catch (Exception error)
        {
            if (!Current) { Busy = false; return; }
            Message = Receipt is not null ? "The change was confirmed. Refresh team details before making another change."
                : error is TeamOrganizationCommandFailure failure ? failure.Message
                : error is BackendException { Kind: BackendErrorKind.AuthRequired } ? "Sign in again before retrying your saved team request."
                : Pending is not null ? "This request couldn’t be confirmed. Check the latest team details before trying again; the request won’t be replaced automatically."
                : "The team request couldn’t be opened or prepared. Try again.";
        }
        Busy = false;
    }
}
