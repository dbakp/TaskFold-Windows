using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

// The platform layer around AgentAccess: pairing, persisted connections, settings and activity log, the bulk-change prompt, the
// dispatch of each tool call and Undo. Port of the Mac's Agents/AgentRuntime.swift and AgentTaskAccess.swift. Core decides what a
// connection may do; this class owns the things Core leaves to the platform, behind interfaces so all of it is testable.

/// <summary>Everything that is stored between runs: settings, connections and the log. Secrets are not part of it.</summary>
public sealed class AgentPersistedState(AgentSettings? settings = null, IEnumerable<AgentConnection>? connections = null, AgentActivityLog? log = null)
{
    /// <summary>The settings.</summary>
    public AgentSettings Settings { get; } = settings ?? new AgentSettings();
    /// <summary>The connections.</summary>
    public List<AgentConnection> Connections { get; } = connections?.ToList() ?? [];
    /// <summary>The log.</summary>
    public AgentActivityLog Log { get; } = log ?? new AgentActivityLog();

    /// <summary>The stored form.</summary>
    public JsonObject ToJson()
    {
        var connections = new JsonArray(); foreach (var c in Connections) connections.Add(c.ToJson());
        return new JsonObject { ["version"] = 1, ["settings"] = Settings.ToJson(), ["connections"] = connections, ["log"] = Log.ToJson() };
    }

    /// <summary>Reads the stored form; anything unreadable gives the defaults.</summary>
    public static AgentPersistedState FromJson(JsonObject? o)
        => o is null ? new() : new(AgentSettings.FromJson(o.Obj("settings")), (o.Arr("connections") ?? []).Select(n => AgentConnection.FromJson(n as JsonObject)).OfType<AgentConnection>(),
            AgentActivityLog.FromJson(o.Arr("log")));
}

/// <summary>Where <see cref="AgentPersistedState"/> is kept.</summary>
public interface IAgentStateStore
{
    /// <summary>Reads the state (the defaults when there is none).</summary>
    AgentPersistedState Load();
    /// <summary>Writes the state.</summary>
    void Save(AgentPersistedState state);
}

/// <summary>Previews and tests: nothing is written anywhere.</summary>
public sealed class MemoryAgentState(AgentPersistedState? state = null) : IAgentStateStore
{
    /// <summary>The held state.</summary>
    public AgentPersistedState State { get; private set; } = state ?? new();
    /// <inheritdoc />
    public AgentPersistedState Load() => State;
    /// <inheritdoc />
    public void Save(AgentPersistedState state) => State = AgentPersistedState.FromJson(state.ToJson());
}

/// <summary>One JSON file in the app's data folder, readable by this user only. The log stays on this PC.</summary>
public sealed class FileAgentState(string path) : IAgentStateStore
{
    /// <summary>The file.</summary>
    public string Path { get; } = path;

    /// <inheritdoc />
    public AgentPersistedState Load()
    {
        try { return File.Exists(Path) ? AgentPersistedState.FromJson(Rec.ParseObject(File.ReadAllText(Path))) : new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Text.Json.JsonException) { return new(); }
    }

    /// <inheritdoc />
    public void Save(AgentPersistedState state)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var temp = Path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options)) { var bytes = Encoding.UTF8.GetBytes(state.ToJson().ToJsonString()); stream.Write(bytes, 0, bytes.Length); }
            File.Move(temp, Path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next change tries again */ }
    }
}

/// <summary>Secrets held in memory only (previews, self tests, unit tests).</summary>
public sealed class MemorySecretVault : ISecretVault
{
    /// <summary>The held values.</summary>
    public Dictionary<string, string> Values { get; } = [];
    /// <inheritdoc />
    public string? Get(string key) => Values.GetValueOrDefault(key);
    /// <inheritdoc />
    public void Set(string key, string value) => Values[key] = value;
    /// <inheritdoc />
    public bool Remove(string key) => Values.Remove(key);
}

/// <summary>The question Taskfold asks the person on an agent's behalf. Pure data, so the wording is testable.</summary>
public sealed record AgentPromptContent(string Title, string Message, string? Code, string AllowTitle = "Allow", string DenyTitle = "Don’t Allow")
{
    /// <summary>"‘Claude Desktop’ wants to use Taskfold".</summary>
    public static AgentPromptContent Pairing(string client, string code, bool isRepair) => new(
        $"‘{client}’ wants to use Taskfold",
        "It will be able to do what you chose in Settings ▸ Agents, and only in the projects you chose. What an agent reads is sent to that agent’s own service."
        + (isRepair ? "\n\nThis connection was set up before. Allow it again only if you started it." : ""), code);

    /// <summary>"‘Claude’ wants to add 14 tasks".</summary>
    public static AgentPromptContent Bulk(string name, string summary, int count) => new(
        $"‘{name}’ wants to {summary}", $"That is {count} tasks in one request. You can undo it with Ctrl+Z, or from the Agent Activity log.", null);
}

/// <summary>The two questions. Both default to "no" on their own, so a prompt nobody sees never changes anything.</summary>
public interface IAgentPrompts
{
    /// <summary>Resolves when the person answers. The prompt stays up until then, so a helper that timed out can ask again.</summary>
    Task<bool> AllowPairingAsync(string client, string code, bool isRepair);
    /// <summary>Resolves false on its own after a while (the runtime also enforces a timeout).</summary>
    Task<bool> AllowBulkAsync(string name, string summary, int count);
}

/// <summary>Answers questions without asking anyone (tests, previews, self tests).</summary>
public sealed class ScriptedAgentPrompts(bool pairing = true, bool bulk = true, bool hold = false) : IAgentPrompts
{
    /// <summary>What was asked, in order.</summary>
    public List<string> Asked { get; } = [];
    /// <summary>Whether pairing is allowed.</summary>
    public bool Pairing { get; set; } = pairing;
    /// <summary>Whether bulk changes are allowed.</summary>
    public bool Bulk { get; set; } = bulk;
    /// <summary>When true the questions are never answered.</summary>
    public bool Hold { get; set; } = hold;

    /// <inheritdoc />
    public async Task<bool> AllowPairingAsync(string client, string code, bool isRepair)
    {
        Asked.Add($"pair:{client}:{code}:{isRepair}");
        if (Hold) await Task.Delay(Timeout.Infinite);
        return Pairing;
    }

    /// <inheritdoc />
    public async Task<bool> AllowBulkAsync(string name, string summary, int count)
    {
        Asked.Add($"bulk:{name}:{summary}:{count}");
        if (Hold) await Task.Delay(Timeout.Infinite);
        return Bulk;
    }
}

/// <summary>One helper's pipe session: the connection it has proven it is.</summary>
public sealed class AgentLink
{
    /// <summary>Set once the helper's hello was accepted.</summary>
    public string? ConnectionId { get; set; }
}

/// <summary>What an Undo did.</summary>
public readonly record struct AgentUndoResult(bool Undone, string Message = "")
{
    /// <summary>It worked.</summary>
    public static readonly AgentUndoResult Done = new(true);
    /// <summary>It could not run, and why.</summary>
    public static AgentUndoResult Unavailable(string message) => new(false, message);
}

/// <summary>
/// Everything behind the Agents switch: connections, pairing, the activity log and the calls. One instance lives in the app; all of
/// its work runs on the UI thread (<see cref="Marshal"/>) so it reads and writes the workspace like a person's click does.
/// </summary>
public sealed class AgentRuntime
{
    /// <summary>How long a helper is told to wait for an answer to the pairing question before it is asked to try again.</summary>
    public TimeSpan ApprovalWait { get; set; } = TimeSpan.FromSeconds(45);
    /// <summary>How long a bulk question stays open before it counts as "no".</summary>
    public TimeSpan BulkTimeout { get; set; } = TimeSpan.FromSeconds(45);
    /// <summary>A refused pairing is not asked about again for this long.</summary>
    public static readonly TimeSpan DeclineCooldown = TimeSpan.FromSeconds(60);
    /// <summary>At most this many pairing questions in ten minutes.</summary>
    public const int PromptCeiling = 5;
    /// <summary>An approved secret waits this long for a helper that gave up to come back for it.</summary>
    public static readonly TimeSpan ApprovedSecretLifetime = TimeSpan.FromMinutes(10);

    readonly Dictionary<string, Task> approvals = [];
    readonly Dictionary<string, (string Secret, DateTimeOffset At)> approved = [];
    readonly Dictionary<string, DateTimeOffset> declinedUntil = [];
    readonly List<DateTimeOffset> promptTimes = [];
    IAgentStateStore state;
    ISecretVault secrets;
    IAgentPrompts prompts;

    /// <summary>Creates a runtime over its stores. Nothing is read until <see cref="Load"/>.</summary>
    public AgentRuntime(IAgentStateStore state, ISecretVault secrets, IAgentPrompts prompts)
    {
        this.state = state; this.secrets = secrets; this.prompts = prompts;
    }

    /// <summary>The clock (settable for tests).</summary>
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>Runs work on the UI thread. The app sets this; the default runs inline.</summary>
    public Func<Func<Task<JsonObject>>, Task<JsonObject>> Marshal { get; set; } = work => work();
    /// <summary>The workspace tools read and write; null until a workspace is open.</summary>
    public IAgentWorkspace? Workspace { get; set; }
    /// <summary>The write limiter.</summary>
    public AgentRateLimits Limits { get; } = new();
    /// <summary>The settings.</summary>
    public AgentSettings Settings { get; private set; } = new();
    /// <summary>The connections.</summary>
    public IReadOnlyList<AgentConnection> Connections => connections;
    /// <summary>The activity log.</summary>
    public AgentActivityLog Log { get; private set; } = new();
    /// <summary>Connections that have a secret, so have been paired (a registered one waits for its first helper until then).</summary>
    public IReadOnlySet<string> PairedIds { get; private set; } = new HashSet<string>();
    /// <summary>Row attribution: the agent writes of the last day (see <see cref="Attribution"/>).</summary>
    public IReadOnlyDictionary<string, AgentAttribution> AttributionByTask { get; private set; } = new Dictionary<string, AgentAttribution>();
    /// <summary>An unknown code is refused with no prompt unless this is on (tests).</summary>
    public bool AllowsUnregisteredCodes { get; set; }

    /// <summary>Raised after any change to settings, connections or the log (on whatever thread made it; the app marshals).</summary>
    public event Action? Changed;

    List<AgentConnection> connections = [];

    /// <summary>Replaces the stores (tests and the app's own wiring).</summary>
    public void Use(IAgentStateStore? newState = null, ISecretVault? newSecrets = null, IAgentPrompts? newPrompts = null)
    {
        if (newState is not null) state = newState;
        if (newSecrets is not null) secrets = newSecrets;
        if (newPrompts is not null) prompts = newPrompts;
    }

    /// <summary>Reads the persisted state (pruning the log).</summary>
    public void Load()
    {
        var loaded = state.Load();
        Settings = loaded.Settings; connections = loaded.Connections.ToList();
        Log = loaded.Log.Pruned(Now(), Settings.RetentionDays);
        RefreshDerived();
        Changed?.Invoke();
    }

    // ---- State ----

    void RefreshDerived()
    {
        PairedIds = connections.Where(c => secrets.Get(c.SecretReference) is not null).Select(c => c.Id).ToHashSet();
        AttributionByTask = Log.Attributions(Now(), Settings.AttributionHours);
    }

    void Persist()
    {
        Log = Log.Pruned(Now(), Settings.RetentionDays);
        var snapshot = new AgentPersistedState(Settings, connections, Log);
        state.Save(snapshot);
        RefreshDerived();
        Changed?.Invoke();
    }

    /// <summary>Changes the settings and saves.</summary>
    public void UpdateSettings(Func<AgentSettings, AgentSettings> change) { Settings = change(Settings); Persist(); }

    /// <summary>A connection by code.</summary>
    public AgentConnection? Connection(string id) => connections.FirstOrDefault(c => c.Id == id);

    /// <summary>Creates or replaces a connection the person set up (the connect sheet, Edit…). A replaced one keeps its history.</summary>
    public void Upsert(AgentConnection connection)
    {
        var index = connections.FindIndex(c => c.Id == connection.Id);
        if (index >= 0) { var merged = connection.Copy(); merged.LastUsedAt = connections[index].LastUsedAt; connections[index] = merged; }
        else connections.Add(connection);
        Persist();
    }

    /// <summary>Changes one connection and saves.</summary>
    public void Update(string id, Action<AgentConnection> change)
    {
        if (Connection(id) is not { } c) return;
        change(c); Persist();
    }

    /// <summary>Pauses a connection.</summary>
    public void Pause(string id) => Update(id, c => c.Paused = true);
    /// <summary>Resumes a connection.</summary>
    public void Resume(string id) { var date = Now(); Update(id, c => c.Resume(date)); }

    /// <summary>Removes the connection and its secret: the helper that held the secret is refused from now on.</summary>
    public void Remove(string id)
    {
        if (Connection(id) is not { } existing) return;
        secrets.Remove(existing.SecretReference);
        connections.RemoveAll(c => c.Id == id);
        approved.Remove(id);
        approvals.Remove(id);
        Persist();
    }

    /// <summary>Cancels a connect sheet: a connection nobody has used yet disappears again.</summary>
    public void DiscardUnpaired(string id)
    {
        if (Connection(id) is { } existing && !PairedIds.Contains(id) && existing.LastUsedAt is null) Remove(id);
    }

    /// <summary>Adds a line to the log.</summary>
    public void Append(AgentActivityEntry entry) { Log.Append(entry); Persist(); }

    /// <summary>Marks a log entry as undone.</summary>
    public void MarkUndone(Guid entryId)
    {
        var entry = Log.Entries.FirstOrDefault(e => e.Id == entryId);
        if (entry is null) return;
        entry.UndoneAt = Now(); Persist();
    }

    // ---- Attribution ----

    /// <summary>The agent that wrote this task within the attribution window, for the row's meta line.</summary>
    public AgentAttribution? Attribution(string taskId)
        => Settings.AttributionHours > 0 && AttributionByTask.TryGetValue(taskId, out var value) && (Now() - value.Time).TotalSeconds <= Settings.AttributionHours * 3600.0 ? value : null;

    /// <summary>"Added by Claude Desktop" in the details view: the entry that created the task, while it is still in the log.</summary>
    public (AgentActivityEntry Entry, string Name)? AddedBy(string taskId)
    {
        if (Log.AddedBy(taskId) is not { UndoneAt: null } entry) return null;
        return (entry, Connection(entry.ConnectionId)?.DisplayName ?? entry.ConnectionName);
    }

    // ---- Requests ----

    /// <summary>Answers one request from a helper (a <c>hello</c> or a <c>call</c>). Never throws.</summary>
    public Task<JsonObject> HandleAsync(AgentLink link, JsonObject request) => Marshal(async () =>
    {
        try
        {
            return McpJson.Text(request["op"]) switch
            {
                "hello" => await HelloAsync(link, request),
                "call" => await CallAsync(link, request),
                _ => AgentWire.Refusal(AgentWire.Reason.Invalid, "Taskfold didn’t understand that request."),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return AgentWire.Refusal(AgentWire.Reason.Failed, "Taskfold couldn’t finish that request.");
        }
    });

    // ---- Pairing ----

    static string NewSecret() => CloudText.Base64Url(RandomNumberGenerator.GetBytes(32));

    static bool SameSecret(string a, string b) => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    async Task<JsonObject> HelloAsync(AgentLink link, JsonObject request)
    {
        link.ConnectionId = null;
        // Switch off: no prompt, no detail. The agent is told why.
        if (!Settings.MainSwitch) return AgentWire.Refusal(AgentWire.Reason.SwitchOff, new AgentDenial(AgentDenialKind.MainSwitchOff).Message);
        if (AgentConnection.NormalizedPairingCode(McpJson.Text(request["code"])) is not { } code)
            return AgentWire.Refusal(AgentWire.Reason.BadCode, "That connection code isn’t valid. Copy the command again from Taskfold Settings ▸ Agents.");
        var client = AgentWire.CleanClientName(McpJson.Text(request["client"]) ?? "");
        var presented = McpJson.Text(request["secret"]) is { Length: > 0 } s ? s : null;
        var date = Now();

        if (Connection(code) is { } existing)
        {
            if (existing.ShouldAutoPause(date)) Update(code, c => c.Paused = true);
            if (existing.Paused) return AgentWire.Refusal(AgentWire.Reason.Paused, new AgentDenial(AgentDenialKind.Paused).Message);
            if (presented is not null)
            {
                if (secrets.Get(existing.SecretReference) is not { } stored || !SameSecret(presented, stored))
                    return AgentWire.Refusal(AgentWire.Reason.BadSecret, "Taskfold couldn’t verify this connection. Remove it in Settings ▸ Agents and connect again.");
                link.ConnectionId = code;
                return new JsonObject { ["ok"] = true };
            }
            // No secret: the first time this connection is used, or the helper lost it (or this is another copy of the command).
            return await PairAsync(code, client, link, existing);
        }
        if (!AllowsUnregisteredCodes) return AgentWire.Refusal(AgentWire.Reason.UnknownCode, "Taskfold doesn’t know this connection. Create it in Settings ▸ Agents.");
        if (presented is not null) return AgentWire.Refusal(AgentWire.Reason.BadSecret, "Taskfold couldn’t verify this connection. Remove it in Settings ▸ Agents and connect again.");
        return await PairAsync(code, client, link, null);
    }

    async Task<JsonObject> PairAsync(string code, string client, AgentLink link, AgentConnection? existing)
    {
        var date = Now();
        var name = existing?.DisplayName ?? client;
        // The person already said yes, but the helper that asked had given up waiting: hand over the secret now, without a second question.
        foreach (var stale in approved.Where(a => date - a.Value.At >= ApprovedSecretLifetime).Select(a => a.Key).ToList()) approved.Remove(stale);
        if (approved.Remove(code, out var granted)) { link.ConnectionId = code; return new JsonObject { ["ok"] = true, ["secret"] = granted.Secret }; }
        if (declinedUntil.TryGetValue(code, out var until) && until > date)
            return AgentWire.Refusal(AgentWire.Reason.Declined, $"‘{name}’ was declined in Taskfold a moment ago, so it was not approved.");
        if (!approvals.TryGetValue(code, out var question))
        {
            promptTimes.RemoveAll(t => (date - t).TotalSeconds >= 600);
            if (approvals.Count > 0 || promptTimes.Count >= PromptCeiling)
                return AgentWire.Refusal(AgentWire.Reason.Busy, "Taskfold is already asking about a connection. Try again in a minute.");
            promptTimes.Add(date);
            var isRepair = existing?.LastUsedAt is not null;
            // Registered before the question starts, so an answer that comes back at once still finds its entry to remove.
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            approvals[code] = question = done.Task;
            _ = AskPairingAsync(code, name, isRepair, client, done);
        }
        // The helper waits here, not the UI thread: the question is a window, every window stays usable.
        if (await Task.WhenAny(question, Task.Delay(ApprovalWait)) != question)
            return AgentWire.Refusal(AgentWire.Reason.Waiting, $"Waiting for you to approve ‘{name}’ in Taskfold. Open Taskfold, answer the question there, then try again.");
        if (approved.Remove(code, out var secret)) { link.ConnectionId = code; return new JsonObject { ["ok"] = true, ["secret"] = secret.Secret }; }
        return AgentWire.Refusal(AgentWire.Reason.Declined, $"‘{name}’ was declined in Taskfold, so it was not approved.");
    }

    // Runs on the caller's context (the UI thread in the app), so the answer changes connections and secrets on the same thread as everything else.
    async Task AskPairingAsync(string code, string name, bool isRepair, string client, TaskCompletionSource done)
    {
        var allowed = false;
        try { allowed = await prompts.AllowPairingAsync(name, code, isRepair); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* a prompt that could not be shown is a "no" */ }
        try { FinishPairing(code, allowed, client); }
        finally { approvals.Remove(code); done.TrySetResult(); }
    }

    void FinishPairing(string code, bool allowed, string client)
    {
        var date = Now();
        if (!allowed || !Settings.MainSwitch) { declinedUntil[code] = date + DeclineCooldown; return; }
        var secret = NewSecret();
        if (Connection(code) is { } existing)
        {
            secrets.Set(existing.SecretReference, secret);
            Update(code, c => c.MarkUsed(date));
        }
        else
        {
            var lower = client.ToLowerInvariant();
            var kind = lower.Contains("claude code") ? AgentKind.ClaudeCode : lower.Contains("claude") ? AgentKind.ClaudeDesktop : AgentKind.Other;
            var created = new AgentConnection(code, client, kind, createdAt: date, lastUsedAt: date);
            secrets.Set(created.SecretReference, secret);
            connections.Add(created); Persist();
        }
        RefreshDerived();
        approved[code] = (secret, date);
    }

    // ---- Calls ----

    async Task<JsonObject> CallAsync(AgentLink link, JsonObject request)
    {
        if (link.ConnectionId is not { } id || Connection(id) is not { } current)
            return AgentWire.Refusal(AgentWire.Reason.NotPaired, "This connection isn’t paired yet.");
        if (AgentTools.FromName(McpJson.Text(request["tool"])) is not { } tool || McpToolCatalog.Spec(tool.Name()) is null)
            return AgentWire.Refusal(AgentWire.Reason.Invalid, "Unknown tool.");
        var connection = current.Copy();
        connection.ApplyAutoPause(Now());
        if (connection.Paused != current.Paused) Update(id, c => c.Paused = true);
        var arguments = request["arguments"] as JsonObject ?? new JsonObject();
        var outcome = await new AgentToolRunner(this, connection).RunAsync(tool, arguments);
        if (!outcome.Ok) return AgentWire.Refusal(outcome.Reason, outcome.Text);
        var stamp = Now();
        Update(id, c => c.MarkUsed(stamp));
        return AgentWire.Success(outcome.Text);
    }

    /// <summary>Asks the person when a request changes more tasks than the threshold. False means "Don’t Allow" (or no answer in time).</summary>
    public async Task<bool> ConfirmBulkAsync(AgentConnection connection, string summary, int count)
    {
        var question = prompts.AllowBulkAsync(connection.ShortName, summary, count);
        return await Task.WhenAny(question, Task.Delay(BulkTimeout)) == question && await question;
    }

    // ---- Undo ----

    /// <summary>The plan for a log entry against the task as it is now.</summary>
    public AgentUndoPlan UndoPlan(AgentActivityEntry entry) => AgentUndo.Plan(entry, Workspace?.CurrentSnapshot(entry.TaskId));

    /// <summary>One entry, one undo group. Disabled when the task was changed since ("Changed since").</summary>
    public async Task<AgentUndoResult> UndoAsync(Guid entryId)
    {
        if (Log.Entries.FirstOrDefault(e => e.Id == entryId) is not { } entry) return AgentUndoResult.Unavailable("That entry is no longer in the log.");
        var plan = UndoPlan(entry);
        switch (plan.State)
        {
            case AgentUndoState.Available:
                var result = await PerformAsync(plan.Action!, $"Undo {entry.ConnectionName}’s Change");
                if (result.Undone) MarkUndone(entryId);
                return result;
            case AgentUndoState.ChangedSince: return AgentUndoResult.Unavailable("Changed since");
            case AgentUndoState.TaskGone: return AgentUndoResult.Unavailable("The task is gone.");
            case AgentUndoState.AlreadyUndone: return AgentUndoResult.Unavailable("Already undone.");
            default: return AgentUndoResult.Unavailable("Nothing to undo.");
        }
    }

    /// <summary>"Undo All" for a session: newest first, each against the task as it is by then. Entries changed since stay as they are.</summary>
    public async Task<(int Undone, int Kept)> UndoAllAsync(string sessionId)
    {
        if (Log.Sessions().FirstOrDefault(s => s.Id == sessionId) is not { } session) return (0, 0);
        int undone = 0, kept = 0;
        foreach (var entry in session.Changes.Reverse())
        {
            if (entry.UndoneAt is not null) continue;
            if (UndoPlan(entry).IsAvailable && (await UndoAsync(entry.Id)).Undone) undone++; else kept++;
        }
        return (undone, kept);
    }

    async Task<AgentUndoResult> PerformAsync(AgentUndoAction action, string label)
    {
        if (Workspace is not { Ready: true } ws) return AgentUndoResult.Unavailable("Taskfold isn’t ready.");
        switch (action)
        {
            case AgentUndoAction.DeleteCreatedTask(var id):
            {
                if (ws.Find("tasks", id) is not { } row) return AgentUndoResult.Unavailable("The task is gone.");
                if (ws.Rows("tasks").Any(t => string.Equals(t.StrOr("parent_id"), id, StringComparison.OrdinalIgnoreCase))) return AgentUndoResult.Unavailable("Changed since");
                return await ws.RunAsync([RowEdit.Delete(row)], label) ? AgentUndoResult.Done : AgentUndoResult.Unavailable(ws.LastError ?? "Taskfold couldn’t undo this.");
            }
            case AgentUndoAction.Reopen(var id): return await SetCompletionAsync(ws, id, false, label);
            case AgentUndoAction.Complete(var id): return await SetCompletionAsync(ws, id, true, label);
            case AgentUndoAction.RestoreFields(var id, var values):
            {
                if (ws.Find("tasks", id) is not { } record) return AgentUndoResult.Unavailable("The task is gone.");
                var fields = new JsonObject();
                if (values.TryGetValue(AgentField.Title.Key(), out var title)) fields["title"] = title;
                if (values.TryGetValue(AgentField.Notes.Key(), out var notes)) fields["description"] = notes;
                if (values.TryGetValue(AgentField.Priority.Key(), out var priority) && int.TryParse(priority, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var p)) fields["priority"] = p;
                if (values.TryGetValue(AgentField.Project.Key(), out var project))
                {
                    fields["project_id"] = project == AgentProjectLimit.InboxId ? null : project;
                    if (project != record.StrOr("project_id") && !(project == AgentProjectLimit.InboxId && record.StrOr("project_id").Length == 0)) fields["section_id"] = null;
                }
                if (values.TryGetValue(AgentField.Due.Key(), out var due))
                {
                    if (due.Length == 0) foreach (var key in new[] { "due_date", "due_time", "time_zone", "scheduled_at" }) fields[key] = null;
                    else
                    {
                        foreach (var (k, v) in TaskPlanner.DayFields(record, due, ws.Zone)) fields[k] = v?.DeepClone();
                        if (!fields.ContainsKey("due_date") && record.StrOr("due_date") != due) fields["due_date"] = due;
                    }
                }
                if (fields.Count == 0) return AgentUndoResult.Done;
                return await ws.RunAsync([AgentTaskWriter.Patch(ws, record, fields)], label) ? AgentUndoResult.Done : AgentUndoResult.Unavailable(ws.LastError ?? "Taskfold couldn’t undo this.");
            }
            default: return AgentUndoResult.Unavailable("Nothing to undo.");
        }
    }

    static async Task<AgentUndoResult> SetCompletionAsync(IAgentWorkspace ws, string id, bool completed, string label)
    {
        if (ws.Find("tasks", id) is not { } task) return AgentUndoResult.Unavailable("The task is gone.");
        if (Row.Completed(task) == completed) return AgentUndoResult.Done;
        var plan = TaskTree.PlanCompletion(task, ws.Rows("tasks"), ws.Now, ws.Zone, ws.UserId);
        if (plan is null) return AgentUndoResult.Unavailable("Taskfold couldn’t undo this.");
        return await ws.RunAsync(plan.Edits, label) ? AgentUndoResult.Done : AgentUndoResult.Unavailable(ws.LastError ?? "Taskfold couldn’t undo this.");
    }
}
