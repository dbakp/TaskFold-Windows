using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>A saved filter (<c>saved_views</c> row) as the editor sees it.</summary>
public sealed class SavedView
{
    /// <summary>Allowed layouts.</summary>
    public static readonly IReadOnlyList<string> Layouts = ["list", "board"];
    /// <summary>Allowed groupings.</summary>
    public static readonly IReadOnlyList<string> Groupings = ["none", "project", "priority", "date", "deadline"];
    /// <summary>Allowed sort values.</summary>
    public static readonly IReadOnlyList<string> Sorts = ["manual", "priority", "date", "deadline", "duration", "title"];
    /// <summary>Maximum name length in Unicode scalars.</summary>
    public const int MaxNameScalars = 120;

    /// <summary>Row id (lowercase uuid).</summary>
    public string Id { get; set; } = "";
    /// <summary>Owner account.</summary>
    public string UserId { get; set; } = "";
    /// <summary>Display name.</summary>
    public string Name { get; set; } = "";
    /// <summary>Filter document <c>{version, root}</c>; null when the stored column is unreadable.</summary>
    public JsonNode? QueryAst { get; set; }
    /// <summary>list or board.</summary>
    public string Layout { get; set; } = "list";
    /// <summary>none, project, priority, date or deadline.</summary>
    public string Grouping { get; set; } = "none";
    /// <summary>manual, priority, date, deadline, duration or title.</summary>
    public string SortBy { get; set; } = "manual";
    /// <summary>Whether completed tasks are included.</summary>
    public bool IncludeCompleted { get; set; }
    /// <summary>Sidebar position.</summary>
    public int OrderIndex { get; set; }

    /// <summary>Reads a row; missing columns take the defaults of a new view.</summary>
    public static SavedView FromRow(JsonObject row) => new()
    {
        Id = row.Id(), UserId = row.StrOr("user_id"), Name = row.StrOr("name"), QueryAst = row["query_ast"]?.DeepClone(),
        Layout = row.StrOr("layout", "list"), Grouping = row.StrOr("grouping", "none"), SortBy = row.StrOr("sort_by", "manual"),
        IncludeCompleted = row.Bool("include_completed"), OrderIndex = row.Int("order_index"),
    };

    /// <summary>The full row for this model, preserving unknown columns of <paramref name="baseline"/>.</summary>
    public JsonObject ToRow(JsonObject? baseline = null)
    {
        var row = baseline?.Clone() ?? new JsonObject();
        foreach (var (k, v) in Fields()) row.With(k, v);
        return row;
    }

    /// <summary>Only the columns that differ from <paramref name="baseline"/> (all editable columns when there is none).</summary>
    public JsonObject ChangedFields(JsonObject? baseline)
    {
        var changed = new JsonObject();
        foreach (var (k, v) in Fields())
            if (baseline is null || !baseline.TryGetPropertyValue(k, out var old) || !Rec.Same(old, v)) changed.With(k, v);
        return changed;
    }

    IEnumerable<(string, JsonNode?)> Fields()
    {
        yield return ("id", Id); yield return ("user_id", UserId); yield return ("name", Name);
        yield return ("query_ast", QueryAst?.DeepClone());
        yield return ("layout", Layout); yield return ("grouping", Grouping); yield return ("sort_by", SortBy);
        yield return ("include_completed", IncludeCompleted); yield return ("order_index", OrderIndex);
    }

    /// <summary>The trimmed name used on save.</summary>
    public string TrimmedName => Name.Trim();

    /// <summary>Validation message for the name, or null when it can be saved.</summary>
    public string? NameFailure => FilterScalars(TrimmedName) > MaxNameScalars ? "Keep the filter name within 120 characters." : null;

    static int FilterScalars(string s) { int n = 0; foreach (var _ in s.EnumerateRunes()) n++; return n; }

    /// <summary>True when the name is non-empty after trimming and within the limit.</summary>
    public bool CanSave => TrimmedName.Length > 0 && NameFailure is null;

    /// <summary>A new empty view (query <c>today</c>, list, no grouping, manual sort, placed after the existing views).</summary>
    public static SavedView Create(string userId, IEnumerable<JsonObject> existing, string? id = null) => new()
    {
        Id = id ?? Rec.NewId(), UserId = userId, Name = "", QueryAst = FilterRule.Pred("today", "").Document(),
        OrderIndex = existing.Select(r => r.Int("order_index")).DefaultIfEmpty(-1).Max() + 1,
    };

    /// <summary>The write for saving this view against the rows held locally: POST when new, PATCH with only changed fields, null when nothing changed.</summary>
    public Mutation? Save(IEnumerable<JsonObject> held, JsonObject? baseline = null)
    {
        var existing = held.FirstOrDefault(r => r.Id() == Id);
        var changed = ChangedFields(baseline ?? existing);
        if (changed.Count == 0) return null;
        var m = new Mutation { Table = "saved_views", RecordId = Id, Method = existing is null ? Mutation.Post : Mutation.Patch, Fields = changed };
        if (baseline is not null)
        {
            var b = new JsonObject();
            foreach (var (k, _) in changed) b[k] = baseline[k]?.DeepClone();
            m.Baseline = b;
        }
        return m;
    }

    /// <summary>Deleting a view also deletes its favorite row <c>view:&lt;id&gt;</c> when present.</summary>
    public static List<Mutation> Delete(string id, IEnumerable<JsonObject> favorites)
    {
        var list = new List<Mutation> { new() { Table = "saved_views", RecordId = id, Method = Mutation.Delete } };
        if (favorites.Any(f => f.Id() == "view:" + id)) list.Add(new Mutation { Table = "favorites", RecordId = "view:" + id, Method = Mutation.Delete });
        return list;
    }
}

/// <summary>Favorites: rows keyed by scope preference key (<c>today</c>, <c>project:id</c>, <c>label:id</c>, <c>view:id</c>).</summary>
public static class Favorites
{
    /// <summary>Favorite rows in sidebar order (order_index, then id).</summary>
    public static List<JsonObject> Sorted(IEnumerable<JsonObject> rows) => OrganizationOrder.Sorted(rows);

    /// <summary>Whether the scope is a favorite.</summary>
    public static bool IsFavorite(TaskScope scope, IEnumerable<JsonObject> favorites) => favorites.Any(f => f.Id() == scope.PreferenceKey);

    /// <summary>Adds (at the end) or removes the favorite row.</summary>
    public static Mutation Toggle(TaskScope scope, string userId, IReadOnlyList<JsonObject> favorites)
    {
        if (IsFavorite(scope, favorites)) return new Mutation { Table = "favorites", RecordId = scope.PreferenceKey, Method = Mutation.Delete };
        var next = favorites.Select(f => f.Int("order_index")).DefaultIfEmpty(-1).Max() + 1;
        return new Mutation
        {
            Table = "favorites", RecordId = scope.PreferenceKey, Method = Mutation.Post,
            Fields = new JsonObject { ["id"] = scope.PreferenceKey, ["user_id"] = userId, ["order_index"] = next },
        };
    }

    /// <summary>The scopes of the favorite rows in order; unknown keys are skipped.</summary>
    public static List<TaskScope> Scopes(IEnumerable<JsonObject> favorites)
        => Sorted(favorites).Select(f => TaskScope.FromPreferenceKey(f.Id())).Where(s => s is not null).Select(s => s!).ToList();
}

/// <summary>Order helpers for the organisation tables (projects, sections, saved_views, favorites).</summary>
public static class OrganizationOrder
{
    /// <summary>Tables that accept <c>taskfold_order_organization</c>.</summary>
    public static readonly IReadOnlySet<string> Tables = new HashSet<string> { "projects", "sections", "saved_views", "favorites" };

    /// <summary>Rows by order_index, ties broken by id (ordinal).</summary>
    public static List<JsonObject> Sorted(IEnumerable<JsonObject> rows)
        => rows.OrderBy(r => r.Int("order_index")).ThenBy(r => r.Id(), StringComparer.Ordinal).ToList();

    /// <summary>
    /// PATCH writes that move <paramref name="rows"/> to the order of <paramref name="ids"/> (position becomes order_index);
    /// only rows whose index changes are written. Throws when ids and rows are not the same set.
    /// </summary>
    public static List<Mutation> Changes(string table, IReadOnlyList<JsonObject> rows, IReadOnlyList<string> ids)
    {
        if (!Tables.Contains(table) || ids.Distinct().Count() != ids.Count || rows.Select(r => r.Id()).Distinct().Count() != rows.Count
            || rows.Count != ids.Count || !rows.Select(r => r.Id()).ToHashSet().SetEquals(ids))
            throw new InvalidOperationException("This list changed. Reopen it before rearranging items.");
        var existing = rows.ToDictionary(r => r.Id());
        var result = new List<Mutation>();
        for (int i = 0; i < ids.Count; i++)
        {
            if (existing[ids[i]].Long("order_index") == i) continue;
            result.Add(new Mutation { Table = table, RecordId = ids[i], Method = Mutation.Patch, Fields = new JsonObject { ["order_index"] = i } });
        }
        return result;
    }

    /// <summary>The single ORDER write for a reorder, or an empty list when nothing moves.</summary>
    public static List<Mutation> Command(string table, IReadOnlyList<JsonObject> rows, IReadOnlyList<string> ids, string? projectId = null)
    {
        if (Changes(table, rows, ids).Count == 0) return [];
        var valid = ids.Count > 0 && ids.Count <= 10000 && ids.All(i => i.Length > 0) && (table == "sections" ? !string.IsNullOrEmpty(projectId) : projectId is null);
        if (!valid || (table == "sections" && !rows.All(r => r.StrOr("project_id") == projectId)))
            throw new InvalidOperationException("This list changed. Reopen it before rearranging items.");
        return [new Mutation { Table = table, RecordId = ids[0], Method = Mutation.Order, OrderIds = ids.ToList(), OrderProject = projectId }];
    }

    /// <summary>
    /// Applies an offline ORDER intent to local rows: listed ids take their positions, unlisted rows keep relative
    /// order after them, deleted ids are skipped. Only rows of the scoped project (when given) are renumbered.
    /// </summary>
    public static List<JsonObject> Apply(IReadOnlyList<JsonObject> rows, IReadOnlyList<string> ids, string? projectId = null)
    {
        bool InScope(JsonObject r) => projectId is null || r.StrOr("project_id") == projectId;
        var scoped = rows.Where(InScope).ToList();
        var wanted = ids.ToHashSet(); var existing = scoped.Select(r => r.Id()).ToHashSet();
        var complete = ids.Where(existing.Contains).Concat(Sorted(scoped).Select(r => r.Id()).Where(i => !wanted.Contains(i))).ToList();
        var positions = new Dictionary<string, int>();
        for (int i = 0; i < complete.Count; i++) positions.TryAdd(complete[i], i);
        return rows.Select(r => { var c = r.Clone(); if (InScope(r) && positions.TryGetValue(r.Id(), out var p)) c["order_index"] = p; return c; }).ToList();
    }
}

/// <summary>
/// Per-scope view settings. <c>layout, grouping, sort_by, include_completed</c> of a saved filter live on its
/// <c>saved_views</c> row; everything else (and every other scope) lives in <c>view_preferences</c> under the scope's preference key.
/// </summary>
public static class ViewPreferences
{
    /// <summary>Fields that belong to the saved view row for a saved scope.</summary>
    public static readonly IReadOnlySet<string> SavedFields = new HashSet<string> { "layout", "grouping", "sort_by", "include_completed" };
    /// <summary>All preference fields.</summary>
    public static readonly IReadOnlyList<string> Fields = ["layout", "grouping", "sort_by", "include_completed", "priority_filter", "overdue_collapsed"];

    /// <summary>The stored value for a field, or <paramref name="fallback"/>.</summary>
    public static JsonNode? Value(TaskScope scope, string field, JsonNode? fallback, IEnumerable<JsonObject> savedViews, IEnumerable<JsonObject> preferences)
    {
        if (scope.Kind == TaskScopeKind.Saved && SavedFields.Contains(field))
            return savedViews.FirstOrDefault(r => r.Id() == scope.Id)?[field] ?? fallback;
        return preferences.FirstOrDefault(r => r.Id() == scope.PreferenceKey)?[field] ?? fallback;
    }

    /// <summary>The write that stores a value (null when the saved view row is missing, or nothing would change).</summary>
    public static Mutation? Set(TaskScope scope, string field, JsonNode? value, string userId, IEnumerable<JsonObject> savedViews, IEnumerable<JsonObject> preferences)
    {
        if (scope.Kind == TaskScopeKind.Saved && SavedFields.Contains(field))
        {
            var view = savedViews.FirstOrDefault(r => r.Id() == scope.Id);
            if (view is null || Rec.Same(view[field], value)) return null;
            return new Mutation { Table = "saved_views", RecordId = scope.Id, Method = Mutation.Patch, Fields = new JsonObject { [field] = value?.DeepClone() }, Baseline = new JsonObject { [field] = view[field]?.DeepClone() } };
        }
        var row = preferences.FirstOrDefault(r => r.Id() == scope.PreferenceKey);
        if (row is not null && Rec.Same(row[field], value)) return null;
        var fields = row is null ? new JsonObject { ["id"] = scope.PreferenceKey, ["user_id"] = userId, [field] = value?.DeepClone() } : new JsonObject { [field] = value?.DeepClone() };
        return new Mutation
        {
            Table = "view_preferences", RecordId = scope.PreferenceKey, Method = row is null ? Mutation.Post : Mutation.Patch, Fields = fields,
            Baseline = row is null ? null : new JsonObject { [field] = row[field]?.DeepClone() },
        };
    }

    /// <summary>Typed settings of a scope.</summary>
    public sealed record Settings(string StoredLayout, string Layout, string Grouping, string SortBy, bool IncludeCompleted, int PriorityFilter, bool OverdueCollapsed);

    /// <summary>Reads every setting with the Mac defaults (list, none, manual, hidden completed, no priority filter, overdue expanded).</summary>
    public static Settings Read(TaskScope scope, IReadOnlyList<JsonObject> savedViews, IReadOnlyList<JsonObject> preferences)
    {
        string Text(string f, string d) => Value(scope, f, d, savedViews, preferences) is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String ? v.GetValue<string>() : d;
        bool Flag(string f) => Value(scope, f, false, savedViews, preferences) is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.True;
        var stored = Text("layout", "list");
        var priority = new JsonObject { ["x"] = Value(scope, "priority_filter", 0, savedViews, preferences)?.DeepClone() }.Int("x");
        return new Settings(stored, TaskLayout.Resolved(stored, scope), Text("grouping", "none"), Text("sort_by", "manual"), Flag("include_completed"), priority, Flag("overdue_collapsed"));
    }

    /// <summary>Parses the view_preferences row for a scope id (<c>planner</c> and <c>dates</c> are not scopes).</summary>
    public static JsonObject? Row(string id, IEnumerable<JsonObject> preferences) => preferences.FirstOrDefault(r => r.Id() == id);
}
