using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A start (to the minute) and a length in minutes: the part of an event or a task that the link keeps in step.</summary>
public readonly record struct LinkSlot
{
    /// <summary>The start, rounded to the minute.</summary>
    public DateTimeOffset Start { get; }
    /// <summary>The length, 1 minute to 7 days.</summary>
    public int Minutes { get; }
    /// <summary>The end.</summary>
    public DateTimeOffset End => Start.AddMinutes(Minutes);

    /// <summary>A slot from a start and a length.</summary>
    public LinkSlot(DateTimeOffset start, int minutes)
    {
        var ticks = (start.UtcTicks + TimeSpan.TicksPerSecond * 30) / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute;
        Start = new DateTimeOffset(ticks, TimeSpan.Zero);
        Minutes = Math.Min(10080, Math.Max(1, minutes));
    }

    /// <summary>A slot from a start and an end.</summary>
    public LinkSlot(DateTimeOffset start, DateTimeOffset end) : this(start, (int)Math.Round((end - start).TotalMinutes, MidpointRounding.AwayFromZero)) { }
}

/// <summary>What Taskfold last wrote for one event.</summary>
public sealed record LinkWritten(string TaskId, string Title, DateTimeOffset Start, DateTimeOffset End)
{
    /// <summary>The written span as a slot.</summary>
    public LinkSlot Slot => new(Start, End);
    /// <summary>From a block.</summary>
    public static LinkWritten Of(TaskBlock b) => new(b.TaskId, b.Title, b.Start, b.End);
    /// <summary>From an event.</summary>
    public static LinkWritten Of(MarkedEvent e) => new(e.TaskId, e.Title, e.Start, e.End);
}

/// <summary>Event identifier to what Taskfold last wrote there. One per device; never synced. Immutable: every change makes a new ledger.</summary>
public sealed class LinkLedger : IEquatable<LinkLedger>
{
    /// <summary>The empty ledger.</summary>
    public static LinkLedger Empty { get; } = new(new Dictionary<string, LinkWritten>());

    /// <summary>The entries.</summary>
    public IReadOnlyDictionary<string, LinkWritten> Entries { get; }

    /// <summary>Creates a ledger.</summary>
    public LinkLedger(IReadOnlyDictionary<string, LinkWritten> entries) => Entries = new Dictionary<string, LinkWritten>(entries);

    /// <summary>A copy with the changes applied.</summary>
    public LinkLedger With(Action<Dictionary<string, LinkWritten>> change) { var copy = new Dictionary<string, LinkWritten>(Entries); change(copy); return new LinkLedger(copy); }

    /// <summary>
    /// The ledger after the platform applied <paramref name="plan"/>: creates and updates record what was written, deletes forget, and an
    /// unchanged event with no entry yet is recorded as the baseline.
    /// </summary>
    public LinkLedger Recording(BlockPlan plan, IReadOnlyList<TaskBlock> desired, IReadOnlyDictionary<string, string> created)
        => With(next =>
        {
            var wanted = new Dictionary<string, TaskBlock>();
            foreach (var b in desired) wanted.TryAdd(b.TaskId, b);
            foreach (var identifier in plan.Deletes) next.Remove(identifier);
            foreach (var update in plan.Updates) next[update.Identifier] = LinkWritten.Of(update.Block);
            foreach (var (taskId, identifier) in created) if (wanted.TryGetValue(taskId, out var block)) next[identifier] = LinkWritten.Of(block);
            foreach (var (taskId, identifier) in plan.Keep) if (!next.ContainsKey(identifier) && wanted.TryGetValue(taskId, out var block)) next[identifier] = LinkWritten.Of(block);
        });

    /// <inheritdoc/>
    public bool Equals(LinkLedger? other) => other is not null && Entries.Count == other.Entries.Count && Entries.All(e => other.Entries.TryGetValue(e.Key, out var o) && o == e.Value);
    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as LinkLedger);
    /// <inheritdoc/>
    public override int GetHashCode() => Entries.Count;

    /// <summary>The stored form.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        foreach (var (id, w) in Entries.OrderBy(e => e.Key, StringComparer.Ordinal))
            o[id] = new JsonObject { ["task"] = w.TaskId, ["title"] = w.Title, ["start"] = w.Start.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), ["end"] = w.End.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) };
        return o;
    }

    /// <summary>Reads the stored form. Unreadable entries are dropped.</summary>
    public static LinkLedger FromJson(JsonNode? node)
    {
        var entries = new Dictionary<string, LinkWritten>();
        if (node is JsonObject o)
            foreach (var (id, value) in o)
            {
                if (value is not JsonObject w || w.Str("task") is not { Length: > 0 } task) continue;
                if (!DateTimeOffset.TryParse(w.Str("start"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var s)
                    || !DateTimeOffset.TryParse(w.Str("end"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var e)) continue;
                entries[id] = new LinkWritten(task, w.Str("title") ?? "", s, e);
            }
        return new LinkLedger(entries);
    }
}

/// <summary>What changed on a task because of its event.</summary>
public enum LinkActionKind { Moved, Resized, Unscheduled }

/// <summary>A change to one task, as plain values. <see cref="Fields"/> are the columns to write; <see cref="Previous"/> holds their values before.</summary>
public sealed record LinkAction(LinkActionKind Kind, string TaskId, string Title, string EventIdentifier, JsonObject Fields, JsonObject Previous, string Message);

/// <summary>The result of comparing events with tasks.</summary>
public sealed record LinkReconciliation(IReadOnlyList<LinkAction> Actions, LinkLedger Ledger)
{
    /// <summary>True when no task changes.</summary>
    public bool IsEmpty => Actions.Count == 0;

    /// <summary>One toast for the whole group: the single action's message, or a count.</summary>
    public string? Message => Actions.Count switch { 0 => null, 1 => Actions[0].Message, var n => $"Updated {n} tasks from Calendar" };
}

/// <summary>
/// The two-way half of "Time blocks in Calendar": reading changes made to Taskfold's marked events back into tasks. Pure; ported from the
/// Mac's <c>CalendarLink</c>. The app reads the marked events, calls <see cref="Reconcile"/>, applies the returned plain-value actions as one
/// undo group, and then runs the task-to-event sync, which finds nothing left to write.
/// <list type="bullet">
/// <item>Echo loops: the ledger remembers what Taskfold last wrote per event. An event that still matches produces no task change.</item>
/// <item>An event moved or resized elsewhere updates the task's start and duration (never its title or notes).</item>
/// <item>An event deleted elsewhere unschedules the task: it keeps its date and estimate, loses its time, and is never deleted. Completed tasks are left alone.</item>
/// <item>If the task changed in Taskfold after the last write, the task wins and the next sync rewrites the event.</item>
/// <item>Idempotent: a change already present on the task yields no action, so two devices that see the same change converge.</item>
/// <item>Call it only after a successful read; a missing read is never a deletion. Events outside the window are never treated as deleted.</item>
/// </list>
/// </summary>
public static class CalendarLink
{
    static readonly string[] UnscheduleKeys = ["due_time", "time_zone", "scheduled_at"];

    /// <summary>The task's start and estimate, or null when either is missing.</summary>
    public static LinkSlot? SlotOf(JsonObject task, TimeZoneInfo zone)
        => TaskPlanning.Start(task, zone) is { } start && Row.DurationMinutes(task) is { } minutes ? new LinkSlot(start, minutes) : null;

    static string PlainTitle(JsonObject task) { var t = task.StrOr("title").Trim(); return t.Length == 0 ? CalendarBlocks.Untitled : t; }

    /// <summary>Compares the marked events with the tasks and the ledger.</summary>
    /// <param name="events">Marked events read from the chosen calendar over <paramref name="window"/>.</param>
    /// <param name="window">The span that was read. A missing event is only a deletion inside it.</param>
    public static LinkReconciliation Reconcile(IReadOnlyList<JsonObject> tasks, IReadOnlyList<MarkedEvent> events, LinkLedger ledger, PlanInterval window, TimeZoneInfo zone)
    {
        var byId = new Dictionary<string, JsonObject>();
        foreach (var t in tasks) byId.TryAdd(t.Id(), t);
        var next = new Dictionary<string, LinkWritten>(ledger.Entries);
        var actions = new List<LinkAction>();
        var grouped = events.GroupBy(e => e.TaskId).ToDictionary(g => g.Key, g => g.ToList());
        var present = events.Select(e => e.Identifier).ToHashSet();

        // Moved or resized.
        foreach (var taskId in grouped.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!byId.TryGetValue(taskId, out var task) || !Row.MayComplete(task)) continue;
            var list = grouped[taskId]; list.Sort(CalendarBlocks.SurvivesFirst);
            var ev = list[0];
            var seen = new LinkSlot(ev.Start, ev.End);
            var current = SlotOf(task, zone);
            if (!ledger.Entries.TryGetValue(ev.Identifier, out var written))
            {
                // No baseline on this device: record it when the task agrees, otherwise the task is the truth.
                if (current == seen) next[ev.Identifier] = LinkWritten.Of(ev);
                continue;
            }
            if (written.Slot == seen) continue;                                             // Our own write, or an edit that left time alone.
            if (current == seen) { next[ev.Identifier] = LinkWritten.Of(ev); continue; }    // Another device got there first.
            if (current is not { } now || now != written.Slot) continue;                    // The task changed here since: the task wins.
            if (Moved(task, ev, now, seen, zone) is not { } action) continue;
            actions.Add(action);
            next[ev.Identifier] = LinkWritten.Of(ev);
        }

        // Deleted elsewhere.
        foreach (var identifier in ledger.Entries.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (present.Contains(identifier)) continue;
            var written = ledger.Entries[identifier];
            var inWindow = written.Start < window.End && written.End > window.Start;
            if (!inWindow) continue;                                                        // Fell out of the read; say nothing.
            next.Remove(identifier);
            if (grouped.ContainsKey(written.TaskId) || !byId.TryGetValue(written.TaskId, out var task) || !Row.MayComplete(task) || Row.Completed(task)
                || SlotOf(task, zone) is not { } current || current != written.Slot) continue;
            var fields = new JsonObject(); var previous = new JsonObject();
            foreach (var key in UnscheduleKeys)
                if (!Row.Eq(task[key], null)) { fields[key] = null; previous[key] = task[key]?.DeepClone(); }
            if (fields.Count == 0) continue;
            var title = PlainTitle(task);
            actions.Add(new LinkAction(LinkActionKind.Unscheduled, task.Id(), title, identifier, fields, previous, $"Unscheduled \u2018{title}\u2019 (event removed)"));
        }
        return new LinkReconciliation(actions, new LinkLedger(next));
    }

    static LinkAction? Moved(JsonObject task, MarkedEvent ev, LinkSlot old, LinkSlot to, TimeZoneInfo zone)
    {
        var startMoved = old.Start != to.Start;
        // An ambiguous clock time (a repeated hour) cannot be stored for a floating task; leave the task alone.
        if (!TaskPlanner.TryFields(task, to.Start, zone, to.Minutes, null, out var all, out _) || all is null) return null;
        var fields = new JsonObject(); var previous = new JsonObject();
        foreach (var (key, value) in all)
            if (!Row.Eq(task[key], value)) { fields[key] = value?.DeepClone(); previous[key] = task[key]?.DeepClone(); }
        if (fields.Count == 0) return null;
        var local = TimeZoneInfo.ConvertTime(to.Start, task.StrOr("time_zone") is { Length: > 0 } id && Civil.Zone(id) is { } z ? z : zone);
        var clock = $"{local.Hour:00}:{local.Minute:00}";
        return new LinkAction(startMoved ? LinkActionKind.Moved : LinkActionKind.Resized, task.Id(), PlainTitle(task), ev.Identifier, fields, previous,
            startMoved ? $"Moved to {clock} from Calendar" : $"Resized to {DayPlan.Duration(to.Minutes)} from Calendar");
    }

    /// <summary>The tasks after the actions (for tests and optimistic updates).</summary>
    public static List<JsonObject> Applying(IEnumerable<LinkAction> actions, IEnumerable<JsonObject> tasks) => Merge(actions.GroupBy(a => a.TaskId).ToDictionary(g => g.Key, g => g.Select(a => a.Fields).ToList()), tasks);

    /// <summary>The tasks with the actions undone.</summary>
    public static List<JsonObject> Undoing(IEnumerable<LinkAction> actions, IEnumerable<JsonObject> tasks) => Merge(actions.GroupBy(a => a.TaskId).ToDictionary(g => g.Key, g => g.Select(a => a.Previous).ToList()), tasks);

    static List<JsonObject> Merge(Dictionary<string, List<JsonObject>> changes, IEnumerable<JsonObject> tasks)
    {
        var result = new List<JsonObject>();
        foreach (var task in tasks)
        {
            var copy = task.Clone();
            if (changes.TryGetValue(task.Id(), out var sets)) foreach (var set in sets) foreach (var (k, v) in set) copy[k] = v?.DeepClone();
            result.Add(copy);
        }
        return result;
    }
}
