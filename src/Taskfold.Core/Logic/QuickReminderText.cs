using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>
/// Reminder quick-entry syntax (<c>!30m</c>, <c>!1h before</c>, <c>!tomorrow 9am</c>, <c>!later</c>, <c>!every sat 9am</c>). It is protected before task
/// dates/times are parsed, including declined or invalid expressions. An exclamation in a URL, quoted prose, or an escaped token remains ordinary text.
/// </summary>
public static class QuickReminderText
{
    static readonly string Clock = ClockText.Clock;
    const string Day = @"(?:today|tomorrow|tmr|sun(?:day)?|mon(?:day)?|tue(?:sday)?|wed(?:nesday)?|thu(?:rsday)?|fri(?:day)?|sat(?:urday)?|\d{4}-\d{2}-\d{2})";
    const string Duration = @"(?:\d+\s*(?:minutes?|mins?|m|hours?|hrs?|h|days?|d)\s*)+";

    /// <summary>Regular expression matching one whole reminder token (case-insensitive use expected).</summary>
    public static string Pattern
        => @"(?<!\S)!(?:every!?(?:(?!\bp[1-4]\b)[^\n!#/@%+{~])*|" + Day + @"(?:\s+(?:at\s+)?" + Clock + @")?|" + Duration + @"(?:before|after|b|a)?|" + Clock + @"|later|[^\s]+)(?!\S)";

    /// <summary>A deterministic UUID for a reminder created from a token, derived from <paramref name="seed"/>.</summary>
    public static string StableId(string seed) => Digest.StableUuid(seed);

    static string TrimBlanks(string s)
    {
        var start = 0; var end = s.Length;
        static bool Blank(char c) => c == ' ' || c == '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        while (start < end && Blank(s[start])) start++;
        while (end > start && Blank(s[end - 1])) end--;
        return s[start..end];
    }

    /// <summary>
    /// Reads a reminder token (including its leading "!") into a reminder, or null when it is invalid or already in the past.
    /// <paramref name="zone"/> plays the role of the Swift calendar's time zone.
    /// </summary>
    public static ReminderSpec? Spec(string raw, string id, DateTimeOffset now, TimeZoneInfo zone, DatePhrasePreferences? prefs)
    {
        var text = TrimBlanks(raw.Length > 0 ? raw[1..] : "").ToLowerInvariant();
        var zoneId = ReminderTimeZones.SourceIdentifier(zone); // the IANA name: a Windows id would not resolve on the Mac or iPhone
        if (text.StartsWith("every ", StringComparison.Ordinal))
        {
            var matches = Regex.Matches(text, @"(?:\s+at)?\s+(" + Clock + @")(?=\s|$)");
            if (matches.Count != 1) return null;
            var match = matches[0];
            if (ClockText.Canonical(match.Groups[1].Value) is not { } time) return null;
            var phrase = text.Remove(match.Index, match.Length);
            var sourceDay = Civil.Today(now, zone);
            if (QuickRecurrenceText.Parse(phrase, sourceDay, prefs, false) is not { } parsed || Row.FlagOf(parsed.Rule["fromCompletion"])) return null;
            if (ReminderCalendarSchedule.Make(phrase, time, Civil.Key(sourceDay), zoneId, prefs) is not { } initial) return null;
            var rule = initial.Rule;
            var rawFields = initial.Raw;
            // A rule with no explicit starting day begins with its next future clock.
            if (parsed.Start is null)
            {
                var unbounded = rule.Clone();
                unbounded["count"] = null;
                rawFields["recurrence"] = unbounded;
                if (ReminderCalendarSchedule.FromRaw(rawFields)?.Dates(now, 1).FirstOrDefault() is not { } next || next == default) return null;
                rawFields["start_day"] = Civil.Key(Civil.Today(next, zone));
                rawFields["recurrence"] = rule.Clone();
            }
            if (ReminderCalendarSchedule.FromRaw(rawFields) is not { } schedule || schedule.Dates(now, 1).Count == 0) return null;
            return ReminderSpec.Recurring(schedule, id);
        }
        if (text == "later") return ReminderSpec.Absolute(now.AddHours(4), id, zoneId);
        var relative = text.EndsWith("before", StringComparison.Ordinal) || text.EndsWith("after", StringComparison.Ordinal) || text.EndsWith('b') || text.EndsWith('a');
        var suffix = text.EndsWith("before", StringComparison.Ordinal) ? 6 : text.EndsWith("after", StringComparison.Ordinal) ? 5 : relative ? 1 : 0;
        var amount = TrimBlanks(text[..(text.Length - suffix)]);
        var units = Regex.Matches(amount, @"(\d+)\s*(minutes?|mins?|m|hours?|hrs?|h|days?|d)");
        var covered = string.Concat(units.Select(m => new string(m.Value.Where(c => !char.IsWhiteSpace(c)).ToArray())));
        if (units.Count > 0 && covered == new string(amount.Where(c => !char.IsWhiteSpace(c)).ToArray()))
        {
            var minutes = 0;
            foreach (Match match in units)
            {
                if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number > 10080) return null;
                var unit = match.Groups[2].Value;
                var multiplier = unit.StartsWith('d') ? 1440 : unit.StartsWith('h') ? 60 : 1;
                var value = number * multiplier;
                if (value > 10080 || minutes > 10080 - value) return null;
                minutes += value;
            }
            if (relative)
            {
                var before = text.EndsWith('b') || text.EndsWith("before", StringComparison.Ordinal);
                var offset = before ? -minutes : minutes;
                return ReminderSpec.Relative(offset, offset == 0 ? ReminderSpec.PlannedId : id);
            }
            if (minutes <= 0) return null;
            return ReminderSpec.Absolute(now.AddMinutes(minutes), id, zoneId);
        }
        var whole = Regex.Match(text, "^(?:((?:" + Day + @"))(?:\s+(?:at\s+)?)?)?(" + Clock + ")?$");
        if (!whole.Success) return null;
        var dayText = whole.Groups[1].Success ? whole.Groups[1].Value : "";
        var timeText = whole.Groups[2].Success ? whole.Groups[2].Value : "";
        if (dayText.Length == 0 && timeText.Length == 0) return null;
        int hour = 9, minute = 0;
        if (timeText.Length > 0)
        {
            if (ClockText.Canonical(timeText) is not { } canonical) return null;
            var pieces = canonical.Split(':').Select(int.Parse).ToArray();
            hour = pieces[0]; minute = pieces[1];
        }
        var today = Civil.Today(now, zone);
        DateTimeOffset? date = null;
        if (dayText.Length == 0)
        {
            date = Civil.WallTime(today, hour, minute, zone);
            if (date is { } current && current <= now && Civil.AddDays(today, 1) is { } tomorrow) date = Civil.WallTime(tomorrow, hour, minute, zone);
        }
        else if (dayText is "today" or "tomorrow" or "tmr")
        {
            if (Civil.AddDays(today, dayText == "today" ? 0 : 1) is { } day) date = Civil.WallTime(day, hour, minute, zone);
        }
        else if (Array.IndexOf(["sun", "mon", "tue", "wed", "thu", "fri", "sat"], dayText[..3]) is var weekday and >= 0 && !char.IsDigit(dayText[0]))
        {
            var delta = (weekday - Civil.Weekday(today) + 7) % 7;
            if (Civil.AddDays(today, delta) is { } day)
            {
                date = Civil.WallTime(day, hour, minute, zone);
                if (date is { } current && current <= now && Civil.AddDays(day, 7) is { } next) date = Civil.WallTime(next, hour, minute, zone);
            }
        }
        else if (Civil.Parse(dayText) is { } explicitDay) date = Civil.WallTime(explicitDay, hour, minute, zone);
        if (date is not { } when || !(when > now)) return null;
        return ReminderSpec.Absolute(when, id, zoneId);
    }

    /// <summary>
    /// Merges a parsed reminder into the task's current rows in place, retaining unknown fields/versions and an explicit planned opt-out.
    /// False when it would be a duplicate or exceed the 20-row limit.
    /// </summary>
    public static bool Merge(ReminderSpec spec, List<JsonNode?> rows)
    {
        static bool IsPlanned(JsonNode? r, string id) => r is JsonObject o && o.StrOr("id").ToLowerInvariant() == id;
        if (spec.Id == ReminderSpec.PlannedId)
        {
            var index = rows.FindIndex(r => IsPlanned(r, spec.Id));
            if (index >= 0)
            {
                if (ReminderSpec.FromRow(rows[index]) is not { LocallyEditable: true } old || ReminderSpec.Duplicates(spec, rows, spec.Id)) return false;
                old.Raw["enabled"] = true; old.Raw.Remove(ReminderAutomatic.Placeholder); rows[index] = old.Raw;
                return true;
            }
            if (rows.Count >= ReminderSpec.Maximum || ReminderSpec.Duplicates(spec, rows)) return false;
            rows.Add(spec.Raw.Clone());
            return true;
        }
        if (rows.Count == 0) rows.Add(ReminderAutomatic.LegacyPlaceholder);
        if (rows.Count >= ReminderSpec.Maximum || rows.Any(r => IsPlanned(r, spec.Id)) || ReminderSpec.Duplicates(spec, rows)) return false;
        rows.Add(spec.Raw.Clone());
        return true;
    }
}
