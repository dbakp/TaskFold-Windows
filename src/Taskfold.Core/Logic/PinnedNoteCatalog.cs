using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The searchable list behind the "Pinned notes" window (Swift <c>PinnedNoteCatalog</c>). Pins and readable task rows stay the
/// authority; a catalogue entry never grants access to anything. Search is the Mac's: every word must occur in the title,
/// the note or the location (case, accents and width ignored).
/// </summary>
public sealed class PinnedNoteCatalog
{
    /// <summary>Entries shown before "Show more".</summary>
    public const int PageSize = 60;
    /// <summary>Preview line of an empty note.</summary>
    public const string EmptyPreview = "Add instructions or an idea";

    /// <summary>One pinned note.</summary>
    public sealed record Option(string Id, string Title, string Location, string Preview, bool Completed, string Body);

    /// <summary>One page of search results with the total number of matches.</summary>
    public sealed record Page(IReadOnlyList<Option> Options, int Total);

    /// <summary>The notes, ordered by title then location.</summary>
    public IReadOnlyList<Option> Options { get; }

    /// <summary>Builds the catalogue. A task id that occurs more than once is left out (its identity is ambiguous).</summary>
    public PinnedNoteCatalog(IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> pins, IEnumerable<JsonObject> projects, IEnumerable<JsonObject> sections, string account)
    {
        var all = tasks.ToList();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var task in all) counts[task.Id()] = counts.GetValueOrDefault(task.Id()) + 1;
        var notes = PinnedNotes.Tasks(all, pins, account).Where(t => counts[t.Id()] == 1).ToList();
        var projectById = projects.GroupBy(p => p.Id()).ToDictionary(g => g.Key, g => g.First());
        var sectionById = sections.GroupBy(p => p.Id()).ToDictionary(g => g.Key, g => g.First());
        var rows = new List<Option>();
        foreach (var task in notes)
        {
            string body, preview;
            if (task["description"] is JsonValue v && v.TryGetValue<string>(out var text))
            {
                body = text;
                var excerpt = NoteMarkup.Preview(text, 180, 1200);
                preview = text.Length == 0 ? EmptyPreview : excerpt.Text + (excerpt.Truncated ? "…" : "");
            }
            else if (task.IsNull("description")) { body = ""; preview = EmptyPreview; }
            else { body = ""; preview = "Open task details to review this saved note"; }
            rows.Add(new Option(task.Id(), task.StrOr("title").Length == 0 ? "Untitled task" : task.StrOr("title"),
                Location(task, projectById, sectionById), preview, task.Bool("completed"), body));
        }
        Options = rows.OrderBy(o => o.Title, NaturalComparer.Instance).ThenBy(o => o.Location, NaturalComparer.Instance).ThenBy(o => o.Id, StringComparer.Ordinal).ToList();
    }

    static string Location(JsonObject task, Dictionary<string, JsonObject> projects, Dictionary<string, JsonObject> sections)
    {
        var projectId = task.StrOr("project_id");
        if (projectId.Length == 0) return "Inbox";
        if (!projects.TryGetValue(projectId, out var project)) return "Project unavailable";
        var path = project.StrOr("name");
        return sections.TryGetValue(task.StrOr("section_id"), out var section) ? path + " / " + section.StrOr("name") : path;
    }

    /// <summary>Notes matching every word of <paramref name="query"/> (an empty query matches all), at most <paramref name="limit"/> of them.</summary>
    public Page Search(string query, int limit = PageSize)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var result = new List<Option>();
        var total = 0;
        foreach (var row in Options)
        {
            if (!words.All(w => Contains(row.Title, w) || Contains(row.Body, w) || Contains(row.Location, w))) continue;
            total++;
            if (result.Count < Math.Max(0, limit)) result.Add(row);
        }
        return new Page(result, total);
    }

    /// <summary>The task of an entry while it is still pinned and unique, otherwise null.</summary>
    public static JsonObject? Current(string id, IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> pins, string account)
    {
        var matches = tasks.Where(t => t.Id() == id).Take(2).ToList();
        return matches.Count == 1 && PinnedNotes.Contains(id, pins, account) ? matches[0] : null;
    }

    static bool Contains(string text, string word)
        => CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, word, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth) >= 0;

    sealed class NaturalComparer : IComparer<string>
    {
        public static readonly NaturalComparer Instance = new();
        public int Compare(string? x, string? y)
            => CultureInfo.InvariantCulture.CompareInfo.Compare(x, y, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);
    }
}
