using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A calendar of a connected account with whether its events are shown.</summary>
public sealed record CloudCalendarEntry(CloudCalendarInfo Info, bool Selected);

/// <summary>
/// Source B: the calendars of signed-in Google and Outlook accounts, read-only. The person turns each calendar on or off; events are read for
/// about seven months around today and kept in memory only (nothing about the events is written to disk). Reads answer from memory; a failed
/// refresh keeps the earlier events and shows "Couldn't refresh · updated …".
/// </summary>
public sealed class CloudCalendarSource : ICalendarEventSource
{
    /// <summary>The settings key for the per-calendar choices (calendar ids only; never tokens or events).</summary>
    public const string SettingsKey = "calendars.cloud";
    /// <summary>How many days before today events are read.</summary>
    public const int DaysBack = 31;
    /// <summary>How many days after today events are read.</summary>
    public const int DaysAhead = 183;
    /// <summary>The most calendars read per account.</summary>
    public const int MaxSelected = 25;

    readonly CloudAccounts accounts;
    readonly ICloudCalendarApi api;
    readonly IDeviceSettings settings;
    readonly Func<TimeZoneInfo> zone;
    readonly Func<DateTimeOffset> clock;
    readonly object gate = new();
    readonly SemaphoreSlim refreshing = new(1, 1);
    readonly Dictionary<CloudProvider, List<CloudCalendarInfo>> lists = new();
    readonly Dictionary<string, List<CalendarEvent>> events = new();
    readonly Dictionary<CloudProvider, CalendarSourceStatus> status = new();
    (DateTimeOffset From, DateTimeOffset To, IReadOnlyList<CalendarEvent> Events)? memo;

    /// <inheritdoc/>
    public event Action? Changed;

    /// <summary>Creates the source.</summary>
    public CloudCalendarSource(CloudAccounts accounts, ICloudCalendarApi api, IDeviceSettings settings, Func<TimeZoneInfo> zone, Func<DateTimeOffset>? clock = null)
    {
        this.accounts = accounts; this.api = api; this.settings = settings; this.zone = zone; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        accounts.Changed += () => Changed?.Invoke();
    }

    /// <inheritdoc/>
    public string Id => "cloud";

    // ---- Choices ----

    sealed class Choice { public string Account = ""; public List<string>? Selected; }

    Choice Load(CloudProvider p)
    {
        var choice = new Choice();
        if (settings.Get(SettingsKey) is { } text)
        {
            try
            {
                if (JsonNode.Parse(text) is JsonObject root && root[p.Key()] is JsonObject o)
                {
                    choice.Account = o.Str("account") ?? "";
                    if (o["selected"] is JsonArray a) choice.Selected = a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Where(s => s.Length > 0).Distinct().Take(MaxSelected).ToList();
                }
            }
            catch (System.Text.Json.JsonException) { }
        }
        return choice;
    }

    void Save(CloudProvider p, Choice choice)
    {
        JsonObject root;
        try { root = settings.Get(SettingsKey) is { } text && JsonNode.Parse(text) is JsonObject r ? r : new JsonObject(); } catch (System.Text.Json.JsonException) { root = new JsonObject(); }
        if (choice.Selected is null) root.Remove(p.Key());
        else root[p.Key()] = new JsonObject { ["account"] = choice.Account, ["selected"] = new JsonArray(choice.Selected.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()) };
        settings.Set(SettingsKey, root.Count == 0 ? null : root.ToJsonString());
    }

    /// <summary>The calendars of the account with whether each is shown. Empty until the first refresh.</summary>
    public IReadOnlyList<CloudCalendarEntry> CalendarsOf(CloudProvider provider)
    {
        List<CloudCalendarInfo> list;
        lock (gate) list = lists.TryGetValue(provider, out var l) ? l.ToList() : new();
        var selected = Load(provider).Selected ?? new();
        return list.Select(c => new CloudCalendarEntry(c, selected.Contains(c.RemoteId))).ToList();
    }

    /// <summary>Shows or hides one calendar. The events of a calendar that is turned on arrive with the next refresh of the provider.</summary>
    public void SetSelected(CloudProvider provider, string remoteId, bool on)
    {
        var choice = Load(provider);
        var selected = choice.Selected ?? new();
        if (on && !selected.Contains(remoteId) && selected.Count < MaxSelected) selected.Add(remoteId);
        else if (!on) selected.Remove(remoteId);
        choice.Selected = selected;
        if (choice.Account.Length == 0) choice.Account = accounts.Account(provider)?.Label ?? "";
        Save(provider, choice);
        lock (gate) { if (!on) events.Remove(provider.Key() + ":" + remoteId); memo = null; }
        Changed?.Invoke();
    }

    /// <summary>Forgets an account's calendars, choices and events (after sign-out).</summary>
    public void Forget(CloudProvider provider)
    {
        lock (gate)
        {
            lists.Remove(provider); status.Remove(provider);
            foreach (var key in events.Keys.Where(k => k.StartsWith(provider.Key() + ":", StringComparison.Ordinal)).ToList()) events.Remove(key);
            memo = null;
        }
        Save(provider, new Choice { Selected = null });
        Changed?.Invoke();
    }

    // ---- ICalendarEventSource ----

    /// <inheritdoc/>
    public IReadOnlyList<CalendarInfo> Calendars
    {
        get
        {
            var result = new List<CalendarInfo>();
            foreach (var p in CloudProviders.All)
                foreach (var entry in CalendarsOf(p).Where(e => e.Selected))
                    result.Add(new CalendarInfo(entry.Info.Id, entry.Info.Title, p.Title(), entry.Info.Color ?? CalendarSubscriptions.DefaultColor(entry.Info.Id)));
            return result;
        }
    }

    /// <inheritdoc/>
    public CalendarSourceStatus Status
    {
        get
        {
            lock (gate)
            {
                var all = status.Values.ToList();
                if (all.Count == 0) return new CalendarSourceStatus();
                if (all.Any(s => s.State == CalendarSourceState.Refreshing)) return new CalendarSourceStatus(CalendarSourceState.Refreshing, all.Max(s => s.LastUpdated));
                var newest = all.Where(s => s.LastUpdated is not null).Select(s => s.LastUpdated).DefaultIfEmpty(null).Max();
                var failed = all.FirstOrDefault(s => s.State == CalendarSourceState.Failed);
                return failed is not null ? new CalendarSourceStatus(CalendarSourceState.Failed, newest, failed.Problem) : new CalendarSourceStatus(CalendarSourceState.Ready, newest);
            }
        }
    }

    /// <summary>The status of one account's calendars.</summary>
    public CalendarSourceStatus StatusOf(CloudProvider provider) { lock (gate) return status.TryGetValue(provider, out var s) ? s : new CalendarSourceStatus(); }

    /// <inheritdoc/>
    public IReadOnlyList<CalendarEvent> EventsIn(DateTimeOffset from, DateTimeOffset to)
    {
        lock (gate)
        {
            if (memo is { } m && m.From == from && m.To == to) return m.Events;
            var result = events.Values.SelectMany(l => l).Where(e => e.Start < to && e.End > from).OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
            memo = (from, to, result);
            return result;
        }
    }

    /// <inheritdoc/>
    public Task RefreshAsync(CancellationToken cancel = default) => RefreshAsync(null, cancel);

    /// <summary>Refreshes one account, or all connected accounts when <paramref name="provider"/> is null. Never throws for a service problem.</summary>
    public async Task RefreshAsync(CloudProvider? provider, CancellationToken cancel = default)
    {
        await refreshing.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            foreach (var p in CloudProviders.All.Where(p => provider is null || p == provider))
            {
                if (cancel.IsCancellationRequested) return;
                await RefreshOne(p, cancel).ConfigureAwait(false);
            }
        }
        finally { refreshing.Release(); }
    }

    async Task RefreshOne(CloudProvider p, CancellationToken cancel)
    {
        var account = accounts.Account(p);
        if (account is null)
        {
            lock (gate) { lists.Remove(p); status.Remove(p); memo = null; }
            return;
        }
        lock (gate) status[p] = StatusOf(p) with { State = CalendarSourceState.Refreshing };
        Changed?.Invoke();
        string? problem = null;
        try
        {
            var all = await accounts.WithTokenAsync(p, t => api.ListCalendarsAsync(p, t, cancel), cancel).ConfigureAwait(false);
            var choice = Load(p);
            if (choice.Selected is null || (choice.Account.Length > 0 && choice.Account != account.Label))
            {
                // First time (or another account): the default calendar only.
                choice.Selected = all.Where(c => c.Primary).Select(c => c.RemoteId).ToList();
                if (choice.Selected.Count == 0 && all.Count > 0) choice.Selected.Add(all[0].RemoteId);
            }
            choice.Account = account.Label;
            choice.Selected = choice.Selected.Where(id => all.Any(c => c.RemoteId == id)).Take(MaxSelected).ToList();
            Save(p, choice);
            lock (gate) { lists[p] = all.ToList(); }
            var now = clock(); var tz = zone();
            var from = now.AddDays(-DaysBack); var to = now.AddDays(DaysAhead);
            var fresh = new Dictionary<string, List<CalendarEvent>>();
            foreach (var cal in all.Where(c => choice.Selected.Contains(c.RemoteId)))
            {
                try { fresh[cal.Id] = (await accounts.WithTokenAsync(p, t => api.ListEventsAsync(cal, from, to, tz, t, cancel), cancel).ConfigureAwait(false)).ToList(); }
                catch (CloudCalendarException e) when (e.Kind is not (CloudFailure.SignIn or CloudFailure.NotConfigured)) { problem = e.Message; }
            }
            lock (gate)
            {
                foreach (var key in events.Keys.Where(k => k.StartsWith(p.Key() + ":", StringComparison.Ordinal) && !choice.Selected.Contains(k[(p.Key().Length + 1)..])).ToList()) events.Remove(key);
                foreach (var (key, list) in fresh) events[key] = list;
                status[p] = problem is null ? new CalendarSourceStatus(CalendarSourceState.Ready, clock()) : new CalendarSourceStatus(CalendarSourceState.Failed, StatusOf(p).LastUpdated, problem);
                memo = null;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            lock (gate) status[p] = StatusOf(p) with { State = StatusOf(p).LastUpdated is null ? CalendarSourceState.Idle : CalendarSourceState.Ready };
        }
        catch (CloudCalendarException e)
        {
            lock (gate) status[p] = new CalendarSourceStatus(CalendarSourceState.Failed, StatusOf(p).LastUpdated, e.Message);
        }
        catch (Exception)
        {
            lock (gate) status[p] = new CalendarSourceStatus(CalendarSourceState.Failed, StatusOf(p).LastUpdated, CloudMessages.For(CloudFailure.Unavailable));
        }
        Changed?.Invoke();
    }
}
