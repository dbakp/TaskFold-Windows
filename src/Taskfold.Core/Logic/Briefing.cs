using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One run of a briefing line. <c>Strong</c> runs are the figures; <c>Alert</c> runs are drawn in the caution colour.</summary>
public sealed record BriefingSegment(string Text, bool Strong = false, bool Alert = false);

/// <summary>Tone of a briefing line.</summary>
public enum BriefingTone { Normal, Warning }

/// <summary>A line made of segments, with the text as VoiceOver reads it.</summary>
public sealed record BriefingLine(IReadOnlyList<BriefingSegment> Segments, string Spoken, BriefingTone Tone = BriefingTone.Normal)
{
    /// <summary>The visible text.</summary>
    public string Text => string.Concat(Segments.Select(s => s.Text));
}

/// <summary>"Consider dropping &lt;title&gt; / Overdue for 9 days".</summary>
public sealed record BriefingDrop(string TaskId, string Title, int DaysOverdue)
{
    public string Detail => $"Overdue for {DaysOverdue} days";
    public string Spoken => $"Consider dropping {(Title.Length == 0 ? "an untitled task" : Title)}. Overdue for {DaysOverdue} days";
}

/// <summary>The day's figures the plan line is written from (Swift <c>DayPlanTotals</c>).</summary>
public sealed record BriefingTotals(int TaskCount = 0, int EstimatedMinutes = 0, int UnestimatedCount = 0, int WorkingMinutes = 0, int BusyMinutes = 0)
{
    public int FreeMinutes => Math.Max(0, WorkingMinutes - BusyMinutes);
}

/// <summary>
/// The pure parts of the Today briefing: the "Not today" marker, the drop rule, the fit line, the morning cut-off and the
/// after-hours rule. Not ported: the Morning/WrapUp card assembly (<c>Briefing.outcome</c>) and the agenda line, which need
/// the DayPlan state, ring and clock-format code.
/// </summary>
public static partial class Briefing
{
    public const string Table = "view_orders";
    public const string DismissPrefix = "planning:brief:";
    public static string DismissKey(string day) => DismissPrefix + day;

    /// <summary>An overdue task is only suggested for Someday once it has been overdue this many days.</summary>
    public const int DropAfterDays = 7;
    /// <summary>The morning card is hidden from here on, unless the working-day midpoint is later.</summary>
    public const int MorningCutoffMinute = 12 * 60;
    /// <summary>Without usable working hours the day is treated as over from here.</summary>
    public const int FallbackEndMinute = 18 * 60;
    /// <summary>Swift <c>Planning.maxKeyBytes</c>.</summary>
    public const int MaxKeyBytes = 300;

    /// <summary>"Thursday at a glance" (English weekday names).</summary>
    public static string Title(DateTimeOffset now, TimeZoneInfo zone) => DueDateDisplay.WeekdayName(Civil.Today(now, zone)) + " at a glance";

    /// <summary>Before 12:00, or before the midpoint of today's working hours when that is later.</summary>
    public static bool IsBeforeMorningCutoff(DateTimeOffset now, RescheduleWorkingHours? hours, TimeZoneInfo zone)
    {
        var day = Civil.Today(now, zone);
        if (Civil.WallTime(day, MorningCutoffMinute / 60, MorningCutoffMinute % 60, zone) is not { } noon) return false;
        var cutoff = noon;
        if (hours?.Interval(day, zone) is { } window)
        {
            var midpoint = window.Start + (window.End - window.Start) / 2;
            cutoff = noon > midpoint ? noon : midpoint;
        }
        return now < cutoff;
    }

    /// <summary>True from the end of today's working hours (18:00 without hours or on a day off).</summary>
    public static bool IsAfterWorkingHours(DateTimeOffset now, RescheduleWorkingHours? hours, TimeZoneInfo zone)
    {
        var day = Civil.Today(now, zone);
        if (hours?.Interval(day, zone) is { } window) return now >= window.End;
        return Civil.WallTime(day, FallbackEndMinute / 60, FallbackEndMinute % 60, zone) is { } fallback && now >= fallback;
    }

    /// <summary>
    /// "6 planned, 3h 45m · fits with 45m to spare", amber "about 1h 15m more than your free time", or
    /// "6 planned · no estimates yet". Tasks without an estimate are counted at the end, never guessed.
    /// </summary>
    public static BriefingLine PlanLine(BriefingTotals totals)
    {
        var count = totals.TaskCount;
        if (count <= 0) return new BriefingLine([new BriefingSegment("Nothing planned yet")], "Nothing planned yet");
        var planned = $"{count} planned";
        if (totals.EstimatedMinutes <= 0)
            return new BriefingLine([new BriefingSegment(planned, Strong: true), new BriefingSegment(" · no estimates yet")], $"{planned}, no estimates yet");
        var figure = SmartReschedule.Duration(totals.EstimatedMinutes);
        var segments = new List<BriefingSegment> { new(planned, Strong: true), new($", {figure}") };
        var spoken = $"{planned}, {SmartReschedule.Spoken(totals.EstimatedMinutes)}";
        var tone = BriefingTone.Normal;
        if (totals.WorkingMinutes > 0)
        {
            var over = totals.EstimatedMinutes - totals.FreeMinutes;
            if (over > 0)
            {
                segments.Add(new BriefingSegment(" · "));
                segments.Add(new BriefingSegment($"about {SmartReschedule.Duration(over)} more than your free time", Alert: true));
                spoken += $", about {SmartReschedule.Spoken(over)} more than your free time";
                tone = BriefingTone.Warning;
            }
            else
            {
                var spare = totals.FreeMinutes - totals.EstimatedMinutes;
                if (spare > 0)
                {
                    segments.Add(new BriefingSegment($" · fits with {SmartReschedule.Duration(spare)} to spare"));
                    spoken += $", fits with {SmartReschedule.Spoken(spare)} to spare";
                }
                else
                {
                    segments.Add(new BriefingSegment(" · fits exactly"));
                    spoken += ", fits exactly";
                }
            }
        }
        if (totals.UnestimatedCount > 0)
        {
            var note = totals.UnestimatedCount == 1 ? "1 without an estimate" : $"{totals.UnestimatedCount} without an estimate";
            segments.Add(new BriefingSegment($" · {note}"));
            spoken += $", {note}";
        }
        return new BriefingLine(segments, spoken, tone);
    }

    // MARK: The drop rule

    /// <summary>Open, ordinary tasks planned before today.</summary>
    public static List<JsonObject> OverdueTasks(IReadOnlyList<JsonObject> tasks, string today, TimeZoneInfo zone)
        => tasks.Where(t =>
        {
            if (!SmartReschedule.Eligible(t)) return false;
            var day = SmartReschedule.PlannedDay(t, zone);
            return day.Length > 0 && string.CompareOrdinal(day, today) < 0;
        }).ToList();

    /// <summary>
    /// The one task the card may suggest dropping: the oldest overdue task, overdue 7 days or more, with no priority and no
    /// deadline. Never a repeating task, a shared task, or one that is not ordinary work. The oldest planned day wins; a
    /// tie goes to the earlier created task, then to the smaller id.
    /// </summary>
    public static BriefingDrop? DropCandidate(IReadOnlyList<JsonObject> tasks, string today, TimeZoneInfo zone, ISet<string>? excluding = null)
    {
        if (Civil.Parse(today) is not { } todayDate || today.Length != 10) return null;
        (JsonObject Task, string Day, int Days)? best = null;
        foreach (var task in OverdueTasks(tasks, today, zone))
        {
            if (Row.Priority(task) != 4 || task.StrOr("deadline_date").Length != 0 || Row.FlagOf(task["is_recurring"]) || (excluding?.Contains(task.Id()) ?? false)) continue;
            var day = SmartReschedule.PlannedDay(task, zone);
            if (day.Length != 10 || Civil.Parse(day) is not { } planned) continue;
            var days = Civil.DaysBetween(planned, todayDate);
            if (days < DropAfterDays) continue;
            if (best is { } current)
            {
                var ca = task.StrOr("created_at"); var cb = current.Task.StrOr("created_at");
                var older = day != current.Day ? string.CompareOrdinal(day, current.Day) < 0
                    : ca != cb ? string.CompareOrdinal(ca, cb) < 0
                    : string.CompareOrdinal(task.Id(), current.Task.Id()) < 0;
                if (!older) continue;
            }
            best = (task, day, days);
        }
        return best is { } b ? new BriefingDrop(b.Task.Id(), Row.Title(b.Task), b.Days) : null;
    }

    // MARK: Dismissal ("Not today")

    /// <summary>True when <c>planning:brief:&lt;today&gt;</c> exists for this account. Rows of other days and other accounts never count.</summary>
    public static bool Dismissed(IReadOnlyList<JsonObject> rows, string account, string today)
        => account.Length > 0 && rows.Any(r => r.Id() == DismissKey(today) && r.StrOr("user_id") == account);

    /// <summary>Rows of earlier days (they expire at midnight and are removed with the next write).</summary>
    public static List<string> ExpiredKeys(IReadOnlyList<JsonObject> rows, string account, string today)
    {
        var seen = new HashSet<string>(); var result = new List<string>();
        foreach (var row in rows)
        {
            if (!row.Id().StartsWith(DismissPrefix, StringComparison.Ordinal) || row.StrOr("user_id") != account || !seen.Add(row.Id())) continue;
            var day = row.Id()[DismissPrefix.Length..];
            if (day.Length == 10 && Civil.Parse(day) is not null && string.CompareOrdinal(day, today) < 0) result.Add(row.Id());
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    /// <summary>Records "Not today" for <paramref name="today"/>. Nothing is written when it is already recorded.</summary>
    public static List<Mutation> MarkDismissed(IReadOnlyList<JsonObject> rows, string account, string today)
    {
        if (account.Length == 0) throw new BreakdownFailureException("Open your workspace before planning tasks.");
        var key = DismissKey(today);
        if (System.Text.Encoding.UTF8.GetByteCount(key) > MaxKeyBytes) throw new BreakdownFailureException("This planning list could not be saved.");
        var existing = rows.FirstOrDefault(r => r.Id() == key);
        if (existing is not null && existing.StrOr("user_id") != account) throw new BreakdownFailureException("This planning list belongs to another workspace.");
        var cleanup = ExpiredKeys(rows, account, today).Select(k => new Mutation { Table = Table, RecordId = k, Method = Mutation.Delete }).ToList();
        if (existing is not null) return cleanup;
        cleanup.Add(new Mutation { Table = Table, RecordId = key, Method = Mutation.Post, Fields = new JsonObject { ["id"] = key, ["user_id"] = account, ["ids"] = new JsonArray() } });
        return cleanup;
    }
}
