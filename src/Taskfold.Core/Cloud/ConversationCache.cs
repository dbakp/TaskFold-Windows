using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Merge rules for cached <c>task_comments</c> and <c>task_mentions</c> rows inside a <see cref="Snapshot"/>.</summary>
public static class ConversationCache
{
    /// <summary>
    /// Inserts or replaces a row; an older revision never replaces a newer one, and at an equal revision a cleared
    /// author (account deletion) stays cleared. Unsupported rows are ignored.
    /// </summary>
    public static void Upsert(JsonObject incoming, string table, Snapshot snapshot)
    {
        var supported = (table == SharedComment.Table && SharedComment.TryParse(incoming) is not null) || (table == SharedMention.Table && SharedMention.TryParse(incoming) is not null);
        if (!supported) return;
        var revision = SharedWire.Integer(incoming["revision"]) ?? 0;
        var rows = snapshot.Rows(table);
        var i = rows.FindIndex(r => string.Equals(r.Id(), incoming.Id(), StringComparison.OrdinalIgnoreCase));
        if (i < 0) { rows.Add(incoming.Clone()); return; }
        var old = rows[i];
        var prior = SharedWire.Integer(old["revision"]) ?? 0;
        if (revision < prior) return;
        var row = incoming.Clone();
        if (table == SharedComment.Table && revision == prior && old.IsNull("author_id") && old.ContainsKey("author_id")) row["author_id"] = null;
        rows[i] = row;
    }

    /// <summary>The live task a comment belongs to (same id, generation and project, and the project is readable), else null.</summary>
    public static JsonObject? Accessible(SharedComment comment, Snapshot snapshot)
    {
        if (!snapshot.Rows("projects").Any(p => p.Id().ToLowerInvariant() == comment.ProjectId)) return null;
        return snapshot.Rows("tasks").FirstOrDefault(t => t.Id().ToLowerInvariant() == comment.TaskId
            && t.StrOr("task_generation").ToLowerInvariant() == comment.TaskGeneration && t.StrOr("project_id").ToLowerInvariant() == comment.ProjectId);
    }

    /// <summary>
    /// Drops cached comments whose task or project is no longer readable, and mentions whose comment is gone or deleted.
    /// Rows this client does not understand stay (recoverable, never shown). Clears the cached inbox views when anything was removed.
    /// </summary>
    public static void Prune(Snapshot snapshot)
    {
        if (!snapshot.Tables.ContainsKey(SharedComment.Table) && !snapshot.Tables.ContainsKey(SharedMention.Table)) return;
        var priorMentions = snapshot.Tables.TryGetValue(SharedMention.Table, out var pm) ? pm.Count : 0;
        var before = snapshot.Tables.TryGetValue(SharedComment.Table, out var bc) ? bc.ToList() : [];
        snapshot.Tables[SharedComment.Table] = before.Where(row => SharedComment.TryParse(row) is not { } v || Accessible(v, snapshot) is not null).ToList();
        var live = snapshot.Tables[SharedComment.Table].Select(SharedComment.TryParse).Where(c => c is { IsDeleted: false }).Select(c => c!.Id).ToHashSet();
        if (snapshot.Tables.TryGetValue(SharedMention.Table, out var mentions))
            mentions.RemoveAll(row => SharedMention.TryParse(row) is { } m && !live.Contains(m.CommentId));
        var now = snapshot.Tables.TryGetValue(SharedMention.Table, out var nm) ? nm.Count : 0;
        if (before.Count != snapshot.Tables[SharedComment.Table].Count || priorMentions != now)
            if (snapshot.Tables.TryGetValue(ConversationOutbox.ViewsTable, out var views)) views.RemoveAll(v => v.Id().StartsWith("inbox", StringComparison.Ordinal) || v.Id() == "summary");
    }

    /// <summary>A task's visible discussion from the cache: not deleted, oldest first (ties by id).</summary>
    public static List<SharedComment> Comments(Snapshot snapshot, JsonObject task)
        => snapshot.Rows(SharedComment.Table).Select(SharedComment.TryParse).OfType<SharedComment>()
            .Where(c => c.TaskId == task.Id().ToLowerInvariant() && c.TaskGeneration == task.StrOr("task_generation").ToLowerInvariant()
                && c.ProjectId == task.StrOr("project_id").ToLowerInvariant() && !c.IsDeleted)
            .OrderBy(c => c.CreatedAt, Comparer<(DateTimeOffset Second, string Fraction)>.Create(SharedWire.Compare)).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();

    /// <summary>The account's cached mentions, newest first (ties by larger id first).</summary>
    public static List<SharedMention> Mentions(Snapshot snapshot, string account)
        => snapshot.Rows(SharedMention.Table).Select(SharedMention.TryParse).OfType<SharedMention>()
            .Where(m => m.RecipientId == account.ToLowerInvariant())
            .OrderByDescending(m => m.CreatedAt, Comparer<(DateTimeOffset Second, string Fraction)>.Create(SharedWire.Compare)).ThenByDescending(m => m.Id, StringComparer.Ordinal).ToList();

    /// <summary>The scope key of a task's discussion page state.</summary>
    public static string Scope(JsonObject task) => "thread:" + task.Id().ToLowerInvariant() + ":" + task.StrOr("task_generation").ToLowerInvariant();
}

/// <summary>
/// Separate from task mutations: unsent comments and mention choices wait here (table <c>_conversation_outbox</c>) so a blocked
/// conversation never discards or rewrites authored intent. The device-local recovery context for team mentions is not ported.
/// </summary>
public static class ConversationOutbox
{
    /// <summary>Local table of queued conversation intents.</summary>
    public const string Table = "_conversation_outbox";
    /// <summary>Local table of per-scope paging state and the mention summary.</summary>
    public const string ViewsTable = "_conversation_views";
    /// <summary>Allowed row states.</summary>
    public static readonly IReadOnlySet<string> States = new HashSet<string> { "pending", "draft", "conflict", "unavailable", "archived", "forbidden", "recipients_changed" };

    /// <summary>The queued rows of one account.</summary>
    public static List<JsonObject> Rows(Snapshot snapshot, string account)
        => snapshot.Rows(Table).Where(r => string.Equals(r.StrOr("account"), account, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>The comment intent of a row, or null.</summary>
    public static SharedCommentChange? Comment(JsonObject row)
    {
        try { return row.Obj("intent") is { } i ? SharedCommentChange.FromRecord(i) : null; } catch (BackendException) { return null; }
    }

    /// <summary>The mention intent of a row, or null.</summary>
    public static SharedMentionChange? Mention(JsonObject row)
    {
        try { return row.Obj("intent") is { } i ? SharedMentionChange.FromRecord(i) : null; } catch (BackendException) { return null; }
    }

    /// <summary>Whether a row is a well-formed version-1 outbox row.</summary>
    public static bool Valid(JsonObject row)
    {
        if (!Rec.Same(row["version"], JsonValue.Create(1)) || !Guid.TryParseExact(row.Id(), "D", out _) || !States.Contains(row.StrOr("state")) || SharedWire.Instant(row.Str("created_at")) is null) return false;
        if (Comment(row) is { } c) return row.Id() == c.OperationId && row.Str("account") == c.Account;
        if (Mention(row) is { } m) return row.Id() == m.OperationId && row.Str("account") == m.Account;
        return false;
    }

    /// <summary>
    /// Queues an intent (state <c>pending</c>). Re-queuing the identical intent is a no-op; the same operation with different content,
    /// or a second pending intent for the same comment or mention, is refused with <see cref="InvalidOperationException"/>.
    /// </summary>
    public static void Enqueue(JsonObject intent, Snapshot snapshot, DateTimeOffset now)
    {
        var row = new JsonObject
        {
            ["id"] = intent["operation_id"]?.DeepClone(), ["version"] = 1, ["account"] = intent["account"]?.DeepClone(), ["intent"] = intent.Clone(),
            ["state"] = "pending", ["created_at"] = Stamp(now),
        };
        if (!Valid(row)) throw new InvalidOperationException("This conversation change needs a valid account and identity.");
        var existing = snapshot.Rows(Table);
        if (existing.FirstOrDefault(r => r.Id() == row.Id()) is { } previous)
        {
            if (!Rec.Same(previous["intent"], row["intent"]) || !Rec.Same(previous["account"], row["account"])) throw new InvalidOperationException("This attempt no longer matches its saved change.");
            return;
        }
        string? Entity(JsonObject r) => Comment(r)?.CommentId ?? Mention(r)?.MentionId;
        if (existing.Any(r => r.StrOr("account") == row.StrOr("account") && Rec.Same(r.Obj("intent")?["kind"], intent["kind"]) && Entity(r) == Entity(row)))
            throw new InvalidOperationException("Review the saved change for this conversation first.");
        existing.Add(row);
    }

    /// <summary>Removes a queued row.</summary>
    public static void Remove(string id, string account, Snapshot snapshot) => snapshot.Rows(Table).RemoveAll(r => r.Id() == id && r.StrOr("account") == account);

    /// <summary>Sets a queued row's state (ignored for an unknown state or row).</summary>
    public static void SetState(string id, string account, string state, Snapshot snapshot)
    {
        if (!States.Contains(state)) return;
        if (snapshot.Rows(Table).FirstOrDefault(r => r.Id() == id && r.StrOr("account") == account) is { } row) row["state"] = state;
    }

    /// <summary>Applies a verified comment reply: caches the server's current row, then drops the intent (saved) or parks it in the reply's state.</summary>
    public static void Apply(SharedCommentReply reply, SharedCommentChange change, Snapshot snapshot)
    {
        if (!Rows(snapshot, change.Account).Any(r => r.Id() == change.OperationId && Comment(r) is { } c && c.SameAs(change))) return;
        if (reply.Current is { } current) ConversationCache.Upsert(current.Row, SharedComment.Table, snapshot);
        if (reply.Status == SharedCommentStatus.Saved) Remove(change.OperationId, change.Account, snapshot);
        else SetState(change.OperationId, change.Account, SharedCommentStatuses.Word(reply.Status), snapshot);
    }

    /// <summary>Applies a verified mention reply: caches the server's current mention and drops the intent (a newer server state wins).</summary>
    public static void Apply(SharedMentionReply reply, SharedMentionChange change, Snapshot snapshot)
    {
        if (!Rows(snapshot, change.Account).Any(r => r.Id() == change.OperationId && Mention(r) is { } m && m.SameAs(change))) return;
        if (reply.Current is { } current) ConversationCache.Upsert(current.Row, SharedMention.Table, snapshot);
        Remove(change.OperationId, change.Account, snapshot);
    }

    /// <summary>Millisecond-precision UTC instant (<c>yyyy-MM-ddTHH:mm:ss.fffZ</c>), as TaskActivity.stamp writes it.</summary>
    public static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// Restoring a backup brings shared text back as historical task content only: never authenticated rows, never replayed
/// receipts, never new mentions.
/// </summary>
public static class ConversationArchive
{
    /// <summary>The task's own legacy comments plus archived copies of its shared comments and unsent drafts (deduplicated, ids made unique).</summary>
    public static List<JsonNode?> Comments(JsonObject task, IReadOnlyDictionary<string, List<JsonObject>> tables)
    {
        var values = (task.Arr("comments") ?? []).Select(n => n?.DeepClone()).ToList();
        var ids = new HashSet<string>(values.Select(v => v is JsonObject o ? o.Str("id") : null).OfType<string>());
        void Append(JsonObject fields, string archiveKey)
        {
            if (values.Any(v => v is JsonObject o && Rec.Same(o[archiveKey], fields[archiveKey]))) return;
            var baseId = fields.StrOr("id"); var id = baseId; var suffix = 1;
            while (!ids.Add(id)) { id = baseId + "-" + suffix; suffix++; }
            fields["id"] = id; values.Add(fields);
        }
        var taskId = task.Id().ToLowerInvariant(); var generation = task.StrOr("task_generation").ToLowerInvariant(); var project = task.StrOr("project_id").ToLowerInvariant();
        foreach (var row in tables.TryGetValue(SharedComment.Table, out var cs) ? cs : [])
        {
            if (SharedComment.TryParse(row) is not { IsDeleted: false } c || c.TaskId != taskId || c.TaskGeneration != generation || c.ProjectId != project) continue;
            Append(new JsonObject
            {
                ["id"] = "shared-archive-" + c.Id, ["text"] = c.Body, ["authorName"] = "Archived shared comment", ["authorId"] = c.AuthorId,
                ["createdAt"] = row["created_at"]?.DeepClone(), ["sharedCommentArchive"] = row.Clone(),
            }, "sharedCommentArchive");
        }
        foreach (var row in tables.TryGetValue(ConversationOutbox.Table, out var os) ? os : [])
        {
            if (ConversationOutbox.Comment(row) is not { Deleting: false } change || change.TaskId != taskId || change.TaskGeneration != generation || change.ProjectId != project) continue;
            Append(new JsonObject
            {
                ["id"] = "unsent-archive-" + change.OperationId, ["text"] = change.Body, ["authorName"] = "Unsent comment draft",
                ["createdAt"] = row["created_at"]?.DeepClone(), ["sharedDraftArchive"] = row["intent"]?.DeepClone(),
            }, "sharedDraftArchive");
        }
        return values;
    }
}
