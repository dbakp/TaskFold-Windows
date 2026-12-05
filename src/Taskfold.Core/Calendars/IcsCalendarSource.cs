using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Source A: calendars subscribed by iCalendar address or file. Each subscription is fetched with its validators, parsed off the
/// caller's thread, and cached on disk (named by id, never by address) so the events are there at the next start before any
/// network answer. A failed refresh keeps the last good data and shows "Couldn't refresh · updated …".
/// </summary>
public sealed class IcsCalendarSource : ICalendarEventSource
{
    sealed class Feed
    {
        public required CalendarSubscription Subscription;
        public IcsCalendar? Calendar;
        public string? ETag, LastModified;
        public CalendarSourceStatus Status = new();
        public string? ParsedName;
    }

    readonly object gate = new();
    readonly IIcsFetcher fetcher;
    readonly string? cacheDir;
    readonly Func<DateTimeOffset> clock;
    readonly Func<TimeZoneInfo> zone;
    readonly Dictionary<string, Feed> feeds = new();
    List<string> order = new();
    (DateTimeOffset From, DateTimeOffset To, IReadOnlyList<CalendarEvent> Events)? memo;

    /// <inheritdoc/>
    public event Action? Changed;

    /// <param name="fetcher">Reads a subscription (a fake in tests).</param>
    /// <param name="cacheDir">Folder for the cached feeds, or null for no disk cache.</param>
    /// <param name="zone">The zone floating times and all-day events read in.</param>
    /// <param name="clock">The current time.</param>
    public IcsCalendarSource(IIcsFetcher fetcher, string? cacheDir, Func<TimeZoneInfo> zone, Func<DateTimeOffset>? clock = null)
    {
        this.fetcher = fetcher; this.cacheDir = cacheDir; this.zone = zone; this.clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <inheritdoc/>
    public string Id => "ics";

    /// <inheritdoc/>
    public IReadOnlyList<CalendarInfo> Calendars
    {
        get { lock (gate) return order.Select(id => feeds[id]).Select(f => new CalendarInfo(f.Subscription.Id, NameOf(f), "Subscribed", ColorOf(f))).ToList(); }
    }

    /// <inheritdoc/>
    public CalendarSourceStatus Status
    {
        get
        {
            lock (gate)
            {
                var all = feeds.Values.Select(f => f.Status).ToList();
                if (all.Count == 0) return new CalendarSourceStatus();
                if (all.Any(s => s.State == CalendarSourceState.Refreshing)) return new CalendarSourceStatus(CalendarSourceState.Refreshing, all.Max(s => s.LastUpdated));
                var failed = all.FirstOrDefault(s => s.State == CalendarSourceState.Failed);
                var newest = all.Where(s => s.LastUpdated is not null).Select(s => s.LastUpdated).DefaultIfEmpty(null).Max();
                return failed is not null ? new CalendarSourceStatus(CalendarSourceState.Failed, newest, failed.Problem) : new CalendarSourceStatus(CalendarSourceState.Ready, newest);
            }
        }
    }

    /// <summary>The status of one subscription.</summary>
    public CalendarSourceStatus StatusOf(string id) { lock (gate) return feeds.TryGetValue(id, out var f) ? f.Status : new CalendarSourceStatus(); }

    /// <summary>The subscriptions as currently set.</summary>
    public IReadOnlyList<CalendarSubscription> Subscriptions { get { lock (gate) return order.Select(id => feeds[id].Subscription).ToList(); } }

    static string NameOf(Feed f) => f.Subscription.Name.Length > 0 ? f.Subscription.Name : f.ParsedName is { Length: > 0 } n ? n : "Calendar";
    static string ColorOf(Feed f) => f.Subscription.Color ?? CalendarSubscriptions.DefaultColor(f.Subscription.Id);

    /// <summary>
    /// Replaces the list of subscriptions. Feeds that stay keep their data; new ones load from the disk cache when it has them;
    /// removed ones lose their cache files.
    /// </summary>
    public void SetSubscriptions(IEnumerable<CalendarSubscription> subscriptions)
    {
        var list = subscriptions.ToList();
        var removed = new List<string>();
        lock (gate)
        {
            foreach (var id in feeds.Keys.Where(k => list.All(s => s.Id != k)).ToList()) { feeds.Remove(id); removed.Add(id); }
            foreach (var sub in list)
            {
                if (feeds.TryGetValue(sub.Id, out var existing))
                {
                    if (existing.Subscription.Location != sub.Location) { existing.Calendar = null; existing.ETag = null; existing.LastModified = null; existing.Status = new(); removed.Add(sub.Id); }
                    existing.Subscription = sub;
                }
                else { var feed = new Feed { Subscription = sub }; LoadCache(feed); feeds[sub.Id] = feed; }
            }
            order = list.Select(s => s.Id).ToList();
            memo = null;
        }
        foreach (var id in removed) DeleteCache(id);
        Changed?.Invoke();
    }

    /// <inheritdoc/>
    public IReadOnlyList<CalendarEvent> EventsIn(DateTimeOffset from, DateTimeOffset to)
    {
        lock (gate)
        {
            if (memo is { } m && m.From == from && m.To == to) return m.Events;
            var result = new List<CalendarEvent>();
            foreach (var id in order)
            {
                var feed = feeds[id];
                if (!feed.Subscription.Visible || feed.Calendar is null) continue;
                result.AddRange(IcsExpander.Expand(feed.Calendar, id, NameOf(feed), ColorOf(feed), from, to));
            }
            result.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : string.CompareOrdinal(a.Id, b.Id));
            memo = (from, to, result);
            return result;
        }
    }

    /// <summary>Refreshes every subscription (see <see cref="RefreshAsync(CancellationToken)"/>).</summary>
    public Task RefreshAsync(CancellationToken cancel = default) => RefreshAsync(null, cancel);

    /// <summary>Refreshes one subscription, or all when <paramref name="id"/> is null. Never throws for a feed problem.</summary>
    public async Task RefreshAsync(string? id, CancellationToken cancel = default)
    {
        List<string> ids;
        lock (gate) ids = id is null ? order.ToList() : order.Where(o => o == id).ToList();
        foreach (var each in ids)
        {
            if (cancel.IsCancellationRequested) return;
            await RefreshOne(each, cancel).ConfigureAwait(false);
        }
    }

    async Task RefreshOne(string id, CancellationToken cancel)
    {
        CalendarSubscription sub; string? etag, modified;
        lock (gate)
        {
            if (!feeds.TryGetValue(id, out var feed)) return;
            sub = feed.Subscription; etag = feed.ETag; modified = feed.LastModified;
            feed.Status = feed.Status with { State = CalendarSourceState.Refreshing };
        }
        Changed?.Invoke();
        IcsFetchResult result;
        try { result = await fetcher.FetchAsync(sub, etag, modified, cancel).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            lock (gate) if (feeds.TryGetValue(id, out var f)) f.Status = f.Status with { State = f.Status.LastUpdated is null ? CalendarSourceState.Idle : CalendarSourceState.Ready };
            return;
        }
        catch (Exception) { result = new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "The calendar could not be refreshed."); }

        IcsCalendar? parsed = null;
        if (result.Outcome == IcsFetchOutcome.Updated && result.Text is { } text)
        {
            try { parsed = await Task.Run(() => IcsParser.Parse(text, zone()), cancel).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { result = new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "The calendar could not be read."); }
        }
        lock (gate)
        {
            // The subscription may have been replaced or removed while the request ran.
            if (!feeds.TryGetValue(id, out var feed) || feed.Subscription.Location != sub.Location) return;
            switch (result.Outcome)
            {
                case IcsFetchOutcome.Updated when parsed is not null:
                    feed.Calendar = parsed; feed.ParsedName = parsed.Name; feed.ETag = result.ETag; feed.LastModified = result.LastModified;
                    feed.Status = new CalendarSourceStatus(CalendarSourceState.Ready, clock());
                    WriteCache(feed, result.Text!);
                    break;
                case IcsFetchOutcome.NotModified:
                    feed.Status = new CalendarSourceStatus(CalendarSourceState.Ready, clock());
                    WriteMeta(feed);
                    break;
                default:
                    feed.Status = new CalendarSourceStatus(CalendarSourceState.Failed, feed.Status.LastUpdated, result.Problem ?? "The calendar could not be refreshed.");
                    break;
            }
            memo = null;
        }
        Changed?.Invoke();
    }

    // ---- Disk cache (named by subscription id; the address is never written here) ----

    string? TextPath(string id) => cacheDir is null ? null : Path.Combine(cacheDir, id + ".ics");
    string? MetaPath(string id) => cacheDir is null ? null : Path.Combine(cacheDir, id + ".json");

    void LoadCache(Feed feed)
    {
        try
        {
            if (TextPath(feed.Subscription.Id) is not { } textPath || !File.Exists(textPath)) return;
            feed.Calendar = IcsParser.Parse(File.ReadAllText(textPath), zone());
            feed.ParsedName = feed.Calendar.Name;
            if (MetaPath(feed.Subscription.Id) is { } metaPath && File.Exists(metaPath) && Rec.ParseObject(File.ReadAllText(metaPath)) is { } meta)
            {
                feed.ETag = meta.Str("etag"); feed.LastModified = meta.Str("lastModified");
                if (DateTimeOffset.TryParse(meta.Str("lastUpdated"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var when))
                    feed.Status = new CalendarSourceStatus(CalendarSourceState.Ready, when);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or FormatException or ArgumentException) { feed.Calendar = null; }
    }

    void WriteCache(Feed feed, string text)
    {
        try
        {
            if (TextPath(feed.Subscription.Id) is not { } textPath) return;
            Directory.CreateDirectory(cacheDir!);
            File.WriteAllText(textPath, text);
            WriteMeta(feed);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void WriteMeta(Feed feed)
    {
        try
        {
            if (MetaPath(feed.Subscription.Id) is not { } path) return;
            Directory.CreateDirectory(cacheDir!);
            var meta = new JsonObject { ["etag"] = feed.ETag, ["lastModified"] = feed.LastModified, ["lastUpdated"] = feed.Status.LastUpdated?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) };
            File.WriteAllText(path, meta.ToJsonString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void DeleteCache(string id)
    {
        try
        {
            if (TextPath(id) is { } t && File.Exists(t)) File.Delete(t);
            if (MetaPath(id) is { } m && File.Exists(m)) File.Delete(m);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>A source with a fixed list of events: previews, self tests and unit tests (never reads the network or the disk).</summary>
public sealed class FixedCalendarSource : ICalendarEventSource
{
    readonly List<CalendarEvent> events;

    /// <summary>Creates the source.</summary>
    public FixedCalendarSource(string id, IEnumerable<CalendarInfo> calendars, IEnumerable<CalendarEvent> events, CalendarSourceStatus? status = null)
    {
        Id = id; Calendars = calendars.ToList(); this.events = events.ToList(); Status = status ?? new CalendarSourceStatus(CalendarSourceState.Ready, DateTimeOffset.UtcNow);
    }

    /// <inheritdoc/>
    public string Id { get; }
    /// <inheritdoc/>
    public IReadOnlyList<CalendarInfo> Calendars { get; }
    /// <inheritdoc/>
    public CalendarSourceStatus Status { get; set; }
    /// <inheritdoc/>
    public IReadOnlyList<CalendarEvent> EventsIn(DateTimeOffset from, DateTimeOffset to) => events.Where(e => e.Start < to && e.End > from).OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
    /// <inheritdoc/>
    public Task RefreshAsync(CancellationToken cancel = default) => Task.CompletedTask;
    /// <inheritdoc/>
    public event Action? Changed { add { } remove { } }
}
