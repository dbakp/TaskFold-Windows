using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Turns an edit into the <see cref="Mutation"/> the queue sends. A port of the Mac <c>Store.save</c> diffing and
/// <c>TaskCompletionRevision.capturing</c>: a new task becomes an insert-only POST with the full default field set and
/// <c>task_generation</c> equal to the mutation id; an edit becomes a PATCH carrying only the changed fields and a
/// baseline of what the editor last saw; server-owned fields (<c>completion_version</c>, <c>ancestor_archived</c>,
/// <c>task_generation</c> on an existing row, the dropped <c>subtasks</c> column) are never sent.
/// </summary>
public static class MutationCapture
{
    /// <summary>The full default field set of a new task (<c>Record.task</c> on the Mac). Id is a new lowercase UUID.</summary>
    public static JsonObject NewTask(string userId, string? projectId = null, DateOnly? date = null, TimeProvider? time = null)
    {
        var row = new JsonObject();
        row["id"] = Rec.NewId();
        row["user_id"] = userId;
        FillTaskDefaults(row, time);
        if (projectId is { Length: > 0 }) row["project_id"] = projectId;
        if (date is { } d) row["due_date"] = Wire.Day(d);
        return row;
    }

    /// <summary>Adds every default a new task row needs that <paramref name="row"/> does not already carry.</summary>
    public static void FillTaskDefaults(JsonObject row, TimeProvider? time = null)
    {
        void Default(string key, Func<JsonNode?> make) { if (!row.ContainsKey(key)) row[key] = make(); }
        Default("title", () => "");
        Default("description", () => "");
        Default("completed", () => false);
        Default("completion_version", () => 0);
        Default("priority", () => 4);
        Default("project_id", () => null);
        Default("due_date", () => null);
        Default("created_at", () => Wire.Instant((time ?? TimeProvider.System).GetUtcNow()));
        Default("labels", () => new JsonArray());
        Default("comments", () => new JsonArray());
        Default("attachments", () => new JsonArray());
        Default("reminders", () => new JsonArray());
        Default("is_recurring", () => false);
    }

    static bool IsEditable(string table, string key, bool existing)
    {
        if (table == "projects" && key == "ancestor_archived") return false;
        if (table == "tasks")
        {
            if (key is "completion_version" or Outbound.LegacySubtaskColumn) return false;
            if (existing && key == "task_generation") return false;
        }
        return true;
    }

    /// <summary>
    /// The mutation for saving <paramref name="edited"/> over <paramref name="existing"/> (the row now in the snapshot, or null for a new row).
    /// <paramref name="baseline"/> is the row as the editor opened it; the diff and the PATCH baseline come from it
    /// (falling back to <paramref name="existing"/>). Returns null when nothing changed.
    /// </summary>
    public static Mutation? ForSave(string table, JsonObject edited, JsonObject? existing, JsonObject? baseline = null, TimeProvider? time = null)
    {
        var record = edited.Clone();
        if (table == "tasks" && existing is null) FillTaskDefaults(record, time);
        var editable = new JsonObject();
        foreach (var (k, v) in record) if (IsEditable(table, k, existing is not null)) editable[k] = v?.DeepClone();
        var old = baseline ?? existing;
        var changed = new JsonObject();
        foreach (var (k, v) in editable)
            if (old is null || !old.ContainsKey(k) || !JsonNode.DeepEquals(old[k], v)) changed[k] = v?.DeepClone();
        if (changed.Count == 0) return null;
        var id = record.Id();
        var mutation = new Mutation
        {
            Table = table, RecordId = id, Method = existing is null ? Mutation.Post : Mutation.Patch, Fields = changed,
            Baseline = baseline is null ? null
                : table == "project_templates" ? baseline.Clone()
                : table == "tasks" ? TaskCompletionRevision.EditBaseline(changed, baseline)
                : ProjectBaseline(changed, baseline),
        };
        return Prepare(mutation, existing, time);
    }

    static JsonObject ProjectBaseline(JsonObject changed, JsonObject old)
    {
        var b = new JsonObject();
        foreach (var k in changed.Select(x => x.Key)) b[k] = J.Read(old, k)?.DeepClone();
        return b;
    }

    /// <summary>A PATCH of just the given fields, with its baseline taken from <paramref name="existing"/>.</summary>
    public static Mutation ForPatch(string table, JsonObject existing, JsonObject fields, TimeProvider? time = null)
        => Prepare(new Mutation { Table = table, RecordId = existing.Id(), Method = Mutation.Patch, Fields = fields.Clone() }, existing, time);

    /// <summary>
    /// A delete. For tasks the baseline is the complete last-read row: the server compares the entire current row against it
    /// and raises a conflict if anything differs.
    /// </summary>
    public static Mutation ForDelete(string table, JsonObject lastRead)
        => new() { Table = table, RecordId = lastRead.Id(), Method = Mutation.Delete, Baseline = table is "tasks" or "project_templates" ? lastRead.Clone() : null };

    /// <summary>
    /// The pre-queue pipeline (<c>Store.commit</c>): recompute <c>scheduled_at</c>, fill a missing baseline from the
    /// current row, then <see cref="TaskCompletionRevision.Capturing"/>. Safe to run more than once.
    /// </summary>
    public static Mutation Prepare(Mutation mutation, JsonObject? existing, TimeProvider? time = null)
    {
        var m = mutation.Copy();
        if (m.Table == "tasks")
        {
            if (m.Method != Mutation.Delete)
            {
                m.Fields.Remove(Outbound.LegacySubtaskColumn);
                var planned = TaskPlanning.Fields(m.Fields, existing);
                if (!ReferenceEquals(planned, m.Fields))
                {
                    m.Fields = planned;
                    if (m.Baseline is not null && planned.ContainsKey("scheduled_at") && !m.Baseline.ContainsKey("scheduled_at") && existing is not null)
                        m.Baseline["scheduled_at"] = J.Read(existing, "scheduled_at")?.DeepClone();
                }
            }
            if (m.Method == Mutation.Patch && m.Baseline is null && existing is not null) m.Baseline = TaskCompletionRevision.EditBaseline(m.Fields, existing);
            if (m.Method == Mutation.Delete && m.Baseline is null && existing is not null) m.Baseline = existing.Clone();
            m.Baseline?.Remove(Outbound.LegacySubtaskColumn);
        }
        if (m.Table == "project_templates" && m.Method is Mutation.Patch or Mutation.Delete && existing is not null)
        {
            var merged = existing.Clone();
            if (m.Baseline is not null) foreach (var (k, v) in m.Baseline) merged[k] = v?.DeepClone();
            m.Baseline = merged;
        }
        return TaskCompletionRevision.Capturing(m, existing);
    }

    // ------------------------------------------------------------------ other commands

    /// <summary>One whole reordering of projects, sections (needs <paramref name="projectId"/>), saved_views or favorites.</summary>
    public static Mutation Order(string table, IReadOnlyList<string> ids, string? projectId = null)
    {
        var m = new Mutation { Table = table, RecordId = ids.Count > 0 ? ids[0] : "", Method = Mutation.Order, OrderIds = ids.ToList(), OrderProject = projectId };
        if (!SnapshotSyncExtensions.IsValidOrder(m)) throw new ArgumentException("This ordering is not valid.", nameof(ids));
        return m;
    }

    /// <summary>
    /// Writes the account's single Focus session slot. <paramref name="current"/> is the held <c>focus_sessions</c> row
    /// (null when none); the baseline carries its revision and action id.
    /// </summary>
    public static Mutation FocusSession(string account, JsonNode? state, JsonObject? current)
    {
        var revision = current?.Long("revision") ?? 0;
        var baseline = new JsonObject { ["revision"] = revision, ["action_id"] = J.Read(current ?? new JsonObject(), "action_id")?.DeepClone() };
        return new Mutation
        {
            Table = "focus_sessions", RecordId = "current", Method = Mutation.Post,
            Fields = new JsonObject { ["id"] = "current", ["user_id"] = account, ["revision"] = revision + 1, ["action_id"] = Rec.NewId(), ["state"] = state?.DeepClone() },
            Baseline = baseline,
        };
    }

    /// <summary>Writes the productivity goals document (<c>view_preferences</c> row "insights"); <paramref name="previous"/> is the held row.</summary>
    public static Mutation ProductivityGoals(string account, JsonNode? goals, JsonObject? previous)
        => new()
        {
            Table = "view_preferences", RecordId = "insights", Method = previous is null ? Mutation.Post : Mutation.Patch,
            Fields = new JsonObject { ["id"] = "insights", ["user_id"] = account, ["productivity_goals"] = goals?.DeepClone() },
            Baseline = new JsonObject { ["user_id"] = account, ["productivity_goals"] = previous is null ? null : J.Read(previous, "productivity_goals")?.DeepClone() },
        };

    /// <summary>Sets the snooze delay (1..1440 minutes). <paramref name="previous"/> is the held <c>reminder_preferences</c> row.</summary>
    public static Mutation ReminderSnooze(string account, int minutes, JsonObject? previous)
    {
        if (minutes is < 1 or > 1440) throw new ArgumentOutOfRangeException(nameof(minutes));
        var settings = previous?.Obj("settings")?.Clone() ?? new JsonObject();
        settings["version"] = 1; settings["snooze_minutes"] = minutes;
        return ReminderPreference(account, settings, previous);
    }

    /// <summary>Sets the automatic reminder offset (-1 off, 0 at planned time, up to 10080 minutes before).</summary>
    public static Mutation ReminderAutomatic(string account, int minutes, JsonObject? previous)
    {
        if (minutes is < -1 or > 10080) throw new ArgumentOutOfRangeException(nameof(minutes));
        var settings = previous?.Obj("settings")?.Clone() ?? new JsonObject { ["version"] = 1, ["snooze_minutes"] = 60 };
        settings["automatic_before_minutes"] = minutes;
        return ReminderPreference(account, settings, previous);
    }

    static Mutation ReminderPreference(string account, JsonObject settings, JsonObject? previous) => new()
    {
        Table = "reminder_preferences", RecordId = "current", Method = Mutation.Post,
        Fields = new JsonObject { ["id"] = "current", ["user_id"] = account, ["settings"] = settings },
        Baseline = new JsonObject { ["settings"] = previous?.Obj("settings")?.Clone() },
    };
}
