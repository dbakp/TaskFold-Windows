using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Validators for the team template library (the Mac's <c>TeamTemplateLibraryValue</c>). A failure is a <see cref="BackendException"/> of kind
/// <see cref="BackendErrorKind.InvalidRequest"/> carrying the Mac's wording, so a malformed answer reads like any other refusal.
/// </summary>
public static class TeamTemplateValue
{
    public const string InvalidMessage = "Team templates couldn’t be verified. Refresh to try again.";
    public const string TooLargeMessage = "The team template response is too large. Refresh to try again.";
    public const string SignInMessage = "Sign in again to view team templates.";
    public const string RefreshFailedMessage = "Team templates couldn’t be refreshed. Try again when you’re connected.";
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);

    /// <summary>A JSON number as a double, or null when the node is not a number.</summary>
    public static double? Number(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        return null;
    }

    public static string Id(JsonNode? raw) => raw is JsonValue v && v.TryGetValue<string>(out var s) && TeamValue.IsId(s) ? s : throw Invalid;
    public static DateTimeOffset Date(JsonNode? raw) => CloudText.Date(raw) ?? throw Invalid;
    public static List<JsonObject> Rows(JsonNode? raw, int limit) => raw is JsonArray a && a.Count <= limit ? a.Select(n => n as JsonObject ?? throw Invalid).ToList() : throw Invalid;
    public static void Unique<T>(IEnumerable<T> values, Func<T, string> key)
    {
        var list = values.Select(key).ToList();
        if (list.Distinct(StringComparer.Ordinal).Count() != list.Count) throw Invalid;
    }

    public static bool Is(JsonNode? node, double value) => Number(node) == value;

    /// <summary>A finite whole revision from 1 (or 0 when <paramref name="zero"/>) to 2^53-1.</summary>
    public static double Revision(JsonNode? raw, bool zero = false)
        => Number(raw) is { } n && double.IsFinite(n) && Math.Floor(n) == n && n >= (zero ? 0 : 1) && n <= 9_007_199_254_740_991 ? n : throw Invalid;

    /// <summary>The size of a document as sent (compact JSON, no escaped slashes), in bytes.</summary>
    public static int DocumentBytes(JsonNode document) => Encoding.UTF8.GetByteCount(document.ToJsonString(Rec.Compact));

    /// <summary>A template name: not blank, at most 160 scalars and 640 UTF-8 bytes, no control, format or bidirectional characters.</summary>
    public static bool ValidName(string? name)
        => name is not null && name.Trim().Length > 0 && CloudText.Scalars(name) <= 160 && Encoding.UTF8.GetByteCount(name) <= 640 && !CloudText.HasControl(name);

    public static string Name(JsonNode? raw) => raw is JsonValue v && v.TryGetValue<string>(out var s) && ValidName(s) ? s : throw Invalid;

    public static bool Bool(JsonNode? node, out bool value)
    {
        value = false;
        if (node is not JsonValue v) return false;
        switch (v.GetValueKind())
        {
            case System.Text.Json.JsonValueKind.True: value = true; return true;
            case System.Text.Json.JsonValueKind.False: return true;
            default: return false;
        }
    }

    public static bool Keys(JsonObject raw, params string[] expected) => raw.Select(p => p.Key).ToHashSet().SetEquals(expected);

    /// <summary>The readable definition (the Mac's <c>WorkflowTemplate</c> validator) when this app can create work from it, else null.</summary>
    public static ProjectTemplate? Supported(JsonNode? document, ProjectTemplateHooks? hooks = null)
    {
        try { return new ProjectTemplate(document, hooks); } catch (FeatureFailure) { return null; }
    }
}

/// <summary>
/// Scope and capability are re-read from the service; a directory role alone is never authority to display a template or offer a library
/// change (the Mac's <c>TeamTemplateLibraryScope</c>).
/// </summary>
public sealed record TeamTemplateLibraryScope(string Account, string Origin, string Team, TeamOrganizationRole Role, bool Archived, bool CanManage)
{
    public static TeamTemplateLibraryScope Parse(JsonObject raw, string account, string origin, string team)
    {
        try { TeamOrganizationValue.Scope(account, origin); } catch (BackendException) { throw TeamTemplateValue.Invalid; }
        if (!TeamValue.IsId(team) || !TeamTemplateValue.Is(raw["library_protocol"], 1) || raw.Str("account") != account || raw.Str("team_id") != team
            || TeamOrganizationRoles.Parse(raw.Str("role")) is not { } role || role == TeamOrganizationRole.Guest
            || raw.Str("team_state") is not ("active" or "archived") || !TeamTemplateValue.Bool(raw["can_manage"], out var manage)) throw TeamTemplateValue.Invalid;
        var archived = raw.Str("team_state") == "archived";
        if (manage != (!archived && role.DirectoryVisible())) throw TeamTemplateValue.Invalid;
        return new TeamTemplateLibraryScope(account, origin, team, role, archived, manage);
    }
}

/// <summary>One library entry without its definition.</summary>
public sealed record TeamTemplateMetadata(string Id, string Name, double Revision, DateTimeOffset Created, DateTimeOffset Updated)
{
    public static TeamTemplateMetadata Parse(JsonObject raw)
    {
        if (!TeamTemplateValue.Keys(raw, "id", "name", "revision", "created_at", "updated_at")) throw TeamTemplateValue.Invalid;
        return new TeamTemplateMetadata(TeamTemplateValue.Id(raw["id"]), TeamTemplateValue.Name(raw["name"]), TeamTemplateValue.Revision(raw["revision"]),
            TeamTemplateValue.Date(raw["created_at"]), TeamTemplateValue.Date(raw["updated_at"]));
    }
}

/// <summary>One page of the library: up to 50 entries in id order with a continuation that carries the reviewed library revision.</summary>
public sealed class TeamTemplatePage
{
    public const int PageSize = 50;
    public TeamTemplateLibraryScope Scope { get; }
    public double Revision { get; }
    public IReadOnlyList<TeamTemplateMetadata> Items { get; }
    public string? Next { get; }

    public TeamTemplatePage(JsonObject raw, string account, string origin, string team, string? after = null, double? revision = null)
    {
        if (!TeamTemplateValue.Keys(raw, "library_protocol", "account", "team_id", "team_state", "role", "can_manage", "library_revision", "items", "next_cursor")
            || (after is not null && !TeamValue.IsId(after)) || (after is not null && revision is null)) throw TeamTemplateValue.Invalid;
        Scope = TeamTemplateLibraryScope.Parse(raw, account, origin, team);
        Revision = TeamTemplateValue.Revision(raw["library_revision"], zero: true);
        if (revision is { } expected && expected != Revision) throw TeamTemplateValue.Invalid;
        var items = TeamTemplateValue.Rows(raw["items"], PageSize).Select(TeamTemplateMetadata.Parse).ToList();
        TeamTemplateValue.Unique(items, i => i.Id);
        var ids = items.Select(i => i.Id).ToList();
        if (!ids.SequenceEqual(ids.Order(StringComparer.Ordinal)) || (after is not null && ids.Any(i => string.CompareOrdinal(i, after) <= 0)) || (Revision == 0 && items.Count > 0)) throw TeamTemplateValue.Invalid;
        Items = items;
        if (raw.TryGetPropertyValue("next_cursor", out var cursor) && cursor is not null)
        {
            Next = TeamTemplateValue.Id(cursor);
            if (items.Count != PageSize || Next != items[^1].Id) throw TeamTemplateValue.Invalid;
        }
    }
}

/// <summary>
/// One template with its full definition. Opaque documents stay intact: only the full current workflow validator makes it
/// <see cref="Supported"/> (preview, use, edit); future and malformed definitions are read-only.
/// </summary>
public sealed class TeamTemplateDetail : IEquatable<TeamTemplateDetail>
{
    public TeamTemplateLibraryScope Scope { get; }
    public TeamTemplateMetadata Metadata { get; }
    public JsonObject Document { get; }
    /// <summary>The readable definition, or null when this version cannot safely create work from it.</summary>
    public ProjectTemplate? Supported { get; }

    public TeamTemplateDetail(JsonObject raw, string account, string origin, string team, string template, ProjectTemplateHooks? hooks = null)
    {
        if (!TeamValue.IsId(template) || !TeamTemplateValue.Keys(raw, "library_protocol", "account", "team_id", "team_state", "role", "can_manage", "item")
            || raw["item"] is not JsonObject original || original["document"] is not JsonObject document || TeamTemplateValue.DocumentBytes(document) > 2_000_000) throw TeamTemplateValue.Invalid;
        _ = TeamTemplateValue.Revision(document["version"]);
        var item = (JsonObject)original.DeepClone();
        item.Remove("document");
        Scope = TeamTemplateLibraryScope.Parse(raw, account, origin, team);
        Metadata = TeamTemplateMetadata.Parse(item);
        if (Metadata.Id != template) throw TeamTemplateValue.Invalid;
        Document = (JsonObject)document.DeepClone();
        Supported = TeamTemplateValue.Supported(Document, hooks);
    }

    public bool Equals(TeamTemplateDetail? other) => other is not null && Scope == other.Scope && Metadata == other.Metadata && Rec.Same(Document, other.Document);
    public override bool Equals(object? obj) => Equals(obj as TeamTemplateDetail);
    public override int GetHashCode() => Metadata.Id.GetHashCode();
    /// <summary>Never prints the definition.</summary>
    public override string ToString() => "Private team template definition";
}

/// <summary>
/// A reviewed team definition becomes a private artifact only after the exact definition and account have been checked again.
/// No shared ids or authority are copied into the new personal template (the Mac's <c>TeamTemplateTransferReview</c>).
/// </summary>
public sealed class TeamTemplateTransferReview
{
    public string Id { get; }
    public TeamTemplateDetail Detail { get; }
    public string Account { get; }
    readonly ProjectTemplateHooks? _hooks;

    public TeamTemplateTransferReview(TeamTemplateDetail detail, string account, string? id = null, ProjectTemplateHooks? hooks = null)
    {
        id = (id ?? Rec.NewId()).ToLowerInvariant();
        if (detail.Scope.Account != account || detail.Supported is null || id == detail.Metadata.Id) throw TeamTemplateValue.Invalid;
        Detail = detail; Account = account; Id = id; _hooks = hooks;
    }

    /// <summary>The refreshed definition must be exactly the reviewed one, for the same account.</summary>
    public void Verify(TeamTemplateDetail latest, string account)
    {
        if (!latest.Equals(Detail) || account != Account) throw TeamTemplateValue.Invalid;
    }

    /// <summary>The row of a new private template: <c>{id, user_id, name, document}</c>, with a stable new id.</summary>
    public JsonObject PrivateCopy(string name)
    {
        name = name.Trim();
        _ = TeamTemplateValue.Name(name);
        _ = new ProjectTemplate(Detail.Document, _hooks);
        return new JsonObject { ["id"] = Id, ["user_id"] = Account, ["name"] = name, ["document"] = Detail.Document.DeepClone() };
    }

    /// <summary>The portable file (no account, team or library identity).</summary>
    public ProjectTemplateFile Export(string name)
    {
        name = name.Trim();
        _ = TeamTemplateValue.Name(name);
        return new ProjectTemplateFile(name, Detail.Document, _hooks);
    }
}

/// <summary>The network side of the library, behind an interface so screens, previews and tests never reach the hosted service.</summary>
public interface ITeamTemplateService
{
    string Account { get; }
    string Origin { get; }
    /// <summary>The workspace boundary token: reads are fenced between two equal tokens.</summary>
    Task<string> FenceAsync(CancellationToken ct = default);
    Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default);
    Task<TeamTemplatePage> PageAsync(string team, string? after = null, double? revision = null, CancellationToken ct = default);
    Task<TeamTemplateDetail> DetailAsync(string team, string template, CancellationToken ct = default);
    Task<TeamTemplateReceipt> CommandAsync(TeamTemplateCommand command, CancellationToken ct = default);
}

/// <summary>
/// The hosted library, byte for byte the Mac's <c>Backend.teamTemplate*</c>: <c>POST /rest/v1/rpc/taskfold_team_templates</c> with
/// <c>{"_operation": list|get|publish|replace|delete, "_body": {...}}</c>, answers up to 3 MB, no caching. Any refusal other than a
/// sign-in problem is reported as <see cref="TeamTemplateValue.Invalid"/>, never with server text.
/// </summary>
public sealed class TeamTemplateClient : ITeamTemplateService
{
    public const string Function = "taskfold_team_templates";
    public const int MaximumBytes = 3_000_000;
    readonly Backend _backend;
    readonly ProjectTemplateHooks? _hooks;

    public string Account { get; }
    public string Origin { get; }

    public TeamTemplateClient(Backend backend, ProjectTemplateHooks? hooks = null)
    {
        _backend = backend; _hooks = hooks;
        Account = (backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;
        Origin = TeamRpc.Origin(backend);
    }

    async Task<JsonObject> ReadAsync(string operation, JsonObject body, string account, string origin, CancellationToken ct)
    {
        if (_backend.Session?.User.Id != account || !TeamValue.IsId(account) || origin != TeamRpc.Origin(_backend)) throw new OperationCanceledException("The account or server changed.");
        try { return await TeamRpc.CallAsync(_backend, Function, TeamRpc.Operation(operation, body), account, MaximumBytes, ct).ConfigureAwait(false); }
        catch (BackendException e) when (e.Kind == BackendErrorKind.AuthRequired || e.Code == "28000") { throw; }
        catch (BackendException e) when (e.Kind is BackendErrorKind.Offline or BackendErrorKind.Transient) { throw; }
        catch (BackendException e) when (e.Kind == BackendErrorKind.Rejected && e.Code is null && e.Message.Contains("too large", StringComparison.Ordinal)) { throw new BackendException(BackendErrorKind.Rejected, TeamTemplateValue.TooLargeMessage); }
        catch (BackendException) { throw TeamTemplateValue.Invalid; }
    }

    public async Task<string> FenceAsync(CancellationToken ct = default)
    {
        try { return (await _backend.GetBoundaryAsync(ct).ConfigureAwait(false)).Token; }
        catch (BackendException e) when (e.Kind is BackendErrorKind.WorkspaceUnavailable or BackendErrorKind.WorkspaceServiceIncomplete) { throw new TeamWorkspaceUnavailable(); }
    }

    public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => new TeamOrganizationClient(_backend).DetailAsync(team, ct);

    /// <summary>The <c>list</c> request body: <c>{team_id[, cursor, library_revision]}</c>.</summary>
    public static JsonObject PageBody(string team, string? after, double? revision)
    {
        if (!TeamValue.IsId(team) || (after is not null && !TeamValue.IsId(after)) || (after is not null && revision is null)) throw TeamTemplateValue.Invalid;
        var body = new JsonObject { ["team_id"] = team };
        if (after is not null) body["cursor"] = after;
        if (revision is { } r) { _ = TeamTemplateValue.Revision(r, zero: true); body["library_revision"] = r; }
        return body;
    }

    public async Task<TeamTemplatePage> PageAsync(string team, string? after = null, double? revision = null, CancellationToken ct = default)
    {
        var body = PageBody(team, after, revision);
        return new TeamTemplatePage(await ReadAsync("list", body, Account, Origin, ct).ConfigureAwait(false), Account, Origin, team, after, revision);
    }

    public async Task<TeamTemplateDetail> DetailAsync(string team, string template, CancellationToken ct = default)
    {
        if (!TeamValue.IsId(team) || !TeamValue.IsId(template)) throw TeamTemplateValue.Invalid;
        var raw = await ReadAsync("get", new JsonObject { ["team_id"] = team, ["template_id"] = template }, Account, Origin, ct).ConfigureAwait(false);
        return new TeamTemplateDetail(raw, Account, Origin, team, template, _hooks);
    }

    public async Task<TeamTemplateReceipt> CommandAsync(TeamTemplateCommand command, CancellationToken ct = default)
        => command.Confirmed(await ReadAsync(command.Action.Wire(), command.Body, command.Account, command.Origin, ct).ConfigureAwait(false));
}

/// <summary>
/// The presentation state of the library (the Mac's <c>TeamTemplateBrowser</c>). The complete catalog is published once, after pagination
/// and a workspace boundary check; a late answer, an account change or <see cref="Invalidate"/> drops names and definitions at once.
/// </summary>
public sealed class TeamTemplateBrowser(ITeamTemplateService service, string team, Func<bool>? current = null)
{
    readonly Func<bool> _current = current ?? (() => true);
    long _attempt;

    public IReadOnlyList<TeamTemplateMetadata> Items { get; private set; } = [];
    public TeamTemplateLibraryScope? Scope { get; private set; }
    public TeamTemplateDetail? Detail { get; private set; }
    public TeamOrganizationDetail? Organization { get; private set; }
    public bool Loading { get; private set; }
    public string? Message { get; private set; }
    /// <summary>True when the service says teams do not exist for this account; the screen shows <see cref="TeamMessages.Unavailable"/>, not an error.</summary>
    public bool Unavailable { get; private set; }

    public void Invalidate()
    {
        Interlocked.Increment(ref _attempt);
        Items = []; Scope = null; Detail = null; Organization = null; Loading = false; Message = null; Unavailable = false;
    }

    public async Task RefreshAsync(string? template = null, CancellationToken ct = default)
    {
        Invalidate();
        if (!_current()) return;
        var id = Interlocked.Read(ref _attempt);
        Loading = true;
        void Check() { if (id != Interlocked.Read(ref _attempt) || !_current()) throw new OperationCanceledException(); }
        try
        {
            var before = await service.FenceAsync(ct).ConfigureAwait(false); Check();
            if (before.Length != 64 || !before.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) throw TeamTemplateValue.Invalid;
            var organization = await service.TeamAsync(team, ct).ConfigureAwait(false); Check();
            var rows = new List<TeamTemplateMetadata>(); TeamTemplateDetail? selected = null; TeamTemplateLibraryScope? scope = null;
            if (template is not null)
            {
                selected = await service.DetailAsync(team, template, ct).ConfigureAwait(false); Check();
                if (selected.Metadata.Id != template) throw TeamTemplateValue.Invalid;
                scope = selected.Scope;
            }
            else
            {
                string? cursor = null; double? revision = null;
                do
                {
                    var result = await service.PageAsync(team, cursor, revision, ct).ConfigureAwait(false); Check();
                    if ((scope is not null && scope != result.Scope) || (revision is not null && revision != result.Revision)
                        || result.Items.Any(i => cursor is not null && string.CompareOrdinal(i.Id, cursor) <= 0) || rows.Count + result.Items.Count > 200) throw TeamTemplateValue.Invalid;
                    scope = result.Scope; revision = result.Revision; rows.AddRange(result.Items);
                    if (result.Next is not null && (result.Next != result.Items.LastOrDefault()?.Id || result.Next == cursor || rows.Count >= 200)) throw TeamTemplateValue.Invalid;
                    cursor = result.Next;
                } while (cursor is not null);
                TeamTemplateValue.Unique(rows, r => r.Id);
            }
            if (scope is null || scope.Account != service.Account || scope.Origin != service.Origin || scope.Team != team) throw TeamTemplateValue.Invalid;
            if (organization.Account != service.Account || organization.Origin != service.Origin || organization.Team.Id != team || organization.Team.Role != scope.Role || organization.Team.Archived != scope.Archived) throw TeamTemplateValue.Invalid;
            var after = await service.FenceAsync(ct).ConfigureAwait(false); Check();
            if (before != after) throw new BackendException(BackendErrorKind.WorkspaceChanged, "Team access changed while reading. Try again.");
            Scope = scope; Items = rows; Detail = selected; Organization = organization;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (id != Interlocked.Read(ref _attempt)) return;
            if (_current())
            {
                Unavailable = e is TeamWorkspaceUnavailable;
                Message = e switch
                {
                    TeamWorkspaceUnavailable => TeamMessages.Unavailable,
                    BackendException { Kind: BackendErrorKind.AuthRequired } => TeamTemplateValue.SignInMessage,
                    _ => TeamTemplateValue.RefreshFailedMessage,
                };
            }
        }
        if (id == Interlocked.Read(ref _attempt)) Loading = false;
    }
}
