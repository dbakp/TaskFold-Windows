using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A habit day state.</summary>
public enum HabitDayState { Done, Missed, NotScheduled, Pending, Vacation, Untracked, Future }

/// <summary>Text helpers for <see cref="HabitDayState"/>.</summary>
public static class HabitDayStates
{
    /// <summary>The spoken form ("not scheduled", "still to do"...).</summary>
    public static string Spoken(this HabitDayState s) => s switch
    {
        HabitDayState.Done => "done", HabitDayState.Missed => "missed", HabitDayState.NotScheduled => "not scheduled", HabitDayState.Pending => "still to do",
        HabitDayState.Vacation => "on vacation", HabitDayState.Untracked => "not tracked yet", _ => "upcoming",
    };
}

/// <summary>One civil day in a habit reading; <see cref="Id"/> is <c>yyyy-MM-dd</c> and <see cref="Date"/> the start of that day in the reading's zone.</summary>
public sealed record HabitDay(string Id, DateTimeOffset Date, HabitDayState State);

/// <summary>A streak length, with <see cref="Since"/> set when recorded history (not a miss) bounds it.</summary>
public sealed record HabitStreak(int Length, string? Since)
{
    /// <summary>No streak.</summary>
    public static readonly HabitStreak None = new(0, null);
}

/// <summary>One completion and the day it counts for.</summary>
public sealed record HabitCompletion(string Id, DateTimeOffset CompletedAt, string Day);

/// <summary>One heatmap week: seven days in week order plus a spoken summary.</summary>
public sealed record HabitHeatWeek(string Id, IReadOnlyList<HabitDay> Days, string Summary);

/// <summary>A vacation range of civil days (<c>until</c> null = open ended). Momentum's ranges; feed them in.</summary>
public sealed record HabitVacationRange(string From, string? Until)
{
    /// <summary>True when the day is inside the range.</summary>
    public bool Contains(string day) => string.CompareOrdinal(day, From) >= 0 && (Until is null || string.CompareOrdinal(day, Until) <= 0);
}

/// <summary>The calendar a reading is made in: time zone and week start (Swift <c>Calendar.firstWeekday</c> - 1).</summary>
public sealed record HabitCalendar(TimeZoneInfo Zone, DayOfWeek FirstWeekday = DayOfWeek.Monday);

/// <summary>Everything the Habits view shows for one recurring series.</summary>
public sealed record HabitReading
{
    /// <summary>Recurrence root id (stored in the list).</summary>
    public string HabitId { get; init; } = "";
    /// <summary>Title of the rule row.</summary>
    public string Title { get; init; } = "";
    /// <summary>The open occurrence a check-in completes; null when the series ended.</summary>
    public string? OccurrenceId { get; init; }
    /// <summary>"Every weekday"...</summary>
    public string Schedule { get; init; } = "";
    /// <summary>Last seven days, oldest first, ending today.</summary>
    public IReadOnlyList<HabitDay> Week { get; init; } = [];
    /// <summary>Current streak.</summary>
    public HabitStreak CurrentStreak { get; init; } = HabitStreak.None;
    /// <summary>Best streak.</summary>
    public HabitStreak BestStreak { get; init; } = HabitStreak.None;
    /// <summary>Done days this month.</summary>
    public int MonthDone { get; init; }
    /// <summary>Judged scheduled days this month.</summary>
    public int MonthScheduled { get; init; }
    /// <summary>True when the rule hits today.</summary>
    public bool ScheduledToday { get; init; }
    /// <summary>True when today is checked in.</summary>
    public bool DoneToday { get; init; }
    /// <summary>Twelve weeks ending with the current one, oldest first.</summary>
    public IReadOnlyList<HabitHeatWeek> Heatmap { get; init; } = [];
    /// <summary>Newest first, at most <see cref="Habits.RecentLimit"/>.</summary>
    public IReadOnlyList<HabitCompletion> Recent { get; init; } = [];
    /// <summary>First day with a known occurrence.</summary>
    public string? TrackedSince { get; init; }
    /// <summary>0..100, null until a day this month can be judged.</summary>
    public int? MonthRate => MonthScheduled > 0 ? (int)Math.Round(MonthDone * 100.0 / MonthScheduled, MidpointRounding.AwayFromZero) : null;
    /// <summary>True when a check-in is possible now.</summary>
    public bool CanCheckIn => OccurrenceId is not null && ScheduledToday && !DoneToday;
}

/// <summary>
/// Seam for the recurrence engine (owned by the Recurrence port): the pattern accessors and "next occurrence day".
/// <see cref="HabitRecurrence.Basic"/> is a self-contained stand-in covering daily, custom and weekly rules.
/// </summary>
public sealed class HabitRules
{
    /// <summary>Swift <c>Recurrence.effective</c>: the pattern with <c>recurrence_end_date</c> folded in as <c>endDate</c>.</summary>
    public Func<JsonObject, JsonObject> Effective { get; init; } = HabitRecurrence.Effective;
    /// <summary>Swift <c>Recurrence.valid</c>.</summary>
    public Func<JsonObject, bool> Valid { get; init; } = HabitRecurrence.Valid;
    /// <summary>Swift <c>Recurrence.summary</c>.</summary>
    public Func<JsonObject, string> Summary { get; init; } = HabitRecurrence.Summary;
    /// <summary>Swift <c>Dates.next</c> reduced to a civil day: the day of the occurrence after the task's <c>due_date</c>, read in the zone; null when the series ends.</summary>
    public Func<JsonObject, TimeZoneInfo, DateOnly?> NextDay { get; init; } = (task, zone) => HabitRecurrence.Next(task, zone, null);
}

/// <summary>
/// Stand-in recurrence maths for daily, custom and weekly rules (interval, daysOfWeek, endDate, count), the shapes habits use.
/// Monthly and yearly rules return no next day here; the real Recurrence port plugs in through <see cref="HabitRules"/>.
/// </summary>
public static class HabitRecurrence
{
    static readonly string[] Types = ["daily", "weekly", "monthly", "yearly", "custom"];
    static readonly string[] WeekdayNames = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];
    static readonly Dictionary<int, string> Ordinals = new() { [1] = "First", [2] = "Second", [3] = "Third", [4] = "Fourth", [5] = "Fifth", [-1] = "Last" };

    /// <summary>Whole number in range or null.</summary>
    public static int? Number(JsonNode? v, int min, int max) => FeatureSupport.StrictInteger(v, min, max) is { } l ? (int)l : null;

    /// <summary>The stored pattern with the row-level end date folded in.</summary>
    public static JsonObject Effective(JsonObject task)
    {
        var p = task.Obj("recurrence_pattern")?.Clone() ?? new JsonObject();
        if (p.StrOr("endDate").Length == 0 && task.StrOr("recurrence_end_date").Length > 0) p["endDate"] = task["recurrence_end_date"]!.DeepClone();
        return p;
    }

    /// <summary>Pattern validity (Swift <c>Recurrence.valid</c>).</summary>
    public static bool Valid(JsonObject p)
    {
        if (!Types.Contains(p.StrOr("type")) || (!p.IsNull("interval") && Number(p["interval"], 1, 10000) is null)) return false;
        foreach (var (key, min, max) in new[] { ("dayOfMonth", 1, 31), ("monthOfYear", 1, 12), ("weekday", 0, 6), ("count", 1, int.MaxValue) })
            if (!p.IsNull(key) && Number(p[key], min, max) is null) return false;
        if (!p.IsNull("weekdayOrdinal"))
        {
            if (Number(p["weekdayOrdinal"], -1, 5) is not { } o || !Ordinals.ContainsKey(o) || p.StrOr("type") != "monthly" || Number(p["weekday"], 0, 6) is null) return false;
        }
        if (!p.IsNull("daysOfWeek"))
        {
            if (p["daysOfWeek"] is not JsonArray days || days.Count > 7 || !days.All(d => Number(d, 0, 6) is not null)) return false;
        }
        if (!p.IsNull("daysOfMonth"))
        {
            if (p.StrOr("type") != "monthly" || !p.IsNull("dayOfMonth") || !p.IsNull("weekdayOrdinal") || !p.IsNull("weekday") || !p.IsNull("monthOfYear") || !p.IsNull("daysOfWeek")) return false;
            if (p["daysOfMonth"] is not JsonArray dom || dom.Count == 0 || dom.Count > 31 || !dom.All(d => Number(d, 1, 31) is not null)) return false;
            if (dom.Select(d => Number(d, 1, 31)).Distinct().Count() != dom.Count) return false;
        }
        if (!p.IsNull("fromCompletion") && !(p["fromCompletion"] is JsonValue fc && fc.GetValueKind() is JsonValueKind.True or JsonValueKind.False)) return false;
        if (p.IsNull("endDate")) return true;
        if (p["endDate"] is not JsonValue ev || ev.GetValueKind() != JsonValueKind.String) return false;
        var end = ev.GetValue<string>();
        return end.Length == 0 || (end.Length == 10 && Wire.ParseDay(end) is not null);
    }

    /// <summary>"Every 2 days · Mon, Wed · Until 2026-12-31" (Swift <c>Recurrence.summary</c>).</summary>
    public static string Summary(JsonObject p)
    {
        if (!Valid(p)) return "Unsupported repeat rule";
        var interval = Number(p["interval"], 1, 10000) ?? 1;
        var unit = p.StrOr("type") switch { "daily" => "day", "weekly" => "week", "monthly" => "month", "yearly" => "year", "custom" => "day", _ => "day" };
        var parts = new List<string> { interval == 1 ? $"Every {unit}" : $"Every {interval} {unit}s" };
        var days = DaysOfWeek(p);
        if (p.StrOr("type") == "weekly" && days.Count > 0) parts.Add(string.Join(", ", days.Select(d => char.ToUpperInvariant(WeekdayNames[d][0]) + WeekdayNames[d][1..3])));
        if (!p.IsNull("daysOfMonth"))
        {
            var dom = ((JsonArray)p["daysOfMonth"]!).Select(d => Number(d, 1, 31) ?? 0).OrderBy(x => x).ToList();
            parts.Add((dom.Count == 1 ? "Day " : "Days ") + string.Join(", ", dom));
        }
        else if (Number(p["weekdayOrdinal"], -1, 5) is { } ord && Number(p["weekday"], 0, 6) is { } wd)
            parts.Add(Ordinals[ord] + " " + char.ToUpperInvariant(WeekdayNames[wd][0]) + WeekdayNames[wd][1..]);
        else if (Number(p["dayOfMonth"], 1, 31) is { } dom1)
        {
            if (Number(p["monthOfYear"], 1, 12) is { } mo) parts.Add(CultureInfo.GetCultureInfo("en-US").DateTimeFormat.GetMonthName(mo) + $" {dom1}");
            else parts.Add($"Day {dom1}");
        }
        if (p.Bool("fromCompletion")) parts.Add("From completion");
        if (p.StrOr("endDate").Length > 0) parts.Add("Until " + p.StrOr("endDate"));
        if (Number(p["count"], 1, int.MaxValue) is { } count) parts.Add($"{count} left");
        return string.Join(" · ", parts);
    }

    /// <summary>Sorted distinct valid <c>daysOfWeek</c> (0 = Sunday).</summary>
    public static List<int> DaysOfWeek(JsonObject p)
        => (p["daysOfWeek"] as JsonArray)?.Select(d => Number(d, 0, 6)).Where(d => d is not null).Select(d => d!.Value).Distinct().OrderBy(d => d).ToList() ?? [];

    /// <summary>
    /// The next occurrence day of a daily, custom or weekly rule after the task's <c>due_date</c> (and after
    /// <paramref name="completion"/> when given), honouring <c>endDate</c> and a <c>count</c> of 1. Null for anything else.
    /// </summary>
    public static DateOnly? Next(JsonObject task, TimeZoneInfo zone, DateOnly? completion)
    {
        if (!task.Bool("is_recurring") || Wire.ParseDay(task.Str("due_date")) is not { } stored) return null;
        var p = task.Obj("recurrence_pattern") ?? new JsonObject();
        if (!Valid(p) || (p["count"] is { } cn && Number(cn, 1, int.MaxValue) == 1)) return null;
        var interval = Number(p["interval"], 1, 10000) ?? 1;
        var origin = stored;
        var threshold = completion is { } c && c > origin ? c : origin;
        DateOnly? result = null;
        if (p.Bool("fromCompletion")) return null;
        switch (p.StrOr("type"))
        {
            case "daily": case "custom":
            {
                var days = threshold.DayNumber - origin.DayNumber;
                result = origin.AddDays((days / interval + 1) * interval);
                break;
            }
            case "weekly":
            {
                var days = DaysOfWeek(p);
                if (days.Count == 0)
                {
                    var elapsed = threshold.DayNumber - origin.DayNumber; var span = 7 * interval;
                    result = origin.AddDays((elapsed / span + 1) * span);
                }
                else
                {
                    var week = origin.AddDays(-(int)origin.DayOfWeek);
                    var elapsed = threshold.DayNumber - week.DayNumber;
                    var cycle = elapsed / (7 * interval);
                    for (var offset = cycle; offset <= cycle + 1 && result is null; offset++)
                        foreach (var d in days)
                        {
                            var date = week.AddDays(offset * 7 * interval + d);
                            if (date > threshold) { result = date; break; }
                        }
                }
                break;
            }
            default: return null;
        }
        var end = p.StrOr("endDate").Length == 0 ? task.StrOr("recurrence_end_date") : p.StrOr("endDate");
        if (end.Length > 0)
        {
            if (end.Length != 10 || Wire.ParseDay(end) is not { } limit || result > limit) return null;
        }
        return result;
    }
}

/// <summary>
/// Habits: recurring tasks the person tracks. The habit set is the ordered recurrence-root id list in the
/// <c>view_orders</c> row <c>planning:habits</c>; history is a pure read of the series' task rows and its rule.
/// Days before the first known occurrence are untracked (never missed); days the rule skips are not scheduled
/// (never broken); vacation days freeze streaks; today is pending and never breaks a streak.
/// </summary>
public static class Habits
{
    /// <summary>The table (view_orders).</summary>
    public const string Table = "view_orders";
    /// <summary>The list key.</summary>
    public const string Key = "planning:habits";
    /// <summary>Most habits tracked.</summary>
    public const int MaxHabits = 200;
    /// <summary>Heatmap weeks.</summary>
    public const int HeatmapWeeks = 12;
    /// <summary>How far back streaks and rates read.</summary>
    public const int HistoryDays = 366;
    /// <summary>Recent completions kept.</summary>
    public const int RecentLimit = 20;
    const int WalkLimit = 4000;
    const int MaxIds = 10_000;

    // Identity

    /// <summary>The series a task belongs to: its <c>recurrence_parent_id</c>, else itself.</summary>
    public static string Root(JsonObject task) { var p = task.StrOr("recurrence_parent_id"); return p.Length == 0 ? task.Id() : p; }

    /// <summary>Rows of one series.</summary>
    public static List<JsonObject> Family(string habit, IEnumerable<JsonObject> tasks)
        => tasks.Where(t => t.Id().Length > 0 && (t.Id() == habit || t.StrOr("recurrence_parent_id") == habit)).ToList();

    /// <summary>Recurring, ordinary, top-level work the account owns (shared tasks are excluded by the caller).</summary>
    public static bool Eligible(JsonObject task, string account, HabitRules? rules = null)
    {
        rules ??= new HabitRules();
        return account.Length > 0 && task.Id().Length > 0 && task.Bool("is_recurring") && FeatureSupport.MayComplete(task) && !IsLegacySubtask(task.Id())
            && string.Equals(task.StrOr("user_id"), account, StringComparison.OrdinalIgnoreCase) && rules.Valid(rules.Effective(task));
    }

    /// <summary>Swift <c>LegacySubtaskReference.path(id) != nil</c>: <c>subtask:</c> plus base64 JSON array of 2..33 non-empty strings.</summary>
    public static bool IsLegacySubtask(string id)
    {
        if (!id.StartsWith("subtask:", StringComparison.Ordinal)) return false;
        try
        {
            var bytes = Convert.FromBase64String(id["subtask:".Length..]);
            var path = Rec.Parse(System.Text.Encoding.UTF8.GetString(bytes)) as JsonArray;
            return path is { Count: >= 2 and <= 33 } && path.All(x => x is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Length > 0);
        }
        catch (Exception) { return false; }
    }

    /// <summary>The open occurrence of a series: the earliest recurring row still to do.</summary>
    public static JsonObject? OpenOccurrence(string habit, IEnumerable<JsonObject> tasks)
        => Family(habit, tasks).Where(t => !t.Bool("completed") && t.Bool("is_recurring"))
            .OrderBy(t => t.StrOr("due_date"), StringComparer.Ordinal).ThenBy(t => t.Id(), StringComparer.Ordinal).FirstOrDefault();

    // Reading the stored list

    static List<string> StoredIds(JsonObject? row, string account)
    {
        var result = new List<string>();
        if (row is null || account.Length == 0 || row.StrOr("user_id") != account || row.Arr("ids") is not { } values) return result;
        var seen = new HashSet<string>();
        foreach (var v in values)
        {
            if (v is not JsonValue jv || jv.GetValueKind() != JsonValueKind.String) continue;
            var id = jv.GetValue<string>();
            if (id.Length == 0 || !seen.Add(id)) continue;
            result.Add(id);
            if (result.Count == MaxIds) break;
        }
        return result;
    }

    /// <summary>The stored habit ids of an account.</summary>
    public static List<string> Ids(IEnumerable<JsonObject> rows, string account) => StoredIds(rows.FirstOrDefault(r => r.Id() == Key), account);

    /// <summary>The saved list without series that are gone or no longer repeating; order preserved, duplicates dropped.</summary>
    public static List<string> Pruned(IEnumerable<string> ids, IEnumerable<JsonObject> tasks, string account)
    {
        var live = new HashSet<string>();
        foreach (var t in tasks)
            if (!t.Bool("completed") && t.Bool("is_recurring") && FeatureSupport.MayComplete(t) && string.Equals(t.StrOr("user_id"), account, StringComparison.OrdinalIgnoreCase)) live.Add(Root(t));
        var seen = new HashSet<string>();
        return ids.Where(i => live.Contains(i) && seen.Add(i)).ToList();
    }

    // Writing

    static Mutation Upsert(List<string> list, IEnumerable<JsonObject> rows, string account)
    {
        if (account.Length == 0) throw new FeatureFailure("Open your workspace before tracking habits.");
        if (list.Count > MaxHabits) throw new FeatureFailure($"You can track up to {MaxHabits} habits.");
        var existing = rows.FirstOrDefault(r => r.Id() == Key);
        if (existing is not null && existing.StrOr("user_id") != account) throw new FeatureFailure("This habit list belongs to another workspace.");
        return new Mutation
        {
            Table = Table, RecordId = Key, Method = existing is null ? Mutation.Post : Mutation.Patch,
            Fields = new JsonObject { ["id"] = Key, ["user_id"] = account, ["ids"] = Rec.ArrayOf(list) },
        };
    }

    /// <summary>Adds or removes a series; stale ids are dropped in the same write. Empty when nothing differs.</summary>
    public static List<Mutation> SetTracked(JsonObject task, bool tracked, IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> rows, string account, HabitRules? rules = null)
    {
        if (account.Length == 0) throw new FeatureFailure("Open your workspace before tracking habits.");
        var rowList = rows.ToList();
        var habit = Root(task);
        var current = Ids(rowList, account);
        var list = Pruned(current, tasks, account);
        if (tracked)
        {
            if (!Eligible(task, account, rules)) throw new FeatureFailure("Only repeating tasks you own can be tracked as habits.");
            if (!list.Contains(habit)) list.Add(habit);
        }
        else list.RemoveAll(x => x == habit);
        return list.SequenceEqual(current) ? [] : [Upsert(list, rowList, account)];
    }

    /// <summary>Re-ranks the list; unknown ids are ignored and missing ones keep their place at the end.</summary>
    public static List<Mutation> Reorder(IEnumerable<string> ordered, IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> rows, string account)
    {
        var rowList = rows.ToList();
        var current = Ids(rowList, account);
        var valid = Pruned(current, tasks, account);
        var known = valid.ToHashSet();
        var first = ordered.Where(known.Contains).ToList();
        var list = first.Concat(valid.Where(v => !first.Contains(v))).ToList();
        return list.SequenceEqual(current) ? [] : [Upsert(list, rowList, account)];
    }

    // Schedule

    /// <summary>True when the task's series is in the list.</summary>
    public static bool IsTracked(JsonObject task, IEnumerable<string> ids) => ids.Contains(Root(task));

    /// <summary>"Every day", "Every weekday", "Every Mon, Wed, Fri", "Every 2 weeks on Tue".</summary>
    public static string ScheduleSummary(JsonObject task, HabitRules? rules = null)
    {
        rules ??= new HabitRules();
        var p = rules.Effective(task);
        if (!rules.Valid(p)) return "Repeats";
        var interval = HabitRecurrence.Number(p["interval"], 1, 10000) ?? 1;
        var type = p.StrOr("type");
        string[] names = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
        var days = HabitRecurrence.DaysOfWeek(p);
        if (p.Bool("fromCompletion")) return rules.Summary(p);
        if (type == "weekly" && days.Count > 0)
        {
            if (interval == 1)
            {
                if (days.SequenceEqual([1, 2, 3, 4, 5])) return "Every weekday";
                if (days.SequenceEqual([0, 6])) return "Every weekend";
                if (days.Count == 7) return "Every day";
                return "Every " + string.Join(", ", days.Select(d => names[d]));
            }
            return $"Every {interval} weeks on " + string.Join(", ", days.Select(d => names[d]));
        }
        if (type is "daily" or "custom") return interval == 1 ? "Every day" : $"Every {interval} days";
        if (type == "weekly") return interval == 1 ? "Every week" : $"Every {interval} weeks";
        return rules.Summary(p);
    }

    /// <summary>The civil day of an instant in a zone.</summary>
    public static string DayKey(DateTimeOffset t, TimeZoneInfo zone) => Wire.Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, zone).DateTime));

    /// <summary>The zone a task's own days are read in: its fixed time zone when it has a due time, else <paramref name="input"/>.</summary>
    public static TimeZoneInfo TaskZone(JsonObject task, TimeZoneInfo input)
    {
        if (task.StrOr("due_time").Length > 0 && task.StrOr("time_zone") is { Length: > 0 } id)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { /* unknown zone: keep the reader's */ }
        }
        return input;
    }

    /// <summary>The start of a civil day in a zone.</summary>
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var dt = day.ToDateTime(TimeOnly.MinValue);
        if (zone.IsInvalidTime(dt)) dt = dt.AddHours(1);
        return new DateTimeOffset(dt, zone.GetUtcOffset(dt));
    }

    /// <summary>
    /// Days the rule schedules from <paramref name="anchor"/> through <paramref name="through"/> (inclusive, <c>yyyy-MM-dd</c>).
    /// Completion-based rules have no calendar of their own, so they schedule only the anchor.
    /// </summary>
    public static HashSet<string> ScheduledDays(JsonObject rule, string anchor, string through, HabitCalendar calendar, HabitRules? rules = null)
    {
        rules ??= new HabitRules();
        if (string.CompareOrdinal(anchor, through) > 0) return [];
        var result = new HashSet<string> { anchor };
        var pattern = rules.Effective(rule);
        if (!rules.Valid(pattern) || pattern.Bool("fromCompletion")) return result;
        // A remaining-occurrence counter belongs to the open occurrence, not to the series' past.
        pattern["count"] = null;
        var probe = rule.Clone();
        probe["is_recurring"] = true; probe["recurrence_pattern"] = pattern; probe["due_date"] = anchor; probe["recurrence_end_date"] = null;
        var zone = TaskZone(rule, calendar.Zone);
        var last = anchor;
        for (var i = 0; i < WalkLimit; i++)
        {
            if (rules.NextDay(probe, zone) is not { } next) break;
            var day = Wire.Day(next);
            if (string.CompareOrdinal(day, last) <= 0 || string.CompareOrdinal(day, through) > 0) break;
            result.Add(day); last = day;
            probe["due_date"] = day;
        }
        return result;
    }

    sealed record Occurrence(string Id, string DueDay, DateTimeOffset? CompletedAt, string? CompletedDay);

    /// <summary>
    /// Everything the Habits view shows for one series. Pure: tasks, a calendar and "now" in, a reading out.
    /// <paramref name="culture"/> only formats the heatmap week labels ("24 Aug"); default en-GB.
    /// </summary>
    public static HabitReading? Read(string habit, IEnumerable<JsonObject> tasks, HabitCalendar calendar, DateTimeOffset now,
        IReadOnlyList<HabitVacationRange>? vacations = null, CultureInfo? culture = null, HabitRules? rules = null)
    {
        rules ??= new HabitRules();
        vacations ??= [];
        culture ??= CultureInfo.GetCultureInfo("en-GB");
        var taskList = tasks.ToList();
        var rows = Family(habit, taskList);
        if (rows.Count == 0) return null;
        var zone = calendar.Zone;
        var today = DayKey(now, zone);
        DateOnly? Parse(string text) => Wire.ParseDay(text);
        string Key(DateOnly d) => Wire.Day(d);
        var current = OpenOccurrence(habit, taskList);
        // The rule comes from the open occurrence; a finished series falls back to its newest row.
        var rule = current ?? rows.OrderBy(t => t.StrOr("due_date"), StringComparer.Ordinal).ThenBy(t => t.Id(), StringComparer.Ordinal).Last();
        var occurrences = rows.Select(row =>
        {
            var z = TaskZone(row, zone);
            var at = row.Bool("completed") ? Wire.ParseInstant(row.Str("completed_at")) : null;
            var dueText = row.StrOr("due_date");
            var due = dueText.Length > 10 ? dueText[..10] : dueText;
            string? doneDay = row.Bool("completed") ? (at is { } a ? DayKey(a, z) : due.Length == 0 ? null : due) : null;
            return new Occurrence(row.Id(), due, at, doneDay);
        }).Where(o => o.DueDay.Length > 0 || o.CompletedDay is not null).ToList();
        var createdDays = rows.Select(r => Wire.ParseInstant(r.Str("created_at"))).Where(i => i is not null).Select(i => DayKey(i!.Value, zone)).ToList();
        var starts = occurrences.Where(o => o.DueDay.Length > 0).Select(o => o.DueDay).Concat(occurrences.Where(o => o.CompletedDay is not null).Select(o => o.CompletedDay!)).ToList();
        if (starts.Count == 0) starts = createdDays;
        if (starts.Count == 0) return null;
        var anchor = starts.Min(StringComparer.Ordinal)!;
        string windowStart = Parse(today) is { } ts ? Key(ts.AddDays(-(HistoryDays - 1))) : anchor;
        var scheduled = ScheduledDays(rule, anchor, today, calendar, rules);
        foreach (var o in occurrences)
            if (o.DueDay.Length > 0 && string.CompareOrdinal(o.DueDay, today) <= 0) scheduled.Add(o.DueDay);
        // Credit each completion to one day.
        var credited = new Dictionary<string, DateTimeOffset>();
        var completions = new List<HabitCompletion>();
        foreach (var o in occurrences)
        {
            if (o.CompletedDay is not { } completedDay) continue;
            var due = o.DueDay;
            string day;
            if (due.Length > 0 && string.CompareOrdinal(completedDay, due) < 0) day = due;
            else if (scheduled.Contains(completedDay) || due.Length == 0) day = completedDay;
            else day = due;
            scheduled.Add(day);
            var stamp = o.CompletedAt ?? (Parse(day) is { } pd ? StartOfDay(pd, zone) : now);
            credited[day] = credited.TryGetValue(day, out var prev) && prev > stamp ? prev : stamp;
            completions.Add(new HabitCompletion(o.Id, stamp, day));
        }
        HabitDayState State(string day)
        {
            if (string.CompareOrdinal(day, today) > 0) return HabitDayState.Future;
            if (string.CompareOrdinal(day, anchor) < 0) return HabitDayState.Untracked;
            if (credited.ContainsKey(day)) return HabitDayState.Done;
            if (!scheduled.Contains(day)) return HabitDayState.NotScheduled;
            if (vacations.Any(v => v.Contains(day))) return HabitDayState.Vacation;
            return day == today ? HabitDayState.Pending : HabitDayState.Missed;
        }
        HabitDay? DayValue(string key) => Parse(key) is { } d ? new HabitDay(key, StartOfDay(d, zone), State(key)) : null;

        var window = new List<HabitDay>();
        if (Parse(string.CompareOrdinal(windowStart, anchor) >= 0 ? windowStart : anchor) is { } startDay && Parse(today) is { } endDay)
        {
            var cursor = startDay;
            // Include the untracked day before the anchor so a streak that starts at the anchor is reported "since".
            if (string.CompareOrdinal(anchor, windowStart) >= 0) cursor = cursor.AddDays(-1);
            while (cursor <= endDay) { if (DayValue(Key(cursor)) is { } v) window.Add(v); cursor = cursor.AddDays(1); }
        }
        var (currentStreak, bestStreak) = Streaks(window);
        var week = new List<HabitDay>();
        if (Parse(today) is { } end)
            for (var offset = -6; offset <= 0; offset++)
                if (DayValue(Key(end.AddDays(offset))) is { } v) week.Add(v);
        int monthDone = 0, monthScheduled = 0;
        if (Parse(today) is { } endM)
        {
            for (var cursor = new DateOnly(endM.Year, endM.Month, 1); cursor <= endM; cursor = cursor.AddDays(1))
                switch (State(Key(cursor)))
                {
                    case HabitDayState.Done: monthDone++; monthScheduled++; break;
                    case HabitDayState.Missed: monthScheduled++; break;
                }
        }
        var heat = new List<HabitHeatWeek>();
        if (Parse(today) is { } endH)
        {
            var back0 = ((int)endH.DayOfWeek - (int)calendar.FirstWeekday + 7) % 7;
            var thisWeek = endH.AddDays(-back0);
            for (var back = HeatmapWeeks - 1; back >= 0; back--)
            {
                var start = thisWeek.AddDays(-7 * back);
                var days = new List<HabitDay>();
                for (var o = 0; o < 7; o++) if (DayValue(Key(start.AddDays(o))) is { } v) days.Add(v);
                if (days.Count != 7) continue;
                var done = days.Count(d => d.State == HabitDayState.Done);
                var judged = days.Count(d => d.State is HabitDayState.Done or HabitDayState.Missed);
                var pending = days.Any(d => d.State == HabitDayState.Pending);
                var summary = "Week of " + start.ToString("d MMM", culture) + ": ";
                if (judged == 0 && !pending) summary += days.Any(d => d.State == HabitDayState.Untracked) ? "not tracked yet" : "nothing scheduled";
                else summary += $"{done} of {judged} scheduled {(judged == 1 ? "day" : "days")} done" + (pending ? ", today still to do" : "");
                heat.Add(new HabitHeatWeek(days[0].Id, days, summary));
            }
        }
        var todayState = State(today);
        var title = rule.StrOr("title").Trim();
        return new HabitReading
        {
            HabitId = habit, Title = title.Length == 0 ? "Untitled habit" : rule.StrOr("title"), OccurrenceId = current?.Id(), Schedule = ScheduleSummary(rule, rules), Week = week,
            CurrentStreak = currentStreak, BestStreak = bestStreak, MonthDone = monthDone, MonthScheduled = monthScheduled,
            ScheduledToday = scheduled.Contains(today), DoneToday = todayState == HabitDayState.Done, Heatmap = heat,
            Recent = completions.OrderByDescending(c => c.CompletedAt).ThenByDescending(c => c.Id, StringComparer.Ordinal).Take(RecentLimit).ToList(),
            TrackedSince = anchor,
        };
    }

    /// <summary>Current streak ends at the newest day (a skipped or pending newest day is passed over); best is the longest run.</summary>
    public static (HabitStreak Current, HabitStreak Best) Streaks(IReadOnlyList<HabitDay> days)
    {
        int current = 0; string? currentSince = null; var endedByMiss = false;
        for (var i = days.Count - 1; i >= 0; i--)
        {
            var day = days[i];
            if (day.State == HabitDayState.Done) { current++; currentSince = day.Id; }
            else if (day.State == HabitDayState.Missed) { endedByMiss = true; break; }
            else if (day.State == HabitDayState.Untracked) break;
        }
        int best = 0; string? bestSince = null; var bestLimited = false;
        int run = 0; string? runSince = null; var runLimited = true;
        foreach (var day in days)
        {
            switch (day.State)
            {
                case HabitDayState.Done:
                    if (run == 0) runSince = day.Id;
                    run++;
                    if (run > best) { best = run; bestSince = runSince; bestLimited = runLimited; }
                    break;
                case HabitDayState.Missed: run = 0; runLimited = false; break;
                case HabitDayState.Untracked: run = 0; runLimited = true; break;
            }
        }
        return (new HabitStreak(current, current > 0 && !endedByMiss ? currentSince : null), new HabitStreak(best, bestLimited && best > 0 ? bestSince : null));
    }

    /// <summary>The Today header chip: done of total.</summary>
    public sealed record TodaySummary(int Done, int Total)
    {
        /// <summary>"Habits 1/2".</summary>
        public string Label => $"Habits {Done}/{Total}";
    }

    /// <summary>A cheap count: habits with an open occurrence due today or earlier, plus those completed today. No schedule walk.</summary>
    public static TodaySummary? Today(IReadOnlyList<string> ids, IEnumerable<JsonObject> tasks, string today, HabitCalendar calendar)
    {
        if (ids.Count == 0) return null;
        int done = 0, total = 0;
        var byRoot = tasks.Where(t => t.Id().Length > 0).GroupBy(Root).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var habit in ids)
        {
            var rows = byRoot.GetValueOrDefault(habit) ?? [];
            var completedToday = rows.Any(row => row.Bool("completed") && Wire.ParseInstant(row.Str("completed_at")) is { } at && DayKey(at, TaskZone(row, calendar.Zone)) == today);
            var due = rows.Any(r =>
            {
                if (r.Bool("completed") || !r.Bool("is_recurring")) return false;
                var d = r.StrOr("due_date"); d = d.Length > 10 ? d[..10] : d;
                return d.Length > 0 && string.CompareOrdinal(d, today) <= 0;
            });
            if (completedToday) { done++; total++; } else if (due) total++;
        }
        return total > 0 ? new TodaySummary(done, total) : null;
    }

    /// <summary>"Read 20 pages, 12-day streak, done today".</summary>
    public static string Spoken(HabitReading reading)
    {
        var parts = new List<string> { reading.Title };
        parts.Add(reading.CurrentStreak.Length == 0 ? "no streak yet" : $"{reading.CurrentStreak.Length}-day streak");
        if (reading.DoneToday) parts.Add("done today");
        else if (reading.CanCheckIn) parts.Add("not done today");
        else if (!reading.ScheduledToday) parts.Add("not scheduled today");
        return string.Join(", ", parts);
    }

    /// <summary>"12-day streak, since 5 Nov" with a caller-supplied date formatter.</summary>
    public static string StreakText(HabitStreak streak, Func<string, string> since)
    {
        var value = $"{streak.Length}-day streak";
        return streak.Since is { } s ? value + ", since " + since(s) : value;
    }
}
