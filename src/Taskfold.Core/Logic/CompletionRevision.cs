using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A task-type or completion change that the rules refuse (Swift <c>AppFailure</c> for these paths).</summary>
public sealed class TaskRuleException : Exception
{
    /// <summary>Creates the failure with the user-facing message.</summary>
    public TaskRuleException(string message) : base(message) { }
}

/// <summary>
/// Completion revision handling (Swift <c>TaskCompletionRevision</c>). A local prediction follows the server counter;
/// only the server owns confirmed revisions. Unlike <see cref="RowEdit.EditBaseline"/>, <see cref="EditBaseline"/> also
/// captures the repeat-rule cohort (Swift <c>TeamTaskRecurrence.cohort</c>) when a repeat field is edited.
/// </summary>
public static class CompletionRevision
{
    /// <summary>Repeat-rule columns (Swift <c>TeamTaskRecurrence.fields</c>).</summary>
    public static readonly IReadOnlySet<string> RecurrenceFields = new HashSet<string> { "is_recurring", "recurrence_pattern", "recurrence_end_date" };

    /// <summary>Everything a repeat edit captures (Swift <c>TeamTaskRecurrence.cohort</c>).</summary>
    public static readonly IReadOnlySet<string> RecurrenceCohort = new HashSet<string>(RecurrenceFields) { "due_date", "due_time", "time_zone", "completed", "completed_at", "completion_version" };

    /// <summary>True when the fields touch a repeat column.</summary>
    public static bool TouchesRecurrence(JsonObject fields) => fields.Any(f => RecurrenceFields.Contains(f.Key));

    /// <summary>True when the fields touch completion state or the task kind.</summary>
    public static bool Touches(JsonObject fields) => fields.ContainsKey("completed") || fields.ContainsKey("completed_at") || fields.ContainsKey("is_heading");

    static JsonNode? Col(JsonObject row, string key) => row.TryGetPropertyValue(key, out var v) ? v?.DeepClone() : null;

    /// <summary>
    /// Baseline for a PATCH of <paramref name="fields"/> over <paramref name="original"/>: every changed key plus
    /// <c>task_generation</c>, the repeat cohort when a repeat field changes, and <c>completion_version</c> (and
    /// <c>is_heading</c>) when completion state or kind is touched.
    /// </summary>
    public static JsonObject EditBaseline(JsonObject fields, JsonObject original)
    {
        var baseline = new JsonObject();
        foreach (var key in fields.Select(f => f.Key)) baseline[key] = Col(original, key);
        baseline["task_generation"] = Col(original, "task_generation");
        if (TouchesRecurrence(fields)) foreach (var key in RecurrenceCohort) baseline[key] = Col(original, key);
        if (Touches(fields))
        {
            baseline["completion_version"] = original.ContainsKey("completion_version") ? Col(original, "completion_version") : Row.Num(0);
            if (original.ContainsKey("is_heading") || fields.ContainsKey("is_heading")) baseline["is_heading"] = Col(original, "is_heading");
        }
        if (fields.ContainsKey("is_heading")) { baseline["completed"] = Col(original, "completed"); baseline["completed_at"] = Col(original, "completed_at"); }
        return baseline;
    }

    /// <summary>A PATCH edit whose baseline comes from <see cref="EditBaseline"/>.</summary>
    public static RowEdit Patch(JsonObject before, JsonObject fields, string? id = null)
    {
        var edit = RowEdit.Patch(before, fields, id);
        edit.Baseline = EditBaseline(fields, before);
        return edit;
    }

    static RowEdit CloneEdit(RowEdit e) => new()
    {
        Id = e.Id, Table = e.Table, RecordId = e.RecordId, Method = e.Method, Fields = e.Fields.Clone(),
        Before = e.Before, After = e.After, InsertOnly = e.InsertOnly, Baseline = e.Baseline?.Clone(),
    };

    /// <summary>
    /// Queue admission for a task write: server-owned fields never become an edit, a PATCH always carries a baseline with
    /// <c>task_generation</c> (and <c>completion_version</c> when completion state is touched; an explicit stale baseline is
    /// kept), and a POST starts at revision 0, is insert-only and gets <c>task_generation</c> from its action id.
    /// </summary>
    public static RowEdit Capturing(RowEdit change, JsonObject? existing)
    {
        var c = CloneEdit(change);
        if (c.Table == "tasks" && c.Method == Mutation.Patch)
        {
            c.Fields.Remove("completion_version"); c.Fields.Remove("task_generation");
            if (existing is not null)
            {
                c.Baseline ??= EditBaseline(c.Fields, existing);
                if (!c.Baseline.ContainsKey("task_generation")) c.Baseline["task_generation"] = Col(existing, "task_generation");
            }
        }
        if (c.Table == "tasks" && c.Method == Mutation.Patch && Touches(c.Fields) && existing is not null)
        {
            c.Baseline ??= EditBaseline(c.Fields, existing);
            if (!c.Baseline.ContainsKey("completion_version"))
                c.Baseline["completion_version"] = existing.ContainsKey("completion_version") ? Col(existing, "completion_version") : Row.Num(0);
        }
        if (c.Table == "tasks" && c.Method == Mutation.Post)
        {
            c.Fields["completion_version"] = 0;
            if (c.Fields.IsNull("task_generation")) c.Fields["task_generation"] = c.Id.ToLowerInvariant();
            c.InsertOnly = true;
        }
        return c;
    }

    /// <summary>
    /// The row after a local prediction of <paramref name="fields"/>: <c>task_generation</c> is never overwritten, and
    /// <c>completion_version</c> advances by one when completion state, completion instant (compared as instants) or kind
    /// really changes and the fields did not carry the confirmed counter.
    /// </summary>
    public static JsonObject Applying(JsonObject fields, JsonObject old)
    {
        var row = old.Clone();
        foreach (var (k, v) in fields) if (k != "task_generation") row[k] = v?.DeepClone();
        if (!fields.ContainsKey("completion_version") && Touches(fields) &&
            (Row.Completed(old) != Row.Completed(row) || !Row.Eq(Instant(Col(old, "completed_at")), Instant(Col(row, "completed_at"))) || Row.Kind(old) != Row.Kind(row)))
            row["completion_version"] = Row.IntegerOf(Col(old, "completion_version")) + 1;
        return row;
    }

    /// <summary>A string instant becomes a number of seconds so spellings of one instant compare equal; other values pass through.</summary>
    static JsonNode? Instant(JsonNode? value)
    {
        if (value is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.String) return value;
        return Wire.ParseInstant(v.GetValue<string>()) is { } t ? Row.Num(t.ToUnixTimeMilliseconds() / 1000.0) : value;
    }

    internal static DateTimeOffset? InstantOf(JsonObject row, string key)
        => Wire.ParseInstant(row.StrOr(key));
}

/// <summary>Undo/redo recreation is a new task incarnation; an exact queued retry retains its chosen id (Swift <c>TaskGeneration</c>).</summary>
public static class TaskGenerationRules
{
    /// <summary>False when a queued PATCH/DELETE was authored against another incarnation of the row than the one present now.</summary>
    public static bool PermitsLocalAction(RowEdit change, JsonObject? existing)
    {
        if (change.Table != "tasks" || (change.Method != Mutation.Patch && change.Method != Mutation.Delete) || change.Baseline is null || existing is null) return true;
        return Row.Eq(existing.TryGetPropertyValue("task_generation", out var a) ? a : null, change.Baseline.TryGetPropertyValue("task_generation", out var b) ? b : null);
    }

    /// <summary>A POST that recreates a row that is gone: fresh <c>task_generation</c>, revision 0, insert-only.</summary>
    public static RowEdit Restoring(RowEdit change, JsonObject? existing)
    {
        if (change.Table != "tasks" || change.Method != Mutation.Post || existing is not null) return change;
        var restored = new RowEdit
        {
            Id = change.Id, Table = change.Table, RecordId = change.RecordId, Method = change.Method, Fields = change.Fields.Clone(),
            Before = change.Before, After = change.After, Baseline = change.Baseline?.Clone(), InsertOnly = true,
        };
        restored.Fields["task_generation"] = Rec.NewId();
        restored.Fields["completion_version"] = 0;
        return restored;
    }
}

/// <summary>
/// The persisted task-type rules (Swift <c>TaskKind</c> statics). Missing/null/false is the legacy ordinary task;
/// unknown future values never gain completion authority from a permissive read. <see cref="Row.Kind"/> reads the kind.
/// </summary>
public static class TaskKindRules
{
    /// <summary>"3 tasks", "2 tasks · 1 heading", ... counting displayed rows.</summary>
    public static string ListCountLabel(IReadOnlyList<JsonObject> rows)
    {
        var tasks = rows.Count(Row.MayComplete);
        var headings = rows.Count(r => Row.Kind(r) == TaskKind.Heading);
        var unsupported = rows.Count - tasks - headings;
        if (headings == 0 && unsupported == 0) return tasks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        static string Label(int count, string noun) => $"{count} {noun}{(count == 1 ? "" : "s")}";
        var parts = new List<string> { Label(tasks, "task") };
        if (headings > 0) parts.Add(Label(headings, "heading"));
        if (unsupported > 0) parts.Add(Label(unsupported, "unsupported item"));
        return string.Join(" · ", parts);
    }

    /// <summary>True when any row carries an <c>is_heading</c> column.</summary>
    public static bool ContainsTypeMetadata(IEnumerable<JsonObject> rows) => rows.Any(r => r.ContainsKey("is_heading"));

    /// <summary>
    /// True when the write introduces a heading or converts a row between kinds (needs the workspace's authoring
    /// capability); metadata edits of existing headings do not.
    /// </summary>
    public static bool RequiresAuthoring(RowEdit change, JsonObject? existing)
    {
        if (change.Table != "tasks" || (change.Method != Mutation.Post && change.Method != Mutation.Patch)) return false;
        if (change.Fields.ContainsKey("is_heading"))
        {
            var next = TaskTree.Merge(existing ?? new JsonObject(), change.Fields);
            if ((Row.Kind(next) == TaskKind.Heading && existing is null) || (existing is not null && Row.Kind(existing) != Row.Kind(next))) return true;
        }
        return false;
    }

    static bool ValidHeading(JsonObject row)
    {
        var kind = Row.Kind(row);
        if (kind == TaskKind.Unsupported) return false;
        if (kind != TaskKind.Heading) return true;
        return row.TryGetPropertyValue("completed", out var c) && c is JsonValue cv && cv.GetValueKind() == System.Text.Json.JsonValueKind.False && row.IsNull("completed_at");
    }

    /// <summary>
    /// False for a write that would complete or reopen a heading, drop or overwrite a heading flag it must not, or leave a
    /// completed heading.
    /// </summary>
    public static bool Permits(RowEdit change, JsonObject? existing)
    {
        if (change.Table != "tasks" || (change.Method != Mutation.Post && change.Method != Mutation.Patch)) return true;
        if (existing is not null && change.Fields.TryGetPropertyValue("is_heading", out var type))
        {
            if (Row.Kind(existing) == TaskKind.Unsupported || (Row.Kind(existing) == TaskKind.Heading && type is null)) return false;
        }
        if (change.Method == Mutation.Post || change.Fields.ContainsKey("is_heading") || CompletionRevision.Touches(change.Fields))
            if (!ValidHeading(TaskTree.Merge(existing ?? new JsonObject(), change.Fields))) return false;
        return true;
    }

    /// <summary>Draft-only type choice (the row is copied; headings are never completed).</summary>
    /// <exception cref="TaskRuleException">The kind is unknown, or a completed task would become a heading.</exception>
    public static JsonObject Setting(JsonObject row, bool heading)
    {
        if (Row.Kind(row) == TaskKind.Unsupported) throw new TaskRuleException("This task type needs a newer supported editor. Your work is unchanged.");
        if (Row.Kind(row) == (heading ? TaskKind.Heading : TaskKind.Task)) return row.Clone();
        if (heading && Row.Completed(row)) throw new TaskRuleException("Reopen the task before making it a heading.");
        var edited = row.Clone();
        edited["is_heading"] = heading;
        if (heading)
        {
            if (!IsFalse(edited, "completed")) edited["completed"] = false;
            if (!edited.IsNull("completed_at")) edited["completed_at"] = null;
        }
        return edited;
    }

    static bool IsFalse(JsonObject row, string key) => row.TryGetPropertyValue(key, out var c) && c is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False;

    /// <summary>
    /// A type choice must not overtake a complete/reopen or a different type choice while this editor was open. Unrelated
    /// metadata may still merge.
    /// </summary>
    /// <exception cref="TaskRuleException">The task changed under the draft.</exception>
    public static void ValidateTypeEdit(JsonObject original, JsonObject edited, JsonObject current)
    {
        if (Row.SameField(original, edited, "is_heading")) return;
        var oldStamp = CompletionRevision.InstantOf(original, "completed_at");
        var sameStamp = Row.SameField(current, original, "completed_at") || (oldStamp is not null && oldStamp == CompletionRevision.InstantOf(current, "completed_at"));
        if (!(original.Id() == edited.Id() && current.Id() == original.Id() &&
              (original.IsNull("task_generation") || Row.SameField(original, current, "task_generation")) &&
              Row.Kind(original) != TaskKind.Unsupported && Row.Kind(current) == Row.Kind(original) &&
              Row.Completed(current) == Row.Completed(original) && sameStamp &&
              Revision(original) is { } captured && Revision(current) is { } live && captured == live))
            throw new TaskRuleException("The task type or completion changed while you were editing. Your draft is still here; reopen the current task before changing its type.");
        var changes = new JsonObject();
        foreach (var (k, v) in edited)
            if (!original.ContainsKey(k) || !Row.Eq(original[k], v)) changes[k] = v?.DeepClone();
        var patch = new RowEdit { RecordId = current.Id(), Method = Mutation.Patch, Fields = changes };
        if (!Permits(patch, current)) throw new TaskRuleException("This heading needs an open state. Your draft is still here.");
    }

    static double? Revision(JsonObject row)
    {
        if (row.IsNull("completion_version")) return 0; // Legacy roots and embedded nodes.
        var value = Row.NumberOf(row["completion_version"]);
        if (value is { } d && double.IsFinite(d) && d >= 0 && d < 9_007_199_254_740_991 && Math.Floor(d) == d) return d;
        return null;
    }

    /// <summary>
    /// Final store admission also covers compound edits such as a type change saved with a note pin; they must retain the
    /// same opening completion fence.
    /// </summary>
    public static void ValidateCapturedTypeEdit(RowEdit change, JsonObject? existing)
    {
        if (change.Table != "tasks" || change.Method != Mutation.Patch || !change.Fields.ContainsKey("is_heading")) return;
        string[] required = ["is_heading", "completed", "completed_at", "completion_version", "task_generation"];
        if (existing is null || change.Baseline is null || !required.All(change.Baseline.ContainsKey))
            throw new TaskRuleException("Reopen this task before changing its type. Your draft is still here.");
        var original = TaskTree.Merge(existing, change.Baseline);
        var edited = TaskTree.Merge(original, change.Fields);
        ValidateTypeEdit(original, edited, existing);
    }

    /// <summary>
    /// The PATCH that converts a task to a heading or back (null when it already has that kind), with the completion
    /// authority captured in its baseline.
    /// </summary>
    /// <exception cref="TaskRuleException">Unknown kind, non-uuid identity or generation, or a completed task becoming a heading.</exception>
    public static RowEdit? Change(JsonObject row, bool heading)
    {
        if (Row.Kind(row) == TaskKind.Unsupported || !IsUuid(row.Id()) || !IsUuid(row.StrOr("task_generation")))
            throw new TaskRuleException("Reopen this task before changing its type. Your work is unchanged.");
        if (Row.Kind(row) == (heading ? TaskKind.Heading : TaskKind.Task)) return null;
        if (heading && Row.Completed(row)) throw new TaskRuleException("Reopen the task before making it a heading.");
        var fields = new JsonObject { ["is_heading"] = heading };
        if (heading)
        {
            if (!IsFalse(row, "completed")) fields["completed"] = false;
            if (!row.IsNull("completed_at")) fields["completed_at"] = null;
        }
        return CompletionRevision.Patch(row, fields);
    }

    static bool IsUuid(string s) => s.Length == 36 && Guid.TryParseExact(s, "D", out _);
}
