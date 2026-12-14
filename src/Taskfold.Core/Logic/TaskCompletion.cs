using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// One planned write against one row: the output of completion planning and tree edits. The queue owner turns it
/// into a <see cref="Mutation"/> (capturing baselines) or applies it to the local snapshot.
/// </summary>
public sealed class RowEdit
{
    /// <summary>Stable action id (becomes the mutation id; the successor's <c>taskfold_recurrence_v1.action_id</c>).</summary>
    public string Id { get; set; } = Rec.NewId();
    /// <summary>Table name, <c>tasks</c> for everything planned here.</summary>
    public string Table { get; set; } = "tasks";
    /// <summary>Id of the affected row.</summary>
    public string RecordId { get; set; } = "";
    /// <summary><see cref="Mutation.Post"/>, <see cref="Mutation.Patch"/> or <see cref="Mutation.Delete"/>.</summary>
    public string Method { get; set; } = Mutation.Patch;
    /// <summary>Changed columns for a PATCH, the whole row for a POST, empty for a DELETE.</summary>
    public JsonObject Fields { get; set; } = new();
    /// <summary>The row before the edit (null for a POST of a new row).</summary>
    public JsonObject? Before { get; set; }
    /// <summary>The row after the edit (null for a DELETE).</summary>
    public JsonObject? After { get; set; }
    /// <summary>Create-only: a retry never overwrites an existing row.</summary>
    public bool InsertOnly { get; set; }
    /// <summary>False for rows that restore or copy an existing task (undo, duplicate, a repeating task's subtasks): the automatic default reminder is only for a time the user just gave (Mac <c>applyReminderDefaults: false</c>).</summary>
    public bool ApplyReminderDefaults { get; set; } = true;
    /// <summary>The baseline a PATCH must carry (changed keys, task_generation, and completion fields when touched).</summary>
    public JsonObject? Baseline { get; set; }

    /// <summary>Converts to a queue <see cref="Mutation"/> keeping the action id and baseline.</summary>
    public Mutation ToMutation() => new()
    {
        Id = Id, Table = Table, RecordId = RecordId, Method = Method, Fields = Fields.Clone(),
        Baseline = Baseline?.Clone(), InsertOnly = InsertOnly,
    };

    /// <summary>
    /// Baseline for a PATCH of <paramref name="fields"/> over <paramref name="original"/>: every changed key plus
    /// <c>task_generation</c>, and when completion state is touched also <c>completion_version</c> and <c>is_heading</c>.
    /// </summary>
    public static JsonObject EditBaseline(JsonObject fields, JsonObject original)
    {
        var baseline = new JsonObject();
        foreach (var key in fields.Select(k => k.Key)) baseline[key] = original[key]?.DeepClone();
        baseline["task_generation"] = original["task_generation"]?.DeepClone();
        if (CompletionRevision.TouchesRecurrence(fields))
            foreach (var key in CompletionRevision.RecurrenceCohort) baseline[key] = original[key]?.DeepClone();
        var touches = fields.ContainsKey("completed") || fields.ContainsKey("completed_at") || fields.ContainsKey("is_heading");
        if (touches)
        {
            baseline["completion_version"] = original.ContainsKey("completion_version") ? original["completion_version"]?.DeepClone() : Row.Num(0);
            if (original.ContainsKey("is_heading") || fields.ContainsKey("is_heading")) baseline["is_heading"] = original["is_heading"]?.DeepClone();
        }
        if (fields.ContainsKey("is_heading")) { baseline["completed"] = original["completed"]?.DeepClone(); baseline["completed_at"] = original["completed_at"]?.DeepClone(); }
        return baseline;
    }

    /// <summary>A PATCH edit with its baseline captured from <paramref name="before"/>.</summary>
    public static RowEdit Patch(JsonObject before, JsonObject fields, string? id = null)
    {
        var after = before.Clone();
        foreach (var (k, v) in fields) after[k] = v?.DeepClone();
        return new RowEdit
        {
            Id = id ?? Rec.NewId(), RecordId = before.Id(), Method = Mutation.Patch, Fields = fields.Clone(),
            Before = before, After = after, Baseline = EditBaseline(fields, before),
        };
    }

    /// <summary>An insert-only POST of a complete new row.</summary>
    public static RowEdit Insert(JsonObject row, string? id = null) => new()
    {
        Id = id ?? Rec.NewId(), RecordId = row.Id(), Method = Mutation.Post, Fields = row.Clone(), After = row.Clone(), InsertOnly = true,
    };

    /// <summary>A DELETE of an existing row (the full row is the baseline, as the server compares every column).</summary>
    public static RowEdit Delete(JsonObject before, string? id = null) => new()
    {
        Id = id ?? Rec.NewId(), RecordId = before.Id(), Method = Mutation.Delete, Before = before, Baseline = before.Clone(),
    };
}

/// <summary>The result of completing or reopening a task, including descendants, ancestors and the recurring successor.</summary>
public sealed class CompletionPlan
{
    /// <summary>Edits in the order they must be sent (the task itself first).</summary>
    public List<RowEdit> Edits { get; set; } = new();
    /// <summary>Ids of descendants completed (or ancestors reopened) in addition to the task itself.</summary>
    public List<string> Cascaded { get; set; } = new();
}

/// <summary>
/// The completion contract shared by every client. A recurring occurrence has exactly one deterministic successor
/// id so two devices completing the same occurrence create the same row.
/// </summary>
public static class TaskCompletion
{
    /// <summary>The zone a task's series lives in: its own <c>time_zone</c> when it has a clock time, else the device zone.</summary>
    public static TimeZoneInfo CalendarZone(JsonObject task, TimeZoneInfo input)
    {
        if (task.StrOr("due_time").Length > 0 && Civil.Zone(task.StrOr("time_zone")) is { } z) return z;
        return input;
    }

    /// <summary>
    /// Deterministic successor id: SHA-256 of <c>com.taskfold.recurrence.v1|parent.lower|yyyy-MM-dd</c>, shaped as
    /// <c>hex[0..8]-hex[8..12]-5hex[13..16]-ahex[17..20]-hex[20..32]</c>.
    /// </summary>
    public static string SuccessorId(string parent, string day)
        => Digest.StableUuid("com.taskfold.recurrence.v1|" + parent.ToLowerInvariant() + "|" + day);

    /// <summary>Edits for completing an open task (empty when it is already completed).</summary>
    public static List<RowEdit> Complete(JsonObject task, IReadOnlyList<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone, string? account = null)
        => Row.Completed(task) || task.Id().Length == 0 ? new() : Toggle(task, tasks, now, zone, account);

    /// <summary>
    /// Complete or reopen one task. Completing a recurring task also yields the successor POST (never for a reopen).
    /// This is the single-task core; <see cref="TaskTree.Completion"/> adds descendants, ancestors and child copies.
    /// </summary>
    public static List<RowEdit> Toggle(JsonObject task, IReadOnlyList<JsonObject> tasks, DateTimeOffset now, TimeZoneInfo zone, string? account = null)
    {
        var changes = new List<RowEdit>();
        if (task.Id().Length == 0 || !Row.MayComplete(task)) return changes;
        var completed = Row.Completed(task);
        var stamp = Civil.Stamp(now);
        var fields = new JsonObject { ["completed"] = !completed, ["completed_at"] = completed ? null : stamp };
        var head = RowEdit.Patch(task, fields);
        changes.Add(head);
        var calendar = CalendarZone(task, zone);
        var parent = task.StrOr("recurrence_parent_id").Length == 0 ? task.Id() : task.StrOr("recurrence_parent_id");
        if (completed || Recurrence.Next(task, calendar, now) is not { } next) return changes;
        var day = Civil.Key(next);
        var nextId = SuccessorId(parent, day);
        if (tasks.Any(t => t.Id().ToLowerInvariant() == nextId ||
            (t.StrOr("recurrence_parent_id").ToLowerInvariant() == parent.ToLowerInvariant() && Prefix10(t.StrOr("due_date")) == day))) return changes;
        var copy = TaskPlanning.NextOccurrence(task, next, calendar);
        // The accepted collaborator creates the occurrence in the same project; native INSERT policies require the creator to be the acting account.
        if (!string.IsNullOrEmpty(account)) copy["user_id"] = account;
        copy["id"] = nextId; copy["completed"] = false; copy["completed_at"] = null; copy["completion_version"] = 0;
        copy["task_generation"] = Rec.NewId();
        copy["notification_sent_at"] = null; copy["created_at"] = stamp; copy.Remove("updated_at");
        copy["comments"] = new JsonArray(); copy["recurrence_parent_id"] = parent;
        // One occurrence identity, but separate actions: undo must not delete another device's copy.
        var metadata = Row.ObjectOf(copy["source_metadata"]);
        if (copy["source_metadata"] is not JsonObject && copy["source_metadata"] is not null)
            metadata["taskfold_previous_source_metadata"] = copy["source_metadata"]!.DeepClone();
        metadata["taskfold_recurrence_v1"] = new JsonObject { ["action_id"] = head.Id.ToLowerInvariant() };
        copy["source_metadata"] = metadata;
        var pattern = Row.ObjectOf(copy["recurrence_pattern"]);
        // Preserve a legacy rule's requested calendar day before a shorter month clamps it.
        if (!Row.FlagOf(pattern["fromCompletion"]))
        {
            var type = pattern.StrOr("type");
            if ((type == "monthly" || type == "yearly") && pattern.IsNull("dayOfMonth") && pattern.IsNull("weekdayOrdinal") && pattern.IsNull("daysOfMonth") && Civil.Parse(task.StrOr("due_date")) is { } first1)
                pattern["dayOfMonth"] = first1.Day;
            if (type == "yearly" && pattern.IsNull("monthOfYear") && Civil.Parse(task.StrOr("due_date")) is { } first2)
                pattern["monthOfYear"] = first2.Month;
        }
        if (pattern.ContainsKey("count") && Row.IntegerOf(pattern["count"]) is var count && count > 1) pattern["count"] = count - 1;
        copy["recurrence_pattern"] = pattern;
        copy.Remove("subtasks");
        var insert = RowEdit.Insert(copy);
        changes.Add(insert);
        return changes;
    }

    static string Prefix10(string s) => s.Length <= 10 ? s : s[..10];
}
