using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

static class FilterText
{
    public static bool Digits(string s) => s.Length > 0 && s.All(c => c is >= '0' and <= '9');
    public static string Words(string raw) => string.Join(" ", raw.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public static bool TryInt(string s, out int n) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out n);
    public static string Quote(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    /// <summary>Case and diacritic folding (Swift folding with caseInsensitive + diacriticInsensitive).</summary>
    public static List<Rune> Fold(string v)
    {
        var d = v.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var r in d.EnumerateRunes())
            if (Rune.GetUnicodeCategory(r) != UnicodeCategory.NonSpacingMark) sb.Append(r.ToString());
        return sb.ToString().ToLowerInvariant().EnumerateRunes().ToList();
    }
    public static string FoldString(string v) => string.Concat(Fold(v).Select(r => r.ToString()));
}

/// <summary>Clock predicates use the viewer's wall minute; dated time predicates compare instants.</summary>
public static class FilterTimeReference
{
    /// <summary>Field to expression prefix.</summary>
    public static readonly IReadOnlyDictionary<string, string> Expressions = new Dictionary<string, string> { ["planned_time_on"] = "time", ["planned_time_before"] = "time before", ["planned_time_after"] = "time after" };

    /// <summary>Canonical HH:mm for 14:00, 2pm, 2:30 pm.</summary>
    public static string Canonical(string raw)
    {
        var text = raw.ToLowerInvariant().Trim();
        var compact = text.Replace(" ", "");
        bool spaceOk = !text.Contains(' ') || text.EndsWith(" am", StringComparison.Ordinal) || text.EndsWith(" pm", StringComparison.Ordinal);
        var head = text.Length >= 3 ? text[..^3] : "";
        if (!spaceOk || head.Contains(' ')) throw new FilterFailure("Use a time such as 14:00 or 2pm.");
        var suffix = compact.EndsWith("am", StringComparison.Ordinal) ? "am" : compact.EndsWith("pm", StringComparison.Ordinal) ? "pm" : "";
        var clock = suffix.Length == 0 ? compact : compact[..^2];
        var parts = clock.Split(':');
        bool ok = (suffix.Length == 0 ? parts.Length == 2 : parts.Length is 1 or 2) && parts.All(p => p.Length > 0 && FilterText.Digits(p)) && parts[0].Length <= 2;
        int hour = 0, minute = 0;
        if (ok) { hour = int.Parse(parts[0], CultureInfo.InvariantCulture); ok = suffix.Length == 0 ? hour is >= 0 and <= 23 : hour is >= 1 and <= 12; }
        if (ok && parts.Length == 2) { ok = parts[1].Length == 2; if (ok) minute = int.Parse(parts[1], CultureInfo.InvariantCulture); }
        if (!ok || minute is < 0 or > 59) throw new FilterFailure("Use a time such as 14:00 or 2pm.");
        var h = suffix.Length == 0 ? hour : hour % 12 + (suffix == "pm" ? 12 : 0);
        return $"{h:00}:{minute:00}";
    }

    /// <summary>Splits "day at clock".</summary>
    public static (string Day, string Clock)? Split(string reference)
    {
        var parts = reference.Split(" at ");
        if (parts.Length != 2 || parts[0].Length == 0) return null;
        try { return (parts[0], Canonical(parts[1])); } catch (FilterFailure) { return null; }
    }

    /// <summary>The instant of "day at clock" in the viewer zone.</summary>
    public static DateTimeOffset? Boundary(string reference, string today, string timeZone, FilterDatePreferences? prefs)
    {
        if (Split(reference) is not { } parts || CivilDay.Zone(timeZone) is not { } zone) return null;
        if (FilterDateReference.Day(parts.Day, today, timeZone, prefs) is not { } day || CivilDay.Parse(day) is not { } date) return null;
        var clock = parts.Clock.Split(':').Select(int.Parse).ToArray();
        return CivilDay.WallTime(date, clock[0], clock[1], zone);
    }

    /// <summary>Start instant of a strictly timed task; malformed or date-only tasks have none.</summary>
    public static DateTimeOffset? Start(JsonObject task, string timeZone)
    {
        var raw = task.StrOr("due_time"); var pieces = raw.Split(':');
        if (pieces.Length is < 2 or > 3 || !pieces.All(p => p.Length == 2 && FilterText.Digits(p))) return null;
        if (pieces.Length == 3 && int.Parse(pieces[2], CultureInfo.InvariantCulture) > 59) return null;
        var head = raw.Length >= 5 ? raw[..5] : raw;
        string canon; try { canon = Canonical(head); } catch (FilterFailure) { return null; }
        if (canon != head || CivilDay.Zone(timeZone) is not { } zone) return null;
        return CivilDay.TaskStart(task, zone);
    }

    /// <summary>The viewer wall minute "HH:mm" of a timed task.</summary>
    public static string? Minute(JsonObject task, string timeZone)
    {
        if (Start(task, timeZone) is not { } start || CivilDay.Zone(timeZone) is not { } zone) return null;
        var wall = CivilDay.Wall(start, zone);
        return $"{wall.Hour:00}:{wall.Minute:00}";
    }
}

/// <summary>Elapsed windows are minute-resolution instants, independent of calendar day lengths.</summary>
public static class FilterClockWindow
{
    /// <summary>Fields that accept elapsed windows.</summary>
    public static readonly HashSet<string> Fields = new() { "planned_before", "planned_after", "effective_due_before", "effective_due_after" };

    /// <summary>Minutes offset for "now", "in 2 hours", "-30 minutes"; null when not a window.</summary>
    public static int? Offset(string raw)
    {
        var text = FilterText.Words(raw);
        if (text == "now") return 0;
        var words = text.Split(' ');
        string count, unit; int sign;
        if (words.Length == 3 && words[0] == "in") { count = words[1]; unit = words[2]; sign = 1; }
        else if (words.Length == 2 && words[0].Length > 0 && (words[0][0] == '+' || words[0][0] == '-')) { count = words[0][1..]; unit = words[1]; sign = words[0][0] == '-' ? -1 : 1; }
        else return null;
        if (unit is not ("minute" or "minutes" or "hour" or "hours")) return null;
        int number;
        if (count == "one") number = 1; else if (!FilterText.Digits(count) || !int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out number)) return null;
        if (number is < 1 or > 10080) return null;
        var multiplier = unit.StartsWith("hour", StringComparison.Ordinal) ? 60 : 1;
        if (number > 10080 / multiplier) return null;
        return number * multiplier * sign;
    }

    /// <summary>Canonical "+2 hours" / "-1 minute" / "now".</summary>
    public static string? Canonical(string raw)
    {
        if (Offset(raw) is not { } value) return null;
        if (value == 0) return "now";
        bool hours = Math.Abs(value) % 60 == 0; int count = hours ? Math.Abs(value) / 60 : Math.Abs(value);
        return (value > 0 ? "+" : "-") + count + " " + (hours ? (count == 1 ? "hour" : "hours") : (count == 1 ? "minute" : "minutes"));
    }

    /// <summary>Floors an instant to its minute.</summary>
    public static DateTimeOffset Minute(DateTimeOffset now) => DateTimeOffset.FromUnixTimeSeconds((long)Math.Floor(now.ToUnixTimeSeconds() / 60.0) * 60);

    /// <summary>The boundary instant for a window and the injected clock.</summary>
    public static DateTimeOffset? Boundary(string reference, DateTimeOffset? now)
    {
        if (Offset(reference) is not { } delta || now is not { } n) return null;
        return Minute(n).AddMinutes(delta);
    }
}

/// <summary>Civil-day references stay relative in persisted queries.</summary>
public static class FilterDateReference
{
    /// <summary>Field to expression prefix.</summary>
    public static readonly IReadOnlyDictionary<string, string> Expressions = new Dictionary<string, string>
    {
        ["planned_on"] = "date", ["planned_before"] = "date before", ["planned_after"] = "date after",
        ["effective_due_on"] = "effective-due", ["effective_due_before"] = "effective-due before", ["effective_due_after"] = "effective-due after",
        ["deadline_on"] = "deadline on", ["deadline_before_day"] = "deadline before", ["deadline_after"] = "deadline after",
    };

    static int? Offset(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 3 && words[0] == "in" && words[2] is "day" or "days" && FilterText.TryInt(words[1], out var n) && n is >= 0 and <= 3650) return n;
        if (words.Length == 3 && words[1] is "day" or "days" && words[2] == "ago" && FilterText.TryInt(words[0], out var m) && m is >= 0 and <= 3650) return -m;
        return null;
    }

    /// <summary>Canonical stored text for a date phrase (throws <see cref="FilterFailure"/>).</summary>
    public static string Canonical(string raw, bool allowTime = true, bool allowElapsed = false)
    {
        var text = FilterText.Words(raw);
        if (text.Length == 0 || TaskRow.Scalars(text) > 80) throw new FilterFailure("Enter a date or a short date phrase.");
        if (allowElapsed && FilterClockWindow.Canonical(text) is { } window) return window;
        if (text.Contains(" at ", StringComparison.Ordinal))
        {
            if (!allowTime || FilterTimeReference.Split(text) is not { } parts) throw new FilterFailure("Use a date and time such as today at 14:00. Deadlines take a date only.");
            return Canonical(parts.Day, false) + " at " + parts.Clock;
        }
        if (Offset(text) is { } delta) return delta == 0 ? "today" : delta > 0 ? $"in {delta} days" : $"{-delta} days ago";
        if (FilterDatePhrases.Resolve(text, new DateOnly(2000, 1, 1), new FilterDatePreferences()) is null) throw new FilterFailure("Enter a valid date phrase. Use at 14:00 to add a time.");
        return text;
    }

    /// <summary>Resolves a reference to a civil day key relative to <paramref name="today"/>.</summary>
    public static string? Day(string reference, string today, string timeZone, FilterDatePreferences? prefs)
    {
        if (CivilDay.Parse(today) is not { } anchor) return null;
        DateOnly? date = Offset(reference) is { } delta ? anchor.AddDays(delta) : FilterDatePhrases.Resolve(reference, anchor, prefs);
        return date is { } d ? CivilDay.Key(d) : null;
    }
}

/// <summary>Creation dates are recorded metadata, independent of plans and deadlines.</summary>
public static class FilterCreationReference
{
    /// <summary>Field to expression prefix.</summary>
    public static readonly IReadOnlyDictionary<string, string> Expressions = new Dictionary<string, string> { ["created_on"] = "created", ["created_before"] = "created before", ["created_after"] = "created after" };

    /// <summary>Canonical creation date text.</summary>
    public static string Canonical(string raw)
    {
        var text = FilterText.Words(raw);
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && parts[0].StartsWith('-') && parts[1] is "day" or "days")
        {
            var digits = parts[0][1..];
            if (!FilterText.Digits(digits) || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) || offset > 3650) throw new FilterFailure("Use a day offset from -0 to -3650 days.");
            return FilterDateReference.Canonical($"{offset} days ago", false);
        }
        try { return FilterDateReference.Canonical(text, false); }
        catch (FilterFailure) when (!FilterDatePreferences.Phrases.Contains(text))
        {
            throw new FilterFailure("Enter a creation date without a time. Try today, yesterday or -30 days.");
        }
    }

    static readonly Regex Full = new(@"^\d{4}-\d{2}-\d{2}T(?:[01]\d|2[0-3]):[0-5]\d:[0-5]\d(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant);
    /// <summary>The viewer civil day a task was created, or null for absent/malformed metadata.</summary>
    public static string? Day(JsonObject task, string timeZone)
    {
        var value = task.StrOr("created_at");
        if (value.Length == 10 && CivilDay.Parse(value) is not null) return value;
        if (!Full.IsMatch(value) || CivilDay.Parse(value[..10]) is null || CivilDay.Instant(value) is not { } instant || CivilDay.Zone(timeZone) is not { } zone) return null;
        return CivilDay.DayKey(instant, zone);
    }
}

/// <summary>Name patterns are explicit dynamic selectors; exact targets retain their stored ids.</summary>
public static class FilterNamePattern
{
    /// <summary>Field to expression prefix.</summary>
    public static readonly IReadOnlyDictionary<string, string> Expressions = new Dictionary<string, string> { ["project_name"] = "project matching", ["section_name"] = "section matching", ["label_name"] = "label matching", ["assignee_name"] = "assignee matching" };

    /// <summary>Validates a pattern (1-120 scalars, only * and backslash may be escaped).</summary>
    public static string Canonical(string raw)
    {
        var value = raw.Trim();
        if (value.Length == 0 || TaskRow.Scalars(value) > 120 || TaskRow.HasControl(value)) throw new FilterFailure("Enter a name pattern of 1–120 characters. Use * for any characters.");
        bool escaped = false;
        foreach (var c in value)
        {
            if (escaped) { if (c != '*' && c != '\\') throw new FilterFailure("Only * and backslash can be escaped in a name pattern."); escaped = false; }
            else if (c == '\\') escaped = true;
        }
        if (escaped) throw new FilterFailure("Finish the escaped character in the name pattern.");
        return value;
    }

    /// <summary>Case- and accent-insensitive wildcard match using bounded dynamic programming.</summary>
    public static bool Matches(string name, string pattern)
    {
        string p; try { p = Canonical(pattern); } catch (FilterFailure) { return false; }
        if (TaskRow.Scalars(name) > 400) return false;
        var tokens = new List<Rune?>(); bool escaped = false;
        foreach (var r in FilterText.Fold(p))
        {
            if (escaped) { tokens.Add(r); escaped = false; }
            else if (r.Value == '\\') escaped = true;
            else tokens.Add(r.Value == '*' ? null : r);
        }
        var chars = FilterText.Fold(name);
        var previous = new bool[chars.Count + 1]; previous[0] = true;
        foreach (var token in tokens)
        {
            var next = new bool[previous.Length];
            if (token is null) next[0] = previous[0];
            for (int i = 0; i < chars.Count; i++)
                next[i + 1] = token is { } t ? previous[i] && t == chars[i] : previous[i + 1] || next[i];
            previous = next;
        }
        return previous[chars.Count];
    }
}

/// <summary>Civil-day ranges remain relative; they never choose a capture date.</summary>
public static class FilterDayWindow
{
    /// <summary>Field to base expression prefix.</summary>
    public static readonly IReadOnlyDictionary<string, string> Expressions = new Dictionary<string, string>
    {
        ["planned_next_days"] = "date", ["planned_past_days"] = "date", ["effective_due_next_days"] = "effective-due",
        ["effective_due_past_days"] = "effective-due", ["deadline_next_days"] = "deadline on", ["deadline_past_days"] = "deadline on",
    };

    /// <summary>Parses "3 days"/"-3 days" into a window predicate, or null when not a window phrase.</summary>
    public static FilterRule? Rule(string raw, string source)
    {
        var words = raw.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != 2 || words[1] is not ("day" or "days")) return null;
        var token = words[0]; bool past = token.StartsWith('-');
        var digits = past ? token[1..] : token;
        if (!FilterText.Digits(digits) || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 3650)
            throw new FilterFailure("Choose a range of 1–3650 days. Use 3 days for today and the next two days, or -3 days for the three days before today.");
        return FilterRule.Pred(source + (past ? "_past_days" : "_next_days"), count.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>True when the candidate civil day falls inside the window.</summary>
    public static bool Matches(string candidate, string field, string value, string today, string timeZone)
    {
        if (!int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 3650 || CivilDay.Zone(timeZone) is null
            || candidate.Length != 10 || today.Length != 10 || CivilDay.Parse(candidate) is null || CivilDay.Parse(today) is null) return false;
        bool past = field.EndsWith("_past_days", StringComparison.Ordinal);
        if (FilterDateReference.Day(past ? $"{count} days ago" : $"in {count} days", today, timeZone, new FilterDatePreferences()) is not { } boundary) return false;
        return past ? string.CompareOrdinal(candidate, boundary) >= 0 && string.CompareOrdinal(candidate, today) < 0
                    : string.CompareOrdinal(candidate, today) >= 0 && string.CompareOrdinal(candidate, boundary) < 0;
    }
}
