using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The context captured when someone edits a task in a team project (the Mac's <c>TeamTaskEditScope</c>): the account, the backend
/// origin, the team and the project. It travels inside the queued mutation so a saved edit can never change account, server or
/// project. It also builds and checks the bodies of the two dedicated RPCs: <c>taskfold_edit_team_task</c> (field edits) and
/// <c>taskfold_team_task_lifecycle</c> (create, delete, restore). Completion and batches are separate Mac commands.
/// </summary>
public sealed record TeamTaskEditScope(string Account, string Origin, string Team, string Project)
{
    public string? RestoreRequest { get; init; }
    public string? ParentGeneration { get; init; }
    public int? TaskTypesProtocol { get; init; }
    public int? TaskTypeLifecycleProtocol { get; init; }

    /// <summary>The columns the edit RPC accepts (the Mac's <c>TeamTaskEditScope.fields</c>).</summary>
    public static readonly IReadOnlySet<string> Fields = new HashSet<string>
    {
        "title", "description", "priority", "due_date", "due_time", "completed", "completed_at", "deadline_date", "duration_minutes", "time_zone",
        "scheduled_at", "assigned_to", "section_id", "labels", "reminder_specs", "is_recurring", "recurrence_pattern", "recurrence_end_date", "is_heading",
        "parent_id", "child_order",
    };

    /// <summary>What the inspector may change in a team task: everything but completion (completion is its own team command).</summary>
    public static readonly IReadOnlySet<string> EditableFields = Fields.Where(f => f is not ("completed" or "completed_at")).ToHashSet();

    public const string InvalidMessage = "This saved team edit needs review. Your changes remain on this device.";
    public const string ConflictMessage = "TASKFOLD_CONFLICT: This team task changed. Review the synced task and your saved edit.";
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, InvalidMessage);
    public static BackendException Conflict => new(BackendErrorKind.Conflict, ConflictMessage, code: "PT409", serverMessage: ConflictMessage);
    public static BackendException TypesUnavailable => new(BackendErrorKind.InvalidRequest, "Heading editing is not available for this team workspace yet. Your draft is kept on this device.");
    const int MaximumBody = 128_000;

    // ------------------------------------------------------------------ queued form

    public JsonObject ToJson()
    {
        var o = new JsonObject { ["account"] = Account, ["origin"] = Origin, ["team"] = Team, ["project"] = Project };
        if (RestoreRequest is not null) o["restoreRequest"] = RestoreRequest;
        if (ParentGeneration is not null) o["parentGeneration"] = ParentGeneration;
        if (TaskTypesProtocol is not null) o["taskTypesProtocol"] = TaskTypesProtocol;
        if (TaskTypeLifecycleProtocol is not null) o["taskTypeLifecycleProtocol"] = TaskTypeLifecycleProtocol;
        return o;
    }

    public static TeamTaskEditScope? FromJson(JsonObject? o)
        => o is null || o.Str("account") is not { } a || o.Str("origin") is not { } og || o.Str("team") is not { } t || o.Str("project") is not { } p ? null
            : new TeamTaskEditScope(a, og, t, p)
            {
                RestoreRequest = o.Str("restoreRequest"), ParentGeneration = o.Str("parentGeneration"),
                TaskTypesProtocol = o.Long("taskTypesProtocol") is { } x ? (int)x : null, TaskTypeLifecycleProtocol = o.Long("taskTypeLifecycleProtocol") is { } y ? (int)y : null,
            };

    /// <summary>The scope of a queued mutation, or null for a personal write.</summary>
    public static TeamTaskEditScope? Of(Mutation m) => FromJson(m.TeamScope);

    public Mutation Attach(Mutation m) { m.TeamScope = ToJson(); return m; }

    // ------------------------------------------------------------------ edits

    /// <summary>The Mac's <c>lifecycleRecord</c>: columns a lifecycle record never carries.</summary>
    public static JsonObject LifecycleRecord(JsonObject record)
    {
        var result = record.Clone();
        result.Remove("waiting_on"); result.Remove("subtasks");
        if (result.ContainsKey("is_heading") && result["is_heading"] is null) result.Remove("is_heading");
        return result;
    }

    /// <summary>Re-checks a queued team mutation against the row it will act on, then returns it (the Mac's <c>capturing</c>).</summary>
    public Mutation Capturing(Mutation change, JsonObject? existing)
    {
        if (change.Method != Mutation.Patch)
        {
            if (change.Method == Mutation.Delete)
            {
                if (existing is null || existing.Id() != change.RecordId || existing.Str("project_id") != Project
                    || !Rec.Same(existing["task_generation"], change.Baseline?["task_generation"])) throw Conflict;
            }
            else if (existing is not null) throw Conflict;
            LifecycleBody(change);
            return change;
        }
        if (existing is null || existing.Id() != change.RecordId || existing.Str("project_id") != Project
            || !Rec.Same(change.Baseline?["task_generation"], existing["task_generation"])) throw Conflict;
        TeamTaskTypes.RequireCurrent(change, existing);
        if (CompletionRevision.TouchesRecurrence(change.Fields))
        {
            TeamTaskRecurrence.Validate(change.Baseline ?? new JsonObject(), change.Fields);
            TeamTaskRecurrence.RequireCurrent(change.Baseline ?? new JsonObject(), existing);
        }
        if (change.Baseline is { } b && !b.ContainsKey("project_id")) b["project_id"] = Project;
        Body(change);
        return change;
    }

    /// <summary>The body of <c>taskfold_edit_team_task</c> for a field edit. Throws <see cref="Invalid"/> for anything else.</summary>
    public JsonObject Body(Mutation change)
    {
        if (!new[] { Account, Team, Project, change.RecordId }.All(TeamValue.IsId) || change.Table != "tasks" || change.Method != Mutation.Patch
            || change.OrderIds is not null || change.Fields.Count == 0 || change.Fields.Any(f => !Fields.Contains(f.Key))
            || change.Baseline is not { } baseline || baseline.Str("project_id") != Project
            || baseline.Str("task_generation") is not { } generation || !TeamValue.IsId(generation)
            || change.Fields.Any(f => !baseline.ContainsKey(f.Key))) throw Invalid;
        foreach (var key in new[] { "assigned_to", "section_id", "parent_id" })
            if (change.Fields.TryGetPropertyValue(key, out var v) && v is not null && !(v is JsonValue jv && jv.TryGetValue<string>(out var id) && TeamValue.IsId(id))) throw Invalid;
        if (change.Fields.TryGetPropertyValue("child_order", out var order) && order is not null && !(order is JsonValue ov && ov.TryGetValue<double>(out var d) && double.IsFinite(d))) throw Invalid;
        if (change.Fields.TryGetPropertyValue("labels", out var labels))
            if (labels is not JsonArray la || la.Count > 256 || la.Any(l => !(l is JsonValue lv && lv.TryGetValue<string>(out var text) && text.Length > 0 && Encoding.UTF8.GetByteCount(text) <= 1024))) throw Invalid;
        if (change.Fields.TryGetPropertyValue("reminder_specs", out var reminders))
        {
            if (reminders is not JsonArray ra || ra.Count > 20) throw Invalid;
            var ids = new HashSet<Guid>();
            foreach (var r in ra) if (r is not JsonObject ro || ro.Str("id") is not { } text || !Guid.TryParse(text, out var g) || !ids.Add(g)) throw Invalid;
        }
        TeamTaskTypes.Validate(change, TaskTypesProtocol);
        TeamTaskRecurrence.Validate(baseline, change.Fields);
        if (CompletionRevision.Touches(change.Fields))
            if (baseline.Double("completion_version") is not { } version || !double.IsFinite(version) || version < 0 || version > 9_007_199_254_740_991 || Math.Floor(version) != version) throw Conflict;
        var body = new JsonObject
        {
            ["team_id"] = Team, ["project_id"] = Project, ["task_id"] = change.RecordId, ["request_id"] = change.Id.ToLowerInvariant(),
            ["task_generation"] = generation, ["base"] = baseline.Clone(), ["changes"] = change.Fields.Clone(),
        };
        if (TeamTaskTypes.RequiresProtocol(change)) body["task_types_protocol"] = 1;
        if (Encoding.UTF8.GetByteCount(Rec.Text(body)) > MaximumBody) throw Invalid;
        return body;
    }

    /// <summary>Confirms the answer is for the frozen intent and returns the saved task row (which may hold a newer value from someone else).</summary>
    public JsonObject Saved(JsonObject reply, Mutation change)
    {
        var body = Body(change);
        if (TeamTaskTypes.RequiresProtocol(change) && reply.Long("task_types_protocol") != 1) throw Invalid;
        if (reply.Long("protocol") != 1 || reply.Str("account") != Account || reply.Str("team_id") != Team || reply.Str("project_id") != Project
            || reply.Str("request_id") != body.Str("request_id") || reply.Str("task_generation") != body.Str("task_generation")
            || reply["replayed"] is not JsonValue rv || rv.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            || reply.Obj("task") is not { } row) throw Invalid;
        ConfirmRow(row, change.RecordId, body.Str("task_generation")!);
        if (TeamTaskTypes.RequiresProtocol(change) && !row.ContainsKey("is_heading")) throw Invalid;
        return row.Clone();
    }

    void ConfirmRow(JsonObject row, string taskId, string generation)
    {
        if (row.Str("id") != taskId || row.Str("project_id") != Project || row.Str("task_generation") != generation
            || !TeamValue.IsId(row.Str("user_id")) || row.Str("title") is null || row["completed"] is not JsonValue c || c.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            || row.Double("completion_version") is not { } v || !double.IsFinite(v) || v < 0 || v > 9_007_199_254_740_991 || Math.Floor(v) != v) throw Invalid;
    }

    // ------------------------------------------------------------------ lifecycle (create, delete, restore)

    public string LifecycleAction(Mutation change)
    {
        if (change.Table != "tasks" || change.OrderIds is not null) throw Invalid;
        if (change.Method == Mutation.Delete) return "delete";
        if (change.Method == Mutation.Post && change.InsertOnly) return RestoreRequest is null ? "create" : "restore";
        throw Invalid;
    }

    public JsonObject LifecycleBody(Mutation change)
    {
        var action = LifecycleAction(change);
        if (!new[] { Account, Team, Project, change.RecordId }.All(TeamValue.IsId)) throw Invalid;
        var source = action == "delete" ? change.Baseline : change.Fields;
        if (source is null) throw Invalid;
        var record = LifecycleRecord(source);
        if (record.Str("id") != change.RecordId || record.Str("project_id") != Project || record.Str("user_id") is not { } creator || !TeamValue.IsId(creator)
            || record.Str("title") is null || record.Str("task_generation") is not { } generation || !TeamValue.IsId(generation) || (action == "create" && creator != Account)) throw Invalid;
        var typed = TaskKindRules.ContainsTypeMetadata([record]);
        if (typed && TaskTypeLifecycleProtocol != 1) throw TypesUnavailable;
        if (action == "create" && record.ContainsKey("is_heading") && TaskTypesProtocol != 1) throw TypesUnavailable;
        var body = new JsonObject
        {
            ["team_id"] = Team, ["project_id"] = Project, ["task_id"] = change.RecordId, ["request_id"] = change.Id.ToLowerInvariant(),
            ["task_generation"] = generation, ["record"] = record,
        };
        if (typed) body["task_type_lifecycle_protocol"] = 1;
        if (action == "restore" && RestoreRequest is not null) body["restore_from"] = RestoreRequest.ToLowerInvariant();
        if (action == "create" && record.TryGetPropertyValue("recurrence_parent_id", out var parent) && parent is not null)
        {
            if (parent is not JsonValue pv || !pv.TryGetValue<string>(out var pid) || !TeamValue.IsId(pid) || !TeamValue.IsId(ParentGeneration)) throw Conflict;
            body["parent_generation"] = ParentGeneration;
        }
        if (Encoding.UTF8.GetByteCount(Rec.Text(body)) > MaximumBody) throw Invalid;
        return body;
    }

    /// <summary>Confirms a lifecycle answer. Null means the task is gone (a delete, or a replay of a task removed since).</summary>
    public JsonObject? LifecycleSaved(JsonObject reply, Mutation change)
    {
        var action = LifecycleAction(change); var body = LifecycleBody(change);
        if (body.ContainsKey("task_type_lifecycle_protocol") && reply.Long("task_type_lifecycle_protocol") != 1) throw Invalid;
        if (reply.Long("protocol") != 1 || reply.Str("operation") != action || reply.Str("account") != Account || reply.Str("team_id") != Team
            || reply.Str("project_id") != Project || reply.Str("task_id") != change.RecordId || reply.Str("request_id") != body.Str("request_id")
            || reply.Str("task_generation") != body.Str("task_generation")
            || reply["unavailable"] is not JsonValue uv || reply["replayed"] is not JsonValue rv) throw Invalid;
        var unavailable = uv.GetValueKind() == System.Text.Json.JsonValueKind.True;
        var replayed = rv.GetValueKind() == System.Text.Json.JsonValueKind.True;
        if (unavailable)
        {
            if (reply["task"] is not null || !(action == "delete" || replayed)) throw Invalid;
            return null;
        }
        if (action == "delete" || reply.Obj("task") is not { } row) throw Invalid;
        ConfirmRow(row, change.RecordId, body.Str("task_generation")!);
        if (row.Str("user_id") != body.Obj("record")!.Str("user_id")) throw Invalid;
        if (body.ContainsKey("task_type_lifecycle_protocol") && !row.ContainsKey("is_heading")) throw Invalid;
        return row.Clone();
    }
}

/// <summary>Heading (task type) rules for team edits: they need the service's task-types protocol (the Mac's <c>TeamTaskTypes</c>).</summary>
public static class TeamTaskTypes
{
    public const double MaximumVersion = 9_007_199_254_740_990.0;
    public static bool RequiresProtocol(Mutation change) => change.Fields.ContainsKey("is_heading");

    public static void Validate(Mutation change, int? protocolVersion)
    {
        if (!RequiresProtocol(change)) return;
        if (protocolVersion != 1 || change.Method != Mutation.Patch || change.Baseline is not { } b) throw TeamTaskEditScope.TypesUnavailable;
        if (change.Fields["is_heading"] is not JsonValue hv || hv.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
            || !b.ContainsKey("is_heading") || b["completed"] is not JsonValue c || c.GetValueKind() != System.Text.Json.JsonValueKind.False || b["completed_at"] is not null
            || change.Fields.ContainsKey("completed") || change.Fields.ContainsKey("completed_at")
            || b.Double("completion_version") is not { } v || !double.IsFinite(v) || v < 0 || v > MaximumVersion || Math.Floor(v) != v) throw TeamTaskEditScope.Invalid;
    }

    public static void RequireCurrent(Mutation change, JsonObject current)
    {
        if (!RequiresProtocol(change) || change.Baseline is not { } b) return;
        foreach (var key in new[] { "is_heading", "completed", "completed_at", "completion_version" })
            if (!Rec.Same(b[key], current[key])) throw TeamTaskEditScope.Conflict;
    }
}

/// <summary>A repeat edit captures its planning and completion context as one reviewed unit (the Mac's <c>TeamTaskRecurrence</c>).</summary>
public static class TeamTaskRecurrence
{
    public static BackendException Invalid => new(BackendErrorKind.InvalidRequest, "Review this repeat rule and its planned date. Your saved rule is kept unchanged.");
    public static BackendException Conflict => new(BackendErrorKind.Conflict, "TASKFOLD_CONFLICT: The repeat rule, plan or completion changed. Review the current task before applying your draft.", code: "PT409");
    static readonly HashSet<string> RuleFields = ["type", "interval", "daysOfWeek", "dayOfMonth", "daysOfMonth", "monthOfYear", "weekday", "weekdayOrdinal", "count", "endDate", "fromCompletion"];

    /// <summary>The repeat columns (Mac <c>TeamTaskRecurrence.fields</c>).</summary>
    public static IReadOnlySet<string> Fields => CompletionRevision.RecurrenceFields;
    /// <summary>Everything a repeat edit captures (Mac <c>TeamTaskRecurrence.cohort</c>).</summary>
    public static IReadOnlySet<string> Cohort => CompletionRevision.RecurrenceCohort;
    /// <summary>The keys a stored repeat rule may hold.</summary>
    public static IReadOnlySet<string> KnownRuleFields => RuleFields;
    public static bool Touches(JsonObject changes) => CompletionRevision.TouchesRecurrence(changes);

    /// <summary>
    /// The edit a repeat sheet proposes, as the Mac reviews it: only the repeat columns and the planned date may differ; the result is validated as a
    /// whole edit over the opening row. Returns the changed columns (empty when nothing changed).
    /// </summary>
    public static JsonObject ReviewedChanges(JsonObject original, JsonObject proposed)
    {
        var changes = new JsonObject();
        foreach (var key in original.Select(p => p.Key).Union(proposed.Select(p => p.Key)).ToList())
        {
            var a = original.TryGetPropertyValue(key, out var x) ? x : null; var b = proposed.TryGetPropertyValue(key, out var y) ? y : null;
            var hadA = original.ContainsKey(key); var hadB = proposed.ContainsKey(key);
            if (hadA && hadB ? Rec.Same(a, b) : (a is null && b is null)) continue;
            changes[key] = b?.DeepClone();
        }
        if (changes.Any(c => !Fields.Contains(c.Key) && c.Key != "due_date")) throw Invalid;
        if (changes.Count > 0)
        {
            if (!Touches(changes)) throw Invalid;
            Validate(CompletionRevision.EditBaseline(changes, original), changes);
        }
        return changes;
    }

    static bool Day(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 10 && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>Whether this row's repeat fields use only semantics the editors can represent.</summary>
    public static bool Supported(JsonObject task)
    {
        if (task["is_recurring"] is { } r && !(r is JsonValue rv && rv.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) return false;
        if (task["recurrence_end_date"] is not null && !Day(task["recurrence_end_date"])) return false;
        if (task["recurrence_pattern"] is { } raw)
        {
            if (raw is not JsonObject rule || rule.Any(k => !RuleFields.Contains(k.Key))) return false;
            if (rule.Count > 0 && !Recurrence.Valid(rule)) return false;
            if (rule["endDate"] is { } end && !(end is JsonValue ev && ev.TryGetValue<string>(out var es) && es.Length == 0) && !Day(end)) return false;
        }
        if (task["is_recurring"] is JsonValue t && t.GetValueKind() == System.Text.Json.JsonValueKind.True)
            if (!Day(task["due_date"]) || !Recurrence.Valid(Recurrence.Effective(task))) return false;
        return true;
    }

    public static void Validate(JsonObject baseline, JsonObject changes)
    {
        if (!CompletionRevision.TouchesRecurrence(changes)) return;
        if (!CompletionRevision.RecurrenceCohort.All(baseline.ContainsKey) || changes.ContainsKey("completed") || changes.ContainsKey("completed_at")
            || baseline.Double("completion_version") is not { } v || !double.IsFinite(v) || v < 0 || v > 9_007_199_254_740_991 || Math.Floor(v) != v
            || baseline["completed"] is not JsonValue c || c.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False) || !Supported(baseline)) throw Invalid;
        if (changes.ContainsKey("is_recurring") && !(changes["is_recurring"] is JsonValue ev && ev.GetValueKind() is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)) throw Invalid;
        var desired = baseline.Clone();
        foreach (var (k, val) in changes) desired[k] = val?.DeepClone();
        if (!Supported(desired)) throw Invalid;
    }

    public static void RequireCurrent(JsonObject baseline, JsonObject current)
    {
        if (!CompletionRevision.RecurrenceCohort.All(baseline.ContainsKey)) throw Invalid;
        foreach (var key in CompletionRevision.RecurrenceCohort)
        {
            var old = baseline[key]; var live = current[key];
            if (Rec.Same(old, live)) continue;
            if (key == "due_time" && old is JsonValue ov && live is JsonValue lv && ov.TryGetValue<string>(out var a) && lv.TryGetValue<string>(out var b) && Clock(a) == Clock(b)) continue;
            if (key == "completed_at" && old is JsonValue o2 && live is JsonValue l2 && o2.TryGetValue<string>(out var x) && l2.TryGetValue<string>(out var y)
                && DateTimeOffset.TryParse(x, CultureInfo.InvariantCulture, out var ix) && DateTimeOffset.TryParse(y, CultureInfo.InvariantCulture, out var iy) && ix == iy) continue;
            throw Conflict;
        }
    }

    static string Clock(string s) => s.Length == 8 && s.EndsWith(":00") ? s[..5] : s;
}
