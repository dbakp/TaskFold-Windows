using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>How a conflicting queued write was settled.</summary>
public enum ConflictOutcome
{
    /// <summary>The write was rebased onto the synced row and will be sent again.</summary>
    Rebased,
    /// <summary>The write kept conflicting (or could not be rebased): it was dropped and the synced version kept.</summary>
    KeptSynced,
    /// <summary>The record was deleted elsewhere: deletion wins, queued edits were dropped.</summary>
    DroppedForDeletion,
    /// <summary>Nothing could be done automatically; the write stays queued and sync is paused.</summary>
    Unresolved,
}

/// <summary>The snapshot after a resolution, and which way it went.</summary>
public sealed record ConflictPlan(Snapshot Snapshot, ConflictOutcome Outcome);

/// <summary>
/// Latest edit wins, on every device, without a review prompt (the Mac <c>SyncAutoMerge</c>). When the server rejects a
/// queued write because the synced row moved on, it is rebased on the synced row and sent again: fields this device did not
/// change keep the other device's values; a field both changed takes this device's value; labels, comments and attachments
/// still merge item by item. A deletion wins over a concurrent edit. A write that keeps conflicting is retried
/// <see cref="AttemptLimit"/> times, then the synced version is kept so sync can never stall.
/// </summary>
public static class SyncAutoMerge
{
    public const int AttemptLimit = 4;

    /// <summary>One retry budget per row.</summary>
    public static string Key(Mutation m) => m.Table + "/" + m.RecordId.ToLowerInvariant();

    /// <summary>Whether this resolution discards queued work (a deletion that lost, or any kept-synced outcome).</summary>
    public static bool Discards(Mutation mutation, ConflictOutcome outcome) => outcome == ConflictOutcome.KeptSynced || mutation.Method == Mutation.Delete;

    /// <summary>
    /// Resolves a conflicting task write against the synced <paramref name="remote"/> row: rebase while
    /// <paramref name="attempts"/> is under the limit, otherwise keep the synced version. Null when the write cannot be resolved here.
    /// </summary>
    public static ConflictPlan? ResolvingTask(Mutation mutation, JsonObject remote, Snapshot snapshot, int attempts)
    {
        if (attempts < AttemptLimit && Rebase(mutation, remote, snapshot, keepLocal: true) is { } next) return new ConflictPlan(next, ConflictOutcome.Rebased);
        return Rebase(mutation, remote, snapshot, keepLocal: false) is { } kept ? new ConflictPlan(kept, ConflictOutcome.KeptSynced) : null;
    }

    /// <summary>
    /// The task was deleted on another device: deletion wins. Queued edits and deletions for it are dropped so nothing
    /// recreates it. A queued re-creation (a local undo of a delete) is kept, and so are edits queued after it.
    /// </summary>
    public static Snapshot DroppingEdits(string recordId, Snapshot snapshot)
    {
        var id = recordId.ToLowerInvariant();
        bool Same(Mutation m) => m.Table == "tasks" && m.RecordId.ToLowerInvariant() == id;
        var result = snapshot.ShallowCopy();
        var recreation = result.Pending.FindIndex(m => Same(m) && m.Method == Mutation.Post);
        var end = recreation < 0 ? result.Pending.Count : recreation;
        var stale = result.Pending.Take(end).Where(m => Same(m) && m.Method is Mutation.Patch or Mutation.Delete).Select(m => m.Id).ToHashSet();
        result.Pending.RemoveAll(m => stale.Contains(m.Id));
        if (recreation < 0 && result.Tables.TryGetValue("tasks", out var rows)) result.Tables["tasks"] = rows.Where(r => r.Id().ToLowerInvariant() != id).ToList();
        return result;
    }

    static Snapshot? Rebase(Mutation mutation, JsonObject remote, Snapshot snapshot, bool keepLocal)
    {
        if (mutation.Table != "tasks" || mutation.Method is not (Mutation.Patch or Mutation.Delete)) return null;
        if (!string.Equals(remote.Id(), mutation.RecordId, StringComparison.OrdinalIgnoreCase)) return null;
        var result = snapshot.ShallowCopy();
        var index = result.Pending.FindIndex(m => m.Id == mutation.Id);
        if (index < 0) return null;
        var queued = result.Pending[index];
        var laterIds = result.Pending.Skip(index + 1).Select(m => m.Id).ToHashSet();

        if (keepLocal && queued.Method == Mutation.Delete)
        {
            var p = queued.Copy(); p.Baseline = remote.Clone(); p.Rebases++;
            result.Pending[index] = p;
        }
        else if (keepLocal)
        {
            var fields = new JsonObject();
            foreach (var (key, value) in queued.Fields)
                fields[key] = queued.Baseline is not null && queued.Baseline.ContainsKey(key)
                    ? TaskEdit.KeepingLocal(key, J.Read(queued.Baseline, key), value, J.Read(remote, key))
                    : value?.DeepClone();
            var p = queued.Copy();
            p.Fields = fields;
            p.Baseline = TaskCompletionRevision.EditBaseline(fields, remote);
            p = TaskCompletionRevision.Capturing(p, remote);
            p.Rebases = queued.Rebases + 1;
            result.Pending[index] = p;
            if (TaskCompletionRevision.Touches(queued.Fields))
            {
                var before = TaskCompletionRevision.Applying(queued.Fields, queued.Baseline ?? new JsonObject()).Long("completion_version") ?? 0;
                var after = TaskCompletionRevision.Applying(p.Fields, remote).Long("completion_version") ?? 0;
                var delta = after - before;
                for (var next = index + 1; next < result.Pending.Count; next++)
                {
                    var q = result.Pending[next];
                    if (q.Table != "tasks" || !string.Equals(q.RecordId, queued.RecordId, StringComparison.OrdinalIgnoreCase) || !TaskCompletionRevision.Touches(q.Fields)) continue;
                    if (q.Baseline?.Long("completion_version") is { } version && q.Baseline["completion_version"] is JsonValue && version >= before)
                    {
                        var c = q.Copy(); c.Baseline!["completion_version"] = version + delta; result.Pending[next] = c;
                    }
                }
            }
            // The synced completion already owns the next occurrence: do not enqueue a second one.
            if (remote.Bool("completed") && J.Eq(J.Read(queued.Fields, "completed"), JsonValue.Create(true))) CancelUnacceptedSuccessors(result, queued);
        }
        else
        {
            result.Pending.RemoveAt(index);
            if (J.Eq(J.Read(queued.Fields, "completed"), JsonValue.Create(true))) CancelUnacceptedSuccessors(result, queued);
        }

        // Keep one cache identity for the row, then install the synced row.
        var rows = (result.Tables.GetValueOrDefault("tasks") ?? new List<JsonObject>()).Select(r =>
        {
            if (string.Equals(r.Id(), mutation.RecordId, StringComparison.OrdinalIgnoreCase) && r.Id() != mutation.RecordId) { var c = r.Clone(); c["id"] = mutation.RecordId; return c; }
            return r;
        }).ToList();
        var confirmed = remote.Clone(); confirmed["id"] = mutation.RecordId;
        var at = rows.FindIndex(r => string.Equals(r.Id(), mutation.RecordId, StringComparison.OrdinalIgnoreCase));
        if (at >= 0) rows[at] = confirmed; else rows.Add(confirmed);
        result.Tables["tasks"] = rows;

        for (var i = 0; i < result.Pending.Count; i++)
        {
            var p = result.Pending[i];
            if (p.Table != "tasks" || !string.Equals(p.RecordId, mutation.RecordId, StringComparison.OrdinalIgnoreCase)) continue;
            var local = p.Copy(); local.RecordId = mutation.RecordId;
            if (local.Fields.ContainsKey("id")) local.Fields["id"] = mutation.RecordId;
            var current = result.Tables["tasks"].First(r => string.Equals(r.Id(), mutation.RecordId, StringComparison.OrdinalIgnoreCase));
            // Later collection edits express their own delta. Rebase it after the chosen resolution so replay keeps remote
            // additions and cannot resurrect an earlier edit that was discarded. Unknown baselines stay guarded.
            if (laterIds.Contains(local.Id) && local.Method == Mutation.Patch && TaskGeneration.PermitsLocalAction(local, current))
            {
                var updated = p.Copy();
                var changed = false;
                foreach (var field in new[] { "labels", "comments", "attachments" })
                {
                    if (!local.Fields.ContainsKey(field) || local.Baseline is null || !local.Baseline.ContainsKey(field)) continue;
                    var desired = J.Read(local.Fields, field); var baseline = J.Read(local.Baseline, field);
                    var merged = TaskEdit.CollectionEdit(field, baseline, desired, J.Read(current, field), out var handled);
                    if (!handled) continue;
                    var rebased = field == "labels" ? J.Read(current, field) : TaskEdit.KeepingLocal(field, desired, baseline, J.Read(current, field));
                    local.Fields[field] = merged?.DeepClone(); local.Baseline[field] = rebased?.DeepClone();
                    updated.Fields[field] = merged?.DeepClone(); updated.Baseline![field] = rebased?.DeepClone();
                    changed = true;
                }
                if (changed) result.Pending[i] = updated;
            }
            result.Apply(local);
        }
        return result;
    }

    /// <summary>
    /// When the synced completion already owns the next occurrence, a queued successor created by the declined completion
    /// is cancelled (an unedited one is removed; an edited one becomes independent work).
    /// </summary>
    static void CancelUnacceptedSuccessors(Snapshot result, Mutation completion)
    {
        var action = completion.Id.ToLowerInvariant();
        var creations = result.Pending.Where(m => m.Table == "tasks" && m.Method == Mutation.Post && m.InsertOnly
            && m.Fields.Obj("source_metadata")?.Obj("taskfold_recurrence_v1")?.Str("action_id") == action).ToList();
        foreach (var creation in creations)
        {
            var later = result.Pending.Where(m => m.Table == "tasks" && string.Equals(m.RecordId, creation.RecordId, StringComparison.OrdinalIgnoreCase) && m.Id != creation.Id).ToList();
            var current = result.RowsOf("tasks").FirstOrDefault(r => string.Equals(r.Id(), creation.RecordId, StringComparison.OrdinalIgnoreCase));
            if (current is not null && current.StrOr("task_generation").Length > 0 && !J.Eq(J.Read(current, "task_generation"), J.Read(creation.Fields, "task_generation")))
            {
                // A confirmed occurrence from another action is already cached: cancel only our insert.
                result.Pending.RemoveAll(m => m.Id == creation.Id);
            }
            else if (later.Count == 0 && (current is null || J.Eq(current, creation.Fields)))
            {
                result.Pending.RemoveAll(m => m.Id == creation.Id);
                result.Tables["tasks"] = result.RowsOf("tasks").Where(r => !string.Equals(r.Id(), creation.RecordId, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            else
            {
                // Later user work becomes its own series, not an occurrence of the declined completion.
                JsonObject Independent(JsonObject fields)
                {
                    var f = fields.Clone();
                    if (J.Eq(J.Read(f, "recurrence_parent_id"), J.Read(creation.Fields, "recurrence_parent_id"))) f["recurrence_parent_id"] = null;
                    var meta = f.Obj("source_metadata")?.Clone() ?? new JsonObject();
                    if (meta.Obj("taskfold_recurrence_v1")?.Str("action_id") == action) meta.Remove("taskfold_recurrence_v1");
                    f["source_metadata"] = meta;
                    return f;
                }
                var ci = result.Pending.FindIndex(m => m.Id == creation.Id);
                if (ci >= 0) { var c = result.Pending[ci].Copy(); c.Fields = Independent(creation.Fields); result.Pending[ci] = c; }
                for (var i = 0; i < result.Pending.Count; i++)
                {
                    var m = result.Pending[i];
                    if (m.Table != "tasks" || !string.Equals(m.RecordId, creation.RecordId, StringComparison.OrdinalIgnoreCase) || m.Id == creation.Id) continue;
                    var c = m.Copy();
                    if (c.Baseline is not null)
                    {
                        var detached = Independent(c.Baseline);
                        foreach (var key in new[] { "recurrence_parent_id", "source_metadata" }) if (c.Baseline.ContainsKey(key)) c.Baseline[key] = detached[key]?.DeepClone();
                    }
                    var df = Independent(c.Fields);
                    foreach (var key in new[] { "recurrence_parent_id", "source_metadata" }) if (c.Fields.ContainsKey(key)) c.Fields[key] = df[key]?.DeepClone();
                    result.Pending[i] = c;
                }
                var ti = result.RowsOf("tasks").ToList().FindIndex(r => string.Equals(r.Id(), creation.RecordId, StringComparison.OrdinalIgnoreCase));
                if (ti >= 0 && current is not null)
                {
                    var rows = result.RowsOf("tasks").ToList(); rows[ti] = Independent(current); result.Tables["tasks"] = rows;
                }
            }
        }
    }

    // ------------------------------------------------------------------ other tables

    /// <summary>
    /// A conflicting focus-session write: the whole queued chain is replaced by the synced row, and (while under the attempt limit)
    /// this device's final state is queued again on top of it. Focus sessions keep this device's newer choice.
    /// </summary>
    public static ConflictPlan? ResolvingFocus(Mutation mutation, JsonObject remote, Snapshot snapshot, string account, int attempts)
    {
        var result = snapshot.ShallowCopy();
        var first = result.Pending.FindIndex(m => m.Id == mutation.Id);
        if (first < 0) return null;
        var chain = result.Pending.Skip(first).Where(m => m.Table == "focus_sessions").ToList();
        var ids = chain.Select(m => m.Id).ToHashSet();
        result.Pending.RemoveAll(m => ids.Contains(m.Id));
        result.Tables["focus_sessions"] = [remote.Clone()];
        var keep = attempts < AttemptLimit;
        if (keep)
        {
            var next = MutationCapture.FocusSession(account, J.Read(chain[^1].Fields, "state"), remote);
            next.Rebases = attempts + 1;
            result.Pending.Insert(Math.Min(first, result.Pending.Count), next);
            result.Apply(next);
        }
        return new ConflictPlan(result, keep ? ConflictOutcome.Rebased : ConflictOutcome.KeptSynced);
    }

    /// <summary>A conflicting productivity-goals write: keep this device's goals over the synced baseline, or the synced goals after the limit.</summary>
    public static ConflictPlan? ResolvingGoals(Mutation mutation, JsonObject remote, Snapshot snapshot, string account, int attempts)
    {
        var result = snapshot.ShallowCopy();
        var index = result.Pending.FindIndex(m => m.Id == mutation.Id);
        if (index < 0 || remote.Id() != "insights") return null;
        var keep = attempts < AttemptLimit;
        if (keep)
        {
            var next = MutationCapture.ProductivityGoals(account, J.Read(mutation.Fields, "productivity_goals"), remote);
            var p = mutation.Copy(); p.Method = next.Method; p.Fields = next.Fields; p.Baseline = next.Baseline; p.Rebases = attempts + 1;
            result.Pending[index] = p;
        }
        else result.Pending.RemoveAt(index);
        var rows = result.RowsOf("view_preferences").Where(r => r.Id() != "insights").ToList(); rows.Add(remote.Clone());
        result.Tables["view_preferences"] = rows;
        foreach (var q in result.Pending.Where(m => m.Table == "view_preferences" && m.RecordId == "insights").ToList()) result.Apply(q);
        return new ConflictPlan(result, keep ? ConflictOutcome.Rebased : ConflictOutcome.KeptSynced);
    }

    /// <summary>
    /// A conflicting template write. A template removed elsewhere stays removed (the edit is dropped); otherwise the write is rebased
    /// on the synced row, then dropped after the attempt limit.
    /// </summary>
    public static ConflictPlan? ResolvingTemplate(Mutation mutation, JsonObject? remote, Snapshot snapshot, int attempts)
    {
        var result = snapshot.ShallowCopy();
        var index = result.Pending.FindIndex(m => m.Id == mutation.Id);
        if (index < 0) return null;
        var rows = result.RowsOf("project_templates").Where(r => !string.Equals(r.Id(), mutation.RecordId, StringComparison.OrdinalIgnoreCase)).ToList();
        ConflictOutcome outcome;
        if (remote is null) { result.Pending.RemoveAt(index); outcome = ConflictOutcome.DroppedForDeletion; }
        else
        {
            rows.Add(remote.Clone());
            if (attempts < AttemptLimit) { var p = mutation.Copy(); p.Baseline = remote.Clone(); p.Rebases = attempts + 1; result.Pending[index] = p; outcome = ConflictOutcome.Rebased; }
            else { result.Pending.RemoveAt(index); outcome = ConflictOutcome.KeptSynced; }
        }
        result.Tables["project_templates"] = rows;
        foreach (var q in result.Pending.Where(m => m.Table == "project_templates" && string.Equals(m.RecordId, mutation.RecordId, StringComparison.OrdinalIgnoreCase)).ToList()) result.Apply(q);
        return new ConflictPlan(result, outcome);
    }
}
