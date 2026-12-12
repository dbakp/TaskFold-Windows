using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A planned task as an event: the title, the span and whether the task is done (the title then starts with "✓ ").</summary>
public sealed record TaskBlock(string TaskId, string Title, DateTimeOffset Start, DateTimeOffset End, bool Completed = false);

/// <summary>A marked event found in the chosen calendar.</summary>
public sealed record MarkedEvent(string Identifier, string TaskId, string Title, DateTimeOffset Start, DateTimeOffset End, DateTimeOffset? Created);

/// <summary>An event that stays but must change to match its block.</summary>
public sealed record BlockUpdate(string Identifier, TaskBlock Block);

/// <summary>What to write so the marked events mirror the blocks.</summary>
public sealed class BlockPlan
{
    /// <summary>Blocks that have no event yet.</summary>
    public List<TaskBlock> Creates { get; } = new();
    /// <summary>Events to change in place.</summary>
    public List<BlockUpdate> Updates { get; } = new();
    /// <summary>Event identifiers to remove. The store re-checks the calendar and marker before removing each.</summary>
    public List<string> Deletes { get; } = new();
    /// <summary>Task id to the identifier of the event that stays (created ones are added after applying).</summary>
    public Dictionary<string, string> Keep { get; } = new();
    /// <summary>True when nothing needs writing.</summary>
    public bool IsEmpty => Creates.Count == 0 && Updates.Count == 0 && Deletes.Count == 0;
}

/// <summary>
/// Opt-in "Show time blocks in Calendar", ported from the Mac (<c>CalendarBlocks</c>): planned tasks (a start time and a duration) are
/// mirrored one way into one calendar as events. Everything here is pure, so the diff is testable.
/// <list type="bullet">
/// <item>An event is ours only if it carries the marker <c>taskfold://task/&lt;id&gt;</c> in its notes and lives in the chosen calendar. The title is never used to recognise an event.</item>
/// <item>Every device computes the same events from the same tasks, so devices converge on the same calendar. When two devices create the same block at once, each keeps the event created first (then the smallest identifier) and deletes the rest.</item>
/// <item>Event titles are task titles. Notes hold only the marker; task notes are never copied.</item>
/// <item>With <c>includeCompleted</c>, a completed task keeps its event and the title gains "✓ " (removed again on reopen).</item>
/// </list>
/// </summary>
public static class CalendarBlocks
{
    /// <summary>The name of the calendar blocks go to when none is chosen (Outlook only: Google needs a chosen calendar).</summary>
    public const string CalendarTitle = "Taskfold";
    /// <summary>The start of the marker.</summary>
    public const string MarkerPrefix = "taskfold://task/";
    /// <summary>Today plus 13 more days.</summary>
    public const int WindowDays = 14;
    /// <summary>The title of a task with none.</summary>
    public const string Untitled = "Untitled task";
    /// <summary>The prefix of a completed task's event.</summary>
    public const string DonePrefix = "✓ ";

    static bool Allowed(char c) => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_' or '.';

    /// <summary>The marker for a task id.</summary>
    public static string Marker(string taskId)
    {
        var sb = new StringBuilder(MarkerPrefix);
        foreach (var b in Encoding.UTF8.GetBytes(taskId)) { if (b < 128 && Allowed((char)b)) sb.Append((char)b); else sb.Append('%').Append(b.ToString("X2")); }
        return sb.ToString();
    }

    /// <summary>The task id in a text that holds a marker (an event's notes), or null.</summary>
    public static string? TaskIdIn(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var at = text.IndexOf(MarkerPrefix, StringComparison.Ordinal);
        if (at < 0) return null;
        var tail = text[(at + MarkerPrefix.Length)..];
        var length = 0;
        while (length < tail.Length && (Allowed(tail[length]) || tail[length] == '%')) length++;
        if (length == 0) return null;
        try { var id = Uri.UnescapeDataString(tail[..length]); return id.Length == 0 ? null : id; } catch (UriFormatException) { return null; }
    }

    /// <summary>Busy time must not count Taskfold's own blocks twice: the planner already knows these tasks.</summary>
    public static IEnumerable<T> WithoutBlocks<T>(IEnumerable<T> items, Func<T, string?> notes) => items.Where(i => TaskIdIn(notes(i)) is null);

    /// <summary>Start of today up to the start of the day after the thirteenth day ahead, in the zone.</summary>
    public static PlanInterval Window(DateTimeOffset now, TimeZoneInfo zone)
    {
        var today = Civil.Today(now, zone);
        var start = PlannerClock.StartOfDay(today, zone);
        var end = Civil.AddDays(today, WindowDays) is { } d ? PlannerClock.StartOfDay(d, zone) : start.AddDays(WindowDays);
        return new PlanInterval(start, end > start ? end : start.AddSeconds(1));
    }

    /// <summary>The title an event for the task should have: its title, with "✓ " when done.</summary>
    public static string EventTitle(JsonObject task)
    {
        var title = task.StrOr("title").Trim();
        return (Row.Completed(task) ? DonePrefix : "") + (title.Length == 0 ? Untitled : title);
    }

    /// <summary>True when the title starts with "✓ ".</summary>
    public static bool HasDonePrefix(string title) => title.StartsWith(DonePrefix, StringComparison.Ordinal);

    /// <summary>The title without "✓ ".</summary>
    public static string RemovingDonePrefix(string title) => HasDonePrefix(title) ? title[DonePrefix.Length..] : title;

    /// <summary>
    /// Open tasks (and, with <paramref name="includeCompleted"/>, completed ones) with both a start time and a duration whose block overlaps the
    /// window. One block per task id, ordered by start then id.
    /// </summary>
    public static List<TaskBlock> Blocks(IEnumerable<JsonObject> tasks, PlanInterval window, TimeZoneInfo zone, bool includeCompleted = false)
    {
        var seen = new HashSet<string>(); var result = new List<TaskBlock>();
        foreach (var task in tasks)
        {
            var id = task.Id();
            var done = includeCompleted && Row.Completed(task);
            var allowed = done ? id.Length > 0 && Row.MayComplete(task) && !LegacySubtaskIds.IsReference(id) : Planning.Eligible(task);
            if (!allowed || seen.Contains(id) || Row.DurationMinutes(task) is not { } minutes || TaskPlanning.Start(task, zone) is not { } start) continue;
            var end = start.AddMinutes(minutes);
            if (!(start < window.End && end > window.Start)) continue;
            seen.Add(id);
            result.Add(new TaskBlock(id, EventTitle(task), start, end, done));
        }
        return result.OrderBy(b => b.Start).ThenBy(b => b.TaskId, StringComparer.Ordinal).ToList();
    }

    /// <summary>True when the event already shows the block (title and times, to the second).</summary>
    public static bool Same(MarkedEvent e, TaskBlock b) => e.Title == b.Title && Math.Abs((e.Start - b.Start).TotalSeconds) < 1 && Math.Abs((e.End - b.End).TotalSeconds) < 1;

    /// <summary>The event that stays when several carry one marker: created first, then the smallest identifier.</summary>
    public static int SurvivesFirst(MarkedEvent a, MarkedEvent b)
    {
        if (a.Created is { } x && b.Created is { } y && x != y) return x.CompareTo(y);
        if (a.Created is not null && b.Created is null) return -1;
        if (a.Created is null && b.Created is not null) return 1;
        return string.CompareOrdinal(a.Identifier, b.Identifier);
    }

    /// <summary>
    /// Create, update and delete so the marked events mirror <paramref name="desired"/>.
    /// <paramref name="mapping"/> is this device's remembered task id to event identifier: it only finds events that fell out of the read
    /// window (a task moved away) so they can be removed; it never picks which duplicate survives.
    /// </summary>
    public static BlockPlan Plan(IReadOnlyList<TaskBlock> desired, IReadOnlyList<MarkedEvent> existing, IReadOnlyDictionary<string, string>? mapping = null)
    {
        var plan = new BlockPlan();
        var wanted = new Dictionary<string, TaskBlock>();
        foreach (var b in desired) wanted.TryAdd(b.TaskId, b);
        var grouped = existing.GroupBy(e => e.TaskId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var taskId in grouped.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            var events = grouped[taskId]; events.Sort(SurvivesFirst);
            if (!wanted.TryGetValue(taskId, out var block)) { plan.Deletes.AddRange(events.Select(e => e.Identifier)); continue; }
            var keeper = events[0];
            plan.Keep[taskId] = keeper.Identifier;
            if (!Same(keeper, block)) plan.Updates.Add(new BlockUpdate(keeper.Identifier, block));
            plan.Deletes.AddRange(events.Skip(1).Select(e => e.Identifier));
        }
        foreach (var block in desired)
            if (!grouped.ContainsKey(block.TaskId) && plan.Creates.All(c => c.TaskId != block.TaskId)) plan.Creates.Add(block);
        var present = existing.Select(e => e.Identifier).ToHashSet();
        if (mapping is not null)
            foreach (var (taskId, identifier) in mapping.OrderBy(m => m.Key, StringComparer.Ordinal))
                if (!wanted.ContainsKey(taskId) && !present.Contains(identifier) && !plan.Deletes.Contains(identifier)) plan.Deletes.Add(identifier);
        return plan;
    }
}

/// <summary>Whether Taskfold may write to the calendar service right now.</summary>
public enum BlockAccess
{
    /// <summary>No account connected.</summary>
    NotConnected,
    /// <summary>Connected, but the account only allows reading (write access was not granted yet).</summary>
    ReadOnly,
    /// <summary>Taskfold may add, change and remove its own events.</summary>
    Full,
}

/// <summary>Why a block write failed; <see cref="Exception.Message"/> is the sentence shown on the page.</summary>
public sealed class BlockFailure(string message, bool calendarUnavailable = false) : Exception(message)
{
    /// <summary>The chosen calendar is gone or cannot be written.</summary>
    public bool CalendarUnavailable { get; } = calendarUnavailable;
    /// <summary>Time blocks need write access to the calendar.</summary>
    public static BlockFailure AccessNeeded() => new("Allow Taskfold to add events to your calendar to add, update and remove time blocks.");
    /// <summary>The calendar is gone.</summary>
    public static BlockFailure Unavailable() => new("The calendar for time blocks is unavailable. Choose another calendar.", true);
    /// <summary>Taskfold cannot make a calendar here.</summary>
    public static BlockFailure CannotCreate() => new("Taskfold could not create a calendar here. Choose an existing calendar instead.");
}

/// <summary>A calendar blocks can go to.</summary>
public sealed record BlockCalendar(string Id, string Title, string Source);

/// <summary>Everything the sync needs from the calendar service. The real implementation talks to Google Calendar or Microsoft Graph.</summary>
public interface ICalendarBlockStore
{
    /// <summary>Whether write access is available for the provider.</summary>
    Task<BlockAccess> AccessAsync(string provider, CancellationToken cancel = default);
    /// <summary>Signs in with write scopes (the browser opens). True when granted. Called only when the person turns blocks on.</summary>
    Task<bool> RequestWriteAccessAsync(string provider, CancellationToken cancel = default);
    /// <summary>The calendars blocks can go to, across connected accounts.</summary>
    Task<IReadOnlyList<BlockCalendar>> WritableCalendarsAsync(CancellationToken cancel = default);
    /// <summary>The chosen calendar (an id of the form <c>google:…</c>), or <c>provider:</c> for the calendar named "Taskfold", created when missing where the service allows it.</summary>
    Task<BlockCalendar> ResolveCalendarAsync(string preferredId, CancellationToken cancel = default);
    /// <summary>Only events in the calendar that carry the marker.</summary>
    Task<IReadOnlyList<MarkedEvent>> MarkedEventsAsync(string calendarId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancel = default);
    /// <summary>Applies the plan; returns task id to identifier for the events created. Skips any event outside the calendar or without a marker.</summary>
    Task<IReadOnlyDictionary<string, string>> ApplyAsync(BlockPlan plan, string calendarId, CancellationToken cancel = default);
    /// <summary>Removes every marked event in the calendar. Returns how many.</summary>
    Task<int> RemoveAllAsync(string calendarId, CancellationToken cancel = default);
}

/// <summary>What one sync pass did, so the caller can record it in the ledger once the write succeeded.</summary>
public sealed class BlockOutcome
{
    /// <summary>Events created.</summary>
    public int Created { get; init; }
    /// <summary>Events changed.</summary>
    public int Updated { get; init; }
    /// <summary>Events removed.</summary>
    public int Deleted { get; init; }
    /// <summary>Task id to event identifier, after the pass.</summary>
    public Dictionary<string, string> Mapping { get; init; } = new();
    /// <summary>What was written.</summary>
    public BlockPlan Plan { get; init; } = new();
    /// <summary>The blocks that were wanted.</summary>
    public List<TaskBlock> Desired { get; init; } = new();
    /// <summary>Task id to the identifier of each event created.</summary>
    public Dictionary<string, string> CreatedIdentifiers { get; init; } = new();
}

/// <summary>Read, diff, then apply. A second call with unchanged tasks finds an empty plan and writes nothing.</summary>
public static class CalendarBlockSync
{
    /// <summary>Runs one pass against the store.</summary>
    public static async Task<BlockOutcome> RunAsync(IReadOnlyList<JsonObject> tasks, ICalendarBlockStore store, string calendarId, IReadOnlyDictionary<string, string> mapping,
        DateTimeOffset now, TimeZoneInfo zone, bool keepCompleted = false, CancellationToken cancel = default)
    {
        var window = CalendarBlocks.Window(now, zone);
        var desired = CalendarBlocks.Blocks(tasks, window, zone, keepCompleted);
        var existing = await store.MarkedEventsAsync(calendarId, window.Start, window.End, cancel).ConfigureAwait(false);
        var plan = CalendarBlocks.Plan(desired, existing, mapping);
        var kept = new Dictionary<string, string>(plan.Keep);
        var created = new Dictionary<string, string>();
        if (!plan.IsEmpty)
            foreach (var (id, identifier) in await store.ApplyAsync(plan, calendarId, cancel).ConfigureAwait(false)) { created[id] = identifier; kept[id] = identifier; }
        return new BlockOutcome { Created = plan.Creates.Count, Updated = plan.Updates.Count, Deleted = plan.Deletes.Count, Mapping = kept, Plan = plan, Desired = desired, CreatedIdentifiers = created };
    }
}
