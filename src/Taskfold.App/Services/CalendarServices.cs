using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>
/// The app's calendar events: the hub every screen reads, the subscription source behind it, the device-local settings
/// (subscription addresses are secrets and live only in <c>settings.json</c>) and the refresh timer. Reads answer from memory;
/// fetching and parsing happen on the thread pool and never block the UI. Previews and self tests never start the timer and
/// install fixture events instead of a real fetcher.
/// </summary>
public static class CalendarServices
{
    /// <summary>Settings key: events count as busy time and show in the planner (default on).</summary>
    public const string CountAsBusyKey = "calendars.countAsBusy";
    /// <summary>Settings key: show event titles instead of "Busy" (default off, as on the Mac).</summary>
    public const string ShowTitlesKey = "calendars.showTitles";

    /// <summary>How often subscriptions are fetched again.</summary>
    public static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(30);

    static Timer? _timer;
    static AppSettings? _settings;
    static bool _queued;

    /// <summary>What screens read. Empty until <see cref="Initialize"/> or <see cref="UseFixture"/>.</summary>
    public static CalendarEventsHub Hub { get; private set; } = new();

    /// <summary>The subscription source, or null before <see cref="Initialize"/> (and in fixture mode).</summary>
    public static IcsCalendarSource? Ics { get; private set; }

    /// <summary>Raised on the UI thread when events, status or choices changed. Screens rebuild from the hub when it fires.</summary>
    public static event Action? Changed;

    /// <summary>The current time (a preview or self test may set it).</summary>
    public static Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;

    /// <summary>
    /// Builds the hub and the subscription source from the device settings. No timer, no network until <see cref="Start"/> or a refresh.
    /// <paramref name="fetcher"/> lets a test supply a fake; <paramref name="cacheDir"/> null means no disk cache.
    /// </summary>
    public static void Initialize(AppHost host, IIcsFetcher? fetcher = null, string? cacheDir = null)
    {
        Stop();
        _settings = host.Settings;
        Hub = new CalendarEventsHub();
        Ics = new IcsCalendarSource(fetcher ?? new IcsFetcher(), cacheDir, () => host.Zone, () => Clock());
        Hub.Add(Ics);
        CloudCalendarServices.Attach(host, Hub);
        Ics.SetSubscriptions(Subscriptions());
        Hub.Configure(host.Settings.Bool(CountAsBusyKey, true), host.Settings.Bool(ShowTitlesKey, false));
        Hub.Changed += Raise;
    }

    /// <summary>Real startup: <see cref="Initialize"/> with the real fetcher and the disk cache, then refresh now and every <see cref="RefreshEvery"/>.</summary>
    public static void Start(AppHost host)
    {
        Initialize(host, null, Path.Combine(host.Paths.Cache, "Calendars"));
        _timer = new Timer(_ => _ = RefreshAsync(), null, TimeSpan.FromSeconds(4), RefreshEvery);
        CloudCalendarServices.Start(host);
    }

    /// <summary>Stops the refresh timer.</summary>
    public static void Stop() { _timer?.Dispose(); _timer = null; CloudCalendarServices.Detach(); }

    /// <summary>
    /// Previews, self tests: a hub with fixed events and a fixed list of calendars, no source, no timer, no network, no disk.
    /// </summary>
    public static void UseFixture(IEnumerable<CalendarEvent> events, IEnumerable<CalendarInfo>? calendars = null, bool showTitles = true, bool countAsBusy = true)
    {
        Stop();
        _settings = null; Ics = null;
        Hub = new CalendarEventsHub();
        var list = events.ToList();
        Hub.Add(new FixedCalendarSource("fixture", calendars ?? list.GroupBy(e => e.CalendarId).Select(g => new CalendarInfo(g.Key, g.First().CalendarName, "Fixture", g.First().Color)), list));
        Hub.Configure(countAsBusy, showTitles);
        Hub.Changed += Raise;
        Raise();
    }

    /// <summary>No events at all (the default for every other preview and self test).</summary>
    public static void Clear() { Stop(); _settings = null; Ics = null; Hub = new CalendarEventsHub(); Hub.Changed += Raise; }

    static void Raise()
    {
        if (Dispatcher.UIThread.CheckAccess()) { Changed?.Invoke(); return; }
        if (_queued) return;
        _queued = true;
        Dispatcher.UIThread.Post(() => { _queued = false; Changed?.Invoke(); }, DispatcherPriority.Background);
    }

    // ---- Settings (device-local; never synced, never logged) ----

    /// <summary>The stored subscriptions.</summary>
    public static List<CalendarSubscription> Subscriptions() => CalendarSubscriptions.FromJson(_settings?.Node(CalendarSubscriptions.SettingsKey));

    static void Save(IReadOnlyList<CalendarSubscription> list)
    {
        _settings?.Set(CalendarSubscriptions.SettingsKey, CalendarSubscriptions.ToJson(list));
        Ics?.SetSubscriptions(list);
    }

    /// <summary>
    /// Adds a subscription from an address or a file path. Returns null on success or a sentence to show. The first fetch runs in the
    /// background; the page shows "Updating…" until it ends.
    /// </summary>
    public static string? Add(string input, string? name = null)
    {
        var list = Subscriptions();
        if (list.Count >= CalendarSubscriptions.Max) return $"You can subscribe to up to {CalendarSubscriptions.Max} calendars.";
        if (CalendarSubscriptions.Normalize(input) is not { } location) return "Paste a calendar address (https:// or webcal://) or the full path of an .ics file.";
        if (list.Any(s => string.Equals(s.Location, location, StringComparison.OrdinalIgnoreCase))) return "You already subscribe to that calendar.";
        var id = CalendarSubscriptions.NewId();
        var sub = new CalendarSubscription(id, (name ?? "").Trim(), location, CalendarSubscriptions.NextColor(list));
        list.Add(sub);
        Save(list);
        _ = RefreshAsync(id);
        return null;
    }

    /// <summary>Removes a subscription and its cached copy.</summary>
    public static void Remove(string id) => Save(Subscriptions().Where(s => s.Id != id).ToList());

    /// <summary>Shows or hides one calendar.</summary>
    public static void SetVisible(string id, bool visible) => Save(Subscriptions().Select(s => s.Id == id ? s with { Visible = visible } : s).ToList());

    /// <summary>Changes one calendar's colour.</summary>
    public static void SetColor(string id, string color) => Save(Subscriptions().Select(s => s.Id == id ? s with { Color = color } : s).ToList());

    /// <summary>Renames one calendar (an empty name falls back to the name the feed gives itself).</summary>
    public static void Rename(string id, string name) => Save(Subscriptions().Select(s => s.Id == id ? s with { Name = name.Trim() } : s).ToList());

    /// <summary>Sets the master switch: events count as busy time and show in the planner.</summary>
    public static void SetCountAsBusy(bool value) { _settings?.Set(CountAsBusyKey, value); Hub.Configure(value, Hub.ShowTitles); }

    /// <summary>Sets whether event titles show instead of "Busy".</summary>
    public static void SetShowTitles(bool value) { _settings?.Set(ShowTitlesKey, value); Hub.Configure(Hub.CountAsBusy, value); }

    /// <summary>Fetches one subscription (or all) now. Fails quietly into the status.</summary>
    public static async Task RefreshAsync(string? id = null)
    {
        if (Ics is not { } source) return;
        if (id is null && CloudCalendarServices.Source is { } cloud) { try { await cloud.RefreshAsync().ConfigureAwait(false); } catch (Exception) { } }
        try { await source.RefreshAsync(id).ConfigureAwait(false); }
        catch (Exception) { /* the source records its own failure */ }
    }
}
