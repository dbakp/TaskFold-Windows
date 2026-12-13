using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Compiled, cached case-insensitive regexes (the Swift <c>QuickPatternCache</c>).</summary>
public static class PatternCache
{
    static readonly object Gate = new();
    static readonly Dictionary<string, Regex> Compiled = new();

    /// <summary>A case-insensitive, culture-invariant regex for the pattern, or null when it does not compile.</summary>
    public static Regex? CaseInsensitive(string pattern)
    {
        lock (Gate)
        {
            if (Compiled.TryGetValue(pattern, out var hit)) return hit;
            Regex regex;
            try { regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)); }
            catch (ArgumentException) { return null; }
            if (Compiled.Count >= 256) Compiled.Clear(); // some patterns embed project and label names
            Compiled[pattern] = regex;
            return regex;
        }
    }

    /// <summary>Capture groups of a full-string match (empty string for groups that did not participate), or null.</summary>
    public static string[]? FullMatch(string pattern, string input)
    {
        Regex regex;
        try { regex = new Regex("^(?:" + pattern + ")$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2)); }
        catch (ArgumentException) { return null; }
        var m = regex.Match(input);
        if (!m.Success) return null;
        return m.Groups.Cast<Group>().Select(g => g.Success ? g.Value : "").ToArray();
    }
}

/// <summary>
/// Account-owned meanings of relative date phrases ("next week", "this weekend"); accepted tasks keep concrete dates.
/// Stored in <c>view_preferences</c> row <c>dates</c> as <c>{version:1,next_week:1-7,weekend:1-7}</c> (Gregorian Sunday=1).
/// </summary>
public sealed record DatePhrasePreferences
{
    /// <summary>View-preferences row id.</summary>
    public const string RecordId = "dates";
    /// <summary>Phrases that read these preferences.</summary>
    public static readonly HashSet<string> Phrases = ["next week", "this weekend", "next weekend"];

    /// <summary>Weekday "next week" lands on (Sunday=1, Monday=2 default).</summary>
    public int NextWeek { get; init; } = 2;
    /// <summary>Weekday "this weekend" lands on (Saturday=7 default).</summary>
    public int Weekend { get; init; } = 7;

    /// <summary>The persisted document.</summary>
    public JsonObject Document() => new() { ["version"] = 1, ["next_week"] = NextWeek, ["weekend"] = Weekend };

    /// <summary>Reads a stored document; null (missing) gives the defaults. Throws <see cref="FormatException"/> for unsupported documents.</summary>
    public static DatePhrasePreferences FromDocument(JsonNode? document)
    {
        if (document is null) return new();
        if (Rec.Text(document).Length > 2048 || document is not JsonObject o || Row.NumberOf(o["version"]) != 1 ||
            Weekday(o["next_week"]) is not { } week || Weekday(o["weekend"]) is not { } weekend)
            throw new FormatException("These date preferences are unsupported. Update Taskfold before changing them.");
        return new() { NextWeek = week, Weekend = weekend };
    }

    /// <summary>A weekday number 1..7 or null.</summary>
    public static int? Weekday(JsonNode? value)
    {
        var d = Row.NumberOf(value);
        return d is { } n && double.IsFinite(n) && Math.Round(n) == n && n is >= 1 and <= 7 ? (int)n : null;
    }

    /// <summary>The document after changing one field, or null when the field/weekday is invalid or the document unsupported.</summary>
    public static JsonObject? Changing(JsonNode? document, string field, int weekday)
    {
        if (field is not ("next_week" or "weekend") || weekday is < 1 or > 7) return null;
        DatePhrasePreferences current;
        try { current = FromDocument(document); } catch (FormatException) { return null; }
        var fields = document is JsonObject o ? o.Clone() : current.Document();
        fields[field] = weekday;
        return fields;
    }

    /// <summary>Resolves a preference phrase from a day. This weekend may be today; next week is strictly future; next weekend skips one occurrence.</summary>
    public DateOnly? Resolve(string phrase, DateOnly origin)
    {
        if (!Phrases.Contains(phrase) || NextWeek is < 1 or > 7 || Weekend is < 1 or > 7) return null;
        var target = phrase == "next week" ? NextWeek : Weekend;
        var distance = (target - (Civil.Weekday(origin) + 1) + 7) % 7;
        var days = phrase == "next weekend" ? distance + 7 : phrase == "next week" && distance == 0 ? 7 : distance;
        return Civil.AddDays(origin, days);
    }
}

/// <summary>
/// English civil-date phrases (today, next friday, March 5, 3 days before next week, end of month ...). They resolve once at
/// acceptance, then use the ordinary ISO fields. Invalid named days never roll into another month; omitted years look forward.
/// </summary>
public static class QuickNaturalDateText
{
    /// <summary>Month names, lower case.</summary>
    public static readonly string[] Months = ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];
    static readonly string[] Weekdays = Recurrence.Weekdays;

    /// <summary>Alternation of month names and three-letter abbreviations.</summary>
    public static readonly string Month = "(?:" + string.Join("|", Months.SelectMany(m => new[] { m, m[..3] })) + ")";
    /// <summary>"March 5", "5 March 2027", ...</summary>
    public static readonly string Named = "(?:" + Month + @"\s+\d+(?:st|nd|rd|th)?(?:,?\s+\d{4})?|\d+(?:st|nd|rd|th)?\s+" + Month + @"(?:\s+\d{4})?)";
    /// <summary>Named dates plus next week/month/year, this weekend, end of month/year.</summary>
    public static readonly string Expanded = "(?:" + Named + @"|next\s+(?:weekend|week|month|year)|this\s+weekend|end\s+of\s+(?:month|year))\b";
    /// <summary>Anchors an offset phrase can be relative to.</summary>
    public static readonly string BaseBoundary = "(?:" + Named + @"|\d{4}-\d{2}-\d{2}|today|tomorrow|yesterday|this\s+weekend|next\s+(?:weekend|week|month|year|" + string.Join("|", Weekdays) + @")|end\s+of\s+(?:month|year)|" + string.Join("|", Weekdays.SelectMany(w => new[] { w, w[..3] })) + @")\b";
    /// <summary>"3 days before ", "one week after ".</summary>
    public const string OffsetPrefix = @"(?:[-+]?\d+|[a-z]+)\s+(?:days?|weeks?|months?|years?)\s+(?:before|after)\s+";
    const string FallbackBoundary = @"(?:next\s+)?\S+(?:\s+\d+(?:st|nd|rd|th)?(?:\s+\d{4})?)?";
    /// <summary>One or more offsets then a supported anchor.</summary>
    public static readonly string Compound = "(?:" + OffsetPrefix + ")+" + BaseBoundary;
    /// <summary>Like <see cref="Compound"/> but consumes unsupported anchors too, so a declined phrase leaves nothing behind.</summary>
    public static readonly string CapturedCompound = "(?:" + OffsetPrefix + ")+(?:" + BaseBoundary + "|" + FallbackBoundary + ")";
    /// <summary>A boundary: compound or base.</summary>
    public static readonly string Boundary = "(?:" + Compound + "|" + BaseBoundary + ")";
    /// <summary>Boundary that also consumes unsupported phrases.</summary>
    public static readonly string CapturedBoundary = "(?:" + CapturedCompound + "|" + BaseBoundary + "|" + FallbackBoundary + ")";

    static string Normalize(string raw) => string.Join(" ", raw.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>True when the phrase depends on the next-week / weekend preferences.</summary>
    public static bool UsesDatePreferences(string raw)
    {
        var text = Normalize(raw);
        return DatePhrasePreferences.Phrases.Any(p => text == p || text.EndsWith(" before " + p, StringComparison.Ordinal) || text.EndsWith(" after " + p, StringComparison.Ordinal));
    }

    /// <summary>Resolves a phrase to a day relative to <paramref name="origin"/> (the reference day), or null when unsupported.</summary>
    public static DateOnly? Resolve(string raw, DateOnly origin, bool inclusiveWeekday = false, DatePhrasePreferences? preferences = null, bool defaultPreferences = true)
    {
        var prefs = preferences ?? (defaultPreferences ? new DatePhrasePreferences() : null);
        var text = Normalize(raw);
        if (text.Length > 240) return null;
        string[]? Match(string pattern) => PatternCache.FullMatch(pattern, text);
        if (Match(@"((?:(?:[-+]?\d+|[a-z]+)\s+(?:days?|weeks?|months?|years?)\s+(?:before|after)\s+)+)(.+)") is { } m)
        {
            var prefix = m[1]; var baseText = m[2];
            var offsets = Regex.Matches(prefix, @"(\S+)\s+(\S+)\s+(before|after)\s+");
            if (offsets.Count is < 1 or > 4) return null;
            long days = 0, magnitude = 0;
            foreach (Match offset in offsets)
            {
                var rawCount = offset.Groups[1].Value; var unit = offset.Groups[2].Value;
                if (!(rawCount == "one" || (rawCount.Length > 0 && rawCount.All(c => c is >= '0' and <= '9')))) return null;
                if (!(rawCount == "one" ? true : int.TryParse(rawCount, NumberStyles.None, CultureInfo.InvariantCulture, out _))) return null;
                var count = rawCount == "one" ? 1 : int.Parse(rawCount, CultureInfo.InvariantCulture);
                if (count is < 0 or > 3650 || !(unit is "day" or "days" or "week" or "weeks")) return null;
                var multiplier = unit.StartsWith("week", StringComparison.Ordinal) ? 7 : 1;
                if (count > (3650 - magnitude) / multiplier) return null;
                var delta = count * multiplier; magnitude += delta;
                days += offset.Groups[3].Value == "before" ? -delta : delta;
            }
            if (Resolve(baseText, origin, inclusiveWeekday, prefs, false) is not { } anchor) return null;
            return Civil.AddDays(anchor, (int)days);
        }
        if (text.Length == 10 && Match(@"\d{4}-\d{2}-\d{2}") is not null) return Civil.Parse(text);
        if (text == "today") return origin;
        if (text == "tomorrow") return Civil.AddDays(origin, 1);
        if (text == "yesterday") return Civil.AddDays(origin, -1);
        if (DatePhrasePreferences.Phrases.Contains(text)) return prefs?.Resolve(text, origin);
        if (text == "next month") return Civil.AddMonths(origin, 1);
        if (text == "next year") return Civil.Make(origin.Year + 1, 1, 1);
        if (text is "end of month" or "end of year")
            return text == "end of month" ? new DateOnly(origin.Year, origin.Month, DateTime.DaysInMonth(origin.Year, origin.Month)) : new DateOnly(origin.Year, 12, 31);
        var weekday = text.StartsWith("next ", StringComparison.Ordinal) ? text[5..] : text;
        var wi = Array.FindIndex(Weekdays, w => w == weekday || w[..3] == weekday);
        if (wi >= 0)
        {
            var delta = (wi - Civil.Weekday(origin) + 7) % 7;
            return Civil.AddDays(origin, delta == 0 && (!inclusiveWeekday || text.StartsWith("next ", StringComparison.Ordinal)) ? 7 : delta);
        }
        string name, dayText, yearText;
        if (Match("(" + Month + @")\s+(\d+)(?:st|nd|rd|th)?(?:,?\s+(\d{4}))?") is { } a) { name = a[1]; dayText = a[2]; yearText = a[3]; }
        else if (Match(@"(\d+)(?:st|nd|rd|th)?\s+(" + Month + @")(?:\s+(\d{4}))?") is { } b) { dayText = b[1]; name = b[2]; yearText = b[3]; }
        else return null;
        var monthIndex = Array.FindIndex(Months, mo => mo == name || mo[..3] == name);
        if (monthIndex < 0 || !int.TryParse(dayText, NumberStyles.None, CultureInfo.InvariantCulture, out var day) || day is < 1 or > 31) return null;
        if (yearText.Length > 0)
            return int.TryParse(yearText, NumberStyles.None, CultureInfo.InvariantCulture, out var y) ? Civil.Make(y, monthIndex + 1, day) : null;
        for (var offset = 0; offset <= 8; offset++)
        {
            if (origin.Year + offset > 9999) continue;
            if (Civil.Make(origin.Year + offset, monthIndex + 1, day) is { } date && date >= origin) return date;
        }
        return null;
    }
}

/// <summary>Planned-clock text: noon, midnight, "in the evening", "at 9", "2pm", "14:30".</summary>
public static class ClockText
{
    const string Period = "(?:morning|afternoon|evening|night)";
    /// <summary>A clock expression (without "at").</summary>
    public static readonly string Clock = "(?:noon|midnight|" + Period + @"|\d+(?:[:.]\d+)+(?:\s*(?:am|pm))?|\d+\s*(?:am|pm))";
    /// <summary>Clock expression with the "in the evening" and "at ..." forms.</summary>
    public static readonly string Body = @"(?:in\s+the\s+" + Period + "|at\\s+(?:noon|midnight|" + Period + @"|\d+(?:[:.]\d+)*(?:\s*(?:am|pm))?)|" + Clock + ")";
    /// <summary>What may not follow a clock.</summary>
    public const string Ending = @"(?![\p{L}\p{N}_:/]|\.[\p{L}\p{N}])";
    /// <summary>Full planned-clock pattern with its leading boundary.</summary>
    public static readonly string Pattern = @"(?<![\p{L}\p{N}_:/.])" + Body + Ending;

    /// <summary>
    /// Normalises a clock phrase to <c>HH:mm</c> (morning 09:00, afternoon 12:00, evening 19:00, night 22:00, noon, midnight),
    /// or null when it is not a valid time.
    /// </summary>
    public static string? Canonical(string raw)
    {
        var text = string.Join(" ", raw.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var hasAt = text.StartsWith("at ", StringComparison.Ordinal);
        if (hasAt) text = text[3..].Trim();
        if (text.StartsWith("in the ", StringComparison.Ordinal)) text = text[7..];
        switch (text)
        {
            case "morning": return "09:00";
            case "afternoon": return "12:00";
            case "evening": return "19:00";
            case "night": return "22:00";
            case "noon": return "12:00";
            case "midnight": return "00:00";
        }
        if (hasAt && text.Length is > 0 and <= 2 && text.All(c => c is >= '0' and <= '9')) text += ":00";
        return TimeReference(text.Replace('.', ':'));
    }

    /// <summary>Parses "14:00", "2pm", "2:30 pm" (the filter time reference); null when invalid.</summary>
    public static string? TimeReference(string raw)
    {
        var text = raw.ToLowerInvariant().Trim();
        var compact = text.Replace(" ", "");
        if (text.Contains(' ') && !(text.EndsWith(" am", StringComparison.Ordinal) || text.EndsWith(" pm", StringComparison.Ordinal))) return null;
        if (text.Length >= 3 && text[..^3].Contains(' ')) return null;
        var suffix = compact.EndsWith("am", StringComparison.Ordinal) ? "am" : compact.EndsWith("pm", StringComparison.Ordinal) ? "pm" : "";
        var clock = suffix.Length == 0 ? compact : compact[..^2];
        var parts = clock.Split(':');
        if (suffix.Length == 0 ? parts.Length != 2 : parts.Length is < 1 or > 2) return null;
        if (parts.Any(p => p.Length == 0 || !p.All(c => c is >= '0' and <= '9'))) return null;
        if (parts[0].Length > 2 || !int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var hour)) return null;
        if (suffix.Length == 0 ? hour is < 0 or > 23 : hour is < 1 or > 12) return null;
        if (parts.Length > 1 && parts[1].Length != 2) return null;
        var minute = parts.Length == 1 ? 0 : int.Parse(parts[1], CultureInfo.InvariantCulture);
        if (minute is < 0 or > 59) return null;
        var h = suffix.Length == 0 ? hour : hour % 12 + (suffix == "pm" ? 12 : 0);
        return $"{h:00}:{minute:00}";
    }
}

/// <summary>
/// Repeat phrases ("every weekday", "every 2 weeks", "every first monday", "every! month", "daily until friday", "every day for 5 times").
/// Complete phrases are protected as one unit when declined or invalid so an end date or weekday cannot be consumed by the planned-date parser.
/// </summary>
public static class QuickRecurrenceText
{
    const string Day = @"(?:sunday|monday|tuesday|wednesday|thursday|friday|saturday|sun|mon|tue|wed|thu|fri|sat)\b";
    const string Ordinal = @"(?:first|second|third|fourth|fifth|last|\d+(?:st|nd|rd|th)?)";
    static readonly string[] MonthNames = QuickNaturalDateText.Months;
    static readonly string Days = Day + @"(?:(?:\s*,\s*(?:and\s+)?|\s+and\s+)(?!(?:every!?|daily|weekly|monthly|yearly)\b)[\p{L}\p{N}_-]+\b)*";
    static readonly string MonthDays = @"\d+(?:st|nd|rd|th)?(?:(?:\s*,\s*(?:and\s+)?|\s+and\s+)(?!(?:every!?|daily|weekly|monthly|yearly)\b)[\p{L}\p{N}_-]+\b)*";
    static readonly string On = @"(?:the\s+)?(?:" + Ordinal + @"\s+" + Day + @"|[a-z]+\s+\d+(?:st|nd|rd|th)?|" + Days + "|" + MonthDays + @"|\S+)";

    /// <summary>Pattern recognising a whole repeat phrase including starting/until/for suffixes.</summary>
    public static readonly string Pattern = @"(?<![\p{L}\p{N}_!])(?:every!?\s+(?:(?:(?:\d+|other)\s+)?(?:days?|weeks?|months?|years?)\b(?:\s+on\s+" + On + @")?|(?:weekdays?|workdays?|weekends?)\b|" + Ordinal + @"\s+" + Day + "|" + Days + @"|\S+(?:\s+" + Day + @")?)|daily\b|weekly\b|monthly\b|yearly\b)(?:\s+(?:(?:starting|from|until|ending)(?:\s+on)?\s+" + QuickNaturalDateText.CapturedBoundary + @"|for\s+\S+\s+\S+))*";

    /// <summary>A parsed rule and the explicit start day (when "starting ..." was given).</summary>
    public sealed record Parsed(JsonObject Rule, string? Start);

    static int? WeekdayIndex(string value) { var i = Array.FindIndex(Recurrence.Weekdays, w => w == value || w[..3] == value); return i < 0 ? null : i; }

    static List<int>? Weekdays(string value)
    {
        var words = value.Replace("and", ",").Split(',').Select(w => w.Trim()).Where(w => w.Length > 0).ToList();
        var days = words.Select(WeekdayIndex).Where(d => d is not null).Select(d => d!.Value).ToList();
        return days.Count > 0 && words.Count == days.Count ? days.Distinct().OrderBy(d => d).ToList() : null;
    }

    static JsonArray Numbers(IEnumerable<int> values) { var a = new JsonArray(); foreach (var v in values) a.Add(v); return a; }

    /// <summary>Parses one captured repeat phrase into a rule; null when unsupported or invalid.</summary>
    public static Parsed? Parse(string raw, DateOnly today, DatePhrasePreferences? preferences = null, bool defaultPreferences = true)
    {
        var prefs = preferences ?? (defaultPreferences ? new DatePhrasePreferences() : null);
        var body = raw.ToLowerInvariant().Trim(' ', '\t');
        var rule = new JsonObject { ["interval"] = 1 };
        string? start = null;
        var suffix = @"\s+(starting|from|until|ending)(?:\s+on)?\s+(" + QuickNaturalDateText.CapturedBoundary + @")|\s+for\s+(\S+)\s+(?:occurrences?|times)\b";
        var matches = Regex.Matches(body, suffix, RegexOptions.CultureInvariant);
        var keys = new HashSet<string>();
        var dates = new Dictionary<string, string>();
        foreach (var m in matches.Reverse())
        {
            var kind = m.Groups[1].Success ? m.Groups[1].Value : "";
            var date = m.Groups[2].Success ? m.Groups[2].Value : "";
            var key = kind.Length == 0 ? "count" : kind is "starting" or "from" ? "start" : "endDate";
            if (!keys.Add(key)) return null;
            if (key == "count")
            {
                if (!int.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n is < 1 or > 999) return null;
                rule["count"] = n;
            }
            else dates[key] = date;
            body = body.Remove(m.Index, m.Length);
        }
        if (dates.TryGetValue("start", out var startRaw))
        {
            if (QuickNaturalDateText.Resolve(startRaw, today, true, prefs, false) is not { } d) return null;
            start = Civil.Key(d);
        }
        if (dates.TryGetValue("endDate", out var endRaw))
        {
            var anchor = start is not null ? Civil.Parse(start) ?? today : today;
            if (QuickNaturalDateText.Resolve(endRaw, anchor, true, prefs, false) is not { } d) return null;
            rule["endDate"] = Civil.Key(d);
        }
        if (body.StartsWith("every! ", StringComparison.Ordinal)) { rule["fromCompletion"] = true; body = body[7..]; }
        else if (body.StartsWith("every ", StringComparison.Ordinal)) body = body[6..];
        if (body is "daily" or "weekly" or "monthly" or "yearly") rule["type"] = body;
        else if (body is "weekday" or "weekdays" or "workday" or "workdays" or "weekend" or "weekends")
        {
            rule["type"] = "weekly";
            rule["daysOfWeek"] = Numbers(body.StartsWith("weekend", StringComparison.Ordinal) ? [0, 6] : [1, 2, 3, 4, 5]);
        }
        else if (Weekdays(body) is { } wk) { rule["type"] = "weekly"; rule["daysOfWeek"] = Numbers(wk); }
        else
        {
            string detail;
            if (PatternCache.FullMatch(@"(?:(\d+|other)\s+)?(day|week|month|year)s?(?:\s+on\s+(.+))?", body) is { } m)
            {
                var interval = m[1] == "other" ? 2 : int.TryParse(m[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n0) ? n0 : (m[1].Length == 0 ? 1 : 0);
                if (interval is < 1 or > 365) return null;
                rule["interval"] = interval;
                rule["type"] = m[2] switch { "day" => "daily", "week" => "weekly", "month" => "monthly", _ => "yearly" };
                detail = Regex.Replace(m[3], @"^the\s+", "");
                if (detail.Length == 0) return new Parsed(rule, start);
            }
            else { rule["type"] = "monthly"; detail = body; }
            var type = rule.StrOr("type");
            if (type == "weekly" && Weekdays(detail) is { } days) rule["daysOfWeek"] = Numbers(days);
            else if (type == "monthly" && PatternCache.FullMatch("(" + Ordinal + @")\s+(" + Day + ")", detail) is { } om && WeekdayIndex(om[2]) is { } dayIndex)
            {
                var names = new Dictionary<string, int> { ["first"] = 1, ["second"] = 2, ["third"] = 3, ["fourth"] = 4, ["fifth"] = 5, ["last"] = -1 };
                int n;
                if (names.TryGetValue(om[1], out var named)) n = named;
                else n = int.TryParse(new string(om[1].Where(char.IsDigit).ToArray()), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedN) ? parsedN : 0;
                if (!Recurrence.Ordinals.ContainsKey(n)) return null;
                rule["weekdayOrdinal"] = n; rule["weekday"] = dayIndex;
            }
            else if (type == "monthly")
            {
                var pieces = Regex.Replace(detail, @"\s*(?:,\s*(?:and\s+)?|\band\b)\s*", "|").Split('|');
                var list = new List<int>();
                foreach (var piece in pieces)
                {
                    if (PatternCache.FullMatch(@"(\d+)(?:st|nd|rd|th)?", piece) is { } pm && int.TryParse(pm[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 31) list.Add(n);
                }
                if (list.Count != pieces.Length || list.Count == 0 || list.Distinct().Count() != list.Count) return null;
                if (list.Count == 1) rule["dayOfMonth"] = list[0];
                else rule["daysOfMonth"] = Numbers(list.OrderBy(n => n));
            }
            else if (type == "yearly" && PatternCache.FullMatch(@"([a-z]+)\s+(\d+)(?:st|nd|rd|th)?", detail) is { } ym
                && Array.FindIndex(MonthNames, mo => mo == ym[1] || mo[..3] == ym[1]) is var month && month >= 0
                && int.TryParse(ym[2], NumberStyles.None, CultureInfo.InvariantCulture, out var yn) && yn is >= 1 and <= 31)
            {
                if (Civil.Make(2000, month + 1, yn) is null) return null;
                rule["monthOfYear"] = month + 1; rule["dayOfMonth"] = yn;
            }
            else return null;
        }
        return Recurrence.Valid(rule) ? new Parsed(rule, start) : null;
    }

    /// <summary>
    /// The first occurrence day for a parsed rule, and the rule completed with the anchor day-of-month / month the series
    /// needs so a short month never drifts it. Null when the rule has no valid first date on or before its end date.
    /// </summary>
    public static (JsonObject Rule, string First)? First(Parsed parsed, DateOnly today, string existing)
    {
        var rule = parsed.Rule.Clone();
        var anchor = (parsed.Start is not null ? Civil.Parse(parsed.Start) : null) ?? Civil.Parse(existing) ?? today;
        var first = anchor;
        var days = Row.ListOf(rule["daysOfWeek"]);
        if (days.Count > 0)
        {
            var weekday = Civil.Weekday(anchor);
            // A bare single weekday keeps the next-weekday behaviour. A stated starting day is inclusive, and weekday/workday sets can start today.
            var inclusive = parsed.Start is not null || existing.Length > 0 || days.Count > 1;
            var delta = days.Select(d => (Row.IntegerOf(d) - weekday + 7) % 7).Select(d => d == 0 && !inclusive ? 7 : d).Min();
            first = Civil.AddDays(anchor, delta) ?? anchor;
        }
        else if (rule.StrOr("type") == "monthly" && (!rule.IsNull("dayOfMonth") || !rule.IsNull("weekdayOrdinal") || !rule.IsNull("daysOfMonth")))
        {
            var month = Civil.MonthStart(anchor);
            DateOnly? found = null;
            for (var offset = 0; offset <= 400; offset++)
            {
                if (Civil.AddMonths(month, offset) is not { } target || target.Year > 9999) return null;
                var hit = Recurrence.MonthDates(target, rule, anchor.Day).Where(d => d >= anchor).Select(d => (DateOnly?)d).FirstOrDefault();
                if (hit is not null) { found = hit; break; }
            }
            if (found is not { } f) return null;
            first = f;
        }
        else if (rule.StrOr("type") == "yearly" && !rule.IsNull("monthOfYear"))
        {
            if (Civil.Make(anchor.Year, Row.IntegerOf(rule["monthOfYear"]), 1) is not { } month) return null;
            first = Recurrence.MonthDate(month, Row.IntegerOf(rule["dayOfMonth"]), null, null) ?? anchor;
            if (first < anchor)
            {
                if (Civil.AddYears(month, 1) is not { } nextMonth || Recurrence.MonthDate(nextMonth, Row.IntegerOf(rule["dayOfMonth"]), null, null) is not { } date) return null;
                first = date;
            }
        }
        if (!Row.FlagOf(rule["fromCompletion"]))
        {
            var type = rule.StrOr("type");
            if ((type == "monthly" || type == "yearly") && rule.IsNull("dayOfMonth") && rule.IsNull("weekdayOrdinal") && rule.IsNull("daysOfMonth")) rule["dayOfMonth"] = first.Day;
            if (type == "yearly" && rule.IsNull("monthOfYear")) rule["monthOfYear"] = first.Month;
        }
        if (rule.StrOr("endDate").Length > 0 && Civil.Parse(rule.StrOr("endDate")) is { } end && first > end) return null;
        return (rule, Civil.Key(first));
    }
}
