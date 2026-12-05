using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The guided daily-planning steps.</summary>
public enum DayPlanStep
{
    /// <summary>Decide what belongs in today.</summary>
    Triage = 0,
    /// <summary>Give tasks an estimate.</summary>
    Estimate = 1,
    /// <summary>Place tasks on the grid.</summary>
    TimeBlock = 2,
    /// <summary>Close the flow.</summary>
    Done = 3,
}

/// <summary>Titles and accessibility text of <see cref="DayPlanStep"/>.</summary>
public static class DayPlanSteps
{
    /// <summary>All steps in order.</summary>
    public static readonly DayPlanStep[] All = { DayPlanStep.Triage, DayPlanStep.Estimate, DayPlanStep.TimeBlock, DayPlanStep.Done };
    /// <summary>1-based number.</summary>
    public static int Number(this DayPlanStep s) => (int)s + 1;
    /// <summary>Number of steps.</summary>
    public static int Count => All.Length;
    /// <summary>"Triage", "Estimate", "Time-block" or "Done".</summary>
    public static string Title(this DayPlanStep s) => s switch
    {
        DayPlanStep.Triage => "Triage", DayPlanStep.Estimate => "Estimate", DayPlanStep.TimeBlock => "Time-block", _ => "Done",
    };
    /// <summary>"Step 2 of 4, Estimate".</summary>
    public static string AccessibilityLabel(this DayPlanStep s) => $"Step {s.Number()} of {Count}, {s.Title()}";
}

/// <summary>Why a task stays unscheduled after "Fit my day".</summary>
public enum DayPlanSkip
{
    /// <summary>No estimate.</summary>
    NoEstimate,
    /// <summary>Longer than every free gap.</summary>
    LongerThanAnyGap,
    /// <summary>Gaps are used up.</summary>
    NoRoom,
    /// <summary>No working hours that day.</summary>
    NoWorkingHours,
    /// <summary>An evening task and evening placement is off.</summary>
    Evening,
}

/// <summary>Messages of <see cref="DayPlanSkip"/>.</summary>
public static class DayPlanSkips
{
    /// <summary>The line shown for a skipped task.</summary>
    public static string Message(this DayPlanSkip s) => s switch
    {
        DayPlanSkip.NoEstimate => "Needs an estimate",
        DayPlanSkip.LongerThanAnyGap => "Longer than any free gap",
        DayPlanSkip.NoRoom => "No room left today",
        DayPlanSkip.NoWorkingHours => "No working hours today",
        _ => "Kept for this evening",
    };
}

/// <summary>One placed task.</summary>
public sealed record DayPlanPlacement(string TaskId, DateTimeOffset Start, int Minutes)
{
    /// <summary>Start plus the estimate (elapsed time).</summary>
    public DateTimeOffset End => Start.AddSeconds(Minutes * 60.0);
}

/// <summary>A task that was not placed.</summary>
public sealed record DayPlanUnplaced(string TaskId, DayPlanSkip Reason);

/// <summary>The result of "Fit my day".</summary>
public sealed class DayPlanFit
{
    /// <summary>Chronological.</summary>
    public List<DayPlanPlacement> Placements { get; } = new();
    /// <summary>Input order.</summary>
    public List<DayPlanUnplaced> DidntFit { get; } = new();
    /// <summary>Total placed minutes.</summary>
    public int PlacedMinutes => Placements.Sum(p => p.Minutes);
}

/// <summary>Planned work against free time for one day.</summary>
public sealed record DayPlanTotals
{
    /// <summary>Tasks planned for the day.</summary>
    public int TaskCount { get; init; }
    /// <summary>Sum of estimates.</summary>
    public int EstimatedMinutes { get; init; }
    /// <summary>Tasks without an estimate.</summary>
    public int UnestimatedCount { get; init; }
    /// <summary>Working-hours minutes.</summary>
    public int WorkingMinutes { get; init; }
    /// <summary>Timed calendar events inside working hours.</summary>
    public int BusyMinutes { get; init; }
    /// <summary>Working minutes minus busy minutes, at least 0.</summary>
    public int FreeMinutes => Math.Max(0, WorkingMinutes - BusyMinutes);
    /// <summary>Minutes of estimated work beyond the free time, rounded up to five. Zero when it fits.</summary>
    public int OverMinutes { get { var over = EstimatedMinutes - FreeMinutes; return over > 0 ? DayPlan.RoundedUp(over, 5) : 0; } }
    /// <summary>True when over.</summary>
    public bool IsOver => OverMinutes > 0;
    /// <summary>"About 1h 30m more than your free time" or null.</summary>
    public string? OverNote => IsOver ? $"About {DayPlan.Duration(OverMinutes)} more than your free time" : null;
    /// <summary>"4h 30m planned · 6h free".</summary>
    public string CapacityLabel => $"{DayPlan.Duration(EstimatedMinutes)} planned · {DayPlan.Duration(FreeMinutes)} free";
    /// <summary>VoiceOver text.</summary>
    public string CapacityAccessibility => $"Capacity: {DayPlan.Spoken(EstimatedMinutes)} planned, {DayPlan.Spoken(FreeMinutes)} free";
    /// <summary>0..1 for a meter; full when over.</summary>
    public double Fraction => FreeMinutes > 0 ? Math.Min(1, (double)EstimatedMinutes / FreeMinutes) : (EstimatedMinutes > 0 ? 1 : 0);
}

/// <summary>The capacity ring in the planner header: planned time against free time for one day.</summary>
public sealed record CapacityRing
{
    /// <summary>Planned minutes.</summary>
    public int PlannedMinutes { get; init; }
    /// <summary>Free minutes.</summary>
    public int FreeMinutes { get; init; }
    /// <summary>Working minutes.</summary>
    public int WorkingMinutes { get; init; }
    /// <summary>Over minutes.</summary>
    public int OverMinutes { get; init; }
    /// <summary>Open tasks without an estimate.</summary>
    public int UnestimatedCount { get; init; }

    /// <summary>Reads a ring from totals.</summary>
    public CapacityRing(DayPlanTotals totals)
    {
        PlannedMinutes = totals.EstimatedMinutes; FreeMinutes = totals.FreeMinutes; WorkingMinutes = totals.WorkingMinutes;
        OverMinutes = totals.OverMinutes; UnestimatedCount = totals.UnestimatedCount;
    }
    /// <summary>Without working hours there is no free time to compare with.</summary>
    public bool HasWorkingHours => WorkingMinutes > 0;
    /// <summary>Over, and there are working hours.</summary>
    public bool IsOver => HasWorkingHours && OverMinutes > 0;
    /// <summary>"Fit my day" is only offered when the plan does not fit.</summary>
    public bool OffersFit => IsOver;
    /// <summary>0..1 of the ring.</summary>
    public double Fraction => !HasWorkingHours ? 0 : FreeMinutes > 0 ? Math.Min(1, (double)PlannedMinutes / FreeMinutes) : (PlannedMinutes > 0 ? 1 : 0);
    /// <summary>"9h planned · 6h free" or "9h planned. Set working hours to see what fits.".</summary>
    public string Label => HasWorkingHours ? $"{DayPlan.Duration(PlannedMinutes)} planned · {DayPlan.Duration(FreeMinutes)} free"
        : $"{DayPlan.Duration(PlannedMinutes)} planned. Set working hours to see what fits.";
    /// <summary>VoiceOver text.</summary>
    public string AccessibilityLabel
    {
        get
        {
            var text = HasWorkingHours ? $"Capacity: {DayPlan.Spoken(PlannedMinutes)} planned, {DayPlan.Spoken(FreeMinutes)} free"
                : $"Capacity: {DayPlan.Spoken(PlannedMinutes)} planned. Set working hours to see what fits.";
            if (IsOver) text += $", {DayPlan.Spoken(OverMinutes)} over";
            if (UnestimatedCount > 0) text += UnestimatedCount == 1 ? ", 1 task without an estimate" : $", {UnestimatedCount} tasks without estimates";
            return text;
        }
    }
}

/// <summary>What the Today header offers for the current day.</summary>
public enum DayPlanPrompt
{
    /// <summary>Plan the day.</summary>
    Plan,
    /// <summary>Shut the day down.</summary>
    Shutdown,
    /// <summary>The day is planned.</summary>
    Planned,
    /// <summary>The day was shut down.</summary>
    ShutDown,
}

/// <summary>Planned-today state read from <c>view_orders</c>.</summary>
public sealed class DayPlanState
{
    /// <summary>Civil day.</summary>
    public string Today { get; set; } = "";
    /// <summary>Ids planned today.</summary>
    public List<string> PlannedIds { get; set; } = new();
    /// <summary>Today was planned.</summary>
    public bool Planned { get; set; }
    /// <summary>Today was shut down.</summary>
    public bool ShutDown { get; set; }
    /// <summary>Rows of earlier days; removed with the next write.</summary>
    public List<string> ExpiredKeys { get; set; } = new();
    /// <summary>Creates the state for a day.</summary>
    public DayPlanState(string today) { Today = today; }
}

/// <summary>
/// The guided daily-planning ritual (triage, estimate, time-block, done) and the evening shutdown. Pure: no store, no UI.
/// Planned-today state lives in two reserved <c>view_orders</c> keys: <c>planning:day:&lt;day&gt;</c> (planned ids in order) and
/// <c>planning:shutdown:&lt;day&gt;</c> (an empty marker). Both are valid only on their own day.
/// </summary>
public static class DayPlan
{
    /// <summary>The table.</summary>
    public const string Table = Planning.Table;
    /// <summary>Planned-day key prefix.</summary>
    public const string PlannedPrefix = ViewOrderKeys.PlannedDayPrefix;
    /// <summary>Shutdown key prefix.</summary>
    public const string ShutdownPrefix = ViewOrderKeys.ShutdownPrefix;
    /// <summary>Minutes kept free before and after anything already in the day.</summary>
    public const int Buffer = 5;
    /// <summary>Grid in minutes.</summary>
    public const int Grid = 5;
    /// <summary>Quick estimate chips.</summary>
    public static readonly int[] Chips = { 15, 30, 60, 120 };
    /// <summary>Evening tasks, when the user opts in, are placed after working hours and never later than this minute (22:00).</summary>
    public const int EveningEndMinute = 22 * 60;
    /// <summary>Without usable working hours, the day is treated as over from this minute (18:00).</summary>
    public const int FallbackEndMinute = 18 * 60;

    /// <summary>Key of a planned day.</summary>
    public static string PlannedKey(string day) => PlannedPrefix + day;
    /// <summary>Key of a shutdown marker.</summary>
    public static string ShutdownKey(string day) => ShutdownPrefix + day;

    // Formatting

    /// <summary>Rounds up to a multiple of <paramref name="unit"/>.</summary>
    public static int RoundedUp(int value, int unit) => unit > 0 ? (value + unit - 1) / unit * unit : value;

    /// <summary>"1h 30m", "45m", "2h".</summary>
    public static string Duration(int minutes)
    {
        minutes = Math.Max(0, minutes); var h = minutes / 60; var m = minutes % 60;
        if (h == 0) return $"{m}m";
        return m == 0 ? $"{h}h" : $"{h}h {m}m";
    }

    /// <summary>"1 hour 30 minutes", for VoiceOver.</summary>
    public static string Spoken(int minutes)
    {
        minutes = Math.Max(0, minutes); var h = minutes / 60; var m = minutes % 60;
        var parts = new List<string>();
        if (h > 0) parts.Add(h == 1 ? "1 hour" : $"{h} hours");
        if (m > 0 || h == 0) parts.Add(m == 1 ? "1 minute" : $"{m} minutes");
        return string.Join(" ", parts);
    }

    /// <summary>Chip title.</summary>
    public static string ChipTitle(int minutes) => Duration(minutes);

    /// <summary>"5 tasks · 4h 15m planned · finishes around 16:30" (<paramref name="finish"/> is already formatted).</summary>
    public static string SummaryLine(int taskCount, int plannedMinutes, string? finish)
    {
        var parts = new List<string> { taskCount == 1 ? "1 task" : $"{taskCount} tasks", $"{Duration(plannedMinutes)} planned" };
        if (finish is not null) parts.Add($"finishes around {finish}");
        return string.Join(" · ", parts);
    }

    // Which tasks

    /// <summary>Open, ordinary, top-level work planned for the day; recurring tasks are ordinary here.</summary>
    public static List<JsonObject> TodayTasks(IEnumerable<JsonObject> tasks, string day, TimeZoneInfo zone)
        => tasks.Where(t => Planning.Eligible(t) && TaskPlanner.PlannedDay(t, zone) == day).ToList();

    /// <summary>True when the task has a start instant.</summary>
    public static bool IsTimed(JsonObject task, TimeZoneInfo zone) => TaskPlanning.Start(task, zone) is not null;

    /// <summary>Priority bands first, the given order inside each band (the caller passes the manual order).</summary>
    public static List<JsonObject> Prioritised(IEnumerable<JsonObject> tasks)
        => tasks.Select((t, i) => (t, i)).OrderBy(x => Row.Priority(x.t)).ThenBy(x => x.i).Select(x => x.t).ToList();

    /// <summary>Tasks without a usable estimate.</summary>
    public static List<JsonObject> WithoutEstimate(IEnumerable<JsonObject> tasks) => tasks.Where(t => Row.DurationMinutes(t) is null).ToList();

    // Steps

    /// <summary>The steps worth showing: triage needs something to decide, estimate a task, time-block an estimated task; done always closes.</summary>
    public static List<DayPlanStep> EligibleSteps(int triageCount, IReadOnlyList<JsonObject> today)
    {
        var steps = new List<DayPlanStep>();
        if (triageCount > 0) steps.Add(DayPlanStep.Triage);
        if (today.Count > 0) steps.Add(DayPlanStep.Estimate);
        if (today.Any(t => Row.DurationMinutes(t) is not null)) steps.Add(DayPlanStep.TimeBlock);
        steps.Add(DayPlanStep.Done);
        return steps;
    }

    /// <summary>The next eligible step after <paramref name="step"/>, or Done.</summary>
    public static DayPlanStep Next(DayPlanStep step, IEnumerable<DayPlanStep> eligible)
        => eligible.Cast<DayPlanStep?>().FirstOrDefault(s => (int)s!.Value > (int)step) ?? DayPlanStep.Done;

    /// <summary>The previous eligible step, or null.</summary>
    public static DayPlanStep? Previous(DayPlanStep step, IEnumerable<DayPlanStep> eligible)
        => eligible.Cast<DayPlanStep?>().LastOrDefault(s => (int)s!.Value < (int)step);

    // Totals

    /// <summary>
    /// Free capacity comes from <see cref="PlannerCapacity"/> (working hours minus calendar events). All-day events are
    /// information, not busy time, so they never reduce it.
    /// </summary>
    public static DayPlanTotals Totals(IEnumerable<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone)
    {
        var work = TodayTasks(tasks, TaskPlanner.DayKey(day), zone);
        var capacity = TaskPlanner.Capacity(work, events.Where(e => !e.AllDay).ToList(), day, hours, zone);
        return new DayPlanTotals
        {
            TaskCount = work.Count, EstimatedMinutes = work.Select(Row.DurationMinutes).Where(m => m is not null).Sum(m => m!.Value),
            UnestimatedCount = work.Count(t => Row.DurationMinutes(t) is null), WorkingMinutes = capacity.WorkingMinutes, BusyMinutes = capacity.BusyMinutes,
        };
    }

    /// <summary>The header ring for a day. All-day events never reduce free time.</summary>
    public static CapacityRing CapacityRing(IEnumerable<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone)
        => new(Totals(tasks, events, day, hours, zone));

    /// <summary>The end of the latest timed, estimated task; null when nothing has both a time and an estimate.</summary>
    public static DateTimeOffset? FinishesAround(IEnumerable<JsonObject> tasks, TimeZoneInfo zone)
    {
        DateTimeOffset? best = null;
        foreach (var task in tasks)
        {
            if (TaskPlanning.Start(task, zone) is not { } start || Row.DurationMinutes(task) is not { } minutes) continue;
            var end = start.AddSeconds(minutes * 60.0);
            if (best is null || end > best) best = end;
        }
        return best;
    }

    // Fit my day

    /// <summary>
    /// Places unscheduled, estimated tasks into the free slots of the day in priority then manual order. Slots are the
    /// working-hours window minus timed events minus tasks that already have a time, each padded by <paramref name="buffer"/>
    /// minutes. First fit into the earliest slot on a five-minute grid, never before <paramref name="notBefore"/>. Every start is
    /// checked with <see cref="TaskPlanner.Fields"/> (an ambiguous clock minute is skipped) and <see cref="TaskPlanner.Conflicts"/>.
    /// Durations are real elapsed time. Evening tasks stay untimed unless <paramref name="placeEvening"/>, then they go after
    /// working hours and no later than 22:00.
    /// </summary>
    public static DayPlanFit Fit(IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone,
        ISet<string>? eveningIds = null, bool placeEvening = false, DateTimeOffset? notBefore = null, int buffer = Buffer)
    {
        eveningIds ??= new HashSet<string>();
        var result = new DayPlanFit();
        var bounds = PlannerClock.Bounds(day, zone);
        var pad = Math.Max(0, buffer) * 60.0;
        var timedEvents = events.Where(e => !e.AllDay && e.End > e.Start).ToList();
        var busy = timedEvents.Select(e => e.Interval).ToList();
        var occupied = new List<JsonObject>();
        var candidates = new List<JsonObject>();
        foreach (var task in tasks.Where(Planning.Eligible))
        {
            if (TaskPlanning.Start(task, zone) is { } start)
            {
                busy.Add(new PlanInterval(start, start.AddSeconds((Row.DurationMinutes(task) ?? 0) * 60.0)));
                occupied.Add(task);
            }
            else candidates.Add(task);
        }
        var ordered = Prioritised(candidates);
        var window = hours?.Interval(day, zone);
        var earliest = notBefore;
        PlanInterval? Region(PlanInterval? interval)
        {
            if (interval is not { } iv) return null;
            if (earliest is { } e)
            {
                var s = PlannerClock.Max(iv.Start, e);
                iv = new PlanInterval(s, PlannerClock.Max(iv.End, PlannerClock.Max(iv.Start, e)));
            }
            return iv.Duration > 0 ? iv : null;
        }
        var daytime = Region(window) is { } r0 ? Gaps(r0, busy, pad) : new List<PlanInterval>();
        var evening = new List<PlanInterval>();
        if (placeEvening && window is { } w && Civil.WallTime(day, EveningEndMinute / 60, EveningEndMinute % 60, zone) is { } eveningEnd
            && eveningEnd > w.End && Region(new PlanInterval(w.End, PlannerClock.Min(eveningEnd, bounds.End))) is { } area)
            evening = Gaps(area, busy, pad);
        var daytimeLongest = daytime.Count == 0 ? 0 : daytime.Max(g => g.Duration);
        var eveningLongest = evening.Count == 0 ? 0 : evening.Max(g => g.Duration);
        var dayStart = bounds.Start;

        foreach (var task in ordered)
        {
            if (Row.DurationMinutes(task) is not { } minutes) { result.DidntFit.Add(new(task.Id(), DayPlanSkip.NoEstimate)); continue; }
            var isEvening = eveningIds.Contains(task.Id());
            if (isEvening && !placeEvening) { result.DidntFit.Add(new(task.Id(), DayPlanSkip.Evening)); continue; }
            var length = minutes * 60.0;
            var pool = isEvening ? evening : daytime;
            DateTimeOffset? placed = null;
            for (var index = 0; index < pool.Count && placed is null; index++)
            {
                var start = RoundedUp(pool[index].Start, dayStart);
                while (start.AddSeconds(length) <= pool[index].End)
                {
                    if (TaskPlanner.TryFields(task, start, zone, null, null, out _, out _)
                        && TaskPlanner.Conflicts(task, start, minutes, occupied, timedEvents, zone).Count == 0)
                    {
                        placed = start;
                        var next = RoundedUp(start.AddSeconds(length + pad), dayStart);
                        if (next < pool[index].End) pool[index] = new PlanInterval(next, pool[index].End); else pool.RemoveAt(index);
                        break;
                    }
                    start = start.AddSeconds(Grid * 60.0);
                }
            }
            if (placed is { } p)
            {
                result.Placements.Add(new DayPlanPlacement(task.Id(), p, minutes));
                if (TaskPlanner.TryFields(task, p, zone, null, null, out var fields, out _))
                {
                    var copy = task.Clone();
                    foreach (var (key, value) in fields!) copy[key] = value?.DeepClone();
                    occupied.Add(copy);
                }
                continue;
            }
            var longest = isEvening ? eveningLongest : daytimeLongest;
            var reason = window is null ? DayPlanSkip.NoWorkingHours : (longest > 0 && length > longest ? DayPlanSkip.LongerThanAnyGap : DayPlanSkip.NoRoom);
            result.DidntFit.Add(new(task.Id(), reason));
        }
        result.Placements.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : string.CompareOrdinal(a.TaskId, b.TaskId));
        return result;
    }

    /// <summary>Free intervals inside <paramref name="region"/> after removing each busy interval padded by <paramref name="pad"/> seconds on both sides.</summary>
    public static List<PlanInterval> Gaps(PlanInterval region, IEnumerable<PlanInterval> busy, double pad)
    {
        var blocked = busy.Select(b => new PlanInterval(b.Start.AddSeconds(-pad), b.End.AddSeconds(pad)))
            .Where(b => b.End > region.Start && b.Start < region.End).OrderBy(b => b.Start).ToList();
        var cursor = region.Start; var free = new List<PlanInterval>();
        foreach (var block in blocked)
        {
            if (block.Start > cursor) free.Add(new PlanInterval(cursor, PlannerClock.Min(block.Start, region.End)));
            cursor = PlannerClock.Max(cursor, block.End);
            if (cursor >= region.End) break;
        }
        if (cursor < region.End) free.Add(new PlanInterval(cursor, region.End));
        return free.Where(f => f.Duration > 0).ToList();
    }

    /// <summary>The next point on the five-minute grid anchored at the start of the day, never earlier than <paramref name="date"/>.</summary>
    public static DateTimeOffset RoundedUp(DateTimeOffset date, DateTimeOffset dayStart)
    {
        double step = Grid * 60.0, elapsed = (date - dayStart).TotalSeconds;
        var steps = Math.Ceiling(elapsed / step - 1e-9);
        return dayStart.AddSeconds(Math.Max(0, steps) * step);
    }

    /// <summary>The first start at which one task fits, for the "Place at..." suggestion; null when nothing fits.</summary>
    public static DateTimeOffset? FirstSlot(JsonObject task, IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone, DateTimeOffset? notBefore = null)
    {
        var solo = task.Clone();
        foreach (var key in new[] { "due_time", "time_zone", "scheduled_at" }) solo[key] = null;
        var input = new List<JsonObject> { solo };
        input.AddRange(tasks.Where(t => t.Id() != task.Id() && IsTimed(t, zone)));
        return Fit(input, events, day, hours, zone, notBefore: notBefore).Placements.FirstOrDefault(p => p.TaskId == task.Id())?.Start;
    }

    /// <summary>The task rows as they will be after the fit, for the preview timeline (placements whose fields cannot be stored are skipped).</summary>
    public static List<(JsonObject Task, JsonObject Fields)> FieldChanges(DayPlanFit fit, IEnumerable<JsonObject> tasks, TimeZoneInfo zone)
    {
        var byId = new Dictionary<string, JsonObject>();
        foreach (var t in tasks) byId.TryAdd(t.Id(), t);
        var result = new List<(JsonObject, JsonObject)>();
        foreach (var p in fit.Placements)
            if (byId.TryGetValue(p.TaskId, out var task) && TaskPlanner.TryFields(task, p.Start, zone, null, null, out var fields, out _) && fields!.Count > 0)
                result.Add((task, fields));
        return result;
    }

    /// <summary>The tasks with the fit applied (changed rows are copies).</summary>
    public static List<JsonObject> Applying(DayPlanFit fit, IEnumerable<JsonObject> tasks, TimeZoneInfo zone)
    {
        var list = tasks.ToList();
        var changes = new Dictionary<string, JsonObject>();
        foreach (var (task, fields) in FieldChanges(fit, list, zone)) changes.TryAdd(task.Id(), fields);
        return list.Select(task =>
        {
            if (!changes.TryGetValue(task.Id(), out var fields)) return task;
            var copy = task.Clone();
            foreach (var (key, value) in fields) copy[key] = value?.DeepClone();
            return copy;
        }).ToList();
    }

    /// <summary><c>{duration_minutes}</c> for a whole-minute estimate of 1..10080.</summary>
    public static JsonObject EstimateFields(int minutes)
    {
        if (!(minutes >= 1 && minutes <= 10080)) throw new PlannerFailure("Choose an estimate between 1 minute and 7 days.");
        return new JsonObject { ["duration_minutes"] = Row.Num(minutes) };
    }

    // Header prompt

    /// <summary>Whether working hours are over at <paramref name="now"/>. Without hours for today the day ends at 18:00.</summary>
    public static bool IsAfterWorkingHours(DateTimeOffset now, WorkingHours? hours, TimeZoneInfo zone)
    {
        var day = Civil.Today(now, zone);
        if (hours?.Interval(day, zone) is { } w) return now >= w.End;
        return Civil.WallTime(day, FallbackEndMinute / 60, FallbackEndMinute % 60, zone) is { } fallback && now >= fallback;
    }

    /// <summary>
    /// The Today header: a gentle prompt to plan until the day is planned, a shutdown prompt once working hours are over, and
    /// a quiet confirmation afterwards. Shut down is offered only after working hours and only for a day that has something to
    /// close (it was planned, or a task was completed today).
    /// </summary>
    public static DayPlanPrompt? Prompt(DayPlanState state, DateTimeOffset now, WorkingHours? hours, bool hasWork, TimeZoneInfo zone, int completedToday = 0)
    {
        if (state.ShutDown) return DayPlanPrompt.ShutDown;
        if (IsAfterWorkingHours(now, hours, zone)) return state.Planned || completedToday > 0 ? DayPlanPrompt.Shutdown : null;
        if (state.Planned) return DayPlanPrompt.Planned;
        return hasWork ? DayPlanPrompt.Plan : null;
    }

    // Planned-today state

    /// <summary>Reads today's planned ids and shutdown marker; markers of earlier days are reported as expired (valid days only, other accounts ignored).</summary>
    public static DayPlanState State(IEnumerable<JsonObject> rows, string account, string today)
    {
        var state = new DayPlanState(today);
        var seen = new HashSet<string>();
        foreach (var row in rows)
        {
            if (!(seen.Add(row.Id()) && row.StrOr("user_id") == account && account.Length > 0)) continue;
            var id = row.Id();
            if (id.StartsWith(PlannedPrefix, StringComparison.Ordinal))
            {
                var day = id[PlannedPrefix.Length..];
                if (Civil.Parse(day) is null) continue;
                if (day == today) { state.Planned = true; state.PlannedIds = Planning.Ids(row, account); }
                else if (string.CompareOrdinal(day, today) < 0) state.ExpiredKeys.Add(id);
            }
            else if (id.StartsWith(ShutdownPrefix, StringComparison.Ordinal))
            {
                var day = id[ShutdownPrefix.Length..];
                if (Civil.Parse(day) is null) continue;
                if (day == today) state.ShutDown = true;
                else if (string.CompareOrdinal(day, today) < 0) state.ExpiredKeys.Add(id);
            }
        }
        state.ExpiredKeys.Sort(StringComparer.Ordinal);
        return state;
    }

    static RowEdit Upsert(string key, IEnumerable<string> ids, IReadOnlyList<JsonObject> rows, string account)
    {
        if (account.Length == 0) throw new PlannerFailure("Open your workspace before planning tasks.");
        return ViewOrderKeys.Upsert(key, ids, rows, account);
    }

    static List<RowEdit> Cleanup(DayPlanState state, IReadOnlyList<JsonObject> rows, string account)
        => state.ExpiredKeys.Select(key => rows.FirstOrDefault(r => r.Id() == key && r.StrOr("user_id") == account))
            .Where(r => r is not null).Select(r => ViewOrderKeys.Remove(r!)).ToList();

    /// <summary>Records that today was planned, with the ids planned; nothing is written when the same ids are already saved.</summary>
    public static List<RowEdit> MarkPlanned(IEnumerable<string> ids, IReadOnlyList<JsonObject> rows, string account, string today)
    {
        var state = State(rows, account, today);
        var seen = new HashSet<string>();
        var unique = ids.Where(i => i.Length > 0 && seen.Add(i)).ToList();
        if (state.Planned && state.PlannedIds.SequenceEqual(unique) && state.ExpiredKeys.Count == 0) return new();
        var result = Cleanup(state, rows, account);
        result.Add(Upsert(PlannedKey(today), unique, rows, account));
        return result;
    }

    /// <summary>Writes the empty shutdown marker for today (and removes expired markers); nothing when already shut down and clean.</summary>
    public static List<RowEdit> MarkShutdown(IReadOnlyList<JsonObject> rows, string account, string today)
    {
        var state = State(rows, account, today);
        if (state.ShutDown && state.ExpiredKeys.Count == 0) return new();
        var result = Cleanup(state, rows, account);
        if (!state.ShutDown) result.Add(Upsert(ShutdownKey(today), Array.Empty<string>(), rows, account));
        return result;
    }

    // Shutdown

    /// <summary>Root tasks completed on the day, from their completion stamps.</summary>
    public static int CompletedCount(IEnumerable<JsonObject> tasks, DateOnly day, TimeZoneInfo zone)
    {
        var bounds = PlannerClock.Bounds(day, zone);
        return tasks.Count(task => Row.Completed(task) && !LegacySubtaskIds.IsReference(task.Id())
            && TaskPlanning.Instant(task.StrOr("completed_at")) is { } at && at >= bounds.Start && at < bounds.End);
    }

    /// <summary>Still-open work planned for today: due today, or listed in today's plan and not moved to a later day. Order is kept.</summary>
    public static List<JsonObject> OpenForShutdown(IEnumerable<JsonObject> tasks, IEnumerable<string> plannedIds, string day, TimeZoneInfo zone)
    {
        var planned = new HashSet<string>(plannedIds);
        return tasks.Where(task =>
        {
            if (!Planning.Eligible(task)) return false;
            var planDay = TaskPlanner.PlannedDay(task, zone);
            return planDay == day || (planned.Contains(task.Id()) && planDay.Length > 0 && string.CompareOrdinal(planDay, day) <= 0);
        }).ToList();
    }

    /// <summary>The closing lines of the shutdown sheet.</summary>
    public static readonly string[] ClosingLines =
    {
        "That's a day. Rest well.",
        "Good work today. Tomorrow can wait.",
        "The day is closed. Enjoy your evening.",
        "Nicely done. Step away with a clear head.",
        "You showed up today. That counts.",
    };

    /// <summary>One line per civil day, stable while the sheet is open (a hash of the day key's Unicode scalars).</summary>
    public static string ClosingLine(string day)
    {
        long seed = 0;
        foreach (var rune in day.EnumerateRunes()) seed = (seed * 31 + rune.Value) % 10_007;
        return ClosingLines[(int)(seed % ClosingLines.Length)];
    }

    /// <summary>"7-day streak" when goals are on and a daily streak is running.</summary>
    public static string? StreakText(bool hasDailyGoal, int dailyStreakLength)
        => hasDailyGoal && dailyStreakLength > 0 ? $"{dailyStreakLength}-day streak" : null;

    // Today ring

    /// <summary>
    /// The ring for any date: Today's header, an Upcoming day header and a Weekly review day all read this. Segments are the day's
    /// ordinary top-level tasks with an estimate, open or done, timed tasks first by start then the given order. The circle is the
    /// larger of free and planned time. Events outside the day never reduce its free time.
    /// </summary>
    public static TodayRing Ring(DateOnly day, IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, WorkingHours? hours, TimeZoneInfo zone)
    {
        var key = TaskPlanner.DayKey(day);
        var capacity = CapacityRing(tasks, events, day, hours, zone);
        var todays = tasks.Select((task, offset) => (Task: task, Offset: offset))
            .Where(x => x.Task.Id().Length > 0 && Row.MayComplete(x.Task) && !LegacySubtaskIds.IsReference(x.Task.Id()) && TaskPlanner.PlannedDay(x.Task, zone) == key)
            .Select(x => (x.Task, x.Offset, Start: TaskPlanning.Start(x.Task, zone))).ToList();
        todays.Sort((a, b) =>
        {
            if (a.Start is { } x && b.Start is { } y) return x == y ? a.Offset.CompareTo(b.Offset) : x.CompareTo(y);
            if (a.Start is not null) return -1;
            if (b.Start is not null) return 1;
            return a.Offset.CompareTo(b.Offset);
        });
        var ordered = todays.Select(t => t.Task).ToList();
        var estimated = ordered.Where(t => Row.DurationMinutes(t) is not null).ToList();
        var planned = estimated.Sum(t => Row.DurationMinutes(t) ?? 0);
        var done = estimated.Where(Row.Completed).Sum(t => Row.DurationMinutes(t) ?? 0);
        var whole = capacity.HasWorkingHours ? Math.Max(capacity.FreeMinutes, planned) : planned;
        var cursor = 0.0; var segments = new List<RingSegment>();
        if (whole > 0)
            foreach (var task in estimated)
            {
                var minutes = Row.DurationMinutes(task) ?? 0;
                var length = (double)minutes / whole;
                segments.Add(new RingSegment(task.Id(), task.StrOr("project_id"), minutes, Row.Completed(task), cursor, length));
                cursor += length;
            }
        return new TodayRing
        {
            Segments = segments, PlannedMinutes = planned, DoneMinutes = done, FreeMinutes = capacity.FreeMinutes, HasWorkingHours = capacity.HasWorkingHours,
            TaskCount = ordered.Count, DoneCount = ordered.Count(Row.Completed), UnestimatedCount = ordered.Count(t => Row.DurationMinutes(t) is null),
        };
    }

    /// <summary>The ring for today (<see cref="Ring"/>).</summary>
    public static TodayRing TodayRing(IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone)
        => Ring(day, tasks, events, hours, zone);

    /// <summary>"4h 10m of 6h", "1h 30m over · 7h 30m of 6h", "Day off · 1 task", or empty when nothing is planned.</summary>
    public static DayFigure DayFigure(TodayRing ring, WorkingHours? hours)
    {
        if (ring.PlannedMinutes == 0 && (ring.HasWorkingHours || hours is null)) return new DayFigure("", false, "");
        if (ring.HasWorkingHours)
        {
            if (ring.OverMinutes > 0)
                return new DayFigure(Duration(ring.OverMinutes) + " over", true, $" · {Duration(ring.PlannedMinutes)} of {Duration(ring.FreeMinutes)}");
            return new DayFigure(ring.Figure, false, " " + (ring.Capacity ?? ""));
        }
        if (hours is null) return new DayFigure(ring.Figure, false, " planned");
        return new DayFigure("", false, ring.TaskCount == 0 ? "Day off" : "Day off · " + (ring.TaskCount == 1 ? "1 task" : $"{ring.TaskCount} tasks"));
    }

    /// <summary>Hours are set and this day is not one of them.</summary>
    public static bool IsDayOff(TodayRing ring, WorkingHours? hours) => hours is not null && !ring.HasWorkingHours;

    /// <summary>VoiceOver for a day header ring.</summary>
    public static string DayRingLabel(TodayRing ring, string name, WorkingHours? hours)
    {
        if (!ring.HasWorkingHours && hours is not null)
            return name + ": day off" + (ring.TaskCount == 0 ? "" : ", " + (ring.TaskCount == 1 ? "1 task" : $"{ring.TaskCount} tasks"));
        return ring.AccessibilityLabelFor(name, reportsOver: true);
    }

    /// <summary><see cref="Ring"/> for several days at once, keyed by day key; tasks are sorted into their days in one pass.</summary>
    public static Dictionary<string, TodayRing> Rings(IReadOnlyList<DateOnly> days, IEnumerable<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, WorkingHours? hours, TimeZoneInfo zone)
    {
        var keys = new HashSet<string>(days.Select(TaskPlanner.DayKey));
        var buckets = new Dictionary<string, List<JsonObject>>();
        foreach (var task in tasks)
        {
            var key = TaskPlanner.PlannedDay(task, zone);
            if (!keys.Contains(key)) continue;
            if (!buckets.TryGetValue(key, out var list)) buckets[key] = list = new();
            list.Add(task);
        }
        var result = new Dictionary<string, TodayRing>();
        foreach (var day in days)
        {
            var key = TaskPlanner.DayKey(day);
            result[key] = Ring(day, buckets.GetValueOrDefault(key) ?? new(), events, hours, zone);
        }
        return result;
    }

    /// <summary>The seven days of the week containing <paramref name="day"/>, starting on <paramref name="firstWeekday"/> (1 = Sunday ... 7 = Saturday).</summary>
    public static List<DateOnly> WeekDays(DateOnly day, int firstWeekday)
    {
        var back = ((Civil.Weekday(day) + 1) - firstWeekday + 7) % 7;
        var start = Civil.AddDays(day, -back);
        var result = new List<DateOnly>();
        if (start is null) return result;
        for (var i = 0; i < 7; i++) if (Civil.AddDays(start.Value, i) is { } d) result.Add(d);
        return result;
    }

    static List<JsonObject> EstimatedTasks(IEnumerable<JsonObject> tasks, IReadOnlyList<DateOnly> days, TimeZoneInfo zone)
    {
        var index = new Dictionary<string, int>();
        for (var i = 0; i < days.Count; i++) index.TryAdd(TaskPlanner.DayKey(days[i]), i);
        var rows = new List<(int Day, int Offset, JsonObject Task)>();
        var offset = 0;
        foreach (var task in tasks)
        {
            if (task.Id().Length > 0 && Row.DurationMinutes(task) is not null && Row.MayComplete(task) && !LegacySubtaskIds.IsReference(task.Id())
                && index.TryGetValue(TaskPlanner.PlannedDay(task, zone), out var d)) rows.Add((d, offset, task));
            offset++;
        }
        return rows.OrderBy(r => r.Day).ThenBy(r => r.Offset).Select(r => r.Task).ToList();
    }

    /// <summary>
    /// One project's estimated work due in the week containing <paramref name="day"/>; null when nothing is estimated so the page hides
    /// the block. Done work comes first around the circle so the lit part reads as progress.
    /// </summary>
    public static ProjectWeekRing? ProjectWeekRing(IEnumerable<JsonObject> tasks, string project, DateOnly day, TimeZoneInfo zone, int firstWeekday)
    {
        if (project.Length == 0) return null;
        var week = EstimatedTasks(tasks, WeekDays(day, firstWeekday), zone);
        var mine = week.Where(t => t.StrOr("project_id") == project).ToList();
        var planned = mine.Sum(t => Row.DurationMinutes(t) ?? 0);
        if (planned <= 0) return null;
        var ordered = mine.Where(Row.Completed).Concat(mine.Where(t => !Row.Completed(t))).ToList();
        var cursor = 0.0;
        var segments = new List<RingSegment>();
        foreach (var task in ordered)
        {
            var minutes = Row.DurationMinutes(task) ?? 0; var length = (double)minutes / planned;
            segments.Add(new RingSegment(task.Id(), project, minutes, Row.Completed(task), cursor, length));
            cursor += length;
        }
        var done = mine.Where(Row.Completed).Sum(t => Row.DurationMinutes(t) ?? 0);
        var ring = new TodayRing
        {
            Segments = segments, PlannedMinutes = planned, DoneMinutes = done, FreeMinutes = planned, HasWorkingHours = true,
            TaskCount = mine.Count, DoneCount = mine.Count(Row.Completed), UnestimatedCount = 0,
        };
        return new ProjectWeekRing(ring, planned, done, week.Sum(t => Row.DurationMinutes(t) ?? 0));
    }

    // Plan into the ring

    /// <summary>"Inbox" holds undated work younger than this many days; older undated work is "Waiting a while".</summary>
    public const int WaitingUndatedDays = 14;
    /// <summary>Overdue work this many days or more is "Waiting a while"; more recent overdue work is already in Today.</summary>
    public const int WaitingOverdueDays = 7;
    /// <summary>Each tray heading shows at most this many tasks.</summary>
    public const int CandidateLimit = 8;

    /// <summary>
    /// The header figure: "4h 30m" + " of 7h 30m" over "3h free · 1h 30m done". Overbooked: "1h 15m over" (alert) + " · 8h 45m of 7h 30m"
    /// and the caller's fix suggestion. Without working hours: "4h 30m" + " planned". Nothing estimated: empty.
    /// </summary>
    public static DayHeroFigure HeroFigure(TodayRing ring, string? suggestion = null)
    {
        if (ring.PlannedMinutes <= 0) return new DayHeroFigure(new DayFigure("", false, ""), "");
        var done = ring.DoneMinutes > 0 ? Duration(ring.DoneMinutes) + " done" : null;
        if (!ring.HasWorkingHours) return new DayHeroFigure(new DayFigure(ring.Figure, false, " planned"), done ?? "");
        if (ring.OverMinutes > 0)
            return new DayHeroFigure(new DayFigure(Duration(ring.OverMinutes) + " over", true, $" · {ring.Figure} of {Duration(ring.FreeMinutes)}"), suggestion ?? done ?? "");
        var free = ring.FreeMinutes - ring.PlannedMinutes;
        var freeText = free > 0 ? Duration(free) + " free" : "No free time left";
        return new DayHeroFigure(new DayFigure(ring.Figure, false, " of " + Duration(ring.FreeMinutes)), string.Join(" · ", new[] { freeText, done }.Where(s => s is not null)));
    }

    /// <summary>
    /// A task held over the ring: its estimate joins the ring as a ghost segment; the tooltip reads "Drop to plan · +45m → 5h 15m of 7h 30m".
    /// Without an estimate there is no ghost.
    /// </summary>
    public static RingDropPreview DropPreview(TodayRing ring, string id, string projectId, int? minutes)
    {
        if (minutes is not { } m || m <= 0)
            return new RingDropPreview(ring, null, null, "Drop to plan · no estimate yet", HeroFigure(ring));
        var after = ring.Adding(id, projectId, m);
        var total = after.HasWorkingHours ? $"{after.Figure} of {Duration(after.FreeMinutes)}" : $"{after.Figure} planned";
        string meta;
        if (!after.HasWorkingHours) meta = $"{after.Figure} planned after this";
        else if (after.OverMinutes > 0) meta = $"{Duration(after.OverMinutes)} over after this";
        else if (after.FreeMinutes > after.PlannedMinutes) meta = $"{Duration(after.FreeMinutes - after.PlannedMinutes)} free after this";
        else meta = "No free time left after this";
        var figure = after.HasWorkingHours ? new DayFigure(after.Figure, false, " of " + Duration(after.FreeMinutes)) : new DayFigure(after.Figure, false, " planned");
        return new RingDropPreview(after, id, m, $"Drop to plan · +{Duration(m)} → {total}", new DayHeroFigure(figure, meta));
    }

    /// <summary>"Planned “Draft the newsletter intro” for today · 45m".</summary>
    public static string PlannedToast(string title, int? minutes)
    {
        var name = title.Length == 0 ? "Untitled task" : title;
        return $"Planned “{name}” for today" + (minutes is { } m ? (m > 0 ? " · " + Duration(m) : "") : "");
    }

    /// <summary>The tray's candidates on <paramref name="today"/>; <paramref name="someday"/> is the listed Someday ids (they stay out). Each heading is capped at <paramref name="limit"/>.</summary>
    public static PlanCandidates PlanCandidates(IEnumerable<JsonObject> tasks, DateOnly today, TimeZoneInfo zone, ISet<string>? someday = null, int limit = CandidateLimit)
    {
        someday ??= new HashSet<string>();
        var todayKey = TaskPlanner.DayKey(today);
        var start = PlannerClock.StartOfDay(today, zone);
        var tomorrowKey = Civil.AddDays(today, 1) is { } t1 ? TaskPlanner.DayKey(t1) : "";
        var overdueCutoff = Civil.AddDays(today, -WaitingOverdueDays) is { } t7 ? TaskPlanner.DayKey(t7) : "";
        var undatedCutoff = PlannerClock.AddCalendarDays(start, -WaitingUndatedDays, zone);
        var inbox = new List<(JsonObject Task, string Key)>(); var tomorrow = new List<JsonObject>(); var waiting = new List<(JsonObject Task, string Key)>();
        foreach (var task in tasks)
        {
            if (!(Planning.Eligible(task) && task.StrOr("parent_id").Length == 0 && !Planning.IsSomeday(task, someday, zone))) continue;
            var day = TaskPlanner.PlannedDay(task, zone);
            var created = TaskPlanning.Instant(task.StrOr("created_at"));
            if (day == tomorrowKey) tomorrow.Add(task);
            else if (day.Length == 0)
            {
                if (created is { } c && c < undatedCutoff) waiting.Add((task, TaskPlanner.DayKey(c, zone)));
                else inbox.Add((task, task.StrOr("created_at")));
            }
            else if (string.CompareOrdinal(day, todayKey) < 0 && string.CompareOrdinal(day, overdueCutoff) <= 0) waiting.Add((task, day));
        }
        var newestFirst = inbox.Select((x, i) => (x, i)).OrderByDescending(x => x.x.Key, StringComparer.Ordinal).ThenBy(x => x.i).Select(x => x.x.Task).ToList();
        var oldestFirst = waiting.Select((x, i) => (x, i)).OrderBy(x => x.x.Key, StringComparer.Ordinal).ThenBy(x => x.i).Select(x => x.x.Task).ToList();
        var take = Math.Max(0, limit);
        return new PlanCandidates(newestFirst.Take(take).ToList(), tomorrow.Take(take).ToList(), oldestFirst.Take(take).ToList());
    }

    /// <summary>
    /// The smallest set of the day's open, unscheduled (untimed), estimated tasks whose move to tomorrow brings the day back within its
    /// hours. One task is preferred: the smallest that is big enough on its own (the later one on a tie). Otherwise the fewest tasks,
    /// largest first, with the last pick swapped for the smallest that still covers the overflow; if even all are not enough, all of them.
    /// Empty when the day is not over. The result keeps the given order.
    /// </summary>
    public static List<JsonObject> OverflowFix(IEnumerable<JsonObject> tasks, TodayRing ring, DateOnly day, TimeZoneInfo zone)
    {
        var over = ring.OverMinutes;
        if (over <= 0) return new();
        var key = TaskPlanner.DayKey(day);
        var candidates = tasks.Select((task, offset) => (Offset: offset, Task: task, Minutes: Row.DurationMinutes(task) ?? 0))
            .Where(x => Planning.Eligible(x.Task) && TaskPlanner.PlannedDay(x.Task, zone) == key && x.Minutes > 0 && !IsTimed(x.Task, zone) && x.Task.StrOr("due_time").Length == 0).ToList();
        if (candidates.Count == 0) return new();
        static List<JsonObject> InOrder(IEnumerable<(int Offset, JsonObject Task, int Minutes)> picks) => picks.OrderBy(p => p.Offset).Select(p => p.Task).ToList();
        static (int Offset, JsonObject Task, int Minutes)? SmallestLater(IEnumerable<(int Offset, JsonObject Task, int Minutes)> items)
        {
            (int Offset, JsonObject Task, int Minutes)? best = null;
            foreach (var x in items)
                if (best is null || (x.Minutes == best.Value.Minutes ? x.Offset > best.Value.Offset : x.Minutes < best.Value.Minutes)) best = x;
            return best;
        }
        if (SmallestLater(candidates.Where(c => c.Minutes >= over)) is { } single) return new() { single.Task };
        var largest = candidates.OrderByDescending(c => c.Minutes).ThenByDescending(c => c.Offset).ToList();
        var picks = new List<(int Offset, JsonObject Task, int Minutes)>(); var total = 0;
        foreach (var candidate in largest) { if (total >= over) break; picks.Add(candidate); total += candidate.Minutes; }
        if (total < over) return InOrder(picks);
        // Same count, less moved: swap the last pick for the smallest unpicked task that still covers the overflow.
        var last = picks[^1]; picks.RemoveAt(picks.Count - 1); total -= last.Minutes;
        var chosen = new HashSet<int>(picks.Select(p => p.Offset));
        var swap = SmallestLater(candidates.Where(c => !chosen.Contains(c.Offset) && total + c.Minutes >= over)) ?? last;
        picks.Add(swap);
        return InOrder(picks);
    }

    static string Quoted(JsonObject task) => "“" + (Row.Title(task).Length == 0 ? "Untitled task" : Row.Title(task)) + "”";

    /// <summary>"Move “A” to tomorrow?", "Move “A” and “B” to tomorrow?", "Move 3 tasks to tomorrow?"; null when there is nothing to move.</summary>
    public static string? OverflowSuggestion(IReadOnlyList<JsonObject> tasks) => tasks.Count switch
    {
        0 => null,
        1 => $"Move {Quoted(tasks[0])} to tomorrow?",
        2 => $"Move {Quoted(tasks[0])} and {Quoted(tasks[1])} to tomorrow?",
        _ => $"Move {tasks.Count} tasks to tomorrow?",
    };

    /// <summary>The toast after Fix it: "Moved “A” to tomorrow" or "Moved 2 tasks to tomorrow".</summary>
    public static string OverflowFixToast(IReadOnlyList<JsonObject> tasks)
        => tasks.Count == 1 ? $"Moved {Quoted(tasks[0])} to tomorrow" : $"Moved {tasks.Count} tasks to tomorrow";
}

/// <summary>One task's share of the Today header ring: its project colour, sized by its estimate.</summary>
public sealed record RingSegment(string Id, string ProjectId, int Minutes, bool Done, double Start, double Length);

/// <summary>
/// Today's header: a ring whose segments are the day's estimated tasks (done ones at full colour, open ones as a tint) on a track that
/// stands for free capacity, beside "4h 10m of 6h".
/// </summary>
public sealed record TodayRing
{
    /// <summary>Segments clockwise from 12 o'clock.</summary>
    public List<RingSegment> Segments { get; init; } = new();
    /// <summary>Estimated minutes of the day's tasks, open and done.</summary>
    public int PlannedMinutes { get; init; }
    /// <summary>Estimated minutes already done.</summary>
    public int DoneMinutes { get; init; }
    /// <summary>Free minutes.</summary>
    public int FreeMinutes { get; init; }
    /// <summary>Working hours exist for this day.</summary>
    public bool HasWorkingHours { get; init; }
    /// <summary>Tasks planned for the day.</summary>
    public int TaskCount { get; init; }
    /// <summary>Tasks done.</summary>
    public int DoneCount { get; init; }
    /// <summary>Tasks without an estimate.</summary>
    public int UnestimatedCount { get; init; }

    /// <summary>"4h 10m".</summary>
    public string Figure => DayPlan.Duration(PlannedMinutes);
    /// <summary>"of 6h", or null without working hours.</summary>
    public string? Capacity => HasWorkingHours ? "of " + DayPlan.Duration(FreeMinutes) : null;
    /// <summary>Planned beyond free, with working hours.</summary>
    public bool IsOver => HasWorkingHours && PlannedMinutes > FreeMinutes;
    /// <summary>The part of the circle no task covers (free time not yet planned), as a start and length in fractions of the circle.</summary>
    public (double Start, double Length) Remainder
    {
        get
        {
            var end = Math.Min(1, Segments.Count == 0 ? 0 : Segments[^1].Start + Segments[^1].Length);
            return (end, Math.Max(0, 1 - end));
        }
    }
    /// <summary>Where a task's segment is centred, as a fraction of the circle clockwise from 12 o'clock; null when absent.</summary>
    public double? Midpoint(string id) => Segments.FirstOrDefault(s => s.Id == id) is { } s ? s.Start + s.Length / 2 : null;
    /// <summary>Minutes planned beyond the free time; zero without working hours.</summary>
    public int OverMinutes => HasWorkingHours ? Math.Max(0, PlannedMinutes - FreeMinutes) : 0;
    /// <summary>The overflow as a fraction of the free time, 0..1.</summary>
    public double OverflowFraction => HasWorkingHours && FreeMinutes > 0 ? Math.Min(1, (double)OverMinutes / FreeMinutes) : (OverMinutes > 0 ? 1 : 0);
    /// <summary>The same ring without its segments (a day off draws only the dashed outline).</summary>
    public TodayRing Outline => this with { Segments = new List<RingSegment>() };
    /// <summary>One VoiceOver label carrying every figure the ring shows.</summary>
    public string AccessibilityLabel => AccessibilityLabelFor("Today");

    /// <summary>The same label for another day or period.</summary>
    public string AccessibilityLabelFor(string name, bool reportsOver = false)
    {
        var text = $"{name}: {DayPlan.Spoken(PlannedMinutes)} planned";
        text += HasWorkingHours ? $" of {DayPlan.Spoken(FreeMinutes)} free" : ". Working hours not set";
        if (reportsOver && OverMinutes > 0) text += $", {DayPlan.Spoken(OverMinutes)} over";
        if (DoneMinutes > 0) text += $", {DayPlan.Spoken(DoneMinutes)} done";
        if (TaskCount > 0) text += $". {DoneCount} of {TaskCount} " + (TaskCount == 1 ? "task" : "tasks") + " done";
        if (UnestimatedCount > 0) text += UnestimatedCount == 1 ? ", 1 without an estimate" : $", {UnestimatedCount} without estimates";
        return text;
    }

    /// <summary>
    /// This ring with one more task appended as the last segment, rescaled exactly as <see cref="DayPlan.Ring"/> would: the larger
    /// of free and planned time (planned alone without working hours). Zero or null minutes add nothing.
    /// </summary>
    public TodayRing Adding(string id, string projectId, int? minutes)
    {
        if (minutes is not { } m || m <= 0) return this;
        var copy = this with { PlannedMinutes = PlannedMinutes + m, TaskCount = TaskCount + 1 };
        var whole = HasWorkingHours ? Math.Max(FreeMinutes, copy.PlannedMinutes) : copy.PlannedMinutes;
        if (whole <= 0) return copy;
        var cursor = 0.0;
        var segments = new List<RingSegment>();
        foreach (var segment in Segments.Append(new RingSegment(id, projectId, m, false, 0, 0)))
        {
            var length = (double)segment.Minutes / whole;
            segments.Add(segment with { Start = cursor, Length = length });
            cursor += length;
        }
        return copy with { Segments = segments };
    }

    /// <inheritdoc/>
    public bool Equals(TodayRing? o) => o is not null && PlannedMinutes == o.PlannedMinutes && DoneMinutes == o.DoneMinutes && FreeMinutes == o.FreeMinutes
        && HasWorkingHours == o.HasWorkingHours && TaskCount == o.TaskCount && DoneCount == o.DoneCount && UnestimatedCount == o.UnestimatedCount && Segments.SequenceEqual(o.Segments);
    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(PlannedMinutes, DoneMinutes, FreeMinutes, HasWorkingHours, TaskCount, Segments.Count);
}

/// <summary>What an Upcoming day header says beside its ring: a bold lead and a secondary rest.</summary>
public sealed record DayFigure(string Lead, bool LeadIsAlert, string Rest)
{
    /// <summary>Lead followed by rest.</summary>
    public string Text => Lead + Rest;
}

/// <summary>One project's estimated work due this week: the whole circle with the done part lit.</summary>
public sealed record ProjectWeekRing(TodayRing Ring, int PlannedMinutes, int DoneMinutes, int WeekPlannedMinutes)
{
    /// <summary>"1h 30m", the done part.</summary>
    public string Figure => DayPlan.Duration(DoneMinutes);
    /// <summary>"of 5h 45m this week".</summary>
    public string Rest => $"of {DayPlan.Duration(PlannedMinutes)} this week";
    /// <summary>The project's share of the planned week.</summary>
    public double Share => WeekPlannedMinutes > 0 ? (double)PlannedMinutes / WeekPlannedMinutes : 0;
    /// <summary>"About a third of your planned week"; null when the week has no planned time.</summary>
    public string? ShareLine
    {
        get
        {
            if (WeekPlannedMinutes <= 0 || PlannedMinutes <= 0) return null;
            var s = Share;
            var phrase = s < 0.08 ? "A small part of" : s < 0.15 ? "About a tenth of" : s < 0.225 ? "About a fifth of" : s < 0.29 ? "About a quarter of"
                : s < 0.4 ? "About a third of" : s < 0.57 ? "About half of" : s < 0.71 ? "About two thirds of" : s < 0.8 ? "About three quarters of"
                : s < 0.95 ? "Most of" : s < 1 ? "Nearly all of" : "All of";
            return phrase + " your planned week";
        }
    }
    /// <summary>VoiceOver text.</summary>
    public string AccessibilityLabel => $"This week: {DayPlan.Spoken(DoneMinutes)} done of {DayPlan.Spoken(PlannedMinutes)}" + (ShareLine is { } l ? ". " + l : "");
}

/// <summary>Upcoming's quiet days: a run of two or more empty days reads as one line instead of repeating "Nothing planned".</summary>
public static class UpcomingDayRuns
{
    /// <summary>A rendered item.</summary>
    public abstract record Item;
    /// <summary>A day with its own header.</summary>
    public sealed record Day(string Key) : Item;
    /// <summary>Consecutive empty days: first and last day keys and how many days.</summary>
    public sealed record Quiet(string First, string Last, int Count) : Item;

    /// <summary>
    /// Folds runs of at least <paramref name="minimumRun"/> consecutive empty days. Days in <paramref name="keeping"/> (today) are never folded.
    /// </summary>
    public static List<Item> Collapse(IEnumerable<(string Day, bool IsEmpty)> days, ISet<string>? keeping = null, int minimumRun = 2)
    {
        keeping ??= new HashSet<string>();
        var items = new List<Item>(); var run = new List<string>();
        void Flush()
        {
            if (run.Count >= minimumRun) items.Add(new Quiet(run[0], run[^1], run.Count));
            else items.AddRange(run.Select(d => (Item)new Day(d)));
            run = new();
        }
        foreach (var entry in days)
        {
            if (entry.IsEmpty && !keeping.Contains(entry.Day)) run.Add(entry.Day);
            else { Flush(); items.Add(new Day(entry.Day)); }
        }
        Flush();
        return items;
    }
}

/// <summary>What the Today hero says to the right of its ring: a figure over one quieter line.</summary>
public sealed record DayHeroFigure(DayFigure Figure, string Meta)
{
    /// <summary>An empty day (no estimates) has no figure.</summary>
    public bool IsEmpty => Figure.Text.Length == 0;
}

/// <summary>The figures a drag over the ring previews.</summary>
public sealed record RingDropPreview(TodayRing Ring, string? GhostId, int? AddedMinutes, string Tooltip, DayHeroFigure Hero);

/// <summary>Candidates for Plan your day's tray, under three headings.</summary>
public sealed class PlanCandidates
{
    /// <summary>"Inbox": unscheduled work added recently, newest first.</summary>
    public List<JsonObject> Inbox { get; }
    /// <summary>"Tomorrow": planned for tomorrow, in the given order.</summary>
    public List<JsonObject> Tomorrow { get; }
    /// <summary>"Waiting a while": undated or overdue for long, oldest first.</summary>
    public List<JsonObject> Waiting { get; }
    /// <summary>Creates the three groups.</summary>
    public PlanCandidates(List<JsonObject> inbox, List<JsonObject> tomorrow, List<JsonObject> waiting) { Inbox = inbox; Tomorrow = tomorrow; Waiting = waiting; }
    /// <summary>True when every group is empty.</summary>
    public bool IsEmpty => Inbox.Count == 0 && Tomorrow.Count == 0 && Waiting.Count == 0;
    /// <summary>Inbox, tomorrow and waiting together.</summary>
    public List<JsonObject> All => Inbox.Concat(Tomorrow).Concat(Waiting).ToList();
}
