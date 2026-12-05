using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>A user-presentable filter failure (Swift <c>FilterFailure</c>).</summary>
public sealed class FilterFailure : Exception
{
    /// <summary>True when the caller should load the project member directory and retry.</summary>
    public bool NeedsPeopleDirectory { get; }
    /// <summary>Creates a failure with a message.</summary>
    public FilterFailure(string message, bool needsPeopleDirectory = false) : base(message) { NeedsPeopleDirectory = needsPeopleDirectory; }
}

/// <summary>Row accessors with the exact coercions of the Swift <c>Record</c> helpers.</summary>
public static class TaskRow
{
    /// <summary>Swift <c>JSON.integer</c>: finite numbers truncated toward zero, otherwise 0.</summary>
    public static int IntegerOf(JsonNode? node)
    {
        if (node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number)
        {
            double d = v.TryGetValue<double>(out var x) ? x : double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : 0;
            if (double.IsFinite(d)) { var t = Math.Truncate(d); if (Math.Abs(t) < 2147483648.0) return (int)t; }
        }
        return 0;
    }
    /// <summary>The numeric value of a JSON number node regardless of its stored CLR type, or null.</summary>
    public static double? NumberOf(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        return double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
    }
    /// <summary>Priority clamped to 1...4, missing = 4.</summary>
    public static int Priority(JsonObject row) { var i = IntegerOf(row["priority"]); return Math.Max(1, Math.Min(4, i == 0 ? 4 : i)); }
    /// <summary>The completed flag.</summary>
    public static bool Completed(JsonObject row) => row.Bool("completed");
    /// <summary>Title column.</summary>
    public static string Title(JsonObject row) => row.StrOr("title");
    /// <summary>Name column.</summary>
    public static string Name(JsonObject row) => row.StrOr("name");
    /// <summary>Duration in minutes when within 1...10080.</summary>
    public static int? Duration(JsonObject row) { var i = IntegerOf(row["duration_minutes"]); return i is >= 1 and <= 10080 ? i : null; }
    /// <summary>Items of an array column.</summary>
    public static List<JsonNode?> List(JsonObject row, string key) => row[key] is JsonArray a ? a.ToList() : new List<JsonNode?>();
    /// <summary>String value of a node, empty when it is not a string.</summary>
    public static string TextOf(JsonNode? n) => n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String ? v.GetValue<string>() : "";
    /// <summary>True when the node is a JSON string.</summary>
    public static bool IsString(JsonNode? n) => n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String;
    /// <summary>Number of Unicode scalars (Swift <c>unicodeScalars.count</c>).</summary>
    public static int Scalars(string s) { int n = 0; foreach (var _ in s.EnumerateRunes()) n++; return n; }
    /// <summary>True when the string has a control scalar (Swift <c>CharacterSet.controlCharacters</c>).</summary>
    public static bool HasControl(string s) { foreach (var r in s.EnumerateRunes()) if (Rune.GetUnicodeCategory(r) == UnicodeCategory.Control) return true; return false; }
    /// <summary>Strict RFC 4122 hyphenated UUID check.</summary>
    public static bool IsUuid(string s) => Guid.TryParseExact(s, "D", out _);
}

/// <summary>Civil-day and time zone helpers shared by filters, planner and planning.</summary>
public static class CivilDay
{
    /// <summary>Strict yyyy-MM-dd from the first ten characters (Swift <c>Dates.parse</c>).</summary>
    public static DateOnly? Parse(string? s) => Wire.ParseDay(s);
    /// <summary>yyyy-MM-dd text.</summary>
    public static string Key(DateOnly d) => Wire.Day(d);
    /// <summary>Resolves an IANA or Windows zone id; null when unknown.</summary>
    public static TimeZoneInfo? Zone(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (Exception) { return null; }
    }
    static readonly Regex InstantShape = new(@"^\d{4}-\d{2}-\d{2}T(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant);
    /// <summary>Strict ISO 8601 internet instant (Swift <c>TaskPlanning.instant</c>).</summary>
    public static DateTimeOffset? Instant(string? value)
    {
        if (string.IsNullOrEmpty(value) || !InstantShape.IsMatch(value)) return null;
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }
    /// <summary>Local civil day of an instant in a zone.</summary>
    public static DateOnly DayOf(DateTimeOffset instant, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
    /// <summary>Local wall clock of an instant in a zone.</summary>
    public static DateTime Wall(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone).DateTime;

    /// <summary>
    /// Resolves a wall minute using actual zone offsets: the first occurrence of a fold, or the next valid
    /// minute on the same day when the minute falls into a gap (Swift <c>TaskPlanning.wallTime</c>).
    /// </summary>
    public static DateTimeOffset? WallTime(DateOnly day, int hour, int minute, TimeZoneInfo zone, bool lastFold = false)
    {
        if (hour is < 0 or > 23 || minute is < 0 or > 59) return null;
        var local = new DateTime(day.Year, day.Month, day.Day, hour, minute, 0, DateTimeKind.Unspecified);
        for (int shift = 0; shift < 1440; shift++)
        {
            var candidate = local.AddMinutes(shift);
            if (DateOnly.FromDateTime(candidate) != day) return null;
            if (zone.IsInvalidTime(candidate)) continue;
            if (zone.IsAmbiguousTime(candidate))
            {
                var offsets = zone.GetAmbiguousTimeOffsets(candidate);
                var offset = lastFold ? offsets.Min() : offsets.Max();
                return new DateTimeOffset(candidate, offset);
            }
            var result = new DateTimeOffset(candidate, zone.GetUtcOffset(candidate));
            // Whole skipped days (for example Pacific/Apia, 2011-12-30) are not reported as invalid by every zone database.
            if (TimeZoneInfo.ConvertTime(result, zone).DateTime != candidate) continue;
            return result;
        }
        return null;
    }

    /// <summary>
    /// Start instant of a timed task (Swift <c>TaskPlanning.start</c>): the stored zone wins over the viewer's,
    /// a matching <c>scheduled_at</c> keeps its chosen fold, otherwise the wall time is resolved.
    /// </summary>
    public static DateTimeOffset? TaskStart(JsonObject task, TimeZoneInfo viewer)
    {
        var source = viewer;
        var zoneId = task.StrOr("time_zone");
        if (zoneId.Length > 0) { var z = Zone(zoneId); if (z is null) return null; source = z; }
        var day = Parse(task.StrOr("due_date"));
        if (day is null) return null;
        var pieces = task.StrOr("due_time").Split(':', StringSplitOptions.RemoveEmptyEntries).Select(p => int.TryParse(p, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? (int?)n : null).Where(n => n.HasValue).Select(n => n!.Value).ToList();
        if (pieces.Count < 2 || pieces[0] is < 0 or > 23 || pieces[1] is < 0 or > 59) return null;
        if (zoneId.Length > 0 && Instant(task.StrOr("scheduled_at")) is { } saved)
        {
            var wall = Wall(saved, source);
            if (DateOnly.FromDateTime(wall) == day && wall.Hour == pieces[0] && wall.Minute == pieces[1]) return saved;
        }
        return WallTime(day.Value, pieces[0], pieces[1], source);
    }

    /// <summary>Planned civil day of a task as seen by a viewer zone (Swift <c>FilterRule.plannedDay</c>).</summary>
    public static string PlannedDay(JsonObject task, string timeZone) => PlannedDay(task, timeZone, t => TaskStart(t, Zone(timeZone) ?? TimeZoneInfo.Utc));

    /// <summary>Planned civil day using a caller-supplied start resolver.</summary>
    public static string PlannedDay(JsonObject task, string timeZone, Func<JsonObject, DateTimeOffset?> resolveStart)
    {
        var prefix = task.StrOr("due_date"); prefix = prefix.Length > 10 ? prefix[..10] : prefix;
        if (task.StrOr("time_zone").Length == 0 || resolveStart(task) is not { } instant) return prefix;
        var zone = Zone(timeZone) ?? TimeZoneInfo.Local;
        return Key(DayOf(instant, zone));
    }

    /// <summary>Day key of an instant in a zone.</summary>
    public static string DayKey(DateTimeOffset instant, TimeZoneInfo zone) => Key(DayOf(instant, zone));
}

/// <summary>Account-owned meanings of relative date phrases (<c>view_preferences</c> row "dates").</summary>
public sealed class FilterDatePreferences : IEquatable<FilterDatePreferences>
{
    /// <summary>Row id of the preferences record.</summary>
    public const string RecordId = "dates";
    /// <summary>Phrases whose meaning depends on the preferences.</summary>
    public static readonly HashSet<string> Phrases = new() { "next week", "this weekend", "next weekend" };
    /// <summary>Gregorian weekday (Sunday=1) that starts next week.</summary>
    public int NextWeek { get; }
    /// <summary>Gregorian weekday (Sunday=1) that starts the weekend.</summary>
    public int Weekend { get; }
    /// <summary>Defaults: Monday and Saturday.</summary>
    public FilterDatePreferences(int nextWeek = 2, int weekend = 7) { NextWeek = nextWeek; Weekend = weekend; }
    /// <summary>The stored document <c>{version:1,next_week,weekend}</c>.</summary>
    public JsonObject Document() => new() { ["version"] = 1, ["next_week"] = NextWeek, ["weekend"] = Weekend };
    /// <summary>Parses a stored document; null means defaults. Throws when unsupported.</summary>
    public static FilterDatePreferences FromDocument(JsonNode? document)
    {
        if (document is null) return new FilterDatePreferences();
        if (document.ToJsonString().Length > 2048 || document is not JsonObject o || !IsNumber(o["version"], 1)
            || Weekday(o["next_week"]) is not { } week || Weekday(o["weekend"]) is not { } weekend)
            throw new FilterFailure("These date preferences are unsupported. Update Taskfold before changing them.");
        return new FilterDatePreferences(week, weekend);
    }
    static bool IsNumber(JsonNode? n, double v) => TaskRow.NumberOf(n) == v;
    static int? Weekday(JsonNode? n)
    {
        if (TaskRow.NumberOf(n) is not { } d) return null;
        return double.IsFinite(d) && Math.Round(d) == d && d is >= 1 and <= 7 ? (int)d : null;
    }
    /// <summary>The stored "dates" row for an account in <c>view_preferences</c>.</summary>
    public static JsonObject? Row(IEnumerable<JsonObject> viewPreferences, string account)
        => viewPreferences.FirstOrDefault(r => r.Id() == RecordId && string.Equals(r.StrOr("user_id"), account, StringComparison.OrdinalIgnoreCase));
    /// <summary>Resolves a preference-dependent phrase relative to an origin day.</summary>
    public DateOnly? Resolve(string phrase, DateOnly origin)
    {
        if (!Phrases.Contains(phrase) || Weekend is < 1 or > 7 || NextWeek is < 1 or > 7) return null;
        var target = phrase == "next week" ? NextWeek : Weekend;
        var distance = (((target - ((int)origin.DayOfWeek + 1)) % 7) + 7) % 7;
        var days = phrase == "next weekend" ? distance + 7 : phrase == "next week" && distance == 0 ? 7 : distance;
        return origin.AddDays(days);
    }
    /// <inheritdoc/>
    public bool Equals(FilterDatePreferences? other) => other is not null && other.NextWeek == NextWeek && other.Weekend == Weekend;
    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as FilterDatePreferences);
    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(NextWeek, Weekend);
}

/// <summary>English civil-date phrases (private port of the Swift natural date resolver used by filters).</summary>
public static class FilterDatePhrases
{
    static readonly string[] Months = ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];
    static readonly string[] Weekdays = ["sunday", "monday", "tuesday", "wednesday", "thursday", "friday", "saturday"];
    static readonly string MonthPattern = "(?:" + string.Join("|", Months.SelectMany(m => new[] { m, m[..3] })) + ")";

    /// <summary>True when the phrase depends on the account date preferences.</summary>
    public static bool UsesDatePreferences(string raw)
    {
        var text = Normalize(raw);
        return FilterDatePreferences.Phrases.Any(p => text == p || text.EndsWith(" before " + p, StringComparison.Ordinal) || text.EndsWith(" after " + p, StringComparison.Ordinal));
    }

    /// <summary>Lowercase, trimmed, single-space text.</summary>
    public static string Normalize(string raw) => string.Join(" ", raw.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    static string[]? Match(string text, string pattern)
    {
        var m = Regex.Match(text, "^(?:" + pattern + ")$", RegexOptions.CultureInvariant);
        if (!m.Success) return null;
        return m.Groups.Cast<Group>().Select(g => g.Success ? g.Value : "").ToArray();
    }

    /// <summary>Resolves a phrase to a civil day relative to <paramref name="origin"/> (inclusive weekday semantics).</summary>
    public static DateOnly? Resolve(string raw, DateOnly origin, FilterDatePreferences? preferences)
    {
        var text = Normalize(raw);
        if (TaskRow.Scalars(text) > 240) return null;
        if (Match(text, @"((?:(?:[-+]?\d+|[a-z]+)\s+(?:days?|weeks?|months?|years?)\s+(?:before|after)\s+)+)(.+)") is { } m)
        {
            var prefix = m[1]; var baseText = m[2];
            var offsets = Regex.Matches(prefix, @"(\S+)\s+(\S+)\s+(before|after)\s+");
            if (offsets.Count is < 1 or > 4) return null;
            int days = 0, magnitude = 0;
            foreach (Match offset in offsets)
            {
                var rawCount = offset.Groups[1].Value; var unit = offset.Groups[2].Value;
                if (!(rawCount == "one" || (rawCount.Length > 0 && rawCount.All(c => c is >= '0' and <= '9')))) return null;
                int count;
                if (rawCount == "one") count = 1; else if (!int.TryParse(rawCount, NumberStyles.None, CultureInfo.InvariantCulture, out count)) return null;
                if (count is < 0 or > 3650 || unit is not ("day" or "days" or "week" or "weeks")) return null;
                var multiplier = unit.StartsWith("week", StringComparison.Ordinal) ? 7 : 1;
                if (count > (3650 - magnitude) / multiplier) return null;
                var delta = count * multiplier; magnitude += delta;
                days += offset.Groups[3].Value == "before" ? -delta : delta;
            }
            if (Resolve(baseText, origin, preferences) is not { } anchor) return null;
            var shifted = anchor.AddDays(days);
            return shifted.Year is >= 1 and <= 9999 ? shifted : null;
        }
        if (text.Length == 10 && Match(text, @"\d{4}-\d{2}-\d{2}") is not null) return CivilDay.Parse(text);
        switch (text) { case "today": return origin; case "tomorrow": return origin.AddDays(1); case "yesterday": return origin.AddDays(-1); }
        if (FilterDatePreferences.Phrases.Contains(text)) return preferences?.Resolve(text, origin);
        if (text == "next month") return origin.AddMonths(1);
        if (text == "next year") return origin.Year + 1 <= 9999 ? new DateOnly(origin.Year + 1, 1, 1) : null;
        if (text == "end of month") return new DateOnly(origin.Year, origin.Month, DateTime.DaysInMonth(origin.Year, origin.Month));
        if (text == "end of year") return new DateOnly(origin.Year, 12, 31);
        var weekdayText = text.StartsWith("next ", StringComparison.Ordinal) ? text[5..] : text;
        var wd = Array.FindIndex(Weekdays, d => d == weekdayText || d[..3] == weekdayText);
        if (wd >= 0)
        {
            var delta = (((wd - (int)origin.DayOfWeek) % 7) + 7) % 7;
            return origin.AddDays(delta == 0 && text.StartsWith("next ", StringComparison.Ordinal) ? 7 : delta);
        }
        string name, dayText, yearText;
        if (Match(text, "(" + MonthPattern + @")\s+(\d+)(?:st|nd|rd|th)?(?:,?\s+(\d{4}))?") is { } a) { name = a[1]; dayText = a[2]; yearText = a[3]; }
        else if (Match(text, @"(\d+)(?:st|nd|rd|th)?\s+(" + MonthPattern + @")(?:\s+(\d{4}))?") is { } b) { dayText = b[1]; name = b[2]; yearText = b[3]; }
        else return null;
        var mi = Array.FindIndex(Months, mo => mo == name || mo[..3] == name);
        if (mi < 0 || !int.TryParse(dayText, NumberStyles.None, CultureInfo.InvariantCulture, out var day) || day is < 1 or > 31) return null;
        if (yearText.Length > 0)
        {
            var y = int.Parse(yearText, CultureInfo.InvariantCulture);
            return y >= 1 && day <= DateTime.DaysInMonth(y, mi + 1) ? new DateOnly(y, mi + 1, day) : null;
        }
        for (int offset = 0; offset <= 8 && origin.Year + offset <= 9999; offset++)
        {
            var y = origin.Year + offset;
            if (day <= DateTime.DaysInMonth(y, mi + 1)) { var d = new DateOnly(y, mi + 1, day); if (d >= origin) return d; }
        }
        return null;
    }
}
