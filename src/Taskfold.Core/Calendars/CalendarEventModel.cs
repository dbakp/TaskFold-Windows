namespace Taskfold.Core;

/// <summary>A calendar a source offers (a subscription, or a device calendar), as the Settings page lists it.</summary>
public sealed record CalendarInfo(string Id, string Title, string Source, string? Color = null);

/// <summary>
/// One calendar event as a source reports it, before the planner's rules are applied. Times are instants; an all-day event
/// runs from local midnight to local midnight.
/// </summary>
public sealed record CalendarEvent(string Id, string CalendarId, string CalendarName, string Title, DateTimeOffset Start, DateTimeOffset End,
    bool AllDay = false, string? Color = null, bool Busy = true, bool Private = false, bool Cancelled = false, bool Declined = false);

/// <summary>Whether a source could be read the last time it was asked.</summary>
public enum CalendarSourceState
{
    /// <summary>Nothing has been tried yet (or the source has no calendars).</summary>
    Idle,
    /// <summary>A refresh is running.</summary>
    Refreshing,
    /// <summary>The last refresh worked (or the server said nothing changed).</summary>
    Ready,
    /// <summary>The last refresh failed; earlier data, if any, is still shown.</summary>
    Failed,
}

/// <summary>The visible state of one source or one subscription: when it was last updated and whether the last try failed.</summary>
public sealed record CalendarSourceStatus(CalendarSourceState State = CalendarSourceState.Idle, DateTimeOffset? LastUpdated = null, string? Problem = null)
{
    /// <summary>"Updated 5 min ago", "Couldn't refresh · updated 2 h ago", "Not updated yet" and so on.</summary>
    public string Text(DateTimeOffset now)
    {
        var when = LastUpdated is { } u ? Ago(now - u) : null;
        return State switch
        {
            CalendarSourceState.Refreshing => when is null ? "Updating…" : "Updating… · updated " + when,
            CalendarSourceState.Failed => when is null ? "Couldn't refresh" : "Couldn't refresh · updated " + when,
            _ => when is null ? "Not updated yet" : "Updated " + when,
        };
    }

    /// <summary>"just now", "5 min ago", "2 h ago", "3 days ago".</summary>
    public static string Ago(TimeSpan age)
    {
        if (age < TimeSpan.FromMinutes(1)) return "just now";
        if (age < TimeSpan.FromHours(1)) return $"{(int)age.TotalMinutes} min ago";
        if (age < TimeSpan.FromDays(1)) return $"{(int)age.TotalHours} h ago";
        var days = (int)age.TotalDays;
        return days == 1 ? "1 day ago" : $"{days} days ago";
    }
}

/// <summary>
/// Somewhere events come from (an iCalendar subscription, the Windows calendar). Reads never block: <see cref="EventsIn"/> answers
/// from memory and <see cref="RefreshAsync"/> does the slow work, then raises <see cref="Changed"/>.
/// </summary>
public interface ICalendarEventSource
{
    /// <summary>A stable id of the source ("ics", "windows").</summary>
    string Id { get; }
    /// <summary>The calendars this source offers right now.</summary>
    IReadOnlyList<CalendarInfo> Calendars { get; }
    /// <summary>The visible state of the source.</summary>
    CalendarSourceStatus Status { get; }
    /// <summary>The events that overlap the window, from what is already loaded. Never touches the network or the disk.</summary>
    IReadOnlyList<CalendarEvent> EventsIn(DateTimeOffset from, DateTimeOffset to);
    /// <summary>Reads the source again. Fails quietly: a problem becomes <see cref="Status"/>, never an exception.</summary>
    Task RefreshAsync(CancellationToken cancel = default);
    /// <summary>Raised (on any thread) when the events or the status changed.</summary>
    event Action? Changed;
}

/// <summary>
/// The planner's rules for calendar events, ported from the Mac app (<c>SystemPlannerCalendarProvider.events</c> and the cloud decoder):
/// free, cancelled, declined and empty events never count; titles read "Busy" unless the person turned titles on, and a private
/// event always reads "Busy"; one event appears once; the list is ordered by start, then id.
/// </summary>
public static class CalendarBusyRules
{
    /// <summary>The title shown for a hidden or private event.</summary>
    public const string HiddenTitle = "Busy";

    /// <summary>True when the event counts as busy time.</summary>
    public static bool CountsAsBusy(CalendarEvent e) => e.Busy && !e.Cancelled && !e.Declined && e.End > e.Start;

    /// <summary>The title the planner shows.</summary>
    public static string TitleFor(CalendarEvent e, bool showTitles)
    {
        if (!showTitles || e.Private) return HiddenTitle;
        var title = e.Title.Trim();
        if (title.Length == 0) return HiddenTitle;
        return title.Length > 500 ? title[..500] : title;
    }

    /// <summary>The planner events for the source events: filtered, titled, de-duplicated and ordered.</summary>
    public static List<PlannerEvent> ToPlannerEvents(IEnumerable<CalendarEvent> events, bool showTitles)
    {
        var byId = new Dictionary<string, PlannerEvent>();
        foreach (var e in events)
        {
            if (!CountsAsBusy(e) || byId.ContainsKey(e.Id)) continue;
            byId[e.Id] = new PlannerEvent(e.Id, e.CalendarId, TitleFor(e, showTitles), e.CalendarName, e.Start, e.End, e.AllDay, e.Color);
        }
        return byId.Values.OrderBy(p => p.Start).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
    }
}
