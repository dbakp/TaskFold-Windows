using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>
/// Day grid, capacity, conflicts and schedule fields (Swift <c>TaskPlanner</c>). A Swift <c>Calendar</c> is a
/// <see cref="TimeZoneInfo"/> here; a start-of-day <c>Date</c> is a <see cref="DateOnly"/>.
/// </summary>
public static class TaskPlanner
{
    /// <summary><c>yyyy-MM-dd</c> of a civil day.</summary>
    public static string DayKey(DateOnly day) => Civil.Key(day);

    /// <summary>The civil day key of an instant in a zone.</summary>
    public static string DayKey(DateTimeOffset instant, TimeZoneInfo zone) => Civil.Key(Civil.Today(instant, zone));

    /// <summary>
    /// The day a task shows on: a fixed-time task (with <c>time_zone</c>) follows its instant into <paramref name="zone"/>,
    /// everything else the first ten characters of <c>due_date</c> (possibly empty or malformed).
    /// </summary>
    public static string PlannedDay(JsonObject task, TimeZoneInfo zone)
        => PlannedDay(task, zone, t => TaskPlanning.Start(t, zone));

    /// <summary><see cref="PlannedDay(JsonObject, TimeZoneInfo)"/> with a caller-supplied start resolver.</summary>
    public static string PlannedDay(JsonObject task, TimeZoneInfo zone, Func<JsonObject, DateTimeOffset?> resolveStart)
    {
        if (task.StrOr("time_zone").Length == 0 || resolveStart(task) is not { } instant) return Prefix10(task.StrOr("due_date"));
        return Civil.Key(Civil.Today(instant, zone));
    }

    /// <summary>The planned day as a civil day, or null when empty or malformed.</summary>
    public static DateOnly? DayDate(JsonObject task, TimeZoneInfo zone) => Civil.Parse(PlannedDay(task, zone));

    /// <summary>HH:mm shown for the task: a fixed-time task is converted to the display zone, others show their stored clock.</summary>
    public static string ClockValue(JsonObject task, TimeZoneInfo zone)
    {
        if (task.StrOr("time_zone").Length == 0 || TaskPlanning.Start(task, zone) is not { } start) return Prefix(task.StrOr("due_time"), 5);
        var c = PlannerClock.Clock(start, zone);
        return $"{c.Hour:00}:{c.Minute:00}";
    }

    /// <summary>Zone label of a fixed-time task in the display zone ("GMT+1" style), empty otherwise.</summary>
    public static string ZoneLabel(JsonObject task, TimeZoneInfo zone)
    {
        if (task.StrOr("time_zone").Length == 0 || TaskPlanning.Start(task, zone) is not { } start) return "";
        return PlannerClock.Abbreviation(zone, start);
    }

    /// <summary>Grid instants from the start of the day every <paramref name="minutes"/> of elapsed time (92 on a 23 hour day at 15 minutes).</summary>
    public static List<DateTimeOffset> Slots(DateOnly day, int minutes, TimeZoneInfo zone)
    {
        var result = new List<DateTimeOffset>();
        if (minutes <= 0) return result;
        var bounds = PlannerClock.Bounds(day, zone);
        for (var t = bounds.Start; t < bounds.End; t = t.AddSeconds(minutes * 60.0)) result.Add(t);
        return result;
    }

    /// <summary>Quarter-hour grid (the Swift default).</summary>
    public static List<DateTimeOffset> Slots(DateOnly day, TimeZoneInfo zone) => Slots(day, 15, zone);

    /// <summary>
    /// Timed tasks placed on a day with their collision lanes. <paramref name="includeCompleted"/> keeps finished tasks that have a duration.
    /// Tasks without a duration are points: they appear only on their own day and are never given an end.
    /// </summary>
    public static List<PlannerBlock> Blocks(IEnumerable<JsonObject> tasks, DateOnly day, TimeZoneInfo zone, bool includeCompleted = false)
    {
        var bounds = PlannerClock.Bounds(day, zone);
        var raw = new List<PlannerBlock>();
        foreach (var task in tasks)
        {
            var completed = Row.Completed(task);
            if (!(includeCompleted || !completed)) continue;
            if (includeCompleted && completed && Row.DurationMinutes(task) is null) continue;
            if (TaskPlanning.Start(task, zone) is not { } start) continue;
            DateTimeOffset? end = Row.DurationMinutes(task) is { } d ? start.AddSeconds(d * 60.0) : null;
            if (end is { } e) { if (!(start < bounds.End && e > bounds.Start)) continue; }
            else if (!(start >= bounds.Start && start < bounds.End)) continue;
            var clippedStart = PlannerClock.Max(start, bounds.Start); var clippedEnd = PlannerClock.Min(end ?? start, bounds.End);
            raw.Add(new PlannerBlock
            {
                Task = task, Start = start, End = end, ClippedStart = clippedStart, ClippedEnd = clippedEnd,
                Minute = (clippedStart - bounds.Start).TotalSeconds / 60, Length = Math.Max(0, (clippedEnd - clippedStart).TotalSeconds / 60),
            });
        }
        raw.Sort((a, b) => a.Minute != b.Minute ? a.Minute.CompareTo(b.Minute)
            : a.RenderEnd != b.RenderEnd ? b.RenderEnd.CompareTo(a.RenderEnd) : string.CompareOrdinal(a.Id, b.Id));
        var result = new List<PlannerBlock>(); var cluster = new List<PlannerBlock>(); var laneEnds = new List<double>();
        var clusterEnd = double.NegativeInfinity;
        void Finish()
        {
            foreach (var block in cluster) { block.LaneCount = laneEnds.Count; result.Add(block); }
            cluster = new(); laneEnds = new(); clusterEnd = double.NegativeInfinity;
        }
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

    /// <summary>Open untimed tasks planned for the day.</summary>
    public static List<JsonObject> AllDay(IEnumerable<JsonObject> tasks, DateOnly day, TimeZoneInfo zone)
    {
        var key = DayKey(day);
        return tasks.Where(t => !Row.Completed(t) && t.StrOr("due_time").Length == 0 && PlannedDay(t, zone) == key).ToList();
    }

    /// <summary>Minutes covered by the union of the intervals clipped to the window, rounded to the nearest minute.</summary>
    public static int UnionMinutes(IEnumerable<PlanInterval> intervals, PlanInterval window)
    {
        var sorted = new List<PlanInterval>();
        foreach (var i in intervals)
        {
            var start = PlannerClock.Max(i.Start, window.Start); var end = PlannerClock.Min(i.End, window.End);
            if (end > start) sorted.Add(new PlanInterval(start, end));
        }
        sorted = sorted.OrderBy(i => i.Start).ToList();
        double minutes = 0; DateTimeOffset? start0 = null, end0 = null;
        foreach (var interval in sorted)
        {
            if (end0 is { } oldEnd && interval.Start <= oldEnd) end0 = PlannerClock.Max(oldEnd, interval.End);
            else
            {
                if (start0 is { } oldStart && end0 is { } e) minutes += (e - oldStart).TotalSeconds;
                start0 = interval.Start; end0 = interval.End;
            }
        }
        if (start0 is { } s && end0 is { } en) minutes += (en - s).TotalSeconds;
        return (int)Math.Round(minutes / 60, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// Working, busy and estimated minutes plus the tasks without an estimate. The rows are read as productive work first
    /// (headings and duplicate identities never count); pass <paramref name="reading"/> to reuse an existing reading.
    /// </summary>
    public static PlannerCapacity Capacity(IEnumerable<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone, PlannerProductiveWork? reading = null)
    {
        reading ??= new PlannerProductiveWork(tasks);
        var actionable = reading.Work;
        var blocks = Blocks(actionable, day, zone); var loose = AllDay(actionable, day, zone);
        var window = hours?.Interval(day, zone);
        return new PlannerCapacity(
            (int)((window?.Duration ?? 0) / 60),
            window is { } w ? UnionMinutes(events.Select(e => e.Interval), w) : 0,
            (int)Math.Round(blocks.Where(b => b.End is not null).Aggregate(0.0, (a, b) => a + b.Length), MidpointRounding.AwayFromZero)
                + loose.Select(Row.DurationMinutes).Where(m => m is not null).Sum(m => m!.Value),
            blocks.Count(b => b.End is null) + loose.Count(t => Row.DurationMinutes(t) is null),
            reading.Incomplete);
    }

    /// <summary>Titles of the open tasks and events that overlap a proposed start (and estimate).</summary>
    public static List<string> Conflicts(JsonObject task, DateTimeOffset start, int? minutes, IEnumerable<JsonObject> tasks, IEnumerable<PlannerEvent> events, TimeZoneInfo zone)
    {
        if (!Row.MayComplete(task)) return new();
        DateTimeOffset? end = minutes is { } m ? start.AddSeconds(m * 60.0) : null;
        bool Overlaps(DateTimeOffset otherStart, DateTimeOffset otherEnd)
            => end is { } e ? start < otherEnd && e > otherStart : start >= otherStart && start < otherEnd;
        bool OverlapsPoint(DateTimeOffset otherStart, DateTimeOffset? otherEnd)
        {
            if (otherEnd is { } oe) return Overlaps(otherStart, oe);
            return end is { } e ? otherStart >= start && otherStart < e : start == otherStart;
        }
        var names = new List<string>();
        foreach (var other in tasks)
        {
            if (!(Row.MayComplete(other) && !Row.Completed(other) && other.Id() != task.Id())) continue;
            if (TaskPlanning.Start(other, zone) is not { } otherStart) continue;
            DateTimeOffset? otherEnd = Row.DurationMinutes(other) is { } d ? otherStart.AddSeconds(d * 60.0) : null;
            if (OverlapsPoint(otherStart, otherEnd)) names.Add(Row.Title(other));
        }
        foreach (var e in events) if (Overlaps(e.Start, e.End)) names.Add(e.Title);
        return names;
    }

    /// <summary>
    /// The schedule columns for a start instant (<c>due_date</c>, <c>due_time</c>, <c>time_zone</c>, <c>scheduled_at</c>, optional
    /// <c>duration_minutes</c>). A floating plan refuses the second occurrence of a repeated clock minute: choose a fixed time instead.
    /// </summary>
    public static JsonObject Fields(JsonObject task, DateTimeOffset start, TimeZoneInfo zone, int? minutes = null, string? timeZone = null)
        => TryFields(task, start, zone, minutes, timeZone, out var fields, out var error) ? fields! : throw new PlannerFailure(error!);

    /// <summary>Non-throwing form of <see cref="Fields"/>.</summary>
    public static bool TryFields(JsonObject task, DateTimeOffset start, TimeZoneInfo zone, int? minutes, string? timeZone, out JsonObject? fields, out string? error)
    {
        fields = null; error = null;
        if (minutes is { } m && !(m >= 1 && m <= 10080)) { error = "Choose an estimate between 1 minute and 7 days."; return false; }
        var source = zone;
        var zoneId = timeZone ?? task.StrOr("time_zone");
        if (zoneId.Length > 0)
        {
            if (Civil.Zone(zoneId) is not { } z) { error = "Choose a valid time zone."; return false; }
            source = z;
        }
        var local = TimeZoneInfo.ConvertTime(start, source);
        var localDay = DateOnly.FromDateTime(local.DateTime);
        if (zoneId.Length == 0 && Civil.WallTime(localDay, local.Hour, local.Minute, source) is { } first && Math.Abs((first - start).TotalSeconds) >= 60)
        {
            error = "This clock time occurs twice. Choose Fixed time in Schedule to keep this exact occurrence.";
            return false;
        }
        var result = new JsonObject
        {
            ["due_date"] = Civil.Key(localDay),
            ["due_time"] = $"{local.Hour:00}:{local.Minute:00}",
            ["time_zone"] = zoneId.Length == 0 ? null : zoneId,
            ["scheduled_at"] = zoneId.Length == 0 ? null : Civil.Stamp(start),
        };
        if (minutes is { } mm) result["duration_minutes"] = Row.Num(mm);
        fields = result;
        return true;
    }

    /// <summary>
    /// A date drop preserves the visible local clock, while storing a fixed task in its source zone. A clock time that does
    /// not exist on the target day moves forward by the gap (02:30 becomes 03:30). Returns only the changed columns.
    /// </summary>
    public static JsonObject DayFields(JsonObject task, string day, TimeZoneInfo zone)
    {
        if (Civil.Parse(day) is not { } date) return new JsonObject();
        if (task.StrOr("time_zone").Length == 0 || TaskPlanning.Start(task, zone) is not { } old)
        {
            var result = new JsonObject();
            if (task.StrOr("due_date") != day) result["due_date"] = day;
            var clock = ParseInts(task.StrOr("due_time"));
            if (clock.Count >= 2 && clock[0] is >= 0 and <= 23 && clock[1] is >= 0 and <= 59)
            {
                var adjusted = PlannerClock.WallPreserving(date, clock[0], clock[1], zone, lastFold: false);
                var time = PlannerClock.Clock(adjusted, zone);
                if (time.Hour != clock[0] || time.Minute != clock[1]) result["due_time"] = $"{time.Hour:00}:{time.Minute:00}";
            }
            return result;
        }
        var parts = PlannerClock.Clock(old, zone);
        var firstInstant = PlannerClock.WallPreserving(date, parts.Hour, parts.Minute, zone, lastFold: false);
        var lastInstant = PlannerClock.WallPreserving(date, parts.Hour, parts.Minute, zone, lastFold: true);
        var selected = lastInstant.Offset == zone.GetUtcOffset(old) ? lastInstant : firstInstant;
        if (!TryFields(task, selected, zone, null, null, out var fields, out _)) return new JsonObject();
        var changed = new JsonObject();
        foreach (var (key, value) in fields!)
            if (!Row.Eq(task.TryGetPropertyValue(key, out var existing) ? existing : null, value)) changed[key] = value?.DeepClone();
        return changed;
    }

    /// <summary>Notification "Move to tomorrow": the receiving device's next civil day, including undated tasks.</summary>
    public static JsonObject TomorrowFields(JsonObject task, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (Civil.AddDays(Civil.Today(now, zone), 1) is not { } tomorrow) return new JsonObject();
        return DayFields(task, Civil.Key(tomorrow), zone);
    }

    /// <summary>The estimate after resizing by a delta, clamped to 1..10080; null without an estimate.</summary>
    public static int? ResizedMinutes(JsonObject task, int delta)
        => Row.DurationMinutes(task) is { } old ? Math.Min(10080, Math.Max(1, old + delta)) : null;

    /// <summary>
    /// Minutes past midnight on the wall clock for placing an instant on a grid labelled 0:00-23:00. A DST day lasts 23 or 25
    /// hours, so elapsed minutes put everything after the change an hour off its label. Clamped to the day (earlier reads 0, the
    /// next midnight or later reads 1440). Positions only: lanes and capacity keep elapsed time.
    /// </summary>
    public static double WallMinute(DateTimeOffset date, DateOnly day, TimeZoneInfo zone)
    {
        var bounds = PlannerClock.Bounds(day, zone);
        if (date >= bounds.End) return 1440;
        var c = PlannerClock.Clock(PlannerClock.Max(date, bounds.Start), zone);
        return c.Hour * 60 + c.Minute + c.Second / 60.0;
    }

    internal static string Prefix10(string s) => s.Length <= 10 ? s : s[..10];
    static string Prefix(string s, int n) => s.Length <= n ? s : s[..n];
    internal static List<int> ParseInts(string text)
        => text.Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => int.TryParse(p, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? (int?)n : null)
            .Where(n => n is not null).Select(n => n!.Value).ToList();
}

/// <summary>A deadline is a Gregorian calendar date, separate from every planned-time field.</summary>
public static class TaskDeadlines
{
    static readonly Regex DayShape = new("^[0-9]{4}-[0-9]{2}-[0-9]{2}$", RegexOptions.CultureInvariant);

    /// <summary><c>{deadline_date}</c> for a day (null clears); throws for anything that is not a real day.</summary>
    public static JsonObject Fields(string? day)
    {
        if (day is null) return new JsonObject { ["deadline_date"] = null };
        if (!DayShape.IsMatch(day) || int.Parse(day[..4], CultureInfo.InvariantCulture) <= 0
            || Civil.Parse(day) is not { } parsed || Civil.Key(parsed) != day) throw new PlannerFailure("Choose a valid deadline date.");
        return new JsonObject { ["deadline_date"] = day };
    }

    /// <summary>One PATCH per distinct task (by id order) whose deadline differs; each carries only <c>deadline_date</c> as baseline.</summary>
    public static List<RowEdit> Changes(IEnumerable<JsonObject> tasks, string? day)
    {
        var fields = Fields(day);
        var seen = new HashSet<string>();
        var result = new List<RowEdit>();
        foreach (var task in tasks.OrderBy(t => t.Id(), StringComparer.Ordinal))
        {
            var id = task.Id();
            if (id.Length == 0 || !seen.Add(id)) continue;
            var old = task.TryGetPropertyValue("deadline_date", out var v) ? v : null;
            if (Row.Eq(old, fields["deadline_date"])) continue;
            var after = task.Clone(); after["deadline_date"] = fields["deadline_date"]?.DeepClone();
            result.Add(new RowEdit
            {
                RecordId = id, Method = Mutation.Patch, Fields = fields.Clone(), Before = task, After = after,
                Baseline = new JsonObject { ["deadline_date"] = old?.DeepClone() },
            });
        }
        return result;
    }
}

/// <summary>Values authored by the bulk deadline/estimate picker, before an explicit review.</summary>
public enum BulkPlanningField
{
    /// <summary>Edit <c>deadline_date</c>.</summary>
    Deadline,
    /// <summary>Edit <c>duration_minutes</c>.</summary>
    Estimate,
}

/// <summary>Titles, keys and field construction for <see cref="BulkPlanningField"/>.</summary>
public static class BulkPlanningFields
{
    /// <summary>Sheet title.</summary>
    public static string Title(this BulkPlanningField f) => f == BulkPlanningField.Deadline ? "Edit deadlines" : "Edit estimates";
    /// <summary>Edited column.</summary>
    public static string Key(this BulkPlanningField f) => f == BulkPlanningField.Deadline ? "deadline_date" : "duration_minutes";

    /// <summary>The validated column change (a deadline day or a whole-number estimate of 1..10080 minutes; clearing writes null).</summary>
    public static JsonObject Fields(this BulkPlanningField f, string? day, string minutes, bool clearing)
    {
        if (f == BulkPlanningField.Deadline)
        {
            if (!(clearing || day is not null)) throw new PlannerFailure("Choose a deadline date.");
            return TaskDeadlines.Fields(clearing ? null : day);
        }
        if (clearing) return new JsonObject { [f.Key()] = null };
        var text = minutes.Trim();
        if (text.Length == 0 || !text.All(c => c is >= '0' and <= '9') || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 1 || value > 10080)
            throw new PlannerFailure("Choose an estimate between 1 minute and 7 days (10,080 minutes).");
        return new JsonObject { [f.Key()] = Row.Num(value) };
    }
}

/// <summary>
/// One immutable planning read per row render: a fixed-time task resolves its instant once for the date, clock and zone;
/// ordinary checklist dates still float.
/// </summary>
public sealed record TaskRowPlanningRead
{
    /// <summary>Planned civil day, null when none.</summary>
    public DateOnly? Day { get; }
    /// <summary>HH:mm to show.</summary>
    public string Clock { get; }
    /// <summary>Zone label of a fixed-time task, empty otherwise.</summary>
    public string Zone { get; }
    /// <summary>Open ordinary task planned before today.</summary>
    public bool Overdue { get; }
    /// <summary>Planned for today.</summary>
    public bool DueToday { get; }
    /// <summary>Whether the row shows its date.</summary>
    public bool ShowsDate { get; }
    /// <summary>Deadline day.</summary>
    public DateOnly? Deadline { get; }
    /// <summary>Open task with a past deadline.</summary>
    public bool DeadlineOverdue { get; }

    /// <summary>Reads a row for display in <paramref name="zone"/> at <paramref name="now"/>.</summary>
    public TaskRowPlanningRead(JsonObject task, TimeZoneInfo zone, DateTimeOffset now, bool compactDate = false)
    {
        var start = task.StrOr("time_zone").Length == 0 ? (DateTimeOffset?)null : TaskPlanning.Start(task, zone);
        var planned = start is { } s ? TaskPlanner.DayKey(s, zone) : TaskPlanner.Prefix10(task.StrOr("due_date"));
        Day = Civil.Parse(planned);
        if (start is { } st)
        {
            var parts = PlannerClock.Clock(st, zone);
            Clock = $"{parts.Hour:00}:{parts.Minute:00}";
            Zone = PlannerClock.Abbreviation(zone, st);
        }
        else { var t = task.StrOr("due_time"); Clock = t.Length <= 5 ? t : t[..5]; Zone = ""; }
        var today = Civil.Today(now, zone);
        Overdue = Row.MayComplete(task) && !Row.Completed(task) && Day is { } d && d < today;
        DueToday = planned == TaskPlanner.DayKey(now, zone);
        ShowsDate = Day is not null && (!compactDate || Overdue || task.StrOr("due_time").Length > 0 || Row.FlagOf(task["is_recurring"]));
        Deadline = Civil.Parse(task.StrOr("deadline_date"));
        DeadlineOverdue = !Row.Completed(task) && Deadline is { } dl && dl < today;
    }
}

/// <summary>
/// An operation-local projection of schedule values. Repeated wall minutes share resolution while every caller keeps the
/// original row, order and duplicates. Nothing survives the operation.
/// </summary>
public sealed class TaskPlannedDayRead
{
    readonly TimeZoneInfo zone;
    readonly Dictionary<(string Date, string Time, string Zone, string Instant), string> days = new();

    /// <summary>Number of distinct schedules resolved so far.</summary>
    public int ResolutionCount { get; private set; }

    /// <summary>Reads days in a zone.</summary>
    public TaskPlannedDayRead(TimeZoneInfo zone) { this.zone = zone; }

    /// <summary>Reads days in the zone with this id, or <paramref name="fallback"/> when unknown.</summary>
    public TaskPlannedDayRead(string timeZoneId, TimeZoneInfo fallback) : this(Civil.Zone(timeZoneId) ?? fallback) { }

    /// <summary>The planned day key of a task; the same schedule is resolved once.</summary>
    public string Day(JsonObject task)
    {
        var schedule = (task.StrOr("due_date"), task.StrOr("due_time"), task.StrOr("time_zone"), task.StrOr("scheduled_at"));
        if (days.TryGetValue(schedule, out var cached)) return cached;
        var day = TaskPlanner.PlannedDay(task, zone);
        days[schedule] = day; ResolutionCount++;
        return day;
    }
}

/// <summary>
/// One current read of each task's displayed day, so grouping a fourteen-day list does not parse every fixed-time task again
/// for every section. A value projection of the supplied rows; nothing is cached across calls.
/// </summary>
public sealed class TaskDayGroupsRead
{
    /// <summary>Today's day key.</summary>
    public string Today { get; }
    /// <summary>Open tasks planned before today, in input order.</summary>
    public List<JsonObject> Overdue { get; } = new();
    /// <summary>Rows per planned day key, in supplied order with duplicates.</summary>
    public Dictionary<string, List<JsonObject>> RowsByDay { get; } = new();

    /// <summary>Groups tasks by planned day.</summary>
    public TaskDayGroupsRead(IEnumerable<JsonObject> tasks, string today, TimeZoneInfo zone)
    {
        Today = today;
        var planning = new TaskPlannedDayRead(zone);
        foreach (var task in tasks)
        {
            var day = planning.Day(task);
            if (!RowsByDay.TryGetValue(day, out var list)) RowsByDay[day] = list = new();
            list.Add(task);
            if (!Row.Completed(task) && day.Length > 0 && string.CompareOrdinal(day, today) < 0) Overdue.Add(task);
        }
    }

    /// <summary>Every day from today on that has rows, united with the caller's empty horizon days, sorted.</summary>
    public List<string> UpcomingDays(IEnumerable<string> horizon)
    {
        var set = new HashSet<string>(RowsByDay.Keys.Where(k => string.CompareOrdinal(k, Today) >= 0));
        set.UnionWith(horizon);
        return set.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }
}
