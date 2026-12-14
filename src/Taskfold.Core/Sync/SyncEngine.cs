using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

[assembly: InternalsVisibleTo("Taskfold.Core.Tests")]

namespace Taskfold.Core;

/// <summary>Where sync stands, for a status indicator.</summary>
public enum SyncStatus { Idle, Syncing, Offline, Error, NeedsSignIn }

/// <summary>A point-in-time description of sync. <see cref="PendingCount"/> counts queued, unsent writes.</summary>
public sealed record SyncState(SyncStatus Status, int PendingCount, DateTimeOffset? LastSynced, string? Message = null, bool Blocked = false);

/// <summary>A queued write conflicted with a newer synced row and was settled automatically.</summary>
public sealed record SyncConflictInfo(Mutation Mutation, JsonObject? Remote, ConflictOutcome Outcome);

/// <summary>Knobs for tests and hosts. Defaults match the Mac client.</summary>
public sealed class SyncEngineOptions
{
    /// <summary>A sync shorter than this never reports <see cref="SyncStatus.Syncing"/>. Zero reports it at once.</summary>
    public TimeSpan SyncingIndicatorDelay { get; set; } = SyncTiming.SyncingIndicatorDelay;
    /// <summary>Whether <see cref="SyncEngine.CommitAsync"/> starts a sync (true on the Mac: a commit pushes at once).</summary>
    public bool AutoSyncOnCommit { get; set; } = true;
    /// <summary>Jitter source for retry backoff, in [0, 1).</summary>
    public Func<double> Jitter { get; set; } = () => Random.Shared.NextDouble();
    /// <summary>Whether a server without the workspace boundary function may be read unfiltered.</summary>
    public bool AllowLegacyWorkspace { get; set; } = true;
    /// <summary>
    /// Whether a shared completion or batch whose answer was lost is settled the way the Mac settles it without asking: an action the service recorded is
    /// acknowledged, an unrecorded one is replayed on the current task (latest wins) or cancelled when the person can no longer edit it. When false the
    /// engine only holds <see cref="SyncEngine.PendingReview"/> for a review screen to resolve.
    /// </summary>
    public bool AutoResolveTeamReviews { get; set; } = true;
    /// <summary>The time zone (IANA id) a shared completion is stamped with; defaults to this machine's zone.</summary>
    public Func<string> ZoneId { get; set; } = () => TimeZoneInfo.Local.HasIanaId ? TimeZoneInfo.Local.Id
        : TimeZoneInfo.TryConvertWindowsIdToIanaId(TimeZoneInfo.Local.Id, out var iana) ? iana : "UTC";
}

/// <summary>
/// The durable offline queue and the sync loop. <see cref="CommitAsync"/> applies writes optimistically, persists the
/// snapshot and queue (atomic file replace) and triggers a sync. <see cref="SyncNowAsync"/> pushes the queue first-in
/// first-out, reads every table, and merges the read with writes still pending. Syncs never overlap: a request that
/// arrives while one runs is coalesced into exactly one follow-up run. Team projects are hidden, never deleted.
/// </summary>
public sealed partial class SyncEngine : IAsyncDisposable
{
    readonly Backend _backend;
    readonly string _account;
    readonly string _path;
    readonly TimeProvider _time;
    readonly SyncEngineOptions _options;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly object _runLock = new();
    readonly CancellationTokenSource _cts = new();
    readonly ReconnectBackoff _retryBackoff = new();

    Snapshot _snapshot = new();
    WorkspaceBoundary? _boundary;
    DateTimeOffset? _lastSynced;
    DateTimeOffset _lastAttempt;
    SyncState _state;
    Task<SyncState>? _run;
    bool _runAgain;
    bool _realtimeConnected, _suspended;
    CancellationTokenSource? _retryCts;
    Task? _poll;
    CancellationTokenSource? _pollCts;
    bool _disposed;

    /// <summary>Raised after the snapshot was replaced (a commit, an acknowledgement, a conflict resolution or a read).</summary>
    public event Action? Changed;
    /// <summary>Raised when <see cref="State"/> changes.</summary>
    public event Action<SyncState>? StateChanged;
    /// <summary>Raised when a conflicting write was settled automatically (rebased, dropped for a deletion, or kept synced).</summary>
    public event Action<SyncConflictInfo>? ConflictSurfaced;

    /// <param name="backend">The signed-in backend.</param>
    /// <param name="accountId">The account whose workspace this is; it names the file, so accounts never mix.</param>
    /// <param name="directory">Where the snapshot and queue persist.</param>
    public SyncEngine(Backend backend, string accountId, string directory, TimeProvider? time = null, SyncEngineOptions? options = null)
    {
        _backend = backend;
        _account = accountId.ToLowerInvariant();
        _path = Path.Combine(directory, "workspace-" + _account + ".json");
        _time = time ?? backend.Time;
        _options = options ?? new SyncEngineOptions();
        _state = new SyncState(SyncStatus.Idle, 0, null);
    }

    /// <summary>The held rows with pending writes applied. Treat as read-only; it is replaced, never mutated, when something changes.</summary>
    public Snapshot Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>The cache file this engine could not read and set aside at <see cref="InitializeAsync"/> (null when it read fine). The original is kept whole next to where it was.</summary>
    public string? SetAsideFile { get; private set; }
    public SyncState State => Volatile.Read(ref _state);
    public int PendingCount => Snapshot.Pending.Count;
    /// <summary>The access boundary of the last successful sync; null before the first sync or on a legacy server.</summary>
    public WorkspaceBoundary? Boundary => _boundary;
    public bool RealtimeConnected { get => _realtimeConnected; set => _realtimeConnected = value; }
    /// <summary>True while the app sits idle and the realtime socket is deliberately closed.</summary>
    public bool Suspended { get => _suspended; set => _suspended = value; }

    // ------------------------------------------------------------------ persistence

    /// <summary>Loads the persisted snapshot and queue, if any. An unreadable file is set aside (renamed), never deleted.</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(_path))
            {
                try
                {
                    var o = Rec.ParseObject(await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false));
                    if (!string.Equals(o.Str("account"), _account, StringComparison.OrdinalIgnoreCase)) throw new FormatException("wrong account");
                    _snapshot = Snapshot.FromJson(o);
                    _lastSynced = Wire.ParseInstant(o.Str("lastSynced"));
                }
                catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidCastException)
                {
                    SetAsideFile = PreservedWorkspaceFile.AsideName(_path, _time.GetUtcNow());
                    File.Move(_path, SetAsideFile, overwrite: true);
                    _snapshot = new Snapshot();
                }
            }
        }
        finally { _gate.Release(); }
        PublishState(State.Status, State.Message, State.Blocked);
        Changed?.Invoke();
    }

    async Task PersistAsync(Snapshot snapshot, CancellationToken ct)
    {
        var o = snapshot.ToJson();
        o["account"] = _account;
        o["lastSynced"] = _lastSynced is { } t ? Wire.Instant(t) : null;
        var bytes = System.Text.Encoding.UTF8.GetBytes(o.ToJsonString(Rec.Compact));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
                stream.Flush(true);
            }
            // Windows can deny the replace for a moment while a scanner or reader holds the old file: retry briefly.
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, _path, overwrite: true); break; }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException && attempt < 8) { await Task.Delay(15 * (attempt + 1), CancellationToken.None).ConfigureAwait(false); }
            }
        }
        catch { try { File.Delete(tmp); } catch (IOException) { } throw; }
    }

    // ------------------------------------------------------------------ commit

    /// <summary>
    /// Queues writes: each is prepared (<see cref="MutationCapture.Prepare"/>), applied to the snapshot, appended to the queue, and the
    /// result is persisted before this returns. Then a sync starts (unless disabled). Returns false, changing nothing, when a write was recorded
    /// against a task incarnation that no longer exists.
    /// </summary>
    public async Task<bool> CommitAsync(IEnumerable<Mutation> mutations, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = Snapshot.ShallowCopy();
            var any = false;
            Refusal = null;
            LastTeamActions = [];
            var access = _boundary is { } held ? new TeamWorkspaceAccess(held, BackendOrigin, next.Pending) : null;
            var list = mutations.ToList();
            var headers = new List<Mutation>();
            // Completing shared tasks, and bulk-editing them, are team commands: route the ordinary writes the views make (the Mac does this in its store).
            if (access is not null)
            {
                if (TeamQueue.Route(list, next, access, _time.GetUtcNow(), _options.ZoneId(), out var routeRefusal) is not { } routed) { Refusal = routeRefusal; return false; }
                list = routed;
                // The Mac's rule: several writes where any is a plain edit of a shared task are not a reviewed selection, so none is saved.
                if (TeamQueue.HasUnreviewedPatch(list, next, access)) { Refusal = TeamTaskBatch.InvalidMessage; return false; }
            }
            var deletes = new List<Mutation>();
            bool Admit(Mutation prepared, JsonObject? existing)
            {
                if (TeamTaskEditScope.Of(prepared) is { } teamScope)
                {
                    try { teamScope.Capturing(prepared, existing); }
                    catch (BackendException e) { Refusal = e.Message; return false; }
                }
                if (!TaskGeneration.PermitsLocalAction(prepared, existing)) return false;
                next.Apply(prepared);
                next.Pending.Add(prepared);
                any = true;
                return true;
            }
            bool AdmitHeader(Mutation header)
            {
                if (!AdmitTeamHeader(header, next, access, out var why)) { Refusal = why; return false; }
                next.Apply(header);
                next.Pending.Add(header);
                headers.Add(header);
                any = true;
                return true;
            }
            foreach (var m0 in list)
            {
                var m = m0;
                if (m.IsTeamHeader) { if (!AdmitHeader(m)) return false; continue; }
                var existing = next.RowsOf(m.Table).FirstOrDefault(r => r.Id() == m.RecordId);
                if (access is not null && m.TeamScope is null)
                {
                    if (access.Scope(m, existing, _account, out var why) is not { } scoped) { Refusal = why; return false; }
                    m = scoped;
                }
                var prepared = MutationCapture.Prepare(m, existing, _time);
                // Two or more shared deletions of one team are one batch (one request, one Undo); decided once the whole commit has been scoped.
                if (prepared.Method == Mutation.Delete && prepared.Table == "tasks" && TeamTaskEditScope.Of(prepared) is not null) { deletes.Add(prepared); continue; }
                if (!Admit(prepared, existing)) return false;
            }
            if (deletes.Count > 0)
            {
                List<Mutation> deletions;
                try { deletions = TeamQueue.PrepareDeletes(deletes, next); }
                catch (BackendException e) { Refusal = e.Message; return false; }
                foreach (var d in deletions)
                    if (d.IsTeamHeader ? !AdmitHeader(d) : !Admit(d, next.RowsOf("tasks").FirstOrDefault(r => r.Id() == d.RecordId))) return false;
            }
            LastTeamActions = headers;
            if (!any) return true;
            await PersistAsync(next, ct).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        PublishState(State.Status == SyncStatus.Syncing ? SyncStatus.Syncing : State.Status, State.Message, State.Blocked);
        if (_options.AutoSyncOnCommit) RequestSync();
        return true;
    }

    public Task<bool> CommitAsync(Mutation mutation, CancellationToken ct = default) => CommitAsync(new[] { mutation }, ct);

    /// <summary>Fire-and-forget sync request; failures are reflected in <see cref="State"/>.</summary>
    public void RequestSync()
    {
        if (_disposed) return;
        _ = SyncNowAsync();
    }

    // ------------------------------------------------------------------ the sync run

    /// <summary>
    /// Pushes the queue, reads the workspace and merges. Serialized: if a sync is running this call joins it and asks for exactly one
    /// more run afterwards. The returned state is the state when the run (and any follow-up) finished.
    /// </summary>
    public Task<SyncState> SyncNowAsync(CancellationToken ct = default)
    {
        Task<SyncState> run;
        lock (_runLock)
        {
            if (_disposed) return Task.FromResult(State);
            if (_run is not null) { _runAgain = true; run = _run; }
            else run = _run = Task.Run(RunLoopAsync);
        }
        return ct.CanBeCanceled ? run.WaitAsync(ct) : run;
    }

    /// <summary>Completes when no sync is running or queued.</summary>
    public Task WaitForIdleAsync()
    {
        Task<SyncState>? run;
        lock (_runLock) run = _run;
        return run ?? Task.CompletedTask;
    }

    async Task<SyncState> RunLoopAsync()
    {
        while (true)
        {
            lock (_runLock) _runAgain = false;
            try { await PerformSyncAsync(_cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            lock (_runLock)
            {
                if (!_runAgain || _disposed) { _run = null; return State; }
            }
        }
    }

    void ResyncSoon() { lock (_runLock) _runAgain = true; }

    async Task PerformSyncAsync(CancellationToken ct)
    {
        _lastAttempt = _time.GetUtcNow();
        if (_backend.Session is null) { PublishState(SyncStatus.NeedsSignIn, "Sign in to sync. Your changes are saved on this device.", false); return; }
        var generation = _backend.SessionGeneration;
        using var indicator = new CancellationTokenSource();
        StartIndicator(indicator.Token);
        var blocked = false;
        var reviewHeld = false;
        try
        {
            WorkspaceBoundary? boundary = null;
            try { boundary = await _backend.GetBoundaryAsync(ct).ConfigureAwait(false); }
            catch (BackendException e) when (e.Kind == BackendErrorKind.WorkspaceUnavailable && _options.AllowLegacyWorkspace) { }

            // 1. Push the queue, first in first out, stopping at the first write that cannot be sent.
            var progressed = true;
            while (progressed)
            {
                progressed = false;
                var head = Snapshot.Pending.FirstOrDefault();
                if (head is null) break;
                if (IsBlocked(head, boundary))
                {
                    // A recorded or cancelled team action can still be read, so its confirmation is not lost behind a revoked role (never sends anything).
                    if (head.IsTeamHeader && await DiscoverBlockedReviewAsync(head, ct).ConfigureAwait(false)) { reviewHeld = true; break; }
                    blocked = true; break;
                }
                // A head the server refused is not retried on every sync: the read below still runs.
                if (IsRefused(head)) break;
                // A shared completion or batch waiting for a decision is not resent until it is resolved.
                if (ReviewHolds(head) || ConflictHolds(head)) { reviewHeld = true; break; }
                JsonObject? saved;
                try { saved = await SendHeadAsync(head, ct).ConfigureAwait(false); }
                catch (BackendException e) when (head.IsTeamHeader && !e.NeedsSignIn)
                {
                    // The Mac reads what the service recorded for the exact request before it gives up on it.
                    if (await InstallReviewAsync(head, ct).ConfigureAwait(false))
                    {
                        if (_options.AutoResolveTeamReviews && await AutoResolveReviewAsync(ct).ConfigureAwait(false)) { progressed = true; continue; }
                        reviewHeld = true; break;
                    }
                    // A saved edit/delete selection the service refused waits for a decision instead of being resent.
                    if (HoldBatchConflict(head, e)) { reviewHeld = true; break; }
                    if (e.IsConflict) ConflictSurfaced?.Invoke(new SyncConflictInfo(head, null, ConflictOutcome.Unresolved));
                    throw;
                }
                catch (BackendException e) when (e.IsConflict)
                {
                    if (await ResolveConflictAsync(head, ct).ConfigureAwait(false)) { progressed = true; continue; }
                    throw;
                }
                catch (BackendException e) when (!e.IsTransient && !e.NeedsSignIn)
                {
                    // A personal edit to a task deleted on another device can never apply: deletion wins.
                    if (head.Table == "tasks" && head.Method == Mutation.Patch && await TryDropForDeletedTaskAsync(head, ct).ConfigureAwait(false)) { progressed = true; continue; }
                    if (!SendRefusal.IsRefusal(e)) throw;
                    // A plain refusal must not stall reads: park the change, send the independent ones behind it, then read.
                    lock (_refused) { _refused.Add(head.Id); _refusalReason = e.Message; }
                    if (await RotateRefusedHeadAsync(ct).ConfigureAwait(false)) { progressed = true; continue; }
                    break;
                }
                if (head.IsTeamHeader)
                {
                    if (!await AcknowledgeHeaderAsync(head, saved, ct).ConfigureAwait(false))
                    {
                        // Later edits of these rows (or a changed row) mean the receipt cannot be installed silently; the saved action stays for review.
                        if (await InstallReviewAsync(head, ct).ConfigureAwait(false))
                        {
                            if (_options.AutoResolveTeamReviews && await AutoResolveReviewAsync(ct).ConfigureAwait(false)) { progressed = true; continue; }
                            reviewHeld = true; break;
                        }
                        throw head.Completion is not null ? TeamCompletion.Conflict : TeamTaskBatch.Conflict;
                    }
                }
                else await AcknowledgeAsync(head, saved, ct).ConfigureAwait(false);
                progressed = true;
            }
            ct.ThrowIfCancellationRequested();
            if (_backend.SessionGeneration != generation) throw new OperationCanceledException("The session changed.");

            // 2. Read every table consistently and merge it with what is still pending.
            var read = await _backend.ReadWorkspaceAsync(boundary, _options.AllowLegacyWorkspace, ct: ct).ConfigureAwait(false);
            if (_backend.SessionGeneration != generation) throw new OperationCanceledException("The session changed.");
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var next = Snapshot.ShallowCopy();
                next.MergeRemote(read.Tables);
                _lastSynced = _time.GetUtcNow();
                await PersistAsync(next, ct).ConfigureAwait(false);
                Volatile.Write(ref _snapshot, next);
                _boundary = read.Boundary;
            }
            finally { _gate.Release(); }
            Changed?.Invoke();
            _retryBackoff.Reset();
            CancelRetry();
            var refusedHead = Snapshot.Pending.FirstOrDefault() is { } first && IsRefused(first);
            var reviewing = reviewHeld || (Snapshot.Pending.FirstOrDefault() is { } waiting && (ReviewHolds(waiting) || ConflictHolds(waiting)));
            if (blocked) PublishState(SyncStatus.Idle, "Some changes are waiting: they belong to a project this app cannot edit.", true);
            else if (reviewing) PublishState(SyncStatus.Idle, ReviewNotice(), true);
            else if (refusedHead) PublishState(SyncStatus.Idle, RefusalNotice(), true);
            else PublishState(SyncStatus.Idle, null, false);
            // A write committed while the read ran still needs sending. A refused head waits for an explicit sync instead of a busy loop.
            if (!blocked && !refusedHead && !reviewing && Snapshot.Pending.Count > 0) ResyncSoon();
        }
        catch (BackendException e) { OnFailure(e); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The session changed under the request; the next sync (after sign-in) starts clean.
            PublishState(_backend.Session is null ? SyncStatus.NeedsSignIn : SyncStatus.Idle, null, false);
        }
        finally { indicator.Cancel(); }
    }

    void StartIndicator(CancellationToken stop)
    {
        var delay = _options.SyncingIndicatorDelay;
        if (delay <= TimeSpan.Zero) { PublishState(SyncStatus.Syncing, null, false); return; }
        _ = Task.Delay(delay, _time, stop).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully && !stop.IsCancellationRequested) PublishState(SyncStatus.Syncing, null, false);
        }, TaskScheduler.Default);
    }

    // ------------------------------------------------------------------ refused writes

    /// <summary>
    /// Writes the server refused during this engine's life. They stay queued and are not resent automatically.
    /// An engine belongs to one account, so switching accounts starts with an empty set.
    /// </summary>
    readonly HashSet<string> _refused = new(StringComparer.OrdinalIgnoreCase);
    string _refusalReason = "";

    bool IsRefused(Mutation m) { lock (_refused) return _refused.Contains(m.Id); }

    /// <summary>An explicit "Sync now": refused writes get one more try.</summary>
    public void RetryRefused() { lock (_refused) { _refused.Clear(); _refusalReason = ""; } }

    string RefusalNotice()
    {
        int count; string reason;
        lock (_refused) { reason = _refusalReason; count = Snapshot.Pending.Count(m => _refused.Contains(m.Id)); }
        return SendRefusal.Notice(count, reason);
    }

    /// <summary>Moves a refused head behind the independent writes, when <see cref="SendRefusal.Rotated"/> allows it, and persists the order.</summary>
    async Task<bool> RotateRefusedHeadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<Mutation>? rotated;
            lock (_refused) rotated = SendRefusal.Rotated(Snapshot.Pending, _refused);
            if (rotated is null) return false;
            var next = Snapshot.ShallowCopy();
            next.Pending = rotated;
            await PersistAsync(next, ct).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);
            return true;
        }
        finally { _gate.Release(); }
    }

    async Task AcknowledgeAsync(Mutation sent, JsonObject? saved, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = Snapshot.ShallowCopy();
            next.Acknowledge(sent, saved);
            await PersistAsync(next, ct).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    /// <summary>
    /// Whether a queued write touches a team project. Team content is read-only here: the write stays queued
    /// (never sent, never discarded) and nothing is deleted on the server.
    /// </summary>
    bool IsBlocked(Mutation m, WorkspaceBoundary? boundary)
    {
        if (boundary is null) return m.TeamScope is not null || m.IsTeamHeader;
        return !new TeamWorkspaceAccess(boundary, BackendOrigin, Snapshot.Pending).CanSend(m, Snapshot);
    }

    string BackendOrigin => CloudText.Origin(_backend.Config.Url.TrimEnd('/')) ?? "";

    /// <summary>Why the last <see cref="CommitAsync(IEnumerable{Mutation}, CancellationToken)"/> refused a write to a team project, in the Mac's words; null otherwise.</summary>
    public string? Refusal { get; private set; }

    async Task<bool> TryDropForDeletedTaskAsync(Mutation head, CancellationToken ct)
    {
        JsonObject? row;
        try { row = await _backend.GetRowAsync("tasks", head.RecordId, ct).ConfigureAwait(false); }
        catch (BackendException) { return false; }
        if (row is not null) return false;
        await ApplyPlanAsync(SyncAutoMerge.DroppingEdits(head.RecordId, Snapshot), ct).ConfigureAwait(false);
        ConflictSurfaced?.Invoke(new SyncConflictInfo(head, null, ConflictOutcome.DroppedForDeletion));
        return true;
    }

    async Task ApplyPlanAsync(Snapshot next, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await PersistAsync(next, ct).ConfigureAwait(false);
            Volatile.Write(ref _snapshot, next);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    /// <summary>Settles a conflicting write. Returns true when the queue can continue.</summary>
    async Task<bool> ResolveConflictAsync(Mutation head, CancellationToken ct)
    {
        ConflictPlan? plan = null;
        JsonObject? remote = null;
        var attempts = head.Rebases;
        switch (head.Table)
        {
            case "tasks" when head.Method is Mutation.Patch or Mutation.Delete:
                remote = await _backend.GetRowAsync("tasks", head.RecordId, ct).ConfigureAwait(false);
                if (remote is null)
                {
                    if (head.Method == Mutation.Delete) { await AcknowledgeAsync(head, null, ct).ConfigureAwait(false); return true; }
                    await ApplyPlanAsync(SyncAutoMerge.DroppingEdits(head.RecordId, Snapshot), ct).ConfigureAwait(false);
                    ConflictSurfaced?.Invoke(new SyncConflictInfo(head, null, ConflictOutcome.DroppedForDeletion));
                    return true;
                }
                plan = SyncAutoMerge.ResolvingTask(head, remote, Snapshot, attempts);
                break;
            case "focus_sessions":
                remote = await _backend.GetRowAsync("focus_sessions", "current", ct).ConfigureAwait(false)
                    ?? new JsonObject { ["id"] = "current", ["user_id"] = _account, ["revision"] = 0, ["action_id"] = null, ["state"] = null };
                plan = SyncAutoMerge.ResolvingFocus(head, remote, Snapshot, _account, attempts);
                break;
            case "view_preferences" when head.RecordId == "insights":
                remote = await _backend.GetRowAsync("view_preferences", "insights", ct).ConfigureAwait(false)
                    ?? new JsonObject { ["id"] = "insights", ["user_id"] = _account, ["productivity_goals"] = null };
                plan = SyncAutoMerge.ResolvingGoals(head, remote, Snapshot, _account, attempts);
                break;
            case "project_templates":
                remote = await _backend.GetRowAsync("project_templates", head.RecordId, ct).ConfigureAwait(false);
                plan = SyncAutoMerge.ResolvingTemplate(head, remote, Snapshot, attempts);
                break;
        }
        if (plan is null)
        {
            ConflictSurfaced?.Invoke(new SyncConflictInfo(head, remote, ConflictOutcome.Unresolved));
            return false;
        }
        await ApplyPlanAsync(plan.Snapshot, ct).ConfigureAwait(false);
        ConflictSurfaced?.Invoke(new SyncConflictInfo(head, remote, plan.Outcome));
        return true;
    }

    // ------------------------------------------------------------------ state and retry

    static string Describe(BackendException e) => e.Kind switch
    {
        BackendErrorKind.Offline => "You're offline. Changes saved on this device will sync when you reconnect.",
        BackendErrorKind.Transient when e.Code == "timeout" => "Sync took too long. Your saved changes are still on this device. Try again.",
        BackendErrorKind.Unconfirmed => "Sync couldn't be confirmed. Your changes are saved on this device. Try syncing again.",
        BackendErrorKind.AuthRequired => "Sign in again to sync. Your changes are saved on this device.",
        BackendErrorKind.Conflict => "A change needs review before it can sync. Your change is saved on this device.",
        _ => "Sync paused: " + e.Message,
    };

    void OnFailure(BackendException e)
    {
        var status = e.Kind switch
        {
            BackendErrorKind.Offline => SyncStatus.Offline,
            BackendErrorKind.AuthRequired => SyncStatus.NeedsSignIn,
            _ => SyncStatus.Error,
        };
        PublishState(status, Describe(e), false);
        if (status != SyncStatus.NeedsSignIn) ScheduleRetry();
    }

    void ScheduleRetry()
    {
        if (_disposed) return;
        var delay = _retryBackoff.Next(_options.Jitter());
        var cts = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref _retryCts, cts);
        old?.Cancel();
        _ = Task.Delay(delay, _time, cts.Token).ContinueWith(t => { if (t.IsCompletedSuccessfully) RequestSync(); }, TaskScheduler.Default);
    }

    void CancelRetry() => Interlocked.Exchange(ref _retryCts, null)?.Cancel();

    /// <summary>The delay the next failure-retry will use (for tests and diagnostics).</summary>
    internal int RetryAttempts => _retryBackoff.Attempt;

    void PublishState(SyncStatus status, string? message, bool blocked)
    {
        var next = new SyncState(status, Snapshot.Pending.Count, _lastSynced, message, blocked);
        SyncState previous;
        do
        {
            previous = _state;
            if (previous == next) return;
        } while (Interlocked.CompareExchange(ref _state, next, previous) != previous);
        StateChanged?.Invoke(next);
    }

    // ------------------------------------------------------------------ safety poll

    /// <summary>Starts the safety poll: every 30 s it checks whether the poll interval (600 s joined, 60 s realtime down, 900 s suspended) has passed since the last sync attempt.</summary>
    public void StartPolling()
    {
        if (_poll is not null) return;
        _lastAttempt = _time.GetUtcNow();
        _pollCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _poll = Task.Run(() => PollLoopAsync(_pollCts.Token));
    }

    public async Task StopPollingAsync()
    {
        var cts = _pollCts; var task = _poll;
        _pollCts = null; _poll = null;
        if (cts is null) return;
        cts.Cancel();
        try { if (task is not null) await task.ConfigureAwait(false); } catch (OperationCanceledException) { }
        cts.Dispose();
    }

    async Task PollLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(SyncTiming.PollWaitSlice, _time, ct).ConfigureAwait(false);
                PollTick();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One poll check: syncs when the current poll interval has elapsed since the last attempt.</summary>
    internal bool PollTick()
    {
        var interval = SyncTiming.PollInterval(_realtimeConnected, _suspended);
        if (_time.GetUtcNow() - _lastAttempt < interval) return false;
        RequestSync();
        return true;
    }

    // ------------------------------------------------------------------ disposal

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        Task<SyncState>? run;
        lock (_runLock) { _disposed = true; run = _run; }
        _cts.Cancel();
        CancelRetry();
        await StopPollingAsync().ConfigureAwait(false);
        if (run is not null) { try { await run.ConfigureAwait(false); } catch (OperationCanceledException) { } }
        _cts.Dispose();
    }
}
