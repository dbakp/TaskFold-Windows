using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>How the app is being used right now.</summary>
public enum AccountMode { SignedOut, Local, Cloud }

/// <summary>
/// The app's single source of truth: the account, the local snapshot, and the sync machinery.
/// Views read <see cref="Snapshot"/> and call <see cref="CommitAsync"/>; everything else
/// (queueing, pushing, re-reading, realtime) happens behind it.
/// </summary>
public sealed class AppHost
{
    public static AppHost Current { get; private set; } = null!;

    public AppPaths Paths { get; }
    public AppSettings Settings { get; }
    public Backend Backend { get; }

    public AccountMode Mode { get; private set; } = AccountMode.SignedOut;
    public SyncEngine? Engine { get; private set; }
    public SyncState SyncState { get; private set; } = new(SyncStatus.Idle, 0, null);
    public bool RealtimeConnected { get; private set; }

    Snapshot _local = new();
    // The signed-in ledger is read from the server (never written here) and held beside the snapshot, so a sync stays one fixed set of reads.
    IReadOnlyList<JsonObject> _activityRows = [];
    IReadOnlyList<JsonObject> _activityEpoch = [];
    int _activityBusy;
    DateTimeOffset _activityAt = DateTimeOffset.MinValue;
    RealtimeChannel? _channel;
    CancellationTokenSource? _channelCts;
    readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Raised on the UI thread whenever rows changed (local edit or sync).</summary>
    public event Action? DataChanged;
    /// <summary>Raised on the UI thread when the account mode changed.</summary>
    public event Action? AccountChanged;
    /// <summary>Raised on the UI thread when sync status changed.</summary>
    public event Action? SyncStateChanged;
    /// <summary>A write could not be merged and the synced version was kept.</summary>
    public event Action<string>? Notice;

    /// <summary>The workspace file that could not be read at the last open and was set aside whole (null when the last open read fine). Back up and restore offers it for export.</summary>
    public string? SetAsideFile { get; private set; }

    public AppHost(AppPaths paths, AppSettings settings, Backend backend)
    {
        Paths = paths; Settings = settings; Backend = backend;
        Current = this;
    }

    public static AppHost Create(AppPaths? paths = null)
    {
        paths ??= AppPaths.Current;
        paths.EnsureCreated();
        var settings = new AppSettings(paths.SettingsFile);
        var backend = new Backend(BackendConfig.Hosted, vault: new FileSessionVault(Path.Combine(paths.Secrets, "session.bin")));
        return new AppHost(paths, settings, backend);
    }

    public Snapshot Snapshot => Engine?.Snapshot ?? _local;
    public string UserId => Mode == AccountMode.Cloud ? Backend.Session?.User.Id ?? "" : LocalUserId;
    public string? Email => Backend.Session?.User.Email;
    public TimeZoneInfo Zone => TimeZoneInfo.Local;
    public string ZoneId => ReminderTimeZones.IanaId(TimeZoneInfo.Local) is var id && Civil.Zone(id) is not null ? id : "UTC";
    public DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    /// <summary>The fixed owner id of the on-device workspace, as on the Mac.</summary>
    public const string LocalUserId = "00000000-0000-4000-8000-000000000000";
    string LocalFile => Path.Combine(Paths.Cache, "signed-out.json");

    public IReadOnlyList<JsonObject> Rows(string table)
        => Mode == AccountMode.Cloud && table is TaskActivity.Table or TaskActivity.EpochTable ? (table == TaskActivity.Table ? _activityRows : _activityEpoch) : Snapshot.RowsOf(table);
    public JsonObject? Find(string table, string id) => Rows(table).FirstOrDefault(r => string.Equals(r.Id(), id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Restores the last session or local workspace. Safe to call once at launch.</summary>
    public async Task StartAsync()
    {
        Session? session = null;
        try { session = await Backend.RestoreSessionAsync(); } catch { /* unreadable vault = signed out */ }
        if (session is not null) await OpenCloudAsync();
        else if (Settings.Bool(AppSettings.LocalMode)) OpenLocal();
        else SetMode(AccountMode.SignedOut);
    }

    /// <summary>Call after any successful sign-in.</summary>
    public async Task OpenCloudAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await CloseEngineAsync();
            var user = Backend.Session?.User.Id;
            if (string.IsNullOrEmpty(user)) { SetMode(AccountMode.SignedOut); return; }
            LoadActivityCache(user);
            var engine = new SyncEngine(Backend, user, Path.Combine(Paths.Cache, user));
            await engine.InitializeAsync();
            SetAsideFile = engine.SetAsideFile;
            engine.Changed += () => Dispatcher.UIThread.Post(() => DataChanged?.Invoke());
            engine.StateChanged += s => Dispatcher.UIThread.Post(() =>
            {
                SyncState = s;
                SyncStateChanged?.Invoke();
                if (s.Status == SyncStatus.Idle) _ = RefreshActivityAsync();
                if (s.Status == SyncStatus.NeedsSignIn) _ = SignOutAsync(keepData: true);
            });
            engine.ConflictSurfaced += c => Dispatcher.UIThread.Post(() => Notice?.Invoke(c.Outcome switch
            {
                ConflictOutcome.KeptSynced => "A change made on another device was kept.",
                ConflictOutcome.DroppedForDeletion => "That task was deleted on another device.",
                ConflictOutcome.Unresolved => "A change could not be synced. Check your connection and try Sync now.",
                _ => "",
            }));
            Engine = engine;
            Views.Teams.TeamReviewBinding.Attach(engine);
            SyncState = engine.State;
            Settings.Set(AppSettings.LocalMode, false);
            SetMode(AccountMode.Cloud);
            engine.StartPolling();
            engine.RequestSync();
            StartRealtime(engine);
        }
        finally { _gate.Release(); }
    }

    string ActivityFile(string user) => Path.Combine(Paths.Cache, user, "activity.json");

    /// <summary>Reads the server's activity ledger after a sync (at most every 30 seconds). A failure keeps the history already held.</summary>
    public async Task RefreshActivityAsync(bool force = false)
    {
        if (Mode != AccountMode.Cloud || Backend.Session?.User.Id is not { Length: > 0 } user) return;
        if (!force && DateTimeOffset.UtcNow - _activityAt < TimeSpan.FromSeconds(30)) return;
        if (Interlocked.Exchange(ref _activityBusy, 1) == 1) return;
        try
        {
            var (rows, epoch) = await Backend.ReadActivityAsync().ConfigureAwait(false);
            _activityAt = DateTimeOffset.UtcNow;
            if (Backend.Session?.User.Id != user) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ActivityFile(user))!);
                var doc = new JsonObject { ["rows"] = new JsonArray(rows.Select(r => (JsonNode)r.Clone()).ToArray()), ["epoch"] = new JsonArray(epoch.Select(r => (JsonNode)r.Clone()).ToArray()) };
                File.WriteAllText(ActivityFile(user), doc.ToJsonString());
            }
            catch { /* the cache only helps the next offline start */ }
            Dispatcher.UIThread.Post(() => { _activityRows = rows; _activityEpoch = epoch; DataChanged?.Invoke(); });
        }
        catch { /* offline, or a server without the ledger: keep what is held */ }
        finally { Volatile.Write(ref _activityBusy, 0); }
    }

    void LoadActivityCache(string user)
    {
        _activityRows = []; _activityEpoch = []; _activityAt = DateTimeOffset.MinValue;
        try
        {
            if (!File.Exists(ActivityFile(user))) return;
            var doc = Rec.ParseObject(File.ReadAllText(ActivityFile(user)));
            _activityRows = doc.Arr("rows")?.OfType<JsonObject>().ToList() ?? [];
            _activityEpoch = doc.Arr("epoch")?.OfType<JsonObject>().ToList() ?? [];
        }
        catch { }
    }

    void StartRealtime(SyncEngine engine)
    {
        _channelCts = new CancellationTokenSource();
        var channel = new RealtimeChannel(Backend, new ClientWebSocketFactory(), async ct => { await engine.SyncNowAsync(ct); });
        channel.ConnectionChanged += connected =>
        {
            engine.RealtimeConnected = connected;
            Dispatcher.UIThread.Post(() => { RealtimeConnected = connected; SyncStateChanged?.Invoke(); });
        };
        _channel = channel;
        var token = _channelCts.Token;
        _ = Task.Run(async () => { try { await channel.RunAsync(token); } catch { /* ends with the session */ } });
    }

    /// <summary>"Use Taskfold without an account": tasks stay on this PC.</summary>
    public void OpenLocal()
    {
        _local = LoadLocalSnapshot();
        Settings.Set(AppSettings.LocalMode, true);
        SetMode(AccountMode.Local);
    }

    /// <summary>Whether the on-device workspace file exists (startup offers "Work offline" only then).</summary>
    public bool HasLocalWorkspaceFile => File.Exists(LocalFile) || File.Exists(LocalFile + ".bak");

    /// <summary>
    /// Reads the on-device workspace. An unreadable file is set aside (renamed, never deleted) and the last good copy
    /// (<c>.bak</c>, kept by every save) is tried before starting empty, so the next save cannot overwrite the user's tasks with nothing.
    /// </summary>
    Snapshot LoadLocalSnapshot()
    {
        foreach (var path in new[] { LocalFile, LocalFile + ".bak" })
        {
            if (!File.Exists(path)) continue;
            try { return Snapshot.FromJson(Rec.ParseObject(File.ReadAllText(path))); }
            catch (Exception e) when (e is FormatException or System.Text.Json.JsonException or InvalidCastException or ArgumentException)
            {
                var aside = PreservedWorkspaceFile.AsideName(path, DateTimeOffset.UtcNow);
                try { File.Move(path, aside, true); SetAsideFile = aside; } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
        return new Snapshot();
    }

    public async Task SignOutAsync(bool keepData = false)
    {
        await _gate.WaitAsync();
        try
        {
            var user = Backend.Session?.User.Id;
            await CloseEngineAsync();
            try { await Backend.LogoutAsync(); } catch { try { await Backend.ClearSessionAsync(); } catch { } }
            if (!keepData && !string.IsNullOrEmpty(user))
                try { Directory.Delete(Path.Combine(Paths.Cache, user), true); } catch { }
            Settings.Set(AppSettings.LocalMode, false);
            SetMode(AccountMode.SignedOut);
        }
        finally { _gate.Release(); }
    }

    public void CloseLocal()
    {
        Settings.Set(AppSettings.LocalMode, false);
        SetMode(AccountMode.SignedOut);
    }

    async Task CloseEngineAsync()
    {
        _channelCts?.Cancel();
        if (_channel is { } channel) { try { await channel.DisposeAsync(); } catch { } }
        _channel = null; _channelCts = null; RealtimeConnected = false;
        Views.Teams.TeamReviewBinding.Current?.Dispose();
        if (Engine is { } engine) { try { await engine.DisposeAsync(); } catch { } }
        Engine = null;
    }

    void SetMode(AccountMode mode)
    {
        Mode = mode;
        Dispatcher.UIThread.Post(() => { AccountChanged?.Invoke(); DataChanged?.Invoke(); });
    }

    /// <summary>Why the last commit was refused for a team project (viewer, archived, completion, move...), in the Mac's words; null otherwise.</summary>
    public string? CommitRefusal => Engine?.Refusal;

    /// <summary>The shared-task commands (completion or batch headers) the last commit became; empty for ordinary writes. Use with <see cref="UndoTeamActionsAsync"/>.</summary>
    public IReadOnlyList<Mutation> LastTeamActions => Engine?.LastTeamActions ?? [];

    public TeamTaskDeletionSelection? DeletionSelection(IEnumerable<JsonObject> tasks) => Engine?.DeletionSelection(tasks);
    public bool PermitsDeletion(TeamBatchMember member) => Engine?.PermitsDeletion(member) ?? false;
    public Task<bool> ApplyConfirmedBatchAsync(TeamTaskBatch batch) => Engine is { } e ? e.ApplyConfirmedBatchAsync(batch) : Task.FromResult(false);

    public bool HasSharedTasks(IEnumerable<JsonObject> tasks) => Mode == AccountMode.Cloud && Engine?.HasSharedTasks(tasks) == true;
    public IReadOnlyList<TeamBatchMember>? CaptureSharedSelection(IEnumerable<JsonObject> tasks, out string? why)
    {
        why = TeamQueue.UnavailableMessage;
        return Engine?.CaptureSharedSelection(tasks, out why);
    }
    public string? SelectionRefusal(IEnumerable<TeamBatchMember> members) => Engine?.SelectionRefusal(members) ?? TeamQueue.UnavailableMessage;
    public TeamTaskPlanningSelection? PlanningSelection(IReadOnlyList<TeamBatchMember> members, JsonObject fields) => Engine?.PlanningSelection(members, fields);
    public TeamTaskPlanningSelection? PlanningSelection(IReadOnlyList<TeamBatchMember> members, IReadOnlyDictionary<string, JsonObject> changes) => Engine?.PlanningSelection(members, changes);
    public Task<bool> SavePlanningSelectionAsync(TeamTaskPlanningSelection selection) => Engine is { } e ? e.SavePlanningSelectionAsync(selection) : Task.FromResult(false);
    public TeamTaskCompletionSelection? CompletionSelection(IEnumerable<JsonObject> tasks, out string? why)
    {
        why = TeamQueue.UnavailableMessage;
        return Engine?.CompletionSelection(tasks, out why);
    }
    public Task<bool> SaveCompletionSelectionAsync(TeamTaskCompletionSelection selection) => Engine is { } e ? e.SaveCompletionSelectionAsync(selection) : Task.FromResult(false);
    public IReadOnlyList<TeamTaskRecipientContext> RecipientContexts(IEnumerable<TeamBatchMember> members) => Engine?.RecipientContexts(members) ?? [];

    public Task<bool> UndoTeamActionsAsync(IEnumerable<Mutation> headers) => Engine is { } e ? e.UndoTeamActionsAsync(headers) : Task.FromResult(false);

    // Signed-in writes still on their way to disk (the engine persists before a commit returns). Quitting waits for them.
    readonly List<Task<bool>> _writes = [];

    /// <summary>
    /// Blocks until every write already started has reached disk, or <paramref name="timeout"/> passes; true when none is left. Safe from the UI thread:
    /// the engine's commit never needs it. Local-mode writes are synchronous, so there is nothing to wait for there.
    /// </summary>
    public bool WaitForWrites(TimeSpan timeout)
    {
        Task[] pending;
        lock (_writes) pending = [.. _writes];
        if (pending.Length == 0) return true;
        try { return Task.WaitAll(pending, timeout); }
        catch (AggregateException) { return true; } // a failed write is reported by its own caller
    }

    /// <summary>Applies writes optimistically, persists them, and (when signed in) queues them for sync.</summary>
    public async Task<bool> CommitAsync(IEnumerable<Mutation> mutations)
    {
        var list = mutations.ToList();
        if (list.Count == 0) return true;
        if (Engine is { } engine)
        {
            var write = engine.CommitAsync(list);
            lock (_writes) _writes.Add(write);
            try { return await write; }
            finally { lock (_writes) _writes.Remove(write); }
        }
        if (Mode != AccountMode.Local) return false;
        var account = LocalUserId;
        var stamp = DateTimeOffset.Now;
        foreach (var m in list)
        {
            // The on-device ledger: the same rows the server writes for an account, appended per write (per device, never synced).
            var before = m.Table == "tasks" ? _local.Find("tasks", m.RecordId)?.Clone() : null;
            _local.Apply(m);
            if (m.Table == "tasks") TaskActivityRecorder.Record(_local, m, before, _local.Find("tasks", m.RecordId), account, stamp);
        }
        _local.Pending.Clear();
        SaveLocal();
        DataChanged?.Invoke();
        return true;
    }

    void SaveLocal()
    {
        try
        {
            Directory.CreateDirectory(Paths.Cache);
            var temp = LocalFile + ".tmp";
            var bytes = System.Text.Encoding.UTF8.GetBytes(_local.ToJson().ToJsonString());
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true); // on disk before the old copy is replaced
            }
            // The last good copy, refreshed at most every few minutes (a copy per edit would double the disk work of every change).
            if (File.Exists(LocalFile) && DateTime.UtcNow - File.GetLastWriteTimeUtc(LocalFile + ".bak") > TimeSpan.FromMinutes(5)) { try { File.Copy(LocalFile, LocalFile + ".bak", true); } catch (IOException) { } }
            File.Move(temp, LocalFile, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Notice?.Invoke("Your latest changes could not be saved on this PC. Check that the disk has room and try again.");
        }
    }

    /// <summary>An explicit sync, as on the Mac: changes the server refused earlier get one more try.</summary>
    public void SyncNow() { Engine?.RetryRefused(); Engine?.RequestSync(); }

    /// <summary>Tells the open views to re-read (something outside the rows changed what they show, such as an agent's "added by" mark).</summary>
    public void NotifyDataChanged() => DataChanged?.Invoke();

    /// <summary>Whether a local workspace with tasks exists (offered for import after sign-in).</summary>
    public bool HasLocalTasks()
    {
        try { return File.Exists(LocalFile) && Snapshot.FromJson(Rec.ParseObject(File.ReadAllText(LocalFile))).RowsOf("tasks").Count > 0; }
        catch { return false; }
    }
}
