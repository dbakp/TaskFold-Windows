using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

// Port of the Mac TaskActivity ledger (root `task_activity` and `task_activity_epoch`).
//
// Where history lives: on a signed-in account the ledger is written ONLY by the server (an append-only table with a
// strictly increasing `sequence`) and shared by every device, so Windows reads it like the Mac does and never writes it.
// In the on-device workspace nothing is recorded by a server, so each write that changes a task also appends the same
// kind of row locally (Mac: Store local commit path). That local history is per device and is not synced or exported.
//
// Deliberately not ported: the legacy checklist-child ledger (task_node_activity) and the assignment provenance table.
// Windows has no checklist-child rows to feed them, and neither changes completion credit for ordinary tasks.

/// <summary>What changed in one recorded task write.</summary>
public enum ActivityKind { Created, Completed, Reopened, CompletionTime, Rescheduled, Moved, Deleted }

public static class ActivityKinds
{
    public static readonly IReadOnlyList<ActivityKind> All = Enum.GetValues<ActivityKind>();

    public static string Wire(this ActivityKind kind) => kind switch
    {
        ActivityKind.Created => "created", ActivityKind.Completed => "completed", ActivityKind.Reopened => "reopened",
        ActivityKind.CompletionTime => "completion_time", ActivityKind.Rescheduled => "rescheduled", ActivityKind.Moved => "moved", _ => "deleted",
    };

    public static ActivityKind? Parse(string? text) => All.Cast<ActivityKind?>().FirstOrDefault(k => k!.Value.Wire() == text);

    /// <summary>The line shown in the timeline.</summary>
    public static string Title(this ActivityKind kind) => kind switch
    {
        ActivityKind.Created => "Created", ActivityKind.Completed => "Completed", ActivityKind.Reopened => "Reopened",
        ActivityKind.CompletionTime => "Completion time updated", ActivityKind.Rescheduled => "Plan changed", ActivityKind.Moved => "Moved", _ => "Removed",
    };
}

/// <summary>Optional annotation on an event: what kind of row it was and which incarnation. Missing means legacy history.</summary>
public sealed class TaskRootActivityContext
{
    public enum RootType { Task, Heading, Unknown }
    public const string LegacyGeneration = "00000000-0000-0000-0000-000000000000";

    public RootType? BeforeType { get; }
    public RootType? AfterType { get; }
    public string? BeforeGeneration { get; }
    public string? AfterGeneration { get; }
    public bool Readable => BeforeType != RootType.Unknown && AfterType != RootType.Unknown;
    public bool GenerationChanged => BeforeGeneration is not null && AfterGeneration is not null && BeforeGeneration != AfterGeneration;

    TaskRootActivityContext(RootType? bt, RootType? at, string? bg, string? ag) { BeforeType = bt; AfterType = at; BeforeGeneration = bg; AfterGeneration = ag; }

    static RootType? Type(string? text) => text switch { "task" => RootType.Task, "heading" => RootType.Heading, "unknown" => RootType.Unknown, _ => null };
    internal static string? Uuid(string? text) => Guid.TryParseExact(text, "D", out var g) ? g.ToString("D").ToLowerInvariant() : null;

    /// <summary>Strict parse of the stored document, or null when it is malformed.</summary>
    public static TaskRootActivityContext? Parse(JsonNode? document, bool beforeExists, bool afterExists)
    {
        if (document is not JsonObject fields) return null;
        string[] keys = ["version", "before_type", "after_type", "before_generation", "after_generation"];
        if (fields.Count != keys.Length || keys.Any(k => !fields.ContainsKey(k)) || TaskActivity.Integer(fields["version"]) != 1) return null;
        RootType? type(string key, bool exists) => exists && fields[key] is JsonValue v && v.TryGetValue<string>(out var s) ? Type(s) : null;
        string? generation(string key, bool exists) => exists && fields[key] is JsonValue v && v.TryGetValue<string>(out var s) ? Uuid(s) : null;
        var bt = type("before_type", beforeExists); var at = type("after_type", afterExists);
        var bg = generation("before_generation", beforeExists); var ag = generation("after_generation", afterExists);
        if (beforeExists ? bt is null || bg is null : fields["before_type"] is not null || fields["before_generation"] is not null) return null;
        if (afterExists ? at is null || ag is null : fields["after_type"] is not null || fields["after_generation"] is not null) return null;
        return new TaskRootActivityContext(bt, at, bg, ag);
    }

    /// <summary>The document for a new local event.</summary>
    public static JsonObject Document(JsonObject? before, JsonObject? after)
    {
        JsonNode? type(JsonObject? row)
        {
            if (row is null) return null;
            if (!row.IsNull("task_generation") && Uuid(row.Str("task_generation")) is null) return "unknown";
            return Row.Kind(row) switch { TaskKind.Task => "task", TaskKind.Heading => "heading", _ => "unknown" };
        }
        JsonNode? generation(JsonObject? row)
        {
            if (row is null) return null;
            if (row.IsNull("task_generation")) return LegacyGeneration;
            return Uuid(row.Str("task_generation")) ?? LegacyGeneration;
        }
        return new JsonObject { ["version"] = 1, ["before_type"] = type(before), ["after_type"] = type(after), ["before_generation"] = generation(before), ["after_generation"] = generation(after) };
    }
}

/// <summary>Display-only provenance: which write produced an event. It never grants access or changes credit.</summary>
public sealed record ActivityOperation(string Id, string Origin)
{
    public const string LocalCommit = "local_commit", ServerTransaction = "server_transaction";

    public static ActivityOperation? Parse(JsonNode? value)
    {
        if (value is not JsonObject o || o.Count != 3 || !o.ContainsKey("version") || !o.ContainsKey("id") || !o.ContainsKey("origin") || TaskActivity.Integer(o["version"]) != 1) return null;
        var id = TaskRootActivityContext.Uuid((o["id"] as JsonValue)?.TryGetValue<string>(out var s) == true ? s : null);
        var origin = (o["origin"] as JsonValue)?.TryGetValue<string>(out var t) == true ? t : null;
        return id is not null && origin is LocalCommit or ServerTransaction ? new ActivityOperation(id, origin!) : null;
    }

    public JsonObject Document() => new() { ["version"] = 1, ["id"] = Id, ["origin"] = Origin };
}

/// <summary>One recorded change to a task, as the server (or the local workspace) wrote it. Immutable once parsed.</summary>
public sealed class TaskActivity
{
    public const string Table = "task_activity";
    public const string EpochTable = "task_activity_epoch";
    public const long MaximumSequence = 9_007_199_254_740_991;

    public static readonly IReadOnlySet<string> StateKeys = new HashSet<string>
    { "project_id", "section_id", "completed", "completed_at", "due_date", "due_time", "scheduled_at", "time_zone", "deadline_date", "recurrence_parent_id" };
    static readonly string[] PlannedKeys = ["due_date", "due_time", "scheduled_at", "time_zone", "deadline_date"];

    public string Id { get; private set; } = "";
    public long Sequence { get; private set; }
    public string Owner { get; private set; } = "";
    public string TaskId { get; private set; } = "";
    public string? Actor { get; private set; }
    public DateTimeOffset RecordedAt { get; private set; }
    public DateTimeOffset EffectiveAt { get; private set; }
    public long CompletionVersion { get; private set; }
    public IReadOnlyList<ActivityKind> Kinds { get; private set; } = [];
    public JsonObject Before { get; private set; } = new();
    public JsonObject After { get; private set; } = new();
    public TaskRootActivityContext? RootContext { get; private set; }
    public ActivityOperation? Operation { get; private set; }
    JsonObject _row = new();

    public bool WorkBefore => Before.Count > 0 && (RootContext is null || (RootContext.Readable && RootContext.BeforeType == TaskRootActivityContext.RootType.Task));
    public bool WorkAfter => After.Count > 0 && (RootContext is null || (RootContext.Readable && RootContext.AfterType == TaskRootActivityContext.RootType.Task));

    TaskActivity() { }

    public static bool ValidId(string? text) => !string.IsNullOrEmpty(text) && System.Text.Encoding.UTF8.GetByteCount(text) <= 256;

    /// <summary>A whole non-negative number up to 2^53-1, or null (fractional, negative, text and absent all fail).</summary>
    public static long? Integer(JsonNode? value)
    {
        if (Row.NumberOf(value) is not { } d || !double.IsFinite(d) || d < 0 || d > MaximumSequence || Math.Floor(d) != d) return null;
        return (long)d;
    }

    /// <summary>Strict decode of one ledger row; null for anything malformed (the reading then reports it as unreadable).</summary>
    public static TaskActivity? Parse(JsonObject row)
    {
        if (!Guid.TryParseExact(row.Id(), "D", out _) || Integer(row["sequence"]) is not { } sequence || sequence <= 0) return null;
        if (!ValidId(row.Str("user_id")) || !ValidId(row.Str("task_id"))) return null;
        if (!row.IsNull("actor_id") && !ValidId(row.Str("actor_id"))) return null;
        if (Wire.ParseInstant(row.Str("recorded_at")) is not { } recorded || Wire.ParseInstant(row.Str("effective_at")) is not { } effective) return null;
        if (Integer(row["completion_version"]) is not { } version) return null;
        if (row["kinds"] is not JsonArray list || list.Count == 0 || list.Count > ActivityKinds.All.Count) return null;
        var kinds = new List<ActivityKind>();
        foreach (var item in list)
        {
            if (item is not JsonValue v || !v.TryGetValue<string>(out var text) || ActivityKinds.Parse(text) is not { } kind) return null;
            kinds.Add(kind);
        }
        if (kinds.Count > 1 && kinds.Distinct().Count() != kinds.Count) return null;
        if (row["before_state"] is not JsonObject before || row["after_state"] is not JsonObject after || !ValidState(before) || !ValidState(after)) return null;
        if (!Changes(before, after).SequenceEqual(kinds)) return null;
        TaskRootActivityContext? context = null;
        if (!row.IsNull("root_context"))
        {
            context = TaskRootActivityContext.Parse(row["root_context"], before.Count > 0, after.Count > 0);
            if (context is null) return null;
        }
        return new TaskActivity
        {
            Id = row.Id().ToLowerInvariant(), Sequence = sequence, Owner = row.StrOr("user_id"), TaskId = row.StrOr("task_id").ToLowerInvariant(),
            Actor = row.IsNull("actor_id") ? null : row.StrOr("actor_id"), RecordedAt = recorded, EffectiveAt = effective, CompletionVersion = version,
            Kinds = kinds, Before = before.Clone(), After = after.Clone(), RootContext = context, Operation = ActivityOperation.Parse(row["operation_context"]),
            _row = row.Clone(),
        };
    }

    /// <summary>Whether the same row id carried the same content (a repeated id with different content makes counts unreliable).</summary>
    public bool SameRow(TaskActivity other) => JsonNode.DeepEquals(_row, other._row);

    public static bool ValidState(JsonObject state)
    {
        if (state.Count != 0)
        {
            if (state.Count != StateKeys.Count || state.Any(p => !StateKeys.Contains(p.Key))) return false;
            if (state["completed"] is not JsonValue c || c.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) return false;
        }
        foreach (var (key, value) in state)
        {
            if (value is null) continue;
            if (key == "completed") continue;
            if (value is not JsonValue v || !v.TryGetValue<string>(out var text) || System.Text.Encoding.UTF8.GetByteCount(text) > 256) return false;
        }
        foreach (var key in new[] { "completed_at", "scheduled_at" })
            if (state.TryGetPropertyValue(key, out var n) && n is not null && Wire.ParseInstant(n.GetValue<string>()) is null) return false;
        foreach (var key in new[] { "due_date", "deadline_date" })
            if (state.TryGetPropertyValue(key, out var n) && n is not null && !MomentumGoals.IsDayKey(n.GetValue<string>())) return false;
        return true;
    }

    /// <summary>The task fields the ledger keeps. Instants are normalised so equal times in different spellings are not a change.</summary>
    public static JsonObject State(JsonObject? task)
    {
        var result = new JsonObject();
        if (task is null) return result;
        foreach (var key in StateKeys) result[key] = task[key]?.DeepClone();
        result["completed"] = Row.Completed(task);
        foreach (var key in new[] { "completed_at", "scheduled_at" })
            if (Wire.ParseInstant(task.Str(key)) is { } instant) result[key] = Stamp(instant);
        var time = task.StrOr("due_time");
        if (time.Length > 0) result["due_time"] = time.Length == 5 ? time + ":00" : time;
        return result;
    }

    public static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>The kinds one write produced, in the Mac's order: completion state, completion time, move, plan change.</summary>
    public static List<ActivityKind> Changes(JsonObject before, JsonObject after)
    {
        if (before.Count == 0) return after.Count == 0 ? [] : [ActivityKind.Created];
        if (after.Count == 0) return [ActivityKind.Deleted];
        var result = new List<ActivityKind>();
        bool differs(string key) => !JsonNode.DeepEquals(before[key], after[key]);
        if (differs("completed")) result.Add(after["completed"]?.GetValue<bool>() == true ? ActivityKind.Completed : ActivityKind.Reopened);
        else if (differs("completed_at")) result.Add(ActivityKind.CompletionTime);
        if (differs("project_id") || differs("section_id")) result.Add(ActivityKind.Moved);
        if (PlannedKeys.Any(differs)) result.Add(ActivityKind.Rescheduled);
        return result;
    }

    public bool Involves(string project)
        => string.Equals(Before.Str("project_id"), project, StringComparison.OrdinalIgnoreCase) || string.Equals(After.Str("project_id"), project, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Records a task write into the on-device ledger (the Mac's local commit path). Only the local workspace calls this;
/// a signed-in account's ledger is written by the server and never by the client.
/// </summary>
public static class TaskActivityRecorder
{
    /// <summary>Appends one row for a task write that changed completion, completion time, place or plan. Idempotent per mutation id.</summary>
    public static bool Record(Snapshot snapshot, Mutation change, JsonObject? before, JsonObject? after, string account, DateTimeOffset now)
    {
        if (change.Table != "tasks" || !TaskActivity.ValidId(account) || (after ?? before) is not { } task || !TaskActivity.ValidId(task.Id())) return false;
        var b = TaskActivity.State(before); var a = TaskActivity.State(after);
        var kinds = TaskActivity.Changes(b, a);
        if (kinds.Count == 0) return false;
        var rows = snapshot.Rows(TaskActivity.Table);
        var id = change.Id.ToLowerInvariant();
        if (rows.Any(r => string.Equals(r.Id(), id, StringComparison.OrdinalIgnoreCase))) return false;
        var last = rows.Select(r => TaskActivity.Integer(r["sequence"]) ?? 0).DefaultIfEmpty(0).Max();
        if (last >= TaskActivity.MaximumSequence) return false;
        var effective = kinds.Contains(ActivityKind.Completed) ? Wire.ParseInstant(task.Str("completed_at")) ?? now : now;
        var row = new JsonObject
        {
            ["id"] = id, ["sequence"] = last + 1, ["user_id"] = account, ["task_id"] = task.Id(), ["actor_id"] = account,
            ["recorded_at"] = TaskActivity.Stamp(now), ["effective_at"] = TaskActivity.Stamp(effective),
            ["completion_version"] = task["completion_version"]?.DeepClone() ?? 0,
            ["kinds"] = new JsonArray(kinds.Select(k => (JsonNode)k.Wire()).ToArray()),
            ["before_state"] = b, ["after_state"] = a, ["root_context"] = TaskRootActivityContext.Document(before, after),
            ["operation_context"] = new ActivityOperation(change.Id.ToLowerInvariant(), ActivityOperation.LocalCommit).Document(),
        };
        if (TaskActivity.Parse(row) is null) return false;
        rows.Add(row);
        var epoch = snapshot.Rows(TaskActivity.EpochTable);
        if (epoch.Count == 0) epoch.Add(new JsonObject { ["id"] = "current", ["recorded_from"] = TaskActivity.Stamp(now) });
        return true;
    }
}

/// <summary>Sequence-cursor paging of the server ledger. Cursors never rely on UUID order or offsets that shift as rows arrive.</summary>
public static class TaskActivityPage
{
    public const int Limit = 500;
    public static string Query(long after) => $"/rest/v1/task_activity?select=*&order=sequence.asc&sequence=gt.{after.ToString(CultureInfo.InvariantCulture)}&limit={Limit}";

    /// <summary>The new cursor after a page; throws when a sequence does not strictly advance or is fractional.</summary>
    public static long Cursor(IEnumerable<JsonObject> rows, long previous)
    {
        var cursor = previous;
        foreach (var row in rows)
        {
            if (TaskActivity.Integer(row["sequence"]) is not { } value || value <= cursor)
                throw new BackendException(BackendErrorKind.Rejected, "Activity history could not be read in order. Refresh your workspace.");
            cursor = value;
        }
        return cursor;
    }
}
