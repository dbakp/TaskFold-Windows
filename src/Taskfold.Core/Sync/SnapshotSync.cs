using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Optimistic application of queued writes to a <see cref="Snapshot"/> and merging of server reads, ported from the
/// Mac <c>Snapshot.apply</c> / <c>acknowledge</c> / <c>mergeRemote</c>. Rows are replaced, never mutated in place,
/// and table lists are copied on write, so a <see cref="SnapshotSyncExtensions.ShallowCopy"/> is a safe point-in-time view.
/// </summary>
public static class SnapshotSyncExtensions
{
    static readonly string[] OrderTables = ["projects", "sections", "saved_views", "favorites"];

    /// <summary>A deep copy of a mutation (ids, fields, baseline and counters).</summary>
    public static Mutation Copy(this Mutation m) => Mutation.FromJson(m.ToJson());

    /// <summary>A copy that shares row objects and table lists with the original. Safe to <c>Apply</c> to, because apply copies on write.</summary>
    public static Snapshot ShallowCopy(this Snapshot s) => new()
    {
        Tables = new Dictionary<string, List<JsonObject>>(s.Tables),
        Pending = new List<Mutation>(s.Pending),
    };

    /// <summary>Rows of a table, or an empty list, without creating the table.</summary>
    public static IReadOnlyList<JsonObject> RowsOf(this Snapshot s, string table) => s.Tables.TryGetValue(table, out var rows) ? rows : Array.Empty<JsonObject>();

    // ------------------------------------------------------------------ ordering

    /// <summary>Whether an ORDER mutation is well formed: a table that can be ordered, 1..10000 distinct ids, a project for sections.</summary>
    public static bool IsValidOrder(Mutation change)
    {
        var ids = change.OrderIds;
        if (change.Method != Mutation.Order || change.Fields.Count != 0 || !OrderTables.Contains(change.Table)) return false;
        if (ids is null || ids.Count == 0 || ids.Count > 10000 || ids.Distinct().Count() != ids.Count || ids.Any(i => i.Length == 0 || i.Length > 512)) return false;
        if (change.RecordId != ids[0]) return false;
        return change.Table == "sections" ? !string.IsNullOrEmpty(change.OrderProject) : change.OrderProject is null;
    }

    static List<JsonObject> ApplyOrder(Mutation command, IReadOnlyList<JsonObject> rows)
    {
        var ids = command.OrderIds!;
        bool Contains(JsonObject r) => command.OrderProject is null || r.StrOr("project_id") == command.OrderProject;
        var scoped = rows.Where(Contains).ToList();
        var wanted = ids.ToHashSet();
        var existing = scoped.Select(r => r.Id()).ToHashSet();
        var sorted = scoped.OrderBy(r => r.Long("order_index") ?? 0).ThenBy(r => r.Id(), StringComparer.Ordinal).Select(r => r.Id());
        var complete = ids.Where(existing.Contains).Concat(sorted.Where(id => !wanted.Contains(id))).ToList();
        var positions = new Dictionary<string, int>();
        for (var i = 0; i < complete.Count; i++) positions.TryAdd(complete[i], i);
        return rows.Select(r =>
        {
            if (Contains(r) && positions.TryGetValue(r.Id(), out var p)) { var copy = r.Clone(); copy["order_index"] = p; return copy; }
            return r;
        }).ToList();
    }

    // ------------------------------------------------------------------ apply

    /// <summary>
    /// Applies a queued write to the local rows: POST adds (or, if the row exists and the write is insert-only, does nothing),
    /// PATCH lays fields over an existing row (a PATCH of a missing row is ignored), DELETE removes it, ORDER renumbers.
    /// Tasks: POST forces <c>completion_version</c> 0, the local counter goes up when completion state changes, and
    /// <c>task_generation</c> is never taken from a PATCH. A write recorded against another task incarnation is ignored.
    /// </summary>
    public static void Apply(this Snapshot snapshot, Mutation change)
    {
        if (change.Table == "task_assignment_provenance") return;
        if (change.IsTeamHeader) { TeamQueue.Apply(snapshot, change); return; }
        if (change.Method == Mutation.Order)
        {
            if (!IsValidOrder(change)) return;
            snapshot.Tables[change.Table] = ApplyOrder(change, snapshot.RowsOf(change.Table));
            return;
        }
        var rows = snapshot.RowsOf(change.Table).ToList();
        var index = rows.FindIndex(r => r.Id() == change.RecordId);
        var existing = index >= 0 ? rows[index] : null;
        if (!TaskGeneration.PermitsLocalAction(change, existing)) return;

        if (change.Method == Mutation.Delete)
        {
            rows.RemoveAll(r => r.Id() == change.RecordId);
            if (change.Table == "tasks" && snapshot.Tables.TryGetValue("task_dependencies", out var links) && links.Count > 0)
                snapshot.Tables["task_dependencies"] = links.Where(l => l.StrOr("task_id") != change.RecordId && l.StrOr("blocked_by_task_id") != change.RecordId).ToList();
        }
        else if (existing is not null)
        {
            if (change.Method == Mutation.Post && change.InsertOnly) return;
            var projected = Outbound.WithoutLegacySubtasks(change.Table, change.Fields.Clone());
            if (change.Table == "tasks" && change.Method == Mutation.Patch && change.Baseline is not null
                && change.Baseline.ContainsKey("attachments") && projected.ContainsKey("attachments"))
                projected["attachments"] = TaskEdit.KeepingLocal("attachments", J.Read(change.Baseline, "attachments"), projected["attachments"], J.Read(existing, "attachments"));
            rows[index] = change.Table == "tasks"
                ? Outbound.WithoutLegacySubtasks(TaskCompletionRevision.Applying(projected, existing))
                : J.Merged(existing, projected);
        }
        else
        {
            // A PATCH of a row this device does not hold has nothing to change.
            if (change.Method != Mutation.Post) { snapshot.Tables[change.Table] = rows; return; }
            var fields = change.Fields.Clone();
            if (change.Table == "tasks") { fields["completion_version"] = 0; fields = Outbound.WithoutLegacySubtasks(fields); }
            rows.Add(fields);
        }
        snapshot.Tables[change.Table] = rows;
    }

    /// <summary>
    /// Confirms a sent write: removes it from the queue, installs the server's row (or, for ORDER, the whole ordered table),
    /// then replays later queued writes to the same record or table on top of it.
    /// </summary>
    public static void Acknowledge(this Snapshot snapshot, Mutation change, JsonObject? saved)
    {
        if (change.IsTeamHeader) { TeamQueue.Acknowledge(snapshot, change, saved); return; }
        snapshot.Pending.RemoveAll(m => m.Id == change.Id);
        if (change.Method == Mutation.Order)
        {
            if (saved?.Arr("organization_order_rows") is { } values)
                snapshot.Tables[change.Table] = values.OfType<JsonObject>().Select(r => r.Clone()).ToList();
            foreach (var queued in snapshot.Pending.Where(m => m.Table == change.Table).ToList()) snapshot.Apply(queued);
            return;
        }
        if (saved is null) return;
        var row = Outbound.WithoutLegacySubtasks(change.Table, saved.Clone());
        var rows = snapshot.RowsOf(change.Table).ToList();
        var index = rows.FindIndex(r => string.Equals(r.Id(), change.RecordId, StringComparison.OrdinalIgnoreCase));
        if (index >= 0) { row["id"] = rows[index].Id(); rows[index] = row; }
        else rows.Add(row);
        snapshot.Tables[change.Table] = rows;
        foreach (var queued in snapshot.Pending.Where(m => m.Table == change.Table && string.Equals(m.RecordId, change.RecordId, StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var replay = queued.Copy();
            if (snapshot.RowsOf(change.Table).FirstOrDefault(r => string.Equals(r.Id(), change.RecordId, StringComparison.OrdinalIgnoreCase)) is { } current) replay.RecordId = current.Id();
            snapshot.Apply(replay);
        }
    }

    /// <summary>
    /// Replaces local tables with the server's rows, then re-applies every queued write on top. Tables the server
    /// did not return keep their rows. A row equal to the held one keeps the held object.
    /// </summary>
    public static void MergeRemote(this Snapshot snapshot, IReadOnlyDictionary<string, List<JsonObject>> remote)
    {
        foreach (var (name, rows) in remote)
        {
            var identity = name == "profiles" ? "user_id" : "id";
            var held = new Dictionary<string, JsonObject>();
            foreach (var r in snapshot.RowsOf(name)) held.TryAdd(r.StrOr(identity), r);
            var merged = new List<JsonObject>(rows.Count);
            foreach (var r0 in rows)
            {
                var r = Outbound.WithoutLegacySubtasks(name, r0);
                merged.Add(held.TryGetValue(r.StrOr(identity), out var old) && JsonNode.DeepEquals(old, r) ? old : r);
            }
            snapshot.Tables[name] = merged;
        }
        foreach (var change in snapshot.Pending.ToList()) snapshot.Apply(change);
    }
}

/// <summary>What never leaves this client, and what is stripped from rows.</summary>
public static class Outbound
{
    /// <summary>The dropped <c>tasks.subtasks</c> column is never sent (subtasks are child rows now).</summary>
    public const string LegacySubtaskColumn = "subtasks";

    public static JsonObject WithoutLegacySubtasks(JsonObject row)
    {
        if (!row.ContainsKey(LegacySubtaskColumn)) return row;
        var copy = row.Clone(); copy.Remove(LegacySubtaskColumn); return copy;
    }

    public static JsonObject WithoutLegacySubtasks(string table, JsonObject row) => table == "tasks" ? WithoutLegacySubtasks(row) : row;
}
