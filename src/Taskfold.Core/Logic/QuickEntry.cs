using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Locale-aware clock text ("9:00 AM", "09:00") shared by chips and rows.</summary>
public static class ClockFormat
{
    /// <summary>Swaps a full-stop separator between digits for a colon ("10.00" becomes "10:00").</summary>
    public static string Normalized(string text)
    {
        var sb = new StringBuilder();
        char? previous = null;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '.' && previous is { } p && char.IsDigit(p) && i + 1 < text.Length && char.IsDigit(text[i + 1])) sb.Append(':'); else sb.Append(c);
            previous = c;
        }
        return sb.ToString();
    }

    /// <summary>Hour and minute in the culture's short time pattern (default en-US).</summary>
    public static string String(int hour, int minute, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.GetCultureInfo("en-US");
        var text = new DateTime(2000, 1, 1, hour, minute, 0).ToString("t", culture);
        return Normalized(text.Replace('\u202F', ' ').Replace('\u00A0', ' '));
    }

    /// <summary>A stored "HH:mm" clock, or null when it is not a valid time.</summary>
    public static string? String(string clock, CultureInfo? culture = null)
    {
        var parts = clock.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !int.TryParse(parts[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var h) || !int.TryParse(parts[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var m) || h is < 0 or > 23 || m is < 0 or > 59) return null;
        return String(h, m, culture);
    }

    /// <summary>True when the culture writes times on a 12-hour clock.</summary>
    public static bool UsesTwelveHourClock(CultureInfo? culture = null)
    {
        var pattern = (culture ?? CultureInfo.GetCultureInfo("en-US")).DateTimeFormat.ShortTimePattern;
        pattern = Regex.Replace(pattern, "'[^']*'", "");
        return pattern.Contains('a') || pattern.Contains('t') || pattern.Contains('h') || pattern.Contains('K');
    }
}

/// <summary>Label resolution shared by task writers.</summary>
public static class TaskLabels
{
    /// <summary>Existing ids and unknown legacy values survive; only unambiguous known names become ids.</summary>
    public static List<JsonNode?> Normalized(IEnumerable<JsonNode?> values, IReadOnlyList<JsonObject> labels)
    {
        var result = new List<JsonNode?>();
        foreach (var value in values)
        {
            var resolved = value;
            if (value is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String)
            {
                var name = v.GetValue<string>();
                if (!labels.Any(l => l.Id() == name))
                {
                    var matches = labels.Where(l => l.StrOr("name") == name).ToList();
                    if (matches.Count == 1) resolved = matches[0].Id();
                }
            }
            if (!result.Any(r => Row.Eq(r, resolved))) result.Add(resolved?.DeepClone());
        }
        return result;
    }
}

/// <summary>What a quick entry can refer to: projects, sections, labels, members, plus the current surface.</summary>
public sealed class QuickEntryContext
{
    /// <summary>Visible projects.</summary>
    public List<JsonObject> Projects { get; set; } = new();
    /// <summary>Sections of all projects (project_id keyed).</summary>
    public List<JsonObject> Sections { get; set; } = new();
    /// <summary>Known labels.</summary>
    public List<JsonObject> Labels { get; set; } = new();
    /// <summary>Permission-filtered members per project id.</summary>
    public Dictionary<string, List<JsonObject>> Members { get; set; } = new();
    /// <summary>Exact reference text to an explicitly chosen directory id.</summary>
    public Dictionary<string, string> ReferenceChoices { get; set; } = new();
    /// <summary>Project the capture surface is in.</summary>
    public string CurrentProject { get; set; } = "";
    /// <summary>Current user id (for "+me").</summary>
    public string CurrentUser { get; set; } = "";
    /// <summary>Next-week / weekend meanings.</summary>
    public DatePhrasePreferences? DatePreferences { get; set; } = new();
    /// <summary>Only capture surfaces that can file under This Evening or Someday read those words as tokens.</summary>
    public bool Planning { get; set; }
    /// <summary>Culture for clock labels (default en-US).</summary>
    public CultureInfo? Culture { get; set; }

    /// <summary>Case- and diacritic-insensitive comparison key.</summary>
    public static string Key(string name)
    {
        var d = name.Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        foreach (var c in d) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }
}

/// <summary>One recognised piece of the title: its field group, the exact words it came from and the chip label.</summary>
/// <param name="Group">Field group (priority, labels, due_time, recurrence, due_date, deadline_date, duration_minutes, project_id, section_id, assigned_to, reminder_specs, planning).</param>
/// <param name="Text">The exact typed words.</param>
/// <param name="Label">Chip text.</param>
/// <param name="Start">UTF-16 offset of the words in the typed input, or -1 when they could not be located.</param>
/// <param name="Length">UTF-16 length of the words in the typed input.</param>
public sealed record QuickEntryToken(string Group, string Text, string Label, int Start = -1, int Length = 0)
{
    /// <summary>Identity (group and words), as the Swift token id.</summary>
    public string Id => Group + ":" + Text;
}

/// <summary>
/// The shared quick-entry grammar: turns a typed title into field updates and chips. Groups in
/// <c>disabled</c> are left untouched in the title and produce no updates, so a user can dismiss one chip and keep its words.
/// </summary>
public sealed class QuickEntry
{
    /// <summary>All chip group names.</summary>
    public static readonly string[] Groups = ["priority", "labels", "due_time", "recurrence", "due_date", "deadline_date", "duration_minutes", "project_id", "section_id", "assigned_to", "reminder_specs", "planning"];

    /// <summary>The remaining title after chips were removed.</summary>
    public string Title { get; private set; } = "";
    /// <summary><c>this evening</c> or <c>someday</c>, when the entry asked for a planning state.</summary>
    public PlanningSlot? Planning { get; private set; }
    /// <summary>Column updates the chips imply (reminder_specs holds the complete merged list).</summary>
    public JsonObject Updates { get; } = new();
    /// <summary>Recognised chips, in recognition order.</summary>
    public List<QuickEntryToken> Tokens { get; private set; } = new();
    /// <summary>User-facing problems; the words involved stay in the title.</summary>
    public List<string> Warnings { get; } = new();
    /// <summary>True when a project reference was unavailable/ambiguous.</summary>
    public bool ReferenceProjectBlocked { get; private set; }
    /// <summary>True when any update was recognised.</summary>
    public bool HasSuggestions => Updates.Count > 0;

    readonly List<JsonObject> knownLabels = new();
    readonly List<(ReminderSpec Spec, string Raw)> acceptedReminders = new();

    /// <summary>A smart word starts the text or follows whitespace ("docs/p1", "Q3-p2" and "a.tomorrow" are plain text), like # @ and +.</summary>
    const string Pre = @"(?<!\S)";
    /// <summary>...and ends the text, or is followed by whitespace or punctuation that does not continue a name ("p1-notes", "p1.5", "p1/x" stay plain text).</summary>
    const string Post = @"(?![\p{L}\p{N}_])(?![-./:@][\p{L}\p{N}])";

    static string NewMarker(char open, char close) => open + Guid.NewGuid().ToString("N") + close;

    /// <summary>Parses <paramref name="input"/>. <paramref name="now"/> and <paramref name="zone"/> define "today".</summary>
    public QuickEntry(string input, DateTimeOffset now, TimeZoneInfo zone, ISet<string>? disabled = null, QuickEntryContext? context = null, JsonObject? task = null)
    {
        disabled ??= new HashSet<string>();
        context ??= new QuickEntryContext();
        task ??= new JsonObject();
        var references = new QuickEntryReferences(input, context, disabled);
        Title = references.Title; foreach (var (k, v) in references.Updates) Updates[k] = v?.DeepClone();
        Tokens = references.Tokens; Warnings.AddRange(references.Warnings); knownLabels = context.Labels.ToList(); ReferenceProjectBlocked = references.BlockedProject;
        var literals = references.Literals;
        var title = Title;
        var prefs = context.DatePreferences;
        var culture = context.Culture;
        var today = Civil.Today(now, zone);

        void Protect(string pattern, bool removeEscape = false)
        {
            var regex = PatternCache.CaseInsensitive(pattern);
            if (regex is null) return;
            while (regex.Match(title) is { Success: true } found)
            {
                var original = found.Value;
                var marker = NewMarker('\uE000', '\uE001');
                literals.Add((marker, removeEscape ? original[1..] : original));
                title = title.Remove(found.Index, found.Length).Insert(found.Index, marker);
            }
        }
        Protect(@"(?<!\S)\\" + ClockText.Body + ClockText.Ending, true);
        Protect(QuickRecurrenceText.Pattern.Replace(@"(?<![\p{L}\p{N}_!])", @"(?<!\S)\\"), true);
        Protect(QuickReminderText.Pattern.Replace(@"(?<!\S)!", @"(?<!\S)\\!"), true);
        Protect(@"(?<!\S)\\" + QuickNaturalDateText.CapturedCompound, true);
        Protect(@"\\(?:[#/@%+](?:""[^""\n]*""|[^\s]+)|\{[^}]+\}|[^\s]+)", true);
        Protect(@"""[^""\n]*""");
        Protect(@"(?<!\S)(?:https?://|www\.)\S+");
        Protect(@"(?<!\S)[^\s!]+![^\s!]+");

        // This Evening / Someday are claimed before the clock pass so "evening" is not read as 7 PM; unaccepted ones are restored below.
        var planningMatches = new List<(PlanningSlot Slot, string Raw, string Marker, int Literal)>();
        if (context.Planning && !disabled.Contains("planning"))
        {
            foreach (var slot in new[] { PlanningSlot.Evening, PlanningSlot.Someday })
            {
                var regex = PatternCache.CaseInsensitive(slot == PlanningSlot.Evening ? Taskfold.Core.Planning.EveningPattern : Taskfold.Core.Planning.SomedayPattern);
                if (regex is null) continue;
                var source = title;
                foreach (var found in regex.Matches(source).Cast<Match>().Reverse())
                {
                    var raw = found.Value; var marker = NewMarker('\uE00A', '\uE00B');
                    title = title.Remove(found.Index, found.Length).Insert(found.Index, marker);
                    literals.Add((marker, raw)); planningMatches.Add((slot, raw, marker, literals.Count - 1));
                }
            }
        }
        var reminderRows = ReminderSpec.Rows(task);
        var reminderSeed = string.Join("|", reminderRows.Select(r => r is JsonObject o ? o.StrOr("id") : ""));
        if (PatternCache.CaseInsensitive(QuickReminderText.Pattern) is { } reminderRegex)
        {
            var input2 = title;
            var seen = new HashSet<string>();
            var occurrences = new Dictionary<string, int>();
            var replacements = new List<(int Index, int Length, string Text)>();
            foreach (Match match in reminderRegex.Matches(input2))
            {
                var raw = match.Value.Trim(' ', '\t'); var key = raw.ToLowerInvariant();
                var ordinal = occurrences.GetValueOrDefault(key); occurrences[key] = ordinal + 1;
                var group = "reminder_specs:" + Digest.Sha256Hex(key)[..12] + ":" + ordinal;
                var marker = NewMarker('\uE004', '\uE005');
                var accepted = false;
                if (!disabled.Contains("reminder_specs") && !disabled.Contains(group))
                {
                    var id = QuickReminderText.StableId(reminderSeed + "|" + key + "|" + ordinal);
                    if (QuickReminderText.Spec(raw, id, now, zone, prefs) is { } spec)
                    {
                        if (seen.Add(spec.SemanticKey) && QuickReminderText.Merge(spec, reminderRows))
                        {
                            acceptedReminders.Add((spec, raw));
                            Tokens.Add(new QuickEntryToken(group, raw, spec.Kind == "relative" ? spec.Label : "Remind " + spec.Label));
                            accepted = true;
                        }
                        else Warnings.Add($"“{raw}” duplicates a reminder or exceeds the 20-setting limit. Its text stays in the title.");
                    }
                    else
                    {
                        Warnings.Add(raw.ToLowerInvariant().StartsWith("!every", StringComparison.Ordinal)
                            ? $"Choose a calendar repeat and a clock time, such as !every sat 9am. Completion-based or invalid reminder rules stay in the title: “{raw}”."
                            : $"“{raw}” is not a future reminder. Try !30m, !30mb or !tomorrow 9am. Its text stays in the title.");
                    }
                }
                replacements.Add((match.Index, match.Length, accepted ? "" : marker));
                if (!accepted) literals.Add((marker, raw));
            }
            for (var i = replacements.Count - 1; i >= 0; i--)
            {
                var (index, length, text) = replacements[i];
                title = title.Remove(index, length).Insert(index, text);
            }
            if (acceptedReminders.Count > 0) Updates["reminder_specs"] = ToArray(reminderRows);
        }

        var lastMatch = -1;
        string[]? Match1(string pattern)
        {
            var regex = PatternCache.CaseInsensitive(pattern);
            var m = regex?.Match(title);
            lastMatch = m is { Success: true } ? m.Index : -1;
            return m is { Success: true } ? m.Groups.Cast<Group>().Select(g => g.Success ? g.Value : "").ToArray() : null;
        }
        void Take(string group, string text, string label)
        {
            // Remove the words where they were matched, not the first look-alike ("docs/p1-notes p1" strips the second p1).
            var i = lastMatch >= 0 && lastMatch + text.Length <= title.Length && string.CompareOrdinal(title, lastMatch, text, 0, text.Length) == 0 ? lastMatch : title.IndexOf(text, StringComparison.Ordinal);
            if (i >= 0) title = title.Remove(i, text.Length);
            Tokens.Add(new QuickEntryToken(group, text, label));
        }
        bool Enabled(string group) => !disabled.Contains(group);
        string TimeLabel(int h, int m) => ClockFormat.String(h, m, culture);
        string DayLabel(DateOnly date)
        {
            if (date == today) return "Today";
            if (NextDay(today, zone) == date) return "Tomorrow";
            var text = DueDateDisplay.Absolute(date);
            return date.Year != today.Year ? text + ", " + date.Year : text;
        }
        string DayKey(DateOnly d) => Civil.Key(d);

        if (Enabled("deadline_date") && Match1(@"\{([^}]*)\}") is { } dm)
        {
            if (QuickNaturalDateText.Resolve(dm[1], today, false, prefs, false) is { } date)
            { Updates["deadline_date"] = DayKey(date); Take("deadline_date", dm[0], "Deadline " + DayLabel(date)); }
            else Warnings.Add($"“{dm[0]}” is not a valid deadline date. Its text stays in the title.");
        }
        // A declined or unrecognized deadline stays literal and cannot become a planned date.
        Protect(@"\{[^}]*\}");
        if (Enabled("duration_minutes") && Match1(@"(?<!\S)~(\d+)\s*(min(?:ute)?s?|m|hours?|hrs?|h)" + Post) is { } du
            && int.TryParse(du[1], NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value <= 10080)
        {
            var minutes = value * (du[2].ToLowerInvariant().StartsWith('h') ? 60 : 1);
            if (minutes is >= 1 and <= 10080) { Updates["duration_minutes"] = minutes; Take("duration_minutes", du[0], TimeFormat.Duration(minutes)); }
        }
        if (Enabled("priority") && Match1(Pre + @"(?:p|priority\s*)([1-4])" + Post) is { } pr)
        { Updates["priority"] = int.Parse(pr[1], CultureInfo.InvariantCulture); Take("priority", pr[0], "P" + pr[1]); }

        if (PatternCache.CaseInsensitive(ClockText.Pattern) is { } clockRegex)
        {
            var source = title;
            var clocks = clockRegex.Matches(title).Cast<Match>().ToList();
            var relative = PatternCache.CaseInsensitive(Pre + @"in\s+\d+\s+(?:hours?|minutes?)" + Post)?.Matches(title).Cast<Match>().ToList() ?? new List<Match>();
            var clockCount = (Enabled("due_time") ? clocks.Count : 0) + (Enabled("due_date") ? relative.Count : 0);
            var candidates = clocks.Concat(clockCount > 1 ? relative : new List<Match>()).OrderByDescending(m => m.Index).ToList();
            foreach (var candidate in candidates)
            {
                var raw = source.Substring(candidate.Index, candidate.Length);
                var marker = NewMarker('\uE008', '\uE009');
                title = title.Remove(candidate.Index, candidate.Length).Insert(candidate.Index, marker);
                if (Enabled("due_time") && clockCount == 1 && ClockText.Canonical(raw) is { } clock)
                {
                    var pieces = clock.Split(':').Select(int.Parse).ToArray();
                    Updates["due_time"] = clock;
                    Tokens.Add(new QuickEntryToken("due_time", raw, TimeLabel(pieces[0], pieces[1])));
                    literals.Add((marker, ""));
                }
                else
                {
                    literals.Add((marker, raw));
                    if (Enabled("due_time") || (Enabled("due_date") && clockCount > 1))
                    {
                        var warning = clockCount > 1 ? "Choose one planned time. Time phrases stay in the title." : $"“{raw}” is not a valid planned time. Use 14:00, 2pm, noon or midnight. Its text stays in the title.";
                        if (!Warnings.Contains(warning)) Warnings.Add(warning);
                    }
                }
            }
        }

        var weekdays = Recurrence.Weekdays;
        (QuickRecurrenceText.Parsed Parsed, string Raw)? recurrenceCandidate = null;
        if (PatternCache.CaseInsensitive(QuickRecurrenceText.Pattern) is { } recurrenceRegex)
        {
            var source = title;
            var matches = recurrenceRegex.Matches(source).Cast<Match>().ToList();
            foreach (var found in Enumerable.Reverse(matches))
            {
                var raw = found.Value;
                var marker = NewMarker('\uE006', '\uE007');
                title = title.Remove(found.Index, found.Length).Insert(found.Index, marker);
                QuickRecurrenceText.Parsed? parsed = null;
                if (Enabled("recurrence") && matches.Count == 1)
                {
                    var rz = TaskCompletion.CalendarZone(task, zone);
                    parsed = QuickRecurrenceText.Parse(raw, Civil.Today(now, rz), prefs, false);
                }
                if (parsed is not null) { recurrenceCandidate = (parsed, raw); literals.Add((marker, "")); }
                else
                {
                    literals.Add((marker, raw));
                    if (Enabled("recurrence")) Warnings.Add(matches.Count > 1 ? "Choose one repeat rule. Repeat phrases stay in the title." : $"“{raw}” is not a supported repeat rule. Use Repeat in task details; its text stays in the title.");
                }
            }
        }
        var compoundPattern = @"(?<![\p{L}\p{N}_])" + QuickNaturalDateText.CapturedCompound;
        if (Match1(compoundPattern) is { } cm)
        {
            if (Enabled("due_date") && QuickNaturalDateText.Resolve(cm[0], today, false, prefs, false) is { } date)
            { Updates["due_date"] = DayKey(date); Take("due_date", cm[0], DayLabel(date)); }
            else if (Enabled("due_date"))
                Warnings.Add($"“{cm[0]}” is not a valid date offset. Use days or weeks before or after a supported date, within 3,650 days. Its text stays in the title.");
        }
        Protect(compoundPattern);
        if (Enabled("due_date") && !Updates.ContainsKey("due_date"))
        {
            string[]? m;
            if ((m = Match1(@"(?<![\p{L}\p{N}_])" + QuickNaturalDateText.Expanded)) is not null)
            {
                if (QuickNaturalDateText.Resolve(m[0], today, false, prefs, false) is { } date)
                { Updates["due_date"] = DayKey(date); Take("due_date", m[0], DayLabel(date)); }
                else Warnings.Add($"“{m[0]}” is not a valid calendar date. Its text stays in the title.");
            }
            else if ((m = Match1(Pre + @"(today|tomorrow|yesterday)" + Post)) is not null)
            {
                var kind = m[1].ToLowerInvariant();
                var date = kind == "today" ? today : kind == "tomorrow" ? NextDay(today, zone) : Civil.AddDays(today, -1) ?? today;
                Updates["due_date"] = DayKey(date); Take("due_date", m[0], DayLabel(date));
            }
            else if ((m = Match1(Pre + @"in\s+(\d+)\s+(day|week|month|hour|minute)s?" + Post)) is not null && int.TryParse(m[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count < 10000)
            {
                var unit = m[2].ToLowerInvariant();
                DateOnly? target = null; DateTimeOffset? instant = null;
                switch (unit)
                {
                    case "day": target = Civil.AddDays(today, count); break;
                    case "week": target = Civil.AddDays(today, count * 7); break;
                    case "month": target = Civil.AddMonths(today, count); break;
                    case "hour": instant = now.AddHours(count); break;
                    default: instant = now.AddMinutes(count); break;
                }
                if (instant is { } inst)
                {
                    var local = Civil.Local(inst, zone);
                    Updates["due_date"] = DayKey(local.Day);
                    Updates["due_time"] = $"{local.Hour:00}:{local.Minute:00}";
                    Take("due_date", m[0], DayLabel(local.Day) + " " + TimeLabel(local.Hour, local.Minute));
                }
                else if (target is { } t) { Updates["due_date"] = DayKey(t); Take("due_date", m[0], DayLabel(t)); }
            }
            else if ((m = Match1(Pre + @"(?:next\s+)?(sunday|monday|tuesday|wednesday|thursday|friday|saturday)" + Post)) is not null && Array.IndexOf(weekdays, m[1].ToLowerInvariant()) is var wd and >= 0)
            {
                var delta = (wd - Civil.Weekday(today) + 7) % 7;
                var date = Civil.AddDays(today, delta == 0 ? 7 : delta) ?? today;
                Updates["due_date"] = DayKey(date); Take("due_date", m[0], DayLabel(date));
            }
            else if ((m = Match1(Pre + @"\d{4}-\d{2}-\d{2}" + Post)) is not null && Civil.Parse(m[0]) is { } iso)
            { Updates["due_date"] = DayKey(iso); Take("due_date", m[0], DayLabel(iso)); }
        }
        if (recurrenceCandidate is { } rc)
        {
            var repeatTask = task.Clone();
            if (Updates.TryGetPropertyValue("due_time", out var timeNode)) repeatTask["due_time"] = timeNode?.DeepClone();
            var gz = TaskCompletion.CalendarZone(repeatTask, zone);
            var existing = Updates.ContainsKey("due_date") ? Row.TextOf(Updates["due_date"]) : task.StrOr("due_date");
            if ((Enabled("due_date") || existing.Length > 0) && QuickRecurrenceText.First(rc.Parsed, Civil.Today(now, gz), existing) is { } firstResult)
            {
                Updates["is_recurring"] = true; Updates["recurrence_pattern"] = firstResult.Rule;
                Updates["recurrence_end_date"] = null; // a replacement rule must not inherit an older end limit
                if (Enabled("due_date")) Updates["due_date"] = firstResult.First;
                Tokens.Add(new QuickEntryToken("recurrence", rc.Raw, Recurrence.Summary(firstResult.Rule)));
            }
            else
            {
                var index = literals.FindLastIndex(l => l.Item1.StartsWith('\uE006') && l.Item2.Length == 0);
                if (index >= 0) literals[index] = (literals[index].Item1, rc.Raw);
                Warnings.Add("This repeat rule needs a valid first date on or before its end date. Its text stays in the title.");
            }
        }
        if (Row.TextOf(Updates["due_time"]) is { Length: > 0 } clockText && !Updates.ContainsKey("due_date"))
        {
            var timed = task.Clone(); timed["due_time"] = clockText;
            var sz = TaskCompletion.CalendarZone(timed, zone);
            var planned = task.StrOr("due_date");
            if (Civil.Parse(planned) is not null) Updates["due_date"] = planned;
            else
            {
                var sourceToday = Civil.Today(now, sz);
                var pieces = clockText.Split(':').Select(p => int.TryParse(p, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? (int?)n : null).Where(n => n is not null).Select(n => n!.Value).ToArray();
                var candidate = pieces.Length == 2 ? Civil.WallTime(sourceToday, pieces[0], pieces[1], sz) : null;
                var passed = candidate is { } c && c < now;
                var selected = passed ? NextDay(sourceToday, sz) : sourceToday;
                Updates["due_date"] = DayKey(selected);
                // The clock chip owns its derived date: declining it removes both together.
                if (passed) { var i = Tokens.FindIndex(t => t.Group == "due_time"); if (i >= 0) Tokens[i] = Tokens[i] with { Label = "Tomorrow · " + Tokens[i].Label }; }
            }
        }
        if (planningMatches.Count > 0)
        {
            var todayKey = Civil.Key(today);
            if (planningMatches.Count > 1) Warnings.Add("Choose one of This Evening or Someday. Those words stay in the title.");
            else
            {
                var match = planningMatches[0];
                var accepted = false;
                if (match.Slot == PlanningSlot.Evening)
                {
                    if (Updates.ContainsKey("due_date") && Row.TextOf(Updates["due_date"]) != todayKey) Warnings.Add($"“{match.Raw}” only works for today. Its text stays in the title.");
                    else { Updates["due_date"] = todayKey; accepted = true; }
                }
                else if (Updates.ContainsKey("due_date") || Updates.ContainsKey("due_time") || Updates.ContainsKey("is_recurring") || task.Bool("is_recurring"))
                    Warnings.Add($"Someday tasks have no date or repeat. “{match.Raw}” stays in the title.");
                else
                {
                    foreach (var (key, _) in Taskfold.Core.Planning.ClearedSchedule()) Updates[key] = null;
                    accepted = true;
                }
                if (accepted)
                {
                    literals[match.Literal] = (literals[match.Literal].Item1, "");
                    Planning = match.Slot;
                    Tokens.Add(new QuickEntryToken("planning", match.Raw, match.Slot.Title()));
                }
            }
        }
        // Drop a dangling "at" left behind when only the time was declined or accepted.
        if (Updates.ContainsKey("due_time")) title = Regex.Replace(title, @"\s+at\s*$", "");
        if (acceptedReminders.Any(r => r.Spec.Kind == "relative") && (Updates.ContainsKey("due_date") ? Row.TextOf(Updates["due_date"]) : task.StrOr("due_date")).Length == 0)
            Warnings.Add("Relative reminders wait for a planned date. Date-only tasks use 8 AM.");
        for (var i = literals.Count - 1; i >= 0; i--) title = title.Replace(literals[i].Item1, literals[i].Item2);
        Title = string.Join(" ", title.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        Tokens = Tokens.Select(t => Locate(input, t)).ToList();
    }

    static QuickEntryToken Locate(string input, QuickEntryToken token)
    {
        var i = input.IndexOf(token.Text, StringComparison.OrdinalIgnoreCase);
        return i < 0 ? token : token with { Start = i, Length = token.Text.Length };
    }

    /// <summary>The next calendar day, skipping a day that a zone change removed entirely (for example Pacific/Apia 2011-12-30).</summary>
    static DateOnly NextDay(DateOnly day, TimeZoneInfo zone)
    {
        var next = Civil.AddDays(day, 1) ?? day;
        if (Civil.WallTime(next, 0, 0, zone) is null) next = Civil.AddDays(next, 1) ?? next;
        return next;
    }

    static JsonArray ToArray(IEnumerable<JsonNode?> items) { var a = new JsonArray(); foreach (var i in items) a.Add(i?.DeepClone()); return a; }

    /// <summary>
    /// Applies every accepted chip to <paramref name="task"/>. Moving projects clears incompatible destinations and assignments,
    /// and extra labels join the task's existing ones.
    /// </summary>
    public JsonObject Applying(JsonObject task) => ApplyingCore(task, true);

    /// <summary>Field preview for read-only chips (same as <see cref="Applying"/>).</summary>
    public JsonObject FieldPreview(JsonObject task) => ApplyingCore(task, false);

    JsonObject ApplyingCore(JsonObject task, bool _)
    {
        var result = task.Clone();
        if (Updates.TryGetPropertyValue("project_id", out var project) && !Row.Eq(project, task["project_id"]))
        {
            result["assigned_to"] = null; result["section_id"] = null;
            if (!Row.Eq(task["project_id"], project)) result["project_id"] = project?.DeepClone();
        }
        result["title"] = Title.Trim();
        foreach (var (key, value) in Updates)
            if (key != "labels" && key != "reminder_specs") result[key] = value?.DeepClone();
        if (acceptedReminders.Count > 0)
        {
            var rows = ReminderSpec.Rows(task);
            foreach (var (spec, raw) in acceptedReminders)
                if (!QuickReminderText.Merge(spec, rows)) result["title"] = result.StrOr("title") + " " + raw;
            result["reminder_specs"] = ToArray(rows);
        }
        if (Updates["labels"] is JsonArray labels)
        {
            var additions = labels.Select(v =>
            {
                var name = Row.TextOf(v);
                return knownLabels.FirstOrDefault(l => l.StrOr("name") == name) is { } known ? JsonValue.Create(known.Id()) : v?.DeepClone();
            });
            result["labels"] = ToArray(TaskLabels.Normalized(Row.ListOf(task["labels"]).Concat(additions), knownLabels));
        }
        return result;
    }
}

/// <summary>Resolves #project, /section, @label and +person references before the date grammar runs.</summary>
internal sealed class QuickEntryReferences
{
    public string Title;
    public JsonObject Updates = new();
    public List<QuickEntryToken> Tokens = new();
    public List<string> Warnings = new();
    public List<(string, string)> Literals = new();
    public bool BlockedProject;

    sealed record Ref(string Raw, string Symbol, string Qualifier, string Name, string Marker);

    public QuickEntryReferences(string input, QuickEntryContext context, ISet<string> disabled)
    {
        Title = input;
        // The first two alternatives skip escaped pieces and ordinary quoted literals. URLs, email addresses, arithmetic and file paths are not reference-token boundaries.
        var regex = PatternCache.CaseInsensitive(@"\\(?:[#/@%+](?:""[^""\n]*""|[^\s]+)|\{[^}]+\}|[^\s]+)|""[^""\n]*""|(?<!\S)([#/@%+])(?:(project|label|section|person):)?(?:""([^""\n]+)""|([\p{L}\p{N}_@.-]+))(?![\p{L}\p{N}_@./-])");
        if (regex is null) return;
        var references = new List<Ref>();
        foreach (var match in regex.Matches(input).Cast<Match>().Reverse())
        {
            string V(int i) => match.Groups[i].Success ? match.Groups[i].Value : "";
            if (V(1).Length == 0) continue;
            var marker = "\uE002" + Guid.NewGuid().ToString("N") + "\uE003";
            references.Insert(0, new Ref(V(0), V(1), V(2).ToLowerInvariant(), V(3).Length == 0 ? V(4) : V(3), marker));
            Title = Title.Remove(match.Index, match.Length).Insert(match.Index, marker);
        }
        List<JsonObject> Named(IEnumerable<JsonObject> records, string name) => records.Where(r => QuickEntryContext.Key(r.StrOr("name")) == QuickEntryContext.Key(name)).ToList();
        List<JsonObject> Chosen(List<JsonObject> rows, Ref r) => context.ReferenceChoices.TryGetValue(r.Raw, out var id) ? rows.Where(x => x.Id() == id).ToList() : rows;
        List<JsonObject> ProjectsFor(Ref r) => Chosen(Named(context.Projects.Where(p => !p.Bool("is_archived")), r.Name), r);
        var replacements = new Dictionary<string, string>();
        void Keep(Ref r, string? warning = null)
        {
            Literals.Add((r.Marker, r.Raw));
            if (warning is not null && !Warnings.Contains(warning)) Warnings.Add(warning);
        }
        void Take(Ref r, string group, string label)
        {
            replacements[r.Marker] = "";
            var token = new QuickEntryToken(group, r.Raw, label);
            if (!Tokens.Any(t => t.Id == token.Id)) Tokens.Add(token);
        }
        var projectRefs = references.Where(r => r.Symbol == "#" && (r.Qualifier == "project" || (r.Qualifier.Length == 0 && ProjectsFor(r).Count > 0))).ToList();
        var effectiveProject = context.CurrentProject;
        var targetIds = projectRefs.SelectMany(r => ProjectsFor(r).Select(p => p.Id())).ToHashSet();
        foreach (var r in projectRefs)
        {
            var candidates = ProjectsFor(r);
            if (disabled.Contains("project_id")) { Keep(r); BlockedProject = BlockedProject || candidates.Any(c => c.Id() != context.CurrentProject); continue; }
            var labelCollision = r.Qualifier.Length == 0 && Named(context.Labels, r.Name).Count > 0;
            if (!(candidates.Count == 1 && targetIds.Count == 1 && !labelCollision))
            {
                BlockedProject = true;
                var message = labelCollision ? $"“{r.Name}” is a project and a label. Use #project:\"{r.Name}\" or @\"{r.Name}\"."
                    : candidates.Count == 0 ? $"Project “{r.Name}” is unavailable. Its text stays in the title." : "Choose one project in the Project menu. Its text stays in the title.";
                Keep(r, message); continue;
            }
            effectiveProject = candidates[0].Id();
            Updates["project_id"] = effectiveProject;
            Take(r, "project_id", candidates[0].StrOr("name"));
        }
        var remaining = references.Where(r => !projectRefs.Any(p => p.Marker == r.Marker)).ToList();
        var sectionRefs = remaining.Where(r => r.Symbol == "/" && (r.Qualifier.Length == 0 || r.Qualifier == "section")).ToList();
        List<JsonObject> SectionCandidates(Ref r) => Chosen(Named(context.Sections.Where(s => s.StrOr("project_id") == effectiveProject), r.Name), r);
        var sectionTargets = sectionRefs.SelectMany(r => SectionCandidates(r).Select(s => s.Id())).ToHashSet();
        foreach (var r in sectionRefs)
        {
            if (disabled.Contains("section_id") || BlockedProject) { Keep(r); continue; }
            var candidates = SectionCandidates(r);
            if (!(effectiveProject.Length > 0 && candidates.Count == 1 && sectionTargets.Count == 1)) { Keep(r, $"Choose a section in the selected project. “{r.Raw}” stays in the title."); continue; }
            Updates["section_id"] = candidates[0].Id();
            Take(r, "section_id", candidates[0].StrOr("name"));
        }
        var personRefs = remaining.Where(r => r.Symbol == "+" && (r.Qualifier.Length == 0 || r.Qualifier == "person")).ToList();
        List<JsonObject> People(Ref r)
        {
            var members = (context.Members.GetValueOrDefault(effectiveProject) ?? new()).Where(m => !(new[] { "pending", "declined", "revoked" }).Contains(m.StrOr("status"))).ToList();
            var key = QuickEntryContext.Key(r.Name);
            var exact = members.Where(m => (key == "me" && m.Id() == context.CurrentUser)
                || new[] { m.StrOr("display_name"), m.StrOr("email"), m.StrOr("invited_email") }.Any(x => x.Length > 0 && QuickEntryContext.Key(x) == key)).ToList();
            if (exact.Count > 0) return Chosen(exact, r);
            return Chosen(members.Where(m => QuickEntryContext.Key(m.StrOr("display_name").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "") == key).ToList(), r);
        }
        var personTargets = personRefs.SelectMany(r => People(r).Select(p => p.Id())).ToHashSet();
        foreach (var r in personRefs)
        {
            if (disabled.Contains("assigned_to") || BlockedProject) { Keep(r); continue; }
            var candidates = People(r);
            if (!(effectiveProject.Length > 0 && candidates.Count == 1 && personTargets.Count == 1)) { Keep(r, $"Choose one current project member in Assign to. “{r.Raw}” stays in the title."); continue; }
            Updates["assigned_to"] = candidates[0].Id();
            Take(r, "assigned_to", candidates[0].StrOr("display_name"));
        }
        foreach (var r in remaining.Where(r => !sectionRefs.Any(s => s.Marker == r.Marker) && !personRefs.Any(p => p.Marker == r.Marker)))
        {
            if (!(r.Symbol == "@" || r.Symbol == "%" || (r.Symbol == "#" && (r.Qualifier.Length == 0 || r.Qualifier == "label")))) { Keep(r); continue; }
            if (disabled.Contains("labels")) { Keep(r); continue; }
            var candidates = Chosen(Named(context.Labels, r.Name), r);
            if (!(candidates.Count <= 1 && !(candidates.Count == 0 && (context.ReferenceChoices.ContainsKey(r.Raw) || context.Labels.Any(l => l.Id() == r.Name)))))
            { Keep(r, $"Choose the label in Labels. “{r.Raw}” stays in the title."); continue; }
            var name = context.ReferenceChoices.ContainsKey(r.Raw) ? candidates.FirstOrDefault()?.Id() ?? r.Name : candidates.FirstOrDefault()?.StrOr("name") ?? r.Name;
            var labels = Updates["labels"] as JsonArray ?? new JsonArray();
            if (!labels.Any(l => Row.TextOf(l) == name)) labels.Add(name);
            Updates["labels"] = labels;
            Take(r, "labels", candidates.FirstOrDefault()?.StrOr("name") ?? r.Name);
        }
        foreach (var (marker, replacement) in replacements) Title = Title.Replace(marker, replacement);
    }
}
