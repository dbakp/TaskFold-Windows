using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// How shared-task completions and batches live in the offline queue (the Mac's <c>Mutation.teamCompletion</c> / <c>teamTaskBatch</c> headers):
/// building the header, projecting it onto the local rows, acknowledging a confirmed receipt, undoing it, and routing ordinary UI writes
/// (a task checkbox, a multi-selection delete or bulk edit) to the right team command. Pure and testable; the engine owns the network.
/// </summary>
public static class TeamQueue
{
    public const string UnavailableMessage = "Team editing is not available for this change. Your existing work is kept.";

    // ------------------------------------------------------------------ headers

    /// <summary>The queue entry for a completion command (id = the command's request id, as the Mac does).</summary>
    public static Mutation Header(TeamCompletion command) => new()
    {
        Id = command.RequestId, Table = "tasks", RecordId = command.Source.Id(), Method = Mutation.TeamComplete, Baseline = command.Source.Clone(), Completion = command,
    };

    /// <summary>The queue entry for a batch (id = the batch's request id; the record id is that id too).</summary>
    public static Mutation Header(TeamTaskBatch batch) => new()
    {
        Id = batch.RequestId, Table = "tasks", RecordId = batch.RequestId, Method = Mutation.TeamBatch, Batch = batch,
    };

    // ------------------------------------------------------------------ local projection

    /// <summary>Projects a header onto the local rows; false (and nothing changed) when the rows moved on or the header is unusable.</summary>
    public static bool Apply(Snapshot snapshot, Mutation header)
    {
        if (header.Completion is { } command) return command.Apply(snapshot);
        if (header.Batch is { } batch) return batch.Apply(snapshot);
        return false;
    }

    // ------------------------------------------------------------------ acknowledgement

    /// <summary>
    /// Confirms a sent header. <paramref name="saved"/> is <c>{team_completion_reply: receipt}</c> for a completion,
    /// <c>{team_completion_batch_reply: {items: [receipt...]}}</c> for a completion batch and null for any other batch.
    /// Returns false, changing nothing, when a later queued change or an edited local row means the confirmation cannot be installed
    /// without losing intent (the header then stays queued for review, exactly as on the Mac).
    /// </summary>
    public static bool Acknowledge(Snapshot snapshot, Mutation header, JsonObject? saved)
    {
        var later = snapshot.Pending.Where(m => m.Id != header.Id).ToList();
        if (header.Completion is { } command)
        {
            if (saved?.Obj("team_completion_reply") is not { } raw) return false;
            if (Reconcile(snapshot, snapshot.RowsOf("tasks"), command, raw, later, out var rows, out var changed) is false) return false;
            snapshot.Tables["tasks"] = rows!;
            snapshot.Pending.RemoveAll(m => m.Id == header.Id);
            ReplayLater(snapshot, later, changed);
            return true;
        }
        if (header.Batch is not { } batch) return false;
        if (!batch.IsCompletion)
        {
            snapshot.Pending.RemoveAll(m => m.Id == header.Id);
            return true;
        }
        if (saved?.Obj("team_completion_batch_reply")?.Arr("items") is not { } items || items.Count != batch.Completions.Count) return false;
        var work = snapshot.ShallowCopy();
        IReadOnlyList<JsonObject> current = snapshot.RowsOf("tasks");
        var union = new HashSet<string>();
        for (var i = 0; i < batch.Completions.Count; i++)
        {
            if (items[i] is not JsonObject member) return false;
            if (!Reconcile(work, current, batch.Completions[i], member, later, out var rows, out var changed)) return false;
            current = rows!; union.UnionWith(changed);
        }
        snapshot.Tables["tasks"] = current.ToList();
        snapshot.Pending.RemoveAll(m => m.Id == header.Id);
        ReplayLater(snapshot, later, union);
        return true;
    }

    static void ReplayLater(Snapshot snapshot, IReadOnlyList<Mutation> later, ISet<string> changed)
    {
        foreach (var change in later)
            if (change.Table == "tasks" && changed.Contains(change.RecordId)) snapshot.Apply(change);
    }

    /// <summary>The tasks-table part of the Mac's <c>TeamCompletion.acknowledge</c>: installs the receipt's source and successor rows, never displacing a row the person already changed.</summary>
    static bool Reconcile(Snapshot context, IReadOnlyList<JsonObject> tasks, TeamCompletion command, JsonObject raw, IReadOnlyList<Mutation> later, out List<JsonObject>? result, out HashSet<string> changed)
    {
        result = null; var touched = new HashSet<string>(); changed = touched;
        TeamCompletionReceipt receipt;
        try { receipt = command.Receipt(raw); } catch (BackendException) { return false; }
        var rows = tasks.ToList();
        foreach (var id in new[] { command.Source.Id(), command.Proposed?.Id(), receipt.Successor?.Id() }) if (id is not null) touched.Add(id);
        // A later group that mixes these rows with other optimistic tasks needs its own review.
        foreach (var next in later)
        {
            if (next.Batch is { } batch && (batch.Items.Any(i => touched.Contains(i.RecordId)) || batch.Completions.Any(c => touched.Contains(c.Source.Id()) || (c.Proposed is not null && touched.Contains(c.Proposed.Id()))))) return false;
            if (next.Completion is { } other && !touched.Contains(other.Source.Id()) && other.Proposed is { } p && touched.Contains(p.Id())) return false;
        }
        bool HasDraft(string id) => later.Any(m => m.Table == "tasks" && m.RecordId == id);
        // Offline complete, undo, redo may already project a later provisional generation; rebuild it from the queue.
        bool IsLaterProjection(JsonObject row)
        {
            var index = later.ToList().FindIndex(m => m.Completion is { Operation: TeamCompletionOperation.Complete, Proposed: { } p } && p.Id() == row.Id() && Rec.Same(p["task_generation"], row["task_generation"]));
            if (index < 0 || later[index].Completion?.Proposed is not { } proposed) return false;
            var projection = new Snapshot();
            projection.Tables["tasks"] = [proposed.Clone()];
            projection.Tables["projects"] = context.RowsOf("projects").ToList();
            foreach (var next in later.Skip(index + 1)) projection.Apply(next);
            return projection.Find("tasks", row.Id()) is { } shown && TeamCompletion.SameLocal(shown, row);
        }
        if (receipt.Task is not null && later.Any(m => m.Completion?.Source.Id() == command.Source.Id()) && !Rec.Same(receipt.Task["completion_version"], raw["source_revision"])) return false;

        if (command.Proposed is { } proposedRow && rows.FirstOrDefault(r => r.Id() == proposedRow.Id()) is { } local && Rec.Same(local["task_generation"], proposedRow["task_generation"])
            && (receipt.Successor?.Id() != local.Id() || !Rec.Same(receipt.Successor?["task_generation"], local["task_generation"])))
        {
            if (HasDraft(local.Id()) || !TeamCompletion.SameLocal(local, proposedRow)) return false;
            rows.RemoveAll(r => r.Id() == local.Id() && Rec.Same(r["task_generation"], local["task_generation"]));
        }
        if (receipt.Task is null && rows.FirstOrDefault(r => r.Id() == command.Source.Id()) is { } mine && Rec.Same(mine["task_generation"], command.Source["task_generation"]))
        {
            var fields = new JsonObject { ["completed"] = command.Operation == TeamCompletionOperation.Complete, ["completed_at"] = command.Operation == TeamCompletionOperation.Complete ? command.CompletedAt : null };
            var expected = CompletionRevision.Applying(fields, command.Source);
            if (command.Operation == TeamCompletionOperation.Undo) expected["completion_version"] = Row.IntegerOf(command.Source["completion_version"]) + 2;
            if (HasDraft(command.Source.Id()) || !TeamCompletion.SameLocal(mine, expected)) return false;
            rows.RemoveAll(r => r.Id() == command.Source.Id() && Rec.Same(r["task_generation"], command.Source["task_generation"]));
        }
        foreach (var row in new[] { receipt.Task, receipt.Successor })
        {
            if (row is null) continue;
            var i = rows.FindIndex(r => r.Id() == row.Id());
            if (i >= 0)
            {
                if (!Rec.Same(rows[i]["task_generation"], row["task_generation"]) && !IsLaterProjection(rows[i])) return false;
                rows[i] = row.Clone();
            }
            else rows.Add(row.Clone());
        }
        result = rows;
        return true;
    }

    // ------------------------------------------------------------------ history

    /// <summary>
    /// The header that reverses <paramref name="header"/> right now (the Mac's <c>inverse</c> followed by <c>historyAction</c>): a fresh request that names the original,
    /// built against the rows as they are. Null for anything that is not a completion or batch header.
    /// </summary>
    public static Mutation? Undo(Mutation header, IReadOnlyList<JsonObject> tasks)
    {
        try
        {
            if (header.Completion is { } command) return Header(command.Inverse().HistoryAction(tasks));
            if (header.Batch is { } batch) return Header(batch.Inverse().HistoryAction(tasks));
        }
        catch (BackendException) { }
        return null;
    }

    // ------------------------------------------------------------------ routing

    static bool Completes(Mutation m, JsonObject? existing)
        => m.Table == "tasks" && m.Method == Mutation.Patch && m.TeamScope is null && existing is not null && !Row.Completed(existing) && Row.MayComplete(existing)
           && m.Fields["completed"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.True
           && m.Fields.All(f => f.Key is "completed" or "completed_at");

    /// <summary>
    /// Routes ordinary UI writes that touch shared tasks to their team commands, as the Mac's store does before a commit:
    /// completing shared tasks becomes a <see cref="TeamCompletion"/> (one task) or a completion <see cref="TeamTaskBatch"/> (several), and a planning edit
    /// of two or more shared tasks of one team becomes one edit batch. The recurring successor the personal toggle planned is dropped: the command carries its own.
    /// Everything else is returned unchanged. Null with <paramref name="refusal"/> when a shared task cannot be completed or edited.
    /// </summary>
    public static List<Mutation>? Route(IReadOnlyList<Mutation> changes, Snapshot snapshot, TeamWorkspaceAccess access, DateTimeOffset now, string zone, out string? refusal)
    {
        refusal = null;
        var tasks = snapshot.RowsOf("tasks");
        JsonObject? Existing(Mutation m) => tasks.FirstOrDefault(r => string.Equals(r.Id(), m.RecordId, StringComparison.OrdinalIgnoreCase));

        var completing = new List<(Mutation Change, JsonObject Row)>();
        foreach (var m in changes)
            if (Existing(m) is { } row && access.IsTeamProject(row.Str("project_id")) && Completes(m, row)) completing.Add((m, row));

        var planning = new List<(Mutation Change, JsonObject Row)>();
        foreach (var m in changes)
            if (m.Table == "tasks" && m.Method == Mutation.Patch && m.TeamScope is null && m.Fields.Count > 0 && m.Fields.All(f => TeamTaskBatch.PlanningFields.Contains(f.Key))
                && Existing(m) is { } row && access.IsTeamProject(row.Str("project_id")) && !m.IsTeamHeader && completing.All(c => c.Change != m))
                planning.Add((m, row));
        planning = planning.GroupBy(p => p.Row.Id(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1).SelectMany(g => g).ToList();

        if (completing.Count == 0 && planning.Count < 2) return changes.ToList();

        var replaced = new Dictionary<Mutation, Mutation?>();   // a change -> the header taking its place (null: dropped)
        var order = new List<Mutation>();

        if (completing.Count > 0)
        {
            foreach (var (change, row) in completing)
                if (!access.CanEditTasks(row.Str("project_id"))) { refusal = access.ReadOnlyReason(row.Str("project_id")); return null; }
            var series = completing.SelectMany(c => new[] { c.Row.Id().ToLowerInvariant(), c.Row.StrOr("recurrence_parent_id").ToLowerInvariant() }).Where(s => s.Length > 0).ToHashSet();
            var stamp = completing.Select(c => Wire.ParseInstant(c.Change.Fields.Str("completed_at"))).FirstOrDefault(t => t is not null) ?? now;
            foreach (var group in completing.GroupBy(c => access.TeamOf(c.Row.Str("project_id"))))
            {
                var members = group.Select(c => new TeamBatchMember(c.Row.Clone(), access.ScopeFor(c.Row.Str("project_id"))!)).ToList();
                try
                {
                    var header = members.Count == 1
                        ? Header(TeamCompletion.Complete(members[0].Source, tasks, members[0].Scope, stamp, zone))
                        : Header(new TeamTaskCompletionSelection(members, tasks, stamp, zone).Command);
                    replaced[group.First().Change] = header;
                    foreach (var c in group.Skip(1)) replaced[c.Change] = null;
                }
                catch (BackendException e) { refusal = e.Message; return null; }
            }
            foreach (var m in changes)
                if (m.Table == "tasks" && m.Method == Mutation.Post && m.InsertOnly && m.Fields.StrOr("recurrence_parent_id").ToLowerInvariant() is { Length: > 0 } parent && series.Contains(parent)
                    && access.IsTeamProject(m.Fields.Str("project_id"))) replaced[m] = null;
        }

        if (planning.Count >= 2)
            foreach (var group in planning.GroupBy(p => access.TeamOf(p.Row.Str("project_id"))).Where(g => g.Count() >= 2))
            {
                if (group.Any(p => !access.CanEditTasks(p.Row.Str("project_id")))) { refusal = access.ReadOnlyReason(group.First(p => !access.CanEditTasks(p.Row.Str("project_id"))).Row.Str("project_id")); return null; }
                try
                {
                    var members = group.Select(p => new TeamBatchMember(p.Row.Clone(), access.ScopeFor(p.Row.Str("project_id"))!)).ToList();
                    var selection = new TeamTaskPlanningSelection(members, group.ToDictionary(p => p.Row.Id(), p => p.Change.Fields.Clone()));
                    var current = group.ToDictionary(p => p.Row.Id(), p => p.Row);
                    replaced[group.First().Change] = Header(selection.Command(current, m => access.CanEditTasks(m.Scope.Project)));
                    foreach (var p in group.Skip(1)) replaced[p.Change] = null;
                }
                catch (BackendException e) { refusal = e.Message; return null; }
            }

        foreach (var m in changes)
        {
            if (!replaced.TryGetValue(m, out var header)) order.Add(m);
            else if (header is not null) order.Add(header);
        }
        return order;
    }

    /// <summary>
    /// The Mac's multi-patch rule (<c>TeamTaskBatch.preparing</c>): after routing, two or more writes where any is a plain patch of a shared task are refused whole.
    /// Reviewed selections (completion, planning and delete batches) are headers and never count.
    /// </summary>
    public static bool HasUnreviewedPatch(IReadOnlyList<Mutation> changes, Snapshot snapshot, TeamWorkspaceAccess access)
        => changes.Count > 1 && changes.Any(m => m is { Table: "tasks", Method: Mutation.Patch } && !m.IsTeamHeader
            && (m.TeamScope is not null || (snapshot.RowsOf("tasks").FirstOrDefault(r => string.Equals(r.Id(), m.RecordId, StringComparison.OrdinalIgnoreCase)) is { } row && access.IsTeamProject(row.Str("project_id")))));

    /// <summary>Groups scoped single-task deletions into one batch per team (the Mac's <c>TeamTaskBatch.preparing</c>); a lone deletion stays a lifecycle write. Throws a <see cref="BackendException"/> for a selection the service would refuse.</summary>
    public static List<Mutation> PrepareDeletes(IReadOnlyList<Mutation> scopedDeletes, Snapshot snapshot)
    {
        var result = new List<Mutation>();
        foreach (var group in scopedDeletes.GroupBy(d => TeamTaskEditScope.Of(d) is { } s ? (s.Account, s.Origin, s.Team) : default))
        {
            var list = group.ToList();
            if (list.Count >= 2 && TeamTaskBatch.PrepareDelete(list, snapshot) is { } batch) result.Add(Header(batch));
            else result.AddRange(list);
        }
        return result;
    }
}
