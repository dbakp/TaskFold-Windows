using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One task the Focus chooser offers: its id, title and "Project / Section" context.</summary>
public sealed record FocusTaskChoice(string Id, string Title, string Context, string Notes);

/// <summary>
/// The Focus sheet's searchable task list (the Mac's <c>FocusTaskCatalog</c>): open ordinary tasks, matched by every typed word against
/// title, project, section and notes (case and accents ignored), ordered by title then context.
/// </summary>
public static class FocusTaskCatalog
{
    public static IReadOnlyList<FocusTaskChoice> Choices(IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> projects, IEnumerable<JsonObject> sections, string? search = null)
    {
        var projectNames = Names(projects);
        var sectionNames = Names(sections);
        var words = Fold(search ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<FocusTaskChoice>();
        foreach (var t in tasks)
        {
            var id = t.Id();
            if (string.IsNullOrEmpty(id) || !Row.MayComplete(t) || Row.Completed(t) || !seen.Add(id)) continue;
            var title = Row.Title(t).Trim();
            var context = string.Join(" / ", new[] { Lookup(projectNames, t.StrOr("project_id")), Lookup(sectionNames, t.StrOr("section_id")) }.Where(s => s.Length > 0));
            var choice = new FocusTaskChoice(id, title.Length == 0 ? "Untitled task" : title, context, t.StrOr("description").Trim());
            var haystack = Fold(choice.Title + " " + choice.Context + " " + choice.Notes);
            if (words.All(haystack.Contains)) result.Add(choice);
        }
        return result.OrderBy(c => Fold(c.Title), StringComparer.Ordinal).ThenBy(c => Fold(c.Context), StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    static Dictionary<string, string> Names(IEnumerable<JsonObject> rows)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows) { var id = r.Id(); if (!string.IsNullOrEmpty(id)) map[id] = (r.StrOr("name") is { Length: > 0 } n ? n : r.StrOr("title")).Trim(); }
        return map;
    }

    static string Lookup(Dictionary<string, string> map, string id) => id.Length > 0 && map.TryGetValue(id, out var n) ? n : "";

    /// <summary>Lower case, accents removed, whitespace collapsed.</summary>
    public static string Fold(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(char.IsWhiteSpace(ch) ? ' ' : char.ToLowerInvariant(ch));
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
