using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>A backup could not be written, read or restored; the message is user-facing.</summary>
public sealed class BackupFailure(string message) : Exception(message);

/// <summary>How a restore treats rows that already exist: keep the current edits, or overwrite with the backup's values (guarded by a baseline).</summary>
public enum RestorePolicy { KeepCurrent, BackupValues }

/// <summary>Labels for <see cref="RestorePolicy"/>.</summary>
public static class RestorePolicies
{
    /// <summary>"Keep current edits" / "Use backup values".</summary>
    public static string Title(this RestorePolicy p) => p == RestorePolicy.KeepCurrent ? "Keep current edits" : "Use backup values";
}

/// <summary>What a restore would do: the writes (parents before children) and the preview numbers.</summary>
public sealed class RestorePlan
{
    /// <summary>The writes, in a safe order.</summary>
    public List<Mutation> Changes { get; } = new();
    /// <summary>Rows that would be created.</summary>
    public int Added { get; set; }
    /// <summary>Rows that would be updated.</summary>
    public int Updated { get; set; }
    /// <summary>Rows left as they are.</summary>
    public int Kept { get; set; }
    /// <summary>Changed rows per table.</summary>
    public Dictionary<string, int> Counts { get; } = new();
    /// <summary>Things worth telling the person before they confirm.</summary>
    public List<string> Warnings { get; } = new();
    /// <summary>table to (source id to restored id), under both the original and the canonical spelling.</summary>
    public Dictionary<string, Dictionary<string, string>> MappedIds { get; } = new();
    /// <summary>Added plus updated.</summary>
    public int Total => Added + Updated;
}

/// <summary>
/// Seams for restore behaviour that belongs to other ports. Every member is optional; the defaults fail closed or use the
/// stand-ins documented on each member.
/// </summary>
public sealed class BackupHooks
{
    /// <summary>
    /// Swift <c>LegacySubtaskConversion.convert</c>: turns a task row's JSON <c>subtasks</c> column into child rows (parents first)
    /// and reports how many nodes were skipped. When null, a backup carrying non-empty <c>subtasks</c> JSON is refused rather than silently thinned.
    /// </summary>
    public Func<JsonObject, (List<JsonObject> Rows, int Skipped)>? ConvertLegacySubtasks { get; init; }
    /// <summary>Swift <c>TaskTree.validate</c> over the planned writes and the current task rows; throws <see cref="BackupFailure"/>-compatible exceptions. Default: <see cref="BackupTaskTree.Validate"/>.</summary>
    public Action<IReadOnlyList<Mutation>, IReadOnlyList<JsonObject>>? ValidateTaskTree { get; init; }
}

/// <summary>Minimal stand-in for <c>TaskTree.validate</c> covering what a backup can break: missing parent, cycle, different container, depth over 10.</summary>
public static class BackupTaskTree
{
    /// <summary>Maximum ancestors a subtask may have.</summary>
    public const int MaximumAncestors = 10;

    /// <summary>Validates rows already merged with the planned writes. Throws <see cref="FeatureFailure"/>.</summary>
    public static void Validate(IReadOnlyList<Mutation> changes, IReadOnlyList<JsonObject> current)
    {
        var relevant = changes.Where(c => c.Table == "tasks" && c.Method != Mutation.Delete).ToList();
        var introduces = relevant.Any(c => c.Fields.StrOr("parent_id").Length > 0);
        if (!introduces && !current.Any(t => t.StrOr("parent_id").Length > 0)) return;
        var snap = new Snapshot { Tables = { ["tasks"] = current.Select(t => t.Clone()).ToList() } };
        foreach (var c in changes.Where(c => c.Table == "tasks")) RowChanges.Apply(snap, c);
        Validate(snap.Rows("tasks"), relevant.Select(c => c.RecordId));
    }

    /// <summary>Validates the given ids (or all rows when null) within a task set.</summary>
    public static void Validate(IReadOnlyList<JsonObject> rows, IEnumerable<string>? ids = null)
    {
        var byId = new Dictionary<string, JsonObject>();
        foreach (var r in rows) byId.TryAdd(r.Id().ToLowerInvariant(), r);
        string? Parent(JsonObject r) { var p = r.StrOr("parent_id").ToLowerInvariant(); return p.Length == 0 ? null : p; }
        bool Same(JsonObject child, JsonObject parent)
        {
            var project = child.StrOr("project_id");
            if (project != parent.StrOr("project_id")) return false;
            if (project.Length == 0) return string.Equals(child.StrOr("user_id"), parent.StrOr("user_id"), StringComparison.OrdinalIgnoreCase);
            return child.StrOr("section_id") == parent.StrOr("section_id");
        }
        // Children by parent and each task's height, computed once: scanning every row per task is quadratic (seconds for 5,000 tasks).
        var children = new Dictionary<string, List<string>>();
        foreach (var r in rows)
            if (Parent(r) is { } owner) { if (!children.TryGetValue(owner, out var list)) children[owner] = list = new(); list.Add(r.Id().ToLowerInvariant()); }
        var heights = new Dictionary<string, int>();
        foreach (var id in (ids ?? rows.Select(r => r.Id())).Select(i => i.ToLowerInvariant()))
        {
            if (!byId.TryGetValue(id, out var row) || Parent(row) is not { } p) continue;
            if (p == id) throw new FeatureFailure("A task cannot be its own parent.");
            if (!byId.TryGetValue(p, out var parent)) throw new FeatureFailure("The parent task no longer exists.");
            var seen = new HashSet<string> { id }; var cursor = p;
            while (true)
            {
                if (!seen.Add(cursor)) throw new FeatureFailure("A task cannot be moved inside its own subtasks.");
                if (!byId.TryGetValue(cursor, out var c) || Parent(c) is not { } next || !byId.ContainsKey(next)) break;
                cursor = next;
            }
            if (!Same(row, parent)) throw new FeatureFailure("A subtask must stay in its parent's project and section.");
            var depth = 0; var walk = row;
            while (Parent(walk) is { } up && byId.TryGetValue(up, out var upRow) && depth <= 64) { depth++; walk = upRow; }
            var height = Height(id, children, heights);
            if (depth + height > MaximumAncestors) throw new FeatureFailure($"Subtasks can be nested at most {MaximumAncestors} levels deep.");
        }
    }

    static int Height(string id, Dictionary<string, List<string>> children, Dictionary<string, int> memo)
    {
        if (memo.TryGetValue(id, out var known)) return known;
        memo[id] = 0; // a loop among descendants counts as no further depth instead of recursing forever
        var height = children.TryGetValue(id, out var kids) && kids.Count > 0 ? 1 + kids.Max(c => c == id ? 0 : Height(c, children, memo)) : 0;
        return memo[id] = height;
    }
}

/// <summary>
/// The versioned, portable JSON export (<c>format com.taskfold.workspace</c>, versions 1, 2 (task headings) and 3 (subtask rows)).
/// It holds work tables only: no sessions, no executable mutation queue. A backup made on Mac or iOS restores here and vice versa.
/// </summary>
public sealed class WorkspaceBackup
{
    /// <summary>The format id.</summary>
    public const string FormatId = "com.taskfold.workspace";
    /// <summary>Largest file.</summary>
    public const int MaximumBytes = 256 * 1024 * 1024;
    /// <summary>Tables a backup restores, in restore order.</summary>
    public static readonly IReadOnlyList<string> WorkTables = ["projects", "labels", "sections", "tasks", "saved_views", "favorites", "view_preferences", "view_orders", "focus_sessions", "reminder_preferences", "project_templates"];
    const string TemplateTable = "project_templates";
    const string SnoozeTable = "reminder_preferences";
    const string GoalsField = "productivity_goals";
    const string GoalsRecord = "insights";

    static readonly Dictionary<string, string[]> Columns = new()
    {
        ["projects"] = ["id", "user_id", "name", "description", "color", "created_at", "order_index", "source_metadata", "parent_id", "is_archived", "ancestor_archived"],
        ["labels"] = ["id", "user_id", "name", "color", "created_at"],
        [TemplateTable] = ["id", "user_id", "name", "document", "created_at", "updated_at"],
        ["sections"] = ["id", "user_id", "project_id", "name", "created_at", "order_index"],
        ["tasks"] = ["is_heading", "id", "user_id", "title", "description", "completed", "completion_version", "task_generation", "priority", "due_date", "due_time", "project_id", "section_id", "labels", "subtasks", "reminders", "attachments", "comments", "created_at", "completed_at", "recurrence_pattern", "is_recurring", "recurrence_parent_id", "recurrence_end_date", "notification_sent_at", "assigned_to", "deadline_date", "duration_minutes", "time_zone", "reminder_specs", "source_metadata", "scheduled_at", "waiting_on", "parent_id", "child_order"],
        ["saved_views"] = ["id", "user_id", "name", "query_ast", "layout", "grouping", "sort_by", "include_completed", "order_index", "created_at", "updated_at"],
        ["favorites"] = ["id", "user_id", "order_index", "created_at"],
        ["view_preferences"] = ["id", "user_id", "layout", "grouping", "sort_by", "include_completed", "priority_filter", "overdue_collapsed", "updated_at", "working_hours", "date_preferences", GoalsField],
        ["view_orders"] = ["id", "user_id", "ids", "updated_at"],
        ["focus_sessions"] = ["id", "user_id", "revision", "action_id", "state", "updated_at"],
        [SnoozeTable] = ["id", "user_id", "settings", "updated_at"],
    };

    /// <summary>Always <see cref="FormatId"/>.</summary>
    public string Format { get; set; } = FormatId;
    /// <summary>1, 2 or 3.</summary>
    public int Version { get; set; } = 1;
    /// <summary><c>["task_headings"]</c> for version 2 (and optionally 3), else null.</summary>
    public List<string>? Capabilities { get; set; }
    /// <summary>Backup id (UUID).</summary>
    public string Id { get; set; } = "";
    /// <summary>ISO 8601 instant.</summary>
    public string CreatedAt { get; set; } = "";
    /// <summary>The exporting account id (empty for legacy files).</summary>
    public string SourceAccount { get; set; } = "";
    /// <summary>Rows by table.</summary>
    public Dictionary<string, List<JsonObject>> Tables { get; set; } = new();
    /// <summary>Pending writes the exporter had not synced (informational; never replayed).</summary>
    public int UnsyncedChanges { get; set; }
    /// <summary>True for an original, unversioned export (a bare table dictionary).</summary>
    public bool Legacy { get; set; }

    /// <summary>
    /// Builds a portable backup from the local snapshot. Dependency rows, assignment provenance and the local child-row marker are
    /// not portable and are dropped; a running Focus session is frozen as a paused checkpoint. <paramref name="childRows"/> selects
    /// version 3 (subtasks as rows); it is also chosen when any task has a <c>parent_id</c>. <paramref name="extraUnsynced"/> adds queued
    /// conversation drafts to the unsynced count.
    /// </summary>
    public static WorkspaceBackup Make(Snapshot snapshot, string account, DateTimeOffset now, bool childRows = false, int extraUnsynced = 0)
    {
        var tables = snapshot.Tables.ToDictionary(p => p.Key, p => p.Value.Select(r => r.Clone()).ToList());
        tables.Remove("task_assignment_provenance");
        tables.Remove(TaskDependencies.Table);
        tables.Remove("_local_child_row_marker");
        if (tables.TryGetValue(FocusSessionChange.Table, out var focus))
            foreach (var row in focus)
                if (FocusSessionChange.Session(row, account) is { } s)
                {
                    try { row["state"] = s.Checkpoint(now).Document(); } catch (FocusFailure) { /* keep the row as it is */ }
                }
        var tasks = tables.GetValueOrDefault("tasks") ?? [];
        var headings = tasks.Any(t => t.Has("is_heading"));
        var rows = childRows || tasks.Any(t => t.StrOr("parent_id").Length > 0);
        // Older formats do not know the child-row columns. The server sends them empty on every task, so leave them out.
        if (!rows) foreach (var t in tasks) { t.Remove("parent_id"); t.Remove("child_order"); }
        return new WorkspaceBackup
        {
            Version = rows ? 3 : headings ? 2 : 1, Capabilities = headings ? ["task_headings"] : null, Id = Rec.NewId(), CreatedAt = Wire.Instant(now), SourceAccount = account,
            Tables = tables, UnsyncedChanges = snapshot.Pending.Count + extraUnsynced,
        };
    }

    /// <summary>The backup as pretty, key-sorted JSON bytes (UTF-8). Throws when over 256 MB.</summary>
    public byte[] Data()
    {
        var root = new JsonObject
        {
            ["format"] = Format, ["version"] = Version, ["id"] = Id, ["createdAt"] = CreatedAt, ["sourceAccount"] = SourceAccount,
            ["unsyncedChanges"] = UnsyncedChanges, ["legacy"] = Legacy,
        };
        if (Capabilities is not null) root["capabilities"] = Rec.ArrayOf(Capabilities);
        var tables = new JsonObject();
        foreach (var (name, rows) in Tables) { var a = new JsonArray(); foreach (var r in rows) a.Add(r.DeepClone()); tables[name] = a; }
        root["tables"] = tables;
        var bytes = Encoding.UTF8.GetBytes(FeatureSupport.PrettySortedJson(root));
        if (bytes.Length > MaximumBytes) throw new BackupFailure("This backup exceeds the 256 MB file limit.");
        return bytes;
    }

    /// <summary>Reads and validates a backup file (versioned, or an original unversioned table dictionary).</summary>
    public static WorkspaceBackup Read(byte[] data)
    {
        if (data.Length > MaximumBytes) throw new BackupFailure("Choose a backup no larger than 256 MB.");
        try
        {
            if (Rec.Parse(Encoding.UTF8.GetString(data)) is not JsonObject root) throw new BackupFailure("A Taskfold backup must be a JSON object.");
            WorkspaceBackup backup;
            if (root.Has("format") || root.Has("version"))
            {
                var version = FeatureSupport.StrictInteger(root["version"], 1, 3);
                if (root.Str("format") != FormatId || version is null)
                    throw new BackupFailure("This backup format or version is unsupported. Update Taskfold before restoring it.");
                backup = new WorkspaceBackup
                {
                    Version = (int)version, Id = root.StrOr("id"), CreatedAt = root.StrOr("createdAt"), SourceAccount = root.StrOr("sourceAccount"),
                    UnsyncedChanges = (int)(FeatureSupport.StrictInteger(root["unsyncedChanges"], long.MinValue / 2, int.MaxValue) ?? -1), Legacy = root.Bool("legacy"),
                    Capabilities = root.Has("capabilities") && !root.IsNull("capabilities") ? root.Strings("capabilities") : null,
                    Tables = ReadTables(root.Obj("tables") ?? throw new BackupFailure("This backup could not be read: the tables are missing.")),
                };
                if (!FeatureSupport.IsUuid(backup.Id) || Wire.ParseInstant(backup.CreatedAt) is null || backup.SourceAccount.Length > 200 || backup.UnsyncedChanges < 0)
                    throw new BackupFailure("The backup header is invalid.");
            }
            else
            {
                // Original native exports were the table dictionary. Never interpret a cache/session as one.
                var tables = ReadTables(root);
                if (!tables.Keys.Any(WorkTables.Contains)) throw new BackupFailure("This file contains no Taskfold workspace tables.");
                backup = new WorkspaceBackup
                {
                    Id = StableId("legacy-file", "SHA256 digest: " + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant()),
                    CreatedAt = Wire.Instant(DateTimeOffset.UtcNow), SourceAccount = "", Tables = tables, UnsyncedChanges = 0, Legacy = true,
                };
            }
            backup.Validate();
            return backup;
        }
        catch (BackupFailure) { throw; }
        catch (Exception e) when (e is JsonException or FormatException or InvalidCastException or InvalidOperationException)
        {
            throw new BackupFailure($"This backup could not be read: {e.Message}");
        }
    }

    static Dictionary<string, List<JsonObject>> ReadTables(JsonObject node)
    {
        var tables = new Dictionary<string, List<JsonObject>>();
        foreach (var (name, value) in node)
        {
            if (value is not JsonArray a) throw new FormatException($"The table {name} is not a list.");
            var rows = new List<JsonObject>();
            foreach (var item in a) rows.Add(item as JsonObject ?? throw new FormatException($"The table {name} has a row that is not an object."));
            tables[name] = rows.Select(r => r.Clone()).ToList();
        }
        return tables;
    }

    /// <summary>
    /// Deterministic application UUIDs (SHA-256 of <c>com.taskfold.restore.v1|namespace|value</c>, first 16 bytes, version nibble 8):
    /// a retry or another native client maps the same source to the same id.
    /// </summary>
    public static string StableId(string ns, string value)
    {
        var b = SHA256.HashData(Encoding.UTF8.GetBytes("com.taskfold.restore.v1|" + ns + "|" + value))[..16];
        b[6] = (byte)((b[6] & 0x0f) | 0x80); b[8] = (byte)((b[8] & 0x3f) | 0x80);
        var h = Convert.ToHexString(b).ToLowerInvariant();
        return $"{h[..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..]}";
    }

    static string Canonical(string v) => FeatureSupport.LowerUuid(v) ?? v;

    static void CheckJson(JsonNode? node, int depth)
    {
        if (depth > 32) throw new BackupFailure("A backup value is nested too deeply.");
        switch (node)
        {
            case JsonValue v when v.GetValueKind() == JsonValueKind.Number:
                var d = v.TryGetValue<double>(out var dd) ? dd : v.TryGetValue<long>(out var l) ? l : double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : double.NaN;
                if (double.IsNaN(d) || double.IsInfinity(d) || Math.Abs(d) > 9_000_000_000_000_000) throw new BackupFailure("A backup number is out of range.");
                break;
            case JsonArray a:
                if (a.Count > 10000) throw new BackupFailure("A backup collection is too large.");
                foreach (var i in a) CheckJson(i, depth + 1);
                break;
            case JsonObject o:
                if (o.Count > 1000) throw new BackupFailure("A backup object is too large.");
                foreach (var (_, v) in o) CheckJson(v, depth + 1);
                break;
        }
    }

    /// <summary>Checks the whole file: header combinations, limits, known tables and columns, value types and ranges, task semantics. Throws <see cref="BackupFailure"/>.</summary>
    public void Validate(BackupHooks? hooks = null)
    {
        var tasksTable = Tables.GetValueOrDefault("tasks") ?? [];
        var headings = tasksTable.Any(t => t.Has("is_heading"));
        var capHeadings = Capabilities is { Count: 1 } && Capabilities[0] == "task_headings";
        var headerOk = (Version == 1 && Capabilities is null) || (Version == 2 && capHeadings) || (Version == 3 && (Capabilities is null || capHeadings));
        if (!headerOk || (headings && !(Version == 2 || (Version == 3 && capHeadings))))
            throw new BackupFailure("This backup requires the supported task-heading format. Its contents are unchanged.");
        if (Tables.Values.Sum(t => t.Count) > 50000) throw new BackupFailure("This backup exceeds the 50,000-record limit.");
        if (Version >= 3)
        {
            // Subtasks are rows: every parent exists, no cycle, at most ten levels, same project and section.
            try { BackupTaskTree.Validate(tasksTable); }
            catch (FeatureFailure f) { throw new BackupFailure("The subtasks in this backup are invalid: " + f.Message); }
        }
        foreach (var (table, rows) in Tables)
        {
            var metadata = table is "profiles" or "project_collaborators" or "_local_day_order" || table.StartsWith("project_members:", StringComparison.Ordinal)
                || table is "task_comments" or "task_mentions" or "conversation_outbox" or "conversation_outbox_views" or "task_activity" or "task_activity_epoch" or "task_node_activity" or "task_node_activity_epoch";
            if (!WorkTables.Contains(table) && !metadata) throw new BackupFailure($"This backup includes the unsupported table “{table}”. Update Taskfold before restoring it.");
            var ids = new HashSet<string>();
            foreach (var row in rows)
            {
                CheckJson(row, 0);
                // Conversation and activity archives are carried through opaquely by this client (see the skipped list in the port notes).
                if (metadata && table != "_local_day_order") continue;
                if (row.Id().Length == 0 || row.Id().EnumerateRunes().Count() > 300 || !ids.Add(Canonical(row.Id()))) throw new BackupFailure($"The {table} table has a missing, duplicate or invalid ID.");
                var known = Columns[table == "_local_day_order" ? "view_orders" : table].ToHashSet();
                if (table == "tasks" && Version < 3) known.ExceptWith(["parent_id", "child_order"]);
                var keys = row.Where(p => table != "tasks" || Version >= 3 || !(p.Key is "parent_id" or "child_order") || p.Value is not null).Select(p => p.Key);
                if (!keys.All(known.Contains)) throw new BackupFailure($"The {table} table includes newer or unsupported fields. Update Taskfold before restoring it.");
                foreach (var key in new[] { "id", "user_id", "name", "title", "description", "color", "project_id", "parent_id", "section_id", "assigned_to", "recurrence_parent_id", "time_zone", "due_date", "due_time", "deadline_date", "recurrence_end_date", "scheduled_at" })
                    if (!row.IsNull(key) && row.Str(key) is null) throw new BackupFailure($"{table}.{key} must be text.");
                if (table == "tasks" && !HeadingValid(row)) throw new BackupFailure("A heading or checklist task type is invalid. The saved file is unchanged.");
                if (!row.IsNull("task_generation"))
                {
                    var g = row.Str("task_generation");
                    if (!FeatureSupport.IsUuid(g) || g!.ToLowerInvariant() == "00000000-0000-0000-0000-000000000000") throw new BackupFailure("A task has an invalid generation ID.");
                }
                foreach (var key in new[] { "is_heading", "completed", "is_recurring", "include_completed", "overdue_collapsed", "is_archived", "ancestor_archived" })
                    if (!row.IsNull(key) && !(row[key] is JsonValue bv && bv.GetValueKind() is JsonValueKind.True or JsonValueKind.False)) throw new BackupFailure($"{table}.{key} must be a boolean.");
                foreach (var (key, low, high) in new (string, long, long)[] { ("priority", 1, 4), ("priority_filter", 0, 4), ("duration_minutes", 1, 10080), ("order_index", 0, 2147483647), ("completion_version", 0, 9007199254740991) })
                    if (!row.IsNull(key) && FeatureSupport.StrictInteger(row[key], low, high) is null) throw new BackupFailure($"{table}.{key} is out of range.");
                foreach (var key in new[] { "due_date", "deadline_date", "recurrence_end_date" })
                    if (row.StrOr(key).Length > 0 && (row.StrOr(key).Length != 10 || Wire.ParseDay(row.Str(key)) is null)) throw new BackupFailure($"{table}.{key} is not a real YYYY-MM-DD date.");
                foreach (var key in new[] { "created_at", "updated_at", "completed_at", "notification_sent_at", "scheduled_at" })
                    if (row.Has(key) && !row.IsNull(key) && Wire.ParseInstant(row.Str(key)) is null) throw new BackupFailure($"{table}.{key} is not a valid timestamp.");
                if (row.StrOr("due_time").Length > 0 && !DueTimePattern.IsMatch(row.StrOr("due_time"))) throw new BackupFailure("A task has an invalid planned time.");
                if (row.StrOr("time_zone").Length > 0 && FindZone(row.StrOr("time_zone")) is null) throw new BackupFailure("A task has an unknown time zone.");
                foreach (var key in new[] { "labels", "reminders", "ids" })
                    if (row.Has(key) && !row.IsNull(key) && !(row[key] is JsonArray a && a.Count <= 10000 && a.All(x => x is JsonValue v && v.GetValueKind() == JsonValueKind.String)))
                        throw new BackupFailure($"{table}.{key} must be an array of text values.");
                foreach (var key in new[] { "subtasks", "comments", "attachments", "reminder_specs" })
                    if (row.Has(key) && !row.IsNull(key) && !(row[key] is JsonArray a && a.Count <= (key == "reminder_specs" ? 20 : 10000) && a.All(x => x is JsonObject)))
                        throw new BackupFailure($"{table}.{key} must be an array of objects.");
                if (table == TemplateTable)
                {
                    if (row["document"] is not JsonObject doc || FeatureSupport.StrictInteger(doc["version"], 1, long.MaxValue / 2) is null || row.StrOr("name").Trim().Length == 0 || row.StrOr("name").Length > 160
                        || Encoding.UTF8.GetByteCount(Rec.Text(doc)) > 2_000_000) throw new BackupFailure("A template document is invalid.");
                }
                foreach (var key in new[] { "source_metadata", "recurrence_pattern" })
                    if (row.Has(key) && !row.IsNull(key) && row[key] is not JsonObject) throw new BackupFailure($"{table}.{key} must be an object.");
                foreach (var (key, options) in new[] { ("layout", new[] { "list", "board", "calendar" }), ("grouping", ["none", "project", "priority", "date", "deadline"]), ("sort_by", ["manual", "priority", "date", "deadline", "duration", "title"]) })
                    if (row.Has(key) && (!options.Contains(row.StrOr(key)) || (table == "saved_views" && key == "layout" && row.StrOr(key) == "calendar"))) throw new BackupFailure($"{table}.{key} is unsupported.");
                if (!row.IsNull("scheduled_at"))
                {
                    var zone = FindZone(row.StrOr("time_zone"));
                    if (row.StrOr("due_date").Length == 0 || row.StrOr("due_time").Length == 0 || zone is null || Wire.ParseInstant(row.Str("scheduled_at")) is not { } instant)
                        throw new BackupFailure("A fixed task instant needs a planned date, time and time zone.");
                    var local = TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    if (local != row.StrOr("due_date") + " " + row.StrOr("due_time")[..5]) throw new BackupFailure("A fixed task instant does not match its planned date and time.");
                }
                if (table == "tasks" && row.Bool("is_recurring"))
                {
                    var rule = row.Obj("recurrence_pattern") ?? new JsonObject();
                    if (!HabitRecurrence.Valid(rule) || HabitRecurrence.Number(rule["interval"], 1, 10000) is null && !rule.IsNull("interval") || false)
                        throw new BackupFailure("A recurring task has an unsupported or invalid repeat rule.");
                    if (rule.IsNull("interval")) throw new BackupFailure("A recurring task has an unsupported or invalid repeat rule.");
                }
                if (table == SnoozeTable && (row.Id() != "current" || !ValidSnooze(row["settings"]))) throw new BackupFailure("The backup includes invalid reminder preferences.");
                if (table == "saved_views")
                {
                    try { _ = FilterRule.FromDocument(row["query_ast"]); }
                    catch (Exception e) when (e is not BackupFailure) { throw new BackupFailure("A saved filter in this backup is invalid: " + e.Message); }
                }
                if (!row.IsNull(GoalsField))
                {
                    if (table != "view_preferences" || row.Id() != GoalsRecord) throw new BackupFailure("The goal settings have an invalid record scope.");
                    if (row[GoalsField] is not JsonObject goals || FeatureSupport.StrictInteger(goals["version"], 1, long.MaxValue / 2) is null || Encoding.UTF8.GetByteCount(Rec.Text(goals)) > 4096)
                        throw new BackupFailure("The saved goals have an invalid definition.");
                }
                if (table == FocusSessionChange.Table && !FocusSessionChange.ValidRow(row, row.StrOr("user_id"))) throw new BackupFailure("The backup includes an invalid Focus session.");
                if (table is "projects" or "labels" or "sections" or "saved_views" && row.StrOr("name").Trim().Length == 0) throw new BackupFailure($"A {table} record has no name.");
                if (table == "saved_views" && row.StrOr("name").EnumerateRunes().Count() > 120) throw new BackupFailure("A filter name exceeds 120 characters.");
                if (table == "tasks" && row.Str("title") is null) throw new BackupFailure("A task has no title field.");
            }
        }
    }

    static readonly Regex DueTimePattern = new(@"^(?:[01][0-9]|2[0-3]):[0-5][0-9](?::[0-5][0-9](?:\.[0-9]+)?)?$", RegexOptions.CultureInvariant);

    static TimeZoneInfo? FindZone(string id)
    {
        if (id.Length == 0) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { return null; }
    }

    static bool ValidSnooze(JsonNode? doc)
    {
        if (doc is not JsonObject o || FeatureSupport.StrictInteger(o["version"], 1, 1000) is not { } v) return false;
        if (Encoding.UTF8.GetByteCount(Rec.Text(o)) > 8192) return false;
        return v != 1 || FeatureSupport.StrictInteger(o["snooze_minutes"], 1, 1440) is not null;
    }

    /// <summary>A heading is never complete; <c>is_heading</c> must be null, false or true (Swift <c>TaskKind.permits</c> on an insert).</summary>
    static bool HeadingValid(JsonObject row)
    {
        if (!FeatureSupport.MayComplete(row))
        {
            var isHeading = row["is_heading"] is JsonValue v && v.GetValueKind() == JsonValueKind.True;
            if (!isHeading) return false; // unsupported type value
            return row["completed"] is JsonValue c && c.GetValueKind() == JsonValueKind.False && row.IsNull("completed_at");
        }
        return true;
    }

    // ------------------------------------------------------------------ restore

    /// <summary>
    /// Plans a restore into <paramref name="account"/>: validates, maps ids (reusing the exporter's own ids when restoring into the same
    /// account, otherwise deterministic <see cref="StableId"/> copies), remaps references, view-order keys and saved filters, orders parents
    /// before children, and, per <paramref name="policy"/>, keeps existing rows or overwrites them with a baseline-guarded patch.
    /// </summary>
    public RestorePlan Plan(Snapshot current, string account, RestorePolicy policy = RestorePolicy.KeepCurrent, bool childRows = false, BackupHooks? hooks = null)
    {
        Validate(hooks);
        if (account.Length == 0) throw new BackupFailure("Open a workspace before restoring a backup.");
        var result = new RestorePlan();
        var source = SourceAccount.Length == 0 ? "legacy" : Canonical(SourceAccount);
        var tables = Tables.ToDictionary(p => p.Key, p => p.Value.Select(r => r.Clone()).ToList());
        if (!tables.ContainsKey("view_orders") && tables.TryGetValue("_local_day_order", out var local)) tables["view_orders"] = local;
        var tasksNow = tables.GetValueOrDefault("tasks") ?? [];
        if (!childRows && tasksNow.Any(t => t.StrOr("parent_id").Length > 0))
            throw new BackupFailure("This backup stores subtasks as separate tasks. Update Taskfold before restoring it.");
        // An older backup (v1/v2) keeps subtasks as JSON inside each task: with a converter they become child rows.
        var skippedLegacyChildren = 0;
        if (tasksNow.Any(t => t.Has("subtasks")))
        {
            var converted = new List<JsonObject>();
            foreach (var row in tasksNow.Where(t => t.Has("subtasks")).ToList())
            {
                if ((row.Arr("subtasks")?.Count ?? 0) > 0)
                {
                    if (hooks?.ConvertLegacySubtasks is not { } convert)
                        throw new BackupFailure("This backup stores subtasks as JSON. Restoring it needs the subtask converter, which this client does not include yet.");
                    var (rows, skipped) = convert(row);
                    if (rows.Any(r => !HeadingValid(r))) throw new BackupFailure("A subtask heading in this backup is marked complete or has an unsupported type. Its contents are unchanged.");
                    converted.AddRange(rows); skippedLegacyChildren += skipped;
                }
                row.Remove("subtasks");
            }
            tables["tasks"] = tasksNow.Concat(converted).ToList();
        }
        var defaults = new Dictionary<string, (string, JsonNode?)[]>
        {
            ["projects"] = [("order_index", 0), ("source_metadata", new JsonObject())],
            ["sections"] = [("order_index", 0)],
            ["saved_views"] = [("layout", "list"), ("grouping", "none"), ("sort_by", "manual"), ("include_completed", false), ("order_index", 0)],
            ["favorites"] = [("order_index", 0)],
            ["view_preferences"] = [("layout", "list"), ("grouping", "none"), ("sort_by", "manual"), ("include_completed", false), ("priority_filter", 0), ("overdue_collapsed", false)],
            ["view_orders"] = [("ids", new JsonArray())],
        };
        var currentRows = current.Tables.ToDictionary(p => p.Key, p => { var d = new Dictionary<string, JsonObject>(); foreach (var r in p.Value) d.TryAdd(Canonical(r.Id()), r); return d; });
        JsonObject? CurrentRow(string table, string id) => currentRows.TryGetValue(table, out var d) && d.TryGetValue(id, out var r) ? r : null;
        var sameAccount = Canonical(SourceAccount) == Canonical(account) || Legacy;

        foreach (var table in WorkTables.Take(5).Append(TemplateTable))
            foreach (var row in tables.GetValueOrDefault(table) ?? [])
            {
                var existing = CurrentRow(table, Canonical(row.Id()));
                var own = Canonical(row.StrOr("user_id")) == Canonical(account) && sameAccount;
                var projectId = row.StrOr("project_id");
                var unchangedProject = table is not ("tasks" or "sections") || projectId.Length == 0
                    || (result.MappedIds.GetValueOrDefault("projects")?.GetValueOrDefault(projectId) ?? result.MappedIds.GetValueOrDefault("projects")?.GetValueOrDefault(Canonical(projectId))) == Canonical(projectId);
                var reuse = own && unchangedProject && FeatureSupport.IsUuid(row.Id()) && (existing is null || Canonical(existing.StrOr("user_id")) == Canonical(account));
                var target = reuse ? Canonical(row.Id()) : StableId(source + "|" + Canonical(account) + "|" + table, Canonical(row.Id()));
                if (!result.MappedIds.TryGetValue(table, out var map)) result.MappedIds[table] = map = new();
                map[row.Id()] = target; map[Canonical(row.Id())] = target;
            }

        string Mapped(string table, string value, bool required = false)
        {
            if (value.Length == 0) return "";
            if (result.MappedIds.GetValueOrDefault(table) is { } m && (m.GetValueOrDefault(value) ?? m.GetValueOrDefault(Canonical(value))) is { } id) return id;
            if (sameAccount && CurrentRow(table, Canonical(value)) is { } cr && Canonical(cr.StrOr("user_id")) == Canonical(account)) return Canonical(value);
            if (required) throw new BackupFailure($"A {table} reference is missing from this backup and workspace.");
            return StableId(source + "|" + Canonical(account) + "|" + table, Canonical(value));
        }

        var queryOrderKeys = new List<KeyValuePair<string, string>>();
        string Scope(string key)
        {
            if (key.EnumerateRunes().Count() > 300) throw new BackupFailure("A view key is too long.");
            var updated = key;
            foreach (var match in ScopeReferences.Matches(key).Cast<Match>().Reverse())
            {
                var kind = match.Groups[1].Value; var id = match.Groups[2].Value;
                if (kind == "project" && id == "none" && (key[..match.Groups[1].Index].EndsWith("group:", StringComparison.Ordinal) || key.Contains(":group:query:", StringComparison.Ordinal))) continue;
                var table = kind switch { "project" => "projects", "label" => "labels", "view" => "saved_views", "section" => "sections", _ => "tasks" };
                updated = updated[..match.Index] + kind + ":" + Mapped(table, id) + updated[(match.Index + match.Length)..];
            }
            if (key.StartsWith("group:", StringComparison.Ordinal))
            {
                var parts = key.Split(':');
                if (parts.Length == 3 && parts[1].Length > 0)
                    updated = "group:" + Mapped("projects", parts[1]) + ":" + (parts[2] == "none" ? "none" : Mapped("sections", parts[2]));
            }
            var replacement = queryOrderKeys.FirstOrDefault(p => key.StartsWith(p.Key + ":", StringComparison.Ordinal));
            if (replacement.Key is not null)
            {
                var oldQuery = replacement.Key.Split(":group:").Last();
                updated = updated.Replace(":group:" + oldQuery + ":", ":group:" + replacement.Value + ":");
            }
            if (updated.EnumerateRunes().Count() > 300) throw new BackupFailure("A restored view key is too long.");
            return updated;
        }

        int clearedAssignments = 0, missingFilterTargets = 0, promotedSharedProjects = 0;
        JsonNode? Person(JsonNode? value, string project)
        {
            var text = value is JsonValue sv && sv.GetValueKind() == JsonValueKind.String ? sv.GetValue<string>() : "";
            if (text.Length == 0) return null;
            if (Canonical(text) == Canonical(SourceAccount) || Canonical(text) == Canonical(account)) return account;
            var allowed = CurrentRow("projects", project)?.StrOr("user_id") == text
                || current.Tables.GetValueOrDefault("project_collaborators")?.Any(c => c.StrOr("project_id") == project && c.StrOr("user_id") == text && c.StrOr("status") == "accepted") == true;
            if (allowed) return value!.DeepClone();
            clearedAssignments++; return null;
        }

        FilterRule RemapRule(FilterRule rule)
        {
            switch (rule.Kind)
            {
                case FilterRule.RuleKind.Predicate:
                    if (rule.Field is "project" or "section" or "label")
                    {
                        var table = rule.Field == "project" ? "projects" : rule.Field == "section" ? "sections" : "labels";
                        if (result.MappedIds.GetValueOrDefault(table)?.GetValueOrDefault(rule.Value) is null) missingFilterTargets++;
                        return FilterRule.Pred(rule.Field, Mapped(table, rule.Value));
                    }
                    if (rule.Field == "assignee" && rule.Value == SourceAccount) return FilterRule.Pred(rule.Field, "me");
                    return rule;
                case FilterRule.RuleKind.Sections: return FilterRule.Sections(rule.Children.Select(RemapRule));
                case FilterRule.RuleKind.And: return FilterRule.And(rule.Children.Select(RemapRule));
                case FilterRule.RuleKind.Or: return FilterRule.Or(rule.Children.Select(RemapRule));
                default: return FilterRule.Not(RemapRule(rule.Child!));
            }
        }

        List<JsonObject> OrderedRows(string table)
        {
            var rows = tables.GetValueOrDefault(table) ?? [];
            if (table is not ("tasks" or "projects")) return rows;
            // A task also waits for its parent_id row (version 3) and recurrence parent; a project only for its parent project.
            var parentFields = table == "projects" ? new[] { "parent_id" } : ["recurrence_parent_id", "parent_id"];
            var byId = new Dictionary<string, JsonObject>();
            foreach (var r in rows) byId[Canonical(r.Id())] = r;
            var remaining = new Dictionary<string, int>(); var children = new Dictionary<string, List<string>>();
            foreach (var row in rows)
            {
                var parents = new List<string>();
                foreach (var f in parentFields) { var p = Canonical(row.StrOr(f)); if (byId.ContainsKey(p) && !parents.Contains(p)) parents.Add(p); }
                remaining[Canonical(row.Id())] = parents.Count;
                foreach (var p in parents) { if (!children.TryGetValue(p, out var l)) children[p] = l = []; l.Add(Canonical(row.Id())); }
            }
            var queue = rows.Where(r => remaining[Canonical(r.Id())] == 0).ToList(); var cursor = 0;
            while (cursor < queue.Count)
            {
                var row = queue[cursor++];
                foreach (var child in children.GetValueOrDefault(Canonical(row.Id())) ?? [])
                    if (--remaining[child] == 0) queue.Add(byId[child]);
            }
            if (queue.Count != rows.Count) throw new BackupFailure("Project or recurring task relationships contain a cycle.");
            return queue;
        }

        foreach (var table in WorkTables)
        {
            foreach (var original in OrderedRows(table))
            {
                if (table == FocusSessionChange.Table)
                {
                    var existingFocus = CurrentRow(table, FocusSessionChange.RecordId);
                    if (existingFocus is not null && policy == RestorePolicy.KeepCurrent) { result.Kept++; continue; }
                    FocusSession? session = original.IsNull("state") ? null : FocusSession.FromDocument(original["state"]);
                    if (session is not null)
                    {
                        var created = Wire.ParseInstant(CreatedAt) ?? FeatureSupport.FromMilliseconds(session.ChangedAt);
                        session = session.Checkpoint(created) with { TaskId = Mapped("tasks", session.TaskId, true), Id = StableId(Id + "|" + account + "|focus-session", session.Id) };
                    }
                    if (session is null && existingFocus is null) { result.Kept++; continue; }
                    if (Rec.Same(existingFocus?["state"], session?.Document())) { result.Kept++; continue; }
                    if (FeatureSupport.StrictInteger(existingFocus?["revision"] ?? JsonValue.Create(0), 0, FocusSessionChange.MaximumRevision) is not { } revision)
                        throw new BackupFailure("Refresh Focus before restoring its session. The current revision could not be read.");
                    var baseKey = revision.ToString(CultureInfo.InvariantCulture) + "|" + (existingFocus?.StrOr("action_id") ?? "");
                    var action = StableId(Id + "|" + account + "|focus-action", baseKey);
                    try { result.Changes.Add(FocusSessionChange.Make(session, existingFocus, account, action)); }
                    catch (FocusFailure f) { throw new BackupFailure(f.Message); }
                    if (existingFocus is null) result.Added++; else result.Updated++;
                    result.Counts[table] = result.Counts.GetValueOrDefault(table) + 1;
                    continue;
                }
                var row = original.Clone();
                row["user_id"] = account;
                foreach (var (key, value) in defaults.GetValueOrDefault(table) ?? []) if (row.IsNull(key)) row[key] = value?.DeepClone();
                if (Columns.TryGetValue(table, out var cols) && cols.Contains("created_at") && row.IsNull("created_at")) row["created_at"] = CreatedAt;
                row["id"] = result.MappedIds.GetValueOrDefault(table)?.GetValueOrDefault(original.Id()) ?? Scope(original.Id());
                if (table is "favorites" or "view_preferences" && row.Id().EnumerateRunes().Count() > 200) throw new BackupFailure("A restored view key exceeds 200 characters.");
                if (table == "projects")
                {
                    if (original.StrOr("parent_id").Length > 0)
                    {
                        string? parent = null;
                        try { parent = Mapped("projects", original.StrOr("parent_id"), true); } catch (BackupFailure) { /* handled below */ }
                        if (parent is not null) row["parent_id"] = parent;
                        else if (SourceAccount.Length > 0 && original.StrOr("user_id").Length > 0 && Canonical(original.StrOr("user_id")) != Canonical(SourceAccount))
                        {
                            // A shared child may legitimately reference an ancestor the exporter cannot read: copy it as an owned root.
                            row["parent_id"] = null; row["is_archived"] = original.Bool("is_archived") || original.Bool("ancestor_archived");
                            promotedSharedProjects++;
                        }
                        else throw new BackupFailure("A projects reference is missing from this backup and workspace.");
                    }
                    row.Remove("ancestor_archived");
                }
                if (table is "projects" or "labels" && row.StrOr("color").Length == 0) row["color"] = "#e31e4b";
                if (table is "sections" or "tasks" && original.StrOr("project_id").Length > 0) row["project_id"] = Mapped("projects", original.StrOr("project_id"), true);
                if (table == "sections" && row.StrOr("project_id").Length == 0) throw new BackupFailure("A section has no project.");
                if (table == "tasks")
                {
                    row["completion_version"] = 0;
                    if (original.StrOr("section_id").Length > 0)
                    {
                        var section = Mapped("sections", original.StrOr("section_id"), true);
                        var parent = tables.GetValueOrDefault("sections")?.FirstOrDefault(s => s.Id() == original.StrOr("section_id"))?.StrOr("project_id") ?? CurrentRow("sections", section)?.StrOr("project_id");
                        if (parent is not null && Canonical(parent) != Canonical(original.StrOr("project_id"))) throw new BackupFailure("A task section belongs to a different project.");
                        row["section_id"] = section;
                    }
                    foreach (var key in new[] { "due_date", "due_time", "deadline_date", "recurrence_end_date", "time_zone", "scheduled_at" }) if (row.StrOr(key).Length == 0) row[key] = null;
                    var labels = new JsonArray();
                    var labelRows = tables.GetValueOrDefault("labels") ?? [];
                    var seenLabels = new List<JsonNode?>();
                    foreach (var value in original.Arr("labels") ?? [])
                    {
                        JsonNode? resolved = value?.DeepClone();
                        if (value is JsonValue lv && lv.GetValueKind() == JsonValueKind.String)
                        {
                            var name = lv.GetValue<string>();
                            if (!labelRows.Any(l => l.Id() == name)) { var m = labelRows.Where(l => l.StrOr("name") == name).ToList(); if (m.Count == 1) resolved = m[0].Id(); }
                        }
                        if (!seenLabels.Any(x => Rec.Same(x, resolved))) seenLabels.Add(resolved);
                    }
                    foreach (var value in seenLabels)
                    {
                        var text = value is JsonValue sv && sv.GetValueKind() == JsonValueKind.String ? sv.GetValue<string>() : "";
                        var map = result.MappedIds.GetValueOrDefault("labels");
                        var mappedLabel = text.Length == 0 ? null : map?.GetValueOrDefault(text) ?? map?.GetValueOrDefault(Canonical(text));
                        labels.Add(mappedLabel is null ? value?.DeepClone() : JsonValue.Create(mappedLabel));
                    }
                    row["labels"] = labels;
                    row["assigned_to"] = Person(original["assigned_to"], row.StrOr("project_id"));
                    if (original.StrOr("recurrence_parent_id").Length > 0)
                        row["recurrence_parent_id"] = result.MappedIds.GetValueOrDefault("tasks")?.GetValueOrDefault(original.StrOr("recurrence_parent_id")) ?? result.MappedIds.GetValueOrDefault("tasks")?.GetValueOrDefault(Canonical(original.StrOr("recurrence_parent_id")));
                    foreach (var (key, fallback) in new (string, JsonNode?)[] { ("completed", false), ("priority", 4), ("is_recurring", false), ("reminder_specs", new JsonArray()), ("source_metadata", new JsonObject()) })
                        if (row.IsNull(key)) row[key] = fallback?.DeepClone();
                    // The new task needs its own notification scheduling; provider import mappings are not replayed.
                    row["notification_sent_at"] = null;
                    if (original.StrOr("parent_id").Length > 0) row["parent_id"] = Mapped("tasks", original.StrOr("parent_id"), true);
                    else if (CurrentRow(table, Canonical(row.Id()))?.StrOr("parent_id").Length > 0) { row["parent_id"] = null; row["child_order"] = null; }
                    else { row.Remove("parent_id"); row.Remove("child_order"); }
                }
                if (table == "saved_views")
                {
                    var originalRule = FilterRule.FromDocument(row["query_ast"]);
                    var restoredRule = RemapRule(originalRule);
                    row["query_ast"] = restoredRule.Document();
                    var oldKeys = originalRule.QuerySectionKeys; var newKeys = restoredRule.QuerySectionKeys;
                    for (var i = 0; i < Math.Min(oldKeys.Count, newKeys.Count); i++) queryOrderKeys.Add(new("scope:view:" + original.Id() + ":group:" + oldKeys[i], newKeys[i]));
                }
                if (table == "view_orders" && !ActualTime.IsActualKey(row.Id()) && row.Id() != "weekly:review")
                {
                    var ids = new JsonArray();
                    foreach (var v in original.Arr("ids") ?? []) ids.Add(Mapped("tasks", v is JsonValue sv && sv.GetValueKind() == JsonValueKind.String ? sv.GetValue<string>() : ""));
                    row["ids"] = ids;
                }
                row.Remove("updated_at");
                var current1 = CurrentRow(table, Canonical(row.Id()));
                if (current1 is not null)
                {
                    if (current1.StrOr("user_id") != account) throw new BackupFailure("A restore target belongs to another account. Your workspace was not changed.");
                    if (policy == RestorePolicy.KeepCurrent) { result.Kept++; continue; }
                    var fields = new JsonObject();
                    foreach (var (k, v) in row)
                        if (!(k is "id" or "user_id" or "created_at" or "completion_version" or "task_generation") && !Rec.Same(current1[k], v)) fields[k] = v?.DeepClone();
                    if (fields.Count == 0) { result.Kept++; continue; }
                    var baseline = new JsonObject();
                    foreach (var (k, _) in fields) baseline[k] = current1[k]?.DeepClone();
                    result.Changes.Add(new Mutation { Table = table, RecordId = row.Id(), Method = Mutation.Patch, Fields = fields, Baseline = baseline });
                    // The ordinary project-move mutation clears assignments first. Restore only explicitly validated destinations after that move.
                    if (fields.Has("project_id") && !Rec.Same(fields["project_id"], current1["project_id"]))
                    {
                        var assignments = new JsonObject();
                        if ((!fields.Has("assigned_to") || row.StrOr("project_id").Length == 0) && row.StrOr("assigned_to").Length > 0) assignments["assigned_to"] = row["assigned_to"]!.DeepClone();
                        if (assignments.Count > 0)
                            result.Changes.Add(new Mutation { Table = table, RecordId = row.Id(), Method = Mutation.Patch, Fields = assignments, Baseline = new JsonObject { ["assigned_to"] = null } });
                    }
                    result.Updated++;
                }
                else
                {
                    if (table == "tasks") row["task_generation"] = Rec.NewId();
                    result.Changes.Add(new Mutation { Table = table, RecordId = row.Id(), Method = Mutation.Post, Fields = row, InsertOnly = true });
                    result.Added++;
                }
                result.Counts[table] = result.Counts.GetValueOrDefault(table) + 1;
            }
        }

        if (childRows || tasksNow.Any(t => t.StrOr("parent_id").Length > 0))
        {
            try { (hooks?.ValidateTaskTree ?? BackupTaskTree.Validate)(result.Changes, current.Rows("tasks")); }
            catch (FeatureFailure f) { throw new BackupFailure("The subtasks in this backup cannot be restored: " + f.Message); }
        }
        if (skippedLegacyChildren > 0) result.Warnings.Add($"{skippedLegacyChildren} subtasks had no usable title or were nested too deeply, and were left out.");
        if (Legacy) result.Warnings.Add("This is an older unversioned export. Its records and references were validated before preview.");
        if (UnsyncedChanges > 0) result.Warnings.Add($"The backup includes {UnsyncedChanges} changes that had not synced. Their visible work is included; the old network queue is not replayed.");
        if (promotedSharedProjects > 0) result.Warnings.Add($"{promotedSharedProjects} shared subprojects have an unavailable parent. Their copies become top-level projects and retain their archived state.");
        if (clearedAssignments > 0) result.Warnings.Add($"{clearedAssignments} assignments will be cleared because those people are not current members of the restored projects.");
        if (missingFilterTargets > 0) result.Warnings.Add("Some saved filter targets are unavailable. Those filters will request repair rather than match unrelated work.");
        if (tables.GetValueOrDefault("task_comments")?.Count > 0 || tables.GetValueOrDefault("conversation_outbox")?.Count > 0)
            result.Warnings.Add("Shared conversations and unsent comment text are restored as historical task comments. Authorship is not reverified, and mentions, read state and the sending queue are never replayed.");
        if (tables.GetValueOrDefault("task_activity")?.Count > 0 || tables.GetValueOrDefault("task_node_activity")?.Count > 0)
            result.Warnings.Add("Recorded activity is retained in this file as an archive. It is not replayed as new history; restored task copies start their own activity.");
        if (tables.Keys.Any(k => k == "project_collaborators" || k.StartsWith("project_members:", StringComparison.Ordinal)))
            result.Warnings.Add("Collaborators and invitations are not recreated. Restored project copies belong to you.");
        result.Warnings.Add("Existing work outside this backup is kept. Sign-in, profile identity and device calendar permissions are not changed.");
        return result;
    }

    static readonly Regex ScopeReferences = new(@"(?<![a-zA-Z0-9_])(project|label|view|section|note):([^:|]+)", RegexOptions.CultureInvariant);
}

/// <summary>
/// The encrypted recovery-file layout the Mac and iOS apps use: AES-256-GCM, stored as nonce (12 bytes) || ciphertext || tag (16 bytes)
/// (CryptoKit's "combined" form). The key is device-local, so a recovery file is only readable on the device that wrote it; the key store
/// (Windows DPAPI or Credential Locker) is a seam, so this class takes the key bytes.
/// </summary>
public static class RecoveryCrypto
{
    const int NonceSize = 12, TagSize = 16;

    /// <summary>A fresh random 256-bit key.</summary>
    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>Encrypts to the combined layout.</summary>
    public static byte[] Seal(byte[] plaintext, byte[] key)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plaintext.Length]; var tag = new byte[TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, cipher, tag);
        return [.. nonce, .. cipher, .. tag];
    }

    /// <summary>Decrypts the combined layout; throws <see cref="BackupFailure"/> for a wrong key or damaged data.</summary>
    public static byte[] Open(byte[] combined, byte[] key)
    {
        if (combined.Length < NonceSize + TagSize) throw new BackupFailure("This recovery backup is damaged or its device key is unavailable.");
        try
        {
            var nonce = combined.AsSpan(0, NonceSize); var tag = combined.AsSpan(combined.Length - TagSize);
            var cipher = combined.AsSpan(NonceSize, combined.Length - NonceSize - TagSize);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }
        catch (CryptographicException) { throw new BackupFailure("This recovery backup is damaged or its device key is unavailable."); }
    }
}
