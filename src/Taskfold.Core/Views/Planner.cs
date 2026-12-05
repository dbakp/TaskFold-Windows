using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>A planner validation failure with a user-presentable message (Swift <c>PlannerFailure</c>).</summary>
public sealed class PlannerFailure : Exception
{
    /// <summary>Creates a failure.</summary>
    public PlannerFailure(string message) : base(message) { }
}

/// <summary>A half-open span of instants.</summary>
public readonly record struct InstantRange(DateTimeOffset Start, DateTimeOffset End)
{
    /// <summary>Length of the span.</summary>
    public TimeSpan Duration => End - Start;
}

/// <summary>Working hours (<c>view_preferences</c> row "planner", column <c>working_hours</c>); weekdays are 1 (Sunday) to 7 (Saturday).</summary>
public sealed class WorkingHours : IEquatable<WorkingHours>
{
    /// <summary>Start minute of the day.</summary>
    public int Start { get; }
    /// <summary>End minute of the day (1440 = end of day).</summary>
    public int End { get; }
    /// <summary>Weekdays worked, Sunday = 1.</summary>
    public IReadOnlySet<int> Weekdays { get; }

    /// <summary>Defaults to 09:00-17:00 Monday to Friday.</summary>
    public WorkingHours(int start = 540, int end = 1020, IEnumerable<int>? weekdays = null)
    {
        Start = start; End = end; Weekdays = (weekdays ?? [2, 3, 4, 5, 6]).ToHashSet();
    }

    /// <summary>The v1 document <c>{version:1,start,end,days}</c>.</summary>
    public JsonObject Document() => new() { ["version"] = 1, ["start"] = Start, ["end"] = End, ["days"] = new JsonArray(Weekdays.Order().Select(d => (JsonNode)d).ToArray()) };

    /// <summary>Reads a strict v1 document; throws <see cref="PlannerFailure"/> otherwise.</summary>
    public static WorkingHours FromDocument(JsonNode? document) => TryRead(document) ?? throw new PlannerFailure("Choose valid working hours and weekdays.");

    static WorkingHours? TryRead(JsonNode? document)
    {
        if (document is not JsonObject row || row.Long("version") != 1) return null;
        var start = row.Double("start"); var end = row.Double("end");
        if (start is not { } s || end is not { } e || !double.IsFinite(s) || !double.IsFinite(e) || Math.Round(s) != s || Math.Round(e) != e || s < 0 || e > 1440 || s >= e) return null;
        if (row["days"] is not JsonArray days || days.Count > 7) return null;
        var set = new List<int>();
        foreach (var d in days)
        {
            if (d is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number || !v.TryGetValue<double>(out var x) || !double.IsFinite(x) || Math.Round(x) != x || x < 1 || x > 7) return null;
            set.Add((int)x);
        }
        return new WorkingHours((int)s, (int)e, set);
    }

    /// <summary>True for a missing (null) preference or a readable v1 document.</summary>
    public static bool Editable(JsonNode? document) => document is null || TryRead(document) is not null;

    /// <summary>This setting merged over an existing document, keeping extension fields written by another client.</summary>
    public JsonObject Replacing(JsonNode? document)
    {
        if (!Editable(document)) throw new PlannerFailure("These working hours are unsupported. Update Taskfold before changing them.");
        _ = FromDocument(Document());
        var fields = document is JsonObject o ? o.Clone() : new JsonObject();
        foreach (var (k, v) in Document()) fields[k] = v?.DeepClone();
        return fields;
    }

    /// <summary>The working window on a civil day in a zone, or null when the day is not worked or the window is empty.</summary>
    public InstantRange? Interval(DateOnly day, TimeZoneInfo zone)
    {
        if (Start < 0 || End > 1440 || Start >= End || !Weekdays.Contains((int)day.DayOfWeek + 1)) return null;
        var bounds = TaskPlanner.DayBounds(day, zone);
        var start = CivilDay.WallTime(day, Start / 60, Start % 60, zone);
        if (start is null) return null;
        var end = End == 1440 ? bounds.End : CivilDay.WallTime(day, End / 60, End % 60, zone, lastFold: true);
        if (end is null || end <= start) return null;
        return new InstantRange(start.Value, end.Value);
    }

    /// <inheritdoc />
    public bool Equals(WorkingHours? other) => other is not null && Start == other.Start && End == other.End && Weekdays.SetEquals(other.Weekdays);
    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as WorkingHours);
    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Start, End, Weekdays.Count);
}

/// <summary>A read-only calendar event shown in the planner (Swift <c>PlannerEvent</c>).</summary>
public sealed record PlannerEvent(string Id, string CalendarId, DateTimeOffset Start, DateTimeOffset End, string Title = "Busy", string Source = "Calendar", bool AllDay = false, string? Color = null)
{
    /// <summary>The span, never ending before it starts.</summary>
    public InstantRange Interval => new(Start, End > Start ? End : Start);
}

/// <summary>A timed task laid out on one day column.</summary>
public sealed class PlannerBlock
{
    /// <summary>The task row.</summary>
    public required JsonObject Task { get; init; }
    /// <summary>Planned start.</summary>
    public DateTimeOffset Start { get; init; }
    /// <summary>Planned end, null when there is no estimate.</summary>
    public DateTimeOffset? End { get; init; }
    /// <summary>Start clipped to the day.</summary>
    public DateTimeOffset ClippedStart { get; init; }
    /// <summary>End clipped to the day.</summary>
    public DateTimeOffset ClippedEnd { get; init; }
    /// <summary>Minutes from the start of the day.</summary>
    public double Minute { get; init; }
    /// <summary>Length in minutes (0 without estimate).</summary>
    public double Length { get; init; }
    /// <summary>Overlap column.</summary>
    public int Lane { get; set; }
    /// <summary>Columns in the overlap cluster.</summary>
    public int LaneCount { get; set; } = 1;
    /// <summary>Task id.</summary>
    public string Id => Task.Id();
    /// <summary>Minimum 30-minute hit target; never becomes an estimate.</summary>
    public double RenderLength => Math.Max(30, Length);
    /// <summary>End of the rendered card.</summary>
    public double RenderEnd => Minute + RenderLength;
}

/// <summary>Working time, busy time and planned work for one day.</summary>
public sealed record PlannerCapacity(int WorkingMinutes, int BusyMinutes, int EstimatedMinutes, int UnknownTasks, bool Incomplete = false)
{
    /// <summary>Working time left after busy time and estimated work.</summary>
    public int AfterKnownWork => WorkingMinutes - BusyMinutes - EstimatedMinutes;
}

/// <summary>Calendar periods count productive work: per planned day, work and displayable rows (Swift <c>CalendarWorkReading</c>).</summary>
public sealed class CalendarWorkReading
{
    /// <summary>Work by planned day.</summary>
    public Dictionary<string, List<JsonObject>> WorkByDay { get; } = new();
    /// <summary>Displayable rows by planned day.</summary>
    public Dictionary<string, List<JsonObject>> RowsByDay { get; } = new();

    /// <summary>Indexes a workload by planned day in <paramref name="timeZone"/>.</summary>
    public CalendarWorkReading(TaskPool work, string timeZone)
    {
        var presentation = work.Presentation.Select(t => t.Id()).ToHashSet();
        foreach (var task in work.Work)
        {
            var day = CivilDay.PlannedDay(task, timeZone);
            if (day.Length == 0) continue;
            if (!WorkByDay.TryGetValue(day, out var w)) WorkByDay[day] = w = new();
            w.Add(task);
            if (presentation.Contains(task.Id())) { if (!RowsByDay.TryGetValue(day, out var r)) RowsByDay[day] = r = new(); r.Add(task); }
        }
    }

    /// <summary>Open tasks planned on a day, excluding ids in the middle of completing.</summary>
    public int Open(string day, IReadOnlySet<string>? excluding = null)
        => WorkByDay.TryGetValue(day, out var l) ? l.Count(t => !TaskRow.Completed(t) && (excluding is null || !excluding.Contains(t.Id()))) : 0;
}

/// <summary>One item of the shared collision map of tasks and read-only events (Swift <c>PlannerTimelineItem</c>).</summary>
public sealed class PlannerTimelineItem
{
    /// <summary>The block when this is a task.</summary>
    public PlannerBlock? Block { get; init; }
    /// <summary>The event when this is an event.</summary>
    public PlannerEvent? Event { get; init; }
    /// <summary>Minutes from the start of the day.</summary>
    public double Minute { get; init; }
    /// <summary>Length in minutes.</summary>
    public double Length { get; init; }
    /// <summary>Overlap column.</summary>
    public int Lane { get; set; }
    /// <summary>Columns in the cluster.</summary>
    public int LaneCount { get; set; } = 1;
    /// <summary><c>task:&lt;id&gt;</c> or <c>calendar:&lt;id&gt;</c>.</summary>
    public string Id => Block is not null ? "task:" + Block.Id : "calendar:" + Event!.Id;
    /// <summary>Minimum 30-minute render length.</summary>
    public double RenderLength => Math.Max(30, Length);
    /// <summary>End of the rendered card.</summary>
    public double RenderEnd => Minute + RenderLength;
    int Order => Block is not null ? 0 : 1;

    /// <summary>Lays tasks and timed events out in columns; clusters share a column count and reuse the lowest free column.</summary>
    public static List<PlannerTimelineItem> Layout(IEnumerable<PlannerBlock> blocks, IEnumerable<PlannerEvent> events, DateOnly day, TimeZoneInfo zone)
    {
        var bounds = TaskPlanner.DayBounds(day, zone);
        var raw = blocks.Select(b => new PlannerTimelineItem { Block = b, Minute = b.Minute, Length = b.Length }).ToList();
        foreach (var e in events)
        {
            if (e.AllDay || e.End <= e.Start || e.Start >= bounds.End || e.End <= bounds.Start) continue;
            var s = e.Start > bounds.Start ? e.Start : bounds.Start; var en = e.End < bounds.End ? e.End : bounds.End;
            raw.Add(new PlannerTimelineItem { Event = e, Minute = (s - bounds.Start).TotalMinutes, Length = (en - s).TotalMinutes });
        }
        var seen = new HashSet<string>();
        raw = raw.Where(i => seen.Add(i.Id)).OrderBy(i => i.Minute).ThenByDescending(i => i.RenderEnd).ThenBy(i => i.Order).ThenBy(i => i.Id, StringComparer.Ordinal).ToList();
        var result = new List<PlannerTimelineItem>(); var cluster = new List<PlannerTimelineItem>(); double clusterEnd = double.NegativeInfinity;
        var occupied = new List<(double End, int Lane)>(); var available = new SortedSet<int>(); int laneCount = 0;
        void Finish()
        {
            foreach (var i in cluster) { i.LaneCount = laneCount; result.Add(i); }
            cluster.Clear(); occupied.Clear(); available.Clear(); laneCount = 0; clusterEnd = double.NegativeInfinity;
        }
        foreach (var item in raw)
        {
            if (item.Minute >= clusterEnd) Finish();
            // Release every ended column, then reuse the lowest index.
            foreach (var o in occupied.Where(o => o.End <= item.Minute).ToList()) { occupied.Remove(o); available.Add(o.Lane); }
            int lane;
            if (available.Count > 0) { lane = available.Min; available.Remove(lane); } else lane = laneCount++;
            occupied.Add((item.RenderEnd, lane));
            item.Lane = lane; cluster.Add(item); clusterEnd = Math.Max(clusterEnd, item.RenderEnd);
        }
        Finish();
        return result;
    }

    /// <summary>Card width in a viewport: dense clusters can scroll, unrelated plans keep full width.</summary>
    public double Width(double viewport, double minimum = 140) => Math.Max(Math.Max(1, viewport) / LaneCount, minimum) - 4;
}

/// <summary>Everything the hourly planner shows for one day (Swift <c>PlannerDayReading</c>).</summary>
public sealed class PlannerDayReading
{
    /// <summary>Timed blocks.</summary>
    public List<PlannerBlock> Blocks { get; }
    /// <summary>Open all-day tasks.</summary>
    public List<JsonObject> AllDay { get; }
    /// <summary>Capacity of the day.</summary>
    public PlannerCapacity Capacity { get; }
    /// <summary>Tasks and events in columns.</summary>
    public List<PlannerTimelineItem> Timeline { get; }
    /// <summary>All-day events overlapping the day.</summary>
    public List<PlannerEvent> AllDayEvents { get; }
    /// <summary>Timed events overlapping the day.</summary>
    public List<PlannerEvent> TimedEvents { get; }
    /// <summary>Hourly ticks (23, 24 or 25 on a DST day).</summary>
    public List<DateTimeOffset> Ticks { get; }
    /// <summary>Index of the hour the grid scrolls to first.</summary>
    public int InitialHourIndex { get; }
    /// <summary>Largest column count.</summary>
    public int LaneCount { get; }

    /// <summary>Builds the reading.</summary>
    public PlannerDayReading(TaskPool work, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone, bool includeTimeline = true)
    {
        Blocks = TaskPlanner.Blocks(work.Presentation, day, zone);
        AllDay = TaskPlanner.AllDay(work.Presentation, day, zone);
        Capacity = TaskPlanner.Capacity(work.Work, events, day, hours, zone, work);
        Timeline = includeTimeline ? PlannerTimelineItem.Layout(Blocks, events, day, zone) : [];
        LaneCount = Timeline.Select(t => t.LaneCount).DefaultIfEmpty(1).Max();
        var bounds = TaskPlanner.DayBounds(day, zone);
        AllDayEvents = events.Where(e => e.AllDay && e.Start < bounds.End && e.End > bounds.Start).OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        TimedEvents = events.Where(e => !e.AllDay && e.Start < bounds.End && e.End > bounds.Start).OrderBy(e => e.Start).ToList();
        Ticks = TaskPlanner.Slots(day, 60, zone);
        var first = Blocks.Count > 0 ? CivilDay.Wall(Blocks[0].ClippedStart, zone).Hour : 9;
        var initialHour = Math.Max(0, Math.Min(9, first) - 1);
        var index = Ticks.FindIndex(t => CivilDay.Wall(t, zone).Hour == initialHour);
        InitialHourIndex = index < 0 ? 0 : index;
    }
}

/// <summary>Capacity and overdue figures for a bounded forecast (Swift <c>PlannerCapacityWindowReading</c>).</summary>
public sealed class PlannerCapacityWindowReading
{
    /// <summary>Capacity plus the count of open overdue tasks not planned on the day.</summary>
    public sealed record Summary(PlannerCapacity Capacity, int Overdue);

    sealed record Entry(string Id, DateTimeOffset? Start, int? Minutes, string Day, bool AllDay, bool OverdueEligible);
    sealed record Segment(string Id, double Minute, double Length, bool Known) { public double RenderEnd => Minute + Math.Max(30, Length); }

    readonly TimeZoneInfo _zone; readonly List<Entry> _entries;

    /// <summary>Resolves timing once for the open tasks of <paramref name="work"/>.</summary>
    public PlannerCapacityWindowReading(TaskPool work, TimeZoneInfo zone)
    {
        _zone = zone;
        _entries = work.Work.Where(t => !TaskRow.Completed(t)).Select(task =>
        {
            var allDay = task.StrOr("due_time").Length == 0;
            var day = CivilDay.PlannedDay(task, zone.Id);
            return new Entry(task.Id(), allDay ? null : CivilDay.TaskStart(task, zone), TaskRow.Duration(task), day, allDay,
                ViewRows.MayComplete(task) && task.StrOr("due_date").Length > 0 && CivilDay.Parse(day) is not null);
        }).ToList();
    }

    /// <summary>Summary of a day.</summary>
    public Summary SummaryOn(DateOnly day, WorkingHours? hours, IReadOnlyList<PlannerEvent> events)
    {
        var key = Wire.Day(day); var bounds = TaskPlanner.DayBounds(day, _zone);
        var segments = new List<Segment>(); var planned = new HashSet<string>(); int looseMinutes = 0, looseUnknown = 0;
        foreach (var entry in _entries)
        {
            if (entry.AllDay && entry.Day == key)
            {
                planned.Add(entry.Id);
                if (entry.Minutes is { } m) looseMinutes += m; else looseUnknown++;
            }
            if (entry.Start is not { } start) continue;
            DateTimeOffset? end = entry.Minutes is { } mins ? start.AddMinutes(mins) : null;
            if (end is { } e) { if (!(start < bounds.End && e > bounds.Start)) continue; }
            else if (!(start >= bounds.Start && start < bounds.End)) continue;
            var cs = start > bounds.Start ? start : bounds.Start; var ce = (end ?? start) < bounds.End ? (end ?? start) : bounds.End;
            segments.Add(new Segment(entry.Id, (cs - bounds.Start).TotalMinutes, Math.Max(0, (ce - cs).TotalMinutes), end is not null));
            planned.Add(entry.Id);
        }
        segments = segments.OrderBy(s => s.Minute).ThenByDescending(s => s.RenderEnd).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
        var window = hours?.Interval(day, _zone);
        double estimated = 0; foreach (var s in segments.Where(s => s.Known)) estimated += s.Length;
        var capacity = new PlannerCapacity((int)(window is { } w ? w.Duration.TotalSeconds / 60 : 0),
            window is { } w2 ? TaskPlanner.UnionMinutes(events.Select(e => e.Interval), w2) : 0,
            (int)Math.Round(estimated, MidpointRounding.AwayFromZero) + looseMinutes, segments.Count(s => !s.Known) + looseUnknown);
        var overdue = _entries.Count(e => e.OverdueEligible && !planned.Contains(e.Id) && string.CompareOrdinal(e.Day, key) < 0);
        return new Summary(capacity, overdue);
    }
}

/// <summary>Planned-time maths shared by the planner, calendar and lists (Swift <c>TaskPlanner</c>).</summary>
public static class TaskPlanner
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>First and last instants of a civil day in a zone (23, 24 or 25 hours; a midnight gap starts at the first valid minute).</summary>
    public static InstantRange DayBounds(DateOnly day, TimeZoneInfo zone)
    {
        var start = CivilDay.WallTime(day, 0, 0, zone) ?? new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(day.ToDateTime(TimeOnly.MinValue)));
        var next = day.AddDays(1);
        var end = CivilDay.WallTime(next, 0, 0, zone) ?? start.AddHours(24);
        return new InstantRange(start, end);
    }

    /// <summary>Civil day key of an instant in a zone.</summary>
    public static string DayKey(DateTimeOffset instant, TimeZoneInfo zone) => CivilDay.DayKey(instant, zone);

    /// <summary>Planned day of a task as seen in a zone.</summary>
    public static string PlannedDay(JsonObject task, TimeZoneInfo zone) => CivilDay.PlannedDay(task, zone.Id);

    /// <summary>Clock shown for a task in the viewer's zone: the converted wall time of a fixed task, else the first five characters of due_time.</summary>
    public static string ClockValue(JsonObject task, TimeZoneInfo zone)
    {
        if (task.StrOr("time_zone").Length > 0 && CivilDay.TaskStart(task, zone) is { } start)
        {
            var w = CivilDay.Wall(start, zone);
            return w.ToString("HH:mm", Inv);
        }
        var due = task.StrOr("due_time");
        return due.Length > 5 ? due[..5] : due;
    }

    /// <summary>Zone label such as <c>GMT+2</c> for a fixed task; empty for floating tasks. (Foundation also yields names such as EDT for some zones.)</summary>
    public static string ZoneLabel(JsonObject task, TimeZoneInfo zone)
    {
        if (task.StrOr("time_zone").Length == 0 || CivilDay.TaskStart(task, zone) is not { } start) return "";
        var offset = zone.GetUtcOffset(start);
        var sign = offset < TimeSpan.Zero ? "-" : "+"; offset = offset.Duration();
        return "GMT" + sign + offset.Hours.ToString(Inv) + (offset.Minutes != 0 ? ":" + offset.Minutes.ToString("00", Inv) : "");
    }

    /// <summary>Instants from the start of the day every <paramref name="minutes"/> (92 or 100 quarter-hour slots on DST days).</summary>
    public static List<DateTimeOffset> Slots(DateOnly day, int minutes, TimeZoneInfo zone)
    {
        var result = new List<DateTimeOffset>();
        if (minutes <= 0) return result;
        var b = DayBounds(day, zone);
        for (var t = b.Start; t < b.End; t = t.AddMinutes(minutes)) result.Add(t);
        return result;
    }

    /// <summary>Slots every 15 minutes.</summary>
    public static List<DateTimeOffset> Slots(DateOnly day, TimeZoneInfo zone) => Slots(day, 15, zone);

    /// <summary>
    /// Timed tasks on a day with overlap columns. Completed work is excluded unless <paramref name="includeCompleted"/>
    /// (then only tasks with a duration). Carry-over from the previous day is clipped at midnight.
    /// </summary>
    public static List<PlannerBlock> Blocks(IEnumerable<JsonObject> tasks, DateOnly day, TimeZoneInfo zone, bool includeCompleted = false)
    {
        var bounds = DayBounds(day, zone);
        var raw = new List<PlannerBlock>();
        foreach (var task in tasks)
        {
            if (!includeCompleted && TaskRow.Completed(task)) continue;
            if (includeCompleted && TaskRow.Completed(task) && TaskRow.Duration(task) is null) continue;
            if (CivilDay.TaskStart(task, zone) is not { } start) continue;
            DateTimeOffset? end = TaskRow.Duration(task) is { } d ? start.AddMinutes(d) : null;
            if (end is { } e) { if (!(start < bounds.End && e > bounds.Start)) continue; }
            else if (!(start >= bounds.Start && start < bounds.End)) continue;
            var cs = start > bounds.Start ? start : bounds.Start; var ce = (end ?? start) < bounds.End ? (end ?? start) : bounds.End;
            raw.Add(new PlannerBlock { Task = task, Start = start, End = end, ClippedStart = cs, ClippedEnd = ce, Minute = (cs - bounds.Start).TotalMinutes, Length = Math.Max(0, (ce - cs).TotalMinutes) });
        }
        raw = raw.OrderBy(b => b.Minute).ThenByDescending(b => b.RenderEnd).ThenBy(b => b.Id, StringComparer.Ordinal).ToList();
        var result = new List<PlannerBlock>(); var cluster = new List<PlannerBlock>(); var laneEnds = new List<double>(); double clusterEnd = double.NegativeInfinity;
        void Finish() { foreach (var b in cluster) { b.LaneCount = laneEnds.Count; result.Add(b); } cluster.Clear(); laneEnds.Clear(); clusterEnd = double.NegativeInfinity; }
        foreach (var block in raw)
        {
            if (block.Minute >= clusterEnd) Finish();
            var lane = laneEnds.FindIndex(e => e <= block.Minute);
            if (lane < 0) { lane = laneEnds.Count; laneEnds.Add(block.RenderEnd); } else laneEnds[lane] = block.RenderEnd;
            block.Lane = lane; cluster.Add(block); clusterEnd = Math.Max(clusterEnd, block.RenderEnd);
        }
        Finish();
        return result;
    }

    /// <summary>Open tasks planned on the day with no clock time.</summary>
    public static List<JsonObject> AllDay(IEnumerable<JsonObject> tasks, DateOnly day, TimeZoneInfo zone)
    {
        var key = Wire.Day(day);
        return tasks.Where(t => !TaskRow.Completed(t) && t.StrOr("due_time").Length == 0 && PlannedDay(t, zone) == key).ToList();
    }

    /// <summary>Minutes covered by the union of intervals clipped to a window, rounded.</summary>
    public static int UnionMinutes(IEnumerable<InstantRange> intervals, InstantRange window)
    {
        var sorted = intervals.Select(i => (Start: i.Start > window.Start ? i.Start : window.Start, End: i.End < window.End ? i.End : window.End)).Where(i => i.End > i.Start).OrderBy(i => i.Start).ToList();
        double minutes = 0; DateTimeOffset? start = null, end = null;
        foreach (var i in sorted)
        {
            if (end is { } oldEnd && i.Start <= oldEnd) end = oldEnd > i.End ? oldEnd : i.End;
            else { if (start is { } os && end is { } oe) minutes += (oe - os).TotalSeconds; start = i.Start; end = i.End; }
        }
        if (start is { } s && end is { } e) minutes += (e - s).TotalSeconds;
        return (int)Math.Round(minutes / 60, MidpointRounding.AwayFromZero);
    }

    /// <summary>Working, busy and estimated minutes of a day. <paramref name="reading"/> supplies the workload (otherwise every row is work).</summary>
    public static PlannerCapacity Capacity(IEnumerable<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone, TaskPool? reading = null)
    {
        var actionable = (reading is null ? tasks : reading.Work).ToList();
        var blocks = Blocks(actionable, day, zone); var loose = AllDay(actionable, day, zone);
        var window = hours?.Interval(day, zone);
        double known = blocks.Where(b => b.End is not null).Sum(b => b.Length);
        return new PlannerCapacity((int)(window is { } w ? w.Duration.TotalSeconds / 60 : 0), window is { } w2 ? UnionMinutes(events.Select(e => e.Interval), w2) : 0,
            (int)Math.Round(known, MidpointRounding.AwayFromZero) + loose.Select(TaskRow.Duration).Where(d => d.HasValue).Sum(d => d!.Value),
            blocks.Count(b => b.End is null) + loose.Count(t => TaskRow.Duration(t) is null));
    }

    /// <summary>Titles of tasks and events that overlap a proposed slot (a point task conflicts when inside the other span).</summary>
    public static List<string> Conflicts(JsonObject task, DateTimeOffset start, int? minutes, IEnumerable<JsonObject> tasks, IEnumerable<PlannerEvent> events, TimeZoneInfo zone)
    {
        if (!ViewRows.MayComplete(task)) return [];
        DateTimeOffset? end = minutes is { } m ? start.AddMinutes(m) : null;
        bool Overlaps(DateTimeOffset otherStart, DateTimeOffset? otherEnd) => (end, otherEnd) switch
        {
            ({ } e, { } oe) => start < oe && e > otherStart,
            (null, { } oe) => start >= otherStart && start < oe,
            ({ } e, null) => otherStart >= start && otherStart < e,
            _ => start == otherStart,
        };
        var names = new List<string>();
        foreach (var other in tasks.Where(t => ViewRows.MayComplete(t) && !TaskRow.Completed(t) && t.Id() != task.Id()))
        {
            if (CivilDay.TaskStart(other, zone) is not { } os) continue;
            if (Overlaps(os, TaskRow.Duration(other) is { } d ? os.AddMinutes(d) : null)) names.Add(TaskRow.Title(other));
        }
        names.AddRange(events.Where(e => Overlaps(e.Start, e.End)).Select(e => e.Title));
        return names;
    }

    /// <summary>
    /// Fields that schedule a task at an instant (and optionally an estimate). With a time zone (given or already on the task) the task is fixed
    /// and <c>scheduled_at</c> is stored; otherwise a floating clock time that occurs twice that day is refused.
    /// </summary>
    public static JsonObject Fields(JsonObject task, DateTimeOffset start, int? minutes, string? timeZone, TimeZoneInfo viewer)
    {
        if (minutes is { } mm && (mm < 1 || mm > 10080)) throw new PlannerFailure("Choose an estimate between 1 minute and 7 days.");
        var source = viewer; var zone = timeZone ?? task.StrOr("time_zone");
        if (zone.Length > 0) source = CivilDay.Zone(zone) ?? throw new PlannerFailure("Choose a valid time zone.");
        var wall = CivilDay.Wall(start, source);
        if (zone.Length == 0)
        {
            var first = CivilDay.WallTime(DateOnly.FromDateTime(wall), wall.Hour, wall.Minute, source);
            if (first is { } f && Math.Abs((f - start).TotalSeconds) >= 60)
                throw new PlannerFailure("This clock time occurs twice. Choose Fixed time in Schedule to keep this exact occurrence.");
        }
        var fields = new JsonObject
        {
            ["due_date"] = CivilDay.DayKey(start, source), ["due_time"] = wall.ToString("HH:mm", Inv),
            ["time_zone"] = zone.Length == 0 ? null : zone, ["scheduled_at"] = zone.Length == 0 ? null : Wire.Instant(start),
        };
        if (minutes is { } m) fields["duration_minutes"] = m;
        return fields;
    }

    /// <summary>Overload without time zone or estimate.</summary>
    public static JsonObject Fields(JsonObject task, DateTimeOffset start, TimeZoneInfo viewer) => Fields(task, start, null, null, viewer);

    /// <summary>First instant matching a wall clock on a day: a skipped time moves forward by the gap (Foundation's preserving-smaller-components policy).</summary>
    static DateTimeOffset? WallInstant(DateOnly day, int hour, int minute, TimeZoneInfo zone, bool last)
    {
        var local = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            var lo = local; while (zone.IsInvalidTime(lo)) lo = lo.AddMinutes(-1);
            var hi = local; while (zone.IsInvalidTime(hi)) hi = hi.AddMinutes(1);
            local = local.Add(hi - lo - TimeSpan.FromMinutes(1));
            if (zone.IsInvalidTime(local)) local = hi;
        }
        if (zone.IsAmbiguousTime(local))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(local);
            return new DateTimeOffset(local, last ? offsets.Min() : offsets.Max());
        }
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>
    /// Fields for dropping a task on a day: a floating task keeps its clock (repairing a skipped spring time), a fixed task keeps the visible
    /// local clock and stores its source zone. Unchanged values are omitted.
    /// </summary>
    public static JsonObject DayFields(JsonObject task, string day, TimeZoneInfo viewer)
    {
        if (CivilDay.Parse(day) is not { } date) return new JsonObject();
        if (task.StrOr("time_zone").Length == 0 || CivilDay.TaskStart(task, viewer) is not { } old)
        {
            var result = new JsonObject();
            if (task.StrOr("due_date") != day) result["due_date"] = day;
            var clock = task.StrOr("due_time").Split(':', StringSplitOptions.RemoveEmptyEntries).Select(p => int.TryParse(p, NumberStyles.AllowLeadingSign, Inv, out var n) ? (int?)n : null).Where(n => n.HasValue).Select(n => n!.Value).ToList();
            if (clock.Count >= 2 && clock[0] is >= 0 and <= 23 && clock[1] is >= 0 and <= 59 && WallInstant(date, clock[0], clock[1], viewer, false) is { } adjusted)
            {
                var w = CivilDay.Wall(adjusted, viewer);
                if (w.Hour != clock[0] || w.Minute != clock[1]) result["due_time"] = w.ToString("HH:mm", Inv);
            }
            return result;
        }
        var time = CivilDay.Wall(old, viewer);
        var first = WallInstant(date, time.Hour, time.Minute, viewer, false);
        var lastFold = WallInstant(date, time.Hour, time.Minute, viewer, true);
        if (first is null) return new JsonObject();
        var selected = lastFold is { } l && viewer.GetUtcOffset(l) == viewer.GetUtcOffset(old) ? l : first.Value;
        JsonObject fields;
        try { fields = Fields(task, selected, null, null, viewer); } catch (PlannerFailure) { return new JsonObject(); }
        var filtered = new JsonObject();
        foreach (var (k, v) in fields) if (!Rec.Same(task[k], v)) filtered[k] = v?.DeepClone();
        return filtered;
    }

    /// <summary>Notification "Move to tomorrow": the receiving device's next calendar day.</summary>
    public static JsonObject TomorrowFields(JsonObject task, DateTimeOffset now, TimeZoneInfo viewer)
        => DayFields(task, Wire.Day(CivilDay.DayOf(now, viewer).AddDays(1)), viewer);

    /// <summary>An estimate changed by a delta, clamped to 1..10080; null when the task has no estimate.</summary>
    public static int? ResizedMinutes(JsonObject task, int delta) => TaskRow.Duration(task) is { } old ? Math.Min(10080, Math.Max(1, old + delta)) : null;
}

/// <summary>A deadline is a Gregorian calendar date, separate from every planned-time field (Swift <c>TaskDeadlines</c>).</summary>
public static partial class TaskDeadlines
{
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DayShape();

    /// <summary>The <c>deadline_date</c> field for a day (null clears it); throws for text that is not a real date.</summary>
    public static JsonObject Fields(string? day)
    {
        if (day is null) return new JsonObject { ["deadline_date"] = null };
        if (!DayShape().IsMatch(day) || int.Parse(day[..4], Inv) <= 0 || Wire.ParseDay(day) is not { } d || Wire.Day(d) != day) throw new PlannerFailure("Choose a valid deadline date.");
        return new JsonObject { ["deadline_date"] = day };
    }

    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>One PATCH per distinct task (by id) whose deadline would change, sorted by id.</summary>
    public static List<Mutation> Changes(IEnumerable<JsonObject> tasks, string? day)
    {
        var fields = Fields(day); var seen = new HashSet<string>(); var result = new List<Mutation>();
        foreach (var task in tasks.OrderBy(t => t.Id(), StringComparer.Ordinal))
        {
            if (task.Id().Length == 0 || !seen.Add(task.Id()) || Rec.Same(task["deadline_date"], fields["deadline_date"])) continue;
            result.Add(new Mutation { Table = "tasks", RecordId = task.Id(), Method = Mutation.Patch, Fields = fields.Clone(), Baseline = new JsonObject { ["deadline_date"] = task["deadline_date"]?.DeepClone() } });
        }
        return result;
    }
}

/// <summary>Values authored by the bulk deadline/estimate picker, before review (Swift <c>BulkPlanningField</c>).</summary>
public static class BulkPlanning
{
    /// <summary>Fields for the bulk deadline editor.</summary>
    public static JsonObject DeadlineFields(string? day, bool clearing)
    {
        if (!clearing && day is null) throw new PlannerFailure("Choose a deadline date.");
        return TaskDeadlines.Fields(clearing ? null : day);
    }

    /// <summary>Fields for the bulk estimate editor: ASCII digits only, 1..10080.</summary>
    public static JsonObject EstimateFields(string minutes, bool clearing)
    {
        if (clearing) return new JsonObject { ["duration_minutes"] = null };
        var text = minutes.Trim();
        if (text.Length == 0 || !text.All(c => c is >= '0' and <= '9') || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var v) || v is < 1 or > 10080)
            throw new PlannerFailure("Choose an estimate between 1 minute and 7 days (10,080 minutes).");
        return new JsonObject { ["duration_minutes"] = v };
    }
}

/// <summary>One immutable planning read per row render (Swift <c>TaskRowPlanningRead</c>).</summary>
public sealed record TaskRowPlanningRead(DateOnly? Day, string Clock, string Zone, bool Overdue, bool DueToday, bool ShowsDate, DateOnly? Deadline, bool DeadlineOverdue)
{
    /// <summary>Reads a task's displayed day, clock, zone and overdue state for <paramref name="now"/> in <paramref name="zone"/>.</summary>
    public static TaskRowPlanningRead Of(JsonObject task, TimeZoneInfo zone, DateTimeOffset now, bool compactDate = false)
    {
        var start = task.StrOr("time_zone").Length == 0 ? null : CivilDay.TaskStart(task, zone);
        var due = task.StrOr("due_date"); var planned = start is { } s ? CivilDay.DayKey(s, zone) : (due.Length > 10 ? due[..10] : due);
        var day = CivilDay.Parse(planned);
        string clock, label = "";
        if (start is { } st) { clock = CivilDay.Wall(st, zone).ToString("HH:mm", CultureInfo.InvariantCulture); label = TaskPlanner.ZoneLabel(task, zone); }
        else { var t = task.StrOr("due_time"); clock = t.Length > 5 ? t[..5] : t; }
        var today = CivilDay.DayOf(now, zone);
        var overdue = ViewRows.MayComplete(task) && !TaskRow.Completed(task) && day is { } d && d < today;
        var dueToday = planned == Wire.Day(today);
        var showsDate = day is not null && (!compactDate || overdue || task.StrOr("due_time").Length > 0 || task.Bool("is_recurring"));
        var deadline = CivilDay.Parse(task.StrOr("deadline_date"));
        return new TaskRowPlanningRead(day, clock, label, overdue, dueToday, showsDate, deadline, !TaskRow.Completed(task) && deadline is { } dl && dl < today);
    }
}
