using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Elapsed-time reminder schedule, independent of a task's completion recurrence. Instants are whole
/// milliseconds in proleptic Gregorian years 1..9999 (UTC); no time-zone or wall-clock rule is implied.
/// Two API shapes exist: Swift-style double seconds (so NaN/infinite/extreme inputs behave as in Swift) and
/// <see cref="DateTimeOffset"/> overloads.
/// </summary>
public sealed class ReminderIntervalSchedule : IEquatable<ReminderIntervalSchedule>
{
    /// <summary>Allowed minutes between alerts.</summary>
    public const int MinimumMinutes = 5, MaximumMinutes = 10080;
    /// <summary>Largest alert count.</summary>
    public const int MaximumCount = 999;
    /// <summary>Most instants ever projected at once.</summary>
    public const int MaximumProjection = 60;
    const long Minimum = -62_135_596_800_000L;
    const long Maximum = 253_402_300_799_999L;

    readonly long anchorMilliseconds;
    readonly long? endMilliseconds;
    /// <summary>Minutes between alerts.</summary>
    public int IntervalMinutes { get; }
    /// <summary>Total alerts (missed slots consume it), or null for no limit.</summary>
    public int? Count { get; }

    ReminderIntervalSchedule(long anchor, long? end, int minutes, int? count)
    { anchorMilliseconds = anchor; endMilliseconds = end; IntervalMinutes = minutes; Count = count; }

    /// <summary>Start as Swift seconds since 1970.</summary>
    public double StartSeconds => ToSeconds(anchorMilliseconds);
    /// <summary>End (inclusive) as Swift seconds, or null.</summary>
    public double? UntilSeconds => endMilliseconds is { } e ? ToSeconds(e) : null;
    /// <summary>Start instant.</summary>
    public DateTimeOffset Start => ReminderClock.FromMilliseconds(anchorMilliseconds)!.Value;
    /// <summary>End instant (inclusive), or null.</summary>
    public DateTimeOffset? Until => endMilliseconds is { } e ? ReminderClock.FromMilliseconds(e) : null;

    static double ToSeconds(long ms) => ms / 1000d;

    static long? Milliseconds(double seconds)
    {
        var value = Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);
        if (!double.IsFinite(value) || value < Minimum || value > Maximum) return null;
        return (long)value;
    }

    /// <summary>Validates and builds a schedule; dates are rounded once to milliseconds. Null when any input is out of range.</summary>
    public static ReminderIntervalSchedule? Create(double startSeconds, int everyMinutes, int? count = null, double? untilSeconds = null)
    {
        if (everyMinutes is < MinimumMinutes or > MaximumMinutes) return null;
        if (count is { } c && c is < 1 or > MaximumCount) return null;
        if (Milliseconds(startSeconds) is not { } anchor) return null;
        long? end = untilSeconds is { } u ? Milliseconds(u) : null;
        if (untilSeconds is not null && end is null) return null;
        if (end is { } e && e < anchor) return null;
        return new ReminderIntervalSchedule(anchor, end, everyMinutes, count);
    }

    /// <summary>Validates and builds a schedule from instants.</summary>
    public static ReminderIntervalSchedule? Create(DateTimeOffset start, int everyMinutes, int? count = null, DateTimeOffset? until = null)
        => Create(ReminderClock.Seconds(start), everyMinutes, count, until is { } u ? ReminderClock.Seconds(u) : null);

    /// <summary>
    /// Future occurrences only, as Swift seconds. Missed slots consume the count, never create a catch-up burst.
    /// Arithmetic seeks directly into old schedules; work is bounded by the projection cap.
    /// </summary>
    public List<double> DatesAfter(double now, int limit = MaximumProjection)
        => Slots(now, limit).Select(ToSeconds).ToList();

    /// <summary>Future occurrences as instants (see <see cref="DatesAfter(double,int)"/>).</summary>
    public List<DateTimeOffset> Dates(DateTimeOffset now, int limit = MaximumProjection)
        => Slots(ReminderClock.Seconds(now), limit).Select(ms => ReminderClock.FromMilliseconds(ms)!.Value).ToList();

    List<long> Slots(double now, int limit)
    {
        var result = new List<long>();
        if (limit <= 0 || !double.IsFinite(now)) return result;
        var step = IntervalMinutes * 60_000L;
        var nowValue = now * 1000;
        if (!(now < ToSeconds(Maximum))) return result;
        long ordinal = 0;
        if (nowValue >= anchorMilliseconds) ordinal = ((long)Math.Floor(nowValue) - anchorMilliseconds) / step;
        var cap = Math.Min(limit, MaximumProjection);
        var last = Math.Min(endMilliseconds ?? Maximum, Maximum);
        while (result.Count < cap)
        {
            if (Count is { } count && ordinal >= count) break;
            if (!(ordinal <= (last - anchorMilliseconds) / step)) break;
            var value = anchorMilliseconds + ordinal * step;
            if (ToSeconds(value) > now) result.Add(value);
            ordinal++;
        }
        return result;
    }

    /// <summary>Receipt validation proves an exact original slot, not merely a nearby timestamp.</summary>
    public bool Contains(double date)
    {
        if (Milliseconds(date) is not { } value || ToSeconds(value) != date) return false;
        if (value < anchorMilliseconds || value > (endMilliseconds ?? Maximum)) return false;
        var step = IntervalMinutes * 60_000L;
        var delta = value - anchorMilliseconds;
        if (delta % step != 0) return false;
        return Count is not { } count || delta / step < count;
    }

    /// <summary>Receipt validation for an instant.</summary>
    public bool Contains(DateTimeOffset date) => Contains(ReminderClock.Seconds(date));

    /// <summary>Canonical identity excludes locale/display zone and includes every scheduling limit.</summary>
    public List<string> SemanticFields => [
        anchorMilliseconds.ToString(CultureInfo.InvariantCulture), IntervalMinutes.ToString(CultureInfo.InvariantCulture),
        Count is { } c ? c.ToString(CultureInfo.InvariantCulture) : "", endMilliseconds is { } e ? e.ToString(CultureInfo.InvariantCulture) : ""];

    static long? Integer(JsonNode? value, long min, long max)
    {
        if (Row.NumberOf(value) is not { } v || !double.IsFinite(v) || Math.Floor(v) != v || v < min || v > max) return null;
        return (long)v;
    }

    /// <summary>Reads the nested <c>interval_schedule</c> payload; null when a known field is malformed.</summary>
    public static ReminderIntervalSchedule? FromRaw(JsonObject raw)
    {
        if (Integer(raw["start_ms"], Minimum, Maximum) is not { } start || Integer(raw["every_minutes"], 5, 10080) is not { } minutes) return null;
        var count = raw.IsNull("count") ? null : Integer(raw["count"], 1, 999);
        var until = raw.IsNull("until_ms") ? null : Integer(raw["until_ms"], Minimum, Maximum);
        if (!(raw.IsNull("count") || count is not null) || !(raw.IsNull("until_ms") || until is not null)) return null;
        return Create(ToSeconds(start), (int)minutes, count is { } c ? (int)c : null, until is { } u ? ToSeconds(u) : null);
    }

    /// <summary>The payload this schedule owns (unknown extensions are preserved by the row editor).</summary>
    public JsonObject Raw => new()
    {
        ["start_ms"] = Row.Num(anchorMilliseconds), ["every_minutes"] = Row.Num(IntervalMinutes),
        ["count"] = Count is { } c ? Row.Num(c) : null, ["until_ms"] = endMilliseconds is { } e ? Row.Num(e) : null,
    };

    /// <summary>"Every 30 minutes", "Every 2 hours", "Every 1 day".</summary>
    public static string IntervalDescription(int minutes)
    {
        if (minutes % 1440 == 0) return $"Every {minutes / 1440} day{(minutes == 1440 ? "" : "s")}";
        if (minutes % 60 == 0) return $"Every {minutes / 60} hour{(minutes == 60 ? "" : "s")}";
        return $"Every {minutes} minutes";
    }

    /// <summary>Chip text, for example "Every 30 minutes · 5 alerts total".</summary>
    public string Summary => IntervalDescription(IntervalMinutes) + (Count is { } c ? $" · {c} alert{(c == 1 ? "" : "s")} total" : "");

    /// <inheritdoc />
    public bool Equals(ReminderIntervalSchedule? other)
        => other is not null && anchorMilliseconds == other.anchorMilliseconds && endMilliseconds == other.endMilliseconds && IntervalMinutes == other.IntervalMinutes && Count == other.Count;
    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as ReminderIntervalSchedule);
    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(anchorMilliseconds, endMilliseconds, IntervalMinutes, Count);
}
