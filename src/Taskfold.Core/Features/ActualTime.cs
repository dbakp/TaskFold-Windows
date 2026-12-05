using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One recorded Focus session inside an <c>actual:&lt;task id&gt;</c> row: <c>sessionId|endedAtMs|seconds</c>.</summary>
public sealed record ActualEntry(string SessionId, long EndedAt, int Seconds)
{
    /// <summary>The stored string.</summary>
    public string Encoded => $"{SessionId}|{EndedAt}|{Seconds}";

    /// <summary>Parses a stored entry; null when malformed.</summary>
    public static ActualEntry? Parse(string text)
    {
        var parts = text.Split('|');
        if (parts.Length != 3 || parts[0].Length == 0 || System.Text.Encoding.UTF8.GetByteCount(parts[0]) > 64) return null;
        if (!long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ended) || ended < 0) return null;
        if (!int.TryParse(parts[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 100_000_000) return null;
        return new ActualEntry(parts[0], ended, seconds);
    }
}

/// <summary>
/// Actual time per task, recorded in <c>view_orders</c> rows keyed <c>actual:&lt;task id&gt;</c> (one string per Focus session).
/// Only time a Focus or Pomodoro work interval actually ran counts; breaks never do; a session under 30 seconds is ignored.
/// </summary>
public static class ActualTime
{
    /// <summary>The table (view_orders).</summary>
    public const string Table = "view_orders";
    /// <summary>Key prefix.</summary>
    public const string Prefix = "actual:";
    /// <summary>Entries kept before the oldest fold into <see cref="RollupId"/>.</summary>
    public const int MaxEntries = 120;
    /// <summary>The folded-history entry id.</summary>
    public const string RollupId = "earlier";
    /// <summary>Shortest session recorded.</summary>
    public const int MinimumSeconds = 30;
    /// <summary>Finished tasks needed before the estimate reading says anything.</summary>
    public const int MinimumSamples = 5;
    /// <summary>Window of the estimate reading.</summary>
    public const int WindowDays = 30;

    /// <summary>The view_orders key for a task.</summary>
    public static string Key(string taskId) => Prefix + taskId.ToLowerInvariant();
    /// <summary>True for an actual-time key.</summary>
    public static bool IsActualKey(string key) => key.StartsWith(Prefix, StringComparison.Ordinal);
    /// <summary>The task id inside a key.</summary>
    public static string? TaskIdOf(string key) => IsActualKey(key) ? key[Prefix.Length..] : null;

    /// <summary>Tolerant read of one task's row; other accounts' rows, malformed entries and duplicates are ignored.</summary>
    public static List<ActualEntry> Entries(JsonObject? row, string account)
    {
        var result = new List<ActualEntry>();
        if (row is null || account.Length == 0 || !IsActualKey(row.Id()) || !string.Equals(row.StrOr("user_id"), account, StringComparison.OrdinalIgnoreCase) || row.Arr("ids") is not { } values) return result;
        var seen = new HashSet<string>();
        foreach (var v in values)
        {
            if (v is not JsonValue jv || jv.GetValueKind() != System.Text.Json.JsonValueKind.String) continue;
            if (ActualEntry.Parse(jv.GetValue<string>()) is { } e && seen.Add(e.SessionId)) result.Add(e);
        }
        return result;
    }

    /// <summary>Sum of seconds.</summary>
    public static int Seconds(IEnumerable<ActualEntry> entries) => entries.Sum(e => e.Seconds);

    /// <summary>Task id to total seconds, for every task with recorded time.</summary>
    public static Dictionary<string, int> Totals(IEnumerable<JsonObject> rows, string account)
    {
        var result = new Dictionary<string, int>();
        var seen = new HashSet<string>();
        foreach (var row in rows)
        {
            if (!IsActualKey(row.Id()) || !seen.Add(row.Id())) continue;
            var total = Seconds(Entries(row, account));
            if (TaskIdOf(row.Id()) is { } id && total > 0) result[id] = total;
        }
        return result;
    }

    /// <summary>
    /// The write recording <paramref name="session"/>'s time, or null when there is nothing new. A running session is
    /// recorded only once its time has run out; paused and stopped sessions as they stand. Throws when the row belongs to another workspace.
    /// </summary>
    public static Mutation? Recording(FocusSession session, DateTimeOffset now, IEnumerable<JsonObject> rows, string account)
    {
        if (account.Length == 0) return null;
        if (session.Status == FocusStatus.Running && !session.Finished(now)) return null;
        var seconds = (int)(session.Elapsed(now) / 1000);
        if (seconds < MinimumSeconds) return null;
        var ended = session.Status == FocusStatus.Running ? (session.EndDate is { } e ? e.ToUnixTimeMilliseconds() : session.ChangedAt) : session.ChangedAt;
        var key = Key(session.TaskId);
        var existing = rows.FirstOrDefault(r => r.Id() == key);
        if (existing is not null && !string.Equals(existing.StrOr("user_id"), account, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This time record belongs to another workspace.");
        var list = Entries(existing, account);
        var index = list.FindIndex(x => x.SessionId == session.Id);
        if (index >= 0)
        {
            if (list[index].Seconds >= seconds) return null;
            list[index] = list[index] with { Seconds = seconds, EndedAt = Math.Max(list[index].EndedAt, ended) };
        }
        else list.Add(new ActualEntry(session.Id, ended, seconds));
        var ids = new JsonArray();
        foreach (var x in Folded(list)) ids.Add(x.Encoded);
        return new Mutation
        {
            Table = Table, RecordId = key, Method = existing is null ? Mutation.Post : Mutation.Patch,
            Fields = new JsonObject { ["id"] = key, ["user_id"] = account, ["ids"] = ids },
        };
    }

    /// <summary>Oldest first; beyond <see cref="MaxEntries"/> the oldest fold into the single <c>earlier</c> entry.</summary>
    public static List<ActualEntry> Folded(List<ActualEntry> list)
    {
        var earlier = list.FirstOrDefault(e => e.SessionId == RollupId);
        var sessions = list.Where(e => e.SessionId != RollupId).OrderBy(e => e.EndedAt).ThenBy(e => e.SessionId, StringComparer.Ordinal).ToList();
        if (sessions.Count <= MaxEntries) return (earlier is null ? new List<ActualEntry>() : [earlier]).Concat(sessions).ToList();
        var extra = sessions.Count - MaxEntries;
        var old = sessions.Take(extra).ToList();
        if (earlier is not null) old.Add(earlier);
        var rolled = new ActualEntry(RollupId, old.Max(e => e.EndedAt), old.Sum(e => e.Seconds));
        return [rolled, .. sessions.Skip(extra)];
    }

    /// <summary>Whole minutes, rounded half away from zero; null under a minute.</summary>
    public static int? SpentMinutes(int seconds)
    {
        var m = (int)Math.Round(seconds / 60.0, MidpointRounding.AwayFromZero);
        return m >= 1 ? m : null;
    }
    /// <summary>"Spent 1h 20m".</summary>
    public static string? SpentText(int seconds) => SpentMinutes(seconds) is { } m ? "Spent " + FeatureSupport.Duration(m) : null;
    /// <summary>"Spent 1 hour 20 minutes", for screen readers.</summary>
    public static string? SpentSpoken(int seconds) => SpentMinutes(seconds) is { } m ? "Spent " + FeatureSupport.Spoken(m) : null;
}

/// <summary>How far recent estimates were from the time tasks took (median of actual over estimate).</summary>
public sealed record EstimateAccuracy(int Samples, double Ratio)
{
    /// <summary>Close, long or short.</summary>
    public enum VerdictKind { Short, Long, Close }

    /// <summary>True with at least <see cref="ActualTime.MinimumSamples"/> samples.</summary>
    public bool IsReliable => Samples >= ActualTime.MinimumSamples;
    /// <summary>Distance from 1, rounded to the nearest 5 percent.</summary>
    public int Percent => (int)Math.Round(Math.Abs(Ratio - 1) * 100 / 5, MidpointRounding.AwayFromZero) * 5;
    /// <summary>The reading.</summary>
    public VerdictKind Verdict => Percent < 10 ? VerdictKind.Close : Ratio > 1 ? VerdictKind.Short : VerdictKind.Long;

    /// <summary>Calm one-line message; null until reliable.</summary>
    public string? Message => !IsReliable ? null : Verdict switch
    {
        VerdictKind.Close => "Your estimates are close to the time tasks take",
        VerdictKind.Short => $"Your estimates run about {Percent}% short",
        _ => $"Your estimates run about {Percent}% long",
    };

    /// <summary>The basis line; null until reliable.</summary>
    public string? Detail => IsReliable ? $"Based on {Samples} tasks you finished in the last {ActualTime.WindowDays} days with Focus time recorded." : null;

    /// <summary>Reads finished tasks from the last 30 days that have an estimate (<c>duration_minutes</c> 1..10080) and at least a minute recorded.</summary>
    public static EstimateAccuracy? Reading(IEnumerable<JsonObject> tasks, IReadOnlyDictionary<string, int> totals, DateTimeOffset now)
    {
        var cutoff = now.AddDays(-ActualTime.WindowDays);
        var ratios = new List<double>();
        foreach (var task in tasks)
        {
            if (!task.Bool("completed")) continue;
            if (task.Long("duration_minutes") is not { } est || est is < 1 or > 10080) continue;
            if (!totals.TryGetValue(task.Id(), out var seconds) || seconds < 60) continue;
            if (Wire.ParseInstant(task.Str("completed_at")) is not { } done || done < cutoff || done > now) continue;
            ratios.Add(Math.Min(10, Math.Max(0.1, seconds / 60.0 / est)));
        }
        if (ratios.Count == 0) return null;
        ratios.Sort();
        var mid = ratios.Count / 2;
        var median = ratios.Count % 2 == 1 ? ratios[mid] : (ratios[mid - 1] + ratios[mid]) / 2;
        return new EstimateAccuracy(ratios.Count, median);
    }

    /// <summary>"Based on your history, today may take ~7h"; only when reliable and 10% or more off the plain sum.</summary>
    public string? DayHint(int plannedMinutes)
    {
        if (!IsReliable || plannedMinutes < 15) return null;
        var expected = plannedMinutes * Math.Min(3, Math.Max(0.5, Ratio));
        if (Math.Abs(expected - plannedMinutes) / plannedMinutes < 0.1) return null;
        return "Based on your history, today may take ~" + FeatureSupport.Duration((int)Math.Round(expected / 5, MidpointRounding.AwayFromZero) * 5);
    }

    /// <summary>The same hint, spoken.</summary>
    public string? DayHintSpoken(int plannedMinutes)
    {
        if (DayHint(plannedMinutes) is null) return null;
        var expected = plannedMinutes * Math.Min(3, Math.Max(0.5, Ratio));
        return "Based on your history, today may take about " + FeatureSupport.Spoken((int)Math.Round(expected / 5, MidpointRounding.AwayFromZero) * 5);
    }
}
