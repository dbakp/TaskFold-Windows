using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A saved shared edit, delete or restore selection the service refused because the tasks changed (the batch counterpart of <see cref="TeamCompletionReview"/>
/// for non-completion batches). The selection stays queued and is not resent until it is retried, kept as a draft or replaced by the synced tasks.
/// </summary>
public sealed record TeamBatchConflict(Mutation Header, string Message)
{
    public TeamTaskBatch Batch => Header.Batch!;
    public TeamBatchOperation Operation => Batch.Operation;
    public int Count => Batch.Count;
    /// <summary>The titles of the tasks the selection covers, as the saved selection held them.</summary>
    public IReadOnlyList<string> Titles => Batch.Items.Select(i => (i.Baseline?.StrOr("title") ?? "").Length > 0 ? i.Baseline!.StrOr("title") : "Untitled task").ToList();
}

public sealed partial class SyncEngine
{
    TeamBatchConflict? _batchConflict;

    /// <summary>The saved edit/delete/restore selection waiting for a decision, or null. Another part of the app binds a review sheet to it.</summary>
    public TeamBatchConflict? PendingBatchConflict => Volatile.Read(ref _batchConflict);
    /// <summary>Raised when <see cref="PendingBatchConflict"/> is set or cleared (null).</summary>
    public event Action<TeamBatchConflict?>? BatchConflictChanged;

    bool ConflictHolds(Mutation head) => Volatile.Read(ref _batchConflict) is { } c && c.Header.Id == head.Id;

    void SetBatchConflict(TeamBatchConflict? conflict)
    {
        Volatile.Write(ref _batchConflict, conflict);
        BatchConflictChanged?.Invoke(conflict);
        if (conflict is null) PublishState(State.Status, null, false);
    }

    /// <summary>Holds a non-completion batch the service refused with a conflict; true when it is now waiting for a decision (nothing is resent meanwhile).</summary>
    bool HoldBatchConflict(Mutation head, BackendException error)
    {
        if (head.Batch is not { IsCompletion: false } || !(error.IsConflict || error.Message == TeamTaskBatch.InvalidMessage)) return false;
        if (Snapshot.Pending.FirstOrDefault()?.Id != head.Id) return false;
        SetBatchConflict(new TeamBatchConflict(head, TeamTaskBatch.ConflictMessage));
        return true;
    }

    // ------------------------------------------------------------------ resolving a batch conflict

    /// <summary>Sends the same saved selection again (the next sync); the service decides.</summary>
    public Task<bool> RetryBatchConflictAsync(CancellationToken ct = default)
    {
        if (_batchConflict is not { } conflict || CurrentHead?.Id != conflict.Header.Id) { SetBatchConflict(null); return Task.FromResult(false); }
        SetBatchConflict(null);
        RequestSync();
        return Task.FromResult(true);
    }

    /// <summary>Drops the saved selection and lets the synced tasks take its place. A recovery copy is optional: pass a shelf to keep the selection as a draft first.</summary>
    public async Task<bool> KeepSyncedForConflictAsync(TeamBatchRecoveryVault? vault = null, CancellationToken ct = default)
    {
        if (_batchConflict is not { } conflict) return false;
        if (CurrentHead?.Id != conflict.Header.Id) { SetBatchConflict(null); return false; }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = Snapshot.ShallowCopy();
            if (next.Pending.FirstOrDefault()?.Id != conflict.Header.Id) return false;
            if (vault is not null)
            {
                var plan = TeamBatchRecoveryDraft.ForConflict(conflict.Batch, Snapshot);
                if (plan is null) { SaySomething(TeamBatchRecoveryDraft.InvalidMessage); return false; }
                try { vault.Save(plan.Draft); }
                catch (BackendException e) { SaySomething(e.Message); return false; }
                next = plan.Parking(Snapshot);
            }
            else next.Pending.RemoveAt(0);
            await PersistAsync(next, ct).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        SetBatchConflict(null);
        RequestSync();
        return true;
    }

    // ------------------------------------------------------------------ keeping edits as a draft

    /// <summary>
    /// A recorded completion group: later edits of its tasks and next occurrences, and the comment drafts on them, are saved as a draft on this device and leave the
    /// queue, then sync continues with the synced result (the Mac's "Keep edits as draft" in the group sheet). False when there is nothing to keep or it could not be saved.
    /// </summary>
    public async Task<bool> KeepGroupDraftAsync(TeamBatchRecoveryVault vault, CancellationToken ct = default)
    {
        if (_review is not { Group: { } group } review) return false;
        if (CurrentHead?.Id != review.Header.Id) { SetReview(null); return false; }
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var plan = TeamBatchRecoveryDraft.ForRecorded(group, Snapshot);
            if (plan is null) { SaySomething("Later changes touch other shared work. Review them separately before continuing."); return false; }
            try { vault.Save(plan.Draft); }
            catch (BackendException e) { SaySomething(e.Message); return false; }
            var next = plan.Parking(Snapshot);
            await PersistAsync(next, ct).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return await ContinueReviewAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A recorded single completion whose next occurrence was edited here: the service proves the provisional task is gone, the edited task and its comment drafts
    /// are parked on the shelf, then sync continues. False when anything changed meanwhile (everything stays saved).
    /// </summary>
    public async Task<bool> KeepSingleDraftAsync(ITeamCompletionDraftService service, TeamCompletionDraftVault vault, CancellationToken ct = default)
    {
        if (_review is not { Single: { } single } review) return false;
        if (CurrentHead?.Id != review.Header.Id) { SetReview(null); return false; }
        try
        {
            if (TeamCompletionDraft.Candidate.TryCreate(single, Snapshot) is not { } candidate) { SaySomething(TeamCompletionDraft.InvalidMessage); return false; }
            var proof = await service.RetireAsync(single.Command, ct).ConfigureAwait(false);
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var parked = candidate.Parking(Snapshot, proof);
                if (parked is null) { SaySomething("Your task changed. Check again before continuing."); return false; }
                vault.Save(candidate.Draft);
                await PersistAsync(parked, ct).ConfigureAwait(false);
                Volatile.Write(ref _snapshot, parked);
            }
            finally { _gate.Release(); }
            Changed?.Invoke();
        }
        catch (Exception e) when (e is BackendException or TeamWorkspaceUnavailable) { SaySomething(Say(e)); return false; }
        return await ContinueReviewAsync(ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ reviewed selections (assign, planning, completion)

    TeamWorkspaceAccess? CurrentAccess() => _boundary is { } held ? new TeamWorkspaceAccess(held, BackendOrigin, Snapshot.Pending) : null;

    /// <summary>True when any of these tasks belongs to a shared (team) project, so the shared selection commands apply.</summary>
    public bool HasSharedTasks(IEnumerable<JsonObject> tasks)
        => CurrentAccess() is { } access && tasks.Any(t => access.IsTeamProject(t.Str("project_id")));

    /// <summary>
    /// The frozen members of a shared selection (one to a hundred tasks of one team, all of which the person may edit), or null with the reason
    /// (the Mac's <c>captureTeamTaskPlanningAdmission</c>). A mixed personal and shared selection is refused as a whole.
    /// </summary>
    public IReadOnlyList<TeamBatchMember>? CaptureSharedSelection(IEnumerable<JsonObject> tasks, out string? why)
    {
        why = null;
        var list = tasks.ToList();
        if (CurrentAccess() is not { } access || !TeamFeatureFlags.Current.TeamsEnabled) { why = TeamQueue.UnavailableMessage; return null; }
        if (list.Count is < 1 or > 100 || list.Select(t => t.Id()).Distinct().Count() != list.Count) { why = TeamTaskBatch.InvalidMessage; return null; }
        if (list.Any(t => !access.IsTeamProject(t.Str("project_id")))) { why = "Choose tasks from one workspace for this action."; return null; }
        var members = new List<TeamBatchMember>();
        foreach (var task in list)
        {
            var project = task.Str("project_id");
            if (!access.CanEditTasks(project) || access.ScopeFor(project) is not { } scope) { why = access.ReadOnlyReason(project) ?? TeamQueue.UnavailableMessage; return null; }
            members.Add(new TeamBatchMember(task.Clone(), scope));
        }
        if (members.Select(m => m.Scope.Team).Distinct().Count() != 1) { why = "Choose tasks from one team for this action."; return null; }
        return members;
    }

    /// <summary>Null while the frozen selection still matches the live rows and the person may still edit every task; otherwise why it is paused.</summary>
    public string? SelectionRefusal(IEnumerable<TeamBatchMember> members)
    {
        if (CurrentAccess() is not { } access || !TeamFeatureFlags.Current.TeamsEnabled) return TeamQueue.UnavailableMessage;
        foreach (var member in members)
            if (Snapshot.Find("tasks", member.Source.Id()) is not { } row || !Rec.Same(row, member.Source) || !access.CanEditTasks(member.Scope.Project)) return TeamTaskBatch.ConflictMessage;
        return null;
    }

    /// <summary>The same planning change (assignment, deadline, estimate...) for every member, frozen for review; null when it cannot be built.</summary>
    public TeamTaskPlanningSelection? PlanningSelection(IReadOnlyList<TeamBatchMember> members, JsonObject fields)
    {
        try { return TeamTaskPlanningSelection.Same(members, fields); }
        catch (BackendException) { return null; }
    }

    /// <summary>A planning selection whose members each carry their own column changes (dates with their derived fields); null when it cannot be built.</summary>
    public TeamTaskPlanningSelection? PlanningSelection(IReadOnlyList<TeamBatchMember> members, IReadOnlyDictionary<string, JsonObject> changes)
    {
        try { return new TeamTaskPlanningSelection(members, changes); }
        catch (BackendException) { return null; }
    }

    /// <summary>The assignee-choice contexts of a selection, one per distinct project (for <see cref="IntersectingRecipientsService"/>).</summary>
    public IReadOnlyList<TeamTaskRecipientContext> RecipientContexts(IEnumerable<TeamBatchMember> members)
    {
        if (CurrentAccess() is not { } access) return [];
        return members.Select(m => m.Scope.Project).Distinct()
            .Select(p => new TeamTaskRecipientContext(access.Account, access.Origin, access.TeamOf(p)!, p, access.Boundary.Token, access.RoleOf(p) ?? TeamProjectRole.Viewer)).ToList();
    }

    /// <summary>Saves a reviewed planning selection as one edit batch (the Mac's <c>saveTeamTaskPlanningSelection</c>). False, with <see cref="Refusal"/>, when it cannot be saved.</summary>
    public async Task<bool> SavePlanningSelectionAsync(TeamTaskPlanningSelection selection, CancellationToken ct = default)
    {
        if (CurrentAccess() is not { } access) { Refusal = TeamQueue.UnavailableMessage; return false; }
        TeamTaskBatch batch;
        try
        {
            var current = new Dictionary<string, JsonObject>();
            foreach (var member in selection.Members) if (Snapshot.Find("tasks", member.Source.Id()) is { } row) current[member.Source.Id()] = row;
            batch = selection.Command(current, m => access.CanEditTasks(m.Scope.Project));
        }
        catch (BackendException e) { Refusal = e.Message; return false; }
        return await CommitAsync([TeamQueue.Header(batch)], ct).ConfigureAwait(false);
    }

    /// <summary>The frozen completion review of a shared selection: the chosen tasks plus their open shared subtasks. Null with the reason when it cannot be built.</summary>
    public TeamTaskCompletionSelection? CompletionSelection(IEnumerable<JsonObject> tasks, out string? why)
    {
        why = null;
        var chosen = tasks.ToList();
        var rows = Snapshot.RowsOf("tasks");
        var tree = new TaskTree(rows);
        var all = new List<JsonObject>(chosen);
        foreach (var task in chosen)
            foreach (var child in tree.Descendants(task.Id()))
                if (!Row.Completed(child) && all.All(t => t.Id() != child.Id())) all.Add(child);
        if (CaptureSharedSelection(all, out why) is not { } members) return null;
        try { return new TeamTaskCompletionSelection(members, rows, _time.GetUtcNow(), _options.ZoneId()); }
        catch (BackendException e) { why = e.Message; return null; }
    }

    /// <summary>Saves a reviewed completion selection as one completion batch. False, with <see cref="Refusal"/>, when it cannot be saved.</summary>
    public async Task<bool> SaveCompletionSelectionAsync(TeamTaskCompletionSelection selection, CancellationToken ct = default)
    {
        if (CurrentAccess() is not { } access) { Refusal = TeamQueue.UnavailableMessage; return false; }
        TeamTaskBatch batch;
        try { batch = selection.Confirm(Snapshot.RowsOf("tasks"), m => access.CanEditTasks(m.Scope.Project)); }
        catch (BackendException e) { Refusal = e.Message; return false; }
        return await CommitAsync([TeamQueue.Header(batch)], ct).ConfigureAwait(false);
    }
}
