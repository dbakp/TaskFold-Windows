using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A planner or planning operation refused with a user-facing message (Swift <c>PlannerFailure</c> / <c>AppFailure</c>).</summary>
public sealed class PlannerFailure : Exception
{
    /// <summary>Creates a failure with the message shown to the person.</summary>
    public PlannerFailure(string message) : base(message) { }
}

/// <summary>A half-open span of real time (Swift <c>DateInterval</c>).</summary>
public readonly record struct PlanInterval(DateTimeOffset Start, DateTimeOffset End)
{
    /// <summary>Elapsed seconds between start and end.</summary>
    public double Duration => (End - Start).TotalSeconds;
}

/// <summary>
/// Clock helpers shared by the planner: day bounds, wall-clock resolution and the elapsed-time arithmetic the Swift
/// <c>Calendar</c> calls perform. A day lasts 23 or 25 real hours across a daylight-saving change.
/// </summary>
public static class PlannerClock
{
    /// <summary>The first instant of a civil day in a zone (the Swift <c>startOfDay</c>).</summary>
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        if (Civil.WallTime(day, 0, 0, zone) is { } t) return t;
        var wall = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>The real-time interval of a civil day: start of the day to the start of the next (Swift <c>dateInterval(of: .day)</c>).</summary>
    public static PlanInterval Bounds(DateOnly day, TimeZoneInfo zone)
    {
        var start = StartOfDay(day, zone);
        var next = Civil.AddDays(day, 1);
        return new PlanInterval(start, next is { } n ? StartOfDay(n, zone) : start.AddHours(24));
    }

    /// <summary>Hour, minute and second of an instant on the zone's wall clock.</summary>
    public static (int Hour, int Minute, int Second) Clock(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var t = TimeZoneInfo.ConvertTime(instant, zone);
        return (t.Hour, t.Minute, t.Second);
    }

    /// <summary>
    /// Resolves a wall minute like <c>Calendar.nextDate(matching:, .nextTimePreservingSmallerComponents)</c>: a minute that
    /// does not exist (a DST gap) moves forward by the length of the gap keeping the minute (02:30 becomes 03:30);
    /// a repeated minute is the earlier occurrence, or the later one when <paramref name="lastFold"/>.
    /// </summary>
    public static DateTimeOffset WallPreserving(DateOnly day, int hour, int minute, TimeZoneInfo zone, bool lastFold = false)
    {
        var wall = day.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
        {
            var back = wall; while (zone.IsInvalidTime(back)) back = back.AddMinutes(-1);
            var forward = wall; while (zone.IsInvalidTime(forward)) forward = forward.AddMinutes(1);
            wall = wall + (forward - back.AddMinutes(1));
        }
        TimeSpan offset;
        if (zone.IsAmbiguousTime(wall))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(wall);
            offset = lastFold ? offsets.Min() : offsets.Max();
        }
        else offset = zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>Adds calendar days keeping the wall clock (Swift <c>calendar.date(byAdding: .day)</c> on an instant).</summary>
    public static DateTimeOffset AddCalendarDays(DateTimeOffset instant, int days, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var wall = local.DateTime.AddDays(days);
        if (zone.IsInvalidTime(wall))
        {
            var back = wall; while (zone.IsInvalidTime(back)) back = back.AddMinutes(-1);
            var forward = wall; while (zone.IsInvalidTime(forward)) forward = forward.AddMinutes(1);
            wall = wall + (forward - back.AddMinutes(1));
        }
        var offset = zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall);
        return new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), offset);
    }

    /// <summary>"GMT", "GMT+1", "GMT-5" or "GMT+5:30": the offset label Foundation falls back to for a zone abbreviation.</summary>
    public static string Abbreviation(TimeZoneInfo zone, DateTimeOffset instant)
    {
        var offset = zone.GetUtcOffset(instant);
        if (offset == TimeSpan.Zero) return "GMT";
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var abs = offset.Duration();
        return abs.Minutes == 0 ? $"GMT{sign}{(int)abs.TotalHours}" : $"GMT{sign}{(int)abs.TotalHours}:{abs.Minutes:00}";
    }

    /// <summary>The later of two instants.</summary>
    public static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a >= b ? a : b;

    /// <summary>The earlier of two instants.</summary>
    public static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a <= b ? a : b;
}

/// <summary>
/// The user's working window: minutes from midnight and the weekdays (1 = Sunday ... 7 = Saturday, the
/// Gregorian <c>weekday</c> component) it applies to. Stored as <c>view_preferences.working_hours</c>.
/// </summary>
public sealed class WorkingHours : IEquatable<WorkingHours>
{
    /// <summary>Start minute from midnight (default 540 = 09:00).</summary>
    public int Start { get; }
    /// <summary>End minute from midnight, at most 1440 (default 1020 = 17:00).</summary>
    public int End { get; }
    /// <summary>Weekdays 1 (Sunday) to 7 (Saturday).</summary>
    public IReadOnlySet<int> Weekdays { get; }

    /// <summary>Creates working hours; the default is 09:00-17:00 Monday to Friday.</summary>
    public WorkingHours(int start = 540, int end = 1020, IEnumerable<int>? weekdays = null)
    {
        Start = start; End = end;
        Weekdays = new HashSet<int>(weekdays ?? new[] { 2, 3, 4, 5, 6 });
    }

    /// <summary>The v1 document <c>{version:1,start,end,days}</c>.</summary>
    public JsonObject Document()
    {
        var days = new JsonArray();
        foreach (var d in Weekdays.OrderBy(x => x)) days.Add(Row.Num(d));
        return new JsonObject { ["version"] = Row.Num(1), ["start"] = Row.Num(Start), ["end"] = Row.Num(End), ["days"] = days };
    }

    /// <summary>Reads a stored document; throws <see cref="PlannerFailure"/> for anything this version cannot read.</summary>
    public static WorkingHours FromDocument(JsonNode? document)
    {
        var row = document as JsonObject ?? new JsonObject();
        const string message = "Choose valid working hours and weekdays.";
        if (Row.NumberOf(row["version"]) != 1) throw new PlannerFailure(message);
        if (Row.NumberOf(row["start"]) is not { } start || Row.NumberOf(row["end"]) is not { } end) throw new PlannerFailure(message);
        if (!double.IsFinite(start) || !double.IsFinite(end) || Math.Round(start) != start || Math.Round(end) != end) throw new PlannerFailure(message);
        if (!(start >= 0 && end <= 1440 && start < end)) throw new PlannerFailure(message);
        if (row["days"] is not JsonArray days || days.Count > 7) throw new PlannerFailure(message);
        var set = new List<int>();
        foreach (var d in days)
        {
            if (Row.NumberOf(d) is not { } v || !double.IsFinite(v) || Math.Round(v) != v || v < 1 || v > 7) throw new PlannerFailure(message);
            set.Add((int)v);
        }
        return new WorkingHours((int)start, (int)end, set);
    }

    /// <summary>A missing preference (null) is editable; an unreadable existing document is not.</summary>
    public static bool Editable(JsonNode? document)
    {
        if (document is null) return true;
        try { FromDocument(document); return true; } catch (PlannerFailure) { return false; }
    }

    /// <summary>The stored document with these hours written over it, keeping extension fields from other clients.</summary>
    public JsonObject Replacing(JsonNode? document)
    {
        if (!Editable(document)) throw new PlannerFailure("These working hours are unsupported. Update Taskfold before changing them.");
        _ = FromDocument(Document());
        var fields = document is JsonObject o ? o.Clone() : new JsonObject();
        foreach (var (key, value) in Document()) fields[key] = value?.DeepClone();
        return fields;
    }

    /// <summary>The working window on a civil day, or null on a non-working day or invalid hours. An end of 1440 is the next midnight.</summary>
    public PlanInterval? Interval(DateOnly day, TimeZoneInfo zone)
    {
        if (!(Start >= 0 && End <= 1440 && Start < End) || !Weekdays.Contains(Civil.Weekday(day) + 1)) return null;
        var bounds = PlannerClock.Bounds(day, zone);
        if (Civil.WallTime(day, Start / 60, Start % 60, zone) is not { } start) return null;
        var end = End == 1440 ? bounds.End : Civil.WallTime(day, End / 60, End % 60, zone, lastFold: true);
        if (end is not { } e || e <= start) return null;
        return new PlanInterval(start, e);
    }

    /// <inheritdoc/>
    public bool Equals(WorkingHours? other) => other is not null && Start == other.Start && End == other.End && Weekdays.SetEquals(other.Weekdays);
    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as WorkingHours);
    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Start, End, Weekdays.Count);
}

/// <summary>A read-only calendar event shown beside tasks. Never grants edit authority and never becomes an estimate.</summary>
public sealed record PlannerEvent(string Id, string CalendarId, string Title = "Busy", string Source = "Calendar",
    DateTimeOffset Start = default, DateTimeOffset End = default, bool AllDay = false, string? Color = null)
{
    /// <summary>The event span (an end before the start reads as empty).</summary>
    public PlanInterval Interval => new(Start, End >= Start ? End : Start);
}

/// <summary>A timed task placed on the day grid, with its clip to the day and its collision lane.</summary>
public sealed class PlannerBlock
{
    /// <summary>The task row (shared with the caller, never modified).</summary>
    public JsonObject Task { get; init; } = new();
    /// <summary>Start instant.</summary>
    public DateTimeOffset Start { get; init; }
    /// <summary>End instant, null without an estimate.</summary>
    public DateTimeOffset? End { get; init; }
    /// <summary>Start clipped to the day.</summary>
    public DateTimeOffset ClippedStart { get; init; }
    /// <summary>End clipped to the day.</summary>
    public DateTimeOffset ClippedEnd { get; init; }
    /// <summary>Elapsed minutes from the start of the day (lanes and capacity read this).</summary>
    public double Minute { get; init; }
    /// <summary>Elapsed length in minutes.</summary>
    public double Length { get; init; }
    /// <summary>Collision lane.</summary>
    public int Lane { get; set; }
    /// <summary>Lanes in this block's cluster.</summary>
    public int LaneCount { get; set; } = 1;
    /// <summary>The task id.</summary>
    public string Id => Task.Id();
    /// <summary>A minimum hit target is purely visual: at least 30 minutes.</summary>
    public double RenderLength => Math.Max(30, Length);
    /// <summary>End of the visual extent.</summary>
    public double RenderEnd => Minute + RenderLength;
}

/// <summary>Working minutes, busy minutes, estimated task minutes and tasks without estimate for one day.</summary>
public sealed record PlannerCapacity(int WorkingMinutes, int BusyMinutes, int EstimatedMinutes, int UnknownTasks, bool Incomplete = false)
{
    /// <summary>Working minutes left after busy time and estimates.</summary>
    public int AfterKnownWork => WorkingMinutes - BusyMinutes - EstimatedMinutes;
}

/// <summary>
/// The independent work of a flat row list (Swift <c>ProjectWorkScope</c> + <c>ProductiveTaskReading</c> for rows without nested
/// legacy <c>subtasks</c>): ordinary tasks are work, headings and unknown kinds are context, and a duplicated or unreadable
/// identity makes its project incomplete.
/// </summary>
public sealed class PlannerProductiveWork
{
    /// <summary>Ordinary tasks, in input order, one per identity.</summary>
    public List<JsonObject> Work { get; } = new();
    /// <summary>Work rows followed by heading and unsupported context rows.</summary>
    public List<JsonObject> Presentation { get; } = new();
    /// <summary>Every addressable row in input order (work, headings, unsupported), then the work rows not already listed.</summary>
    public List<JsonObject> Outline { get; } = new();
    /// <summary>True when any project could not be read completely.</summary>
    public bool Incomplete => IncompleteProjects.Count > 0;
    /// <summary>Lower-cased project ids that are incomplete.</summary>
    public HashSet<string> IncompleteProjects { get; } = new();
    readonly HashSet<string> presentationIds = new();

    /// <summary>True when the id belongs to a presentation row.</summary>
    public bool Contains(string id) => presentationIds.Contains(id);

    /// <summary>Reads the rows.</summary>
    public PlannerProductiveWork(IEnumerable<JsonObject> tasks)
    {
        var roots = new Dictionary<string, JsonObject>();
        var contexts = new List<JsonObject>();
        var outline = new List<JsonObject>();
        foreach (var root in tasks)
        {
            var project = root.StrOr("project_id").ToLowerInvariant();
            var key = root.Id().ToLowerInvariant();
            if (key.Length == 0 || root.Id().StartsWith("subtask:", StringComparison.Ordinal)) { IncompleteProjects.Add(project); continue; }
            if (roots.TryGetValue(key, out var previous))
            {
                if (!Row.Eq(previous, root)) { IncompleteProjects.Add(project); IncompleteProjects.Add(previous.StrOr("project_id").ToLowerInvariant()); }
                continue;
            }
            roots[key] = root;
            switch (Row.Kind(root))
            {
                case TaskKind.Unsupported: IncompleteProjects.Add(project); contexts.Add(root); outline.Add(root); break;
                case TaskKind.Task: Work.Add(root); outline.Add(root); break;
                case TaskKind.Heading:
                    contexts.Add(root); outline.Add(root);
                    if (root.Bool("completed")) IncompleteProjects.Add(project);
                    break;
            }
        }
        var rows = new List<JsonObject>(Work);
        var seenContext = new HashSet<string>();
        foreach (var c in contexts) if (seenContext.Add(c.Id().ToLowerInvariant())) rows.Add(c);
        Presentation.AddRange(rows);
        foreach (var r in rows) presentationIds.Add(r.Id());
        var seenOutline = new HashSet<string>();
        foreach (var r in outline.Concat(rows)) if (seenOutline.Add(r.Id())) Outline.Add(r);
    }
}

/// <summary>
/// Calendar periods count productive work but expose actions only for stable identities: heading dates and an
/// ordinary task's checklist dates never create duplicate work.
/// </summary>
public sealed class CalendarWorkReading
{
    /// <summary>Productive rows per planned day key.</summary>
    public Dictionary<string, List<JsonObject>> WorkByDay { get; } = new();
    /// <summary>Rows per day that may be acted on (presentation identities only).</summary>
    public Dictionary<string, List<JsonObject>> RowsByDay { get; } = new();
    /// <summary>True when some project could not be read completely.</summary>
    public bool Incomplete { get; }

    /// <summary>Groups the work by planned day in <paramref name="zone"/>.</summary>
    public CalendarWorkReading(PlannerProductiveWork work, TimeZoneInfo zone)
    {
        foreach (var task in work.Work)
        {
            var day = TaskPlanner.PlannedDay(task, zone);
            if (day.Length == 0) continue;
            if (!WorkByDay.TryGetValue(day, out var list)) WorkByDay[day] = list = new();
            list.Add(task);
            if (work.Contains(task.Id()))
            {
                if (!RowsByDay.TryGetValue(day, out var rows)) RowsByDay[day] = rows = new();
                rows.Add(task);
            }
        }
        Incomplete = work.Incomplete;
    }

    /// <summary>Open productive tasks on a day key, optionally excluding ids.</summary>
    public int Open(string day, ISet<string>? excluding = null)
        => (WorkByDay.TryGetValue(day, out var list) ? list : new()).Count(t => !t.Bool("completed") && (excluding is null || !excluding.Contains(t.Id())));
}

/// <summary>
/// Timing resolved once for a bounded forecast render: retains no titles, only clipped totals and planned identities.
/// </summary>
public sealed class PlannerCapacityWindowReading
{
    /// <summary>Capacity and overdue count for one day.</summary>
    public sealed record Summary(PlannerCapacity Capacity, int Overdue);

    sealed record Entry(string Id, DateTimeOffset? Start, int? Minutes, string Day, bool AllDay, bool OverdueEligible);
    sealed record Segment(string Id, double Minute, double Length, bool Known) { public double RenderEnd => Minute + Math.Max(30, Length); }

    readonly TimeZoneInfo zone;
    readonly List<Entry> entries;
    readonly bool incomplete;

    /// <summary>Resolves every open productive task's day and start once.</summary>
    public PlannerCapacityWindowReading(PlannerProductiveWork work, TimeZoneInfo zone)
    {
        this.zone = zone; incomplete = work.Incomplete;
        entries = work.Work.Where(t => !t.Bool("completed")).Select(task =>
        {
            var allDay = task.StrOr("due_time").Length == 0;
            var day = TaskPlanner.PlannedDay(task, zone);
            return new Entry(task.Id(), allDay ? null : TaskPlanning.Start(task, zone), Row.DurationMinutes(task), day, allDay,
                Row.MayComplete(task) && task.StrOr("due_date").Length > 0 && Civil.Parse(day) is not null);
        }).ToList();
    }

    /// <summary>Capacity and overdue count for a civil day.</summary>
    public Summary SummaryOn(DateOnly day, WorkingHours? hours, IReadOnlyList<PlannerEvent> events)
    {
        var key = TaskPlanner.DayKey(day);
        var bounds = PlannerClock.Bounds(day, zone);
        var segments = new List<Segment>(); var planned = new HashSet<string>(); var looseMinutes = 0; var looseUnknown = 0;
        foreach (var entry in entries)
        {
            if (entry.AllDay && entry.Day == key)
            {
                planned.Add(entry.Id);
                if (entry.Minutes is { } m) looseMinutes += m; else looseUnknown++;
            }
            if (entry.Start is not { } start) continue;
            DateTimeOffset? end = entry.Minutes is { } mm ? start.AddSeconds(mm * 60.0) : null;
            if (end is { } e) { if (!(start < bounds.End && e > bounds.Start)) continue; }
            else if (!(start >= bounds.Start && start < bounds.End)) continue;
            var clippedStart = PlannerClock.Max(start, bounds.Start); var clippedEnd = PlannerClock.Min(end ?? start, bounds.End);
            segments.Add(new Segment(entry.Id, (clippedStart - bounds.Start).TotalSeconds / 60, Math.Max(0, (clippedEnd - clippedStart).TotalSeconds / 60), end is not null));
            planned.Add(entry.Id);
        }
        segments.Sort((a, b) => a.Minute != b.Minute ? a.Minute.CompareTo(b.Minute)
            : a.RenderEnd != b.RenderEnd ? b.RenderEnd.CompareTo(a.RenderEnd) : string.CompareOrdinal(a.Id, b.Id));
        var window = hours?.Interval(day, zone);
        var capacity = new PlannerCapacity(
            (int)((window?.Duration ?? 0) / 60),
            window is { } w ? TaskPlanner.UnionMinutes(events.Select(e => e.Interval), w) : 0,
            (int)Math.Round(segments.Where(s => s.Known).Aggregate(0.0, (a, s) => a + s.Length), MidpointRounding.AwayFromZero) + looseMinutes,
            segments.Count(s => !s.Known) + looseUnknown, incomplete);
        var overdue = entries.Count(e => e.OverdueEligible && !planned.Contains(e.Id) && string.CompareOrdinal(e.Day, key) < 0);
        return new Summary(capacity, overdue);
    }
}

/// <summary>One ephemeral reading for a planner render (display rows and productive capacity keep distinct inputs).</summary>
public sealed class PlannerDayReading
{
    /// <summary>Timed task blocks with lanes.</summary>
    public List<PlannerBlock> Blocks { get; }
    /// <summary>Open untimed tasks planned for the day.</summary>
    public List<JsonObject> AllDay { get; }
    /// <summary>Capacity for the day.</summary>
    public PlannerCapacity Capacity { get; }
    /// <summary>Shared task and event collision layout.</summary>
    public List<PlannerTimelineItem> Timeline { get; }
    /// <summary>All-day events overlapping the day, by start then id.</summary>
    public List<PlannerEvent> AllDayEvents { get; }
    /// <summary>Timed events overlapping the day, by start.</summary>
    public List<PlannerEvent> TimedEvents { get; }
    /// <summary>Hourly grid ticks.</summary>
    public List<DateTimeOffset> Ticks { get; }
    /// <summary>Index of the tick the grid scrolls to.</summary>
    public int InitialHourIndex { get; }
    /// <summary>Widest lane count in the timeline.</summary>
    public int LaneCount { get; }

    /// <summary>Builds the reading for <paramref name="day"/>.</summary>
    public PlannerDayReading(PlannerProductiveWork work, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone, bool includeTimeline = true)
    {
        Blocks = TaskPlanner.Blocks(work.Presentation, day, zone);
        AllDay = TaskPlanner.AllDay(work.Presentation, day, zone);
        Capacity = TaskPlanner.Capacity(work.Presentation, events, day, hours, zone, work);
        var items = includeTimeline ? PlannerTimelineItem.Layout(Blocks, events, day, zone) : new List<PlannerTimelineItem>();
        Timeline = items; LaneCount = items.Count == 0 ? 1 : items.Max(i => i.LaneCount);
        var bounds = PlannerClock.Bounds(day, zone);
        AllDayEvents = events.Where(e => e.AllDay && e.Start < bounds.End && e.End > bounds.Start)
            .OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        TimedEvents = events.Where(e => !e.AllDay && e.Start < bounds.End && e.End > bounds.Start).OrderBy(e => e.Start).ToList();
        Ticks = TaskPlanner.Slots(day, 60, zone);
        var first = Blocks.Count > 0 ? PlannerClock.Clock(Blocks[0].ClippedStart, zone).Hour : 9;
        var initialHour = Math.Max(0, Math.Min(9, first) - 1);
        var index = Ticks.FindIndex(t => PlannerClock.Clock(t, zone).Hour == initialHour);
        InitialHourIndex = index < 0 ? 0 : index;
    }
}

/// <summary>
/// A shared visual collision map for tasks and read-only calendar events. Minimum display heights never change
/// estimates, event intervals or capacity totals.
/// </summary>
public sealed class PlannerTimelineItem
{
    /// <summary>The task block, or null for an event.</summary>
    public PlannerBlock? Block { get; init; }
    /// <summary>The event, or null for a task.</summary>
    public PlannerEvent? Event { get; init; }
    /// <summary>Elapsed minutes from the start of the day.</summary>
    public double Minute { get; init; }
    /// <summary>Elapsed length in minutes.</summary>
    public double Length { get; init; }
    /// <summary>Column.</summary>
    public int Lane { get; set; }
    /// <summary>Columns in the cluster.</summary>
    public int LaneCount { get; set; } = 1;
    /// <summary><c>task:&lt;id&gt;</c> or <c>calendar:&lt;id&gt;</c>.</summary>
    public string Id => Block is { } b ? "task:" + b.Id : "calendar:" + Event!.Id;
    /// <summary>At least 30 minutes.</summary>
    public double RenderLength => Math.Max(30, Length);
    /// <summary>End of the visual extent.</summary>
    public double RenderEnd => Minute + RenderLength;
    int Order => Block is not null ? 0 : 1;

    /// <summary>
    /// Lays tasks and timed events into columns. Every ended column is released, then the lowest index is reused;
    /// unrelated plans keep the full width. All-day, empty and out-of-day events are left out; the first of a duplicated identity wins.
    /// </summary>
    public static List<PlannerTimelineItem> Layout(IReadOnlyList<PlannerBlock> blocks, IReadOnlyList<PlannerEvent> events, DateOnly day, TimeZoneInfo zone)
    {
        var bounds = PlannerClock.Bounds(day, zone);
        var raw = new List<PlannerTimelineItem>();
        foreach (var b in blocks) raw.Add(new PlannerTimelineItem { Block = b, Minute = b.Minute, Length = b.Length });
        foreach (var e in events)
        {
            if (e.AllDay || !(e.End > e.Start) || !(e.Start < bounds.End) || !(e.End > bounds.Start)) continue;
            var start = PlannerClock.Max(e.Start, bounds.Start); var end = PlannerClock.Min(e.End, bounds.End);
            raw.Add(new PlannerTimelineItem { Event = e, Minute = (start - bounds.Start).TotalSeconds / 60, Length = (end - start).TotalSeconds / 60 });
        }
        var seen = new HashSet<string>();
        var sorted = raw.Where(i => seen.Add(i.Id)).ToList();
        sorted.Sort((a, b) =>
        {
            if (a.Minute != b.Minute) return a.Minute.CompareTo(b.Minute);
            if (a.RenderEnd != b.RenderEnd) return b.RenderEnd.CompareTo(a.RenderEnd);
            if (a.Order != b.Order) return a.Order.CompareTo(b.Order);
            return string.CompareOrdinal(a.Id, b.Id);
        });
        var result = new List<PlannerTimelineItem>(); var cluster = new List<PlannerTimelineItem>();
        var clusterEnd = double.NegativeInfinity; var laneCount = 0;
        var occupied = new PriorityQueue<int, (double End, int Lane)>(Comparer<(double End, int Lane)>.Create((x, y) => x.End == y.End ? x.Lane.CompareTo(y.Lane) : x.End.CompareTo(y.End)));
        var available = new PriorityQueue<int, int>();
        void Finish()
        {
            foreach (var item in cluster) { item.LaneCount = laneCount; result.Add(item); }
            cluster.Clear(); occupied.Clear(); available.Clear();
            laneCount = 0; clusterEnd = double.NegativeInfinity;
        }
        foreach (var item in sorted)
        {
            if (item.Minute >= clusterEnd) Finish();
            while (occupied.TryPeek(out var lane0, out var key) && key.End <= item.Minute) { occupied.Dequeue(); available.Enqueue(lane0, lane0); }
            int lane;
            if (available.TryDequeue(out var reused, out _)) lane = reused; else lane = laneCount++;
            occupied.Enqueue(lane, (item.RenderEnd, lane));
            item.Lane = lane; cluster.Add(item); clusterEnd = Math.Max(clusterEnd, item.RenderEnd);
        }
        Finish();
        return result;
    }

    /// <summary>Dense clusters can scroll; unrelated plans retain the viewport's full width.</summary>
    public double Width(double viewport, double minimum = 140) => Math.Max(Math.Max(1, viewport) / LaneCount, minimum) - 4;
}
