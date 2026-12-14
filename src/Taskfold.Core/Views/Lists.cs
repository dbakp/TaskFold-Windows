using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The workload a list reads (Swift <c>ProductiveTaskReading</c>): <see cref="Work"/> counts, <see cref="Presentation"/> is what lists
/// may show, <see cref="Outline"/> adds heading context for manual project order. <see cref="Flat"/> treats every row as work.
/// </summary>
public sealed record TaskPool(IReadOnlyList<JsonObject> Work, IReadOnlyList<JsonObject> Presentation, IReadOnlyList<JsonObject> Outline)
{
    /// <summary>Every row is independent work, in the order given.</summary>
    public static TaskPool Flat(IReadOnlyList<JsonObject> rows) => new(rows, rows, rows);

    /// <summary>The faithful reading (<see cref="PlannerProductiveWork"/>): ordinary tasks are work, headings and unknown kinds are context.</summary>
    public static TaskPool Productive(IReadOnlyList<JsonObject> rows)
    {
        var work = new PlannerProductiveWork(rows);
        return new TaskPool(work.Work, work.Presentation, work.Outline);
    }
}

/// <summary>Everything a list read needs besides the query. Rows are the synced table rows.</summary>
public sealed class ListSource
{
    /// <summary>All task rows.</summary>
    public List<JsonObject> Tasks { get; set; } = new();
    /// <summary>Project rows.</summary>
    public List<JsonObject> Projects { get; set; } = new();
    /// <summary>Section rows.</summary>
    public List<JsonObject> Sections { get; set; } = new();
    /// <summary>Label rows.</summary>
    public List<JsonObject> Labels { get; set; } = new();
    /// <summary>saved_views rows.</summary>
    public List<JsonObject> SavedViews { get; set; } = new();
    /// <summary>view_orders rows (manual orders and planning lists).</summary>
    public List<JsonObject> ViewOrders { get; set; } = new();
    /// <summary>Signed-in account id.</summary>
    public string UserId { get; set; } = "";
    /// <summary>Optional filter context (people, collaborators, date preferences, assignments); projects, sections, labels and user are filled from this source.</summary>
    public FilterContext? Context { get; set; }
    /// <summary>Lower-cased ids of tasks blocked by an open task (hook; hidden from Today and Upcoming unless asked).</summary>
    public IReadOnlySet<string> BlockedIds { get; set; } = new HashSet<string>();
    /// <summary>Hook producing the productive workload; defaults to <see cref="TaskPool.Productive"/> over the base order.</summary>
    public Func<IReadOnlyList<JsonObject>, TaskPool>? Pool { get; set; }

    internal HashSet<string> Archived => ProjectOrganization.ArchivedIds(Projects);

    internal FilterContext FilterContext()
    {
        var c = Context ?? new FilterContext();
        c.Projects = Projects; c.Sections = Sections; c.Labels = Labels; c.UserId = UserId;
        return c;
    }

    internal TaskPool PoolOf() => (Pool ?? TaskPool.Productive)(TaskLists.BaseOrder(Tasks));
}

/// <summary>Arguments of one list read (Swift <c>TaskQuery</c>).</summary>
public sealed class ListQuery
{
    /// <summary>The list.</summary>
    public TaskScope Scope { get; set; } = TaskScope.Inbox;
    /// <summary>Search text matched against title and description.</summary>
    public string Text { get; set; } = "";
    /// <summary>Show completed tasks.</summary>
    public bool IncludeCompleted { get; set; }
    /// <summary>0 for all priorities, otherwise 1..4.</summary>
    public int Priority { get; set; }
    /// <summary>manual, priority, title, date, deadline or duration.</summary>
    public string Sort { get; set; } = "priority";
    /// <summary>Civil day, <c>yyyy-MM-dd</c>, in <see cref="TimeZone"/>.</summary>
    public string Today { get; set; } = "";
    /// <summary>IANA zone of the viewer.</summary>
    public string TimeZone { get; set; } = "UTC";
    /// <summary>Upcoming board column filter.</summary>
    public string? SelectedDay { get; set; }
    /// <summary>Name of the label scope (legacy rows hold names instead of ids).</summary>
    public string LabelName { get; set; } = "";
    /// <summary>Minute-resolution clock for time-window predicates.</summary>
    public DateTimeOffset? Now { get; set; }
    /// <summary>Focus filter project scope.</summary>
    public IReadOnlySet<string>? FocusProjects { get; set; }
    /// <summary>Show blocked tasks in Today and Upcoming.</summary>
    public bool ShowBlocked { get; set; }
}

/// <summary>One titled group of tasks.</summary>
public sealed record ListSection(string Id, string Title, List<JsonObject> Tasks, List<JsonObject>? Counted = null);

/// <summary>Sort options offered by the toolbar: stored value and title.</summary>
public static class SortOptions
{
    /// <summary>Menu entries in order.</summary>
    public static readonly IReadOnlyList<(string Value, string Title)> Choices = [("manual", "Default order"), ("date", "Due date"), ("title", "Title"), ("deadline", "Deadline"), ("duration", "Estimate")];
    /// <summary>True when the list keeps the user's manual order inside priority bands (manual or priority).</summary>
    public static bool IsManual(string sort) => sort is "manual" or "priority";
    /// <summary>Priority filter menu values.</summary>
    public static readonly IReadOnlyList<int> PriorityFilters = [0, 1, 2, 3, 4];
}

/// <summary>Overdue and per-day rows of a dated list (Swift <c>TaskDayGroupsRead</c>).</summary>
public sealed class TaskDayGroups
{
    /// <summary>Today as a day key.</summary>
    public string Today { get; }
    /// <summary>Open tasks planned before today, in input order.</summary>
    public List<JsonObject> Overdue { get; } = new();
    /// <summary>Rows by planned day (empty key for undated), in input order.</summary>
    public Dictionary<string, List<JsonObject>> RowsByDay { get; } = new();

    /// <summary>Groups tasks by planned day in <paramref name="timeZone"/>.</summary>
    public TaskDayGroups(IEnumerable<JsonObject> tasks, string today, string timeZone)
    {
        Today = today;
        foreach (var task in tasks)
        {
            var day = CivilDay.PlannedDay(task, timeZone);
            if (!RowsByDay.TryGetValue(day, out var l)) RowsByDay[day] = l = new List<JsonObject>();
            l.Add(task);
            if (!TaskRow.Completed(task) && day.Length > 0 && string.CompareOrdinal(day, today) < 0) Overdue.Add(task);
        }
    }

    /// <summary>Days with work on or after today, plus <paramref name="horizon"/>, sorted.</summary>
    public List<string> UpcomingDays(IEnumerable<string> horizon)
        => RowsByDay.Keys.Where(k => string.CompareOrdinal(k, Today) >= 0).Union(horizon).OrderBy(k => k, StringComparer.Ordinal).ToList();

    /// <summary>The next <paramref name="days"/> day keys starting at <paramref name="today"/>.</summary>
    public static List<string> Horizon(DateOnly today, int days = 14) => Enumerable.Range(0, days).Select(i => Wire.Day(today.AddDays(i))).ToList();
}

/// <summary>Built-in list queries over rows, with today and the zone injected (Swift <c>Store.matching</c> and <c>TaskListView</c> grouping).</summary>
public static class TaskLists
{
    /// <summary>Ordering the task cache applies to all rows: priority ascending, then newest created first, stable.</summary>
    public static List<JsonObject> BaseOrder(IEnumerable<JsonObject> rows)
        => rows.Select((r, i) => (r, i)).OrderBy(x => TaskRow.Priority(x.r)).ThenByDescending(x => x.r.StrOr("created_at"), StringComparer.Ordinal).ThenBy(x => x.i).Select(x => x.r).ToList();

    /// <summary>Ids hidden by Someday: listed in <c>planning:someday</c> for this account, open and undated.</summary>
    public static HashSet<string> SomedayListed(IEnumerable<JsonObject> viewOrders, string account)
    {
        var result = new HashSet<string>();
        if (account.Length == 0) return result;
        var row = viewOrders.FirstOrDefault(r => r.Id() == "planning:someday");
        if (row is null || row.StrOr("user_id") != account) return result;
        foreach (var id in row.Strings("ids")) if (id.Length > 0) result.Add(id);
        return result;
    }

    /// <summary>True when a listed Someday task is hidden from dated and inbox lists.</summary>
    public static bool HidesSomeday(JsonObject task, IReadOnlySet<string> listed)
        => listed.Contains(task.Id()) && !TaskRow.Completed(task) && task.StrOr("due_date").Length == 0 && task.StrOr("scheduled_at").Length == 0;

    /// <summary>
    /// Rows of a list after search, priority, completion, scope, saved-filter, sort, archive, Someday (Inbox) and blocked (Today, Upcoming) rules.
    /// A saved filter that is missing or invalid yields no rows.
    /// </summary>
    public static List<JsonObject> Matching(ListSource source, ListQuery query)
    {
        var context = source.FilterContext();
        FilterRule? filter = null; bool includeCompleted = query.IncludeCompleted;
        if (query.Scope.Kind == TaskScopeKind.Saved)
        {
            var view = source.SavedViews.FirstOrDefault(v => v.Id() == query.Scope.Id);
            if (view is null) return [];
            try { filter = FilterRule.FromDocument(view["query_ast"]); filter.Validate(context); } catch (FilterFailure) { return []; } catch (FormatException) { return []; }
            includeCompleted = includeCompleted || view.Bool("include_completed") || (!filter.HasQuerySections && filter.IncludesCompletion);
        }
        var matches = Compute(source, query, filter, includeCompleted, context);
        if (query.Scope.Kind == TaskScopeKind.Project) return matches;
        var archived = source.Archived;
        var someday = query.Scope.Kind == TaskScopeKind.Inbox ? SomedayListed(source.ViewOrders, source.UserId) : new HashSet<string>();
        var hideBlocked = query.Scope.Kind is TaskScopeKind.Today or TaskScopeKind.Upcoming && !query.ShowBlocked && source.BlockedIds.Count > 0;
        return matches.Where(t => !archived.Contains(t.StrOr("project_id")) && (someday.Count == 0 || !HidesSomeday(t, someday)) && (!hideBlocked || !source.BlockedIds.Contains(t.Id().ToLowerInvariant()))).ToList();
    }

    /// <summary>Why a saved filter cannot be shown (the Mac's <c>filterError</c>): the view is gone, or its filter no longer parses or validates. Null when it can be evaluated.</summary>
    public static string? FilterError(ListSource source, string viewId)
    {
        var view = source.SavedViews.FirstOrDefault(v => v.Id() == viewId);
        if (view is null) return "This saved filter was deleted or is unavailable on this account.";
        try { FilterRule.FromDocument(view["query_ast"]).Validate(source.FilterContext()); return null; }
        catch (FilterFailure e) { return e.Message; }
        catch (FormatException e) { return e.Message; }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or InvalidCastException or KeyNotFoundException) { return e.Message; }
    }

    static List<JsonObject> Compute(ListSource source, ListQuery query, FilterRule? filter, bool includeCompleted, FilterContext context)
    {
        var pool = source.PoolOf();
        IReadOnlyList<JsonObject> candidates;
        var projectRefs = context.ProjectReferences; var sectionRefs = context.SectionReferences; var labelRefs = context.LabelReferences; var peopleRefs = context.PersonReferences;
        if (filter is not null && filter.UsesTaskHierarchy)
        {
            var visible = projectRefs.GroupBy(p => p.Id).Where(g => g.Count() == 1 && !g.First().Unavailable).Select(g => g.Key).ToHashSet();
            var rows = source.Tasks.Where(t => t.StrOr("project_id").Length == 0 || visible.Contains(t.StrOr("project_id")));
            var list = BaseOrder(rows);
            if (filter.HasProductiveBranches && !filter.NeedsChildCandidates)
            {
                var seen = new HashSet<string>();
                candidates = list.Concat(pool.Presentation.Where(t => t.StrOr("project_id").Length == 0 || visible.Contains(t.StrOr("project_id")))).Where(t => seen.Add(t.Id())).ToList();
            }
            else candidates = list;
        }
        else if (filter is null)
        {
            candidates = query.Scope.Kind switch
            {
                TaskScopeKind.Project => (SortOptions.IsManual(query.Sort) && query.Sort == "manual" ? pool.Outline : pool.Presentation).Where(t => t.StrOr("project_id") == query.Scope.Id).ToList(),
                TaskScopeKind.Label => pool.Presentation.Where(t => HasLabel(t, query)).ToList(),
                _ => pool.Presentation,
            };
        }
        else candidates = query.Sort == "manual" && query.Scope.Kind == TaskScopeKind.Project ? pool.Outline : pool.Presentation;

        var bindings = filter?.NameBindings(projectRefs, sectionRefs, labelRefs, peopleRefs);
        var parents = TaskGrouping.ParentsOf(source.Tasks);
        var matched = new List<JsonObject>();
        foreach (var task in candidates)
        {
            var completed = TaskRow.Completed(task);
            if (query.Scope.Kind == TaskScopeKind.Completed) { if (!completed) continue; }
            else if (!includeCompleted && completed && !(filter?.HasQuerySections == true && filter.IncludesCompletion)) continue;
            if (query.FocusProjects is { } focus && !focus.Contains(task.StrOr("project_id"))) continue;
            if (query.Priority > 0 && TaskRow.Priority(task) != query.Priority) continue;
            if (query.Text.Length > 0 && !ContainsText(TaskRow.Title(task) + " " + task.StrOr("description"), query.Text)) continue;
            if (filter is not null)
            {
                bool ok;
                if (filter.Kind == FilterRule.RuleKind.Sections)
                    ok = filter.Children.Any(r => (includeCompleted || r.IncludesCompletion || !completed) && r.Matches(task, query.Today, source.UserId, labelRefs, query.TimeZone, projectRefs, sectionRefs, r.NameBindings(projectRefs, sectionRefs, labelRefs, peopleRefs), query.Now, context.DatePreferences, context.DatePreferences is null, peopleRefs, null, context.Assignments, parents));
                else ok = filter.Matches(task, query.Today, source.UserId, labelRefs, query.TimeZone, projectRefs, sectionRefs, bindings, query.Now, context.DatePreferences, context.DatePreferences is null, peopleRefs, null, context.Assignments, parents);
                if (!ok) continue;
            }
            switch (query.Scope.Kind)
            {
                case TaskScopeKind.Inbox: if (task.StrOr("project_id").Length != 0) continue; break;
                case TaskScopeKind.Today: { var d = CivilDay.PlannedDay(task, query.TimeZone); if (d.Length == 0 || string.CompareOrdinal(d, query.Today) > 0) continue; break; }
                case TaskScopeKind.Upcoming: { var d = CivilDay.PlannedDay(task, query.TimeZone); if (query.SelectedDay is { } sel ? d != sel : d.Length == 0) continue; break; }
                case TaskScopeKind.Project: if (task.StrOr("project_id") != query.Scope.Id) continue; break;
                case TaskScopeKind.Label: if (!HasLabel(task, query)) continue; break;
            }
            matched.Add(task);
        }
        return Sort(matched, query.Sort);
    }

    static bool HasLabel(JsonObject task, ListQuery query)
    {
        var labels = task.Strings("labels");
        return labels.Contains(query.Scope.Id) || labels.Contains(query.LabelName);
    }

    /// <summary>Case-insensitive substring search in the viewer's invariant culture (Swift <c>localizedCaseInsensitiveContains</c>).</summary>
    public static bool ContainsText(string haystack, string needle) => needle.Length == 0 || CultureInfo.InvariantCulture.CompareInfo.IndexOf(haystack, needle, CompareOptions.IgnoreCase) >= 0;

    /// <summary>Case and diacritic-insensitive search (Swift <c>localizedStandardContains</c>).</summary>
    public static bool StandardContains(string haystack, string needle) => needle.Length == 0 || CultureInfo.InvariantCulture.CompareInfo.IndexOf(haystack, needle, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType) >= 0;

    /// <summary>Natural, case and diacritic-insensitive title order (Swift <c>localizedStandardCompare</c>).</summary>
    public static int StandardCompare(string a, string b)
        => CultureInfo.InvariantCulture.CompareInfo.Compare(a, b, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType | CompareOptions.NumericOrdering);

    static List<JsonObject> Sort(List<JsonObject> rows, string sort)
    {
        static string Day(string v) => v.Length == 0 ? "9999" : v;
        switch (sort)
        {
            case "priority": return rows.Select((r, i) => (r, i)).OrderBy(x => TaskRow.Priority(x.r)).ThenBy(x => x.i).Select(x => x.r).ToList();
            case "title": return rows.OrderBy(r => TaskRow.Title(r), Comparer<string>.Create(StandardCompare)).ToList();
            case "date": return rows.OrderBy(r => Day(r.StrOr("due_date")), StringComparer.Ordinal).ToList();
            case "deadline": return rows.OrderBy(r => Day(r.StrOr("deadline_date")), StringComparer.Ordinal).ToList();
            case "duration": return rows.OrderBy(r => TaskRow.Duration(r) ?? int.MaxValue).ToList();
            default: return rows;
        }
    }

    /// <summary>The app's default order: priority bands (P1 first), inside each band the manual order <paramref name="ids"/>, then source position.</summary>
    public static List<JsonObject> Arranged(IReadOnlyList<JsonObject> tasks, IReadOnlyList<string> ids)
    {
        var ranks = new Dictionary<string, int>();
        for (int i = 0; i < ids.Count; i++) ranks.TryAdd(ids[i], i);
        return tasks.Select((t, p) => (t, pri: TaskRow.Priority(t), rank: ranks.TryGetValue(t.Id(), out var r) ? r : ids.Count + p, p))
            .OrderBy(x => x.pri).ThenBy(x => x.rank).ThenBy(x => x.p).Select(x => x.t).ToList();
    }

    /// <summary>Applies the manual order stored under <paramref name="key"/> when the sort is manual or priority, otherwise keeps the order.</summary>
    public static List<JsonObject> Ordered(IReadOnlyList<JsonObject> tasks, string key, string sort, IEnumerable<JsonObject> viewOrders)
        => SortOptions.IsManual(sort) ? Arranged(tasks, viewOrders.FirstOrDefault(r => r.Id() == key)?.Strings("ids") ?? []) : tasks.ToList();

    // ---- Today -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Today: Overdue, today's tasks, then "This Evening". <paramref name="eveningIds"/> is the ordered evening list for today
    /// (hook, from <c>planning:evening:&lt;today&gt;</c>); evening tasks leave Overdue and Today without changing dates.
    /// </summary>
    public static List<ListSection> Today(ListSource source, ListQuery query, IReadOnlyList<string>? eveningIds = null)
    {
        var q = Clone(query, TaskScope.Today);
        var read = new TaskDayGroups(Matching(source, q), q.Today, q.TimeZone);
        var todayRows = read.RowsByDay.TryGetValue(q.Today, out var l) ? l : new List<JsonObject>();
        var evening = EveningPartition(read.Overdue.Concat(todayRows), eveningIds ?? [], q.Today, q.TimeZone);
        var ids = evening.Select(t => t.Id()).ToHashSet();
        var overdueKey = "overdue:" + TaskScope.Today.PreferenceKey;
        return
        [
            new("Overdue", "Overdue", Ordered(read.Overdue.Where(t => !ids.Contains(t.Id())).ToList(), overdueKey, q.Sort, source.ViewOrders)),
            new(q.Today, q.Today, Ordered(todayRows.Where(t => !ids.Contains(t.Id())).ToList(), q.Today, q.Sort, source.ViewOrders)),
            new(EveningKey, "This Evening", evening),
        ];
    }

    /// <summary>Placement key of the This Evening section.</summary>
    public const string EveningKey = "planning:evening";

    /// <summary>Rows that are in the evening list, open top-level tasks planned today or earlier, in list order.</summary>
    public static List<JsonObject> EveningPartition(IEnumerable<JsonObject> rows, IReadOnlyList<string> eveningIds, string today, string timeZone)
    {
        if (eveningIds.Count == 0) return [];
        var rank = new Dictionary<string, int>();
        for (int i = 0; i < eveningIds.Count; i++) rank.TryAdd(eveningIds[i], i);
        return rows.Where(r => rank.ContainsKey(r.Id()) && r.Id().Length > 0 && ViewRows.MayComplete(r) && !TaskRow.Completed(r) && r.StrOr("parent_id").Length == 0
                && CivilDay.PlannedDay(r, timeZone) is { Length: > 0 } d && string.CompareOrdinal(d, today) <= 0)
            .OrderBy(r => rank[r.Id()]).ToList();
    }

    // ---- Upcoming ----------------------------------------------------------------------------------------------

    /// <summary>Upcoming: an Overdue group and one group per day for the next 14 days plus any later day holding work.</summary>
    public static List<ListSection> Upcoming(ListSource source, ListQuery query, DateOnly today, int horizonDays = 14)
    {
        var q = Clone(query, TaskScope.Upcoming);
        var read = new TaskDayGroups(Matching(source, q), q.Today, q.TimeZone);
        var key = TaskScope.Upcoming.PreferenceKey;
        var result = new List<ListSection> { new("Overdue", "Overdue", Ordered(read.Overdue, "overdue:" + key, q.Sort, source.ViewOrders)) };
        foreach (var day in read.UpcomingDays(TaskDayGroups.Horizon(today, horizonDays)))
            result.Add(new ListSection(day, day, Ordered(read.RowsByDay.TryGetValue(day, out var l) ? l : new List<JsonObject>(), day, q.Sort, source.ViewOrders)));
        return result;
    }

    // ---- Inbox, All, Completed, Label, Assigned ---------------------------------------------------------------

    /// <summary>One flat group keyed <c>scope:&lt;preferenceKey&gt;</c> with child rows nested under visible parents.</summary>
    public static List<ListSection> Flat(ListSource source, ListQuery query)
    {
        var rows = Matching(source, query);
        var key = query.Scope.ScopeOrderKey;
        return [new ListSection("all", "", Ordered(NestingRoots(rows), key, query.Sort, source.ViewOrders), rows)];
    }

    /// <summary>Inbox, excluding Someday-listed tasks.</summary>
    public static List<JsonObject> Inbox(ListSource source, ListQuery query) => Matching(source, Clone(query, TaskScope.Inbox));
    /// <summary>All tasks outside archived projects.</summary>
    public static List<JsonObject> AllTasks(ListSource source, ListQuery query) => Matching(source, Clone(query, TaskScope.All));
    /// <summary>Completed tasks, as sorted by the query.</summary>
    public static List<JsonObject> CompletedTasks(ListSource source, ListQuery query) => Matching(source, Clone(query, TaskScope.Completed));

    /// <summary>
    /// Completed tasks grouped by completion day in <c>query.TimeZone</c>, newest day first, newest first inside a day.
    /// Tasks without a readable completed_at form a final "Earlier" group. (Windows presentation; the Mac list is flat.)
    /// </summary>
    public static List<ListSection> CompletedByDay(ListSource source, ListQuery query)
    {
        var zone = CivilDay.Zone(query.TimeZone) ?? TimeZoneInfo.Utc;
        var rows = CompletedTasks(source, query).Select((t, i) => (t, i, at: Wire.ParseInstant(t.Str("completed_at")))).ToList();
        var groups = rows.Where(x => x.at is not null).GroupBy(x => CivilDay.DayKey(x.at!.Value, zone))
            .OrderByDescending(g => g.Key, StringComparer.Ordinal)
            .Select(g => new ListSection("completed:" + g.Key, g.Key, g.OrderByDescending(x => x.at).ThenBy(x => x.i).Select(x => x.t).ToList())).ToList();
        var undated = rows.Where(x => x.at is null).Select(x => x.t).ToList();
        if (undated.Count > 0) groups.Add(new ListSection("completed:none", "Earlier", undated));
        return groups;
    }

    /// <summary>Open or completed tasks assigned to the account, filtered like the other lists (no scope, saved filter or sort).</summary>
    public static List<JsonObject> AssignedToMe(ListSource source, ListQuery query)
    {
        var archived = source.Archived; var me = source.UserId.ToLowerInvariant();
        return source.Tasks.Where(t => !archived.Contains(t.StrOr("project_id")) && t.StrOr("assigned_to").ToLowerInvariant() == me)
            .Where(t => (query.IncludeCompleted || !TaskRow.Completed(t)) && (query.Priority == 0 || TaskRow.Priority(t) == query.Priority)
                && (query.Text.Length == 0 || StandardContains(TaskRow.Title(t) + " " + t.StrOr("description"), query.Text))).ToList();
    }

    /// <summary>Label list: one flat group for the label.</summary>
    public static List<ListSection> Label(ListSource source, ListQuery query, string labelId)
    {
        var q = Clone(query, TaskScope.Label(labelId));
        if (q.LabelName.Length == 0) q.LabelName = source.Labels.FirstOrDefault(l => l.Id() == labelId) is { } row ? TaskRow.Name(row) : "";
        return Flat(source, q);
    }

    /// <summary>Saved-filter list: grouped by the view's grouping (query sections keep their own groups).</summary>
    public static List<ListSection> SavedFilter(ListSource source, ListQuery query, string viewId, string grouping)
    {
        var scope = TaskScope.Saved(viewId);
        var q = Clone(query, scope);
        var rows = Matching(source, q);
        var view = source.SavedViews.FirstOrDefault(v => v.Id() == viewId);
        FilterRule? rule = null;
        if (view is not null) { try { rule = FilterRule.FromDocument(view["query_ast"]); } catch (Exception e) when (e is FilterFailure or FormatException) { } }
        var include = q.IncludeCompleted || view?.Bool("include_completed") == true;
        var groups = TaskGrouping.QueryGroups(rows, rule, grouping, source.FilterContext(), q.Today, q.TimeZone, include, q.Now);
        return groups.Select(g => { var key = "scope:" + scope.PreferenceKey + ":group:" + g.Id; return new ListSection(g.Id, g.Name, Ordered(g.Tasks, key, q.Sort, source.ViewOrders)); }).ToList();
    }

    // ---- Project -----------------------------------------------------------------------------------------------

    /// <summary>
    /// A project: the unsectioned tasks first (title "Tasks", or empty when there are no sections), then each section in order.
    /// Headings stay in their section's rows; child rows nest under their parent, so <c>Counted</c> keeps every row.
    /// </summary>
    public static List<ListSection> Project(ListSource source, ListQuery query, string projectId)
    {
        var q = Clone(query, TaskScope.Project(projectId));
        var rows = Matching(source, q);
        var sections = OrganizationOrder.Sorted(source.Sections.Where(s => s.StrOr("project_id") == projectId));
        var bySection = new Dictionary<string, List<JsonObject>>();
        foreach (var t in rows) { var k = t.StrOr("section_id"); if (!bySection.TryGetValue(k, out var l)) bySection[k] = l = new(); l.Add(t); }
        List<JsonObject> In(string id) => bySection.TryGetValue(id, out var l) ? l : new();
        var result = new List<ListSection>();
        var looseKey = TaskScope.GroupOrderKey(projectId, null);
        result.Add(new ListSection("none", "Tasks", Ordered(NestingRoots(In("")), looseKey, q.Sort, source.ViewOrders), In("")));
        foreach (var s in sections)
        {
            var key = TaskScope.GroupOrderKey(projectId, s.Id());
            result.Add(new ListSection(s.Id(), TaskRow.Name(s), Ordered(NestingRoots(In(s.Id())), key, q.Sort, source.ViewOrders), In(s.Id())));
        }
        return result;
    }

    /// <summary>Rows that are not nested under a parent present in the same list.</summary>
    public static List<JsonObject> NestingRoots(IReadOnlyList<JsonObject> rows)
    {
        var ids = rows.Select(r => r.Id()).ToHashSet();
        return rows.Where(r => { var p = r.StrOr("parent_id"); return p.Length == 0 || !ids.Contains(p); }).ToList();
    }

    // ---- Sidebar counts ----------------------------------------------------------------------------------------

    /// <summary>Sidebar badges.</summary>
    public sealed record SidebarCounts(int Inbox, int TodayTotal, int TodayOverdue, int Total, IReadOnlyDictionary<string, int> Projects, IReadOnlyDictionary<string, int> Labels, int Assigned)
    {
        /// <summary>Today's open tasks that are not overdue.</summary>
        public int TodayRemaining => TodayTotal - TodayOverdue;
        /// <summary>Open tasks in a project (0 when none).</summary>
        public int Project(string id) => Projects.TryGetValue(id, out var n) ? n : 0;
        /// <summary>Open tasks with a label (0 when none).</summary>
        public int Label(string id) => Labels.TryGetValue(id, out var n) ? n : 0;
    }

    /// <summary>
    /// Counts for the sidebar: Inbox (open, unfiled, not Someday), Today (open total and the part planned before today),
    /// open tasks per project and per label (id and legacy name aliases count a task once), and assigned-to-me.
    /// Archived projects are excluded from project and label counts.
    /// </summary>
    public static SidebarCounts Sidebar(ListSource source, ListQuery query)
    {
        var archived = source.Archived; var pool = source.PoolOf();
        var work = pool.Work.Where(t => !archived.Contains(t.StrOr("project_id"))).ToList();
        var someday = SomedayListed(source.ViewOrders, source.UserId);
        var inbox = pool.Work.Count(t => ViewRows.MayComplete(t) && !TaskRow.Completed(t) && t.StrOr("project_id").Length == 0 && !HidesSomeday(t, someday));
        var today = Matching(source, Clone(query, TaskScope.Today)).Where(t => ViewRows.MayComplete(t) && !TaskRow.Completed(t)).ToList();
        var overdue = today.Count(t => string.CompareOrdinal(CivilDay.PlannedDay(t, query.TimeZone), query.Today) < 0);
        var aliases = new Dictionary<string, HashSet<string>>();
        foreach (var label in source.Labels)
        {
            if (!aliases.TryGetValue(label.Id(), out var a)) aliases[label.Id()] = a = new(); a.Add(label.Id());
            if (!aliases.TryGetValue(TaskRow.Name(label), out var b)) aliases[TaskRow.Name(label)] = b = new(); b.Add(label.Id());
        }
        int total = 0; var projects = new Dictionary<string, int>(); var labels = new Dictionary<string, int>();
        foreach (var t in work.Where(t => ViewRows.MayComplete(t) && !TaskRow.Completed(t)))
        {
            total++;
            var p = t.StrOr("project_id"); projects[p] = projects.GetValueOrDefault(p) + 1;
            var matched = new HashSet<string>();
            foreach (var token in t.Strings("labels")) if (aliases.TryGetValue(token, out var targets)) matched.UnionWith(targets);
            foreach (var id in matched) labels[id] = labels.GetValueOrDefault(id) + 1;
        }
        var assigned = AssignedToMe(source, new ListQuery { Today = query.Today, TimeZone = query.TimeZone }).Count(t => ViewRows.MayComplete(t) && !TaskRow.Completed(t));
        return new SidebarCounts(inbox, today.Count, overdue, total, projects, labels, assigned);
    }

    static ListQuery Clone(ListQuery q, TaskScope scope) => new()
    {
        Scope = scope, Text = q.Text, IncludeCompleted = q.IncludeCompleted, Priority = q.Priority, Sort = SortOptions.IsManual(q.Sort) ? "manual" : q.Sort, Today = q.Today, TimeZone = q.TimeZone,
        SelectedDay = q.SelectedDay, LabelName = q.LabelName, Now = q.Now, FocusProjects = q.FocusProjects, ShowBlocked = q.ShowBlocked,
    };
}
