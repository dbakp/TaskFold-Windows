using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One recognised token located in the typed text, with the role that picks its colour.</summary>
/// <param name="Role">date, project, label, priority, reminder, other.</param>
/// <param name="Priority">1-4 for a priority token, otherwise 0.</param>
public readonly record struct QuickHighlightSpan(int Start, int Length, string Role, int Priority, QuickEntryToken Token);

/// <summary>
/// Finds where each parsed token sits in the typed text so a field can mark it while typing (the Mac's QuickAddHighlight).
/// The first occurrence that is a whole word, is not escaped with a backslash or inside quotes and does not overlap an earlier token wins.
/// </summary>
public static class QuickEntryHighlight
{
    /// <summary>Colour role of a token (Mac QuickEntryChips.tint): dates and repeats, projects and sections, labels, priorities.</summary>
    public static string Role(QuickEntryToken token)
    {
        if (token.Group.StartsWith("reminder_specs", StringComparison.Ordinal)) return "reminder";
        return token.Group switch
        {
            "due_date" or "due_time" or "recurrence" or "deadline_date" => "date",
            "project_id" or "section_id" or "planning" => "project",
            "labels" => "label",
            "priority" => "priority",
            _ => "other",
        };
    }

    public static IReadOnlyList<QuickHighlightSpan> Spans(string text, IEnumerable<QuickEntryToken> tokens)
    {
        var taken = new List<(int Start, int End)>();
        var result = new List<QuickHighlightSpan>();
        foreach (var token in tokens)
        {
            if (token.Text.Length == 0) continue;
            var from = 0;
            while (from < text.Length)
            {
                var at = text.IndexOf(token.Text, from, StringComparison.Ordinal);
                if (at < 0) break;
                from = at + 1;
                var end = at + token.Text.Length;
                if (taken.Any(t => t.Start < end && at < t.End)) continue;
                if (IsLiteral(text, at, end)) continue;
                taken.Add((at, end));
                var priority = token.Group == "priority" && token.Text.Length > 0 && char.IsDigit(token.Text[^1]) ? token.Text[^1] - '0' : 0;
                result.Add(new QuickHighlightSpan(at, token.Text.Length, Role(token), priority is >= 1 and <= 4 ? priority : token.Group == "priority" ? 4 : 0, token));
                break;
            }
        }
        return result.OrderBy(s => s.Start).ToList();
    }

    /// <summary>The span whose words cover the character at <paramref name="index"/> (a click or caret there), or -1.</summary>
    public static int SpanAt(IReadOnlyList<QuickHighlightSpan> spans, int index)
    {
        for (var i = 0; i < spans.Count; i++) if (index >= spans[i].Start && index < spans[i].Start + spans[i].Length) return i;
        return -1;
    }

    static bool IsLiteral(string text, int start, int end)
    {
        if (start > 0 && text[start - 1] == '\\') return true;
        var quotes = 0;
        for (var i = 0; i < start; i++) if (text[i] == '"') quotes++;
        if (quotes % 2 == 1) return true;
        if (start > 0 && char.IsLetterOrDigit(text[start]) && char.IsLetterOrDigit(text[start - 1])) return true;
        if (end < text.Length && char.IsLetterOrDigit(text[end - 1]) && char.IsLetterOrDigit(text[end])) return true;
        // A word that starts with a letter or digit (p1, tomorrow, friday) is a smart word only after whitespace or at the start, and not when it continues into a name:
        // "docs/p1-notes.md", "Q3-p2" and "v1.p2" stay plain text, matching the parser.
        if (start > 0 && char.IsLetterOrDigit(text[start]) && !char.IsWhiteSpace(text[start - 1])) return true;
        if (end < text.Length && char.IsLetterOrDigit(text[end - 1]) && "-./:@".Contains(text[end]) && end + 1 < text.Length && char.IsLetterOrDigit(text[end + 1])) return true;
        return false;
    }
}

/// <summary>Typing the smart words into the title of an existing task: what is turned off, and what changes on commit.</summary>
public static class QuickEntryTitle
{
    static readonly string[] TeamGroups = ["project_id", "section_id", "labels", "recurrence", "reminder_specs", "assigned_to"];

    /// <summary>Groups an edit of an existing title never parses (the Mac's quickExclusions): planning always; a shared task's team-owned fields.</summary>
    public static ISet<string> Disabled(bool sharedTask, IEnumerable<string>? declined = null)
    {
        var set = new HashSet<string> { "planning" };
        if (sharedTask) foreach (var g in TeamGroups) set.Add(g);
        if (declined is not null) foreach (var g in declined) set.Add(g);
        return set;
    }

    /// <summary>Groups a subtask or inline capture never lets the words change (it stays in its parent's container).</summary>
    public static ISet<string> DisabledForSubtask(bool sharedTask)
    {
        var set = Disabled(sharedTask);
        set.Add("project_id"); set.Add("section_id");
        return set;
    }

    /// <summary>
    /// The groups to switch off so only words typed since the baseline title count: every group the baseline's own tokens set, as long as those words
    /// are still in <paramref name="title"/> (a word that was there before the edit is already part of the task, so it is neither re-read nor stripped).
    /// </summary>
    public static ISet<string> WithoutBaselineWords(ISet<string> disabled, IEnumerable<QuickEntryToken> baselineTokens, string title)
    {
        var set = new HashSet<string>(disabled);
        foreach (var token in baselineTokens)
            if (token.Text.Length > 0 && title.Contains(token.Text, StringComparison.Ordinal)) set.Add(token.Group);
        return set;
    }

    /// <summary>The words of the edited title that were not already in the baseline title, parsed (<paramref name="parse"/> gets the text and the groups to leave alone).</summary>
    public static QuickEntry ParseEdit(string baseline, string title, ISet<string> disabled, Func<string, ISet<string>, QuickEntry> parse)
    {
        var before = parse(baseline, disabled);
        return parse(title, WithoutBaselineWords(disabled, before.Tokens, title));
    }

    /// <summary>
    /// What committing an edited title changes. Nothing when the text is unchanged apart from surrounding spaces; otherwise only the words typed
    /// since <paramref name="baseline"/> become fields (the stripped title plus what they set); empty when the edit added no smart words.
    /// </summary>
    public static JsonObject EditFields(string baseline, string title, JsonObject task, ISet<string> disabled, Func<string, ISet<string>, QuickEntry> parse)
    {
        if (title.Trim() == baseline.Trim()) return new JsonObject();
        return Fields(ParseEdit(baseline.Trim(), title, disabled, parse), task);
    }

    /// <summary>
    /// The fields to patch when the parsed words are accepted: the stripped title plus every property the words set, only where it differs
    /// from the task. Empty when nothing was recognised or the title would end up empty.
    /// </summary>
    public static JsonObject Fields(QuickEntry entry, JsonObject task)
    {
        var fields = new JsonObject();
        if (!entry.HasSuggestions || entry.Title.Trim().Length == 0) return fields;
        var applied = entry.Applying(task);
        foreach (var (key, value) in applied)
        {
            var before = task.TryGetPropertyValue(key, out var old) ? old : null;
            if (!Row.Eq(value, before) && !(value is null && before is null)) fields[key] = value?.DeepClone();
        }
        // The stripped title is always part of an accepted edit: the typed text ("Call mom p1") may differ from the stored title ("Call mom") even when the stripped one equals it.
        if (fields.Count > 0) fields["title"] = entry.Title;
        return fields;
    }
}
