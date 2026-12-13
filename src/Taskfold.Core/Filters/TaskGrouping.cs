using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Turns a task list into display groups by project, priority, planned day or deadline (Swift <c>TaskGrouping</c>).</summary>
public static class TaskGrouping
{
    /// <summary>One display group.</summary>
    public sealed class Group
    {
        /// <summary>Stable identity (<c>field:key</c>).</summary>
        public string Id { get; init; } = "";
        /// <summary>Heading text.</summary>
        public string Name { get; init; } = "";
        /// <summary>Tasks in the group, in input order.</summary>
        public List<JsonObject> Tasks { get; init; } = new();
    }

    /// <summary>Lower-cased ids of tasks that have at least one child row.</summary>
    public static HashSet<string> ParentsOf(IEnumerable<JsonObject> tasks)
        => tasks.Select(t => t.StrOr("parent_id")).Where(p => p.Length > 0).Select(p => p.ToLowerInvariant()).ToHashSet();

    /// <summary>
    /// Sections keep query order and overlap; content identity keeps manual ordering attached through renames.
    /// <paramref name="work"/> optionally answers the productive-work membership of a task id.
    /// </summary>
    public static List<Group> QueryGroups(IReadOnlyList<JsonObject> tasks, FilterRule? rule, string by, FilterContext context, string today, string timeZone, bool includeCompleted = false, DateTimeOffset? now = null, Func<string, bool>? work = null)
    {
        if (rule is null || rule.Kind != FilterRule.RuleKind.Sections) return Groups(tasks, by, context.Projects, timeZone);
        var keys = rule.QuerySectionKeys;
        var projects = context.ProjectReferences; var sections = context.SectionReferences; var labels = context.LabelReferences; var people = context.PersonReferences;
        var parents = ParentsOf(tasks);
        var result = new List<Group>();
        for (int index = 0; index < rule.Children.Count; index++)
        {
            var query = rule.Children[index]; var key = keys[index];
            var bindings = query.NameBindings(projects, sections, labels, people);
            var name = $"{index + 1} · " + query.SectionTitle(context);
            var matches = tasks.Where(task => (includeCompleted || query.IncludesCompletion || !TaskRow.Completed(task))
                && query.Matches(task, today, context.UserId, labels, timeZone, projects, sections, bindings, now, context.DatePreferences, context.DatePreferences is null, people, work is null ? null : work(task.Id()), context.Assignments, parents)).ToList();
            var nested = Groups(matches, by, context.Projects, timeZone);
            if (nested.Count == 0) { result.Add(new Group { Id = key + ":all", Name = name }); continue; }
            foreach (var g in nested) result.Add(new Group { Id = key + ":" + g.Id, Name = by == "none" ? name : name + " / " + g.Name, Tasks = g.Tasks });
        }
        return result;
    }

    /// <summary>Groups tasks by <c>project</c>, <c>priority</c>, <c>deadline</c>, <c>none</c> or (default) planned day.</summary>
    public static List<Group> Groups(IReadOnlyList<JsonObject> tasks, string by, IReadOnlyList<JsonObject> projects, string? timeZone = null)
    {
        timeZone ??= TimeZoneInfo.Local.Id;
        if (by == "none") return [new Group { Id = "all", Name = "Tasks", Tasks = tasks.ToList() }];
        var keyed = new Dictionary<string, List<JsonObject>>();
        foreach (var task in tasks)
        {
            var key = by switch
            {
                "project" => task.StrOr("project_id"),
                "priority" => TaskRow.Priority(task).ToString(CultureInfo.InvariantCulture),
                "deadline" => task.StrOr("deadline_date"),
                _ => CivilDay.PlannedDay(task, timeZone),
            };
            if (!keyed.TryGetValue(key, out var list)) keyed[key] = list = new List<JsonObject>();
            list.Add(task);
        }
        return keyed.Keys.OrderBy(k => k.Length == 0 ? "zzzz" : k, StringComparer.Ordinal).Select(key =>
        {
            string name = by switch
            {
                "project" => projects.FirstOrDefault(p => p.Id() == key) is { } p ? TaskRow.Name(p) : key.Length == 0 ? "Inbox" : "Unavailable project",
                "priority" => int.TryParse(key, out var level) ? PriorityLabel.Long(level) : "Priority " + key,
                "deadline" => key.Length == 0 ? "No deadline" : "Deadline " + key,
                _ => key.Length == 0 ? "Unscheduled" : key,
            };
            return new Group { Id = by + ":" + (key.Length == 0 ? "none" : key), Name = name, Tasks = keyed[key] };
        }).ToList();
    }
}

/// <summary>Readable filter targets for search and display; never a mutation permission.</summary>
public sealed class FilterTargetCatalog
{
    /// <summary>Default page size.</summary>
    public const int PageSize = 60;
    /// <summary>One pickable target.</summary>
    public sealed record Option(string Id, string Title, string Location);
    /// <summary>A page of options with the total match count.</summary>
    public sealed record Page(IReadOnlyList<Option> Options, int Total);
    /// <summary>All options, sorted.</summary>
    public IReadOnlyList<Option> Options { get; }

    static Dictionary<string, JsonObject> Unique(IEnumerable<JsonObject> rows)
        => rows.Where(r => r.Id().Length > 0).GroupBy(r => r.Id()).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
    static Dictionary<string, JsonObject> AvailableProjects(IReadOnlyList<JsonObject> rows)
    {
        var unique = Unique(rows); var hidden = ProjectOrganization.ArchivedIds(rows);
        return unique.Where(kv => !hidden.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
    }
    static readonly CompareInfo Compare = CultureInfo.InvariantCulture.CompareInfo;
    static int Standard(string a, string b) => Compare.Compare(a, b, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.NumericOrdering);

    /// <summary>Builds the catalog for <c>project</c>, <c>project_tree</c>, <c>section</c> or <c>label</c>.</summary>
    public FilterTargetCatalog(string field, IReadOnlyList<JsonObject> projects, IReadOnlyList<JsonObject> sections, IReadOnlyList<JsonObject> labels)
    {
        if (field is not ("project" or "project_tree" or "section" or "label")) throw new FilterFailure("Choose a project, section or label condition.");
        var available = AvailableProjects(projects);
        var paths = new Dictionary<string, string>();
        string Path(string id)
        {
            if (paths.TryGetValue(id, out var v)) return v;
            var names = new List<string>(); var cursor = id; var visited = new HashSet<string>();
            while (available.TryGetValue(cursor, out var row) && visited.Add(cursor) && names.Count < ProjectOrganization.MaximumDepth)
            {
                names.Add(TaskRow.Name(row).Length == 0 ? "Untitled project" : TaskRow.Name(row));
                cursor = row.StrOr("parent_id");
            }
            names.Reverse();
            return paths[id] = string.Join(" › ", names);
        }
        var rows = field == "label" ? Unique(labels) : field == "section" ? Unique(sections).Where(kv => available.ContainsKey(kv.Value.StrOr("project_id"))).ToDictionary(kv => kv.Key, kv => kv.Value) : available;
        var result = new List<Option>();
        foreach (var row in rows.Values)
        {
            string location = field == "label" ? "Label" : field == "section" ? Path(row.StrOr("project_id")) : (available.ContainsKey(row.StrOr("parent_id")) ? Path(row.StrOr("parent_id")) : "Top level");
            var title = TaskRow.Name(row).Length == 0 ? "Untitled " + (field == "section" ? "section" : field == "label" ? "label" : "project") : TaskRow.Name(row);
            result.Add(new Option(row.Id(), title, location));
        }
        result.Sort((x, y) =>
        {
            var t = Standard(x.Title, y.Title); if (t != 0) return t;
            var l = Standard(x.Location, y.Location); return l != 0 ? l : string.CompareOrdinal(x.Id, y.Id);
        });
        Options = result;
    }

    /// <summary>Options whose title or location contain every word of <paramref name="query"/>.</summary>
    public Page GetPage(string query, int limit = PageSize)
    {
        var words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(FilterText.FoldString).ToList();
        int count = 0; var page = new List<Option>();
        foreach (var o in Options)
        {
            var t = FilterText.FoldString(o.Title); var l = FilterText.FoldString(o.Location);
            if (!words.All(w => t.Contains(w, StringComparison.Ordinal) || l.Contains(w, StringComparison.Ordinal))) continue;
            count++; if (page.Count < Math.Max(0, limit)) page.Add(o);
        }
        return new Page(page, count);
    }

    /// <summary>Re-reads a selected identity against today's accessible rows.</summary>
    public static JsonObject? Current(string id, string field, IReadOnlyList<JsonObject> projects, IReadOnlyList<JsonObject> sections, IReadOnlyList<JsonObject> labels)
    {
        if (id.Length == 0) return null;
        if (field == "label") return Unique(labels).GetValueOrDefault(id);
        var available = AvailableProjects(projects);
        if (field is "project" or "project_tree") return available.GetValueOrDefault(id);
        if (field != "section") return null;
        var row = Unique(sections).GetValueOrDefault(id);
        return row is not null && available.ContainsKey(row.StrOr("project_id")) ? row : null;
    }
}
