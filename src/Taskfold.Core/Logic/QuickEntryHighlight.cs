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

    static bool IsLiteral(string text, int start, int end)
    {
        if (start > 0 && text[start - 1] == '\\') return true;
        var quotes = 0;
        for (var i = 0; i < start; i++) if (text[i] == '"') quotes++;
        if (quotes % 2 == 1) return true;
        if (start > 0 && char.IsLetterOrDigit(text[start]) && char.IsLetterOrDigit(text[start - 1])) return true;
        if (end < text.Length && char.IsLetterOrDigit(text[end - 1]) && char.IsLetterOrDigit(text[end])) return true;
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
        return fields;
    }
}
