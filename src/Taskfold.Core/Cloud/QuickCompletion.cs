using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

// Quick-add completion menus (Swift QuickReferenceCompletion.swift, QuickPlanningCompletion.swift and the combined QuickEntryCompletion).
// Both menus are previews of the real quick-entry parser, so the parser is an injected seam (QuickCompletionParser): this port owns only the
// cursor, regex and option logic. Offsets are UTF-16 code units, exactly as the Swift NSRange values were.

/// <summary>One recognised piece of a title: which field group it feeds, the exact text it came from and its display label.</summary>
public sealed record QuickParseToken(string Group, string Text, string Label);

/// <summary>What the quick-entry parser made of an input. The completions read only these members.</summary>
public sealed class QuickParseResult
{
    /// <summary>The title left after every recognised piece is removed.</summary>
    public string Title { get; init; } = "";
    /// <summary>Field updates by column name; string values are read through <see cref="UpdateText"/>.</summary>
    public IReadOnlyDictionary<string, JsonNode?> Updates { get; init; } = new Dictionary<string, JsonNode?>();
    /// <summary>The recognised pieces.</summary>
    public IReadOnlyList<QuickParseToken> Tokens { get; init; } = [];
    /// <summary>Warnings the parse raised.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
    /// <summary>True when a declined project reference means dependent references (sections, members) must not follow it.</summary>
    public bool ReferenceProjectBlocked { get; init; }
    /// <summary>The string value of an update, or null.</summary>
    public string? UpdateText(string key) => Updates.TryGetValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>Parses quick-entry text. For the planning menu the host closes over now, calendar and the edited task.</summary>
public delegate QuickParseResult QuickCompletionParser(string input, IReadOnlySet<string> disabled, QuickCompletionContext context);

/// <summary>The directory a menu draws from (Swift QuickEntryContext, reduced to what completion reads).</summary>
public sealed class QuickCompletionContext
{
    /// <summary>Projects (rows with id, name, is_archived).</summary>
    public IReadOnlyList<JsonObject> Projects { get; init; } = [];
    /// <summary>Sections (rows with id, name, project_id).</summary>
    public IReadOnlyList<JsonObject> Sections { get; init; } = [];
    /// <summary>Labels (rows with id, name).</summary>
    public IReadOnlyList<JsonObject> Labels { get; init; } = [];
    /// <summary>Permission-filtered members by project id.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<JsonObject>> Members { get; init; } = new Dictionary<string, IReadOnlyList<JsonObject>>();
    /// <summary>The project the draft is already in, or "".</summary>
    public string CurrentProject { get; init; } = "";
    /// <summary>Names of saved places on this device. Memory only: never saved, synced or exported.</summary>
    public IReadOnlyList<string> Places { get; init; } = [];

    /// <summary>The comparison key for names: trimmed, case and diacritics folded.</summary>
    public static string Key(string name) => Fold(name.Trim());

    internal static string Fold(string text)
    {
        var decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        return sb.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }
}

/// <summary>A UTF-16 span of the input a completion would replace.</summary>
public readonly record struct QuickCompletionRange(int Start, int Length)
{
    /// <summary>One past the last code unit.</summary>
    public int End => Start + Length;
}

/// <summary>One menu choice.</summary>
public sealed record QuickCompletionOption(string Group, string RecordId, string Name, string Detail, string Reference, bool CreatesLabel = false)
{
    /// <summary>Stable identity: "group:recordId", or "group:new:key" for the create-label offer.</summary>
    public string Id => CreatesLabel ? Group + ":new:" + QuickCompletionContext.Key(Name) : Group + ":" + RecordId;
}

/// <summary>Text helpers shared by the menus.</summary>
static class QuickText
{
    public static int Count(string s) => new StringInfo(s).LengthInTextElements;

    public static string Prefix(string s, int n)
    {
        var e = StringInfo.GetTextElementEnumerator(s);
        var end = 0;
        for (var i = 0; i < n && e.MoveNext(); i++) end = e.ElementIndex + e.GetTextElement().Length;
        return s[..end];
    }

    public static bool IsNewline(char c) => c is '\n' or '\r' or '\u000B' or '\u000C' or '\u0085' or (char)0x2028 or (char)0x2029;

    /// <summary>Swift <c>String.Index(utf16Offset:)</c> on a Character boundary: false inside a surrogate pair.</summary>
    public static bool OnBoundary(string s, int offset) => offset >= 0 && offset <= s.Length && !(offset > 0 && offset < s.Length && char.IsHighSurrogate(s[offset - 1]) && char.IsLowSurrogate(s[offset]));

    public static string TrimSpaces(string s)
    {
        static bool Horizontal(char c) => c == '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        int a = 0, b = s.Length;
        while (a < b && Horizontal(s[a])) a++;
        while (b > a && Horizontal(s[b - 1])) b--;
        return s[a..b];
    }

    public static string Replace(string input, QuickCompletionRange range, QuickCompletionOption option, out int caret)
    {
        var separator = range.End < input.Length && char.IsWhiteSpace(input[range.End]) ? "" : " ";
        caret = range.Start + option.Reference.Length + separator.Length;
        return input[..range.Start] + option.Reference + separator + input[range.End..];
    }
}

/// <summary>A cursor-local draft choice for "#", "@", "%", "/" and "+" references. Ids are revalidated by the parser; choices are never persisted.</summary>
public sealed class QuickReferenceCompletion
{
    const string Pattern = @"\\(?:[#/@%+](?:""[^""\n]*(?:""|$)|[^\s]*)|[^\s]*)|""[^""\n]*(?:""|$)|(?<!\S)([#/@%+])(?:(project|label|section|person):)?(?:""([^""\n]*)""?|([\p{L}\p{N}_@.\-]*))";
    static readonly Regex Matcher = new(Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    readonly string source = "";
    /// <summary>The span a choice replaces, or null when no menu applies.</summary>
    public QuickCompletionRange? Range { get; private set; }
    /// <summary>The choices, best first.</summary>
    public List<QuickCompletionOption> Options { get; set; } = [];
    /// <summary>The menu heading.</summary>
    public string Prompt { get; private set; } = "";
    /// <summary>The groups the host leaves untouched when this fragment is dismissed.</summary>
    public HashSet<string> LiteralGroups { get; private set; } = [];

    /// <summary>Builds the menu for the fragment ending at <paramref name="caretUtf16"/> (the end of the text by default).</summary>
    public QuickReferenceCompletion(string input, QuickCompletionParser parse, int? caretUtf16 = null, QuickCompletionContext? context = null, IReadOnlySet<string>? disabled = null)
    {
        context ??= new QuickCompletionContext();
        disabled ??= new HashSet<string>();
        source = input;
        var caret = caretUtf16 ?? input.Length;
        if (caret < 0 || !QuickText.OnBoundary(input, caret)) return;
        var prefix = input[..caret];
        // Skip escaped tokens and quoted prose before considering an unfinished reference.
        Match? match = null;
        foreach (Match m in Matcher.Matches(prefix)) match = m;
        if (match is null || match.Index + match.Length != caret || !match.Groups[1].Success) return;
        string Capture(int n) => match.Groups[n].Success ? match.Groups[n].Value : "";
        var raw = match.Value;
        var opening = raw.IndexOf('"');
        if (opening >= 0 && raw.LastIndexOf('"') != opening) return;
        var symbol = Capture(1);
        var qualifier = Capture(2).ToLowerInvariant();
        var query = Capture(3).Length == 0 ? Capture(4) : Capture(3);
        // Replacing the whole token also preserves text after a cursor in its middle.
        var start = match.Index;
        var end = caret;
        var quoted = match.Groups[3].Success;
        while (end < input.Length)
        {
            var c = input[end];
            if (quoted && c == '"') { end++; break; }
            if (QuickText.IsNewline(c) || (!quoted && char.IsWhiteSpace(c))) break;
            end++;
        }
        var whole = input[(start + 1)..end];
        if (!(quoted || (!whole.Contains('/') && !whole.Contains('\\')))) return;
        Range = new QuickCompletionRange(start, end - start);
        // Partial fragments must not select a project/label while choosing their completion.
        var before = input[..start] + " " + input[end..];
        var parsed = parse(before, disabled, context);
        var project = parsed.UpdateText("project_id") ?? context.CurrentProject;
        var currentProject = parsed.ReferenceProjectBlocked ? "" : project;
        static string? Reference(string prefix, string name) => name.Length == 0 || name.Contains('"') || name.Any(QuickText.IsNewline) ? null : prefix + "\"" + name + "\"";
        var needle = QuickCompletionContext.Key(query);
        void Add(IEnumerable<JsonObject> rows, string group, string refPrefix, string kind, Func<JsonObject, string>? name = null)
        {
            foreach (var row in rows)
            {
                if (row.Id().Length == 0) continue;
                var title = name is null ? row.StrOr("name") : name(row);
                var key = QuickCompletionContext.Key(title);
                if (!(needle.Length == 0 || key.Contains(needle, StringComparison.Ordinal)) || Reference(refPrefix, title) is not { } reference) continue;
                var detail = row.StrOr("description").Trim();
                var value = new QuickCompletionOption(group, row.Id(), title, detail.Length == 0 ? kind : kind + " · " + QuickText.Prefix(detail, 120), reference);
                if (!Options.Any(o => o.Id == value.Id)) Options.Add(value);
            }
        }
        switch (symbol, qualifier)
        {
            case ("#", "") or ("#", "project"):
                LiteralGroups = qualifier.Length == 0 ? ["project_id", "labels"] : ["project_id"];
                Prompt = "Choose a project";
                Add(context.Projects.Where(p => !p.Bool("is_archived")), "project_id", "#project:", "Project");
                if (qualifier.Length == 0) { Prompt = "Projects and labels"; Add(context.Labels, "labels", "@", "Label"); }
                break;
            case ("@", "") or ("%", "") or ("#", "label") or ("@", "label") or ("%", "label"):
                LiteralGroups = ["labels"];
                Prompt = "Choose a label"; Add(context.Labels, "labels", "@", "Label");
                break;
            case ("/", "") or ("/", "section"):
                LiteralGroups = ["section_id"];
                Prompt = currentProject.Length == 0 ? "Choose a project before a section" : "Sections in the selected project";
                if (currentProject.Length > 0) Add(context.Sections.Where(s => s.StrOr("project_id") == currentProject), "section_id", "/", "Section");
                break;
            case ("+", "") or ("+", "person"):
                LiteralGroups = ["assigned_to"];
                Prompt = currentProject.Length == 0 ? "Choose a project before assigning" : "Current project members";
                if (currentProject.Length > 0)
                {
                    var members = context.Members.TryGetValue(currentProject, out var found) ? found : [];
                    Add(members.Where(m => m.StrOr("status") is not ("pending" or "declined" or "revoked")), "assigned_to", "+", "Project member",
                        m => m.StrOr("display_name").Length == 0 ? m.StrOr("email") : m.StrOr("display_name"));
                }
                break;
            default: Range = null; return;
        }
        // An unknown label name is not a dead end: offer to create it. Saving the task makes the label, as typing "@Family" does.
        var isShared = context.Members.TryGetValue(currentProject, out var shared) && shared.Count > 0;
        if (Options.Count == 0 && symbol is "#" or "@" or "%" && qualifier != "project" && !isShared
            && NewLabelName(query) is { } label && Reference("@", label) is { } labelReference)
        {
            Options = [new QuickCompletionOption("labels", "", "＋ Create label “" + label + "”", "New label · made when you add the task", labelReference, CreatesLabel: true)];
            Prompt = "Create a label";
        }
        Options.Sort((x, y) =>
        {
            var a = QuickCompletionContext.Key(x.Name); var b = QuickCompletionContext.Key(y.Name);
            bool ap = a.StartsWith(needle, StringComparison.Ordinal), bp = b.StartsWith(needle, StringComparison.Ordinal);
            if (ap != bp) return ap ? -1 : 1;
            if (a != b) return string.CompareOrdinal(a, b);
            if (x.Detail != y.Detail) return string.CompareOrdinal(x.Detail, y.Detail);
            return string.CompareOrdinal(x.Id, y.Id);
        });
    }

    /// <summary>The name a create-label offer would use for a typed query: trimmed, one line, no quotes, at most 60 characters.</summary>
    public static string? NewLabelName(string query)
    {
        var name = query.Trim();
        return name.Length == 0 || QuickText.Count(name) > 60 || name.Contains('"') || name.Any(QuickText.IsNewline) ? null : name;
    }

    /// <summary>
    /// Multi-line native fields can insert a newline for Done rather than emit a submit. Recognises only one inserted return
    /// (LF or CR), so pasting multiline work stays a draft. Returns the UTF-16 position of the return.
    /// </summary>
    public static int? ReturnInsertion(string before, string after)
    {
        if (after.Length != before.Length + 1) return null;
        var position = 0;
        while (position < before.Length && before[position] == after[position]) position++;
        if (after[position] is not ('\n' or '\r') || after[(position + 1)..] != before[position..] || !QuickText.OnBoundary(before, position)) return null;
        return position;
    }

    /// <summary>The text and caret after choosing <paramref name="option"/>, or null when the input changed or the option is not on this menu.</summary>
    public (string Text, int CaretUtf16)? Choosing(QuickCompletionOption option, string input)
    {
        if (input != source || !Options.Contains(option) || Range is not { } range || range.End > input.Length) return null;
        var text = QuickText.Replace(input, range, option, out var caret);
        return (text, caret);
    }
}

/// <summary>Planning choices (dates, times, repeats, reminders, saved places) are previews of the real parser, not a second grammar.</summary>
public sealed class QuickPlanningCompletion
{
    const string Pattern = @"\\(?:[#/@%+](?:[a-z]+:)?(?:""[^""\n]*(?:""|$)|\S*)|\S*)|""[^""\n]*(?:""|$)|(?<!\S)(?:https?://|www\.)\S*|(?<!\S)[#/@%+](?:[a-z]+:)?(?:""[^""\n]*(?:""|$)|\S*)|(?<!\S)(!(?:every(?:\s+[\p{L}\p{N}:.,-]*)*|[\p{L}\p{N}:.]*(?:\s+(?:at\s+)?[\p{L}\p{N}:.]*)?)|(?:\d+|one)\s+(?:days?|weeks?)\s+(?:before|after)(?:\s+[\p{L}\p{N}, -]*)?|ev(?:e(?:r(?:y!?)?)?)?(?![\p{L}\p{N}_])(?:\s+[\p{L}\p{N}, -]*)?|end(?:\s+of(?:\s+[\p{L}]*)?)?|next(?:\s+[\p{L}]*)?|this(?:\s+[\p{L}]*)?|in(?:\s+(?:the(?:\s+[\p{L}]*)?|\d*(?:\s+[\p{L}]*)?))?|at(?:\s+[\p{L}\p{N}:.]*)?|[\p{L}]{2,})";
    static readonly Regex Matcher = new(Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex PlaceTrigger = new(@"(?<!\S)(arrive\s+at|arrive|leave\s+at|leave|at)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex DatePrefix = new(@"^(?:\d+|one)\s+(?:days?|weeks?)\s+(?:before|after)\s+", RegexOptions.CultureInvariant);
    static readonly string[] Weekdays = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];
    static readonly string[] Spared = ["!every", "every", "every!", "next", "this", "in", "in the", "at", "end", "end of"];
    static readonly string[] Repeats = ["daily", "weekly", "monthly", "yearly"];
    static readonly string[] DayParts = ["morning", "afternoon", "evening", "night"];

    /// <summary>Options shown by one menu. Each shown option costs one parse, so this bounds the work per keystroke.</summary>
    public const int OptionLimit = 8;
    /// <summary>Date words are few and cheap to order; "next " alone offers eleven.</summary>
    public const int DateOptionLimit = 12;

    readonly string source = "";
    /// <summary>The span a choice replaces, or null when no menu applies.</summary>
    public QuickCompletionRange? Range { get; private set; }
    /// <summary>The choices, best first.</summary>
    public List<QuickCompletionOption> Options { get; set; } = [];
    /// <summary>The menu heading.</summary>
    public string Prompt { get; private set; } = "";
    /// <summary>The groups the host leaves untouched when this fragment is dismissed.</summary>
    public HashSet<string> LiteralGroups { get; private set; } = [];
    /// <summary>Test hook: how many full parses this completion ran. One keystroke must stay near ten.</summary>
    public int ParseCount { get; private set; }

    /// <param name="parse">The quick-entry parser, already bound to now, calendar and the edited task.</param>
    /// <param name="recurrenceSummary">Describes a <c>recurrence_pattern</c> object in words (the Mac's <c>Recurrence.summary</c>).</param>
    public QuickPlanningCompletion(string input, QuickCompletionParser parse, Func<JsonObject, string> recurrenceSummary, int? caretUtf16 = null,
        IReadOnlySet<string>? disabled = null, QuickCompletionContext? context = null)
    {
        context ??= new QuickCompletionContext();
        disabled ??= new HashSet<string>();
        source = input;
        var places = PlaceOptions(input, caretUtf16, disabled, context);
        Plan(input, caretUtf16, parse, recurrenceSummary, context);
        if (places is not { } p) return;
        // Saved places go above the times when both edit the same words; otherwise only the place applies.
        if (Range == p.Range) { Options = [.. p.Options, .. Options]; LiteralGroups.Add("place"); }
        else { Options = p.Options; LiteralGroups = ["place"]; Range = p.Range; }
        Prompt = "Choose a place";
    }

    void Plan(string input, int? caretUtf16, QuickCompletionParser parse, Func<JsonObject, string> recurrenceSummary, QuickCompletionContext context)
    {
        var caret = caretUtf16 ?? input.Length;
        if (caret < 0 || !QuickText.OnBoundary(input, caret)) return;
        var prefix = input[..caret];
        // Protection consumes complete references, quotes, escaped words and URLs first.
        Match? match = null;
        foreach (Match m in Matcher.Matches(prefix)) match = m;
        if (match is null || match.Index + match.Length != caret || !match.Groups[1].Success) return;
        var fragment = match.Groups[1].Value.ToLowerInvariant();
        if (fragment.Length > 0 && char.IsWhiteSpace(fragment[^1]) && !Spared.Contains(QuickText.TrimSpaces(fragment))) return;
        var start = match.Index;
        var end = caret;
        // Complete the current word in the middle of a title, retaining later words.
        while (end < input.Length && !char.IsWhiteSpace(input[end])) end++;
        var whole = input[start..end];
        if (whole.Contains('/') || whole.Contains('\\') || whole.Contains('"') || whole.Contains('@') || whole.Contains('#')) return;
        List<string> candidates;
        string group;
        if (fragment.StartsWith('!'))
        {
            group = "reminder_specs"; Prompt = "Choose a reminder";
            candidates = ["!15m", "!30m", "!1h", "!later", "!tomorrow 9am", "!tomorrow noon", "!midnight", "!every day noon", "!tomorrow morning", "!tomorrow evening", "!every day afternoon", "!15mb", "!30mb", "!1hb", "!15ma", "!30ma", "!every day 9am", "!every weekdays 9am", "!every saturday 9am", "!every monday 9am", "!every month on last friday 9am"];
            var digits = Regex.Match(fragment[1..], @"\d+");
            if (digits.Success && int.TryParse(digits.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 10080)
                candidates.InsertRange(0, [$"!{n}m", $"!{n}mb", $"!{n}ma", $"!{n}h", $"!{n}hb", $"!{n}ha"]);
        }
        else if (("every".StartsWith(fragment, StringComparison.Ordinal) && QuickText.Count(fragment) >= 2) || fragment.StartsWith("every ", StringComparison.Ordinal)
            || fragment.StartsWith("every! ", StringComparison.Ordinal) || fragment == "every!" || Repeats.Any(r => QuickText.Count(fragment) >= 4 && r.StartsWith(fragment, StringComparison.Ordinal)))
        {
            group = "recurrence"; Prompt = "Choose a repeat rule";
            var anchor = fragment.StartsWith("every!", StringComparison.Ordinal) ? "every! " : "every ";
            candidates = new[] { "day", "week", "month", "year", "weekdays", "weekends" }.Select(x => anchor + x).ToList();
            candidates.AddRange(Weekdays.Select(x => anchor + x));
            candidates.AddRange(new[] { "month on first monday", "month on last friday", "month on 15", "year on january 1" }.Select(x => anchor + x));
            var second = fragment.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault();
            if (second is not null && int.TryParse(second, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 365)
            {
                candidates.AddRange(new[] { "days", "weeks", "months", "years" }.Select(x => anchor + n + " " + x));
                candidates.AddRange(Weekdays.Select(x => anchor + n + " weeks on " + x));
            }
            if (Repeats.Any(r => QuickText.Count(fragment) >= 4 && r.StartsWith(fragment, StringComparison.Ordinal))) candidates = [.. Repeats];
        }
        else if (fragment == "in the" || fragment.StartsWith("in the ", StringComparison.Ordinal) || DayParts.Any(d => QuickText.Count(fragment) >= 3 && d.StartsWith(fragment, StringComparison.Ordinal)))
        {
            group = "due_time"; Prompt = "Choose a planned time";
            candidates = [.. DayParts, .. DayParts.Select(d => "in the " + d)];
        }
        else if (fragment == "at" || fragment.StartsWith("at ", StringComparison.Ordinal))
        {
            group = "due_time"; Prompt = "Choose a planned time";
            // The first few are what most people mean, because only the first matching options are parsed and shown.
            candidates = ["at 9am", "at noon", "at 3pm", "at 5pm", "at 6pm", "at 8am", "at 8pm", "at midnight", "at 12pm"];
            for (var h = 1; h <= 12; h++) { candidates.Add($"at {h}am"); candidates.Add($"at {h}pm"); }
            for (var h = 0; h <= 23; h++) { candidates.Add($"at {h:00}:00"); candidates.Add($"at {h:00}:30"); }
            if (fragment.Length >= 3 && int.TryParse(fragment[3..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var hour) && hour is >= 0 and <= 23) candidates.Insert(0, $"at {hour:00}:00");
        }
        else
        {
            group = "due_date"; Prompt = "Choose a planned date";
            candidates = new[] { "today", "tomorrow", "yesterday", "next week", "this weekend", "next weekend", "next month", "next year", "end of month", "end of year" }
                .Concat(Weekdays).Concat(Weekdays.Select(d => "next " + d)).ToList();
            if (DatePrefix.Match(fragment) is { Success: true } lead) candidates = candidates.Select(c => lead.Value + c).ToList();
            else if (fragment == "in" || fragment.StartsWith("in ", StringComparison.Ordinal))
            {
                candidates = ["in 1 day", "in 2 days", "in 1 week", "in 1 month"];
                var second = fragment.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault();
                if (second is not null && int.TryParse(second, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n is >= 1 and < 10000)
                    candidates = new[] { "days", "weeks", "months", "hours", "minutes" }.Select(u => $"in {n} {u}").ToList();
            }
        }
        // Never replace a fragment inside a longer already recognised phrase. In particular keep an existing repeat limit or a reminder clock intact.
        var before = input[..start];
        var after = input[end..];
        // Narrow by the typed prefix before any parse: most keystrokes leave a handful of candidates.
        var query = QuickText.TrimSpaces(fragment);
        var seen = new HashSet<string>();
        var matching = candidates.Where(c => c.StartsWith(query, StringComparison.Ordinal) && seen.Add(c)).ToList();
        if (matching.Count == 0) return;
        ParseCount++;
        var none = new HashSet<string>();
        var full = parse(input, none, context);
        bool SameGroup(QuickParseToken t) => t.Group == group || (group == "reminder_specs" && t.Group.StartsWith("reminder_specs:", StringComparison.Ordinal));
        if (full.Tokens.Any(t => SameGroup(t) && t.Text.ToLowerInvariant().StartsWith(whole.ToLowerInvariant(), StringComparison.Ordinal) && QuickText.Count(t.Text) > QuickText.Count(whole))) return;
        var limit = group == "due_date" ? DateOptionLimit : OptionLimit;
        var attempts = 0;
        foreach (var phrase in matching)
        {
            // One parse per shown option, plus one spare for a phrase the parser rejects.
            if (Options.Count >= limit || attempts > limit) break;
            attempts++; ParseCount++;
            var parsed = parse(before + phrase + " " + after, none, context);
            var token = parsed.Tokens.FirstOrDefault(t => t.Text.ToLowerInvariant() == phrase && SameGroup(t));
            if (token is null) continue;
            var name = group is "reminder_specs" or "due_date" or "due_time" ? token.Label
                : recurrenceSummary(parsed.Updates.TryGetValue("recurrence_pattern", out var pattern) && pattern is JsonObject o ? o : new JsonObject());
            var detail = phrase;
            if (group == "due_time" && parsed.UpdateText("due_date") is { } day) detail += " · " + day;
            if (group == "recurrence" && parsed.UpdateText("due_date") is { } startDay) detail += " · starts " + startDay;
            if (group == "reminder_specs" && parsed.Warnings.Count > 0) detail += " · " + parsed.Warnings[0];
            Options.Add(new QuickCompletionOption(group, "planning:" + phrase, name, detail, phrase));
        }
        if (Options.Count == 0) return;
        Range = new QuickCompletionRange(start, end - start);
        LiteralGroups = [group];
        // An unfinished/invalid fragment is already literal. Do not disable earlier accepted reminders when dismissing only that fragment.
        if (group == "reminder_specs")
            LiteralGroups = full.Tokens.Where(t => t.Group.StartsWith("reminder_specs:", StringComparison.Ordinal) && t.Text.ToLowerInvariant() == whole.ToLowerInvariant()).Select(t => t.Group).ToHashSet();
    }

    /// <summary>
    /// "Arrive at &lt;Place&gt;" and "Leave &lt;Place&gt;" for saved places whose name starts with the words typed after "at ", "arrive at " or "leave ".
    /// Names come from the context and are never stored. No parse runs here.
    /// </summary>
    static (QuickCompletionRange Range, List<QuickCompletionOption> Options)? PlaceOptions(string input, int? caretUtf16, IReadOnlySet<string> disabled, QuickCompletionContext context)
    {
        if (context.Places.Count == 0 || disabled.Contains("place")) return null;
        var caret = caretUtf16 ?? input.Length;
        if (caret <= 0 || !QuickText.OnBoundary(input, caret)) return null;
        var prefix = input[..caret];
        Match? match = null;
        foreach (Match m in PlaceTrigger.Matches(prefix)) match = m;
        if (match is null) return null;
        var trigger = match.Groups[1];
        var rest = prefix[(match.Index + match.Length)..];
        // A place is a few plain words: no newline, quote, escape, reference or path, and nothing unfinished before it.
        if (rest.Length == 0 || QuickText.Count(rest) > 60 || rest.Any(c => QuickText.IsNewline(c) || "\"\\/@#".Contains(c))
            || prefix[..trigger.Index].Count(c => c == '"') % 2 != 0) return null;
        var end = caret;
        // "at the gy" and "at my gy" still offer "Gym".
        var typed = QuickCompletionContext.Fold(rest);
        foreach (var article in new[] { "the ", "my " })
            if (typed.StartsWith(article, StringComparison.Ordinal) && QuickText.Count(typed) > article.Length) typed = typed[article.Length..];
        // Typing a space after a finished name closes the choice; a name with spaces may still be unfinished.
        var names = context.Places.Where(p => QuickCompletionContext.Fold(p).StartsWith(typed, StringComparison.Ordinal)).Take(3).ToList();
        if (names.Count == 0) return null;
        while (end < input.Length && !char.IsWhiteSpace(input[end])) end++;
        var word = trigger.Value.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "at";
        var phrase = trigger.Value;
        var options = new List<QuickCompletionOption>();
        foreach (var name in names)
        {
            if (word is "at" or "arrive") options.Add(new QuickCompletionOption("place", "arrive:" + name, "Arrive at " + name, "Place reminder", phrase + " " + name));
            if (word is "at" or "leave") options.Add(new QuickCompletionOption("place", "leave:" + name, "Leave " + name, "Place reminder", (word == "leave" ? phrase : "leave") + " " + name));
        }
        return (new QuickCompletionRange(trigger.Index, end - trigger.Index), options);
    }

    /// <summary>The text and caret after choosing <paramref name="option"/>, or null when the input changed or the option is not on this menu.</summary>
    public (string Text, int CaretUtf16)? Choosing(QuickCompletionOption option, string input)
    {
        if (input != source || !Options.Contains(option) || Range is not { } range || range.End > input.Length) return null;
        var text = QuickText.Replace(input, range, option, out var caret);
        return (text, caret);
    }
}

/// <summary>One cursor-local menu keeps planning and directory choices mutually exclusive (Swift QuickEntryCompletion).</summary>
public sealed class QuickCompletionMenu
{
    readonly QuickReferenceCompletion reference;
    readonly QuickPlanningCompletion planning;

    /// <summary>Builds both menus; the reference menu wins whenever it applies.</summary>
    public QuickCompletionMenu(string input, QuickCompletionParser parse, Func<JsonObject, string> recurrenceSummary, int? caretUtf16 = null,
        QuickCompletionContext? context = null, IReadOnlySet<string>? disabled = null)
    {
        reference = new QuickReferenceCompletion(input, parse, caretUtf16, context, disabled);
        planning = new QuickPlanningCompletion(input, parse, recurrenceSummary, caretUtf16, disabled, context);
    }

    /// <summary>The span a choice replaces.</summary>
    public QuickCompletionRange? Range => reference.Range ?? planning.Range;
    /// <summary>The choices of whichever menu applies.</summary>
    public IReadOnlyList<QuickCompletionOption> Options => reference.Range is not null ? reference.Options : planning.Options;
    /// <summary>The heading of whichever menu applies.</summary>
    public string Prompt => reference.Range is not null ? reference.Prompt : planning.Prompt;
    /// <summary>The groups left literal when dismissed.</summary>
    public IReadOnlySet<string> LiteralGroups => reference.Range is not null ? reference.LiteralGroups : planning.LiteralGroups;
    /// <summary>Replaces the choices (the host removes entries it has already offered).</summary>
    public void SetOptions(IEnumerable<QuickCompletionOption> options)
    {
        if (reference.Range is not null) reference.Options = options.ToList(); else planning.Options = options.ToList();
    }
    /// <summary>The text and caret after choosing <paramref name="option"/>.</summary>
    public (string Text, int CaretUtf16)? Choosing(QuickCompletionOption option, string input)
        => reference.Range is not null ? reference.Choosing(option, input) : planning.Choosing(option, input);
}
