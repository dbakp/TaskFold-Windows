using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Strict wire checks for shared conversations: identities, revisions and instants (SharedComments.swift SharedWire).</summary>
public static class SharedWire
{
    /// <summary>Largest revision a JSON number can carry exactly (2^53 - 1).</summary>
    public const long MaximumRevision = 9_007_199_254_740_991;
    const string ZeroGeneration = "00000000-0000-0000-0000-000000000000";
    static readonly Regex InstantShape = new(@"^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.(\d+))?(Z|[+-]\d{2}:?\d{2})$", RegexOptions.CultureInvariant);

    /// <summary>The lower-cased canonical form of a hyphenated UUID string, or null.</summary>
    public static string? Id(JsonNode? value)
        => value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 36 && Guid.TryParseExact(s, "D", out var g) ? g.ToString("D").ToLowerInvariant() : null;

    /// <summary>A real task generation: a UUID that is not the all-zero placeholder.</summary>
    public static bool Generation(JsonNode? value) => Id(value) is { } id && id != ZeroGeneration;

    /// <summary>A non-negative integral JSON number up to 2^53 - 1 (the Mac's <c>TaskActivity.integer</c>), else null.</summary>
    public static long? Integer(JsonNode? value)
    {
        if (value is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return null;
        if (!decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return null;
        return d >= 0 && d <= MaximumRevision && decimal.Truncate(d) == d ? (long)d : null;
    }

    /// <summary>A revision: a positive integer (or zero when <paramref name="zero"/>).</summary>
    public static long? Revision(JsonNode? value, bool zero = false) => Integer(value) is { } n && (zero || n > 0) ? n : null;

    /// <summary>A recipient list: at most 25 UUIDs, all valid. Returns them lower-cased, in order.</summary>
    public static List<string>? Ids(JsonNode? value)
    {
        if (value is not JsonArray raw || raw.Count > 25) return null;
        var result = new List<string>();
        foreach (var item in raw) { if (Id(item) is { } id) result.Add(id); else return null; }
        return result;
    }

    /// <summary>
    /// Parses a timestamp the strict way the Mac does: <c>yyyy-MM-ddTHH:mm:ss[.fraction](Z|±hh:mm)</c>. Returns the whole-second
    /// instant and the original fraction digits (so microseconds keep their order).
    /// </summary>
    public static (DateTimeOffset Second, string Fraction)? Instant(string? raw)
    {
        if (raw is null) return null;
        var m = InstantShape.Match(raw);
        if (!m.Success) return null;
        var zone = m.Groups[3].Value;
        if (zone != "Z" && !zone.Contains(':')) zone = zone[..3] + ":" + zone[3..];
        if (!DateTimeOffset.TryParseExact(m.Groups[1].Value + (zone == "Z" ? "+00:00" : zone), "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out var whole)) return null;
        return (whole.ToUniversalTime(), m.Groups[2].Success ? m.Groups[2].Value : "");
    }

    /// <summary>Orders two parsed instants: by second, then by the fraction as a decimal.</summary>
    public static int Compare((DateTimeOffset Second, string Fraction) a, (DateTimeOffset Second, string Fraction) b)
    {
        var c = a.Second.CompareTo(b.Second);
        if (c != 0) return c;
        var width = Math.Max(a.Fraction.Length, b.Fraction.Length);
        return string.CompareOrdinal(a.Fraction.PadRight(width, '0'), b.Fraction.PadRight(width, '0'));
    }

    internal static bool HasNul(string s) => s.Contains('\0');

    internal static BackendException InvalidChange => BackendException.Invalid("This saved conversation change cannot be sent. Review it before trying again.");
    internal static BackendException InvalidReply => new(BackendErrorKind.Rejected, "This conversation response could not be verified. Refresh before trying again.");

    internal static JsonObject Reply(string text)
    {
        try { return Rec.Parse(text) as JsonObject ?? throw new FormatException(); }
        catch (Exception e) when (e is FormatException or JsonException) { throw InvalidReply; }
    }

    internal static long? Acknowledged(JsonObject row, string operation, long expected, long current)
    {
        if (Id(row["operation_id"]) != operation || Revision(row["acknowledged_revision"]) is not { } ack || ack > current) return null;
        var ok = expected == 0 ? ack == 1 : ack >= expected && ack <= Math.Min(MaximumRevision, expected + 1);
        return ok ? ack : null;
    }
}

/// <summary>One shared comment row (<c>task_comments</c>), validated strictly; unknown columns are kept in <see cref="Row"/>.</summary>
public sealed class SharedComment
{
    /// <summary>Table name.</summary>
    public const string Table = "task_comments";
    static readonly string[] Required = ["id", "task_id", "task_generation", "project_id", "author_id", "body", "mention_ids", "revision", "created_at", "updated_at", "deleted_at"];

    /// <summary>The raw row.</summary>
    public JsonObject Row { get; }
    /// <summary>Creation time (edits do not move it).</summary>
    public (DateTimeOffset Second, string Fraction) CreatedAt { get; }
    /// <summary>Whether this is a tombstone.</summary>
    public bool IsDeleted { get; }

    SharedComment(JsonObject row, (DateTimeOffset, string) created, bool deleted) { Row = row; CreatedAt = created; IsDeleted = deleted; }

    /// <summary>Lower-cased id.</summary>
    public string Id => Row.Id().ToLowerInvariant();
    /// <summary>Lower-cased task id.</summary>
    public string TaskId => Row.StrOr("task_id").ToLowerInvariant();
    /// <summary>Lower-cased task generation.</summary>
    public string TaskGeneration => Row.StrOr("task_generation").ToLowerInvariant();
    /// <summary>Lower-cased project id.</summary>
    public string ProjectId => Row.StrOr("project_id").ToLowerInvariant();
    /// <summary>Author, or null once the account was removed.</summary>
    public string? AuthorId => Row.IsNull("author_id") ? null : Row.StrOr("author_id").ToLowerInvariant();
    /// <summary>The text (empty for a tombstone).</summary>
    public string Body => Row.StrOr("body");
    /// <summary>Mentioned people, lower-cased.</summary>
    public List<string> MentionIds => Row.Arr("mention_ids")?.Select(n => (n?.ToString() ?? "").ToLowerInvariant()).ToList() ?? [];
    /// <summary>Revision, at least 1.</summary>
    public long Revision => SharedWire.Revision(Row["revision"])!.Value;

    /// <summary>Validates a row; null when it is not a supported shared comment.</summary>
    public static SharedComment? TryParse(JsonObject row)
    {
        if (!Required.All(row.ContainsKey)) return null;
        if (!new[] { "id", "task_id", "task_generation", "project_id" }.All(k => SharedWire.Id(row[k]) is not null)) return null;
        if (!SharedWire.Generation(row["task_generation"])) return null;
        if (!(row.IsNull("author_id") || SharedWire.Id(row["author_id"]) is not null)) return null;
        if (row["body"] is not JsonValue bv || !bv.TryGetValue<string>(out var body) || Encoding.UTF8.GetByteCount(body) > 16000 || SharedWire.HasNul(body)) return null;
        if (SharedWire.Ids(row["mention_ids"]) is not { } people || people.Distinct().Count() != people.Count) return null;
        if (SharedWire.Revision(row["revision"]) is null) return null;
        if (SharedWire.Instant(row.Str("created_at")) is not { } created || SharedWire.Instant(row.Str("updated_at")) is null) return null;
        var deleted = !row.IsNull("deleted_at");
        if (deleted && SharedWire.Instant(row.Str("deleted_at")) is null) return null;
        if (deleted ? !(body.Length == 0 && people.Count == 0) : body.Length == 0) return null;
        return new SharedComment(row, created, deleted);
    }
}

/// <summary>One mention row (<c>task_mentions</c>): a notification for a recipient, with a read marker.</summary>
public sealed class SharedMention
{
    /// <summary>Table name.</summary>
    public const string Table = "task_mentions";
    static readonly string[] Required = ["id", "comment_id", "recipient_id", "revision", "created_at", "read_at"];

    /// <summary>The raw row.</summary>
    public JsonObject Row { get; }
    /// <summary>Creation time.</summary>
    public (DateTimeOffset Second, string Fraction) CreatedAt { get; }
    /// <summary>Whether the recipient has read it.</summary>
    public bool IsRead { get; }

    SharedMention(JsonObject row, (DateTimeOffset, string) created, bool read) { Row = row; CreatedAt = created; IsRead = read; }

    /// <summary>Lower-cased id.</summary>
    public string Id => Row.Id().ToLowerInvariant();
    /// <summary>Lower-cased comment id.</summary>
    public string CommentId => Row.StrOr("comment_id").ToLowerInvariant();
    /// <summary>Lower-cased recipient id.</summary>
    public string RecipientId => Row.StrOr("recipient_id").ToLowerInvariant();
    /// <summary>Revision, at least 1.</summary>
    public long Revision => SharedWire.Revision(Row["revision"])!.Value;

    /// <summary>Validates a row; null when unsupported.</summary>
    public static SharedMention? TryParse(JsonObject row)
    {
        if (!Required.All(row.ContainsKey)) return null;
        if (!new[] { "id", "comment_id", "recipient_id" }.All(k => SharedWire.Id(row[k]) is not null)) return null;
        if (SharedWire.Revision(row["revision"]) is null || SharedWire.Instant(row.Str("created_at")) is not { } created) return null;
        var read = !row.IsNull("read_at");
        if (read && SharedWire.Instant(row.Str("read_at")) is null) return null;
        return new SharedMention(row, created, read);
    }
}

/// <summary>
/// A durable comment write intent (<c>kind = "comment"</c>, version 1). Only the explicit RPC arguments are ever sent; account,
/// author names and legacy metadata cannot leak into writes. Mentioned people are normalised to a sorted, de-duplicated set.
/// </summary>
public sealed class SharedCommentChange
{
    static readonly string[] RequiredKeys = ["version", "kind", "account", "operation_id", "comment_id", "task_id", "task_generation", "project_id", "expected_revision", "body", "mention_ids", "delete"];
    static readonly string[] IdKeys = ["account", "operation_id", "comment_id", "task_id", "task_generation", "project_id"];

    /// <summary>The normalised intent record.</summary>
    public JsonObject Record { get; }
    SharedCommentChange(JsonObject record) => Record = record;

    /// <summary>Account that authored the intent.</summary>
    public string Account => Record.StrOr("account");
    /// <summary>Idempotency key of the write.</summary>
    public string OperationId => Record.StrOr("operation_id");
    /// <summary>Comment id.</summary>
    public string CommentId => Record.StrOr("comment_id");
    /// <summary>Task id.</summary>
    public string TaskId => Record.StrOr("task_id");
    /// <summary>Task generation.</summary>
    public string TaskGeneration => Record.StrOr("task_generation");
    /// <summary>Project id.</summary>
    public string ProjectId => Record.StrOr("project_id");
    /// <summary>The revision the author saw (0 for a new comment).</summary>
    public long ExpectedRevision => SharedWire.Revision(Record["expected_revision"], zero: true)!.Value;
    /// <summary>Comment text.</summary>
    public string Body => Record.StrOr("body");
    /// <summary>Mentioned people (sorted).</summary>
    public List<string> MentionIds => Record.Arr("mention_ids")?.Select(n => n?.ToString() ?? "").ToList() ?? [];
    /// <summary>True when this removes the comment.</summary>
    public bool Deleting => Record.Bool("delete");

    /// <summary>Builds an intent; throws <see cref="BackendException"/> (InvalidRequest) when it is not a valid one.</summary>
    public static SharedCommentChange Create(string account, string taskId, string taskGeneration, string projectId, string? commentId = null,
        long expectedRevision = 0, string body = "", IEnumerable<string>? mentionIds = null, bool deleting = false, string? operationId = null)
        => FromRecord(new JsonObject
        {
            ["version"] = 1, ["kind"] = "comment", ["account"] = account, ["operation_id"] = operationId ?? Rec.NewId(),
            ["comment_id"] = commentId ?? Rec.NewId(), ["task_id"] = taskId, ["task_generation"] = taskGeneration, ["project_id"] = projectId,
            ["expected_revision"] = expectedRevision, ["body"] = body, ["mention_ids"] = Rec.ArrayOf(mentionIds ?? []), ["delete"] = deleting,
        });

    /// <summary>Validates a saved record (exactly the version-1 keys) and normalises it.</summary>
    public static SharedCommentChange FromRecord(JsonObject raw)
    {
        if (!raw.Select(k => k.Key).ToHashSet().SetEquals(RequiredKeys) || !Rec.Same(raw["version"], JsonValue.Create(1)) || raw.Str("kind") != "comment"
            || !IdKeys.All(k => SharedWire.Id(raw[k]) is not null) || !SharedWire.Generation(raw["task_generation"])
            || SharedWire.Revision(raw["expected_revision"], zero: true) is not { } revision
            || raw["delete"] is not JsonValue dv || (dv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            || raw["body"] is not JsonValue bv || !bv.TryGetValue<string>(out var body)
            || Encoding.UTF8.GetByteCount(body) > 16000 || SharedWire.HasNul(body) || SharedWire.Ids(raw["mention_ids"]) is not { } people)
            throw SharedWire.InvalidChange;
        var deleting = raw.Bool("delete");
        if (deleting ? !(revision > 0 && body.Length == 0 && people.Count == 0) : body.Trim().Length == 0) throw SharedWire.InvalidChange;
        var normalized = raw.Clone();
        foreach (var key in IdKeys) normalized[key] = SharedWire.Id(raw[key]);
        normalized["mention_ids"] = Rec.ArrayOf(people.Distinct().OrderBy(x => x, StringComparer.Ordinal));
        return new SharedCommentChange(normalized);
    }

    /// <summary>The <c>taskfold_write_comment</c> arguments (and nothing else).</summary>
    public JsonObject Payload() => new()
    {
        ["_operation_id"] = Record["operation_id"]?.DeepClone(), ["_comment_id"] = Record["comment_id"]?.DeepClone(), ["_task_id"] = Record["task_id"]?.DeepClone(),
        ["_task_generation"] = Record["task_generation"]?.DeepClone(), ["_project_id"] = Record["project_id"]?.DeepClone(),
        ["_expected_revision"] = Record["expected_revision"]?.DeepClone(), ["_body"] = Record["body"]?.DeepClone(),
        ["_mentions"] = Record["mention_ids"]?.DeepClone(), ["_delete"] = Record["delete"]?.DeepClone(),
    };

    /// <summary>Equal intents carry the same record.</summary>
    public bool SameAs(SharedCommentChange other) => Rec.Same(Record, other.Record);
}

/// <summary>A durable mention read/unread intent (<c>kind = "mention-read"</c>, version 1).</summary>
public sealed class SharedMentionChange
{
    static readonly string[] RequiredKeys = ["version", "kind", "account", "operation_id", "mention_id", "comment_id", "expected_revision", "read"];
    static readonly string[] IdKeys = ["account", "operation_id", "mention_id", "comment_id"];

    /// <summary>The normalised intent record.</summary>
    public JsonObject Record { get; }
    SharedMentionChange(JsonObject record) => Record = record;

    /// <summary>Account that authored the intent.</summary>
    public string Account => Record.StrOr("account");
    /// <summary>Idempotency key.</summary>
    public string OperationId => Record.StrOr("operation_id");
    /// <summary>Mention id.</summary>
    public string MentionId => Record.StrOr("mention_id");
    /// <summary>Comment id.</summary>
    public string CommentId => Record.StrOr("comment_id");
    /// <summary>The mention revision the user saw.</summary>
    public long ExpectedRevision => SharedWire.Revision(Record["expected_revision"])!.Value;
    /// <summary>True to mark read, false to mark unread.</summary>
    public bool Read => Record.Bool("read");

    /// <summary>Builds an intent for a mention addressed to <paramref name="account"/>; throws when it is not.</summary>
    public static SharedMentionChange Create(SharedMention mention, string account, bool read, string? operationId = null)
    {
        if (mention.RecipientId != SharedWire.Id(JsonValue.Create(account))) throw SharedWire.InvalidChange;
        return FromRecord(new JsonObject
        {
            ["version"] = 1, ["kind"] = "mention-read", ["account"] = account, ["operation_id"] = operationId ?? Rec.NewId(),
            ["mention_id"] = mention.Id, ["comment_id"] = mention.CommentId, ["expected_revision"] = mention.Revision, ["read"] = read,
        });
    }

    /// <summary>Validates a saved record and normalises its ids.</summary>
    public static SharedMentionChange FromRecord(JsonObject raw)
    {
        if (!raw.Select(k => k.Key).ToHashSet().SetEquals(RequiredKeys) || !Rec.Same(raw["version"], JsonValue.Create(1)) || raw.Str("kind") != "mention-read"
            || !IdKeys.All(k => SharedWire.Id(raw[k]) is not null) || SharedWire.Revision(raw["expected_revision"]) is null
            || raw["read"] is not JsonValue rv || rv.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            throw SharedWire.InvalidChange;
        var normalized = raw.Clone();
        foreach (var key in IdKeys) normalized[key] = SharedWire.Id(raw[key]);
        return new SharedMentionChange(normalized);
    }

    /// <summary>The <c>taskfold_mark_mention</c> arguments.</summary>
    public JsonObject Payload() => new()
    {
        ["_operation_id"] = Record["operation_id"]?.DeepClone(), ["_mention_id"] = Record["mention_id"]?.DeepClone(),
        ["_expected_revision"] = Record["expected_revision"]?.DeepClone(), ["_read"] = Record["read"]?.DeepClone(),
    };

    /// <summary>Equal intents carry the same record.</summary>
    public bool SameAs(SharedMentionChange other) => Rec.Same(Record, other.Record);
}

/// <summary>What the server said about a write: <c>saved</c>, or why it was not.</summary>
public enum SharedCommentStatus { Saved, Conflict, Unavailable, Archived, Forbidden, RecipientsChanged }

/// <summary>Parses the status word of a reply.</summary>
public static class SharedCommentStatuses
{
    /// <summary>Maps <c>saved|conflict|unavailable|archived|forbidden|recipients_changed</c>; null for anything else.</summary>
    public static SharedCommentStatus? Parse(string? s) => s switch
    {
        "saved" => SharedCommentStatus.Saved, "conflict" => SharedCommentStatus.Conflict, "unavailable" => SharedCommentStatus.Unavailable,
        "archived" => SharedCommentStatus.Archived, "forbidden" => SharedCommentStatus.Forbidden, "recipients_changed" => SharedCommentStatus.RecipientsChanged, _ => null,
    };

    /// <summary>The wire word of a status.</summary>
    public static string Word(SharedCommentStatus s) => s switch { SharedCommentStatus.RecipientsChanged => "recipients_changed", _ => s.ToString().ToLowerInvariant() };
}

/// <summary>A verified answer to a comment write. Construction throws when the reply does not match the request.</summary>
public sealed class SharedCommentReply
{
    /// <summary>Status.</summary>
    public SharedCommentStatus Status { get; }
    /// <summary>The server's current comment (saved and conflict only).</summary>
    public SharedComment? Current { get; }
    /// <summary>The revision that acknowledges this write (saved only).</summary>
    public long? AcknowledgedRevision { get; }

    /// <summary>Verifies <paramref name="row"/> against <paramref name="change"/> (task, generation, project, author, operation, revision, content).</summary>
    public SharedCommentReply(JsonObject row, SharedCommentChange change)
    {
        if (SharedCommentStatuses.Parse(row.Str("status")) is not { } status) throw SharedWire.InvalidReply;
        SharedComment? current = null; long? ack = null;
        if (status is SharedCommentStatus.Saved or SharedCommentStatus.Conflict)
        {
            if (row["current"] is not JsonObject fields || SharedComment.TryParse(fields) is not { } value
                || value.Id != change.CommentId || value.TaskId != change.TaskId || value.TaskGeneration != change.TaskGeneration || value.ProjectId != change.ProjectId
                || !(change.Deleting || value.AuthorId == change.Account)) throw SharedWire.InvalidReply;
            current = value;
            if (status == SharedCommentStatus.Saved)
            {
                if (SharedWire.Acknowledged(row, change.OperationId, change.ExpectedRevision, value.Revision) is not { } revision || (change.Deleting && !value.IsDeleted)) throw SharedWire.InvalidReply;
                if (value.Revision == revision && !change.Deleting
                    && (value.IsDeleted || value.Body != change.Body || !value.MentionIds.ToHashSet().SetEquals(change.MentionIds))) throw SharedWire.InvalidReply;
                ack = revision;
            }
        }
        else if (!row.IsNull("current")) throw SharedWire.InvalidReply;
        Status = status; Current = current; AcknowledgedRevision = ack;
    }
}

/// <summary>A verified answer to a mention read/unread write.</summary>
public sealed class SharedMentionReply
{
    /// <summary>Status (saved, conflict or unavailable).</summary>
    public SharedCommentStatus Status { get; }
    /// <summary>The server's current mention.</summary>
    public SharedMention? Current { get; }
    /// <summary>The acknowledging revision (saved only).</summary>
    public long? AcknowledgedRevision { get; }

    /// <summary>Verifies <paramref name="row"/> against <paramref name="change"/>.</summary>
    public SharedMentionReply(JsonObject row, SharedMentionChange change)
    {
        if (SharedCommentStatuses.Parse(row.Str("status")) is not { } status || status is not (SharedCommentStatus.Saved or SharedCommentStatus.Conflict or SharedCommentStatus.Unavailable)) throw SharedWire.InvalidReply;
        SharedMention? current = null; long? ack = null;
        if (status is SharedCommentStatus.Saved or SharedCommentStatus.Conflict)
        {
            if (row["current"] is not JsonObject fields || SharedMention.TryParse(fields) is not { } value || value.Id != change.MentionId
                || value.CommentId != change.CommentId || value.RecipientId != change.Account) throw SharedWire.InvalidReply;
            current = value;
            if (status == SharedCommentStatus.Saved)
            {
                if (SharedWire.Acknowledged(row, change.OperationId, change.ExpectedRevision, value.Revision) is not { } revision
                    || !(value.Revision > revision || value.IsRead == change.Read)) throw SharedWire.InvalidReply;
                ack = revision;
            }
        }
        else if (!row.IsNull("current")) throw SharedWire.InvalidReply;
        Status = status; Current = current; AcknowledgedRevision = ack;
    }
}

/// <summary>The mention counters from <c>taskfold_mentions_summary</c>.</summary>
public sealed record ConversationSummary(int Total, int Unread)
{
    /// <summary>Validates <c>{total, unread}</c>: safe non-negative integers with unread &lt;= total.</summary>
    public static ConversationSummary Parse(JsonObject row)
    {
        if (SharedWire.Integer(row["total"]) is not { } total || SharedWire.Integer(row["unread"]) is not { } unread || unread > total || total > int.MaxValue)
            throw SharedWire.InvalidReply;
        return new ConversationSummary((int)total, (int)unread);
    }
}

/// <summary>Keyset cursor for paging: the last row's <c>created_at</c> text and id.</summary>
public sealed record ConversationCursor(string CreatedAt, string Id)
{
    /// <summary>The cursor of a row, or null when it lacks a valid created_at or id.</summary>
    public static ConversationCursor? From(JsonObject row)
        => SharedWire.Instant(row.Str("created_at")) is not null && SharedWire.Id(row["id"]) is { } id ? new ConversationCursor(row.Str("created_at")!, id) : null;

    /// <summary>The persisted form: <c>{id, created_at}</c>.</summary>
    public JsonObject Document() => new() { ["id"] = Id, ["created_at"] = CreatedAt };
}

/// <summary>One page (at most 50 rows, newest first) and the cursor for the next one.</summary>
public sealed record ConversationPage(IReadOnlyList<JsonObject> Rows, ConversationCursor? Cursor)
{
    /// <summary>Rows per page.</summary>
    public const int Size = 50;
    /// <summary>A full page means there may be more.</summary>
    public bool HasMore => Rows.Count == Size;
}

/// <summary>Request building for the conversation reads, as the Mac writes them.</summary>
public static class ConversationQueries
{
    /// <summary>
    /// <c>/rest/v1/{table}?select=*&amp;order=created_at.desc,id.desc&amp;limit=50&amp;{filters}[&amp;or=(created_at.lt.T,and(created_at.eq.T,id.lt.ID))]</c>,
    /// with <c>+</c> in a timestamp sent as <c>%2B</c>.
    /// </summary>
    public static string Path(string table, IEnumerable<(string Name, string Value)> filters, ConversationCursor? cursor = null)
    {
        var sb = new StringBuilder("/rest/v1/").Append(table).Append("?select=*&order=created_at.desc,id.desc&limit=50");
        foreach (var (n, v) in filters) sb.Append('&').Append(n).Append('=').Append(Encode(v));
        if (cursor is not null) sb.Append("&or=").Append(Encode($"(created_at.lt.{cursor.CreatedAt},and(created_at.eq.{cursor.CreatedAt},id.lt.{cursor.Id}))"));
        return sb.ToString();
    }

    // Foundation's query allowance: unreserved plus !$'()*,/:;?@ stay; everything else (and '+') is percent-encoded.
    static string Encode(string value)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (b < 128 && (char.IsAsciiLetterOrDigit(c) || "-._~!$'()*,/:;?@".Contains(c))) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>The comments of one task incarnation.</summary>
    public static string CommentsPage(string taskId, string generation, string project, ConversationCursor? cursor)
        => Path(SharedComment.Table, [("task_id", "eq." + taskId), ("task_generation", "eq." + generation), ("project_id", "eq." + project)], cursor);

    /// <summary>The caller's mentions, optionally only the unread ones (<c>read_at=is.null</c>).</summary>
    public static string MentionsPage(string account, ConversationCursor? cursor, bool unreadOnly)
    {
        var filters = new List<(string, string)> { ("recipient_id", "eq." + account) };
        if (unreadOnly) filters.Add(("read_at", "is.null"));
        return Path(SharedMention.Table, filters, cursor);
    }

    /// <summary>Up to 50 comments by id: <c>task_comments?select=*&amp;id=in.(a,b)&amp;limit=50</c> (lower-cased, sorted, distinct).</summary>
    public static string CommentsByIds(IEnumerable<string> ids)
        => "/rest/v1/task_comments?select=*&id=in.(" + string.Join(",", ids.Select(i => i.ToLowerInvariant()).Distinct().OrderBy(x => x, StringComparer.Ordinal)) + ")&limit=50";
}
