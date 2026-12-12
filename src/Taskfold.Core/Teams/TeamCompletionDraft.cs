using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A recurring task's provisional next occurrence the person edited on this device, kept as device-private recovery (the Mac's
/// <c>TeamCompletionDraft</c>), never a server task and never an automatically replayed queue. It freezes the original completion command,
/// the last local row, the later edits and the unsent comment drafts, so a copy to a new independent task stays explicit.
/// <para>
/// Windows keeps the completion command outside <see cref="Snapshot.Pending"/> (the Mac queues it as a header mutation), so wherever
/// the Mac reads "pending after the header" this port reads <see cref="Snapshot.Pending"/> itself: it holds only the ordinary changes
/// queued behind the completion.
/// </para>
/// </summary>
public sealed class TeamCompletionDraft
{
    public const string InvalidMessage = "This saved draft needs review. Your queued work is unchanged.";
    public const string TooLargeToCopyMessage = "This saved draft is too large to copy. The full draft remains on this device.";
    public const string CopyUnavailableMessage = "Copying is not available in this project right now. Your saved draft and copy request are kept.";
    public const string CopyUnconfirmedMessage = "The copy could not be confirmed. Check project access, assignments and reminders. Your draft and any saved copy request are kept.";
    public const int MaximumBytes = 16_000_000, MaximumCopyBody = 900_000;
    const double MaxRevision = 9_007_199_254_740_991;

    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);

    public int Version { get; }
    public string Id { get; }
    public DateTimeOffset CreatedAt { get; }
    /// <summary>The completion command the provisional occurrence belongs to.</summary>
    public TeamCompletion Original { get; }
    /// <summary>The last local row of the provisional occurrence (also when a queued deletion removed it).</summary>
    public JsonObject Record { get; }
    public bool MarkedForDeletion { get; }
    public IReadOnlyList<Mutation> Edits { get; }
    /// <summary>Unsent comment drafts (<c>_conversation_outbox</c> rows).</summary>
    public IReadOnlyList<JsonObject> Conversations { get; }
    /// <summary>The frozen copy request once the person confirmed one; survives lost answers and relaunches.</summary>
    public CopyCommand? CopyAttempt { get; init; }
    /// <summary>Optional local navigation links to connected saved edits; never copy authority.</summary>
    public IReadOnlyList<string>? ConnectedRecoveryIds { get; init; }

    public TeamCompletionDraft(string id, DateTimeOffset createdAt, TeamCompletion original, JsonObject record, bool markedForDeletion, IEnumerable<Mutation> edits, IEnumerable<JsonObject> conversations, int version = 1)
    {
        Version = version; Id = id.ToLowerInvariant();
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(createdAt.ToUnixTimeMilliseconds());
        Original = original; Record = record.Clone(); MarkedForDeletion = markedForDeletion;
        Edits = edits.Select(e => e.Copy()).ToList(); Conversations = conversations.Select(c => c.Clone()).ToList();
    }

    public TeamTaskEditScope Scope => Original.Scope;

    TeamCompletionDraft Copy() => new(Id, CreatedAt, Original, Record, MarkedForDeletion, Edits, Conversations, Version) { CopyAttempt = CopyAttempt, ConnectedRecoveryIds = ConnectedRecoveryIds };
    public TeamCompletionDraft WithCopyAttempt(CopyCommand? command) => new(Id, CreatedAt, Original, Record, MarkedForDeletion, Edits, Conversations, Version) { CopyAttempt = command, ConnectedRecoveryIds = ConnectedRecoveryIds };
    public TeamCompletionDraft WithId(string id, DateTimeOffset createdAt) => new(id, createdAt, Original, Record, MarkedForDeletion, Edits, Conversations, Version) { CopyAttempt = CopyAttempt, ConnectedRecoveryIds = ConnectedRecoveryIds };
    public TeamCompletionDraft WithRecord(JsonObject record, bool markedForDeletion) => new(Id, CreatedAt, Original, record, markedForDeletion, Edits, Conversations, Version) { CopyAttempt = CopyAttempt, ConnectedRecoveryIds = ConnectedRecoveryIds };

    // ------------------------------------------------------------------ validation

    /// <summary>Throws <see cref="Invalid"/> unless the draft is well formed and every part belongs to its original completion.</summary>
    public void Validate()
    {
        var command = Original;
        if (Version != 1 || command.Operation != TeamCompletionOperation.Complete || command.Proposed is not { } proposed || Record.Id() != proposed.Id()
            || !Rec.Same(Record["task_generation"], proposed["task_generation"]) || Record.Str("project_id") != command.Scope.Project || Record.Str("user_id") != command.Scope.Account
            || Edits.Count > 100 || Conversations.Count > 1000 || Edits.Select(e => e.Id).Distinct().Count() != Edits.Count || Edits.Any(e => e.Id == command.RequestId)) throw Invalid;
        try { command.Body(); } catch (BackendException) { throw Invalid; }
        foreach (var edit in Edits)
        {
            if (edit.Table != "tasks" || edit.RecordId != proposed.Id() || TeamTaskEditScope.Of(edit) is not { } scope || scope.Account != command.Scope.Account
                || scope.Origin != command.Scope.Origin || scope.Team != command.Scope.Team || scope.Project != command.Scope.Project
                || edit.Baseline is null || !Rec.Same(edit.Baseline["task_generation"], proposed["task_generation"])) throw Invalid;
            try
            {
                if (edit.Method == Mutation.Patch) scope.Body(edit);
                else if (edit.Method == Mutation.Delete) scope.LifecycleBody(edit);
                else throw Invalid;
            }
            catch (BackendException) { throw Invalid; }
        }
        foreach (var row in Conversations)
        {
            if (!ConversationOutbox.Valid(row) || ConversationOutbox.Comment(row) is not { } change || change.Account != command.Scope.Account
                || change.ProjectId != command.Scope.Project || change.TaskId != proposed.Id() || change.TaskGeneration != proposed.Str("task_generation")) throw Invalid;
        }
        if (ConnectedRecoveryIds is { } ids)
        {
            if (ids.Count is 0 or > 20 || ids.Distinct().Count() != ids.Count || ids.Any(i => !TeamValue.IsId(i))) throw Invalid;
        }
        CopyAttempt?.Validate(this);
        if (Encoding.UTF8.GetByteCount(Rec.Text(ToJson())) > MaximumBytes) throw Invalid;
    }

    /// <summary>Whether two drafts hold the same authored work (ids, times, copy attempt and links aside).</summary>
    public bool SameWork(TeamCompletionDraft other)
        => Version == other.Version && Rec.Text(Original.ToJson()) == Rec.Text(other.Original.ToJson()) && Rec.Same(Record, other.Record) && MarkedForDeletion == other.MarkedForDeletion
            && Edits.Count == other.Edits.Count && Edits.Zip(other.Edits).All(p => Rec.Same(p.First.ToJson(), p.Second.ToJson()))
            && Conversations.Count == other.Conversations.Count && Conversations.Zip(other.Conversations).All(p => Rec.Same(p.First, p.Second));

    /// <summary>Exact equality, including identity, copy attempt and links.</summary>
    public bool SameAs(TeamCompletionDraft other) => Rec.Same(ToJson(), other.ToJson());

    // ------------------------------------------------------------------ text

    static void Checklist(List<string> lines, IEnumerable<JsonNode?> items, int depth)
    {
        if (depth >= 24) return;
        foreach (var value in items)
        {
            var item = value as JsonObject ?? new JsonObject();
            lines.Add(new string(' ', depth * 2) + (Row.Completed(item) ? "☑ " : "☐ ") + item.StrOr("title"));
            Checklist(lines, Row.ListOf(item["subtasks"]), depth + 1);
        }
    }

    /// <summary>The saved text a person can copy: the last title and notes, the checklist, the deletion note and the comment drafts.</summary>
    public string Text
    {
        get
        {
            var lines = new List<string> { Record.StrOr("title") };
            if (Record.StrOr("description").Length > 0) lines.Add(Record.StrOr("description"));
            Checklist(lines, Row.ListOf(Record["subtasks"]), 0);
            if (MarkedForDeletion) lines.Add("Marked for deletion in the saved draft.");
            var order = new List<string>(); var latest = new Dictionary<string, SharedCommentChange>();
            foreach (var row in Conversations)
            {
                if (ConversationOutbox.Comment(row) is not { } change) continue;
                if (!latest.ContainsKey(change.CommentId)) order.Add(change.CommentId);
                latest[change.CommentId] = change;
            }
            foreach (var id in order) lines.Add(latest[id].Deleting ? "Comment marked for deletion." : "Comment draft: " + latest[id].Body);
            return string.Join("\n\n", lines);
        }
    }

    /// <summary>Earlier saved titles, notes and comments (kept out of <see cref="Text"/>).</summary>
    public string HistoryText
    {
        get
        {
            var lines = new List<string>();
            foreach (var edit in Edits)
                foreach (var key in new[] { "title", "description" })
                    if (edit.Fields.Str(key) is { Length: > 0 } text) lines.Add("Saved " + (key == "title" ? "title" : "notes") + ": " + text);
            foreach (var row in Conversations)
                if (ConversationOutbox.Comment(row) is { } change && change.Body.Length > 0) lines.Add("Saved comment: " + change.Body);
            return string.Join("\n\n", lines);
        }
    }

    // ------------------------------------------------------------------ persistence

    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["version"] = Version, ["id"] = Id, ["createdAt"] = ConversationOutbox.Stamp(CreatedAt), ["original"] = Original.ToJson(), ["record"] = Record.Clone(),
            ["markedForDeletion"] = MarkedForDeletion, ["edits"] = new JsonArray(Edits.Select(e => (JsonNode?)e.ToJson()).ToArray()),
            ["conversations"] = new JsonArray(Conversations.Select(c => (JsonNode?)c.Clone()).ToArray()),
        };
        if (CopyAttempt is not null) o["copyAttempt"] = CopyAttempt.ToJson();
        if (ConnectedRecoveryIds is not null) o["connectedRecoveryIDs"] = Rec.ArrayOf(ConnectedRecoveryIds);
        return o;
    }

    /// <summary>Reads a saved draft, or null when it is not one. A draft found this way still needs <see cref="Validate"/>.</summary>
    public static TeamCompletionDraft? FromJson(JsonObject? o)
    {
        if (o is null || o.Long("version") is not { } version || o.Str("id") is not { } id || Wire.ParseInstant(o.Str("createdAt")) is not { } at
            || TeamCompletion.FromJson(o.Obj("original")) is not { } original || o.Obj("record") is not { } record
            || o["markedForDeletion"] is not JsonValue mv || mv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)
            || o.Arr("edits") is not { } edits || o.Arr("conversations") is not { } conversations) return null;
        CopyCommand? copy = null;
        if (o.ContainsKey("copyAttempt") && o["copyAttempt"] is not null && (copy = CopyCommand.FromJson(o.Obj("copyAttempt"))) is null) return null;
        List<string>? links = null;
        if (o.ContainsKey("connectedRecoveryIDs") && o["connectedRecoveryIDs"] is not null)
        {
            if (o.Arr("connectedRecoveryIDs") is not { } array || array.Any(n => n is not JsonValue v || v.GetValueKind() != JsonValueKind.String)) return null;
            links = o.Strings("connectedRecoveryIDs");
        }
        if (edits.Any(e => e is not JsonObject) || conversations.Any(c => c is not JsonObject)) return null;
        return new TeamCompletionDraft(id, at, original, record, mv.GetValue<bool>(), edits.Select(e => Mutation.FromJson((JsonObject)e!)), conversations.Select(c => (JsonObject)c!), (int)version)
        { CopyAttempt = copy, ConnectedRecoveryIds = links };
    }

    // ------------------------------------------------------------------ copy

    /// <summary>A confirmed copy keeps the same identities and choices across lost answers and relaunches. It is separate from the task queue.</summary>
    public sealed record CopyCommand(string RequestId, string TaskId, string Generation, bool Assignments, bool Reminders)
    {
        public static CopyCommand Create(bool assignments = false, bool reminders = false, string? requestId = null, string? taskId = null, string? generation = null)
            => new((requestId ?? Rec.NewId()).ToLowerInvariant(), (taskId ?? Rec.NewId()).ToLowerInvariant(), (generation ?? Rec.NewId()).ToLowerInvariant(), assignments, reminders);

        public JsonObject ToJson() => new() { ["requestID"] = RequestId, ["taskID"] = TaskId, ["generation"] = Generation, ["assignments"] = Assignments, ["reminders"] = Reminders };

        public static CopyCommand? FromJson(JsonObject? o)
            => o is null || o.Str("requestID") is not { } r || o.Str("taskID") is not { } t || o.Str("generation") is not { } g
                || o["assignments"] is not JsonValue a || a.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)
                || o["reminders"] is not JsonValue m || m.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False) ? null
                : new CopyCommand(r.ToLowerInvariant(), t.ToLowerInvariant(), g.ToLowerInvariant(), a.GetValue<bool>(), m.GetValue<bool>());

        public void Validate(TeamCompletionDraft draft)
        {
            var command = draft.Original;
            if (command.Proposed is not { } proposed || RequestId == command.RequestId || TaskId == proposed.Id() || TaskId == command.Source.Id()
                || Generation == command.NextGeneration || !new[] { RequestId, TaskId, Generation }.All(TeamValue.IsId)) throw Invalid;
        }

        /// <summary>The body of <c>taskfold_copy_team_draft</c>: the original completion body, the draft's last record (without the checklist), the fresh identities and the two choices.</summary>
        public JsonObject Body(TeamCompletionDraft draft)
        {
            draft.Validate(); Validate(draft);
            var record = draft.Record.Clone(); record.Remove("subtasks");
            var result = new JsonObject
            {
                ["original"] = draft.Original.Body(), ["record"] = record, ["request_id"] = RequestId, ["task_id"] = TaskId, ["task_generation"] = Generation,
                ["copy_assignments"] = Assignments, ["copy_reminders"] = Reminders,
            };
            if (Encoding.UTF8.GetByteCount(Rec.Text(result)) > MaximumCopyBody) throw new BackendException(BackendErrorKind.InvalidRequest, TooLargeToCopyMessage);
            return result;
        }
    }

    /// <summary>What the service says about a copy request: a read-only preview, a recorded copy, a replay, or a durable cancellation.</summary>
    public sealed class CopyReview
    {
        public CopyCommand Command { get; }
        public string DraftId { get; }
        public JsonObject Request { get; }
        public JsonObject? Task { get; }
        public bool Recorded { get; }
        public bool Replayed { get; }
        public bool Cancelled { get; }

        static bool IsBool(JsonNode? n) => n is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False;
        static bool Null(JsonObject o, string key) => o.ContainsKey(key) && o[key] is null;

        public CopyReview(JsonObject reply, TeamCompletionDraft draft, CopyCommand command)
        {
            var request = command.Body(draft);
            var scope = draft.Scope;
            if (reply.Long("draft_copy_protocol") != 1 || reply.Str("account") != scope.Account || reply.Str("team_id") != scope.Team || reply.Str("project_id") != scope.Project
                || reply.Str("original_request_id") != draft.Original.RequestId || reply.Str("request_id") != command.RequestId || reply.Str("task_id") != command.TaskId
                || reply.Str("task_generation") != command.Generation
                || !Rec.Same(reply["copy_assignments"], JsonValue.Create(command.Assignments)) || !Rec.Same(reply["copy_reminders"], JsonValue.Create(command.Reminders))
                || !IsBool(reply["recorded"]) || !IsBool(reply["replayed"]) || !IsBool(reply["cancelled"]) || !IsBool(reply["unavailable"])) throw Invalid;
            var recorded = reply.Bool("recorded"); var replayed = reply.Bool("replayed"); var cancelled = reply.Bool("cancelled"); var unavailable = reply.Bool("unavailable");
            if ((replayed && !recorded && !cancelled) || (unavailable && !recorded && !cancelled) || (cancelled && !(!recorded && unavailable))) throw Invalid;
            JsonObject? task;
            if (unavailable)
            {
                if (!Null(reply, "task")) throw Invalid;
                task = null;
            }
            else
            {
                if (reply["task"] is not JsonObject fields || !Rec.Same(fields["id"], reply["task_id"]) || !Rec.Same(fields["task_generation"], reply["task_generation"])
                    || fields.Str("project_id") != scope.Project || !TeamValue.IsId(fields.Str("user_id")) || fields.Str("title") is null || !IsBool(fields["completed"])
                    || fields.Double("completion_version") is not { } version || !double.IsFinite(version) || version < 0 || version > MaxRevision || Math.Floor(version) != version) throw Invalid;
                if (!replayed)
                {
                    if (fields.Str("user_id") != scope.Account || version != 0 || !Null(fields, "recurrence_parent_id") || !Null(fields, "notification_sent_at")
                        || !Rec.Same(fields["comments"], new JsonArray())
                        || !Rec.Same(fields.Obj("source_metadata")?.Obj("taskfold_draft_copy_v1")?["request_id"], reply["request_id"])) throw Invalid;
                    var metadata = Row.ObjectOf(draft.Record["source_metadata"]);
                    metadata.Remove("taskfold_recurrence_v1");
                    metadata["taskfold_draft_copy_v1"] = new JsonObject
                    {
                        ["original_request"] = draft.Original.RequestId, ["provisional_id"] = draft.Record.Id(), ["provisional_generation"] = draft.Record["task_generation"]?.DeepClone(),
                        ["request_id"] = reply["request_id"]?.DeepClone(),
                    };
                    if (!Rec.Same(fields["source_metadata"], metadata) || !Rec.Same(fields["completed"], draft.Record["completed"])
                        || !Rec.Same(fields["attachments"], draft.Record.ContainsKey("attachments") ? draft.Record["attachments"] : new JsonArray())) throw Invalid;
                    if (!command.Assignments && !(fields["assigned_to"] is null)) throw Invalid;
                    if (!command.Reminders)
                    {
                        var off = new JsonArray(ReminderSpec.Relative(0, ReminderSpec.PlannedId, false).Raw.Clone());
                        if (!Rec.Same(fields["reminder_specs"], off) || !(fields["reminders"] is null || Rec.Same(fields["reminders"], new JsonArray()))) throw Invalid;
                    }
                }
                task = fields.Clone();
            }
            Command = command; DraftId = draft.Id; Request = request; Task = task; Recorded = recorded; Replayed = replayed; Cancelled = cancelled;
        }

        /// <summary>Whether the draft is still exactly the one this answer was read for.</summary>
        public bool Matches(TeamCompletionDraft draft)
        {
            if (draft.Id != DraftId) return false;
            try { return Rec.Same(Command.Body(draft), Request); } catch (BackendException) { return false; }
        }

        static bool References(JsonNode? value, string id) => value switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>().ToLowerInvariant().Contains(id, StringComparison.Ordinal),
            JsonArray a => a.Any(n => References(n, id)),
            JsonObject o => o.Any(p => References(p.Value, id)),
            _ => false,
        };

        /// <summary>
        /// The local rows with the copy installed. Never replaces an already edited local copy with a retry's older row; the durable receipt
        /// stays recoverable from the encrypted draft. Null when nothing may be installed.
        /// </summary>
        public Snapshot? Installing(Snapshot snapshot)
        {
            if (!Recorded) return null;
            if (Task is null) return snapshot;
            if (!snapshot.RowsOf("projects").Any(p => p.Id() == Task.Str("project_id"))) return null;
            if (snapshot.RowsOf("tasks").FirstOrDefault(t => t.Id() == Task.Id()) is { } current) return TeamCompletion.SameLocal(current, Task) ? snapshot : null;
            var id = Task.Id().ToLowerInvariant();
            foreach (var change in snapshot.Pending) if (References(change.ToJson(), id)) return null;
            if (snapshot.RowsOf(ConversationOutbox.Table).Any(r => References(r, id))) return null;
            var result = snapshot.Clone();
            result.Rows("tasks").Add(Task.Clone());
            return result;
        }
    }

    // ------------------------------------------------------------------ retirement

    /// <summary>The service's proof that a provisional generation is no longer available, so its edits may be parked locally.</summary>
    public sealed class Retirement
    {
        public JsonObject Response { get; }
        public TeamCompletion.ReviewResult Review { get; }
        public JsonObject? CurrentProposed { get; }

        public Retirement(JsonObject reply, TeamCompletion command)
        {
            if (command.Operation != TeamCompletionOperation.Complete || command.Proposed is not { } proposed) throw Invalid;
            if (reply.Long("draft_retirement_protocol") != 1 || !Rec.Same(reply["generation_unavailable"], JsonValue.Create(true)) || reply.Str("account") != command.Scope.Account
                || reply.Str("team_id") != command.Scope.Team || reply.Str("project_id") != command.Scope.Project || reply.Str("request_id") != command.RequestId
                || reply.Str("task_id") != proposed.Id() || !Rec.Same(reply["task_generation"], proposed["task_generation"]) || reply["review"] is not JsonObject raw) throw Invalid;
            TeamCompletion.ReviewResult review;
            try { review = new TeamCompletion.ReviewResult(raw, command); } catch (BackendException) { throw Invalid; }
            if (!review.IsRecorded) throw Invalid;
            JsonObject? current = null;
            if (!reply.ContainsKey("current_proposed")) throw Invalid;
            if (reply["current_proposed"] is not null)
            {
                if (reply["current_proposed"] is not JsonObject fields || fields.Str("id") != proposed.Id() || fields.Str("project_id") != command.Scope.Project
                    || !TeamValue.IsId(fields.Str("task_generation")) || Rec.Same(fields["task_generation"], proposed["task_generation"]) || !TeamValue.IsId(fields.Str("user_id"))
                    || fields.Str("title") is null || fields["completed"] is not JsonValue cv || cv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)
                    || fields.Double("completion_version") is not { } v || !double.IsFinite(v) || v < 0 || v > MaxRevision || Math.Floor(v) != v) throw Invalid;
                current = fields.Clone();
            }
            Response = reply.Clone(); Review = review; CurrentProposed = current;
        }
    }

    // ------------------------------------------------------------------ candidate

    /// <summary>A draft the device may park once the service proves the provisional generation is gone (the Mac's <c>Candidate</c>).</summary>
    public sealed class Candidate
    {
        public TeamCompletionDraft Draft { get; }
        Candidate(TeamCompletionDraft draft) => Draft = draft;

        static bool References(JsonNode? value, IReadOnlyList<string> ids) => value switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.String => ids.Any(i => v.GetValue<string>().ToLowerInvariant().Contains(i.ToLowerInvariant(), StringComparison.Ordinal)),
            JsonArray a => a.Any(n => References(n, ids)),
            JsonObject o => o.Any(p => References(p.Value, ids)),
            _ => false,
        };

        /// <summary>
        /// The draft this review and local state explain, or null when the local state holds anything the draft would not own (an unexplained
        /// root edit, a related change, a foreign comment). <paramref name="snapshot"/>'s <see cref="Snapshot.Pending"/> is the queue behind the completion.
        /// </summary>
        public static Candidate? TryCreate(TeamCompletion.ReviewResult review, Snapshot snapshot, DateTimeOffset? now = null)
        {
            var command = review.Command;
            if (!review.IsRecorded || command.Operation != TeamCompletionOperation.Complete || command.Proposed is not { } proposed
                || Rec.Same(review.Successor?["task_generation"], proposed["task_generation"])) return null;
            if (snapshot.RowsOf("tasks").FirstOrDefault(r => r.Id() == command.Source.Id()) is { } root)
            {
                var expected = CompletionRevision.Applying(new JsonObject { ["completed"] = true, ["completed_at"] = command.CompletedAt }, command.Source);
                if (!Rec.Same(root["task_generation"], command.Source["task_generation"]) || !(TeamCompletion.SameLocal(root, expected) || (review.Task is not null && TeamCompletion.SameLocal(root, review.Task)))) return null;
            }
            var edits = new List<Mutation>(); var comments = new List<JsonObject>();
            string[] related = [command.Source.Id(), proposed.Id()];
            foreach (var change in snapshot.Pending)
            {
                if (change.Table == "tasks" && change.RecordId == proposed.Id() && change.Baseline is not null && Rec.Same(change.Baseline["task_generation"], proposed["task_generation"])) edits.Add(change);
                else if (References(change.ToJson(), related)) return null;
            }
            foreach (var row in snapshot.RowsOf(ConversationOutbox.Table))
            {
                if (ConversationOutbox.Comment(row) is { } comment && comment.TaskId == proposed.Id() && comment.TaskGeneration == proposed.Str("task_generation")) comments.Add(row);
                else if (References(row, [proposed.Id()])) return null;
            }
            // Reconstruct the last local row even when a queued deletion removed it from the visible list; every raw edit stays in the archive.
            var projection = new Snapshot();
            projection.Tables["projects"] = [new JsonObject { ["id"] = command.Scope.Project }];
            projection.Tables["tasks"] = [proposed.Clone()];
            var last = proposed;
            foreach (var edit in edits)
            {
                if (projection.RowsOf("tasks").FirstOrDefault() is { } before) last = before;
                projection.Apply(edit);
                if (projection.RowsOf("tasks").FirstOrDefault() is { } after) last = after;
            }
            var removed = projection.RowsOf("tasks").Count == 0;
            if (snapshot.RowsOf("tasks").FirstOrDefault(r => r.Id() == proposed.Id() && Rec.Same(r["task_generation"], proposed["task_generation"])) is { } local) last = local;
            if (edits.Count == 0 && comments.Count == 0 && TeamCompletion.SameLocal(last, proposed)) return null;
            var draft = new TeamCompletionDraft(Rec.NewId(), now ?? DateTimeOffset.UtcNow, command, last, removed, edits, comments);
            try { draft.Validate(); } catch (BackendException) { return null; }
            return new Candidate(draft);
        }

        /// <summary>
        /// The local rows after parking: the draft's own edits and comment drafts leave the queue, the provisional row goes, the receipt installs and the
        /// service's current row replaces it. Null when anything changed since the draft was read, or the proof is for another command. The input is untouched.
        /// </summary>
        public Snapshot? Parking(Snapshot snapshot, Retirement proof)
        {
            if (!proof.Review.Command.SameAs(Draft.Original) || TryCreate(proof.Review, snapshot) is not { } current || !current.Draft.SameWork(Draft)) return null;
            var command = Draft.Original;
            if (command.Proposed is not { } proposed || proof.Review.Recorded is not { } receipt) return null;
            var result = snapshot.Clone();
            var ids = Draft.Edits.Select(e => e.Id).ToHashSet(); var commentIds = Draft.Conversations.Select(c => c.Id()).ToHashSet();
            result.Pending.RemoveAll(p => ids.Contains(p.Id));
            if (result.Tables.ContainsKey(ConversationOutbox.Table)) result.Tables[ConversationOutbox.Table].RemoveAll(r => commentIds.Contains(r.Id()));
            result.Tables["tasks"] = result.RowsOf("tasks").Where(r => !(r.Id() == proposed.Id() && Rec.Same(r["task_generation"], proposed["task_generation"]))).ToList();
            if (command.Acknowledged(result.RowsOf("tasks"), receipt) is not { } rows) return null;
            result.Tables["tasks"] = rows;
            if (proof.CurrentProposed is { } row)
            {
                if (result.RowsOf("tasks").FirstOrDefault(r => r.Id() == row.Id()) is { } old && !Rec.Same(old["task_generation"], row["task_generation"])) return null;
                result.Tables["tasks"] = result.RowsOf("tasks").Where(r => r.Id() != row.Id()).Append(row.Clone()).ToList();
            }
            var oldComments = result.RowsOf(SharedComment.Table).Where(r => r.Str("task_id") == proposed.Id() && Rec.Same(r["task_generation"], proposed["task_generation"])).Select(r => r.Id()).ToHashSet();
            if (result.Tables.ContainsKey(SharedComment.Table)) result.Tables[SharedComment.Table] = result.RowsOf(SharedComment.Table).Where(r => !oldComments.Contains(r.Id())).ToList();
            if (result.Tables.ContainsKey(SharedMention.Table)) result.Tables[SharedMention.Table] = result.RowsOf(SharedMention.Table).Where(r => r.Str("comment_id") is not { } c || !oldComments.Contains(c)).ToList();
            return result;
        }
    }
}

/// <summary>
/// The explicit shelf of saved team drafts (the Mac's <c>TeamCompletionDraftVault</c>): at most 20 drafts, no automatic expiry or eviction,
/// scoped to one account and server. The Mac keeps one encrypted file per draft; here the whole shelf is one entry of the encrypted
/// <see cref="TeamCommandVault"/> (DPAPI on Windows), read back after every write before the caller may retire intent.
/// </summary>
public sealed class TeamCompletionDraftVault(TeamCommandVault vault, string account, string origin)
{
    public const string StoragePrefix = "team-draft-shelf-v1.";
    /// <summary>Slightly above the 64 MB the Mac allows for its draft files.</summary>
    public const int MaximumStoredBytes = 66_000_000;
    public const int MaximumDrafts = 20;
    public const string FullMessage = "Your saved drafts are full. Review or remove an older draft before parking more work.";
    public const string StorageLimitMessage = "Saved drafts reached their storage limit. Your draft is kept.";
    public const string ChangedCopyMessage = "This draft already has a saved copy request. Check that request before trying again.";
    static readonly object Gate = new();

    public string Account => account;
    public string Origin => origin;

    /// <summary>A vault over the standard prefix and bound.</summary>
    public static TeamCompletionDraftVault Over(ISecretVault secrets, string account, string origin) => new(new TeamCommandVault(secrets, StoragePrefix, MaximumStoredBytes), account, origin);

    List<TeamCompletionDraft> Read(out string? json)
    {
        json = vault.Pending(account, origin);
        if (json is null) return [];
        try
        {
            var root = Rec.ParseObject(json);
            if (root.Long("version") != 1 || root.Arr("drafts") is not { } array || array.Count > MaximumDrafts) throw TeamCompletionDraft.Invalid;
            var drafts = new List<TeamCompletionDraft>();
            foreach (var node in array)
            {
                var draft = TeamCompletionDraft.FromJson(node as JsonObject) ?? throw TeamCompletionDraft.Invalid;
                draft.Validate();
                if (draft.Scope.Account != account || draft.Scope.Origin != origin || drafts.Any(d => d.Id == draft.Id)) throw TeamCompletionDraft.Invalid;
                drafts.Add(draft);
            }
            return drafts;
        }
        catch (Exception e) when (e is FormatException or JsonException) { throw TeamCompletionDraft.Invalid; }
    }

    static string Serialize(IEnumerable<TeamCompletionDraft> drafts) => Rec.Text(new JsonObject { ["version"] = 1, ["drafts"] = new JsonArray(drafts.Select(d => (JsonNode?)d.ToJson()).ToArray()) });

    /// <summary>Writes the shelf and reads it back: a successful write that cannot be read is a failure.</summary>
    void Write(List<TeamCompletionDraft> next, string? old)
    {
        if (next.Count == 0)
        {
            if (old is not null) vault.Clear(account, origin, old);
            return;
        }
        var json = Serialize(next);
        if (Encoding.UTF8.GetByteCount(json) > MaximumStoredBytes) throw new BackendException(BackendErrorKind.InvalidRequest, StorageLimitMessage);
        if (old is null) vault.Begin(account, origin, json); else if (old != json) vault.Replace(account, origin, old, json);
        if (vault.Pending(account, origin) != json) throw TeamCompletionDraft.Invalid;
    }

    /// <summary>All saved drafts, newest first. A shelf that cannot be read is refused whole, never trimmed.</summary>
    public IReadOnlyList<TeamCompletionDraft> Entries() { lock (Gate) return Read(out _).OrderByDescending(d => d.CreatedAt).ToList(); }

    public TeamCompletionDraft Load(string id)
    {
        lock (Gate) return Read(out _).FirstOrDefault(d => d.Id == id.ToLowerInvariant()) ?? throw TeamCompletionDraft.Invalid;
    }

    /// <summary>Saves a draft. The same work saved again returns the existing draft; a full shelf refuses and keeps everything.</summary>
    public TeamCompletionDraft Save(TeamCompletionDraft draft)
    {
        lock (Gate)
        {
            draft.Validate();
            if (draft.Scope.Account != account || draft.Scope.Origin != origin) throw TeamCompletionDraft.Invalid;
            var drafts = Read(out var old);
            if (drafts.FirstOrDefault(d => d.SameWork(draft)) is { } existing) return existing;
            if (drafts.Count >= MaximumDrafts || drafts.Any(d => d.Id == draft.Id)) throw new BackendException(BackendErrorKind.InvalidRequest, FullMessage);
            drafts.Add(draft);
            Write(drafts, old);
            return Load(draft.Id);
        }
    }

    /// <summary>Freezes the copy request before anything is sent, so a retry after a lost answer cannot mint a second task or change options.</summary>
    public TeamCompletionDraft PrepareCopy(TeamCompletionDraft draft, TeamCompletionDraft.CopyCommand command)
    {
        lock (Gate)
        {
            var drafts = Read(out var old);
            var index = drafts.FindIndex(d => d.Id == draft.Id);
            if (index < 0 || !drafts[index].SameWork(draft)) throw TeamCompletionDraft.Invalid;
            var current = drafts[index];
            if (current.CopyAttempt is { } existing)
            {
                if (existing != command) throw new BackendException(BackendErrorKind.InvalidRequest, ChangedCopyMessage);
                return current;
            }
            var next = current.WithCopyAttempt(command);
            next.Validate(); command.Body(next);
            drafts[index] = next;
            Write(drafts, old);
            return Load(draft.Id);
        }
    }

    /// <summary>Releases a frozen copy request, but only on proof of a durable cancellation for exactly this request.</summary>
    public void ClearCopyAttempt(TeamCompletionDraft draft, TeamCompletionDraft.CopyReview proof)
    {
        lock (Gate)
        {
            var drafts = Read(out var old);
            var index = drafts.FindIndex(d => d.Id == draft.Id);
            if (index < 0) throw TeamCompletionDraft.Invalid;
            var current = drafts[index];
            if (!proof.Cancelled || !proof.Matches(current) || !current.SameWork(draft) || current.CopyAttempt != proof.Command) throw TeamCompletionDraft.Invalid;
            var next = current.WithCopyAttempt(null);
            next.Validate();
            drafts[index] = next;
            Write(drafts, old);
            Load(draft.Id);
        }
    }

    /// <summary>Removes one draft (and, when it was the last, the whole shelf entry).</summary>
    public void Remove(string id)
    {
        lock (Gate)
        {
            var drafts = Read(out var old);
            if (drafts.RemoveAll(d => d.Id == id.ToLowerInvariant()) == 0) throw TeamCompletionDraft.Invalid;
            Write(drafts, old);
        }
    }

    /// <summary>Forgets the whole shelf (sign-out, account removal).</summary>
    public void RemoveAll() { lock (Gate) vault.RemoveAccount(account, origin); }
}

/// <summary>The network seam for saved team drafts. Views, previews and tests use a fake.</summary>
public interface ITeamCompletionDraftService
{
    /// <summary>Reads (commit and cancel false), creates (commit) or cancels (cancel) the copy of a saved draft.</summary>
    Task<TeamCompletionDraft.CopyReview> CopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyCommand command, bool commit, bool cancel = false, CancellationToken ct = default);
    /// <summary>Asks the service to prove a provisional generation is no longer available, so its edits may be parked.</summary>
    Task<TeamCompletionDraft.Retirement> RetireAsync(TeamCompletion command, CancellationToken ct = default);
}

/// <summary>The hosted implementation: <c>taskfold_copy_team_draft</c> and <c>taskfold_retire_team_provisional</c>.</summary>
public sealed class TeamCompletionDraftClient(Backend backend) : ITeamCompletionDraftService
{
    public const string CopyFunction = "taskfold_copy_team_draft", RetireFunction = "taskfold_retire_team_provisional";
    public const int ResponseLimit = 2_000_000;

    string Bound(TeamTaskEditScope scope)
    {
        if (!TeamFeatureFlags.Current.TeamsEnabled) throw new TeamWorkspaceUnavailable();
        var account = backend.Session?.User.Id;
        if (account is null || !string.Equals(account, scope.Account, StringComparison.OrdinalIgnoreCase) || scope.Origin != TeamRpc.Origin(backend))
            throw new OperationCanceledException("The account changed.");
        return account;
    }

    /// <summary>The Mac's mapping for the copy function: sign-in stays, lost access is "not available", anything else is "could not be confirmed". The server text is never shown.</summary>
    public static Exception ForCopy(BackendException e)
    {
        if (e.Kind == BackendErrorKind.AuthRequired || e.Code == "28000" || e.StatusCode is null) return e;
        if (e.Code is "42501" or "PT404" or "PT503") return new BackendException(BackendErrorKind.Rejected, TeamCompletionDraft.CopyUnavailableMessage, e.StatusCode, e.Code);
        return new BackendException(BackendErrorKind.Rejected, TeamCompletionDraft.CopyUnconfirmedMessage, e.StatusCode, e.Code);
    }

    public static Exception ForRetire(BackendException e)
        => e.Kind == BackendErrorKind.AuthRequired || e.Code == "28000" || e.StatusCode is null ? e : TeamCompletionDraft.Invalid;

    public async Task<TeamCompletionDraft.CopyReview> CopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyCommand command, bool commit, bool cancel = false, CancellationToken ct = default)
    {
        draft.Validate();
        if (commit && cancel) throw TeamCompletionDraft.Invalid;
        var account = Bound(draft.Scope);
        var body = new JsonObject { ["_body"] = command.Body(draft), ["_commit"] = commit, ["_cancel"] = cancel };
        JsonObject reply;
        try { reply = await TeamRpc.CallAsync(backend, CopyFunction, body, account, ResponseLimit, ct).ConfigureAwait(false); }
        catch (BackendException e) { throw ForCopy(e); }
        var result = new TeamCompletionDraft.CopyReview(reply, draft, command);
        if ((commit || cancel) && !result.Recorded && !result.Cancelled) throw TeamCompletionDraft.Invalid;
        return result;
    }

    public async Task<TeamCompletionDraft.Retirement> RetireAsync(TeamCompletion command, CancellationToken ct = default)
    {
        if (command.Operation != TeamCompletionOperation.Complete) throw TeamCompletionDraft.Invalid;
        var account = Bound(command.Scope);
        JsonObject reply;
        try { reply = await TeamRpc.CallAsync(backend, RetireFunction, new JsonObject { ["_body"] = command.Body() }, account, ResponseLimit, ct).ConfigureAwait(false); }
        catch (BackendException e) { throw ForRetire(e); }
        return new TeamCompletionDraft.Retirement(reply, command);
    }
}
