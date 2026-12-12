using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The two completion operations of the hosted function (the Mac's <c>TeamCompletion.Operation</c>).</summary>
public enum TeamCompletionOperation { Complete, Undo }

public static class TeamCompletionOperations
{
    public static string Wire(this TeamCompletionOperation op) => op == TeamCompletionOperation.Complete ? "complete" : "undo";
}

/// <summary>What a completion receipt confirmed (the Mac's <c>TeamCompletion.Receipt</c>).</summary>
public sealed record TeamCompletionReceipt(JsonObject Raw, JsonObject? Task, JsonObject? Successor, bool Created, bool Removed);

/// <summary>
/// Completing (or undoing) a shared task and its optional recurring successor: one persisted command and one RPC (the Mac's
/// <c>TeamCompletion</c>). The command freezes the source row, the clock, the zone, the series identity and the proposed
/// successor, so a retry after a lost answer sends the same body. <see cref="RequestId"/> is the nonce the Mac keeps in the
/// queue header. Persist it with <see cref="ToJson"/> and read it back with <see cref="FromJson"/>.
/// </summary>
public sealed class TeamCompletion
{
    public const string InvalidMessage = "This saved completion needs review. Your task and changes remain on this device.";
    public const string ConflictMessage = "This task changed. Your saved completion remains on this device. Review it before syncing.";
    public const string UnconfirmedMessage = "This change couldn’t be confirmed. Try again.";
    public const string AccessMessage = "Team editing access is no longer available. Your saved edit remains on this device.";
    public const int MaximumBody = 128_000;
    const double MaxRevision = 9_007_199_254_740_991;

    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);
    public static BackendException Conflict => new(BackendErrorKind.Conflict, ConflictMessage, code: "PT409", serverMessage: ConflictMessage);

    public string RequestId { get; }
    public TeamTaskEditScope Scope { get; }
    public TeamCompletionOperation Operation { get; }
    public JsonObject Source { get; }
    public string CompletedAt { get; }
    public string InputZone { get; }
    public string SeriesId { get; }
    public string SeriesGeneration { get; }
    public string SeriesProject { get; }
    public string NextGeneration { get; }
    public JsonObject? Proposed { get; }
    /// <summary>The request this one undoes (Undo) or redoes (Complete after an undo).</summary>
    public string? Related { get; }

    public TeamCompletion(string requestId, TeamTaskEditScope scope, TeamCompletionOperation operation, JsonObject source, string completedAt, string inputZone,
        string seriesId, string seriesGeneration, string seriesProject, string nextGeneration, JsonObject? proposed, string? related)
    {
        RequestId = requestId.ToLowerInvariant(); Scope = scope; Operation = operation; Source = source.Clone(); CompletedAt = completedAt; InputZone = inputZone;
        SeriesId = seriesId; SeriesGeneration = seriesGeneration; SeriesProject = seriesProject; NextGeneration = nextGeneration;
        Proposed = proposed?.Clone(); Related = related?.ToLowerInvariant();
    }

    static bool Flag(JsonNode? n, bool value) => n is JsonValue v && v.GetValueKind() == (value ? JsonValueKind.True : JsonValueKind.False);
    static bool IsBool(JsonNode? n) => n is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False;
    static bool Whole(double v, double min, double max) => double.IsFinite(v) && v >= min && v <= max && Math.Floor(v) == v;

    // ------------------------------------------------------------------ building

    /// <summary>Builds the completion of an open task, with its successor when it repeats (the Mac's <c>TeamCompletion.complete</c>).</summary>
    public static TeamCompletion Complete(JsonObject task, IReadOnlyList<JsonObject> tasks, TeamTaskEditScope scope, DateTimeOffset at, string zone, string? id = null, string? redoOf = null)
    {
        var requestId = (id ?? Rec.NewId()).ToLowerInvariant();
        if (Row.Completed(task) || Civil.Zone(zone) is not { } tz) throw Invalid;
        if (Row.FlagOf(task["is_recurring"]) && (!Recurrence.Valid(Row.ObjectOf(task["recurrence_pattern"])) || Civil.Parse(task.StrOr("due_date")) is null)) throw Conflict;
        var ordinary = TaskCompletion.Complete(task, [], at, tz, scope.Account);
        if (ordinary.Count == 0) throw Invalid;
        var nextGeneration = ordinary.Count > 1 ? ordinary[1].Fields.StrOr("task_generation") : Rec.NewId();
        JsonObject? proposed = null;
        if (ordinary.Count > 1)
        {
            var next = ordinary[1].Fields.Clone();
            var metadata = Row.ObjectOf(next["source_metadata"]);
            metadata["taskfold_recurrence_v1"] = new JsonObject { ["action_id"] = requestId };
            next["source_metadata"] = metadata;
            next.Remove("subtasks");
            proposed = next;
        }
        var parentId = task.StrOr("recurrence_parent_id");
        var series = proposed is null ? task.Id() : parentId.Length == 0 ? task.Id() : parentId;
        var parent = series == task.Id() ? task : tasks.FirstOrDefault(t => t.Id() == series);
        if (parent is null || !TeamValue.IsId(parent.Str("task_generation")) || !TeamValue.IsId(parent.Str("project_id"))) throw Invalid;
        var value = new TeamCompletion(requestId, scope, TeamCompletionOperation.Complete, task, Wire.Instant(at), zone, series, parent.StrOr("task_generation"),
            parent.StrOr("project_id"), nextGeneration, proposed, redoOf);
        value.Body();
        return value;
    }

    // ------------------------------------------------------------------ persistence

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["id"] = RequestId, ["scope"] = Scope.ToJson(), ["operation"] = Operation.Wire(), ["source"] = Source.Clone(), ["completedAt"] = CompletedAt, ["inputZone"] = InputZone,
            ["seriesID"] = SeriesId, ["seriesGeneration"] = SeriesGeneration, ["seriesProject"] = SeriesProject, ["nextGeneration"] = NextGeneration,
        };
        if (Proposed is not null) o["proposed"] = Proposed.Clone();
        if (Related is not null) o["related"] = Related;
        return o;
    }

    /// <summary>Reads a saved command, or null when it is not one. Validation happens in <see cref="Body"/>.</summary>
    public static TeamCompletion? FromJson(JsonObject? o)
    {
        if (o is null || TeamTaskEditScope.FromJson(o.Obj("scope")) is not { } scope || o.Obj("source") is not { } source) return null;
        var op = o.Str("operation") switch { "complete" => TeamCompletionOperation.Complete, "undo" => TeamCompletionOperation.Undo, _ => (TeamCompletionOperation?)null };
        if (op is null || o.Str("id") is not { } id || o.Str("completedAt") is not { } at || o.Str("inputZone") is not { } zone || o.Str("seriesID") is not { } series
            || o.Str("seriesGeneration") is not { } sg || o.Str("seriesProject") is not { } sp || o.Str("nextGeneration") is not { } ng) return null;
        return new TeamCompletion(id, scope, op.Value, source, at, zone, series, sg, sp, ng, o.Obj("proposed"), o.Str("related"));
    }

    public bool SameAs(TeamCompletion other) => Rec.Text(ToJson()) == Rec.Text(other.ToJson());

    // ------------------------------------------------------------------ body

    /// <summary>The body of <c>taskfold_complete_team_task</c> (inside <c>{_action,_body}</c>); throws <see cref="Invalid"/> for any inconsistency.</summary>
    public JsonObject Body()
    {
        string?[] ids = [Scope.Account, Scope.Team, Scope.Project, Source.Id(), Source.Str("user_id"), Source.Str("task_generation"), SeriesId, SeriesGeneration, SeriesProject, NextGeneration, RequestId];
        if (!ids.All(TeamValue.IsId) || Scope.RestoreRequest is not null || Source.Str("project_id") != Scope.Project || !Flag(Source["completed"], false)
            || Source.Double("completion_version") is not { } v || !double.IsFinite(v) || v < 0 || v >= MaxRevision || Math.Floor(v) != v
            || Civil.Zone(InputZone) is null || Wire.ParseInstant(CompletedAt) is null || (Operation == TeamCompletionOperation.Undo && Related is null)) throw Invalid;
        if (Proposed is not null)
        {
            var owner = Operation == TeamCompletionOperation.Complete ? RequestId : Related!;
            if (!TeamValue.IsId(Proposed.Id()) || Proposed.Str("task_generation") != NextGeneration || Proposed.Str("project_id") != Scope.Project || Proposed.Str("user_id") != Scope.Account
                || Proposed.Str("recurrence_parent_id") != SeriesId || !Flag(Proposed["completed"], false) || Proposed.Double("completion_version") != 0
                || Proposed.Obj("source_metadata")?.Obj("taskfold_recurrence_v1")?.Str("action_id") != owner || Proposed.ContainsKey("subtasks")) throw Invalid;
        }
        var record = Source.Clone(); record.Remove("subtasks");
        var body = new JsonObject
        {
            ["team_id"] = Scope.Team, ["project_id"] = Scope.Project, ["task_id"] = Source.Id(), ["task_generation"] = Source["task_generation"]?.DeepClone(),
            ["request_id"] = RequestId, ["record"] = record, ["completed_at"] = CompletedAt, ["input_zone"] = InputZone, ["next_generation"] = NextGeneration,
            ["planned_next_id"] = Proposed?.Id(), ["series_id"] = SeriesId, ["series_generation"] = SeriesGeneration, ["series_project_id"] = SeriesProject,
        };
        if (Related is not null) body[Operation == TeamCompletionOperation.Undo ? "undoes" : "redo_of"] = Related;
        if (Encoding.UTF8.GetByteCount(Rec.Text(body)) > MaximumBody) throw Invalid;
        return body;
    }

    /// <summary>The <c>{_action,_body}</c> envelope sent to every completion function.</summary>
    public JsonObject Envelope() => TeamRpc.Action(Operation.Wire(), Body());

    // ------------------------------------------------------------------ history

    /// <summary>The command that reverses this one: a fresh request that references this one (the Mac's <c>inverse</c>).</summary>
    public TeamCompletion Inverse(string? requestId = null)
    {
        Body();
        return new TeamCompletion(requestId ?? Rec.NewId(), Scope, Operation == TeamCompletionOperation.Complete ? TeamCompletionOperation.Undo : TeamCompletionOperation.Complete,
            Source, CompletedAt, InputZone, SeriesId, SeriesGeneration, SeriesProject, NextGeneration, Proposed, RequestId);
    }

    /// <summary>The same command under a fresh request id (a new action in history, never a transport retry).</summary>
    public TeamCompletion WithNewRequest() => new(Rec.NewId(), Scope, Operation, Source, CompletedAt, InputZone, SeriesId, SeriesGeneration, SeriesProject, NextGeneration, Proposed, Related);

    /// <summary>The action a history step performs now (the Mac's <c>historyAction</c>): a redo needs the current source revision and a fresh generation.</summary>
    public TeamCompletion HistoryAction(IReadOnlyList<JsonObject> tasks)
    {
        if (Operation == TeamCompletionOperation.Complete && tasks.FirstOrDefault(t => t.Id() == Source.Id()) is { } task
            && Rec.Same(task["task_generation"], Source["task_generation"]) && task.Str("project_id") == Scope.Project && Wire.ParseInstant(CompletedAt) is { } clock)
        {
            try { return Complete(task, tasks, Scope, clock, InputZone, redoOf: Related); } catch (BackendException) { }
        }
        if (Operation == TeamCompletionOperation.Undo) return WithNewRequest();
        return this;
    }

    // ------------------------------------------------------------------ local projection

    /// <summary>Two rows that differ only in spelling (timestamps, "09:00" versus "09:00:00", nulls versus absent) are the same.</summary>
    public static bool SameLocal(JsonObject a, JsonObject b)
    {
        static Dictionary<string, JsonNode?> Normal(JsonObject row)
        {
            var fields = new Dictionary<string, JsonNode?>();
            foreach (var (k, v) in row) if (v is not null) fields[k] = v;
            foreach (var key in new[] { "created_at", "completed_at", "scheduled_at" })
                if (fields.TryGetValue(key, out var n) && n is JsonValue jv && jv.TryGetValue<string>(out var s) && Wire.ParseInstant(s) is { } t) fields[key] = Row.Num(t.ToUnixTimeMilliseconds() / 1000.0);
            if (fields.TryGetValue("due_time", out var d) && d is JsonValue dv && dv.TryGetValue<string>(out var clock) && clock.Length == 8 && clock.EndsWith(":00", StringComparison.Ordinal)) fields["due_time"] = clock[..5];
            return fields;
        }
        var x = Normal(a); var y = Normal(b);
        return x.Count == y.Count && x.All(p => y.TryGetValue(p.Key, out var o) && Row.Eq(p.Value, o));
    }

    JsonObject Fields() => new() { ["completed"] = Operation == TeamCompletionOperation.Complete, ["completed_at"] = Operation == TeamCompletionOperation.Complete ? CompletedAt : null };

    /// <summary>The row this command expects to find locally after its own optimistic projection (including an Undo's second revision step).</summary>
    JsonObject Expected()
    {
        var expected = CompletionRevision.Applying(Fields(), Source);
        if (Operation == TeamCompletionOperation.Undo) expected["completion_version"] = Row.IntegerOf(Source["completion_version"]) + 2;
        return expected;
    }

    /// <summary>
    /// Projects the command onto the local rows (source and successor together). Returns false and changes nothing when the source moved on.
    /// The caller keeps its queue; this only edits <paramref name="snapshot"/>'s <c>tasks</c> table.
    /// </summary>
    public bool Apply(Snapshot snapshot)
    {
        try { Body(); } catch (BackendException) { return false; }
        if (!snapshot.RowsOf("projects").Any(p => p.Id() == Scope.Project)) return false;
        var rows = snapshot.RowsOf("tasks").ToList();
        var index = rows.FindIndex(r => r.Id() == Source.Id());
        if (index < 0) return false;
        var current = rows[index];
        var undo = Operation == TeamCompletionOperation.Undo;
        if (!Rec.Same(current["task_generation"], Source["task_generation"]) || current.Str("project_id") != Scope.Project || Row.Completed(current) != undo
            || Row.IntegerOf(current["completion_version"]) != Row.IntegerOf(Source["completion_version"]) + (undo ? 1 : 0)) return false;
        rows[index] = CompletionRevision.Applying(Fields(), current);
        if (Proposed is not null)
        {
            if (!undo)
            {
                if (!rows.Any(r => r.Id() == Proposed.Id() || (r.StrOr("recurrence_parent_id") == SeriesId && Rec.Same(r["due_date"], Proposed["due_date"])))) rows.Add(Proposed.Clone());
            }
            else if (rows.FirstOrDefault(r => r.Id() == Proposed.Id()) is { } row && SameLocal(row, Proposed))
                rows.RemoveAll(r => r.Id() == Proposed.Id() && Rec.Same(r["task_generation"], Proposed["task_generation"]));
        }
        snapshot.Tables["tasks"] = rows;
        return true;
    }

    // ------------------------------------------------------------------ receipt

    static bool Present(JsonObject o, string key, JsonNode? expected) => o.ContainsKey(key) && Rec.Same(o[key], expected);

    /// <summary>Confirms an answer is for exactly this command (the Mac's <c>receipt(_:for:)</c>).</summary>
    public TeamCompletionReceipt Receipt(JsonObject reply)
    {
        var request = Body();
        foreach (var key in new[] { "team_id", "project_id", "task_id", "task_generation", "request_id", "series_id", "series_generation", "series_project_id" })
            if (!Present(reply, key, request[key])) throw Invalid;
        if (reply.Long("protocol") != 1 || reply.Str("account") != Scope.Account || reply.Str("operation") != Operation.Wire()
            || !Present(reply, "related_request", Related is null ? null : JsonValue.Create(Related)) || !Present(reply, "planned_next_id", request["planned_next_id"])
            || !IsBool(reply["replayed"]) || !IsBool(reply["created_successor"]) || !IsBool(reply["removed_successor"])
            || reply.Double("source_revision") is not { } rev || !Whole(rev, 1, MaxRevision)) throw Invalid;
        var replayed = reply.Bool("replayed"); var created = reply.Bool("created_successor"); var removed = reply.Bool("removed_successor");
        if (removed && !(created && Operation == TeamCompletionOperation.Undo)) throw Invalid;
        var nextId = TeamValue.OptionalId(reply["successor_id"]); var nextGen = TeamValue.OptionalId(reply["successor_generation"]);
        if (!(Proposed is not null || (nextId is null && nextGen is null && !created && !removed)) || (nextGen is not null && nextId is null)
            || (created && !(nextId == Proposed?.Id() && nextGen == NextGeneration))) throw Invalid;
        var task = ReplyRow(reply, "task", Source.Id(), Source.Str("task_generation"), Scope.Project, true);
        var successor = ReplyRow(reply, "successor", nextId, nextGen, Scope.Project, true);
        if (!(task is not null || replayed) || (Operation == TeamCompletionOperation.Complete && created && !replayed && successor is null)) throw Invalid;
        return new TeamCompletionReceipt(reply, task, successor, created, removed);
    }

    static JsonObject? ReplyRow(JsonObject reply, string key, string? id, string? generation, string project, bool maxInclusive)
    {
        if (!reply.ContainsKey(key)) throw Invalid;
        if (reply[key] is null) return null;
        if (id is null || reply[key] is not JsonObject f || f.Str("id") != id || f.Str("project_id") != project || !TeamValue.IsId(f.Str("task_generation"))
            || (generation is not null && f.Str("task_generation") != generation) || !TeamValue.IsId(f.Str("user_id")) || f.Str("title") is null || !IsBool(f["completed"])
            || f.Double("completion_version") is not { } v || !Whole(v, 0, MaxRevision)) throw Invalid;
        return f.Clone();
    }

    internal static JsonObject? Row_(JsonObject reply, string key, string? id, string? generation, string project) => ReplyRow(reply, key, id, generation, project, true);

    /// <summary>
    /// Installs a confirmed receipt into the local rows (the tasks-only part of the Mac's <c>acknowledge</c>): the source and successor take the
    /// server rows; an untouched provisional successor the server did not adopt is dropped. Returns null when a local row has moved on (the
    /// command must then stay saved). The caller still checks its queue for later edits of these rows.
    /// </summary>
    public List<JsonObject>? Acknowledged(IReadOnlyList<JsonObject> tasks, JsonObject reply)
    {
        TeamCompletionReceipt receipt;
        try { receipt = Receipt(reply); } catch (BackendException) { return null; }
        var rows = tasks.ToList();
        if (Proposed is not null && rows.FirstOrDefault(r => r.Id() == Proposed.Id()) is { } local && Rec.Same(local["task_generation"], Proposed["task_generation"])
            && (receipt.Successor?.Id() != local.Id() || !Rec.Same(receipt.Successor?["task_generation"], local["task_generation"])))
        {
            if (!SameLocal(local, Proposed)) return null;
            rows.RemoveAll(r => r.Id() == local.Id() && Rec.Same(r["task_generation"], local["task_generation"]));
        }
        if (receipt.Task is null && rows.FirstOrDefault(r => r.Id() == Source.Id()) is { } mine && Rec.Same(mine["task_generation"], Source["task_generation"]))
        {
            if (!SameLocal(mine, Expected())) return null;
            rows.RemoveAll(r => r.Id() == Source.Id() && Rec.Same(r["task_generation"], Source["task_generation"]));
        }
        foreach (var row in new[] { receipt.Task, receipt.Successor }.Where(r => r is not null).Select(r => r!))
        {
            var i = rows.FindIndex(r => r.Id() == row.Id());
            if (i >= 0) { if (!Rec.Same(rows[i]["task_generation"], row["task_generation"])) return null; rows[i] = row.Clone(); }
            else rows.Add(row.Clone());
        }
        return rows;
    }

    // ------------------------------------------------------------------ review

    /// <summary>What the service says about a command whose answer was lost (the Mac's <c>TeamCompletion.Review</c>). A read, never permission to drop it.</summary>
    public sealed class ReviewResult
    {
        public TeamCompletion Command { get; }
        public TeamProjectRole Role { get; }
        public JsonObject? Task { get; }
        public JsonObject? Series { get; }
        public JsonObject? Successor { get; }
        public JsonObject? Recorded { get; }
        public bool IsRecorded => Recorded is not null;
        public bool IsCancelled { get; }
        public bool CanEditCurrent { get; }
        public bool CanEditSeries { get; }
        public JsonObject Response { get; }

        public ReviewResult(JsonObject reply, TeamCompletion command)
        {
            var body = command.Body();
            foreach (var key in new[] { "can_edit_current", "can_edit_series" })
                if (reply.ContainsKey(key) && !IsBool(reply[key])) throw Invalid;
            foreach (var key in new[] { "team_id", "project_id", "task_id", "task_generation", "request_id", "series_id", "series_generation", "series_project_id", "planned_next_id" })
                if (!Present(reply, key, body[key])) throw Invalid;
            var role = TeamCompletionRoles.Parse(reply.Str("project_role"));
            var state = reply.Str("state");
            if (reply.Long("review_protocol") != 1 || reply.Str("account") != command.Scope.Account || reply.Str("operation") != command.Operation.Wire()
                || role is null || state is not ("recorded" or "unrecorded" or "cancelled")) throw Invalid;
            Task = ReplyRow(reply, "task", command.Source.Id(), command.Source.Str("task_generation"), command.Scope.Project, true);
            Series = ReplyRow(reply, "series", command.SeriesId, command.SeriesGeneration, command.SeriesProject, true);
            if (state == "recorded")
            {
                if (reply["receipt"] is not JsonObject receipt || !receipt.Bool("replayed")) throw Invalid;
                var parsed = command.Receipt(receipt);
                if (!Rec.Same(receipt["task"], reply["task"]) || !Rec.Same(receipt["successor"], reply["successor"])) throw Invalid;
                Recorded = receipt.Clone(); Successor = parsed.Successor;
            }
            else
            {
                if (!reply.ContainsKey("receipt") || reply["receipt"] is not null) throw Invalid;
                Successor = ReplyRow(reply, "successor", command.Proposed?.Id(), null, command.Scope.Project, true);
            }
            Command = command; Role = role.Value; Response = reply.Clone(); IsCancelled = state == "cancelled";
            CanEditCurrent = reply.Bool("can_edit_current"); CanEditSeries = reply.Bool("can_edit_series");
        }

        /// <summary>Whether the local rows allow asking the service to cancel (a preflight; the service must still return a durable cancellation).</summary>
        public bool CanRequestCancellation(IReadOnlyList<JsonObject> tasks) => !IsRecorded && CancellationProjection(tasks) is not null;

        /// <summary>The rows after a confirmed cancellation: the synced rows replace the optimistic ones. Null unless cancelled.</summary>
        public List<JsonObject>? Cancelling(IReadOnlyList<JsonObject> tasks) => IsCancelled ? CancellationProjection(tasks) : null;

        List<JsonObject>? CancellationProjection(IReadOnlyList<JsonObject> tasks)
        {
            var command = Command;
            if (IsRecorded || command.Proposed?.Id() == command.Source.Id()) return null;
            var rows = tasks.ToList();
            if (rows.FirstOrDefault(r => r.Id() == command.Source.Id()) is { } local)
            {
                if (!Rec.Same(local["task_generation"], command.Source["task_generation"])) return null;
                if (!SameLocal(local, command.Expected()) && !SameLocal(local, command.Source)) return null;
            }
            if (command.Proposed is { } proposed && rows.FirstOrDefault(r => r.Id() == proposed.Id()) is { } mine)
            {
                if (Rec.Same(mine["task_generation"], proposed["task_generation"])) { if (!SameLocal(mine, proposed)) return null; }
                else if (!Rec.Same(mine["task_generation"], Successor?["task_generation"])) return null;
                rows.RemoveAll(r => r.Id() == proposed.Id());
            }
            rows.RemoveAll(r => r.Id() == command.Source.Id());
            if (Task is not null) rows.Add(Task.Clone());
            if (Successor is not null) { rows.RemoveAll(r => r.Id() == Successor.Id()); rows.Add(Successor.Clone()); }
            return rows;
        }

        /// <summary>The fresh action offered after a cancelled completion, frozen against the reviewed rows, or null when none applies.</summary>
        public TeamCompletionRebase? RebaseAction(string? id = null)
        {
            var command = Command;
            if (!CanEditCurrent || Role == TeamProjectRole.Viewer || IsRecorded || Task is null) return null;
            id = (id ?? Rec.NewId()).ToLowerInvariant();
            if (id == command.RequestId || Row.IntegerOf(Task["completion_version"]) >= MaxRevision) return null;
            if (command.Operation == TeamCompletionOperation.Complete)
            {
                if (Row.Completed(Task) || Wire.ParseInstant(command.CompletedAt) is not { } clock) return null;
                try
                {
                    var action = Complete(Task, new[] { Task, Series }.Where(r => r is not null).Select(r => r!).ToList(), command.Scope, clock, command.InputZone, id);
                    return action.SeriesId == Task.Id() || CanEditSeries ? new TeamCompletionRebase(action, null) : null;
                }
                catch (BackendException) { return null; }
            }
            if (!Row.Completed(Task)) return null;
            var fields = new JsonObject { ["completed"] = false, ["completed_at"] = null };
            var scope = new TeamTaskEditScope(command.Scope.Account, command.Scope.Origin, command.Scope.Team, command.Scope.Project);
            var intent = new Mutation { Id = id, Table = "tasks", RecordId = Task.Id(), Method = Mutation.Patch, Fields = fields, Baseline = CompletionRevision.EditBaseline(fields, Task) };
            scope.Attach(intent);
            try { return new TeamCompletionRebase(null, scope.Capturing(intent, Task)); } catch (BackendException) { return null; }
        }
    }
}

/// <summary>A fresh action after a cancelled completion: a new completion, or (for a cancelled Undo) an explicit reopen.</summary>
public sealed record TeamCompletionRebase(TeamCompletion? Completion, Mutation? Reopen);

public static class TeamCompletionRoles
{
    public static TeamProjectRole? Parse(string? wire) => wire switch
    {
        "manager" => TeamProjectRole.Manager, "editor" => TeamProjectRole.Editor, "viewer" => TeamProjectRole.Viewer, _ => null,
    };
}

/// <summary>The per-function error mapping the Mac's request layer applies to the completion functions.</summary>
public static class TeamCompletionErrors
{
    /// <summary>Errors of <c>taskfold_complete_team_task</c>: sign-in and transport stay as they are, an unstructured gateway failure is "unconfirmed", everything else is the saved-completion conflict.</summary>
    public static Exception ForSend(BackendException e)
    {
        if (e.Kind == BackendErrorKind.AuthRequired) return e;
        if (e.StatusCode is null) return e.Kind == BackendErrorKind.InvalidRequest ? TeamCompletion.Invalid : e;
        if ((e.StatusCode is 408 or 429 || e.StatusCode >= 500) && string.IsNullOrEmpty(e.Code)) return new BackendException(BackendErrorKind.Unconfirmed, TeamCompletion.UnconfirmedMessage);
        return TeamCompletion.Conflict;
    }

    /// <summary>Errors of the review and cancel functions (and the batch functions): 28000 is sign-in, PT409/P0001 a conflict, PT404/42501 lost access, anything else invalid.</summary>
    public static Exception ForReview(BackendException e, BackendException conflict)
    {
        if (e.Kind == BackendErrorKind.AuthRequired || e.Code == "28000") return e;
        if (e.StatusCode is null) return e.Kind == BackendErrorKind.InvalidRequest ? TeamTaskEditScope.Invalid : e;
        if (e.Code is "PT409" or "P0001" || e.Kind == BackendErrorKind.Conflict) return conflict;
        if (e.Code is "PT404" or "42501") return new BackendException(BackendErrorKind.Rejected, TeamCompletion.AccessMessage, e.StatusCode, e.Code);
        return TeamTaskEditScope.Invalid;
    }

    /// <summary>Busy codes of the batch functions (deadlock, lock not available, statement timeout).</summary>
    public const string BusyMessage = "This selection is busy syncing. Your saved changes remain on this device. Try again shortly.";
    public static bool IsBusy(BackendException e) => e.Code is "40P01" or "55P03" or "57014";
}

/// <summary>The network seam for single-task team completion. Views, previews and tests use a fake.</summary>
public interface ITeamCompletionService
{
    /// <summary>Sends a complete or undo command and returns the confirmed receipt.</summary>
    Task<TeamCompletionReceipt> SendAsync(TeamCompletion command, CancellationToken ct = default);
    /// <summary>Reads what the service recorded for a command whose answer was lost.</summary>
    Task<TeamCompletion.ReviewResult> ReviewAsync(TeamCompletion command, CancellationToken ct = default);
    /// <summary>Asks the service to cancel an unrecorded command; the answer is cancelled or recorded.</summary>
    Task<TeamCompletion.ReviewResult> CancelAsync(TeamCompletion command, CancellationToken ct = default);
}

/// <summary>The hosted implementation: <c>taskfold_complete_team_task</c>, <c>taskfold_review_team_completion</c>, <c>taskfold_cancel_team_completion</c>.</summary>
public sealed class TeamCompletionClient(Backend backend) : ITeamCompletionService
{
    public const string SendFunction = "taskfold_complete_team_task", ReviewFunction = "taskfold_review_team_completion", CancelFunction = "taskfold_cancel_team_completion";
    public const int SendLimit = 512_000, ReviewLimit = 1_000_000;

    string Bound(TeamCompletion command)
    {
        if (!TeamFeatureFlags.Current.TeamsEnabled) throw new TeamWorkspaceUnavailable();
        var account = backend.Session?.User.Id;
        if (account is null || !string.Equals(account, command.Scope.Account, StringComparison.OrdinalIgnoreCase) || command.Scope.Origin != TeamRpc.Origin(backend))
            throw new OperationCanceledException("The account changed.");
        return account;
    }

    public async Task<TeamCompletionReceipt> SendAsync(TeamCompletion command, CancellationToken ct = default)
    {
        var account = Bound(command);
        JsonObject reply;
        try { reply = await TeamRpc.CallAsync(backend, SendFunction, command.Envelope(), account, SendLimit, ct).ConfigureAwait(false); }
        catch (BackendException e) { throw TeamCompletionErrors.ForSend(e); }
        return command.Receipt(reply);
    }

    public async Task<TeamCompletion.ReviewResult> ReviewAsync(TeamCompletion command, CancellationToken ct = default)
    {
        var account = Bound(command);
        try { return new TeamCompletion.ReviewResult(await TeamRpc.CallAsync(backend, ReviewFunction, command.Envelope(), account, ReviewLimit, ct).ConfigureAwait(false), command); }
        catch (BackendException e) { throw TeamCompletionErrors.ForReview(e, TeamTaskEditScope.Conflict); }
    }

    public async Task<TeamCompletion.ReviewResult> CancelAsync(TeamCompletion command, CancellationToken ct = default)
    {
        var account = Bound(command);
        TeamCompletion.ReviewResult result;
        try { result = new TeamCompletion.ReviewResult(await TeamRpc.CallAsync(backend, CancelFunction, command.Envelope(), account, ReviewLimit, ct).ConfigureAwait(false), command); }
        catch (BackendException e) { throw TeamCompletionErrors.ForReview(e, TeamTaskEditScope.Conflict); }
        if (!result.IsCancelled && !result.IsRecorded) throw TeamCompletion.Invalid;
        return result;
    }
}
