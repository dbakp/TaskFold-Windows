using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Gregorian civil-day helpers. The Swift code does day arithmetic with <c>Calendar</c> on start-of-day
/// <c>Date</c>s; here a day is a <see cref="DateOnly"/> and an instant is a <see cref="DateTimeOffset"/>,
/// which gives the same results because every Swift operation stayed on whole civil days.
/// Weekdays are 0-based with Sunday = 0 (the stored <c>daysOfWeek</c> encoding).
/// </summary>
public static class Civil
{
    /// <summary>Weekday of a day, Sunday = 0 ... Saturday = 6.</summary>
    public static int Weekday(DateOnly d) => (int)d.DayOfWeek;

    /// <summary>Calendar day of an instant in a zone.</summary>
    public static DateOnly Today(DateTimeOffset now, TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);

    /// <summary>Hour and minute of an instant in a zone.</summary>
    public static (DateOnly Day, int Hour, int Minute) Local(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var t = TimeZoneInfo.ConvertTime(instant, zone);
        return (DateOnly.FromDateTime(t.DateTime), t.Hour, t.Minute);
    }

    /// <summary><c>yyyy-MM-dd</c>.</summary>
    public static string Key(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Strict stored-day parse (first ten characters, 4-2-2 digits, real calendar day).</summary>
    public static DateOnly? Parse(string? s) => Wire.ParseDay(s);

    /// <summary>Whole days from <paramref name="a"/> to <paramref name="b"/> (negative when b is earlier).</summary>
    public static int DaysBetween(DateOnly a, DateOnly b) => b.DayNumber - a.DayNumber;

    /// <summary>Adds days, or null when the result leaves year 1..9999.</summary>
    public static DateOnly? AddDays(DateOnly d, int days)
    {
        var n = (long)d.DayNumber + days;
        if (n < DateOnly.MinValue.DayNumber || n > DateOnly.MaxValue.DayNumber) return null;
        return DateOnly.FromDayNumber((int)n);
    }

    /// <summary>Adds months with day clamping (Jan 31 + 1 month = Feb 28), or null on range overflow.</summary>
    public static DateOnly? AddMonths(DateOnly d, int months)
    {
        try { return d.AddMonths(months); } catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>Adds years with day clamping, or null on range overflow.</summary>
    public static DateOnly? AddYears(DateOnly d, int years)
    {
        try { return d.AddYears(years); } catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>The first day of the month containing <paramref name="d"/>.</summary>
    public static DateOnly MonthStart(DateOnly d) => new(d.Year, d.Month, 1);

    /// <summary>Builds a day, or null when the components are not a real Gregorian day.</summary>
    public static DateOnly? Make(int year, int month, int day)
    {
        if (year < 1 || year > 9999 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        return new DateOnly(year, month, day);
    }

    /// <summary>Resolves an IANA (or Windows) time zone id; null when unknown or empty.</summary>
    public static TimeZoneInfo? Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { return null; }
        catch (InvalidTimeZoneException) { return null; }
    }

    /// <summary>
    /// Resolves a wall minute using real zone offsets: the first (earlier) instant of a repeated minute
    /// (or the last when <paramref name="lastFold"/>), and, inside a DST gap, the next valid minute on the same day.
    /// </summary>
    public static DateTimeOffset? WallTime(DateOnly day, int hour, int minute, TimeZoneInfo zone, bool lastFold = false)
    {
        if (hour is < 0 or > 23 || minute is < 0 or > 59) return null;
        var wall = day.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Unspecified);
        for (var shift = 0; shift < 1440; shift++)
        {
            var t = wall.AddMinutes(shift);
            if (DateOnly.FromDateTime(t) != day) return null;
            if (zone.IsInvalidTime(t)) continue;
            TimeSpan offset;
            if (zone.IsAmbiguousTime(t))
            {
                var offsets = zone.GetAmbiguousTimeOffsets(t);
                offset = lastFold ? offsets.Min() : offsets.Max();
            }
            else offset = zone.GetUtcOffset(t);
            return new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), offset);
        }
        return null;
    }

    /// <summary>Parses <c>HH:mm[:ss]</c> into hour and minute (seconds ignored); null when malformed.</summary>
    public static (int Hour, int Minute)? Clock(string? text)
    {
        if (text is null) return null;
        var pieces = text.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (pieces.Length < 2 || !int.TryParse(pieces[0], NumberStyles.None, CultureInfo.InvariantCulture, out var h) ||
            !int.TryParse(pieces[1], NumberStyles.None, CultureInfo.InvariantCulture, out var m)) return null;
        return (h, m);
    }

    /// <summary>The instant formatted as stored by every client: <c>yyyy-MM-ddTHH:mm:ssZ</c>.</summary>
    public static string Stamp(DateTimeOffset t) => Wire.Instant(t);
}

/// <summary>SHA-256 helper with the persisted lowercase-hex spelling used for deterministic ids.</summary>
public static class Digest
{
    /// <summary>Lowercase hex SHA-256 of the UTF-8 text.</summary>
    public static string Sha256Hex(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    /// <summary>
    /// The UUID shape shared by every client: <c>hex[0..8]-hex[8..12]-5hex[13..16]-ahex[17..20]-hex[20..32]</c>
    /// of the SHA-256 of <paramref name="seed"/>.
    /// </summary>
    public static string StableUuid(string seed)
    {
        var hex = Sha256Hex(seed);
        return hex[0..8] + "-" + hex[8..12] + "-5" + hex[13..16] + "-a" + hex[17..20] + "-" + hex[20..32];
    }
}

/// <summary>Whether a task row is an ordinary task, a heading, or a type this client does not know.</summary>
public enum TaskKind { Task, Heading, Unsupported }

/// <summary>Row accessors with the Swift <c>Record</c> semantics (priority clamping, null handling, numeric equality).</summary>
public static class Row
{
    /// <summary>Kind from <c>is_heading</c>: missing/null/false is a task, true a heading, anything else unsupported.</summary>
    public static TaskKind Kind(JsonObject row)
    {
        if (row.IsNull("is_heading")) return TaskKind.Task;
        if (row["is_heading"] is JsonValue v)
        {
            if (v.GetValueKind() == JsonValueKind.False) return TaskKind.Task;
            if (v.GetValueKind() == JsonValueKind.True) return TaskKind.Heading;
        }
        return TaskKind.Unsupported;
    }

    /// <summary>True only for ordinary tasks (headings and unknown types can never be completed).</summary>
    public static bool MayComplete(JsonObject row) => Kind(row) == TaskKind.Task;

    /// <summary><c>completed</c> flag.</summary>
    public static bool Completed(JsonObject row) => row.Bool("completed");

    /// <summary>Priority clamped to 1..4 (0 or missing is 4).</summary>
    public static int Priority(JsonObject row)
    {
        var p = row.Int("priority");
        return Math.Max(1, Math.Min(4, p == 0 ? 4 : p));
    }

    /// <summary>Estimate in minutes when within 1..10080.</summary>
    public static int? DurationMinutes(JsonObject row)
    {
        var d = row.Int("duration_minutes");
        return d is >= 1 and <= 10080 ? d : null;
    }

    /// <summary>The task title.</summary>
    public static string Title(JsonObject row) => row.StrOr("title");

    /// <summary>The <c>due_date</c> civil day.</summary>
    public static DateOnly? Due(JsonObject row) => Civil.Parse(row.StrOr("due_date"));

    /// <summary>The <c>deadline_date</c> civil day.</summary>
    public static DateOnly? Deadline(JsonObject row) => Civil.Parse(row.StrOr("deadline_date"));

    /// <summary>A JSON number node.</summary>
    public static JsonNode Num(double v) => v == Math.Floor(v) && Math.Abs(v) < 9.0e15 ? JsonValue.Create((long)v) : JsonValue.Create(v);

    /// <summary>A JSON string node.</summary>
    public static JsonNode Str(string v) => JsonValue.Create(v);

    /// <summary>A JSON bool node.</summary>
    public static JsonNode Flag(bool v) => JsonValue.Create(v);

    /// <summary>Numeric value of a node when it is a JSON number.</summary>
    public static double? NumberOf(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        return double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    /// <summary>Integer value of a node (Swift <c>JSON.integer</c>): whole finite numbers only, else 0.</summary>
    public static int IntegerOf(JsonNode? n)
    {
        var d = NumberOf(n);
        return d is { } x && double.IsFinite(x) && Math.Abs(Math.Truncate(x)) < int.MaxValue ? (int)Math.Truncate(x) : 0;
    }

    /// <summary>Text value of a node, empty when it is not a string.</summary>
    public static string TextOf(JsonNode? n)
        => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : "";

    /// <summary>True when the node is a JSON <c>true</c>.</summary>
    public static bool FlagOf(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.True;

    /// <summary>Items of an array node (empty when not an array).</summary>
    public static List<JsonNode?> ListOf(JsonNode? n) => n is JsonArray a ? a.ToList() : new List<JsonNode?>();

    /// <summary>The object of a node or an empty one (never the same instance twice: the result is a clone).</summary>
    public static JsonObject ObjectOf(JsonNode? n) => n is JsonObject o ? o.Clone() : new JsonObject();

    /// <summary>Semantic JSON equality where 4 and 4.0 are the same number.</summary>
    public static bool Eq(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a is JsonValue va && b is JsonValue vb)
        {
            var ka = va.GetValueKind(); var kb = vb.GetValueKind();
            if (ka == JsonValueKind.Number && kb == JsonValueKind.Number) return NumberOf(a) == NumberOf(b);
            if (ka != kb) return false;
            return ka switch
            {
                JsonValueKind.String => va.GetValue<string>() == vb.GetValue<string>(),
                JsonValueKind.True or JsonValueKind.False => true,
                _ => Rec.Same(a, b),
            };
        }
        if (a is JsonArray aa && b is JsonArray ab)
        {
            if (aa.Count != ab.Count) return false;
            for (var i = 0; i < aa.Count; i++) if (!Eq(aa[i], ab[i])) return false;
            return true;
        }
        if (a is JsonObject oa && b is JsonObject ob)
        {
            if (oa.Count != ob.Count) return false;
            foreach (var (k, v) in oa) { if (!ob.TryGetPropertyValue(k, out var w) || !Eq(v, w)) return false; }
            return true;
        }
        return false;
    }

    /// <summary>Equality of one column between two rows (missing equals null).</summary>
    public static bool SameField(JsonObject a, JsonObject b, string key)
        => Eq(a.TryGetPropertyValue(key, out var x) ? x : null, b.TryGetPropertyValue(key, out var y) ? y : null);
}
