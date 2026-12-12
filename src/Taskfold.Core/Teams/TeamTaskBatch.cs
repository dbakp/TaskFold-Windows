using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The batch operations of the hosted functions (the Mac's <c>TeamTaskBatch.Operation</c>).</summary>
public enum TeamBatchOperation { Delete, Restore, Edit, Complete, UndoComplete }

public static class TeamBatchOperations
{
    public static string Wire(this TeamBatchOperation op) => op switch
    {
        TeamBatchOperation.Delete => "delete", TeamBatchOperation.Restore => "restore", TeamBatchOperation.Edit => "edit",
        TeamBatchOperation.Complete => "complete", _ => "undo_complete",
    };

    public static TeamBatchOperation? Parse(string? wire) => wire switch
    {
        "delete" => TeamBatchOperation.Delete, "restore" => TeamBatchOperation.Restore, "edit" => TeamBatchOperation.Edit,
        "complete" => TeamBatchOperation.Complete, "undo_complete" => TeamBatchOperation.UndoComplete, _ => null,
    };
}

/// <summary>One shared task chosen for a batch, with the scope captured when the selection was opened (the Mac keeps this in <c>TeamTaskEditorDraft</c>).</summary>
public sealed record TeamBatchMember(JsonObject Source, TeamTaskEditScope Scope);

/// <summary>
/// One durable intent and one RPC cover the whole selection: delete, restore, edit (planning, labels, assignment) or complete (the Mac's
/// <c>TeamTaskBatch</c>). Member requests stay frozen inside the envelope; a transport retry never rebuilds the group. Non-completion members
/// are scoped <see cref="Mutation"/>s (the same shape the single-task team edit and lifecycle bodies use); completion members are
/// <see cref="TeamCompletion"/> commands. Persist with <see cref="ToJson"/> and <see cref="FromJson"/>.
/// </summary>
public sealed class TeamTaskBatch
{
    public const string ConflictMessage = "This selection changed. Your saved changes remain on this device. Review the selected tasks before trying again.";
    public const string InvalidMessage = "This selection needs review. Your saved changes remain on this device.";
    public const string TooLargeMessage = "This selection is too large. Choose fewer tasks.";
    public const string ReviewInvalidMessage = "The selection’s sync status could not be verified. Your saved tasks and changes are kept. Check again to continue.";
    public const string StaleMessage = "These tasks or their repeat occurrences changed. Close this review and select them again. Nothing was completed.";
    public const string SelectionRangeMessage = "Choose between 2 and 100 tasks from one shared team. Nothing has been removed.";
    public const int MaximumBody = 1_500_000, MaximumReceipt = 4_300_000, MaximumReview = 8_500_000;

    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);
    public static BackendException Conflict => new(BackendErrorKind.Conflict, ConflictMessage, code: "PT409", serverMessage: ConflictMessage);
    public static BackendException ReviewInvalid => new(BackendErrorKind.InvalidRequest, ReviewInvalidMessage);

    /// <summary>The columns a planning, labels or assignment batch may change.</summary>
    public static readonly IReadOnlySet<string> PlanningFields = new HashSet<string> { "priority", "due_date", "due_time", "time_zone", "scheduled_at", "deadline_date", "duration_minutes", "assigned_to", "labels" };

    public string RequestId { get; }
    public string Account { get; }
    public string Origin { get; }
    public string Team { get; }
    public TeamBatchOperation Operation { get; }
    /// <summary>The batch this one restores (Restore) or whose completion it relates to (UndoComplete, redo).</summary>
    public string? Restores { get; }
    public IReadOnlyList<Mutation> Items { get; }
    public IReadOnlyList<TeamCompletion> Completions { get; }

    public bool IsCompletion => Operation is TeamBatchOperation.Complete or TeamBatchOperation.UndoComplete;
    public TeamCompletionOperation? CompletionOperation => Operation switch { TeamBatchOperation.Complete => TeamCompletionOperation.Complete, TeamBatchOperation.UndoComplete => TeamCompletionOperation.Undo, _ => null };
    public int Count => IsCompletion ? Completions.Count : Items.Count;

    public TeamTaskBatch(string requestId, string account, string origin, string team, TeamBatchOperation operation, string? restores, IEnumerable<Mutation>? items = null, IEnumerable<TeamCompletion>? completions = null)
    {
        RequestId = requestId.ToLowerInvariant(); Account = account; Origin = origin; Team = team; Operation = operation; Restores = restores?.ToLowerInvariant();
        Items = (items ?? []).Select(m => m.Copy()).ToList(); Completions = completions?.ToList() ?? [];
    }

    // ------------------------------------------------------------------ persistence

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["id"] = RequestId, ["account"] = Account, ["origin"] = Origin, ["team"] = Team, ["operation"] = Operation.Wire() };
        if (Restores is not null) o["restores"] = Restores;
        var items = new JsonArray(); foreach (var m in Items) items.Add(m.ToJson()); o["items"] = items;
        var completions = new JsonArray(); foreach (var c in Completions) completions.Add(c.ToJson()); o["completions"] = completions;
        return o;
    }

    public static TeamTaskBatch? FromJson(JsonObject? o)
    {
        if (o is null || o.Str("id") is not { } id || o.Str("account") is not { } a || o.Str("origin") is not { } og || o.Str("team") is not { } t || TeamBatchOperations.Parse(o.Str("operation")) is not { } op) return null;
        var completions = new List<TeamCompletion>();
        foreach (var c in o.Arr("completions")?.OfType<JsonObject>() ?? []) { if (TeamCompletion.FromJson(c) is { } value) completions.Add(value); else return null; }
        return new TeamTaskBatch(id, a, og, t, op, o.Str("restores"), (o.Arr("items") ?? []).OfType<JsonObject>().Select(Mutation.FromJson), completions);
    }

    public bool SameAs(TeamTaskBatch other) => Rec.Text(ToJson()) == Rec.Text(other.ToJson());

    // ------------------------------------------------------------------ planning helpers

    /// <summary>The fields a date choice writes (the Mac's <c>dateFields</c>): all four cleared for no date; already-correct members still take part in the review.</summary>
    public static JsonObject DateFields(JsonObject task, string? day, TimeZoneInfo zone)
    {
        if (day is null) return new JsonObject { ["due_date"] = null, ["due_time"] = null, ["time_zone"] = null, ["scheduled_at"] = null };
        if (Civil.Parse(day) is null) return new JsonObject();
        var fields = TaskPlanner.DayFields(task, day, zone);
        return fields.Count == 0 ? new JsonObject { ["due_date"] = day } : fields;
    }

    // ------------------------------------------------------------------ body

    static string? ScopeCheck(TeamTaskEditScope? scope, string account, string origin, string team) => scope is not null && scope.Account == account && scope.Origin == origin && scope.Team == team ? "" : null;

    /// <summary>The body of the batch function (inside its envelope); throws <see cref="Invalid"/> or the size message for anything inconsistent.</summary>
    public JsonObject Body()
    {
        if (!new[] { Account, Team, RequestId }.All(TeamValue.IsId) || !(Count is >= 1 and <= 100)
            || (IsCompletion ? (Items.Count != 0 || (Operation == TeamBatchOperation.UndoComplete && Restores is null)) : (Completions.Count != 0 || (Operation == TeamBatchOperation.Restore) != (Restores is not null)))) throw Invalid;
        var ids = IsCompletion ? Completions.Select(c => c.Source.Id()).ToList() : Items.Select(i => i.RecordId).ToList();
        var nonces = IsCompletion ? Completions.Select(c => c.RequestId).ToList() : Items.Select(i => i.Id.ToLowerInvariant()).ToList();
        if (!ids.SequenceEqual(ids.Order(StringComparer.Ordinal)) || ids.Distinct().Count() != ids.Count || nonces.Distinct().Count() != nonces.Count
            || nonces.Contains(RequestId) || Restores == RequestId || (Restores is not null && nonces.Contains(Restores))) throw Invalid;
        var values = new JsonArray();
        if (IsCompletion)
        {
            var action = CompletionOperation!.Value;
            foreach (var c in Completions)
            {
                if (c.Operation != action || c.Scope.Account != Account || c.Scope.Origin != Origin || c.Scope.Team != Team || (c.Related is not null) != (Restores is not null)) throw Invalid;
                values.Add(c.Body());
            }
        }
        else
            foreach (var item in Items)
            {
                var scope = TeamTaskEditScope.Of(item);
                if (ScopeCheck(scope, Account, Origin, Team) is null) throw Invalid;
                if (Operation == TeamBatchOperation.Edit)
                {
                    // Absent nullable planning values mean null in saved task rows: normalize only the check, keep the frozen row as it is.
                    var checkedItem = item.Copy();
                    if (checkedItem.Baseline is { } b) foreach (var key in item.Fields.Select(f => f.Key)) if (!b.ContainsKey(key)) b[key] = null;
                    var edit = scope!.Body(checkedItem);
                    if (item.Baseline is not { } record || record.Id() != item.RecordId || item.Fields.Any(f => !PlanningFields.Contains(f.Key))) throw Invalid;
                    edit.Remove("base"); edit["record"] = record.Clone();
                    values.Add(edit);
                    continue;
                }
                if (scope!.LifecycleAction(item) != Operation.Wire()) throw Invalid;
                values.Add(scope.LifecycleBody(item));
            }
        var body = new JsonObject { ["team_id"] = Team, ["request_id"] = RequestId, ["items"] = values };
        if (Restores is not null) body[IsCompletion ? "related_request" : "restores"] = Restores;
        if (Encoding.UTF8.GetByteCount(Rec.Text(body)) > MaximumBody) throw new BackendException(BackendErrorKind.InvalidRequest, TooLargeMessage);
        return body;
    }

    /// <summary>The envelope: <c>{_action,_body}</c> for completion batches, <c>{_operation,_body}</c> otherwise.</summary>
    public JsonObject Envelope() => IsCompletion ? TeamRpc.Action(CompletionOperation!.Value.Wire(), Body()) : TeamRpc.Operation(Operation.Wire(), Body());

    /// <summary>The hosted function that takes this batch.</summary>
    public string Function => IsCompletion ? TeamTaskBatchClient.CompleteFunction : TeamTaskBatchClient.BatchFunction;

    // ------------------------------------------------------------------ answers

    /// <summary>Confirms the answer is the whole selection exactly as sent (the Mac's <c>confirm</c>). A completion batch returns its member receipts.</summary>
    public IReadOnlyList<TeamCompletionReceipt> Confirm(JsonObject reply)
    {
        var request = Body();
        if (IsCompletion) return CompletionReceipts(reply);
        var items = request["items"]!.AsArray().OfType<JsonObject>().ToList();
        if (items.Any(i => i.ContainsKey("task_type_lifecycle_protocol")) && reply.Long("task_type_lifecycle_protocol") != 1) throw Invalid;
        var expected = new JsonArray();
        foreach (var row in items)
            expected.Add(new JsonObject { ["task_id"] = row["task_id"]?.DeepClone(), ["project_id"] = row["project_id"]?.DeepClone(), ["task_generation"] = row["task_generation"]?.DeepClone(), ["request_id"] = row["request_id"]?.DeepClone() });
        if (reply.Long("protocol") != 1 || reply.Str("account") != Account || reply.Str("team_id") != Team || !Rec.Same(reply["request_id"], request["request_id"])
            || reply.Str("operation") != Operation.Wire() || !reply.ContainsKey("restores") || !Rec.Same(reply["restores"], request.ContainsKey("restores") ? request["restores"] : null)
            || !Rec.Same(reply["items"], expected) || reply["replayed"] is not JsonValue rv || rv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid;
        return [];
    }

    /// <summary>Verifies every member before accepting any part of a group answer (the Mac's <c>completionReceipts</c>).</summary>
    public IReadOnlyList<TeamCompletionReceipt> CompletionReceipts(JsonObject reply)
    {
        var request = Body();
        var keys = new HashSet<string> { "batch_protocol", "account", "team_id", "request_id", "operation", "related_request", "items", "replayed" };
        if (CompletionOperation is not { } action || !reply.Select(p => p.Key).ToHashSet().SetEquals(keys) || reply.Long("batch_protocol") != 1 || reply.Str("account") != Account
            || reply.Str("team_id") != Team || !Rec.Same(reply["request_id"], request["request_id"]) || reply.Str("operation") != action.Wire()
            || !Rec.Same(reply["related_request"], request.ContainsKey("related_request") ? request["related_request"] : null)
            || reply["replayed"] is not JsonValue rv || rv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)
            || reply["items"] is not JsonArray replies || replies.Count != Completions.Count || Encoding.UTF8.GetByteCount(Rec.Text(reply)) > MaximumReceipt) throw Invalid;
        var receipts = new List<TeamCompletionReceipt>();
        for (var i = 0; i < Completions.Count; i++)
        {
            if (replies[i] is not JsonObject raw || !Rec.Same(raw["replayed"], reply["replayed"])) throw Invalid;
            receipts.Add(Completions[i].Receipt(raw));
        }
        return receipts;
    }

    // ------------------------------------------------------------------ preparing a selection

    /// <summary>
    /// Turns two or more separately captured team deletions into one batch (the Mac's <c>preparing</c>): every member's baseline is captured
    /// before any is removed, so deleting a parent and its child cannot lose the child's row. Null for fewer than two.
    /// </summary>
    public static TeamTaskBatch? PrepareDelete(IReadOnlyList<Mutation> changes, Snapshot snapshot)
    {
        var scoped = changes.Where(c => c.Method == Mutation.Delete && TeamTaskEditScope.Of(c) is not null).ToList();
        if (scoped.Count != changes.Count && scoped.Count > 0 && changes.Count > 1) throw new BackendException(BackendErrorKind.InvalidRequest, "Choose tasks from one workspace for this action.");
        if (scoped.Count < 2) return null;
        var first = TeamTaskEditScope.Of(scoped[0])!;
        var items = scoped.Select(raw =>
        {
            var scope = TeamTaskEditScope.Of(raw);
            if (scope is null || scope.Account != first.Account || scope.Origin != first.Origin || scope.Team != first.Team || snapshot.Find("tasks", raw.RecordId) is not { } row) throw Invalid;
            var item = raw.Copy(); item.Baseline ??= row.Clone();
            return scope.Capturing(item, row);
        }).OrderBy(i => i.RecordId, StringComparer.Ordinal).ToList();
        var batch = new TeamTaskBatch(Rec.NewId(), first.Account, first.Origin, first.Team, TeamBatchOperation.Delete, null, items);
        batch.Body();
        return batch;
    }

    // ------------------------------------------------------------------ history

    /// <summary>The batch that reverses this one: a restore for a delete, the old values for an edit, a delete for a restore, an undo for a completion.</summary>
    public TeamTaskBatch Inverse(string? requestId = null)
    {
        Body();
        requestId ??= Rec.NewId();
        if (IsCompletion)
            return new TeamTaskBatch(requestId, Account, Origin, Team, Operation == TeamBatchOperation.Complete ? TeamBatchOperation.UndoComplete : TeamBatchOperation.Complete, RequestId,
                completions: Completions.Select(c => c.Inverse()));
        var inverse = Items.Select(item =>
        {
            var scope = TeamTaskEditScope.Of(item) ?? throw Invalid;
            if (Operation == TeamBatchOperation.Edit)
            {
                var before = item.Baseline ?? throw Invalid;
                var expected = before.Clone(); foreach (var (k, v) in item.Fields) expected[k] = v?.DeepClone();
                var fields = new JsonObject(); foreach (var key in item.Fields.Select(f => f.Key)) fields[key] = before.TryGetPropertyValue(key, out var old) ? old?.DeepClone() : null;
                return scope.Attach(new Mutation { Table = "tasks", RecordId = item.RecordId, Method = Mutation.Patch, Fields = fields, Baseline = expected });
            }
            if (Operation == TeamBatchOperation.Delete)
            {
                var fields = item.Baseline?.Clone() ?? throw Invalid;
                fields["task_generation"] = Rec.NewId(); fields["completion_version"] = 0;
                return (scope with { RestoreRequest = item.Id.ToLowerInvariant() }).Attach(new Mutation { Table = "tasks", RecordId = item.RecordId, Method = Mutation.Post, Fields = fields, InsertOnly = true });
            }
            return (scope with { RestoreRequest = null }).Attach(new Mutation { Table = "tasks", RecordId = item.RecordId, Method = Mutation.Delete, Baseline = item.Fields.Clone() });
        }).ToList();
        return new TeamTaskBatch(requestId, Account, Origin, Team, Operation == TeamBatchOperation.Edit ? TeamBatchOperation.Edit : Operation == TeamBatchOperation.Delete ? TeamBatchOperation.Restore : TeamBatchOperation.Delete,
            Operation == TeamBatchOperation.Delete ? RequestId : null, inverse);
    }

    /// <summary>The action a history step performs now: fresh member nonces (and fresh generations for a restore); a completion needs the current source revisions.</summary>
    public TeamTaskBatch HistoryAction(IReadOnlyList<JsonObject>? tasks = null)
    {
        if (IsCompletion)
        {
            if (tasks is null) return this;
            return new TeamTaskBatch(Rec.NewId(), Account, Origin, Team, Operation, Restores, completions: Completions.Select(c => c.HistoryAction(tasks)));
        }
        var items = Items.Select(old =>
        {
            var value = old.Copy(); value.Id = Rec.NewId();
            if (Operation == TeamBatchOperation.Restore) { value.Fields["task_generation"] = Rec.NewId(); value.Fields["completion_version"] = 0; value.InsertOnly = true; }
            return value;
        });
        return new TeamTaskBatch(Rec.NewId(), Account, Origin, Team, Operation, Restores, items);
    }

    // ------------------------------------------------------------------ local projection

    /// <summary>Applies the whole selection to the local rows, or none of it (the Mac's <c>apply</c>). Returns false and changes nothing when any member moved on.</summary>
    public bool Apply(Snapshot snapshot)
    {
        try { Body(); } catch (BackendException) { return false; }
        var result = snapshot.ShallowCopy();
        if (IsCompletion)
        {
            foreach (var c in Completions)
                if (snapshot.Find("tasks", c.Source.Id()) is not { } current || (c.Operation == TeamCompletionOperation.Complete && !TeamCompletion.SameLocal(current, c.Source))) return false;
            foreach (var c in Completions) if (!c.Apply(result)) return false;
            snapshot.Tables = result.Tables; return true;
        }
        foreach (var item in Items)
        {
            var scope = TeamTaskEditScope.Of(item);
            if (scope is null || !snapshot.RowsOf("projects").Any(p => p.Id() == scope.Project)) return false;
            var current = snapshot.Find("tasks", item.RecordId);
            var sameGeneration = current is null || item.Baseline is null || Rec.Same(current["task_generation"], item.Baseline["task_generation"]);
            var ok = Operation switch
            {
                TeamBatchOperation.Edit => current is not null && Rec.Same(current, item.Baseline) && sameGeneration,
                TeamBatchOperation.Delete => sameGeneration,
                _ => current is null || Rec.Same(current["task_generation"], item.Fields["task_generation"]),
            };
            if (!ok) return false;
        }
        foreach (var item in Items)
        {
            if (Operation == TeamBatchOperation.Delete && result.Find("tasks", item.RecordId) is null) continue;
            result.Apply(item);
        }
        snapshot.Tables = result.Tables;
        return true;
    }

    // ------------------------------------------------------------------ review

    /// <summary>One versioned observation of a whole saved completion batch (the Mac's <c>TeamTaskBatch.Review</c>). A read, never permission to drop it.</summary>
    public sealed class ReviewResult
    {
        public TeamTaskBatch Batch { get; }
        public IReadOnlyList<TeamCompletion.ReviewResult> Members { get; }
        public string State { get; }
        public JsonObject? Recorded { get; }
        public JsonObject Response { get; }
        public bool IsRecorded => State == "recorded";
        public bool IsCancelled => State == "cancelled";

        static readonly HashSet<string> GroupKeys = ["group_review_protocol", "account", "team_id", "request_id", "operation", "related_request", "state", "items", "receipt"];
        static readonly HashSet<string> MemberKeys = ["review_protocol", "account", "team_id", "project_id", "task_id", "task_generation", "request_id", "operation", "series_id", "series_generation", "series_project_id", "planned_next_id", "state", "project_role", "task", "series", "successor", "receipt", "can_edit_current", "can_edit_series"];

        public ReviewResult(JsonObject reply, TeamTaskBatch batch)
        {
            if (batch.CompletionOperation is not { } action) throw ReviewInvalid;
            var body = batch.Body();
            var state = reply.Str("state");
            if (!reply.Select(p => p.Key).ToHashSet().SetEquals(GroupKeys) || reply.Long("group_review_protocol") != 1 || reply.Str("account") != batch.Account || reply.Str("team_id") != batch.Team
                || !Rec.Same(reply["request_id"], body["request_id"]) || reply.Str("operation") != action.Wire() || !Rec.Same(reply["related_request"], body.ContainsKey("related_request") ? body["related_request"] : null)
                || state is not ("unrecorded" or "recorded" or "cancelled") || reply["items"] is not JsonArray values || values.Count != batch.Completions.Count
                || Encoding.UTF8.GetByteCount(Rec.Text(reply)) > MaximumReview) throw ReviewInvalid;
            var members = new List<TeamCompletion.ReviewResult>();
            for (var i = 0; i < values.Count; i++)
            {
                if (values[i] is not JsonObject raw || !raw.Select(p => p.Key).ToHashSet().SetEquals(MemberKeys) || raw.Str("state") != state
                    || raw["can_edit_current"] is not JsonValue a || a.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)
                    || raw["can_edit_series"] is not JsonValue b || b.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) throw ReviewInvalid;
                members.Add(new TeamCompletion.ReviewResult(raw, batch.Completions[i]));
            }
            if (state == "recorded")
            {
                if (reply["receipt"] is not JsonObject receipt || !receipt.Bool("replayed")) throw ReviewInvalid;
                batch.CompletionReceipts(receipt);
                var recorded = new JsonArray(); foreach (var m in members) recorded.Add(m.Recorded!.Clone());
                if (!Rec.Same(receipt["items"], recorded)) throw ReviewInvalid;
                Recorded = receipt.Clone();
            }
            else if (reply["receipt"] is not null) throw ReviewInvalid;
            // One identity cannot have two different observations in one supposedly coherent answer.
            var rows = new Dictionary<string, JsonObject>();
            foreach (var row in members.SelectMany(m => new[] { m.Task, m.Series, m.Successor }).Where(r => r is not null).Select(r => r!))
            {
                if (rows.TryGetValue(row.Id(), out var previous) && !TeamCompletion.SameLocal(previous, row)) throw ReviewInvalid;
                rows[row.Id()] = row;
            }
            Batch = batch; Members = members; State = state; Response = reply.Clone();
        }

        /// <summary>Whether the local rows allow asking the service to cancel (a preflight only).</summary>
        public bool CanRequestCancellation(IReadOnlyList<JsonObject> tasks) => !IsRecorded && CancellationProjection(tasks) is not null;

        /// <summary>The rows after a confirmed cancellation; null unless cancelled.</summary>
        public List<JsonObject>? Cancelling(IReadOnlyList<JsonObject> tasks) => IsCancelled ? CancellationProjection(tasks) : null;

        List<JsonObject>? CancellationProjection(IReadOnlyList<JsonObject> tasks)
        {
            if (IsRecorded || tasks.Select(t => t.Id()).Distinct().Count() != tasks.Count) return null;
            var rows = tasks.ToList();
            foreach (var command in Batch.Completions)
            {
                if (rows.FirstOrDefault(r => r.Id() == command.Source.Id()) is not { } local) return null;
                var expected = CompletionRevision.Applying(new JsonObject { ["completed"] = true, ["completed_at"] = command.CompletedAt }, command.Source);
                if (command.Operation == TeamCompletionOperation.Undo) expected = CompletionRevision.Applying(new JsonObject { ["completed"] = false, ["completed_at"] = null }, expected);
                if (!TeamCompletion.SameLocal(local, expected)) return null;
                if (command.Proposed is { } proposed && rows.FirstOrDefault(r => r.Id() == proposed.Id()) is { } mine && !TeamCompletion.SameLocal(mine, proposed)) return null;
            }
            var owned = Batch.Completions.SelectMany(c => new[] { c.Source.Id(), c.Proposed?.Id() }).Where(i => i is not null).Select(i => i!).ToHashSet();
            rows.RemoveAll(r => owned.Contains(r.Id()));
            foreach (var row in Members.SelectMany(m => new[] { m.Task, m.Series, m.Successor }).Where(r => r is not null && owned.Contains(r.Id())).Select(r => r!))
            { rows.RemoveAll(r => r.Id() == row.Id()); rows.Add(row.Clone()); }
            return rows;
        }
    }
}

// ---------------------------------------------------------------------- selections

/// <summary>Opening-time authority for one reviewed selection (the Mac's <c>TeamTaskDeletionSelection</c>); never stored: a durable retry carries the resulting batch.</summary>
public sealed class TeamTaskDeletionSelection
{
    public IReadOnlyList<TeamBatchMember> Members { get; }
    public string RequestId { get; }
    readonly Dictionary<string, string> _memberRequests;

    public TeamTaskDeletionSelection(IEnumerable<TeamBatchMember> members, string? requestId = null)
    {
        var list = members.ToList();
        if (list.Count is < 2 or > 100 || list.Select(m => m.Source.Id()).Distinct().Count() != list.Count
            || !list.All(m => m.Scope.Account == list[0].Scope.Account && m.Scope.Origin == list[0].Scope.Origin && m.Scope.Team == list[0].Scope.Team))
            throw new BackendException(BackendErrorKind.InvalidRequest, TeamTaskBatch.SelectionRangeMessage);
        var parents = list.ToDictionary(m => m.Source.Id(), m => m.Source.StrOr("recurrence_parent_id"));
        foreach (var id in parents.Keys)
        {
            var seen = new HashSet<string>(); var cursor = id;
            while (parents.TryGetValue(cursor, out var parent) && parent.Length > 0) { if (!seen.Add(cursor)) throw TeamTaskBatch.Invalid; cursor = parent; }
        }
        Members = list.OrderBy(m => m.Source.Id(), StringComparer.Ordinal).ToList(); RequestId = (requestId ?? Rec.NewId()).ToLowerInvariant();
        _memberRequests = list.ToDictionary(m => m.Source.Id(), _ => Rec.NewId());
    }

    /// <summary>The frozen deletion batch. Every member must still be exactly as it was opened and still be allowed (<paramref name="permits"/>).</summary>
    public TeamTaskBatch Command(IReadOnlyDictionary<string, JsonObject> current, Func<TeamBatchMember, bool> permits)
    {
        var items = Members.Select(m =>
        {
            if (!current.TryGetValue(m.Source.Id(), out var row) || !Rec.Same(row, m.Source) || !permits(m)) throw TeamTaskBatch.Conflict;
            var item = new Mutation { Id = _memberRequests[m.Source.Id()], Table = "tasks", RecordId = m.Source.Id(), Method = Mutation.Delete, Baseline = m.Source.Clone() };
            m.Scope.Attach(item);
            return m.Scope.Capturing(item, row);
        }).ToList();
        var first = Members[0].Scope;
        var batch = new TeamTaskBatch(RequestId, first.Account, first.Origin, first.Team, TeamBatchOperation.Delete, null, items);
        batch.Body();
        return batch;
    }
}

/// <summary>Opening authority for a planning, labels or assignment picker (the Mac's <c>TeamTaskPlanningSelection</c>): every member's change is frozen before review.</summary>
public sealed class TeamTaskPlanningSelection
{
    public IReadOnlyList<TeamBatchMember> Members { get; }
    public IReadOnlyDictionary<string, JsonObject> Changes { get; }
    public string RequestId { get; }
    readonly Dictionary<string, string> _memberRequests;

    public TeamTaskPlanningSelection(IEnumerable<TeamBatchMember> members, IReadOnlyDictionary<string, JsonObject> changes, string? requestId = null)
    {
        var list = members.ToList();
        if (list.Count is < 1 or > 100 || list.Select(m => m.Source.Id()).Distinct().Count() != list.Count
            || !list.All(m => m.Scope.Account == list[0].Scope.Account && m.Scope.Origin == list[0].Scope.Origin && m.Scope.Team == list[0].Scope.Team)) throw TeamTaskBatch.Invalid;
        if (!changes.Keys.ToHashSet().SetEquals(list.Select(m => m.Source.Id())) || changes.Values.Any(c => c.Count == 0 || c.Any(f => !TeamTaskBatch.PlanningFields.Contains(f.Key)))) throw TeamTaskBatch.Invalid;
        Members = list.OrderBy(m => m.Source.Id(), StringComparer.Ordinal).ToList(); Changes = changes; RequestId = (requestId ?? Rec.NewId()).ToLowerInvariant();
        _memberRequests = list.ToDictionary(m => m.Source.Id(), _ => Rec.NewId());
    }

    /// <summary>The same change for every selected member.</summary>
    public static TeamTaskPlanningSelection Same(IEnumerable<TeamBatchMember> members, JsonObject fields)
    {
        var list = members.ToList();
        return new TeamTaskPlanningSelection(list, list.ToDictionary(m => m.Source.Id(), _ => fields.Clone()));
    }

    public TeamTaskBatch Command(IReadOnlyDictionary<string, JsonObject> current, Func<TeamBatchMember, bool> permits)
    {
        var items = Members.Select(m =>
        {
            if (!current.TryGetValue(m.Source.Id(), out var row) || !Rec.Same(row, m.Source) || !permits(m)) throw TeamTaskBatch.Conflict;
            var item = new Mutation { Id = _memberRequests[m.Source.Id()], Table = "tasks", RecordId = m.Source.Id(), Method = Mutation.Patch, Fields = Changes[m.Source.Id()].Clone(), Baseline = m.Source.Clone() };
            return m.Scope.Attach(item);
        }).ToList();
        var first = Members[0].Scope;
        var batch = new TeamTaskBatch(RequestId, first.Account, first.Origin, first.Team, TeamBatchOperation.Edit, null, items);
        batch.Body();
        return batch;
    }
}

/// <summary>Ephemeral opening authority for a completion review, with a frozen durable command and repeat preview (the Mac's <c>TeamTaskCompletionSelection</c>).</summary>
public sealed class TeamTaskCompletionSelection
{
    public IReadOnlyList<TeamBatchMember> Members { get; }
    public TeamTaskBatch Command { get; }
    readonly List<JsonObject> _lifecycleRows;
    readonly HashSet<string> _series;

    public string RequestId => Command.RequestId;
    public int CompletingCount => Command.Completions.Count;

    /// <summary>The repeat occurrences this action creates (the rows already on the server when one exists).</summary>
    public IReadOnlyList<JsonObject> Successors => Command.Completions.Select(c =>
        c.Proposed is null ? null : _lifecycleRows.FirstOrDefault(r => r.Id() == c.Proposed.Id() || (r.StrOr("recurrence_parent_id") == c.SeriesId && Rec.Same(r["due_date"], c.Proposed["due_date"]))) ?? c.Proposed)
        .Where(r => r is not null).Select(r => r!).ToList();

    public TeamTaskCompletionSelection(IEnumerable<TeamBatchMember> members, IReadOnlyList<JsonObject> tasks, DateTimeOffset at, string zone)
    {
        var list = members.ToList();
        if (list.Count is < 1 or > 100 || list.Select(m => m.Source.Id()).Distinct().Count() != list.Count
            || !list.All(m => m.Scope.Account == list[0].Scope.Account && m.Scope.Origin == list[0].Scope.Origin && m.Scope.Team == list[0].Scope.Team)) throw TeamTaskBatch.Invalid;
        list = list.OrderBy(m => m.Source.Id(), StringComparer.Ordinal).ToList();
        if (!list.Any(m => !Row.Completed(m.Source)) || tasks.Select(t => t.Id()).Distinct().Count() != tasks.Count
            || !list.All(m => tasks.FirstOrDefault(t => t.Id() == m.Source.Id()) is { } t && Rec.Same(t, m.Source)))
            throw new BackendException(BackendErrorKind.Conflict, TeamTaskBatch.StaleMessage, code: "PT409");
        var commands = list.Where(m => !Row.Completed(m.Source)).Select(m =>
        {
            if (Row.FlagOf(m.Source["is_recurring"]) && !TeamTaskRecurrence.Supported(m.Source)) throw TeamTaskRecurrence.Invalid;
            return TeamCompletion.Complete(m.Source, tasks, m.Scope, at, zone);
        }).ToList();
        var first = list[0].Scope;
        Command = new TeamTaskBatch(Rec.NewId(), first.Account, first.Origin, first.Team, TeamBatchOperation.Complete, null, completions: commands);
        Command.Body();
        Members = list;
        _series = commands.Select(c => c.SeriesId).Concat(list.Select(m => m.Source.Id())).ToHashSet();
        _lifecycleRows = tasks.Where(t => _series.Contains(t.Id()) || _series.Contains(t.StrOr("recurrence_parent_id"))).OrderBy(t => t.Id(), StringComparer.Ordinal).ToList();
    }

    /// <summary>The frozen command, once every member and every touched repeat series is exactly as it was when the review opened and still allowed.</summary>
    public TeamTaskBatch Confirm(IReadOnlyList<JsonObject> tasks, Func<TeamBatchMember, bool> permits)
    {
        var stale = new BackendException(BackendErrorKind.Conflict, TeamTaskBatch.StaleMessage, code: "PT409");
        if (tasks.Select(t => t.Id()).Distinct().Count() != tasks.Count) throw stale;
        if (!Members.All(m => tasks.FirstOrDefault(t => t.Id() == m.Source.Id()) is { } t && Rec.Same(t, m.Source) && permits(m))) throw stale;
        var now = tasks.Where(t => _series.Contains(t.Id()) || _series.Contains(t.StrOr("recurrence_parent_id"))).OrderBy(t => t.Id(), StringComparer.Ordinal).ToList();
        if (now.Count != _lifecycleRows.Count || !now.Zip(_lifecycleRows).All(p => Rec.Same(p.First, p.Second))) throw stale;
        return Command;
    }
}

// ---------------------------------------------------------------------- service

/// <summary>The network seam for batch edits and batch completion. Views, previews and tests use a fake.</summary>
public interface ITeamTaskBatchService
{
    /// <summary>Sends the whole selection in one call and returns the member receipts (empty for a non-completion batch).</summary>
    Task<IReadOnlyList<TeamCompletionReceipt>> SendAsync(TeamTaskBatch batch, CancellationToken ct = default);
    /// <summary>Reads what the service recorded for a completion batch whose answer was lost.</summary>
    Task<TeamTaskBatch.ReviewResult> ReviewAsync(TeamTaskBatch batch, CancellationToken ct = default);
    /// <summary>Asks the service to cancel an unrecorded completion batch.</summary>
    Task<TeamTaskBatch.ReviewResult> CancelAsync(TeamTaskBatch batch, CancellationToken ct = default);
}

/// <summary>The hosted implementation: <c>taskfold_team_task_batch</c>, <c>taskfold_complete_team_tasks</c> and the two completion-batch review functions.</summary>
public sealed class TeamTaskBatchClient(Backend backend) : ITeamTaskBatchService
{
    public const string BatchFunction = "taskfold_team_task_batch", CompleteFunction = "taskfold_complete_team_tasks",
        ReviewFunction = "taskfold_review_team_completion_batch", CancelFunction = "taskfold_cancel_team_completion_batch";
    public const int BatchLimit = 256_000, CompleteLimit = 4_300_000, ReviewLimit = 8_500_000;

    string Bound(TeamTaskBatch batch)
    {
        if (!TeamFeatureFlags.Current.TeamsEnabled) throw new TeamWorkspaceUnavailable();
        var account = backend.Session?.User.Id;
        if (account is null || !string.Equals(account, batch.Account, StringComparison.OrdinalIgnoreCase) || batch.Origin != TeamRpc.Origin(backend)) throw new OperationCanceledException("The account changed.");
        return account;
    }

    /// <summary>The Mac's mapping for the two write functions: transport and sign-in stay, unstructured gateway failures are "unconfirmed", busy codes are retryable text, PT409 is the selection conflict.</summary>
    public static Exception MapSend(BackendException e)
    {
        if (e.Kind == BackendErrorKind.AuthRequired || e.Code == "28000") return e;
        if (e.StatusCode is null) return e.Kind == BackendErrorKind.InvalidRequest ? TeamTaskBatch.Invalid : e;
        if ((e.StatusCode is 408 or 429 || e.StatusCode >= 500) && string.IsNullOrEmpty(e.Code)) return new BackendException(BackendErrorKind.Unconfirmed, TeamCompletion.UnconfirmedMessage);
        if (TeamCompletionErrors.IsBusy(e)) return new BackendException(BackendErrorKind.Rejected, TeamCompletionErrors.BusyMessage, e.StatusCode, e.Code);
        return TeamCompletionErrors.ForReview(e, TeamTaskBatch.Conflict);
    }

    static Exception MapReview(BackendException e)
    {
        if (e.Kind == BackendErrorKind.AuthRequired || e.Code == "28000") return e;
        return e.StatusCode is null && e.Kind != BackendErrorKind.InvalidRequest ? e : TeamTaskBatch.ReviewInvalid;
    }

    public async Task<IReadOnlyList<TeamCompletionReceipt>> SendAsync(TeamTaskBatch batch, CancellationToken ct = default)
    {
        var account = Bound(batch);
        JsonObject reply;
        try { reply = await TeamRpc.CallAsync(backend, batch.Function, batch.Envelope(), account, batch.IsCompletion ? CompleteLimit : BatchLimit, ct).ConfigureAwait(false); }
        catch (BackendException e) { throw MapSend(e); }
        return batch.Confirm(reply);
    }

    public async Task<TeamTaskBatch.ReviewResult> ReviewAsync(TeamTaskBatch batch, CancellationToken ct = default)
    {
        var account = Bound(batch);
        try { return new TeamTaskBatch.ReviewResult(await TeamRpc.CallAsync(backend, ReviewFunction, batch.Envelope(), account, ReviewLimit, ct).ConfigureAwait(false), batch); }
        catch (BackendException e) { throw MapReview(e); }
    }

    public async Task<TeamTaskBatch.ReviewResult> CancelAsync(TeamTaskBatch batch, CancellationToken ct = default)
    {
        var account = Bound(batch);
        TeamTaskBatch.ReviewResult review;
        try { review = new TeamTaskBatch.ReviewResult(await TeamRpc.CallAsync(backend, CancelFunction, batch.Envelope(), account, ReviewLimit, ct).ConfigureAwait(false), batch); }
        catch (BackendException e) { throw MapReview(e); }
        if (!review.IsRecorded && !review.IsCancelled) throw TeamTaskBatch.ReviewInvalid;
        return review;
    }
}
