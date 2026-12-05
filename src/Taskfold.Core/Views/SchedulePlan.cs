using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// "Schedule my day": a proposal for one day built from the fit below, held as plain values until the user applies it
/// (Swift <c>SchedulePlan</c>). Blocks sit inside working hours on the five-minute grid with at least <see cref="Buffer"/>
/// minutes to every meeting and every task that already has a time; moves snap to five minutes and stay inside working hours;
/// overlaps are flagged, never blocked; Re-fit keeps blocks that start before a time and places the rest again.
/// </summary>
public sealed class SchedulePlan
{
    /// <summary>Minutes kept free before and after anything already in the day.</summary>
    public const int Buffer = DayPlan.Buffer;
    /// <summary>Placement grid in minutes.</summary>
    public const int Grid = DayPlan.Grid;
    /// <summary>Evening tasks, when placed, end no later than this minute of the day.</summary>
    public const int EveningEndMinute = DayPlan.EveningEndMinute;

    /// <summary>One proposed block.</summary>
    public sealed record Block(string TaskId, DateTimeOffset Start, DateTimeOffset End)
    {
        /// <summary>Whole minutes (rounded, never negative).</summary>
        public int Minutes => Math.Max(0, (int)Math.Round((End - Start).TotalMinutes, MidpointRounding.AwayFromZero));
        /// <summary>The span.</summary>
        public PlanInterval Interval => new(Start, End > Start ? End : Start);
    }

    /// <summary>A block that runs into a meeting (<see cref="EventId"/>/<see cref="EventTitle"/>) or into another block (<see cref="BlockTaskId"/>).</summary>
    public sealed record Overlap(string TaskId, string? EventId, string? EventTitle, string? BlockTaskId)
    {
        /// <summary>True when the other party is a meeting.</summary>
        public bool WithEvent => EventId is not null;
    }

    /// <summary>State of the proposal.</summary>
    public enum PlanState { Proposal, NothingFits, NeedsEstimates, NothingToPlan }

    /// <summary>Totals of a proposal.</summary>
    public sealed record Summary(int BlockCount, int TotalMinutes, DateTimeOffset? Finish, int FreeMinutes);

    /// <summary>What the proposal was built against.</summary>
    public sealed record PlanContext(DateOnly Day, WorkingHours? Hours, IReadOnlyList<PlannerEvent> Events, DateTimeOffset? Earliest, TimeZoneInfo Zone);

    /// <summary>Blocks in chronological order.</summary>
    public List<Block> Blocks { get; private set; } = new();
    /// <summary>Tasks that did not fit, input order.</summary>
    public List<DayPlanUnplaced> DidntFit { get; private set; } = new();
    /// <summary>Tasks the user took out; Re-fit keeps them out.</summary>
    public List<string> Removed { get; private set; } = new();
    /// <summary>The inputs of the proposal.</summary>
    public PlanContext Context { get; private set; } = null!;

    SchedulePlan Copy() => new() { Blocks = Blocks.ToList(), DidntFit = DidntFit.ToList(), Removed = Removed.ToList(), Context = Context };

    static int ChronologicalOrder(Block a, Block b) => a.Start == b.Start ? string.CompareOrdinal(a.TaskId, b.TaskId) : a.Start.CompareTo(b.Start);

    // ---- Build ----

    /// <summary>Builds a proposal for <paramref name="day"/>. <paramref name="eveningIds"/> are This Evening tasks (kept untimed unless <paramref name="placeEvening"/>).</summary>
    public static SchedulePlan Make(IEnumerable<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, DateOnly day, WorkingHours? hours, TimeZoneInfo zone,
        IReadOnlySet<string>? eveningIds = null, bool placeEvening = false, DateTimeOffset? notBefore = null)
    {
        var todays = TodayTasks(tasks, Civil.Key(day), zone);
        var fit = DayPlan.Fit(todays, events, day, hours, zone, eveningIds?.ToHashSet(), placeEvening, notBefore, Buffer);
        return new SchedulePlan
        {
            Blocks = fit.Placements.Select(p => new Block(p.TaskId, p.Start, p.End)).ToList(), DidntFit = fit.DidntFit, Removed = new(),
            Context = new PlanContext(day, hours, events, notBefore, zone),
        };
    }

    /// <summary>Open, ordinary, top-level work planned for the day (headings, legacy checklist children and completed tasks never enter).</summary>
    public static List<JsonObject> TodayTasks(IEnumerable<JsonObject> tasks, string day, TimeZoneInfo zone) => DayPlan.TodayTasks(tasks, day, zone);

    // ---- Editing ----

    /// <summary>A block's start snapped to the five-minute grid and kept inside working hours (or the day); null when the block does not exist.</summary>
    public DateTimeOffset? ClampedStart(string taskId, DateTimeOffset proposed)
    {
        var block = Blocks.FirstOrDefault(b => b.TaskId == taskId);
        if (block is null) return null;
        var bounds = PlannerClock.Bounds(Context.Day, Context.Zone);
        var window = Context.Hours?.Interval(Context.Day, Context.Zone) ?? bounds;
        double step = Grid * 60, length = (block.End - block.Start).TotalSeconds, origin = 0;
        var o = bounds.Start;
        double Secs(DateTimeOffset t) => (t - o).TotalSeconds;
        var snapped = o.AddSeconds(Math.Round(Secs(proposed) / step, MidpointRounding.ToEven) * step);
        var lowest = DayPlan.RoundedUp(window.Start, o);
        var highest = o.AddSeconds(Math.Floor((Secs(window.End) - length) / step) * step);
        _ = origin;
        if (highest < lowest) return lowest;
        return snapped < lowest ? lowest : snapped > highest ? highest : snapped;
    }

    /// <summary>Moves a block (snapped and clamped); unknown ids return this plan unchanged.</summary>
    public SchedulePlan Moving(string taskId, DateTimeOffset start)
    {
        var index = Blocks.FindIndex(b => b.TaskId == taskId);
        if (index < 0 || ClampedStart(taskId, start) is not { } target) return this;
        var copy = Copy(); var length = Blocks[index].End - Blocks[index].Start;
        copy.Blocks[index] = Blocks[index] with { Start = target, End = target + length };
        copy.Blocks.Sort(ChronologicalOrder);
        return copy;
    }

    /// <summary>Arrow-key nudge by minutes (15 by default in the UI).</summary>
    public SchedulePlan Moving(string taskId, int byMinutes)
        => Blocks.FirstOrDefault(b => b.TaskId == taskId) is { } b ? Moving(taskId, b.Start.AddMinutes(byMinutes)) : this;

    /// <summary>Takes a block out of the proposal; Re-fit keeps it out.</summary>
    public SchedulePlan Removing(string taskId)
    {
        if (!Blocks.Any(b => b.TaskId == taskId)) return this;
        var copy = Copy(); copy.Blocks.RemoveAll(b => b.TaskId == taskId);
        if (!copy.Removed.Contains(taskId)) copy.Removed.Add(taskId);
        return copy;
    }

    /// <summary>The same blocks against a different list of meetings.</summary>
    public SchedulePlan WithEvents(IReadOnlyList<PlannerEvent> events) { var c = Copy(); c.Context = Context with { Events = events }; return c; }

    /// <summary>Re-fits the rest of the day: blocks starting before <paramref name="time"/> stay, everything else is placed again at or after it.</summary>
    public SchedulePlan Refitted(DateTimeOffset time, IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent>? events = null, IReadOnlySet<string>? eveningIds = null, bool placeEvening = false)
    {
        var meetings = events ?? Context.Events;
        var kept = Blocks.Where(b => b.Start < time).ToList();
        var skip = kept.Select(b => b.TaskId).Concat(Removed).ToHashSet();
        var todays = TodayTasks(tasks, Civil.Key(Context.Day), Context.Zone).Where(t => !skip.Contains(t.Id())).ToList();
        var titles = new Dictionary<string, string>(); foreach (var t in tasks) titles.TryAdd(t.Id(), t.StrOr("title"));
        var held = kept.Select(b => new PlannerEvent("block:" + b.TaskId, "taskfold", titles.GetValueOrDefault(b.TaskId) ?? "Block", "Calendar", b.Start, b.End)).ToList();
        var earliest = Context.Earliest is { } e && e > time ? e : time;
        var fit = DayPlan.Fit(todays, meetings.Concat(held).ToList(), Context.Day, Context.Hours, Context.Zone, eveningIds?.ToHashSet(), placeEvening, earliest, Buffer);
        var copy = Copy();
        copy.Blocks = kept.Concat(fit.Placements.Select(p => new Block(p.TaskId, p.Start, p.End))).ToList(); copy.Blocks.Sort(ChronologicalOrder);
        copy.DidntFit = fit.DidntFit; copy.Context = Context with { Events = meetings, Earliest = earliest };
        return copy;
    }

    // ---- Overlaps ----

    /// <summary>Every block that runs into a timed meeting or another block (all-day events never count).</summary>
    public static List<Overlap> OverlapsOf(IReadOnlyList<Block> blocks, IEnumerable<PlannerEvent> events)
    {
        var timed = events.Where(e => !e.AllDay && e.End > e.Start).ToList(); var result = new List<Overlap>();
        var ordered = blocks.ToList(); ordered.Sort(ChronologicalOrder);
        foreach (var block in ordered.Where(b => b.End > b.Start))
        {
            foreach (var e in timed.Where(e => block.Start < e.End && block.End > e.Start)) result.Add(new Overlap(block.TaskId, e.Id, e.Title, null));
            foreach (var o in ordered.Where(o => o.TaskId != block.TaskId && o.End > o.Start && block.Start < o.End && block.End > o.Start)) result.Add(new Overlap(block.TaskId, null, null, o.TaskId));
        }
        return result;
    }

    /// <summary>Overlaps of this proposal.</summary>
    public List<Overlap> Overlaps => OverlapsOf(Blocks, Context.Events);

    /// <summary>Whether the block overlaps anything.</summary>
    public bool IsFlagged(string taskId) => Overlaps.Any(o => o.TaskId == taskId);

    /// <summary>"Overlaps Vendor call · Re-fit"; null when nothing overlaps.</summary>
    public static string? Notice(IReadOnlyList<Overlap> overlaps)
    {
        var titles = new List<string>();
        foreach (var o in overlaps) if (o.EventTitle is { } t && !titles.Contains(t)) titles.Add(t);
        return titles.Count switch
        {
            0 => overlaps.Count == 0 ? null : "Blocks overlap · Re-fit",
            1 => $"Overlaps {titles[0]} · Re-fit",
            2 => $"Overlaps {titles[0]} and {titles[1]} · Re-fit",
            _ => $"Overlaps {titles[0]} and {titles.Count - 1} more · Re-fit",
        };
    }

    /// <summary>Notice for this proposal.</summary>
    public string? OverlapNotice => Notice(Overlaps);

    // ---- Summary and state ----

    /// <summary>Totals: blocks, minutes, finish and working time left from the earliest allowed start.</summary>
    public Summary Totals
    {
        get
        {
            int total = Blocks.Sum(b => b.Minutes), free = 0;
            if (Context.Hours?.Interval(Context.Day, Context.Zone) is { } window)
            {
                if (Context.Earliest is { } earliest && earliest > window.Start) window = new PlanInterval(earliest < window.End ? earliest : window.End, window.End);
                var busy = Context.Events.Where(e => !e.AllDay && e.End > e.Start).Select(e => e.Interval).Concat(Blocks.Select(b => b.Interval));
                free = Math.Max(0, (int)Math.Round(window.Duration / 60, MidpointRounding.AwayFromZero) - TaskPlanner.UnionMinutes(busy, window));
            }
            return new Summary(Blocks.Count, total, Blocks.Count == 0 ? null : Blocks.Max(b => b.End), free);
        }
    }

    /// <summary>The state of the proposal.</summary>
    public PlanState State => Blocks.Count > 0 ? PlanState.Proposal : DidntFit.Count == 0 ? PlanState.NothingToPlan : DidntFit.All(d => d.Reason == DayPlanSkip.NoEstimate) ? PlanState.NeedsEstimates : PlanState.NothingFits;

    /// <summary>"HH:mm" in the plan's zone.</summary>
    public string Clock(DateTimeOffset date) => TimeZoneInfo.ConvertTime(date, Context.Zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>"1h 30m", "45m", "2h".</summary>
    public static string Duration(int minutes)
    {
        minutes = Math.Max(0, minutes); int h = minutes / 60, m = minutes % 60;
        return h == 0 ? $"{m}m" : m == 0 ? $"{h}h" : $"{h}h {m}m";
    }

    /// <summary>"Proposed: 5 blocks · 3h 45m · done by 16:45 · 45m free left", or the empty-state line.</summary>
    public string Headline
    {
        get
        {
            switch (State)
            {
                case PlanState.Proposal:
                    var s = Totals;
                    var parts = new List<string> { s.BlockCount == 1 ? "1 block" : $"{s.BlockCount} blocks", Duration(s.TotalMinutes) };
                    if (s.Finish is { } f) parts.Add($"done by {Clock(f)}");
                    parts.Add($"{Duration(s.FreeMinutes)} free left");
                    return "Proposed: " + string.Join(" · ", parts);
                case PlanState.NothingFits: return "No free time left today";
                case PlanState.NeedsEstimates: var n = DidntFit.Count; return n == 1 ? "Add an estimate to 1 task first" : $"Add estimates to {n} tasks first";
                default: return "Nothing to schedule today";
            }
        }
    }

    // ---- Apply ----

    /// <summary>The proposal as a fit.</summary>
    public DayPlanFit AsFit
    {
        get
        {
            var fit = new DayPlanFit();
            fit.Placements.AddRange(Blocks.Select(b => new DayPlanPlacement(b.TaskId, b.Start, b.Minutes)));
            fit.DidntFit.AddRange(DidntFit);
            return fit;
        }
    }

    /// <summary>The task fields Apply writes, one entry per block; a start that cannot be stored (an ambiguous clock time) is skipped.</summary>
    public List<(JsonObject Task, JsonObject Fields)> Changes(IEnumerable<JsonObject> tasks) => DayPlan.FieldChanges(AsFit, tasks, Context.Zone);

    /// <summary>Task fields for every placement of a fit.</summary>
    public static List<(JsonObject Task, JsonObject Fields)> FieldChanges(DayPlanFit fit, IEnumerable<JsonObject> tasks, TimeZoneInfo zone) => DayPlan.FieldChanges(fit, tasks, zone);

    /// <summary>The task rows as they will be after the fit.</summary>
    public static List<JsonObject> Applying(DayPlanFit fit, IEnumerable<JsonObject> tasks, TimeZoneInfo zone) => DayPlan.Applying(fit, tasks, zone);
}
