using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Small string settings for this device (the app backs it with <c>settings.json</c>; tests with memory). Never synced.</summary>
public interface IDeviceSettings
{
    /// <summary>The stored text, or null.</summary>
    string? Get(string key);
    /// <summary>Stores or (with null) removes a value.</summary>
    void Set(string key, string? value);
}

/// <summary>An in-memory <see cref="IDeviceSettings"/>.</summary>
public sealed class MemoryDeviceSettings : IDeviceSettings
{
    readonly Dictionary<string, string> values = new();
    /// <inheritdoc/>
    public string? Get(string key) { lock (values) return values.TryGetValue(key, out var v) ? v : null; }
    /// <inheritdoc/>
    public void Set(string key, string? value) { lock (values) { if (value is null) values.Remove(key); else values[key] = value; } }
}

/// <summary>
/// Settings and sync state for "Show time blocks in Calendar", ported from the Mac's <c>CalendarBlocksController</c>. Off by default; the choice,
/// the chosen calendar, the task-to-event mapping and the ledger live on this device only. Write access to the cloud calendar is requested only
/// when the person switches this on.
/// </summary>
public sealed class CalendarBlocksController
{
    const string EnabledKey = "calendarBlocks.enabled", OwnerKey = "calendarBlocks.owner", ProviderKey = "calendarBlocks.provider",
        CalendarKey = "calendarBlocks.calendar", MappingKey = "calendarBlocks.mapping", LedgerKey = "calendarBlocks.ledger";

    readonly ICalendarBlockStore store;
    readonly IDeviceSettings settings;
    readonly Func<TimeZoneInfo> zone;
    readonly Func<DateTimeOffset> clock;
    readonly object gate = new();
    bool running, rerun, usingFallback;
    IReadOnlyList<JsonObject> lastTasks = Array.Empty<JsonObject>();
    Func<IReadOnlyList<JsonObject>>? linkTasks;
    Func<IReadOnlyList<LinkAction>, Task<bool>>? linkApply;

    /// <summary>Creates the controller.</summary>
    public CalendarBlocksController(ICalendarBlockStore store, IDeviceSettings settings, Func<TimeZoneInfo> zone, Func<DateTimeOffset>? clock = null)
    {
        this.store = store; this.settings = settings; this.zone = zone; this.clock = clock ?? (() => DateTimeOffset.Now);
    }

    /// <summary>Raised (on any thread) when state changed.</summary>
    public event Action? Changed;

    /// <summary>The Taskfold account the choice belongs to.</summary>
    public string Account { get; private set; } = "";
    /// <summary>True when the person switched it on (for this account).</summary>
    public bool Enabled { get; private set; }
    /// <summary>True when syncing runs: on, and for the account that switched it on.</summary>
    public bool Active => Enabled && Account.Length > 0;
    /// <summary>"google" or "microsoft": the account whose calendar gets the blocks.</summary>
    public string Provider { get; private set; } = "";
    /// <summary>The calendars blocks can go to.</summary>
    public IReadOnlyList<BlockCalendar> Calendars { get; private set; } = Array.Empty<BlockCalendar>();
    /// <summary>The chosen calendar, or null for the calendar named "Taskfold".</summary>
    public string? ChosenCalendarId { get; private set; }
    /// <summary>The name of the calendar in use.</summary>
    public string CalendarName { get; private set; } = CalendarBlocks.CalendarTitle;
    /// <summary>A sentence about the last problem, or empty.</summary>
    public string Status { get; private set; } = "";
    /// <summary>True while a pass runs.</summary>
    public bool Busy { get; private set; }
    /// <summary>When the last pass succeeded.</summary>
    public DateTimeOffset? LastSynced { get; private set; }
    /// <summary>Counts up whenever state changed.</summary>
    public int Revision { get; private set; }
    /// <summary>Tasks that have an event in the calendar now (the Day grid draws a calendar glyph on their blocks).</summary>
    public IReadOnlySet<string> LinkedTaskIds { get; private set; } = new HashSet<string>();
    /// <summary>Set when the chosen calendar went away and blocks went to "Taskfold" instead; shown once as a toast.</summary>
    public string? FallbackNotice { get; private set; }

    void Raise() { Revision++; Changed?.Invoke(); }

    /// <summary>The default calendar id of the provider: <c>microsoft:</c> means the calendar named "Taskfold".</summary>
    public string DefaultCalendarId => Provider + ":";

    Dictionary<string, string> Mapping
    {
        get => settings.Get(MappingKey) is { } text && ParseObject(text) is { } o ? o.Where(p => p.Value is JsonValue).ToDictionary(p => p.Key, p => p.Value!.GetValue<string>()) : new();
        set
        {
            var o = new JsonObject(); foreach (var (k, v) in value) o[k] = v;
            settings.Set(MappingKey, value.Count == 0 ? null : o.ToJsonString()); LinkedTaskIds = new HashSet<string>(value.Keys);
        }
    }

    LinkLedger Ledger
    {
        get => settings.Get(LedgerKey) is { } text ? LinkLedger.FromJson(ParseObject(text)) : LinkLedger.Empty;
        set => settings.Set(LedgerKey, value.Entries.Count == 0 ? null : value.ToJson().ToJsonString());
    }

    static JsonObject? ParseObject(string text) { try { return JsonNode.Parse(text) as JsonObject; } catch (System.Text.Json.JsonException) { return null; } }

    void ResetLinkState() { Mapping = new(); Ledger = LinkLedger.Empty; }

    /// <summary>Binds the controller to the Taskfold account. Syncing runs only for the account that switched it on, so a second account never deletes the first one's blocks.</summary>
    public void Bind(string account)
    {
        if (Account == account) return;
        Account = account;
        var owner = settings.Get(OwnerKey) ?? "";
        var wasOn = settings.Get(EnabledKey) == "true";
        Enabled = wasOn && account.Length > 0 && owner == account;
        Provider = settings.Get(ProviderKey) ?? "";
        ChosenCalendarId = settings.Get(CalendarKey);
        LinkedTaskIds = Enabled ? new HashSet<string>(Mapping.Keys) : new HashSet<string>();
        Status = Enabled ? "" : wasOn && owner.Length > 0 && owner != account ? "Time blocks are on for another account on this device. Switching on here takes them over." : "";
        Raise();
    }

    // ---- Switching on and off ----

    /// <summary>Switches time blocks on for a provider. Asks for write access now (the browser opens) and only now.</summary>
    public async Task EnableAsync(string provider, CancellationToken cancel = default)
    {
        if (Account.Length == 0 || provider.Length == 0) return;
        var token = Account;
        try
        {
            if (await store.AccessAsync(provider, cancel).ConfigureAwait(false) != BlockAccess.Full && !await store.RequestWriteAccessAsync(provider, cancel).ConfigureAwait(false))
            {
                Status = "Calendar access was not granted. Time blocks need permission to add and change events in your calendar, because Taskfold reads back its own events to update and remove them. Try again and allow it.";
                Raise(); return;
            }
            if (token != Account) return;
            if (settings.Get(OwnerKey) != Account || Provider != provider) ResetLinkState();
            Provider = provider; ChosenCalendarId = null; usingFallback = false;
            settings.Set(OwnerKey, Account); settings.Set(EnabledKey, "true"); settings.Set(ProviderKey, provider); settings.Set(CalendarKey, null);
            Enabled = true; Status = ""; Raise();
            await RefreshCalendarsAsync(cancel).ConfigureAwait(false);
            await SyncAsync(lastTasks, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is CloudCalendarException or BlockFailure) { Status = e.Message; Raise(); }
    }

    /// <summary>Stops syncing. With <paramref name="removeEvents"/>, also deletes every Taskfold event from the calendar.</summary>
    public async Task DisableAsync(bool removeEvents, CancellationToken cancel = default)
    {
        var id = await CurrentCalendarIdAsync(false, cancel).ConfigureAwait(false);
        Enabled = false;
        settings.Set(EnabledKey, "false"); settings.Set(OwnerKey, null); ResetLinkState();
        Status = ""; Raise();
        if (!removeEvents) { Status = "Time blocks stay in your calendar until you delete them there."; Raise(); return; }
        if (id is null) return;
        try
        {
            var removed = await store.RemoveAllAsync(id, cancel).ConfigureAwait(false);
            Status = removed == 0 ? "" : $"Removed {removed} time block{(removed == 1 ? "" : "s")} from your calendar.";
        }
        catch (Exception e) when (e is CloudCalendarException or BlockFailure) { Status = e.Message; }
        Raise();
    }

    /// <summary>Removing the account takes its blocks with it, best effort.</summary>
    public async Task EraseAccountAsync(string erased, CancellationToken cancel = default)
    {
        if (settings.Get(OwnerKey) != erased) return;
        await DisableAsync(true, cancel).ConfigureAwait(false);
    }

    // ---- Calendar choice ----

    /// <summary>Reads the writable calendars again.</summary>
    public async Task RefreshCalendarsAsync(CancellationToken cancel = default)
    {
        try { Calendars = (await store.WritableCalendarsAsync(cancel).ConfigureAwait(false)).Where(c => Provider.Length == 0 || c.Id.StartsWith(Provider + ":", StringComparison.Ordinal)).ToList(); }
        catch (Exception e) when (e is CloudCalendarException or BlockFailure) { Status = e.Message; }
        if (ChosenCalendarId is { } chosen && Calendars.FirstOrDefault(c => c.Id == chosen) is { } match) CalendarName = match.Title;
        else if (ChosenCalendarId is null) CalendarName = CalendarBlocks.CalendarTitle;
        Raise();
    }

    /// <summary>Chooses where blocks go; null goes back to the calendar named "Taskfold". Blocks already written to the old calendar are removed first.</summary>
    public async Task ChooseCalendarAsync(string? id, CancellationToken cancel = default)
    {
        if (id == ChosenCalendarId) return;
        var previous = await CurrentCalendarIdAsync(false, cancel).ConfigureAwait(false);
        if (previous is not null) { try { await store.RemoveAllAsync(previous, cancel).ConfigureAwait(false); } catch (Exception e) when (e is CloudCalendarException or BlockFailure) { } }
        ChosenCalendarId = id; ResetLinkState(); usingFallback = false;
        settings.Set(CalendarKey, id);
        await RefreshCalendarsAsync(cancel).ConfigureAwait(false);
        await SyncAsync(lastTasks, cancel).ConfigureAwait(false);
    }

    async Task<string?> CurrentCalendarIdAsync(bool create, CancellationToken cancel)
    {
        if (Provider.Length == 0 || await store.AccessAsync(Provider, cancel).ConfigureAwait(false) != BlockAccess.Full) return null;
        try
        {
            if (ChosenCalendarId is { } chosen) return (await store.ResolveCalendarAsync(chosen, cancel).ConfigureAwait(false)).Id;
            if (!create) return (await store.WritableCalendarsAsync(cancel).ConfigureAwait(false)).FirstOrDefault(c => c.Id.StartsWith(Provider + ":", StringComparison.Ordinal) && c.Title == CalendarBlocks.CalendarTitle)?.Id;
            return (await store.ResolveCalendarAsync(DefaultCalendarId, cancel).ConfigureAwait(false)).Id;
        }
        catch (Exception e) when (e is CloudCalendarException or BlockFailure) { return null; }
    }

    // ---- Two-way link ----

    /// <summary>
    /// The glue for reading calendar changes back into tasks. <paramref name="tasks"/> returns the current tasks; <paramref name="apply"/> writes the
    /// actions through the normal task path as one undo group (and shows the toast) and returns whether they were saved.
    /// </summary>
    public void ConfigureLink(Func<IReadOnlyList<JsonObject>> tasks, Func<IReadOnlyList<LinkAction>, Task<bool>> apply) { linkTasks = tasks; linkApply = apply; }

    /// <summary>Clears the one-time notice.</summary>
    public void ClearFallbackNotice() => FallbackNotice = null;

    /// <summary>
    /// Reads the marked events, lets <see cref="CalendarLink.Reconcile"/> decide what changed in the calendar, applies those actions, and only then stores the
    /// new ledger. A failed read skips the whole step: a missing read is never a deletion. False when changes were found but could not be applied; the pass
    /// then writes nothing, so the person's edit in the calendar is not overwritten with the task's old time.
    /// </summary>
    async Task<bool> ReadBackAsync(string calendarId, DateTimeOffset now, TimeZoneInfo tz, CancellationToken cancel)
    {
        if (linkApply is null || linkTasks is null) return true;
        var window = CalendarBlocks.Window(now, tz);
        IReadOnlyList<MarkedEvent> events;
        try { events = await store.MarkedEventsAsync(calendarId, window.Start, window.End, cancel).ConfigureAwait(false); }
        catch (Exception e) when (e is CloudCalendarException or BlockFailure) { return true; }
        if (!Active) return true;
        var result = CalendarLink.Reconcile(linkTasks(), events, Ledger, window, tz);
        if (result.IsEmpty) { if (!result.Ledger.Equals(Ledger)) Ledger = result.Ledger; return true; }
        if (!await linkApply(result.Actions).ConfigureAwait(false)) return false; // not applied: keep the old ledger, so the next read decides again
        Ledger = result.Ledger;
        lastTasks = linkTasks();
        return true;
    }

    /// <summary>The chosen calendar, or "Taskfold" when it is gone or read-only (with a one-time notice). The ledger and mapping belong to one calendar, so they start over on the switch.</summary>
    async Task<BlockCalendar> ResolveForSyncAsync(CancellationToken cancel)
    {
        var wanted = ChosenCalendarId ?? DefaultCalendarId;
        try { var resolved = await store.ResolveCalendarAsync(wanted, cancel).ConfigureAwait(false); usingFallback = false; return resolved; }
        catch (BlockFailure f) when (f.CalendarUnavailable && ChosenCalendarId is not null)
        {
            var fallback = await store.ResolveCalendarAsync(DefaultCalendarId, cancel).ConfigureAwait(false);
            if (!usingFallback) { usingFallback = true; ResetLinkState(); FallbackNotice = "Your chosen calendar isn\u2019t available, so blocks went to Taskfold"; }
            return fallback;
        }
    }

    // ---- Sync ----

    /// <summary>
    /// Mirrors <paramref name="tasks"/> into the calendar. Each pass first reads back what changed in the calendar (so a move made there is never overwritten
    /// by the task's old time), then writes. Calls made while a sync runs collapse into one follow-up pass.
    /// </summary>
    public async Task SyncAsync(IReadOnlyList<JsonObject> tasks, CancellationToken cancel = default)
    {
        lastTasks = tasks;
        if (!Active) return;
        lock (gate) { if (running) { rerun = true; return; } running = true; }
        Busy = true; Raise();
        try
        {
            bool again;
            do
            {
                lock (gate) { rerun = false; }
                await PassAsync(cancel).ConfigureAwait(false);
                lock (gate) { again = rerun; }
            } while (again && Active);
        }
        finally { lock (gate) { running = false; } Busy = false; Raise(); }
    }

    async Task PassAsync(CancellationToken cancel)
    {
        var owner = Account;
        var now = clock(); var tz = zone();
        try
        {
            if (await store.AccessAsync(Provider, cancel).ConfigureAwait(false) != BlockAccess.Full) { Status = BlockFailure.AccessNeeded().Message; return; }
            var resolved = await ResolveForSyncAsync(cancel).ConfigureAwait(false);
            if (!Active || owner != Account) return;
            CalendarName = resolved.Title;
            if (!await ReadBackAsync(resolved.Id, now, tz, cancel).ConfigureAwait(false)) { Status = "A change made in your calendar could not be applied yet."; return; }
            if (!Active || owner != Account) return;
            var outcome = await CalendarBlockSync.RunAsync(lastTasks, store, resolved.Id, Mapping, now, tz, keepCompleted: true, cancel).ConfigureAwait(false);
            if (!Active || owner != Account) return;
            Mapping = outcome.Mapping;
            var next = Ledger.Recording(outcome.Plan, outcome.Desired, outcome.CreatedIdentifiers);
            if (!next.Equals(Ledger)) Ledger = next;
            LastSynced = now; Status = "";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) when (e is CloudCalendarException or BlockFailure) { Status = e.Message; }
    }
}
