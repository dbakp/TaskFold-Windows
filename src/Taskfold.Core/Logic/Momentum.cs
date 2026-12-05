using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Raised for invalid goals or vacation values (Swift <c>AppFailure</c> in the goals code).</summary>
public sealed class MomentumFailureException(string message) : Exception(message);

/// <summary>A closed range of civil days (yyyy-MM-dd in the goals' time zone). <c>Until == null</c> means open-ended.</summary>
public sealed record VacationRange(string From, string? Until)
{
    /// <summary>True when the day key lies inside the range.</summary>
    public bool Contains(string day) => string.CompareOrdinal(day, From) >= 0 && (Until is null || string.CompareOrdinal(day, Until) <= 0);

    /// <summary>True when the ranges share at least one day.</summary>
    public bool Overlaps(VacationRange other)
        => (Until is null || string.CompareOrdinal(other.From, Until) <= 0) && (other.Until is null || string.CompareOrdinal(From, other.Until) <= 0);
}

/// <summary>Vacation state relative to today.</summary>
public abstract record VacationStatus
{
    /// <summary>No vacation.</summary>
    public sealed record Off : VacationStatus;
    /// <summary>Vacation covers today.</summary>
    public sealed record On(string From, string? Until) : VacationStatus;
    /// <summary>A start date in the future; nothing is frozen yet.</summary>
    public sealed record Scheduled(string From, string? Until) : VacationStatus;
}

/// <summary>
/// Productivity goals document (daily/weekly target, active weekdays, week start, zone, vacation). This is the
/// Swift <c>ProductivityGoals</c> as far as Momentum needs it; unknown fields survive in <see cref="Document"/>.
/// Weekdays use Gregorian numbering (Sunday = 1).
/// </summary>
public sealed class MomentumGoals
{
    public const int VacationHistoryLimit = 10;
    public static readonly string[] VacationFields = ["vacation_from", "vacation_until", "vacation_ranges"];

    public int DailyTarget { get; set; }
    public int WeeklyTarget { get; set; }
    public HashSet<int> ActiveWeekdays { get; set; } = [2, 3, 4, 5, 6];
    public int WeekStart { get; set; } = 2;
    public string TimeZone { get; set; } = "UTC";
    public string? VacationFrom { get; set; }
    public string? VacationUntil { get; set; }
    public List<VacationRange> VacationRanges { get; set; } = new();
    JsonObject original = new();

    /// <summary>A fresh, goals-off value using <paramref name="defaultZone"/>.</summary>
    public MomentumGoals(string defaultZone = "UTC") { TimeZone = defaultZone; }

    /// <summary>Reads a stored document (null = goals off). Vacation fields are read leniently.</summary>
    public MomentumGoals(JsonNode? document, string defaultZone = "UTC")
    {
        TimeZone = defaultZone;
        if (document is null) return;
        const string newer = "These goals need a newer Taskfold version. Your settings are preserved.";
        if (document is not JsonObject fields || Row.NumberOf(fields["version"]) != 1 || Encoding.UTF8.GetByteCount(Rec.Text(document)) > 4096)
            throw new MomentumFailureException(newer);
        int Integer(string field, int lo, int hi)
        {
            var n = Row.NumberOf(fields[field]);
            if (n is not { } d || !double.IsFinite(d) || Math.Floor(d) != d || d < lo || d > hi) throw new MomentumFailureException("Choose valid whole-number goals and weekdays.");
            return (int)d;
        }
        DailyTarget = Integer("daily_target", 0, 10000); WeeklyTarget = Integer("weekly_target", 0, 10000); WeekStart = Integer("week_start", 1, 7);
        const string zoneMessage = "Choose a supported time zone and distinct weekdays.";
        if (fields["active_weekdays"] is not JsonArray days || days.Count > 7) throw new MomentumFailureException(zoneMessage);
        var set = new HashSet<int>();
        foreach (var d in days)
        {
            var n = Row.NumberOf(d);
            if (n is not { } v || !double.IsFinite(v) || v < 1 || v > 7 || Math.Floor(v) != v) throw new MomentumFailureException(zoneMessage);
            set.Add((int)v);
        }
        if (set.Count != days.Count || fields["time_zone"] is not JsonValue zv || zv.GetValueKind() != System.Text.Json.JsonValueKind.String || Civil.Zone(zv.GetValue<string>()) is null)
            throw new MomentumFailureException(zoneMessage);
        ActiveWeekdays = set; TimeZone = zv.GetValue<string>(); original = fields.Clone();
        var vacation = ReadVacation(fields);
        VacationFrom = vacation.From; VacationUntil = vacation.Until; VacationRanges = vacation.Ranges;
        if (DailyTarget != 0 && ActiveWeekdays.Count == 0) throw new MomentumFailureException("Choose at least one active day, or turn off the daily goal.");
    }

    /// <summary>A copy (the Swift type is a value type).</summary>
    public MomentumGoals Copy() => new(TimeZone)
    {
        DailyTarget = DailyTarget, WeeklyTarget = WeeklyTarget, ActiveWeekdays = [.. ActiveWeekdays], WeekStart = WeekStart,
        VacationFrom = VacationFrom, VacationUntil = VacationUntil, VacationRanges = [.. VacationRanges], original = original.Clone(),
    };

    /// <summary>The goals' zone (UTC when unknown).</summary>
    public TimeZoneInfo Zone => Civil.Zone(TimeZone) ?? TimeZoneInfo.Utc;

    /// <summary>First weekday used for weeks (1..7, else Monday = 2).</summary>
    public int FirstWeekday => WeekStart is >= 1 and <= 7 ? WeekStart : 2;

    /// <summary>The stored document: known fields merged over unknown ones, vacation keys re-derived.</summary>
    public JsonObject Document()
    {
        var fields = original.Clone();
        fields["version"] = 1; fields["daily_target"] = DailyTarget; fields["weekly_target"] = WeeklyTarget;
        var days = new JsonArray(); foreach (var d in ActiveWeekdays.OrderBy(x => x)) days.Add(d);
        fields["active_weekdays"] = days; fields["week_start"] = WeekStart; fields["time_zone"] = TimeZone;
        foreach (var key in VacationFields) fields.Remove(key);
        foreach (var (k, v) in VacationDocumentFields()) fields[k] = v;
        return fields;
    }

    /// <summary>Day key of an instant in the goals' zone.</summary>
    public string DayKey(DateTimeOffset now) => Civil.Key(Civil.Today(now, Zone));

    /// <summary>The daily target on a day, null on a rest day or with no goal.</summary>
    public int? Target(DateOnly day) => DailyTarget > 0 && ActiveWeekdays.Contains(Civil.Weekday(day) + 1) ? DailyTarget : null;

    /// <summary>Start of the week (per <see cref="FirstWeekday"/>) containing a day.</summary>
    public DateOnly WeekStartOf(DateOnly day) => Civil.AddDays(day, -((Civil.Weekday(day) + 1 - FirstWeekday + 7) % 7)) ?? day;

    /// <summary>Validates built values, then round-trips through the document.</summary>
    public MomentumGoals Validated() { CheckVacation(); return new MomentumGoals(Document(), TimeZone); }

    // MARK: Vacation

    /// <summary>True for a 10-character real <c>yyyy-MM-dd</c> day key.</summary>
    public static bool IsDayKey(string text) => text.Length == 10 && Civil.Parse(text) is not null;

    /// <summary>Past vacations plus the current one.</summary>
    public List<VacationRange> AllVacationRanges => VacationFrom is { } f ? [.. VacationRanges, new VacationRange(f, VacationUntil)] : [.. VacationRanges];

    /// <summary>True when a day key falls in any vacation.</summary>
    public bool IsOnVacation(string dayKey) => AllVacationRanges.Any(r => r.Contains(dayKey));

    /// <summary>Vacation status at <paramref name="now"/>.</summary>
    public VacationStatus VacationStatusAt(DateTimeOffset now)
    {
        if (VacationFrom is not { } from) return new VacationStatus.Off();
        var today = DayKey(now);
        if (VacationUntil is { } until && string.CompareOrdinal(until, today) < 0) return new VacationStatus.Off();
        return string.CompareOrdinal(from, today) > 0 ? new VacationStatus.Scheduled(from, VacationUntil) : new VacationStatus.On(from, VacationUntil);
    }

    /// <summary>Throws when built vacation values are invalid or overlap.</summary>
    public void CheckVacation()
    {
        const string message = "Choose a vacation end date on or after the start, without overlapping earlier vacations.";
        var all = new List<VacationRange>(VacationRanges);
        if (VacationRanges.Count > VacationHistoryLimit) throw new MomentumFailureException(message);
        foreach (var r in VacationRanges)
            if (!IsDayKey(r.From) || r.Until is not { } u || !IsDayKey(u) || string.CompareOrdinal(u, r.From) < 0) throw new MomentumFailureException(message);
        if (VacationFrom is { } from)
        {
            if (!IsDayKey(from)) throw new MomentumFailureException(message);
            if (VacationUntil is { } until && (!IsDayKey(until) || string.CompareOrdinal(until, from) < 0)) throw new MomentumFailureException(message);
            all.Add(new VacationRange(from, VacationUntil));
        }
        else if (VacationUntil is not null) throw new MomentumFailureException(message);
        for (var i = 0; i < all.Count; i++)
            for (var j = i + 1; j < all.Count; j++)
                if (all[i].Overlaps(all[j])) throw new MomentumFailureException(message);
    }

    /// <summary>Moves a current vacation whose end has passed into history.</summary>
    public void ArchiveEndedVacation(DateTimeOffset now)
    {
        if (VacationFrom is not { } from || VacationUntil is not { } until || string.CompareOrdinal(until, DayKey(now)) >= 0) return;
        VacationRanges.Add(new VacationRange(from, until));
        VacationRanges = VacationRanges.Skip(Math.Max(0, VacationRanges.Count - VacationHistoryLimit)).ToList();
        VacationFrom = null; VacationUntil = null;
    }

    /// <summary>Starts vacation today, or changes the end date of one already running.</summary>
    public void StartVacation(string? until, DateTimeOffset now)
    {
        ArchiveEndedVacation(now);
        var today = DayKey(now);
        var previous = (VacationFrom, VacationUntil);
        if (VacationStatusAt(now) is VacationStatus.On) VacationUntil = until; else { VacationFrom = today; VacationUntil = until; }
        try { CheckVacation(); }
        catch (MomentumFailureException) { (VacationFrom, VacationUntil) = previous; throw; }
    }

    /// <summary>Ends vacation now. Today is no longer a vacation day; earlier vacation days stay excluded.</summary>
    public void EndVacation(DateTimeOffset now)
    {
        ArchiveEndedVacation(now);
        if (VacationFrom is not { } from) return;
        var todayDay = Civil.Today(now, Zone); var today = Civil.Key(todayDay);
        if (string.CompareOrdinal(from, today) < 0 && Civil.AddDays(todayDay, -1) is { } yesterday)
        {
            VacationRanges.Add(new VacationRange(from, Civil.Key(yesterday)));
            VacationRanges = VacationRanges.Skip(Math.Max(0, VacationRanges.Count - VacationHistoryLimit)).ToList();
        }
        VacationFrom = null; VacationUntil = null;
    }

    /// <summary>Reads the three optional fields leniently: anything that does not parse is ignored.</summary>
    public static (string? From, string? Until, List<VacationRange> Ranges, bool Repaired) ReadVacation(JsonObject fields)
    {
        var repaired = false;
        static string? Day(JsonNode? v) => v is JsonValue jv && jv.GetValueKind() == System.Text.Json.JsonValueKind.String && IsDayKey(jv.GetValue<string>()) ? jv.GetValue<string>() : null;
        string? from = null, until = null;
        if (fields["vacation_from"] is { } raw)
        {
            if (Day(raw) is { } value)
            {
                from = value;
                if (fields["vacation_until"] is { } rawUntil)
                {
                    if (Day(rawUntil) is { } end && string.CompareOrdinal(end, value) >= 0) until = end; else { from = null; repaired = true; }
                }
            }
            else repaired = true;
        }
        else if (fields["vacation_until"] is not null) repaired = true;
        var ranges = new List<VacationRange>();
        if (fields["vacation_ranges"] is { } rawRanges)
        {
            if (rawRanges is JsonArray items)
            {
                foreach (var item in items)
                {
                    if (item is JsonObject entry && Day(entry["from"]) is { } start && Day(entry["until"]) is { } end && string.CompareOrdinal(end, start) >= 0) ranges.Add(new VacationRange(start, end));
                    else repaired = true;
                }
            }
            else repaired = true;
        }
        ranges = ranges.OrderBy(r => r.From, StringComparer.Ordinal).ToList(); // stable, like Swift's sort for distinct starts
        var kept = new List<VacationRange>();
        var current = from is { } f ? new VacationRange(f, until) : null;
        foreach (var range in ranges)
        {
            if (kept.Any(k => k.Overlaps(range)) || (current is not null && current.Overlaps(range))) { repaired = true; continue; }
            kept.Add(range);
        }
        if (kept.Count > VacationHistoryLimit) { kept = kept.Skip(kept.Count - VacationHistoryLimit).ToList(); repaired = true; }
        return (from, until, kept, repaired);
    }

    /// <summary>The vacation keys as stored. Absent keys are removed so an ended vacation does not linger.</summary>
    public Dictionary<string, JsonNode?> VacationDocumentFields()
    {
        var result = new Dictionary<string, JsonNode?>();
        if (VacationFrom is { } from) { result["vacation_from"] = from; if (VacationUntil is { } until) result["vacation_until"] = until; }
        if (VacationRanges.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var r in VacationRanges.Skip(Math.Max(0, VacationRanges.Count - VacationHistoryLimit))) arr.Add(new JsonObject { ["from"] = r.From, ["until"] = r.Until ?? r.From });
            result["vacation_ranges"] = arr;
        }
        return result;
    }

    /// <summary>
    /// Merge for a conflict: the draft's known fields (including vacation) are written over the remote document,
    /// keeping unknown remote fields (Swift <c>ProductivityGoalEdit.keepingKnownFields</c>).
    /// </summary>
    public static JsonNode? KeepingKnownFields(JsonNode? desired, JsonNode? remote)
    {
        _ = new MomentumGoals(desired); _ = new MomentumGoals(remote);
        if (desired is null || remote is null) return desired;
        var result = ((JsonObject)remote).Clone();
        var d = (JsonObject)desired;
        foreach (var key in new[] { "version", "daily_target", "weekly_target", "active_weekdays", "week_start", "time_zone" }.Concat(VacationFields))
            result[key] = d[key]?.DeepClone();
        return new MomentumGoals(result).Document();
    }
}

/// <summary>Coverage of recorded history for one day.</summary>
public enum MomentumCoverage { Recorded, Partial, Untracked }

/// <summary>One day of completion history as Insights reads it.</summary>
public sealed record MomentumDayInput(string Id, DateOnly Date, int Count, MomentumCoverage Coverage, bool RestDay);

/// <summary>The slice of the Swift <c>InsightsReading</c> that Momentum uses.</summary>
public sealed record MomentumReading(IReadOnlyList<MomentumDayInput> Days, int TotalCredits, bool Reliable);

/// <summary>State of one day.</summary>
public enum MomentumDayState { Met, Missed, Rest, Vacation, Pending, Untracked, NoGoal }

/// <summary>A day with its state.</summary>
public sealed record MomentumDay(string Id, DateOnly Date, int Count, int? Target, MomentumCoverage Coverage, MomentumDayState State);

/// <summary>A streak length; <c>Since</c> is set when recorded history, not a missed day, bounds the streak.</summary>
public sealed record MomentumStreak(int Length, DateOnly? Since)
{
    public static readonly MomentumStreak None = new(0, null);
}

/// <summary>Lifetime level.</summary>
public sealed record MomentumLevel(int Index, string Name, int Threshold, int Points, (string Name, int Threshold)? Next, double Progress)
{
    /// <summary>Points to the next level, null at the top.</summary>
    public int? Remaining => Next is { } n ? Math.Max(0, n.Threshold - Points) : null;
}

/// <summary>Everything the Momentum screen shows.</summary>
public sealed record MomentumSummary(
    bool HasDailyGoal, bool HasWeeklyGoal, MomentumStreak DailyStreak, MomentumStreak LongestDailyStreak,
    MomentumStreak WeeklyStreak, MomentumStreak LongestWeeklyStreak, int? Score, int TotalCompletions, MomentumLevel Level,
    IReadOnlyList<MomentumDay> Week, VacationStatus Vacation, bool Reliable)
{
    /// <summary>"7-day streak", only when the streak is at least two days.</summary>
    public string? ChipText => HasDailyGoal && DailyStreak.Length >= 2 ? $"{DailyStreak.Length}-day streak" : null;
}

/// <summary>Streaks, a calm productivity score and lifetime levels. Overdue work never subtracts from any number.</summary>
public static class Momentum
{
    public static readonly string[] LevelNames = ["Starting", "Steady", "Focused", "Flowing", "Unstoppable", "Luminous"];
    public static readonly int[] LevelThresholds = [0, 50, 250, 1000, 2500, 5000];
    public static readonly int[] StreakMilestones = [7, 30, 100, 365];
    public static readonly Dictionary<int, int> MilestoneBonus = new() { [7] = 10, [30] = 40, [100] = 150, [365] = 500 };
    public const double HalfLifeDays = 7.0;
    public const double AttainmentCap = 1.5;
    /// <summary>The history window Momentum reads.</summary>
    public const int WindowDays = 366;

    /// <summary>The level for a completion total and the longest daily streak.</summary>
    public static MomentumLevel Level(int totalCompletions, int longestDailyStreak)
    {
        var bonus = MilestoneBonus.Where(kv => longestDailyStreak >= kv.Key).Sum(kv => kv.Value);
        var points = Math.Max(0, totalCompletions) + bonus;
        var index = 0;
        for (var i = 0; i < LevelThresholds.Length; i++) if (points >= LevelThresholds[i]) index = i;
        (string, int)? next = index + 1 < LevelNames.Length ? (LevelNames[index + 1], LevelThresholds[index + 1]) : null;
        var span = next is { } n ? (double)(n.Item2 - LevelThresholds[index]) : 1;
        var progress = next is null ? 1 : Math.Min(1, Math.Max(0, (points - LevelThresholds[index]) / span));
        return new MomentumLevel(index, LevelNames[index], LevelThresholds[index], points, next, progress);
    }

    /// <summary>One state per day, oldest first. <paramref name="days"/> must end today.</summary>
    public static List<MomentumDay> DayStates(IReadOnlyList<MomentumDayInput> days, MomentumGoals goals, DateTimeOffset now)
    {
        var todayKey = goals.DayKey(now);
        var target = goals.DailyTarget;
        return days.Select(day =>
        {
            MomentumDayState state;
            if (goals.IsOnVacation(day.Id)) state = MomentumDayState.Vacation;
            else if (target == 0) state = MomentumDayState.NoGoal;
            else if (day.RestDay) state = MomentumDayState.Rest;
            else if (day.Coverage == MomentumCoverage.Untracked && day.Count == 0) state = MomentumDayState.Untracked;
            else if (day.Count >= target) state = MomentumDayState.Met;
            else if (day.Id == todayKey) state = MomentumDayState.Pending;
            else state = MomentumDayState.Missed;
            return new MomentumDay(day.Id, day.Date, day.Count, target > 0 && !day.RestDay ? target : null, day.Coverage, state);
        }).ToList();
    }

    enum Step { Met, Skip, Miss, Boundary }

    static (MomentumStreak Current, MomentumStreak Longest) Streaks(List<(Step Step, DateOnly Date)> steps)
    {
        int current = 0; DateOnly? currentSince = null; var endedByMiss = false;
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            var item = steps[i];
            if (item.Step == Step.Met) { current++; currentSince = item.Date; }
            else if (item.Step == Step.Skip) continue;
            else if (item.Step == Step.Miss) { endedByMiss = true; break; }
            else break;
        }
        var currentLimited = current > 0 && !endedByMiss;
        int best = 0; DateOnly? bestSince = null; var bestLimited = false;
        int run = 0; DateOnly? runSince = null; var runLimited = true;
        foreach (var item in steps)
        {
            switch (item.Step)
            {
                case Step.Met:
                    if (run == 0) runSince = item.Date;
                    run++;
                    if (run > best) { best = run; bestSince = runSince; bestLimited = runLimited; }
                    break;
                case Step.Skip: break;
                case Step.Miss: run = 0; runLimited = false; break;
                case Step.Boundary: run = 0; runLimited = true; break;
            }
        }
        return (new MomentumStreak(current, currentLimited ? currentSince : null), new MomentumStreak(best, bestLimited && best > 0 ? bestSince : null));
    }

    /// <summary>Current and longest daily streak.</summary>
    public static (MomentumStreak Current, MomentumStreak Longest) DailyStreaks(IReadOnlyList<MomentumDay> days)
        => Streaks(days.Select(day => (day.State switch
        {
            MomentumDayState.Met => Step.Met,
            MomentumDayState.Missed => Step.Miss,
            MomentumDayState.Untracked => Step.Boundary,
            _ => Step.Skip,
        }, day.Date)).ToList());

    /// <summary>
    /// Weeks follow the saved week start. The current week counts once its goal is met; a week that cannot be
    /// judged (history starts inside it) ends what is computable.
    /// </summary>
    public static (MomentumStreak Current, MomentumStreak Longest) WeeklyStreaks(IReadOnlyList<MomentumDay> days, MomentumGoals goals, DateTimeOffset now)
    {
        var target = goals.WeeklyTarget;
        if (target <= 0 || days.Count == 0) return (MomentumStreak.None, MomentumStreak.None);
        var currentWeek = goals.WeekStartOf(Civil.Today(now, goals.Zone));
        var order = new List<DateOnly>(); var groups = new Dictionary<DateOnly, List<MomentumDay>>();
        foreach (var day in days)
        {
            var start = goals.WeekStartOf(day.Date);
            if (!groups.ContainsKey(start)) { order.Add(start); groups[start] = new List<MomentumDay>(); }
            groups[start].Add(day);
        }
        var windowStart = days[0].Date;
        var steps = order.Select(start =>
        {
            var week = groups[start];
            var count = week.Sum(d => d.Count);
            if (count >= target) return (Step.Met, start);
            if (start == currentWeek) return (Step.Skip, start);
            if (start < windowStart || week.Any(d => d.State == MomentumDayState.Untracked)) return (Step.Boundary, start);
            if (week.Any(d => d.State == MomentumDayState.Vacation)) return (Step.Skip, start);
            return (Step.Miss, start);
        }).ToList();
        return Streaks(steps);
    }

    /// <summary>
    /// Exponentially weighted attainment over active, tracked, non-vacation days, scaled to 0..100.
    /// Today counts only once its goal is met, so a day in progress never lowers it.
    /// </summary>
    public static int? Score(IReadOnlyList<MomentumDay> days)
    {
        double weighted = 0, weights = 0;
        for (var index = 0; index < days.Count; index++)
        {
            var day = days[index];
            if (day.Target is not { } target || target <= 0) continue;
            if (day.State == MomentumDayState.Met) { }
            else if (day.State == MomentumDayState.Missed) { if (day.Coverage == MomentumCoverage.Partial) continue; }
            else continue;
            double age = days.Count - 1 - index;
            var weight = Math.Pow(0.5, age / HalfLifeDays);
            weighted += weight * Math.Min((double)day.Count / target, AttainmentCap);
            weights += weight;
        }
        if (!(weights > 0)) return null;
        var value = (int)Math.Round(100 * weighted / (weights * AttainmentCap), MidpointRounding.AwayFromZero);
        return Math.Min(100, Math.Max(0, value));
    }

    /// <summary>The whole Momentum summary.</summary>
    public static MomentumSummary Summary(MomentumReading reading, MomentumGoals goals, DateTimeOffset now)
    {
        var days = DayStates(reading.Days, goals, now);
        var daily = goals.DailyTarget > 0 ? DailyStreaks(days) : (MomentumStreak.None, MomentumStreak.None);
        var weekly = WeeklyStreaks(days, goals, now);
        var total = reading.TotalCredits;
        return new MomentumSummary(
            goals.DailyTarget > 0, goals.WeeklyTarget > 0, daily.Item1, daily.Item2, weekly.Current, weekly.Longest,
            goals.DailyTarget > 0 ? Score(days) : null, total, Level(total, daily.Item2.Length),
            days.Skip(Math.Max(0, days.Count - 7)).ToList(), goals.VacationStatusAt(now), reading.Reliable);
    }
}

/// <summary>A calm moment worth marking.</summary>
public sealed record MomentumMilestone
{
    public enum MilestoneKind { Streak, Level }
    public MilestoneKind Kind { get; init; }
    public int Days { get; init; }
    public string LevelName { get; init; } = "";

    public static MomentumMilestone Streak(int days) => new() { Kind = MilestoneKind.Streak, Days = days };
    public static MomentumMilestone Level(string name) => new() { Kind = MilestoneKind.Level, LevelName = name };

    public string Title => Kind == MilestoneKind.Streak ? $"{Days}-day streak" : "Level up";
    /// <summary>Appended to the daily-goal toast when both land on the same completion.</summary>
    public string Short => Kind == MilestoneKind.Streak ? $"{Days}-day streak" : $"Level up · {LevelName}";
    public string Detail => Kind == MilestoneKind.Streak ? $"Daily goal met {Days} days in a row" : $"You reached {LevelName}";
}

/// <summary>Where celebrated milestones are remembered (Swift <c>UserDefaults</c>).</summary>
public interface IMomentumStore
{
    int? GetInt(string key);
    void SetInt(string key, int value);
    string? GetString(string key);
    void SetString(string key, string value);
}

/// <summary>An in-memory <see cref="IMomentumStore"/>.</summary>
public sealed class MemoryMomentumStore : IMomentumStore
{
    readonly Dictionary<string, object> values = new();
    public int? GetInt(string key) => values.TryGetValue(key, out var v) && v is int i ? i : null;
    public void SetInt(string key, int value) => values[key] = value;
    public string? GetString(string key) => values.TryGetValue(key, out var v) ? v as string : null;
    public void SetString(string key, string value) => values[key] = value;
}

/// <summary>Decides when a streak or level-up is worth a toast.</summary>
public static class MomentumCelebration
{
    public static string LevelKey(string account) => "momentumLevel." + account;
    public static string StreakKey(string account) => "momentumStreakDay." + account;

    /// <summary>
    /// Called right after a completion with a fresh summary. Streak milestones fire when this completion just met
    /// today's goal, once per day. A level-up fires once per level; the first read only records the level.
    /// Nothing fires on vacation. A milestone is recorded as celebrated only when <paramref name="record"/> is true.
    /// </summary>
    public static MomentumMilestone? Milestone(MomentumSummary summary, MomentumGoals goals, int todayCount, string account, DateTimeOffset now, IMomentumStore store, bool record = true)
    {
        if (account.Length == 0 || goals.DailyTarget <= 0 || summary.Vacation is not VacationStatus.Off || !summary.Reliable) return null;
        var todayDate = Civil.Today(now, goals.Zone);
        var day = Civil.Key(todayDate);
        MomentumMilestone? found = null;
        var stored = store.GetInt(LevelKey(account));
        if (stored is null) { if (record) store.SetInt(LevelKey(account), summary.Level.Index); }
        else if (summary.Level.Index > stored)
        {
            found = MomentumMilestone.Level(summary.Level.Name);
            if (record) store.SetInt(LevelKey(account), summary.Level.Index);
        }
        if (goals.Target(todayDate) is { } target && todayCount == target && Momentum.StreakMilestones.Contains(summary.DailyStreak.Length) && store.GetString(StreakKey(account)) != day)
        {
            if (record) store.SetString(StreakKey(account), day);
            // A streak outranks a level-up when both land on the same completion.
            found = MomentumMilestone.Streak(summary.DailyStreak.Length);
        }
        return found;
    }
}
