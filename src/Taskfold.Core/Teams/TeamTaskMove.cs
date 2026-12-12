using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Who may see a project a task moves into (the Mac's <c>TeamProjectVisibility</c>).</summary>
public enum TeamMoveVisibility { Team, Private }

/// <summary>
/// The identities of one reviewed move (the Mac's <c>TeamTaskMoveScope</c>). A move is deliberately separate from ordinary task editing:
/// the durable request holds identities and a server proof, never task text.
/// </summary>
public sealed record TeamTaskMoveScope
{
    public string Account { get; }
    public string Origin { get; }
    public string Team { get; }
    public string Task { get; }
    public string Generation { get; }
    public string Source { get; }
    public string Destination { get; }
    /// <summary>The request this move reverses (an Undo or Redo), or null for a first move.</summary>
    public string? Undoes { get; }

    public TeamTaskMoveScope(string account, string origin, string team, string task, string generation, string source, string destination, string? undoes = null)
    {
        TeamOrganizationValue.Scope(account, origin);
        if (!new[] { team, task, generation, source, destination }.All(TeamValue.IsId) || source == destination || (undoes is not null && !TeamValue.IsId(undoes)))
            throw TeamTaskMoveCommand.Invalid;
        Account = account; Origin = origin; Team = team; Task = task; Generation = generation; Source = source; Destination = destination; Undoes = undoes;
    }

    /// <summary>The identity fields every request and every answer must carry.</summary>
    public JsonObject Body
    {
        get
        {
            var o = new JsonObject
            {
                ["team_id"] = Team, ["task_id"] = Task, ["task_generation"] = Generation, ["source_project_id"] = Source, ["destination_project_id"] = Destination,
            };
            if (Undoes is not null) o["undoes"] = Undoes;
            return o;
        }
    }

    /// <summary>The identity fields without <c>undoes</c>: what an answer must echo.</summary>
    public JsonObject Echo { get { var o = Body; o.Remove("undoes"); return o; } }

    public string ReviewOperation => Undoes is null ? "review" : "review_undo";
    public string Operation => Undoes is null ? "move" : "undo";
}

/// <summary>The service's review of a move: what will move, what is cleared, and the proof (token) a command must carry.</summary>
public sealed class TeamTaskMoveReview
{
    static readonly Regex Stamp = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", RegexOptions.CultureInvariant);

    public TeamTaskMoveScope Scope { get; }
    public string Token { get; }
    public string ExpiresText { get; }
    public string SourceName { get; }
    public string DestinationName { get; }
    public DateTimeOffset Expires { get; }
    public JsonObject Task { get; }
    public TeamMoveVisibility Visibility { get; }
    public int ClearedAssignments { get; }
    public int RestoredAssignments { get; }
    public int DiscussionCount { get; }
    public bool KeepsSubtaskUndoPrivate { get; }
    public int PrivateSubtaskUndoCount { get; }
    /// <summary>Stored files that follow the task, or null for an older service that makes no custody claim.</summary>
    public int? TaskBoundFileCount { get; }
    public int? TaskBoundAudioCount { get; }
    /// <summary>Subtasks that move with the task (<c>child_row_count</c>); 0 for a task without subtasks or an older service.</summary>
    public int SubtaskCount { get; }

    public override string ToString() => "Private task move review";

    public TeamTaskMoveReview(JsonObject raw, TeamTaskMoveScope scope)
    {
        var invalid = TeamTaskMoveCommand.Invalid;
        if (raw.Long("move_review_protocol") != 1 || raw.Str("account") != scope.Account) throw invalid;
        foreach (var (key, value) in scope.Echo) if (!(raw.Str(key) is { } s && s == value!.GetValue<string>())) throw invalid;
        if (!raw.ContainsKey("related_request") || !Rec.Same(raw["related_request"], scope.Undoes is null ? null : JsonValue.Create(scope.Undoes))) throw invalid;
        if (raw.Str("review_token") is not { } token || !ValidToken(token)) throw invalid;
        if (raw.Str("expires_at") is not { } expiresText || !ValidDate(expiresText)) throw invalid;
        if (raw.Obj("task") is not { } fields || fields.Str("id") != scope.Task || fields.Str("task_generation") != scope.Generation || fields.Str("project_id") != scope.Source) throw invalid;
        if (raw.Str("destination_visibility") is not { } visibility || (visibility != "team" && visibility != "private")) throw invalid;
        if (Encoding.UTF8.GetByteCount(fields.ToJsonString(Rec.Compact)) > 128_000) throw invalid;
        TeamOrganizationValue.Id(fields["user_id"]);
        if (fields.Str("title") is not { } title || Encoding.UTF8.GetByteCount(title) > 120_000) throw invalid;
        Scope = scope; Token = token; ExpiresText = expiresText; Expires = TeamOrganizationValue.Date(JsonValue.Create(expiresText));
        SourceName = TeamOrganizationValue.Name(raw["source_name"]); DestinationName = TeamOrganizationValue.Name(raw["destination_name"]);
        Task = fields.Clone(); Visibility = visibility == "team" ? TeamMoveVisibility.Team : TeamMoveVisibility.Private;
        ClearedAssignments = Count(raw["cleared_assignments"], 1001);
        RestoredAssignments = Count(raw["restored_assignments"], 1001);
        DiscussionCount = Count(raw["discussion_count"], 500);
        SubtaskCount = raw["child_row_count"] is null ? 0 : Count(raw["child_row_count"], 100_000);
        if (!raw.ContainsKey("file_custody_policy") && !raw.ContainsKey("file_custody_count")) TaskBoundFileCount = null;
        else
        {
            if (raw.Str("file_custody_policy") != "task_bound_v1") throw invalid;
            TaskBoundFileCount = Count(raw["file_custody_count"], 100_000);
        }
        if (!raw.ContainsKey("audio_custody_policy") && !raw.ContainsKey("audio_custody_count")) TaskBoundAudioCount = null;
        else
        {
            if (raw.Str("audio_custody_policy") != "published_same_generation_v1") throw invalid;
            TaskBoundAudioCount = Count(raw["audio_custody_count"], 100_000);
        }
        if (!raw.ContainsKey("subtask_undo_policy") && !raw.ContainsKey("subtask_undo_count")) { KeepsSubtaskUndoPrivate = false; PrivateSubtaskUndoCount = 0; }
        else
        {
            if (raw.Str("subtask_undo_policy") != "kept_private") throw invalid;
            PrivateSubtaskUndoCount = Count(raw["subtask_undo_count"], 64);
            KeepsSubtaskUndoPrivate = true;
        }
    }

    /// <summary>A whole number from 0 to <paramref name="limit"/>; a string, null, fraction or out-of-range value is refused.</summary>
    static int Count(JsonNode? value, long limit)
        => SharedWire.Integer(value) is { } n && n <= limit ? (int)n : throw TeamTaskMoveCommand.Invalid;

    public static bool ValidToken(string value) => value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static bool ValidDate(string value) => Stamp.IsMatch(value);
}

/// <summary>
/// A reviewed move request (the Mac's <c>TeamTaskMoveCommand</c>). It holds identities, the review proof and a unique request id; a lost reply
/// is retried as exactly the same body. It carries no task text.
/// </summary>
public sealed class TeamTaskMoveCommand : IEquatable<TeamTaskMoveCommand>
{
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, "Review this task move again before sending it.");

    public TeamTaskMoveScope Scope { get; }
    public JsonObject Body { get; }
    public string Account => Scope.Account;
    public string Origin => Scope.Origin;
    public string Id => Body.StrOr("request_id");
    public string Operation => Scope.Operation;
    public DateTimeOffset Expires => TeamOrganizationValue.Date(Body["expires_at"]);

    public override string ToString() => "Private task move request";

    /// <summary>Builds the request for a review that is still valid (not expired, and no more than 31 minutes away).</summary>
    public static TeamTaskMoveCommand FromReview(TeamTaskMoveReview review, string? requestId = null, DateTimeOffset? now = null)
    {
        var at = now ?? DateTimeOffset.UtcNow;
        if (review.Expires <= at || review.Expires > at.AddMinutes(31)) throw Invalid;
        var body = review.Scope.Body;
        body["request_id"] = (requestId ?? Rec.NewId()).ToLowerInvariant();
        body["review_token"] = review.Token;
        body["expires_at"] = review.ExpiresText;
        if (review.TaskBoundAudioCount is > 0 and var count)
            body["audio_custody_ack"] = new JsonObject { ["policy"] = "published_same_generation_v1", ["count"] = count };
        return new TeamTaskMoveCommand(review.Scope.Account, review.Scope.Origin, body);
    }

    public TeamTaskMoveCommand(string account, string origin, JsonObject body)
    {
        Scope = new TeamTaskMoveScope(account, origin, TeamOrganizationValue.Id(body["team_id"]), TeamOrganizationValue.Id(body["task_id"]), TeamOrganizationValue.Id(body["task_generation"]),
            TeamOrganizationValue.Id(body["source_project_id"]), TeamOrganizationValue.Id(body["destination_project_id"]), body.ContainsKey("undoes") ? TeamOrganizationValue.Id(body["undoes"]) : null);
        var hasAck = body.ContainsKey("audio_custody_ack");
        if (hasAck)
        {
            if (body["audio_custody_ack"] is not JsonObject ack || ack.Count != 2 || ack.Str("policy") != "published_same_generation_v1"
                || ack.Long("count") is not { } n || n < 1 || n > 20 || SharedWire.Integer(ack["count"]) is null) throw Invalid;
        }
        var expected = new HashSet<string>(Scope.Body.Select(p => p.Key)) { "request_id", "review_token", "expires_at" };
        if (hasAck) expected.Add("audio_custody_ack");
        if (!expected.SetEquals(body.Select(p => p.Key)) || body.Str("review_token") is not { } token || !TeamTaskMoveReview.ValidToken(token)
            || body.Str("expires_at") is not { } expires || !TeamTaskMoveReview.ValidDate(expires)
            || Encoding.UTF8.GetByteCount(body.ToJsonString(Rec.Compact)) > 16_384) throw Invalid;
        TeamOrganizationValue.Id(body["request_id"]); TeamOrganizationValue.Date(body["expires_at"]);
        Body = body.Clone();
    }

    /// <summary>The stored form: <c>{account, origin, body}</c>.</summary>
    public JsonObject ToJson() => new() { ["account"] = Account, ["origin"] = Origin, ["body"] = Body.Clone() };

    public static TeamTaskMoveCommand FromJson(JsonObject o)
    {
        try { return new TeamTaskMoveCommand(o.StrOr("account"), o.StrOr("origin"), o.Obj("body") ?? throw Invalid); }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidOperationException) { throw Invalid; }
    }

    /// <summary>Checks the service's answer against what was asked (same account, request, operation, identities, destination project) and returns the receipt.</summary>
    public TeamTaskMoveReceipt Confirmed(JsonObject raw)
    {
        if (raw.Long("protocol") != 1 || raw.Str("account") != Account || raw.Str("request_id") != Id || raw.Str("operation") != Operation) throw Invalid;
        foreach (var (key, value) in Scope.Echo) if (raw.Str(key) != value!.GetValue<string>()) throw Invalid;
        if (!raw.ContainsKey("related_request") || !Rec.Same(raw["related_request"], Scope.Undoes is null ? null : JsonValue.Create(Scope.Undoes))) throw Invalid;
        if (raw["replayed"] is not JsonValue rv || rv.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) throw Invalid;
        var replayed = rv.GetValue<bool>();
        JsonObject? task;
        if (raw.ContainsKey("task") && raw["task"] is null)
        {
            if (!replayed) throw Invalid;
            task = null;
        }
        else
        {
            if (raw.Obj("task") is not { } fields || fields.Str("id") != Scope.Task || fields.Str("task_generation") != Scope.Generation || fields.Str("project_id") != Scope.Destination
                || Encoding.UTF8.GetByteCount(fields.ToJsonString(Rec.Compact)) > 128_000) throw Invalid;
            TeamOrganizationValue.Id(fields["user_id"]);
            if (fields.Str("title") is null) throw Invalid;
            task = fields.Clone();
        }
        return new TeamTaskMoveReceipt(this, task, replayed, raw.Clone());
    }

    public bool Equals(TeamTaskMoveCommand? other) => other is not null && Account == other.Account && Origin == other.Origin && Rec.Same(Body, other.Body);
    public override bool Equals(object? obj) => Equals(obj as TeamTaskMoveCommand);
    public override int GetHashCode() => HashCode.Combine(Account, Origin, Id);
}

/// <summary>What the service confirmed. A replay of an old request may carry no task (it has moved again since).</summary>
public sealed record TeamTaskMoveReceipt(TeamTaskMoveCommand Command, JsonObject? Task, bool Replayed, JsonObject Raw)
{
    public bool Equals(TeamTaskMoveReceipt? other) => other is not null && Command.Equals(other.Command) && Replayed == other.Replayed && Rec.Same(Task, other.Task) && Rec.Same(Raw, other.Raw);
    public override int GetHashCode() => HashCode.Combine(Command, Replayed);

    /// <summary>The scope that reverses this move (Undo, or Redo when this was itself an Undo).</summary>
    public TeamTaskMoveScope InverseScope()
    {
        var s = Command.Scope;
        return new TeamTaskMoveScope(s.Account, s.Origin, s.Team, s.Task, s.Generation, s.Destination, s.Source, Command.Id);
    }
}

/// <summary>One accepted move kept for Undo and Redo. A move, its Undo and its Redo stay one entry.</summary>
public sealed class TeamTaskMoveHistoryEntry
{
    public string Id { get; }
    public TeamTaskMoveCommand Latest { get; set; }
    public List<string> Acknowledged { get; }
    public bool IsUndone { get; set; }

    public TeamTaskMoveHistoryEntry(string id, TeamTaskMoveCommand latest, List<string> acknowledged, bool isUndone)
    { Id = id; Latest = latest; Acknowledged = acknowledged; IsUndone = isUndone; }

    public TeamTaskMoveScope InverseScope()
    {
        var s = Latest.Scope;
        return new TeamTaskMoveScope(s.Account, s.Origin, s.Team, s.Task, s.Generation, s.Destination, s.Source, Latest.Id);
    }
}

/// <summary>The pending request and the recent history, one atomic private envelope (the Mac's <c>TeamTaskMoveVault.State</c>).</summary>
public sealed class TeamTaskMoveState
{
    public TeamTaskMoveCommand? Pending { get; set; }
    public List<TeamTaskMoveHistoryEntry> History { get; set; } = [];
}

/// <summary>
/// Keeps the pending move and the last 20 accepted moves in the secret vault, one value per account and server (the Mac's <c>TeamTaskMoveVault</c>).
/// Confirming never clears the retry data without preserving Undo; clearing a retry never erases accepted history.
/// </summary>
public sealed class TeamTaskMoveVault(ISecretVault vault)
{
    public const string Prefix = "team-task-move-v1.";
    const int MaximumBytes = 512_000;
    readonly object _gate = new();

    static string Key(string account, string origin)
    {
        TeamOrganizationValue.Scope(account, origin);
        return Prefix + account + "." + CloudText.Sha256Hex(origin);
    }

    static string Write(TeamTaskMoveState state) => new JsonObject
    {
        ["version"] = 1,
        ["pending"] = state.Pending?.ToJson(),
        ["history"] = new JsonArray(state.History.Select(h => (JsonNode?)new JsonObject
        {
            ["id"] = h.Id, ["latest"] = h.Latest.ToJson(), ["acknowledged"] = Rec.ArrayOf(h.Acknowledged), ["isUndone"] = h.IsUndone,
        }).ToArray()),
    }.ToJsonString(Rec.Compact);

    TeamTaskMoveState Read(string account, string origin)
    {
        var text = vault.Get(Key(account, origin));
        if (text is null) return new TeamTaskMoveState();
        if (Encoding.UTF8.GetByteCount(text) > MaximumBytes) throw TeamTaskMoveCommand.Invalid;
        try
        {
            var o = Rec.ParseObject(text);
            var state = new TeamTaskMoveState();
            if (o.Obj("command") is { } legacy && o.Long("version") == 1 && Encoding.UTF8.GetByteCount(text) <= 20_000) state.Pending = TeamTaskMoveCommand.FromJson(legacy);
            else
            {
                if (o.Long("version") != 1) throw TeamTaskMoveCommand.Invalid;
                if (o["pending"] is JsonObject p) state.Pending = TeamTaskMoveCommand.FromJson(p);
                foreach (var row in o.Arr("history") ?? [])
                {
                    if (row is not JsonObject h) throw TeamTaskMoveCommand.Invalid;
                    state.History.Add(new TeamTaskMoveHistoryEntry(h.StrOr("id"), TeamTaskMoveCommand.FromJson(h.Obj("latest") ?? throw TeamTaskMoveCommand.Invalid), h.Strings("acknowledged"), h.Bool("isUndone")));
                }
            }
            var commands = state.History.Select(h => h.Latest).Concat(state.Pending is null ? [] : [state.Pending]).ToList();
            if (state.History.Count > 20 || state.History.Select(h => h.Id).Distinct().Count() != state.History.Count || commands.Any(c => c.Account != account || c.Origin != origin)
                || state.History.Any(h => !TeamValue.IsId(h.Id) || h.Acknowledged.Count is 0 or > 100 || h.Acknowledged.Distinct().Count() != h.Acknowledged.Count
                    || !h.Acknowledged.All(TeamValue.IsId) || !h.Acknowledged.Contains(h.Latest.Id))) throw TeamTaskMoveCommand.Invalid;
            return state;
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidCastException) { throw TeamTaskMoveCommand.Invalid; }
    }

    void Save(TeamTaskMoveState state, string account, string origin)
    {
        if (state.Pending is null && state.History.Count == 0) { vault.Remove(Key(account, origin)); return; }
        var text = Write(state);
        if (Encoding.UTF8.GetByteCount(text) > MaximumBytes) throw TeamTaskMoveCommand.Invalid;
        vault.Set(Key(account, origin), text);
    }

    public TeamTaskMoveState State(string account, string origin) { lock (_gate) return Read(account, origin); }
    public TeamTaskMoveCommand? Pending(string account, string origin) => State(account, origin).Pending;

    /// <summary>Saves the request before it is sent. The same request again is fine; another one needs the first to be finished.</summary>
    public void Begin(TeamTaskMoveCommand command)
    {
        lock (_gate)
        {
            var state = Read(command.Account, command.Origin);
            if (state.Pending is { } old) { if (old.Equals(command)) return; throw TeamTaskMoveCommand.Invalid; }
            if (state.History.Any(h => h.Id == command.Id || h.Acknowledged.Contains(command.Id))) throw TeamTaskMoveCommand.Invalid;
            state.Pending = command;
            Save(state, command.Account, command.Origin);
        }
    }

    /// <summary>Records a confirmed move. A move, its Undo and its Redo stay one history entry; a late acknowledgement cannot rewind it.</summary>
    public void Confirm(TeamTaskMoveCommand command)
    {
        lock (_gate)
        {
            var state = Read(command.Account, command.Origin);
            var known = state.History.Any(h => h.Id == command.Id || h.Acknowledged.Contains(command.Id));
            if (state.Pending is null && known) return;
            if (state.Pending is null || !state.Pending.Equals(command)) throw new OperationCanceledException("The saved request changed.");
            if (!known)
            {
                var related = command.Scope.Undoes;
                var index = related is null ? -1 : state.History.FindIndex(h => h.Latest.Id == related);
                if (index >= 0)
                {
                    var entry = state.History[index]; state.History.RemoveAt(index);
                    entry.Latest = command; entry.IsUndone = !entry.IsUndone;
                    entry.Acknowledged.Add(command.Id);
                    if (entry.Acknowledged.Count > 100) entry.Acknowledged.RemoveRange(0, entry.Acknowledged.Count - 100);
                    state.History.Add(entry);
                }
                else
                {
                    if (related is not null && state.History.Any(h => h.Id == related || h.Acknowledged.Contains(related))) throw TeamTaskMoveCommand.Invalid;
                    state.History.Add(new TeamTaskMoveHistoryEntry(command.Id, command, [command.Id], command.Scope.Undoes is not null));
                }
            }
            if (state.History.Count > 20) state.History.RemoveRange(0, state.History.Count - 20);
            state.Pending = null;
            Save(state, command.Account, command.Origin);
        }
    }

    /// <summary>Clears a reviewed retry, never accepted history. Clearing does not undo a move the service may already have made.</summary>
    public void Clear(TeamTaskMoveCommand command)
    {
        lock (_gate)
        {
            var state = Read(command.Account, command.Origin);
            if (state.Pending is not { } old) return;
            if (!old.Equals(command)) throw new OperationCanceledException("The saved request changed.");
            state.Pending = null;
            Save(state, command.Account, command.Origin);
        }
    }

    /// <summary>Sign-out or account removal: forgets the pending request and the Undo history.</summary>
    public void RemoveAccount(string account, string origin) { lock (_gate) vault.Remove(Key(account, origin)); }
}

/// <summary>The network side of a move, behind an interface so screens, previews and tests never reach the hosted service.</summary>
public interface ITeamTaskMoveService
{
    string Account { get; }
    string Origin { get; }
    Task<TeamTaskMoveReview> ReviewAsync(TeamTaskMoveScope scope, CancellationToken ct = default);
    Task<TeamTaskMoveReceipt> MoveAsync(TeamTaskMoveCommand command, CancellationToken ct = default);
}

/// <summary>
/// The hosted implementation, as the Mac's <c>Backend.teamTaskMoveReview</c> and <c>teamTaskMove</c>: one
/// <c>POST /rest/v1/rpc/taskfold_team_task_move</c> with <c>{"_operation": review|review_undo|move|undo, "_body": {...}}</c>.
/// </summary>
public sealed class TeamTaskMoveClient : ITeamTaskMoveService
{
    public const string Function = "taskfold_team_task_move";
    public const int MaximumBytes = 1_000_000;
    readonly Backend _backend;

    public string Account { get; }
    public string Origin { get; }

    public TeamTaskMoveClient(Backend backend)
    {
        _backend = backend;
        Account = (backend.Session ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks.")).User.Id;
        Origin = TeamRpc.Origin(backend);
    }

    async Task<JsonObject> SendAsync(string operation, JsonObject body, string account, string origin, CancellationToken ct)
    {
        if (account != Account || origin != Origin) throw new OperationCanceledException("The account changed.");
        return await TeamRpc.CallAsync(_backend, Function, TeamRpc.Operation(operation, body), account, MaximumBytes, ct).ConfigureAwait(false);
    }

    public async Task<TeamTaskMoveReview> ReviewAsync(TeamTaskMoveScope scope, CancellationToken ct = default)
        => new(await SendAsync(scope.ReviewOperation, scope.Body, scope.Account, scope.Origin, ct).ConfigureAwait(false), scope);

    public async Task<TeamTaskMoveReceipt> MoveAsync(TeamTaskMoveCommand command, CancellationToken ct = default)
        => command.Confirmed(await SendAsync(command.Operation, command.Body, command.Account, command.Origin, ct).ConfigureAwait(false));
}

/// <summary>
/// Freezes the authored source and the access boundary before a destination is chosen (the Mac's <c>TeamTaskMoveAdmission</c>). Online moves never
/// carry unsent edits into another project: nothing may be queued, the task must be unchanged, and the person must still be able to edit it.
/// </summary>
public sealed class TeamTaskMoveAdmission
{
    public JsonObject Source { get; }
    public string Team { get; }
    public string Project { get; }

    public TeamTaskMoveAdmission(JsonObject source, TeamWorkspaceAccess access)
    {
        if (source.Str("project_id") is not { } project || access.TeamOf(project) is not { } team || !access.CanEditTasks(project) || !TeamValue.IsId(source.Id())
            || !TeamValue.IsId(source.Str("task_generation"))) throw TeamTaskMoveCommand.Invalid;
        Source = source.Clone(); Team = team; Project = project;
    }

    /// <summary>The ids of the projects the task may move to: same team, active, and the person manages or edits them.</summary>
    public IReadOnlyList<string> Destinations(JsonObject? current, TeamWorkspaceAccess access, int pendingWrites, string? boundaryToken = null)
    {
        if (pendingWrites != 0 || current is null || !Rec.Same(current, Source) || !access.CanEditTasks(Project) || (boundaryToken is not null && access.Boundary.Token != boundaryToken))
            throw TeamTaskMoveCommand.Invalid;
        return access.Boundary.TeamProjects
            .Where(p => p.Id != Project && p.TeamId == Team && p.CanSendTasks && !p.Archived && p.Role is "manager" or "editor")
            .Select(p => p.Id).OrderBy(id => id, StringComparer.Ordinal).ToList();
    }

    public TeamTaskMoveScope Scope(string destination, JsonObject? current, TeamWorkspaceAccess access, int pendingWrites, string account, string origin)
    {
        if (!Destinations(current, access, pendingWrites).Contains(destination)) throw TeamTaskMoveCommand.Invalid;
        return new TeamTaskMoveScope(account, origin, Team, Source.Id(), Source.StrOr("task_generation"), Project, destination);
    }
}

/// <summary>
/// Sends a reviewed move with the Mac's recovery rules (<c>TeamTaskMoveModel</c>): the request is saved before it is sent, a lost reply is retried
/// as exactly the same body, and an expired saved request may still be retried because the service may acknowledge a move it already accepted.
/// </summary>
public sealed class TeamTaskMoveModel(string account, string origin, TeamTaskMoveVault vault, ITeamTaskMoveService service, Func<bool>? isCurrent = null)
{
    readonly Func<bool> _isCurrent = isCurrent ?? (() => true);
    bool _closed;

    public string Account { get; } = account;
    public string Origin { get; } = origin;
    public TeamTaskMoveCommand? Pending { get; private set; }
    public IReadOnlyList<TeamTaskMoveHistoryEntry> History { get; private set; } = [];
    public TeamTaskMoveReceipt? Receipt { get; private set; }
    public bool Busy { get; private set; }
    public string? Message { get; private set; }
    public bool Current => !_closed && _isCurrent();

    public const string NotPrepared = "The task move couldn’t be prepared. Review it again.";
    public const string NotConfirmed = "The result couldn’t be confirmed. Your saved move is kept. Retry it or review the latest project before clearing the request. Clearing does not undo a move.";

    public void Close() { _closed = true; Pending = null; History = []; Receipt = null; Message = null; }

    void Recover() { var saved = vault.State(Account, Origin); Pending = saved.Pending; History = saved.History.ToList(); }

    public Task LoadAsync() => PerformAsync(() => { Recover(); return Task.CompletedTask; });

    public Task SendAsync(TeamTaskMoveCommand command, DateTimeOffset? now = null) => PerformAsync(async () =>
    {
        var at = now ?? DateTimeOffset.UtcNow;
        Recover();
        if (command.Account != Account || command.Origin != Origin || Pending is not null || command.Expires <= at || command.Expires > at.AddMinutes(31)) throw TeamTaskMoveCommand.Invalid;
        vault.Begin(command);
        Pending = command;
        await FinishAsync(command).ConfigureAwait(false);
    });

    public Task RetryAsync()
    {
        var reviewed = Pending;
        if (reviewed is null) return Task.CompletedTask;
        return PerformAsync(async () =>
        {
            Recover();
            if (!reviewed.Equals(Pending)) throw TeamTaskMoveCommand.Invalid;
            await FinishAsync(reviewed).ConfigureAwait(false);
        });
    }

    public Task ClearReviewedRequestAsync(TeamTaskMoveCommand reviewed) => PerformAsync(() =>
    {
        Recover();
        if (!reviewed.Equals(Pending)) throw TeamTaskMoveCommand.Invalid;
        vault.Clear(reviewed);
        Recover();
        return Task.CompletedTask;
    });

    async Task FinishAsync(TeamTaskMoveCommand command)
    {
        if (!Current) throw new OperationCanceledException();
        var result = await service.MoveAsync(command).ConfigureAwait(false);
        if (!Current) throw new OperationCanceledException();
        // A substitute service cannot return a different command or task projection to this model.
        if (!command.Confirmed(result.Raw).Equals(result)) throw TeamTaskMoveCommand.Invalid;
        vault.Confirm(command);
        Pending = null; Receipt = result;
        Recover();
    }

    async Task PerformAsync(Func<Task> action)
    {
        if (!Current || Busy) return;
        Busy = true; Message = null; Receipt = null;
        try { await action().ConfigureAwait(false); }
        catch (Exception)
        {
            if (!Current) { Busy = false; return; }
            Message = Pending is null ? NotPrepared : NotConfirmed;
        }
        Busy = false;
    }
}
