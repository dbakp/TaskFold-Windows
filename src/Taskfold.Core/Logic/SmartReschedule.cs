using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Working hours for the reschedule planner (the Swift <c>WorkingHours</c>): minutes of day and Gregorian weekdays (Sunday = 1).</summary>
public sealed record RescheduleWorkingHours(int Start = 540, int End = 1020, IReadOnlySet<int>? WeekdaySet = null)
{
    /// <summary>Working weekdays, default Monday to Friday.</summary>
    public IReadOnlySet<int> Weekdays => WeekdaySet ?? new HashSet<int> { 2, 3, 4, 5, 6 };

    /// <summary>
    /// The working window on a civil day, or null on a day off or invalid hours. Start is the first matching wall
    /// time; an end of 1440 is the real start of the next day, otherwise the last occurrence of a repeated minute.
    /// </summary>
    public (DateTimeOffset Start, DateTimeOffset End)? Interval(DateOnly day, TimeZoneInfo zone)
    {
        if (Start < 0 || End > 1440 || Start >= End || !Weekdays.Contains(Civil.Weekday(day) + 1)) return null;
        var boundsStart = Civil.WallTime(day, 0, 0, zone);
        if (boundsStart is null || Civil.WallTime(day, Start / 60, Start % 60, zone) is not { } start) return null;
        DateTimeOffset? end;
        if (End == 1440) end = Civil.AddDays(day, 1) is { } next ? Civil.WallTime(next, 0, 0, zone) : null;
        else end = Civil.WallTime(day, End / 60, End % 60, zone, lastFold: true);
        if (end is not { } e || e <= start) return null;
        return (start, e);
    }
}

/// <summary>A calendar event as the planner sees it.</summary>
public sealed record RescheduleEvent(string Id, string CalendarId, DateTimeOffset Start, DateTimeOffset End, bool AllDay = false)
{
    /// <summary>Start..max(start, end).</summary>
    public (DateTimeOffset Start, DateTimeOffset End) Interval => (Start, End > Start ? End : Start);
}

/// <summary>
/// Smart reschedule: overdue work spread over the next working days instead of all landing on today.
/// Everything that decides the plan is deterministic and lives here (the optional on-device note generator is not ported).
/// Candidates are open, ordinary, top-level tasks planned before today that the person can edit. Order: priority first,
/// then the nearest deadline, then the oldest date. A task is never placed after its deadline. A recurring task moves only
/// to its next occurrence. A task keeps its time of day (fixed time zones keep their zone).
/// </summary>
public static class SmartReschedule
{
    public const int DefaultWorkingDays = 5;
    public const int ExtendedWorkingDays = 10;
    public const int DefaultEstimateMinutes = 30;
    public const int MaximumTasks = 500;
    public const int MaximumNoteCharacters = 90;

    /// <summary>Why a task stays overdue.</summary>
    public enum Reason { NoRoom, LongerThanAnyDay, AfterDeadline, RecurringBeyondWindow, NoWorkingDays }

    /// <summary>The user-facing message of a <see cref="Reason"/>.</summary>
    public static string Message(this Reason r) => r switch
    {
        Reason.NoRoom => "No free time left",
        Reason.LongerThanAnyDay => "Longer than any free day",
        Reason.AfterDeadline => "Its deadline comes first",
        Reason.RecurringBeyondWindow => "Next repeat is after these days",
        _ => "No working days",
    };

    /// <summary>One task placed on a day.</summary>
    public sealed record Placement(string TaskId, string Day, int Minutes, bool Guessed, int? RepeatSkipped = null, bool AfterDeadline = false)
    {
        /// <summary>A recurring task moved to its next occurrence.</summary>
        public bool IsRecurring => RepeatSkipped is not null;
    }

    /// <summary>A task that stays overdue.</summary>
    public sealed record Unplaced(string TaskId, Reason Reason);

    /// <summary>One day of the plan.</summary>
    public sealed record Day(string DayKey, DateOnly Date, int FreeMinutes, int WorkingMinutes);

    /// <summary>The proposed plan, with the review edits (move, place, exclude).</summary>
    public sealed class Plan : IEquatable<Plan>
    {
        public List<Day> Days { get; set; } = new();
        public List<Placement> Placements { get; set; } = new();
        public List<Unplaced> UnplacedTasks { get; set; } = new();
        /// <summary>Overdue tasks the person cannot edit; never listed or moved.</summary>
        public int ReadOnlyCount { get; set; }
        public int WorkingDays { get; set; }
        public HashSet<string> Excluded { get; set; } = new();

        /// <summary>A deep copy (the Swift plan is a value type).</summary>
        public Plan Copy() => new()
        {
            Days = [.. Days], Placements = [.. Placements], UnplacedTasks = [.. UnplacedTasks], ReadOnlyCount = ReadOnlyCount,
            WorkingDays = WorkingDays, Excluded = [.. Excluded],
        };

        public bool IsEmpty => Placements.Count == 0 && UnplacedTasks.Count == 0;
        public List<Placement> PlacementsOn(string day) => Placements.Where(p => p.Day == day).ToList();
        public int Load(string day) => PlacementsOn(day).Sum(p => p.Minutes);
        public List<Placement> Included(string day) => PlacementsOn(day).Where(p => !Excluded.Contains(p.TaskId)).ToList();
        public int IncludedLoad(string day) => Included(day).Sum(p => p.Minutes);
        public List<Placement> IncludedPlacements => Placements.Where(p => !Excluded.Contains(p.TaskId)).ToList();
        public int IncludedCount => IncludedPlacements.Count;
        public bool IsOver(string day) => Days.FirstOrDefault(d => d.DayKey == day) is { } d && d.WorkingMinutes > 0 && IncludedLoad(day) > d.FreeMinutes;

        /// <summary>Days a task may be moved to by hand. A recurring task stays on its next occurrence.</summary>
        public List<Day> MoveTargets(string taskId)
        {
            var p = Placements.FirstOrDefault(x => x.TaskId == taskId);
            if (p is null || p.IsRecurring) return new List<Day>();
            return Days.Where(d => d.WorkingMinutes > 0).ToList();
        }

        /// <summary>Moves a placement to another working day. False when not allowed.</summary>
        public bool Move(string taskId, string day, string? deadline = null)
        {
            var index = Placements.FindIndex(p => p.TaskId == taskId);
            if (index < 0 || Placements[index].IsRecurring || !Days.Any(d => d.DayKey == day && d.WorkingMinutes > 0)) return false;
            Placements[index] = Placements[index] with { Day = day, AfterDeadline = deadline is { Length: > 0 } && string.CompareOrdinal(day, deadline) > 0 };
            return true;
        }

        /// <summary>Puts a task that did not fit on a day chosen by hand. A recurring task past the window cannot be moved.</summary>
        public bool Place(string taskId, string day, int minutes, bool guessed, string? deadline = null)
        {
            var index = UnplacedTasks.FindIndex(u => u.TaskId == taskId);
            if (index < 0 || UnplacedTasks[index].Reason == Reason.RecurringBeyondWindow || !Days.Any(d => d.DayKey == day && d.WorkingMinutes > 0)) return false;
            UnplacedTasks.RemoveAt(index);
            Placements.Add(new Placement(taskId, day, minutes, guessed, AfterDeadline: deadline is { Length: > 0 } && string.CompareOrdinal(day, deadline) > 0));
            return true;
        }

        /// <summary>Includes or excludes a placed task.</summary>
        public void SetExcluded(string taskId, bool value)
        {
            if (!Placements.Any(p => p.TaskId == taskId)) return;
            if (value) Excluded.Add(taskId); else Excluded.Remove(taskId);
        }

        /// <summary>"3 tasks · 1h 30m", or "No tasks".</summary>
        public string Summary(string day)
        {
            var items = Included(day);
            if (items.Count == 0) return "No tasks";
            return $"{(items.Count == 1 ? "1 task" : $"{items.Count} tasks")} · {Duration(IncludedLoad(day))}";
        }

        /// <summary>"Thursday, 3 tasks, 2 hours of 5 hours free".</summary>
        public string Accessibility(string day)
        {
            if (Days.FirstOrDefault(d => d.DayKey == day) is not { } entry) return day;
            var items = Included(day);
            var name = DueDateDisplay.WeekdayName(entry.Date);
            return $"{name}, {(items.Count == 1 ? "1 task" : $"{items.Count} tasks")}, {Spoken(IncludedLoad(day))} of {Spoken(entry.FreeMinutes)} free";
        }

        /// <summary>"4 tasks didn't fit in 5 days. Keep them overdue or extend to 10 days."</summary>
        public string? UnplacedMessage
        {
            get
            {
                if (UnplacedTasks.Count == 0) return null;
                var count = UnplacedTasks.Count;
                var tasks = count == 1 ? "1 task didn’t" : $"{count} tasks didn’t";
                var pronoun = count == 1 ? "it" : "them";
                if (WorkingDays < ExtendedWorkingDays) return $"{tasks} fit in {WorkingDays} days. Keep {pronoun} overdue or extend to {ExtendedWorkingDays} days.";
                return $"{tasks} fit in {WorkingDays} days. Keep {pronoun} overdue or choose dates yourself.";
            }
        }

        public bool CanExtend => WorkingDays < ExtendedWorkingDays;

        public bool Equals(Plan? other)
            => other is not null && Days.SequenceEqual(other.Days) && Placements.SequenceEqual(other.Placements) && UnplacedTasks.SequenceEqual(other.UnplacedTasks)
               && ReadOnlyCount == other.ReadOnlyCount && WorkingDays == other.WorkingDays && Excluded.SetEquals(other.Excluded);
        public override bool Equals(object? obj) => Equals(obj as Plan);
        public override int GetHashCode() => HashCode.Combine(Days.Count, Placements.Count, UnplacedTasks.Count, WorkingDays);
    }

    // MARK: Formatting (Swift DayPlan.duration / spoken)

    /// <summary>"1h 30m", "45m", "2h".</summary>
    internal static string Duration(int minutes)
    {
        minutes = Math.Max(0, minutes); var h = minutes / 60; var m = minutes % 60;
        if (h == 0) return $"{m}m";
        return m == 0 ? $"{h}h" : $"{h}h {m}m";
    }

    /// <summary>"1 hour 30 minutes", for VoiceOver.</summary>
    internal static string Spoken(int minutes)
    {
        minutes = Math.Max(0, minutes); var h = minutes / 60; var m = minutes % 60;
        var parts = new List<string>();
        if (h > 0) parts.Add(h == 1 ? "1 hour" : $"{h} hours");
        if (m > 0 || h == 0) parts.Add(m == 1 ? "1 minute" : $"{m} minutes");
        return string.Join(" ", parts);
    }

    // MARK: Row helpers shared with the planner (Swift Planning.eligible, TaskPlanner.plannedDay, LegacySubtaskReference)

    /// <summary>The legacy <c>subtask:&lt;base64 path&gt;</c> reference for a path.</summary>
    public static string LegacySubtaskReference(IEnumerable<string> path)
    {
        var arr = new JsonArray(); foreach (var p in path) arr.Add(p);
        return "subtask:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(Rec.Text(arr)));
    }

    static bool IsLegacySubtaskReference(string id)
    {
        if (!id.StartsWith("subtask:", StringComparison.Ordinal)) return false;
        try
        {
            var bytes = Convert.FromBase64String(id["subtask:".Length..]);
            if (Rec.Parse(Encoding.UTF8.GetString(bytes)) is not JsonArray a || a.Count is < 2 or > 33) return false;
            return a.All(n => n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String && v.GetValue<string>().Length > 0);
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { return false; }
    }

    /// <summary>Open, ordinary, top-level work. Headings, unsupported kinds and checklist children never qualify.</summary>
    public static bool Eligible(JsonObject task)
        => task.Id().Length > 0 && Row.MayComplete(task) && !Row.Completed(task) && !IsLegacySubtaskReference(task.Id());

    /// <summary>The planned civil day key: the task's own zone for fixed-time tasks, else the stored due date (first 10 characters).</summary>
    public static string PlannedDay(JsonObject task, TimeZoneInfo zone)
    {
        if (task.StrOr("time_zone").Length > 0 && TaskPlanning.Start(task, zone) is { } instant)
            return Civil.Key(Civil.Local(instant, zone).Day);
        var due = task.StrOr("due_date");
        return due.Length > 10 ? due[..10] : due;
    }

    // MARK: Candidates

    /// <summary>True when the task is eligible and planned before <paramref name="today"/> (a day key).</summary>
    public static bool IsOverdue(JsonObject task, string today, TimeZoneInfo zone)
    {
        if (!Eligible(task)) return false;
        var day = PlannedDay(task, zone);
        return day.Length > 0 && string.CompareOrdinal(day, today) < 0;
    }

    // MARK: Plan

    /// <param name="tasks">Every active task. Overdue ones are candidates; the rest only fill days.</param>
    /// <param name="events">Calendar events (all-day and empty events are ignored).</param>
    /// <param name="hours">Working hours, null for the default weekday hours.</param>
    /// <param name="workingDays">1..30 working days to fill.</param>
    /// <param name="now">The planning instant.</param>
    /// <param name="held">Ids that sit in another planning list (This Evening) and are never candidates.</param>
    /// <param name="only">When set, only these ids are candidates.</param>
    /// <param name="zone">The calendar zone.</param>
    /// <param name="isEditable">Whether the person may change a task; read-only shared work is never touched.</param>
    public static Plan MakePlan(IReadOnlyList<JsonObject> tasks, IReadOnlyList<RescheduleEvent> events, RescheduleWorkingHours? hours, int workingDays,
        DateTimeOffset now, TimeZoneInfo zone, ISet<string>? held = null, ISet<string>? only = null, Func<JsonObject, bool>? isEditable = null)
    {
        isEditable ??= _ => true;
        var count = Math.Max(1, Math.Min(workingDays, 30));
        var todayDay = Civil.Today(now, zone);
        var today = Civil.Key(todayDay);
        hours ??= new RescheduleWorkingHours();
        var overdue = tasks.Where(t => IsOverdue(t, today, zone) && !(held?.Contains(t.Id()) ?? false) && (only is null || only.Contains(t.Id()))).ToList();
        var readOnly = overdue.Count(t => !isEditable(t));
        overdue = overdue.Where(isEditable).ToList();
        if (overdue.Count > MaximumTasks) overdue = Prioritised(overdue, zone).Take(MaximumTasks).ToList();

        var busyEvents = events.Where(e => !e.AllDay && e.End > e.Start).ToList();
        var candidateIds = overdue.Select(t => t.Id()).ToHashSet();
        var days = new List<Day>(); var cursor = 0;
        while (days.Count < count && cursor < 90)
        {
            var step = cursor; cursor++;
            if (Civil.AddDays(todayDay, step) is not { } date) break;
            if (hours.Interval(date, zone) is not { } window) continue;
            var key = Civil.Key(date);
            if (key == today)
            {
                // Today offers only what is left of it.
                if (!(now < window.End)) continue;
                window = (window.Start > now ? window.Start : now, window.End);
            }
            var working = (int)Math.Round((window.End - window.Start).TotalSeconds / 60.0, MidpointRounding.AwayFromZero);
            var busy = UnionMinutes(busyEvents.Select(e => e.Interval).ToList(), window);
            var existing = tasks.Where(t => !candidateIds.Contains(t.Id()) && Eligible(t) && PlannedDay(t, zone) == key)
                .Sum(t => Row.DurationMinutes(t) ?? DefaultEstimateMinutes);
            days.Add(new Day(key, date, Math.Max(0, working - busy - existing), working));
        }
        var result = new Plan { Days = [.. days], ReadOnlyCount = readOnly, WorkingDays = count };
        if (days.Count == 0)
        {
            result.UnplacedTasks = Prioritised(overdue, zone).Select(t => new Unplaced(t.Id(), Reason.NoWorkingDays)).ToList();
            return result;
        }
        var lastDay = days[^1].DayKey;
        var remaining = new Dictionary<string, int>();
        foreach (var d in days) remaining.TryAdd(d.DayKey, d.FreeMinutes);
        var longestDay = days.Max(d => d.FreeMinutes);

        static (int Minutes, bool Guessed) Estimate(JsonObject t) => Row.DurationMinutes(t) is { } m ? (m, false) : (DefaultEstimateMinutes, true);
        var ordered = Prioritised(overdue, zone);
        // Recurring work is fixed to its next occurrence, so it claims its day first.
        foreach (var task in ordered.Where(t => Row.FlagOf(t["is_recurring"])))
        {
            if (NextOccurrence(task, todayDay, zone) is not { } target) continue;
            var key = Civil.Key(Civil.Today(target.Instant, zone));
            var size = Estimate(task);
            var deadline = task.StrOr("deadline_date");
            if (string.CompareOrdinal(key, lastDay) > 0) { result.UnplacedTasks.Add(new Unplaced(task.Id(), Reason.RecurringBeyondWindow)); continue; }
            if (deadline.Length > 0 && string.CompareOrdinal(key, deadline) > 0) { result.UnplacedTasks.Add(new Unplaced(task.Id(), Reason.AfterDeadline)); continue; }
            if (!result.Days.Any(d => d.DayKey == key))
            {
                result.Days.Add(new Day(key, Civil.Today(target.Instant, zone), 0, 0));
                result.Days = result.Days.OrderBy(d => d.DayKey, StringComparer.Ordinal).ToList();
            }
            remaining[key] = remaining.GetValueOrDefault(key) - size.Minutes;
            result.Placements.Add(new Placement(task.Id(), key, size.Minutes, size.Guessed, target.Skipped));
        }
        var placedRecurring = result.Placements.Select(p => p.TaskId).Concat(result.UnplacedTasks.Select(u => u.TaskId)).ToHashSet();
        foreach (var task in ordered.Where(t => !placedRecurring.Contains(t.Id())))
        {
            var size = Estimate(task); var deadline = task.StrOr("deadline_date");
            var allowed = days.Where(d => deadline.Length == 0 || string.CompareOrdinal(d.DayKey, deadline) <= 0).ToList();
            if (allowed.Count == 0) { result.UnplacedTasks.Add(new Unplaced(task.Id(), Reason.AfterDeadline)); continue; }
            var day = allowed.FirstOrDefault(d => remaining.GetValueOrDefault(d.DayKey) >= size.Minutes);
            if (day is not null)
            {
                remaining[day.DayKey] = remaining.GetValueOrDefault(day.DayKey) - size.Minutes;
                result.Placements.Add(new Placement(task.Id(), day.DayKey, size.Minutes, size.Guessed));
            }
            else
            {
                var longest = allowed.Max(d => d.FreeMinutes);
                result.UnplacedTasks.Add(new Unplaced(task.Id(), size.Minutes > Math.Max(longest, longestDay) ? Reason.LongerThanAnyDay : Reason.NoRoom));
            }
        }
        return result;
    }

    sealed class PriorityComparer(TimeZoneInfo zone) : IComparer<JsonObject>
    {
        readonly Dictionary<JsonObject, string> days = new(ReferenceEqualityComparer.Instance);
        string DayOf(JsonObject t) { if (!days.TryGetValue(t, out var d)) days[t] = d = PlannedDay(t, zone); return d; }
        public int Compare(JsonObject? left, JsonObject? right)
        {
            var a = left!; var b = right!;
            var pa = Row.Priority(a); var pb = Row.Priority(b);
            if (pa != pb) return pa.CompareTo(pb);
            var da = a.StrOr("deadline_date"); var db = b.StrOr("deadline_date");
            if (da != db)
            {
                if (da.Length == 0) return 1;
                if (db.Length == 0) return -1;
                return string.CompareOrdinal(da, db);
            }
            var xa = DayOf(a); var xb = DayOf(b);
            if (xa != xb) return string.CompareOrdinal(xa, xb);
            return string.CompareOrdinal(a.Id(), b.Id());
        }
    }

    /// <summary>Priority first, then the nearest deadline, then the oldest planned day, then a stable id.</summary>
    public static List<JsonObject> Prioritised(IEnumerable<JsonObject> tasks, TimeZoneInfo zone)
        => tasks.OrderBy(t => t, new PriorityComparer(zone)).ToList();

    static int UnionMinutes(List<(DateTimeOffset Start, DateTimeOffset End)> intervals, (DateTimeOffset Start, DateTimeOffset End) window)
    {
        var sorted = intervals.Select(i => (Start: i.Start > window.Start ? i.Start : window.Start, End: i.End < window.End ? i.End : window.End))
            .Where(i => i.End > i.Start).OrderBy(i => i.Start).ToList();
        double minutes = 0; DateTimeOffset? start = null, end = null;
        foreach (var interval in sorted)
        {
            if (end is { } oldEnd && interval.Start <= oldEnd) end = oldEnd > interval.End ? oldEnd : interval.End;
            else
            {
                if (start is { } os && end is { } oe) minutes += (oe - os).TotalSeconds;
                start = interval.Start; end = interval.End;
            }
        }
        if (start is { } s && end is { } e) minutes += (e - s).TotalSeconds;
        return (int)Math.Round(minutes / 60, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// The first occurrence on or after today, and how many occurrences before it are passed over (the overdue one
    /// counts). Null when the rule has no further occurrence. <c>Instant</c> is the start of the occurrence's day in the
    /// task's own calendar, as in Swift.
    /// </summary>
    public static (DateTimeOffset Instant, int Skipped)? NextOccurrence(JsonObject task, DateOnly today, TimeZoneInfo zone)
    {
        if (!Row.FlagOf(task["is_recurring"])) return null;
        var taskZone = TaskCompletion.CalendarZone(task, zone);
        var todayInstant = Civil.WallTime(today, 0, 0, zone);
        if (Civil.AddDays(today, -1) is not { } yesterday || Civil.WallTime(yesterday, 0, 0, zone) is not { } yesterdayInstant || todayInstant is not { } todayStart) return null;
        if (Recurrence.Next(task, taskZone, yesterdayInstant) is not { } targetDay || Civil.WallTime(targetDay, 0, 0, taskZone) is not { } target || target < todayStart) return null;
        var skipped = 1; var cursor = task.Clone();
        while (skipped < 400 && Recurrence.Next(cursor, taskZone) is { } stepDay && Civil.WallTime(stepDay, 0, 0, taskZone) is { } step && step < todayStart)
        {
            skipped++;
            cursor["due_date"] = Civil.Key(Civil.Today(step, zone));
        }
        return (target, skipped);
    }

    // MARK: Applying

    /// <summary>
    /// The field changes of every included placement: the time of day is kept, and a fixed time zone keeps its zone.
    /// Tasks that already sit on their day produce nothing.
    /// </summary>
    public static List<(JsonObject Task, JsonObject Fields)> FieldChanges(Plan plan, IReadOnlyList<JsonObject> tasks, TimeZoneInfo zone)
    {
        var byId = new Dictionary<string, JsonObject>();
        foreach (var t in tasks) byId.TryAdd(t.Id(), t);
        var result = new List<(JsonObject, JsonObject)>();
        foreach (var placement in plan.IncludedPlacements)
        {
            if (!byId.TryGetValue(placement.TaskId, out var task) || Row.Completed(task)) continue;
            var fields = DayFields(task, placement.Day, zone);
            if (fields.Count > 0) result.Add((task, fields));
        }
        return result;
    }

    /// <summary>
    /// Port of the Swift <c>TaskPlanner.dayFields</c>: a date drop preserves the visible local clock, while storing a
    /// fixed task in its source zone. Returns only the fields that differ from the task.
    /// </summary>
    public static JsonObject DayFields(JsonObject task, string day, TimeZoneInfo zone)
    {
        var result = new JsonObject();
        if (Civil.Parse(day) is not { } date || day.Length != 10) return result;
        if (task.StrOr("time_zone").Length == 0 || TaskPlanning.Start(task, zone) is not { } old)
        {
            if (task.StrOr("due_date") != day) result["due_date"] = day;
            var clock = new List<int>();
            foreach (var piece in task.StrOr("due_time").Split(':', StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(piece, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) clock.Add(n);
            if (clock.Count >= 2 && clock[0] is >= 0 and <= 23 && clock[1] is >= 0 and <= 59 && NextTimePreserving(date, clock[0], clock[1], zone, false) is { } adjusted)
            {
                if (adjusted.Hour != clock[0] || adjusted.Minute != clock[1]) result["due_time"] = $"{adjusted.Hour:00}:{adjusted.Minute:00}";
            }
            return result;
        }
        var local = Civil.Local(old, zone);
        var first = NextTimePreserving(date, local.Hour, local.Minute, zone, false);
        var last = NextTimePreserving(date, local.Hour, local.Minute, zone, true);
        if (first is null) return result;
        var selected = last is { } l ? (l.Offset == old.ToOffsetIn(zone) ? l : first.Value) : first.Value;
        var fields = FixedFields(task, selected);
        foreach (var (k, v) in fields)
            if (!Row.Eq(task.TryGetPropertyValue(k, out var existing) ? existing : null, v)) result[k] = v?.DeepClone();
        return result;
    }

    static TimeSpan ToOffsetIn(this DateTimeOffset instant, TimeZoneInfo zone) => zone.GetUtcOffset(instant);

    /// <summary>
    /// Wall time with the Swift <c>nextTimePreservingSmallerComponents</c> policy: inside a DST gap the time moves forward by
    /// the gap, keeping the minutes (02:30 becomes 03:30). A repeated time resolves to its first (or last) occurrence.
    /// </summary>
    static DateTimeOffset? NextTimePreserving(DateOnly day, int hour, int minute, TimeZoneInfo zone, bool last)
    {
        if (hour is < 0 or > 23 || minute is < 0 or > 59) return null;
        var wall = day.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
        {
            var before = zone.GetUtcOffset(DateTime.SpecifyKind(wall.AddHours(-6), DateTimeKind.Unspecified));
            var after = zone.GetUtcOffset(DateTime.SpecifyKind(wall.AddHours(6), DateTimeKind.Unspecified));
            wall = wall.Add(after - before);
        }
        TimeSpan offset;
        if (zone.IsAmbiguousTime(wall))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(wall);
            offset = last ? offsets.Min() : offsets.Max();
        }
        else offset = zone.GetUtcOffset(wall);
        return new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), offset);
    }

    /// <summary>Port of the Swift <c>TaskPlanner.fields(task:start:)</c> for a task with a fixed time zone.</summary>
    static JsonObject FixedFields(JsonObject task, DateTimeOffset start)
    {
        var zoneId = task.StrOr("time_zone");
        if (Civil.Zone(zoneId) is not { } z) return new JsonObject();
        var local = Civil.Local(start, z);
        return new JsonObject
        {
            ["due_date"] = Civil.Key(local.Day), ["due_time"] = $"{local.Hour:00}:{local.Minute:00}",
            ["time_zone"] = zoneId, ["scheduled_at"] = Civil.Stamp(start),
        };
    }

    // MARK: Optional one-line notes

    static readonly Regex Spaces = new(@"\s{2,}", RegexOptions.Compiled);

    /// <summary>A day's note, friendly and short. It describes the plan; it never changes it.</summary>
    public static string? CleanNote(string text)
    {
        var sb = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            var newline = v is >= 0x0A and <= 0x0D or 0x85 or 0x2028 or 0x2029;
            if (newline || v == '\t') sb.Append(' ');
            else if (Rune.GetUnicodeCategory(rune) is not (System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format)) sb.Append(rune.ToString());
        }
        var value = Spaces.Replace(sb.ToString(), " ").Trim();
        var info = new StringInfo(value);
        if (info.LengthInTextElements > MaximumNoteCharacters) value = info.SubstringByTextElements(0, MaximumNoteCharacters).Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>A description of the computed plan for a note generator: days, load and short titles, nothing else.</summary>
    public static string NotesPrompt(Plan plan, IReadOnlyDictionary<string, string> titles)
    {
        var lines = new List<string>();
        foreach (var day in plan.Days)
        {
            var items = plan.Included(day.DayKey);
            if (items.Count == 0) continue;
            var names = items.Take(8).Select(i => Prefix((titles.TryGetValue(i.TaskId, out var t) ? t : "Task").Replace("\n", " "), 60));
            lines.Add($"{day.DayKey} ({DueDateDisplay.WeekdayName(day.Date)}): {items.Count} tasks, {Duration(plan.IncludedLoad(day.DayKey))} of {Duration(day.FreeMinutes)} free: " + string.Join("; ", names));
        }
        return Prefix(string.Join("\n", lines), 6000);
    }

    static string Prefix(string s, int characters)
    {
        var info = new StringInfo(s);
        return info.LengthInTextElements <= characters ? s : info.SubstringByTextElements(0, characters);
    }

    /// <summary>Keeps notes for days that exist and hold tasks; unknown days and repeats are ignored.</summary>
    public static Dictionary<string, string> CleanNotes(IEnumerable<(string Day, string Note)> notes, Plan plan)
    {
        var result = new Dictionary<string, string>();
        foreach (var entry in notes)
        {
            if (result.ContainsKey(entry.Day) || plan.Included(entry.Day).Count == 0 || CleanNote(entry.Note) is not { } text) continue;
            result[entry.Day] = text;
        }
        return result;
    }
}

/// <summary>A cancelled, superseded or outdated note generation can never write into a plan.</summary>
public sealed class SmartRescheduleSession(WorkspaceBinding workspace, Guid session)
{
    public WorkspaceBinding Workspace { get; } = workspace;
    public Guid Session { get; } = session;
    public Guid? Token { get; private set; }
    public bool Closed { get; private set; }
    string? fingerprint;

    /// <summary>Included placements as sorted "id@day" pairs.</summary>
    public static string Fingerprint(SmartReschedule.Plan plan)
        => string.Join(",", plan.IncludedPlacements.OrderBy(p => p.TaskId, StringComparer.Ordinal).Select(p => p.TaskId + "@" + p.Day));

    /// <summary>Starts a generation and returns its token, null when closed or for another workspace/session.</summary>
    public Guid? Begin(SmartReschedule.Plan plan, WorkspaceBinding workspace, Guid session)
    {
        if (Closed || Workspace != workspace || Session != session) return null;
        var value = Guid.NewGuid(); Token = value; fingerprint = Fingerprint(plan); return value;
    }

    /// <summary>Accepts a result only for the current token, workspace, session and unchanged plan.</summary>
    public Dictionary<string, string>? Receive(IEnumerable<(string Day, string Note)> notes, Guid token, SmartReschedule.Plan plan, WorkspaceBinding workspace, Guid session)
    {
        if (Closed || Token != token || Workspace != workspace || Session != session || fingerprint != Fingerprint(plan)) return null;
        Token = null;
        return SmartReschedule.CleanNotes(notes, plan);
    }

    public void Stop() => Token = null;
    public void Close() { Stop(); Closed = true; }
}
