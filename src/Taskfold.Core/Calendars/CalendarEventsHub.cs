namespace Taskfold.Core;

/// <summary>
/// What the rest of the app reads events from: every source behind one list, with the two privacy choices (count events as busy
/// time, show event titles) applied through <see cref="CalendarBusyRules"/>. Answers from memory, so a screen can ask on every build.
/// </summary>
public sealed class CalendarEventsHub
{
    readonly List<ICalendarEventSource> sources = new();

    /// <summary>Raised when any source changed or a choice was changed.</summary>
    public event Action? Changed;

    /// <summary>When off, calendar events take no part in planning: they are not shown and do not reduce free time.</summary>
    public bool CountAsBusy { get; private set; } = true;

    /// <summary>When off (the default, as on the Mac) every event reads "Busy".</summary>
    public bool ShowTitles { get; private set; }

    /// <summary>Sets the two choices; raises <see cref="Changed"/> when either changed.</summary>
    public void Configure(bool countAsBusy, bool showTitles)
    {
        if (CountAsBusy == countAsBusy && ShowTitles == showTitles) return;
        CountAsBusy = countAsBusy; ShowTitles = showTitles;
        Changed?.Invoke();
    }

    /// <summary>Adds a source (idempotent by id: a second source with the same id replaces the first).</summary>
    public void Add(ICalendarEventSource source)
    {
        lock (sources)
        {
            var at = sources.FindIndex(s => s.Id == source.Id);
            if (at >= 0) { sources[at].Changed -= Relay; sources[at] = source; } else sources.Add(source);
        }
        source.Changed += Relay;
        Changed?.Invoke();
    }

    void Relay() => Changed?.Invoke();

    /// <summary>The sources.</summary>
    public IReadOnlyList<ICalendarEventSource> Sources { get { lock (sources) return sources.ToList(); } }

    /// <summary>True when at least one calendar is connected (the Mac's <c>anyConnected</c>: it decides whether "no meetings" may be claimed).</summary>
    public bool AnyConnected => CountAsBusy && Sources.Any(s => s.Calendars.Count > 0);

    /// <summary>The planner events overlapping [from, to), after the planner's rules.</summary>
    public IReadOnlyList<PlannerEvent> PlannerEvents(DateTimeOffset from, DateTimeOffset to)
    {
        if (!CountAsBusy) return Array.Empty<PlannerEvent>();
        return CalendarBusyRules.ToPlannerEvents(Sources.SelectMany(s => s.EventsIn(from, to)), ShowTitles);
    }

    /// <summary>The planner events of one civil day.</summary>
    public IReadOnlyList<PlannerEvent> PlannerEventsOn(DateOnly day, TimeZoneInfo zone)
    {
        var bounds = PlannerClock.Bounds(day, zone);
        return PlannerEvents(bounds.Start, bounds.End);
    }

    /// <summary>The planner events of a run of days (the Mac reads eight days for its capacity readings).</summary>
    public IReadOnlyList<PlannerEvent> PlannerEventsBetween(DateOnly first, DateOnly last, TimeZoneInfo zone)
        => PlannerEvents(PlannerClock.Bounds(first, zone).Start, PlannerClock.Bounds(last, zone).End);

    /// <summary>Refreshes every source (each fails quietly).</summary>
    public async Task RefreshAsync(CancellationToken cancel = default)
    {
        foreach (var source in Sources)
        {
            if (cancel.IsCancellationRequested) return;
            try { await source.RefreshAsync(cancel).ConfigureAwait(false); } catch (Exception e) when (e is not OperationCanceledException) { }
        }
    }

    /// <summary>
    /// The window the Mac's capacity reading uses: today and the next seven days (<c>capacityWindow</c> reads eight days from the
    /// start of today).
    /// </summary>
    public IReadOnlyList<PlannerEvent> CapacityWindow(DateOnly today, TimeZoneInfo zone) => PlannerEventsBetween(today, today.AddDays(7), zone);
}
