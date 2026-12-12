using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A saved shared selection (a completion batch whose result is already recorded, or an edit/delete batch that could not be sent) together with the later
/// work connected to it, set aside on this device so sync can continue (the Mac's <c>TeamCompletionRecoveryDraft</c> for groups, "Keep edits as draft").
/// Nothing in a draft is ever sent: it can be read, copied as text, or deleted. Persist with <see cref="ToJson"/> and <see cref="FromJson"/>.
/// </summary>
public sealed class TeamBatchRecoveryDraft
{
    public const string InvalidMessage = "These saved edits need review. Your queued work is kept.";
    public const string FullMessage = "Your saved selection drafts are full. Review or remove an older draft before keeping more work.";
    public const int MaximumDrafts = 20, MaximumEdits = 1000, MaximumBytes = 16_000_000;

    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);

    /// <summary>Why the draft was kept: the selection's result is recorded ("recorded") or the selection could not be sent ("conflict").</summary>
    public string Reason { get; }
    public string Id { get; }
    public DateTimeOffset CreatedAt { get; }
    public TeamTaskBatch Original { get; }
    /// <summary>The rows of the covered tasks (and their next occurrences) as this device held them.</summary>
    public IReadOnlyList<JsonObject> Tasks { get; }
    /// <summary>Later queued edits of those rows, in queue order.</summary>
    public IReadOnlyList<Mutation> Edits { get; }
    /// <summary>Unsent comment drafts (<c>_conversation_outbox</c> rows) on those rows.</summary>
    public IReadOnlyList<JsonObject> Conversations { get; }

    public string Account => Original.Account;
    public string Origin => Original.Origin;
    public string Title => Tasks.Select(t => t.StrOr("title")).FirstOrDefault(t => t.Length > 0) ?? "Saved selection";
    public int Count => Original.Count;

    public TeamBatchRecoveryDraft(string id, DateTimeOffset createdAt, string reason, TeamTaskBatch original, IEnumerable<JsonObject> tasks, IEnumerable<Mutation> edits, IEnumerable<JsonObject> conversations)
    {
        Id = id.ToLowerInvariant(); CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(createdAt.ToUnixTimeMilliseconds()); Reason = reason; Original = original;
        Tasks = tasks.Select(t => t.Clone()).ToList(); Edits = edits.Select(e => e.Copy()).ToList(); Conversations = conversations.Select(c => c.Clone()).ToList();
    }

    /// <summary>Throws <see cref="Invalid"/> unless the draft is well formed.</summary>
    public void Validate()
    {
        if (Reason is not ("recorded" or "conflict") || !TeamValue.IsId(Id) || Edits.Count > MaximumEdits || Conversations.Count > MaximumEdits || Tasks.Count > 400
            || Edits.Select(e => e.Id).Distinct().Count() != Edits.Count || Edits.Any(e => e.IsTeamHeader)) throw Invalid;
        try { Original.Body(); } catch (BackendException) { throw Invalid; }
        if (Reason == "recorded" && !Original.IsCompletion) throw Invalid;
        if (Encoding.UTF8.GetByteCount(Rec.Text(ToJson())) > MaximumBytes) throw Invalid;
    }

    public bool SameWork(TeamBatchRecoveryDraft other)
        => Reason == other.Reason && Original.SameAs(other.Original) && Tasks.Count == other.Tasks.Count && Tasks.Zip(other.Tasks).All(p => Rec.Same(p.First, p.Second))
           && Edits.Count == other.Edits.Count && Edits.Zip(other.Edits).All(p => Rec.Same(p.First.ToJson(), p.Second.ToJson()))
           && Conversations.Count == other.Conversations.Count && Conversations.Zip(other.Conversations).All(p => Rec.Same(p.First, p.Second));

    // ------------------------------------------------------------------ text

    /// <summary>The saved text a person can copy: every task as the device held it, earlier saved text, and the comment drafts.</summary>
    public string Text
    {
        get
        {
            var lines = new List<string> { "Saved selection", CreatedAt.ToLocalTime().ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture) };
            lines.Add(Reason == "recorded" ? "The selection reached the server. Your later edits are kept here." : "The selection could not be sent. Its changes are kept here.");
            foreach (var row in Tasks)
            {
                lines.Add(row.StrOr("title").Length > 0 ? row.StrOr("title") : "Untitled task");
                lines.Add(Row.Completed(row) ? "Completed" : "Open");
                foreach (var key in new[] { "description", "due_date", "due_time", "deadline_date" })
                    if (row.StrOr(key).Length > 0) lines.Add(row.StrOr(key));
            }
            foreach (var item in Original.Items)
                foreach (var key in new[] { "title", "description" })
                    if (item.Fields.StrOr(key).Length > 0) lines.Add("Saved text: " + item.Fields.StrOr(key));
            foreach (var edit in Edits)
                foreach (var key in new[] { "title", "description" })
                    if (edit.Fields.StrOr(key).Length > 0) lines.Add("Later saved text: " + edit.Fields.StrOr(key));
            foreach (var row in Conversations)
                if (ConversationOutbox.Comment(row) is { } change && !string.IsNullOrWhiteSpace(change.Body)) lines.Add("Comment draft: " + change.Body);
            return string.Join("\n\n", lines);
        }
    }

    // ------------------------------------------------------------------ persistence

    public JsonObject ToJson() => new()
    {
        ["id"] = Id, ["created"] = CreatedAt.ToUnixTimeMilliseconds(), ["reason"] = Reason, ["original"] = Original.ToJson(),
        ["tasks"] = new JsonArray(Tasks.Select(t => (JsonNode?)t.Clone()).ToArray()), ["edits"] = new JsonArray(Edits.Select(e => (JsonNode?)e.ToJson()).ToArray()),
        ["conversations"] = new JsonArray(Conversations.Select(c => (JsonNode?)c.Clone()).ToArray()),
    };

    public static TeamBatchRecoveryDraft? FromJson(JsonObject? o)
    {
        if (o is null || o.Str("id") is not { } id || o.Str("reason") is not { } reason || TeamTaskBatch.FromJson(o.Obj("original")) is not { } original || o.Long("created") is not { } created) return null;
        return new TeamBatchRecoveryDraft(id, DateTimeOffset.FromUnixTimeMilliseconds(created), reason, original,
            (o.Arr("tasks") ?? []).OfType<JsonObject>(), (o.Arr("edits") ?? []).OfType<JsonObject>().Select(Mutation.FromJson), (o.Arr("conversations") ?? []).OfType<JsonObject>());
    }

    // ------------------------------------------------------------------ what a draft may take

    /// <summary>What keeping the edits does to the local rows: which queue entries and drafts leave, and the rows the synced result then replaces.</summary>
    public sealed class Plan
    {
        public TeamBatchRecoveryDraft Draft { get; }
        readonly TeamTaskBatch _batch;
        readonly bool _dropsHeader;
        internal Plan(TeamBatchRecoveryDraft draft, TeamTaskBatch batch, bool dropsHeader) { Draft = draft; _batch = batch; _dropsHeader = dropsHeader; }

        /// <summary>The local rows after keeping: the parked edits and comment drafts are gone and the covered rows are back to what the saved action made of them.</summary>
        public Snapshot Parking(Snapshot snapshot)
        {
            var result = snapshot.Clone();
            var ids = Draft.Edits.Select(e => e.Id).ToHashSet();
            var outbox = Draft.Conversations.Select(c => c.Id()).ToHashSet();
            result.Pending.RemoveAll(m => ids.Contains(m.Id) || (_dropsHeader && m.Id == Draft.Original.RequestId));
            if (result.Tables.ContainsKey(ConversationOutbox.Table)) result.Tables[ConversationOutbox.Table].RemoveAll(r => outbox.Contains(r.Id()));
            // The covered rows go back to what the saved action made of them: every parked edit's fields return to the value it started from.
            var rows = result.RowsOf("tasks").ToList();
            var reverted = new HashSet<string>();
            foreach (var edit in Draft.Edits.Where(e => e.Method == Mutation.Patch && e.Baseline is not null))
            {
                var i = rows.FindIndex(r => string.Equals(r.Id(), edit.RecordId, StringComparison.OrdinalIgnoreCase));
                if (i < 0) continue;
                var row = rows[i].Clone();
                foreach (var (key, _) in edit.Fields)
                    if (reverted.Add(edit.RecordId + "|" + key)) row[key] = edit.Baseline![key]?.DeepClone();
                rows[i] = row;
            }
            result.Tables["tasks"] = rows;
            return result;
        }
    }

    /// <summary>
    /// The draft for a completion batch whose result is recorded: later edits of its tasks and next occurrences, and the comment drafts on them.
    /// Null when there is nothing to keep, or a later shared command also touches those rows (that needs its own review).
    /// </summary>
    public static Plan? ForRecorded(TeamTaskBatch.ReviewResult review, Snapshot local, DateTimeOffset? now = null)
    {
        var batch = review.Batch;
        if (!review.IsRecorded || !batch.IsCompletion || local.Pending.FirstOrDefault()?.Batch is not { } head || head.RequestId != batch.RequestId) return null;
        var covered = batch.Completions.SelectMany(c => new[] { c.Source.Id(), c.Proposed?.Id() }).Where(i => i is not null).Select(i => i!).ToHashSet();
        var edits = new List<Mutation>();
        foreach (var change in local.Pending.Skip(1))
        {
            if (change.IsTeamHeader)
            {
                if (change.Batch is { } other && (other.Items.Any(i => covered.Contains(i.RecordId)) || other.Completions.Any(c => covered.Contains(c.Source.Id())))) return null;
                if (change.Completion is { } one && covered.Contains(one.Source.Id())) return null;
                continue;
            }
            if (change.Table == "tasks" && covered.Contains(change.RecordId)) edits.Add(change);
        }
        var comments = local.RowsOf(ConversationOutbox.Table).Where(r => ConversationOutbox.Comment(r) is { } c && covered.Contains(c.TaskId)).ToList();
        if (edits.Count == 0 && comments.Count == 0) return null;
        var rows = local.RowsOf("tasks").Where(r => covered.Contains(r.Id())).ToList();
        var draft = new TeamBatchRecoveryDraft(Rec.NewId(), now ?? DateTimeOffset.UtcNow, "recorded", batch, rows, edits, comments);
        try { draft.Validate(); } catch (BackendException) { return null; }
        return new Plan(draft, batch, dropsHeader: false);
    }

    /// <summary>The draft for an edit, delete or restore batch that could not be sent: its own changes, kept so the synced tasks can take their place.</summary>
    public static Plan? ForConflict(TeamTaskBatch batch, Snapshot local, DateTimeOffset? now = null)
    {
        if (batch.IsCompletion || local.Pending.FirstOrDefault()?.Batch is not { } head || head.RequestId != batch.RequestId) return null;
        var rows = new List<JsonObject>();
        foreach (var item in batch.Items)
        {
            var row = local.RowsOf("tasks").FirstOrDefault(r => r.Id() == item.RecordId) ?? item.Baseline?.Clone();
            if (row is null) continue;
            if (batch.Operation == TeamBatchOperation.Edit) foreach (var (key, value) in item.Fields) row[key] = value?.DeepClone();
            rows.Add(row);
        }
        var draft = new TeamBatchRecoveryDraft(Rec.NewId(), now ?? DateTimeOffset.UtcNow, "conflict", batch, rows, [], []);
        try { draft.Validate(); } catch (BackendException) { return null; }
        return new Plan(draft, batch, dropsHeader: true);
    }
}

/// <summary>
/// The shelf of saved selection drafts (like <see cref="TeamCompletionDraftVault"/>): at most 20, no automatic expiry, one account and server, the whole
/// shelf one entry of the encrypted <see cref="TeamCommandVault"/>, read back after every write.
/// </summary>
public sealed class TeamBatchRecoveryVault(TeamCommandVault vault, string account, string origin)
{
    public const string StoragePrefix = "team-batch-recovery-v1.";
    public const int MaximumStoredBytes = 66_000_000;
    static readonly object Gate = new();

    public string Account => account;
    public string Origin => origin;

    public static TeamBatchRecoveryVault Over(ISecretVault secrets, string account, string origin) => new(new TeamCommandVault(secrets, StoragePrefix, MaximumStoredBytes), account, origin);

    List<TeamBatchRecoveryDraft> Read(out string? json)
    {
        json = vault.Pending(account, origin);
        if (json is null) return [];
        try
        {
            var root = Rec.ParseObject(json);
            if (root.Long("version") != 1 || root.Arr("drafts") is not { } array || array.Count > TeamBatchRecoveryDraft.MaximumDrafts) throw TeamBatchRecoveryDraft.Invalid;
            var drafts = new List<TeamBatchRecoveryDraft>();
            foreach (var node in array)
            {
                var draft = TeamBatchRecoveryDraft.FromJson(node as JsonObject) ?? throw TeamBatchRecoveryDraft.Invalid;
                draft.Validate();
                if (draft.Account != account || draft.Origin != origin || drafts.Any(d => d.Id == draft.Id)) throw TeamBatchRecoveryDraft.Invalid;
                drafts.Add(draft);
            }
            return drafts;
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { throw TeamBatchRecoveryDraft.Invalid; }
    }

    void Write(List<TeamBatchRecoveryDraft> next, string? old)
    {
        if (next.Count == 0)
        {
            if (old is not null) vault.Clear(account, origin, old);
            return;
        }
        var json = Rec.Text(new JsonObject { ["version"] = 1, ["drafts"] = new JsonArray(next.Select(d => (JsonNode?)d.ToJson()).ToArray()) });
        if (Encoding.UTF8.GetByteCount(json) > MaximumStoredBytes) throw new BackendException(BackendErrorKind.InvalidRequest, "Saved drafts reached their storage limit. Your draft is kept.");
        if (old is null) vault.Begin(account, origin, json); else if (old != json) vault.Replace(account, origin, old, json);
        if (vault.Pending(account, origin) != json) throw TeamBatchRecoveryDraft.Invalid;
    }

    public IReadOnlyList<TeamBatchRecoveryDraft> Entries() { lock (Gate) return Read(out _).OrderByDescending(d => d.CreatedAt).ToList(); }

    /// <summary>Saves a draft. The same work saved again returns the existing draft; a full shelf refuses and keeps everything.</summary>
    public TeamBatchRecoveryDraft Save(TeamBatchRecoveryDraft draft)
    {
        lock (Gate)
        {
            draft.Validate();
            if (draft.Account != account || draft.Origin != origin) throw TeamBatchRecoveryDraft.Invalid;
            var drafts = Read(out var old);
            if (drafts.FirstOrDefault(d => d.SameWork(draft)) is { } existing) return existing;
            if (drafts.Count >= TeamBatchRecoveryDraft.MaximumDrafts || drafts.Any(d => d.Id == draft.Id)) throw new BackendException(BackendErrorKind.InvalidRequest, TeamBatchRecoveryDraft.FullMessage);
            drafts.Add(draft);
            Write(drafts, old);
            return Read(out _).First(d => d.Id == draft.Id);
        }
    }

    public void Remove(string id)
    {
        lock (Gate)
        {
            var drafts = Read(out var old);
            if (drafts.RemoveAll(d => d.Id == id.ToLowerInvariant()) == 0) throw TeamBatchRecoveryDraft.Invalid;
            Write(drafts, old);
        }
    }

    public void RemoveAll() { lock (Gate) vault.RemoveAccount(account, origin); }
}
