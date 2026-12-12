using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A saved shared completion (one task) or completion batch (several) whose answer was lost, or that could not be confirmed, together with what the
/// service says about it (the Mac's <c>SyncConflict.completionReview</c> / <c>completionBatchReview</c>). It is a read, never permission to drop the action:
/// the action stays queued until it is continued (resent or acknowledged) or cancelled through the engine.
/// </summary>
public sealed class TeamCompletionReview
{
    /// <summary>The queued header this review belongs to (always the head of the queue while the review is pending).</summary>
    public Mutation Header { get; }
    /// <summary>The service's account of a single-task completion or undo; null for a group.</summary>
    public TeamCompletion.ReviewResult? Single { get; }
    /// <summary>The service's account of a completion batch; null for a single task.</summary>
    public TeamTaskBatch.ReviewResult? Group { get; }

    public TeamCompletionReview(Mutation header, TeamCompletion.ReviewResult? single, TeamTaskBatch.ReviewResult? group)
    {
        if ((single is null) == (group is null)) throw new ArgumentException("A review is either a single completion or a group.");
        Header = header; Single = single; Group = group;
    }

    public bool IsBatch => Group is not null;
    /// <summary>The service holds a durable record of the action: it already happened.</summary>
    public bool IsRecorded => Single?.IsRecorded ?? Group!.IsRecorded;
    /// <summary>The service holds a durable cancellation: it can never happen.</summary>
    public bool IsCancelled => Single?.IsCancelled ?? Group!.IsCancelled;
    /// <summary>How many tasks the saved action covers.</summary>
    public int Count => Group?.Members.Count ?? 1;
    /// <summary>Whether the person may still change the task(s) (editor or manager and the service allows editing the current rows).</summary>
    public bool CanEdit => Single is { } s ? s.Role != TeamProjectRole.Viewer && s.CanEditCurrent : Group!.Members.All(m => m.Role != TeamProjectRole.Viewer && m.CanEditCurrent);
    /// <summary>The synced rows the service reports for the covered tasks (current state to show next to the saved action).</summary>
    public IReadOnlyList<JsonObject> SyncedTasks => Single is { Task: { } t } ? [t] : Group?.Members.Select(m => m.Task).Where(r => r is not null).Select(r => r!).ToList() ?? [];
}

public sealed partial class SyncEngine
{
    TeamCompletionReview? _review;
    ITeamCompletionService? _completionService;
    ITeamTaskBatchService? _batchService;
    readonly Dictionary<string, int> _reviewAttempts = [];

    /// <summary>The shared completion or batch waiting for a decision, or null. Another part of the app binds a review sheet to it.</summary>
    public TeamCompletionReview? PendingReview => Volatile.Read(ref _review);
    /// <summary>Raised when <see cref="PendingReview"/> is set, replaced (a refresh) or cleared (null).</summary>
    public event Action<TeamCompletionReview?>? ReviewChanged;
    /// <summary>The last plain-language result of a review operation (also raised through <see cref="ReviewMessageChanged"/>); null when there is nothing to say.</summary>
    public string? ReviewMessage { get; private set; }
    public event Action<string?>? ReviewMessageChanged;
    /// <summary>The completion and batch headers the last <see cref="CommitAsync(IEnumerable{Mutation}, CancellationToken)"/> admitted (the actions to reverse for Undo).</summary>
    public IReadOnlyList<Mutation> LastTeamActions { get; private set; } = [];

    /// <summary>The seam for the single-task completion functions; defaults to the hosted functions of this engine's backend.</summary>
    public ITeamCompletionService CompletionService { get => _completionService ??= new TeamCompletionClient(_backend); set => _completionService = value; }
    /// <summary>The seam for the batch functions (delete, restore, edit, completion); defaults to the hosted functions of this engine's backend.</summary>
    public ITeamTaskBatchService BatchService { get => _batchService ??= new TeamTaskBatchClient(_backend); set => _batchService = value; }

    // ------------------------------------------------------------------ admission and sending

    bool AdmitTeamHeader(Mutation header, Snapshot next, TeamWorkspaceAccess? access, out string? refusal)
    {
        refusal = null;
        try
        {
            if (header.Completion is { } command)
            {
                if (!string.Equals(command.Scope.Account, _account, StringComparison.OrdinalIgnoreCase) || command.Scope.Origin != BackendOrigin) throw TeamCompletion.Invalid;
                command.Body();
                if (!command.Apply(next.ShallowCopy())) throw TeamCompletion.Conflict;
            }
            else if (header.Batch is { } batch)
            {
                if (!string.Equals(batch.Account, _account, StringComparison.OrdinalIgnoreCase) || batch.Origin != BackendOrigin) throw TeamTaskBatch.Invalid;
                batch.Body();
                if (!batch.Apply(next.ShallowCopy())) throw TeamTaskBatch.Invalid;
            }
            else throw TeamCompletion.Invalid;
        }
        catch (BackendException e) { refusal = e.Message; return false; }
        if (access is not null && !access.CanSend(header, next)) { refusal = TeamQueue.UnavailableMessage; return false; }
        return true;
    }

    /// <summary>Sends the head of the queue: a completion or batch through its team function, anything else through the generic writer.</summary>
    async Task<JsonObject?> SendHeadAsync(Mutation head, CancellationToken ct)
    {
        if (head.Completion is { } command)
        {
            var receipt = await CompletionService.SendAsync(command, ct).ConfigureAwait(false);
            return new JsonObject { ["id"] = head.RecordId, ["team_completion_reply"] = receipt.Raw.DeepClone() };
        }
        if (head.Batch is { } batch)
        {
            var receipts = await BatchService.SendAsync(batch, ct).ConfigureAwait(false);
            if (!batch.IsCompletion) return null;
            var items = new JsonArray();
            foreach (var receipt in receipts) items.Add(receipt.Raw.DeepClone());
            return new JsonObject { ["id"] = head.RecordId, ["team_completion_batch_reply"] = new JsonObject { ["items"] = items } };
        }
        return await _backend.SendAsync(head, ct).ConfigureAwait(false);
    }

    async Task<bool> AcknowledgeHeaderAsync(Mutation head, JsonObject? saved, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = Snapshot.ShallowCopy();
            if (!next.Pending.Any(m => m.Id == head.Id)) return true;
            if (!TeamQueue.Acknowledge(next, head, saved)) return false;
            await PersistAsync(next, ct).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return true;
    }

    // ------------------------------------------------------------------ review state

    bool ReviewHolds(Mutation head) => Volatile.Read(ref _review) is { } review && review.Header.Id == head.Id;

    string ReviewNotice() => _review is { IsBatch: true } || _batchConflict is not null ? TeamTaskBatch.ConflictMessage : TeamCompletion.ConflictMessage;

    void SetReview(TeamCompletionReview? review, string? message = null)
    {
        Volatile.Write(ref _review, review);
        ReviewMessage = message;
        ReviewChanged?.Invoke(review);
        ReviewMessageChanged?.Invoke(message);
        if (review is null) { PublishState(State.Status, null, false); }
    }

    void SaySomething(string message) { ReviewMessage = message; ReviewMessageChanged?.Invoke(message); }

    static string ReviewKey(Mutation header) => header.Completion is { } c ? c.Source.Id() : string.Join("+", (header.Batch?.Completions.Select(x => x.Source.Id()) ?? []).Order(StringComparer.Ordinal));

    static string Say(Exception e) => e switch
    {
        TeamWorkspaceUnavailable => TeamMessages.Unavailable,
        BackendException { Kind: BackendErrorKind.AuthRequired } => TeamMessages.SignInAgain,
        BackendException be when be.Message.Length > 0 => be.Message,
        _ => TeamCompletion.UnconfirmedMessage,
    };

    /// <summary>Reads what the service recorded for a saved action whose send failed; true when a review is now pending.</summary>
    async Task<bool> InstallReviewAsync(Mutation head, CancellationToken ct)
    {
        TeamCompletionReview review;
        try
        {
            if (head.Completion is { } command) review = new TeamCompletionReview(head, await CompletionService.ReviewAsync(command, ct).ConfigureAwait(false), null);
            else if (head.Batch is { IsCompletion: true } batch) review = new TeamCompletionReview(head, null, await BatchService.ReviewAsync(batch, ct).ConfigureAwait(false));
            else return false;
        }
        catch (Exception e) when (e is BackendException or TeamWorkspaceUnavailable) { return false; }
        if (Snapshot.Pending.FirstOrDefault()?.Id != head.Id) return false;
        SetReview(review);
        return true;
    }

    /// <summary>An action blocked by lost access can still be read: a recorded or cancelled answer becomes a review (never a send).</summary>
    async Task<bool> DiscoverBlockedReviewAsync(Mutation head, CancellationToken ct)
    {
        if (ReviewHolds(head)) return true;
        TeamCompletionReview review;
        try
        {
            if (head.Completion is { } command) review = new TeamCompletionReview(head, await CompletionService.ReviewAsync(command, ct).ConfigureAwait(false), null);
            else if (head.Batch is { IsCompletion: true } batch) review = new TeamCompletionReview(head, null, await BatchService.ReviewAsync(batch, ct).ConfigureAwait(false));
            else return false;
        }
        catch (Exception e) when (e is BackendException or TeamWorkspaceUnavailable) { return false; }
        if (!review.IsRecorded && !review.IsCancelled) return false;
        if (Snapshot.Pending.FirstOrDefault()?.Id != head.Id) return false;
        SetReview(review);
        return true;
    }

    /// <summary>Reads the service for the saved completion at the head of the queue and opens its review when the service recorded or cancelled it. True when a review is now pending.</summary>
    public Task<bool> DiscoverReviewAsync(CancellationToken ct = default) => Snapshot.Pending.FirstOrDefault() is { } head ? DiscoverBlockedReviewAsync(head, ct) : Task.FromResult(false);

    Mutation? CurrentHead => Snapshot.Pending.FirstOrDefault();

    /// <summary>Asks the service again what it recorded; replaces <see cref="PendingReview"/>.</summary>
    public async Task<bool> RefreshReviewAsync(CancellationToken ct = default)
    {
        if (_review is not { } review || CurrentHead?.Id != review.Header.Id) return false;
        try
        {
            var fresh = review.Single is not null
                ? new TeamCompletionReview(review.Header, await CompletionService.ReviewAsync(review.Single.Command, ct).ConfigureAwait(false), null)
                : new TeamCompletionReview(review.Header, null, await BatchService.ReviewAsync(review.Group!.Batch, ct).ConfigureAwait(false));
            if (_review?.Header.Id != review.Header.Id) return false;
            SetReview(fresh);
            return true;
        }
        catch (Exception e) when (e is BackendException or TeamWorkspaceUnavailable) { SaySomething(Say(e)); return false; }
    }

    /// <summary>
    /// Continues the saved action: when the service recorded it the receipt is installed (the action already happened); otherwise the same frozen action
    /// is sent again by the next sync. False when later changes to the same tasks mean the receipt cannot be installed yet (the whole action stays saved).
    /// </summary>
    public async Task<bool> ContinueReviewAsync(CancellationToken ct = default)
    {
        if (_review is not { } review || review.IsCancelled) return false;
        if (CurrentHead?.Id != review.Header.Id) { SetReview(null); return false; }
        if (review.IsRecorded)
        {
            JsonObject saved;
            if (review.Single is { } single) saved = new JsonObject { ["team_completion_reply"] = single.Recorded!.DeepClone() };
            else
            {
                var items = new JsonArray();
                foreach (var member in review.Group!.Members) items.Add(member.Recorded!.DeepClone());
                saved = new JsonObject { ["team_completion_batch_reply"] = new JsonObject { ["items"] = items } };
            }
            if (!await AcknowledgeHeaderAsync(review.Header, saved, ct).ConfigureAwait(false))
            {
                SaySomething(review.IsBatch ? "Later task changes still need review. The entire saved selection and its drafts are kept." : "Your additional task changes are still saved. Keep this review for now.");
                return false;
            }
        }
        SetReview(null);
        RequestSync();
        return true;
    }

    /// <summary>Cancels the saved action and keeps the synced task(s). A recorded action cannot be cancelled (false; the review is refreshed to say so).</summary>
    public Task<bool> CancelReviewAsync(CancellationToken ct = default) => ResolveReviewAsync(rebase: false, ct);

    /// <summary>For a single task: cancels the saved action, then queues a fresh reviewed action on the synced task ("latest edit wins"). A group is continued instead.</summary>
    public Task<bool> RebaseReviewAsync(CancellationToken ct = default) => ResolveReviewAsync(rebase: true, ct);

    async Task<bool> ResolveReviewAsync(bool rebase, CancellationToken ct)
    {
        if (_review is not { } review) return false;
        if (CurrentHead?.Id != review.Header.Id) { SetReview(null); return false; }
        if (review.IsRecorded) return false;
        try
        {
            TeamCompletionReview result;
            List<JsonObject>? rows;
            TeamCompletionRebase? action = null;
            if (review.Single is { } single)
            {
                var cancelled = single.IsCancelled ? single : await CompletionService.CancelAsync(single.Command, ct).ConfigureAwait(false);
                result = new TeamCompletionReview(review.Header, cancelled, null);
                if (!cancelled.IsCancelled) { SetReview(result, "This action had already synced. Review its result to continue."); return false; }
                rows = cancelled.Cancelling(Snapshot.RowsOf("tasks"));
                if (rebase && (rows is null || (action = cancelled.RebaseAction()) is null))
                { SetReview(result, "Task access or content changed. Review the current task before applying your action."); return false; }
            }
            else
            {
                var cancelled = review.Group!.IsCancelled ? review.Group : await BatchService.CancelAsync(review.Group.Batch, ct).ConfigureAwait(false);
                result = new TeamCompletionReview(review.Header, null, cancelled);
                if (!cancelled.IsCancelled) { SetReview(result, "This selection had already synced. Review its result to continue."); return false; }
                rows = cancelled.Cancelling(Snapshot.RowsOf("tasks"));
            }
            if (rows is null) { SetReview(result, "Your action was cancelled. Additional changes remain saved for review."); return false; }
            if (!await ReplaceHeadAsync(review.Header, rows, action, ct).ConfigureAwait(false))
            { SetReview(result, "Your action was cancelled. Additional changes remain saved for review."); return false; }
            SetReview(null, rebase ? "Your reviewed action is saved and ready to sync." : "Synced task kept.");
            RequestSync();
            return true;
        }
        catch (Exception e) when (e is BackendException or TeamWorkspaceUnavailable) { SaySomething(Say(e)); return false; }
    }

    /// <summary>Swaps the cancelled head for the confirmed synced rows, and for a rebase puts the fresh action in its place.</summary>
    async Task<bool> ReplaceHeadAsync(Mutation head, List<JsonObject> rows, TeamCompletionRebase? action, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = Snapshot.ShallowCopy();
            var index = next.Pending.FindIndex(m => m.Id == head.Id);
            if (index != 0) return false;
            next.Tables["tasks"] = rows;
            next.Pending.RemoveAt(index);
            if (action is not null)
            {
                Mutation fresh;
                if (action.Completion is { } command)
                {
                    fresh = TeamQueue.Header(command);
                    if (!AdmitTeamHeader(fresh, next, null, out _)) return false;
                }
                else if (action.Reopen is { } reopen) fresh = reopen;
                else return false;
                next.Apply(fresh);
                next.Pending.Insert(index, fresh);
            }
            await PersistAsync(next, ct).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// The Mac's automatic settlement: a recorded action is acknowledged; an unrecorded one is replayed on the current task when the person may still edit it
    /// (a few times, then the synced task is kept), and cancelled otherwise. True when the queue moved on.
    /// </summary>
    async Task<bool> AutoResolveReviewAsync(CancellationToken ct)
    {
        if (_review is not { } review) return false;
        var key = ReviewKey(review.Header);
        var attempts = _reviewAttempts.GetValueOrDefault(key);
        _reviewAttempts[key] = attempts + 1;
        try
        {
            if (review.IsRecorded) return await ContinueReviewAsync(ct).ConfigureAwait(false);
            var editable = review.CanEdit && attempts < SyncAutoMerge.AttemptLimit;
            if (review.IsBatch)
                return !review.IsCancelled && editable ? await ContinueReviewAsync(ct).ConfigureAwait(false) : await CancelReviewAsync(ct).ConfigureAwait(false);
            if (editable)
            {
                if (await RebaseReviewAsync(ct).ConfigureAwait(false)) return true;
                return _review is { IsCancelled: false } && await ContinueReviewAsync(ct).ConfigureAwait(false);
            }
            var done = await CancelReviewAsync(ct).ConfigureAwait(false);
            if (done && !review.CanEdit) SaySomething("You can view this shared project but not change it. Your change is kept in Backups and restore.");
            return done;
        }
        catch (Exception e) when (e is BackendException or TeamWorkspaceUnavailable) { SaySomething(Say(e)); return false; }
    }

    // ------------------------------------------------------------------ history and reviewed selections

    /// <summary>
    /// Reverses completion and batch actions (the Mac's inverse plus <c>historyAction</c>): fresh requests that name the originals, built against the rows as they are now.
    /// Pass <see cref="LastTeamActions"/> captured right after the action. False, changing nothing, when an action cannot be reversed any more.
    /// </summary>
    public async Task<bool> UndoTeamActionsAsync(IEnumerable<Mutation> headers, CancellationToken ct = default)
    {
        var tasks = Snapshot.RowsOf("tasks");
        var inverse = new List<Mutation>();
        foreach (var header in headers.Reverse())
        {
            if (TeamQueue.Undo(header, tasks) is not { } undo) { Refusal = TeamCompletion.ConflictMessage; return false; }
            inverse.Add(undo);
        }
        return inverse.Count > 0 && await CommitAsync(inverse, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The frozen selection for the "Delete shared tasks?" review: two to a hundred editable tasks of one team (null when the selection is personal, mixed, or any task is not editable).
    /// </summary>
    public TeamTaskDeletionSelection? DeletionSelection(IEnumerable<JsonObject> tasks)
    {
        if (_boundary is not { } held) return null;
        var access = new TeamWorkspaceAccess(held, BackendOrigin, Snapshot.Pending);
        var list = tasks.ToList();
        if (list.Count is < 2 or > 100 || list.Any(t => !access.IsTeamProject(t.Str("project_id")))) return null;
        var members = new List<TeamBatchMember>();
        foreach (var task in list)
        {
            if (access.ScopeFor(task.Str("project_id")) is not { } scope) return null;
            members.Add(new TeamBatchMember(task.Clone(), scope));
        }
        try { return new TeamTaskDeletionSelection(members); } catch (BackendException) { return null; }
    }

    /// <summary>True while the person may still delete this member (the project still allows editing).</summary>
    public bool PermitsDeletion(TeamBatchMember member)
        => _boundary is { } held && new TeamWorkspaceAccess(held, BackendOrigin, Snapshot.Pending).CanEditTasks(member.Scope.Project);

    /// <summary>
    /// Installs a batch the service has already confirmed (a reviewed deletion sent directly): the local rows follow it at once and nothing is queued.
    /// False when a member row moved on locally (the next read settles it).
    /// </summary>
    public async Task<bool> ApplyConfirmedBatchAsync(TeamTaskBatch batch, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = Snapshot.ShallowCopy();
            if (!batch.Apply(next)) return false;
            await PersistAsync(next, ct).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return true;
    }
}
