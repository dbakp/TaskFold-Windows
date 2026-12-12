using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The context a recipient list is read for: the account, server, team and project, and the boundary token the access was verified under.</summary>
public sealed record TeamTaskRecipientContext(string Account, string Origin, string Team, string Project, string AccessToken, TeamProjectRole Role);

/// <summary>
/// The people who can be assigned a task in one team project (the Mac's <c>TeamTaskRecipientCatalog</c>). Transient and project-bound: it is never
/// saved and never an authority. The service rechecks the recipient when the assignment is sent.
/// </summary>
public sealed class TeamTaskRecipientCatalog
{
    public sealed record Person(string Id, TeamProjectRole Role, string? DisplayName)
    {
        public string Title => DisplayName ?? "Team member";
        public string Detail => Role == TeamProjectRole.Manager ? "Project manager" : "Project editor";
    }

    public const string InvalidMessage = "This project’s assignment choices need a fresh review.";
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);

    public string Account { get; }
    public string Origin { get; }
    public string Team { get; }
    public string Project { get; }
    public string AccessToken { get; }
    public IReadOnlyList<Person> People { get; }

    static readonly HashSet<string> Keys = ["recipient_protocol", "account", "team_id", "project_id", "access_token", "recipients"];
    static readonly HashSet<string> RowKeys = ["user_id", "role", "display_name"];

    public TeamTaskRecipientCatalog(JsonObject raw, TeamTaskRecipientContext context)
    {
        if (!Keys.SetEquals(raw.Select(p => p.Key)) || raw.Long("recipient_protocol") != 1 || raw.Str("account") != context.Account
            || raw.Str("team_id") != context.Team || raw.Str("project_id") != context.Project || raw.Str("access_token") != context.AccessToken
            || raw["recipients"] is not JsonArray rows || rows.Count > 500) throw Invalid;
        var people = new List<Person>();
        foreach (var value in rows)
        {
            if (value is not JsonObject row || !RowKeys.SetEquals(row.Select(p => p.Key)) || row.Str("user_id") is not { } id || !TeamValue.IsId(id)) throw Invalid;
            var role = row.Str("role") switch { "manager" => TeamProjectRole.Manager, "editor" => TeamProjectRole.Editor, _ => (TeamProjectRole?)null };
            if (role is null) throw Invalid;
            var nameNode = row["display_name"];
            var name = TeamOrganizationDetail.Member.Identity(nameNode);
            if (nameNode is not null && name is null) throw Invalid;
            people.Add(new Person(id, role.Value, name));
        }
        var ids = people.Select(p => p.Id).ToList();
        if (ids.Distinct().Count() != ids.Count || !ids.SequenceEqual(ids.OrderBy(i => i, StringComparer.Ordinal)) || !ids.Contains(context.Account)) throw Invalid;
        People = people; Account = context.Account; Origin = context.Origin; Team = context.Team; Project = context.Project; AccessToken = context.AccessToken;
    }

    public bool Belongs(TeamTaskRecipientContext c)
        => Account == c.Account && Origin == c.Origin && Team == c.Team && Project == c.Project && AccessToken == c.AccessToken;
}

/// <summary>The network side of the assignee list, behind an interface so screens, previews and tests never reach the hosted service.</summary>
public interface ITeamTaskRecipientsService
{
    Task<TeamTaskRecipientCatalog> ReadAsync(TeamTaskRecipientContext context, CancellationToken ct = default);
}

/// <summary>The hosted implementation: <c>POST /rest/v1/rpc/taskfold_team_task_recipients {"_team_id", "_project_id"}</c>, answers up to 350,000 bytes.</summary>
public sealed class TeamTaskRecipientsClient : ITeamTaskRecipientsService
{
    public const string Function = "taskfold_team_task_recipients";
    public const int MaximumBytes = 350_000;
    readonly Backend _backend;

    public TeamTaskRecipientsClient(Backend backend) => _backend = backend;

    public async Task<TeamTaskRecipientCatalog> ReadAsync(TeamTaskRecipientContext context, CancellationToken ct = default)
    {
        if (TeamRpc.Origin(_backend) != context.Origin) throw new OperationCanceledException("The server changed.");
        JsonObject raw;
        try
        {
            raw = await TeamRpc.CallAsync(_backend, Function, new JsonObject { ["_team_id"] = context.Team, ["_project_id"] = context.Project }, context.Account, MaximumBytes, ct).ConfigureAwait(false);
        }
        // Sign in again (28000) and a dropped connection keep their meaning; every other failure is "needs a fresh review".
        catch (BackendException e) when (e.Kind is BackendErrorKind.AuthRequired or BackendErrorKind.Offline or BackendErrorKind.Transient || e.Code == "28000") { throw; }
        catch (BackendException e) when (e.Message.Contains("too large", StringComparison.OrdinalIgnoreCase)) { throw; }
        catch (Exception e) when (e is BackendException or TeamWorkspaceUnavailable) { throw TeamTaskRecipientCatalog.Invalid; }
        return new TeamTaskRecipientCatalog(raw, context);
    }
}

/// <summary>
/// The assignee picker's logic (the Mac's <c>TeamTaskRecipientPicker</c>). Every choice of another person re-reads the current recipients; a stale or
/// late reply cannot call the editor, and a failure removes names instead of keeping an old directory. Choosing nobody or yourself needs no directory.
/// </summary>
public sealed class TeamTaskRecipientPicker(TeamTaskRecipientContext draft, ITeamTaskRecipientsService service, Func<bool> current, Func<TeamTaskRecipientCatalog.Person?, string?> apply)
{
    public const string RefreshFailed = "Couldn’t refresh assignment choices. Try again.";
    public const string CheckFailed = "Couldn’t check this assignment. No assignment was applied; refresh the list to try again.";
    public const string NoLongerEditing = "That person no longer has editing access to this project. Choose someone from the updated list.";

    long _attempt;

    public TeamTaskRecipientCatalog? Catalog { get; private set; }
    public bool Loading { get; private set; }
    public bool Applying { get; private set; }
    public string? Message { get; private set; }

    public void Invalidate() { Interlocked.Increment(ref _attempt); Catalog = null; Loading = false; Applying = false; Message = null; }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        Invalidate();
        if (!current()) return;
        var id = Interlocked.Read(ref _attempt);
        Loading = true;
        try
        {
            var value = await service.ReadAsync(draft, ct).ConfigureAwait(false);
            if (id != Interlocked.Read(ref _attempt)) return;
            if (!current() || ct.IsCancellationRequested) { Invalidate(); return; }
            if (!value.Belongs(draft)) throw TeamTaskRecipientCatalog.Invalid;
            Catalog = value;
        }
        catch (Exception)
        {
            if (id != Interlocked.Read(ref _attempt)) return;
            Catalog = null;
            Message = current() ? RefreshFailed : null;
        }
        finally { if (id == Interlocked.Read(ref _attempt)) Loading = false; }
    }

    bool Accept(TeamTaskRecipientCatalog.Person? person)
    {
        if (apply(person) is { } failure) { Message = failure; return false; }
        return true;
    }

    static bool Connectivity(Exception e) => e is BackendException { Kind: BackendErrorKind.Offline or BackendErrorKind.Transient };

    /// <summary>Chooses a person (null clears the assignment). Returns true when the choice was handed to the editor.</summary>
    public async Task<bool> ChooseAsync(string? user, CancellationToken ct = default)
    {
        if (!current() || ct.IsCancellationRequested) { Invalidate(); return false; }
        if (Applying) return false;
        // These choices need no directory. Their captured actor and role become an ordinary scoped offline edit, never server authority.
        if (user is null || user == draft.Account)
        {
            Invalidate();
            return Accept(user is null ? null : new TeamTaskRecipientCatalog.Person(user, draft.Role, null));
        }
        var catalog = Catalog;
        if (Loading || catalog is null || catalog.People.FirstOrDefault(p => p.Id == user) is not { } known) return false;
        var id = Interlocked.Read(ref _attempt);
        Applying = true; Message = null;
        try
        {
            var fresh = await service.ReadAsync(draft, ct).ConfigureAwait(false);
            if (id != Interlocked.Read(ref _attempt)) return false;
            if (!current() || ct.IsCancellationRequested) { Invalidate(); return false; }
            if (!fresh.Belongs(draft)) throw TeamTaskRecipientCatalog.Invalid;
            Catalog = fresh;
            if (fresh.People.FirstOrDefault(p => p.Id == user) is not { } person) { Message = NoLongerEditing; return false; }
            return Accept(person);
        }
        catch (Exception e)
        {
            if (id != Interlocked.Read(ref _attempt)) return false;
            if (!current() || ct.IsCancellationRequested) { Invalidate(); return false; }
            // Losing the connection keeps an already reviewed choice as a frozen intent; the service rechecks live recipients on sync.
            if (Connectivity(e) && catalog.Belongs(draft)) return Accept(known);
            Catalog = null;
            Message = CheckFailed;
            return false;
        }
        finally { if (id == Interlocked.Read(ref _attempt)) Applying = false; }
    }
}
