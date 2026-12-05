using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>Which part of the workspace a template captures.</summary>
public enum ProjectTemplateKind { Project, Section, Task }

/// <summary>
/// Seams for logic owned by other modules: the repeat-rule validator and summariser (Swift <c>Recurrence.valid</c>/<c>summary</c>).
/// The defaults accept any pattern object and summarise it as "Repeats".
/// </summary>
public sealed record ProjectTemplateHooks(Func<JsonObject, bool>? RecurrenceValid = null, Func<JsonObject, string>? RecurrenceSummary = null)
{
    internal bool Valid(JsonObject pattern) => RecurrenceValid?.Invoke(pattern) ?? true;
    internal string Summary(JsonObject pattern) => RecurrenceSummary?.Invoke(pattern) ?? "Repeats";
}

/// <summary>
/// A private, versioned, reusable workflow definition stored in <c>project_templates.document</c> (Swift <c>WorkflowTemplate</c>).
/// Source ids are internal references only: every use creates new records. Construction validates the whole document; a document this
/// version cannot read is refused rather than altered.
/// </summary>
public sealed class ProjectTemplate
{
    /// <summary>The server table.</summary>
    public const string Table = "project_templates";

    static readonly HashSet<string> TaskFields = ["is_heading", "id", "title", "description", "priority", "project_id", "section_id", "duration_minutes", "labels", "subtasks", "is_recurring", "recurrence_pattern", "due_time", "time_zone", "planned_offset", "deadline_offset", "repeat_start_offset", "repeat_end_offset"];
    static readonly HashSet<string> ProjectKeys = ["id", "name", "description", "color", "parent_id", "order_index"];
    static readonly HashSet<string> SectionKeys = ["id", "name", "project_id", "order_index"];
    static readonly HashSet<string> RootKeys = ["version", "capabilities", "kind", "projects", "sections", "tasks"];
    static readonly Regex Clock = new(@"^(?:[01][0-9]|2[0-3]):[0-5][0-9](?::[0-5][0-9](?:\.[0-9]+)?)?$", RegexOptions.CultureInvariant);

    /// <summary>The validated document (not a copy).</summary>
    public JsonObject Document { get; }
    /// <summary>Which scope the template captures.</summary>
    public ProjectTemplateKind Kind { get; }
    /// <summary>True for a version 2 document, which carries heading rows.</summary>
    public bool RequiresHeadingSupport => SharedWire.Integer(Document["version"]) == 2;
    /// <summary>Project rows.</summary>
    public IReadOnlyList<JsonObject> Projects => Rows("projects");
    /// <summary>Section rows.</summary>
    public IReadOnlyList<JsonObject> Sections => Rows("sections");
    /// <summary>Top-level task rows (each with nested <c>subtasks</c>).</summary>
    public IReadOnlyList<JsonObject> Tasks => Rows("tasks");

    IReadOnlyList<JsonObject> Rows(string key) => Document.Arr(key)?.OfType<JsonObject>().ToList() ?? [];

    /// <summary>Failure raised for an unreadable template.</summary>
    static FeatureFailure Fail(string message) => new(message);

    /// <summary>Validates <paramref name="document"/> (at most 1000 projects, 5000 sections, 5000 top-level tasks, 2 MB, 10 subtask levels).</summary>
    public ProjectTemplate(JsonNode? document, ProjectTemplateHooks? hooks = null, CancellationToken ct = default)
    {
        hooks ??= new ProjectTemplateHooks();
        ct.ThrowIfCancellationRequested();
        var root = document as JsonObject ?? new JsonObject();
        var version = SharedWire.Integer(root["version"]);
        var headingFormat = version == 2 && root["capabilities"] is JsonArray caps && caps.Count == 1 && caps[0] is JsonValue cv && cv.TryGetValue<string>(out var c0) && c0 == "task_headings";
        var kind = root.StrOr("kind") switch { "project" => (ProjectTemplateKind?)ProjectTemplateKind.Project, "section" => ProjectTemplateKind.Section, "task" => ProjectTemplateKind.Task, _ => null };
        if (!(version == 1 && !root.ContainsKey("capabilities") || headingFormat) || kind is null || !root.Select(p => p.Key).All(RootKeys.Contains)
            || !new[] { "projects", "sections", "tasks" }.All(k => root[k] is JsonArray)) throw Fail("This template needs a newer version of Taskfold.");
        Document = root; Kind = kind.Value;
        if (Projects.Count > 1000 || Sections.Count > 5000 || Tasks.Count > 5000 || Encoding.UTF8.GetByteCount(root.ToJsonString()) > 2_000_000) throw Fail("This template is too large.");
        ct.ThrowIfCancellationRequested();
        static bool Unique(IReadOnlyList<JsonObject> rows) => rows.All(r => r.StrOr("id").Length > 0) && rows.Select(r => r.StrOr("id")).Distinct().Count() == rows.Count;
        if (!Unique(Projects) || !Unique(Sections) || !Unique(Tasks)) throw Fail("The template has missing or duplicate references.");
        var projectIds = Projects.Select(p => p.StrOr("id")).ToHashSet();
        var sectionRows = new Dictionary<string, JsonObject>();
        foreach (var s in Sections) sectionRows.TryAdd(s.StrOr("id"), s);
        if (!Projects.All(p => p.Select(x => x.Key).All(ProjectKeys.Contains) && (p.StrOr("parent_id").Length == 0 || projectIds.Contains(p.StrOr("parent_id"))))
            || !Sections.All(s => s.Select(x => x.Key).All(SectionKeys.Contains) && projectIds.Contains(s.StrOr("project_id"))))
            throw Fail("The template contains an unavailable project or section.");
        foreach (var row in Projects.Concat(Sections))
        {
            ct.ThrowIfCancellationRequested();
            if (row.ContainsKey("order_index") && FeatureSupport.StrictInteger(row["order_index"], 0, 2147483647) is null) throw Fail("A template order is invalid.");
            if (row.StrOr("name").Trim().Length == 0) throw Fail("A template project or section needs a name.");
            foreach (var f in new[] { "id", "name", "description", "color", "parent_id", "project_id" })
                if (row.ContainsKey(f) && row[f] is not null && !IsString(row[f])) throw Fail("A template organization field is invalid.");
        }
        var roots = Projects.Count(p => p.StrOr("parent_id").Length == 0);
        if (!(Kind != ProjectTemplateKind.Project || roots == 1) || !(Kind != ProjectTemplateKind.Section || Projects.Count == 1 && Sections.Count == 1)
            || !(Kind != ProjectTemplateKind.Task || Tasks.Count == 1 && Projects.Count <= 1 && Sections.Count == 0)) throw Fail("The template structure is incomplete.");
        var byId = Projects.ToDictionary(p => p.StrOr("id"));
        foreach (var project in Projects)
        {
            ct.ThrowIfCancellationRequested();
            var cursor = project.StrOr("id"); var seen = new HashSet<string>();
            while (byId.TryGetValue(cursor, out var row))
            {
                if (!seen.Add(cursor) || seen.Count > ProjectOrganization.MaximumDepth) throw Fail("The template project hierarchy is invalid.");
                cursor = row.StrOr("parent_id");
            }
        }
        void CheckTask(JsonObject task, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (task.ContainsKey("is_heading") && !(headingFormat && task["is_heading"] is JsonValue hv && hv.TryGetValue<bool>(out _))) throw Fail("This template task type needs a supported heading format.");
            var title = task.StrOr("title");
            if (depth > 10 || !task.Select(x => x.Key).All(TaskFields.Contains) || title.Trim().Length == 0 || new StringInfo(title).LengthInTextElements > 10000
                || !(task.StrOr("project_id").Length == 0 || projectIds.Contains(task.StrOr("project_id")))) throw Fail("The template contains an invalid task.");
            if (task.StrOr("section_id").Length > 0 && !(sectionRows.TryGetValue(task.StrOr("section_id"), out var sec) && sec.StrOr("project_id") == task.StrOr("project_id"))) throw Fail("A template section belongs to another project.");
            if (task.ContainsKey("priority") && FeatureSupport.StrictInteger(task["priority"], 1, 4) is null) throw Fail("A template priority is invalid.");
            if (task.ContainsKey("duration_minutes") && task["duration_minutes"] is not null && FeatureSupport.StrictInteger(task["duration_minutes"], 1, 10080) is null) throw Fail("A template estimate is invalid.");
            foreach (var f in new[] { "title", "description", "due_time", "time_zone" })
                if (task.ContainsKey(f) && task[f] is not null && !IsString(task[f])) throw Fail("A template text field is invalid.");
            foreach (var f in new[] { "planned_offset", "deadline_offset", "repeat_start_offset", "repeat_end_offset" })
                if (task.ContainsKey(f) && FeatureSupport.StrictInteger(task[f], -365000, 365000) is null) throw Fail("A template date offset is invalid.");
            if (task["labels"] is not JsonArray labels || !labels.All(l => l is JsonObject o && o.StrOr("name").Length > 0) || task["subtasks"] is not JsonArray subs) throw Fail("The template task details are invalid.");
            if (task.ContainsKey("is_recurring") && !(task["is_recurring"] is JsonValue rv && rv.TryGetValue<bool>(out _))) throw Fail("A template repeat value is invalid.");
            var zone = task.StrOr("time_zone");
            if (zone.Length > 0 && !KnownZone(zone)) throw Fail("A template time zone is unknown.");
            var clock = task.StrOr("due_time");
            if (clock.Length > 0 && !Clock.IsMatch(clock)) throw Fail("A template time is invalid.");
            if (task.Bool("is_recurring") && !hooks.Valid(task.Obj("recurrence_pattern") ?? new JsonObject())) throw Fail("The template repeat rule is unsupported.");
            foreach (var child in subs) CheckTask(child as JsonObject ?? new JsonObject(), depth + 1);
        }
        foreach (var t in Tasks) CheckTask(t, 0);
    }

    static bool IsString(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out _);

    static bool KnownZone(string id)
    {
        try { TimeZoneInfo.FindSystemTimeZoneById(id); return true; } catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { return false; }
    }

    /// <summary>The task classification of a row: null/false is a task, true a heading, anything else unsupported.</summary>
    public static string KindOf(JsonObject row) => row["is_heading"] switch
    {
        null => "task", JsonValue v when v.TryGetValue<bool>(out var b) => b ? "heading" : "task", _ => "unsupported",
    };

    static string Group(JsonObject task) => "group:" + task.StrOr("project_id") + ":" + (task.StrOr("section_id").Length == 0 ? "none" : task.StrOr("section_id"));

    /// <summary>Sorts rows by <c>order_index</c> then id (ordinal).</summary>
    public static List<JsonObject> Sorted(IEnumerable<JsonObject> rows)
        => rows.OrderBy(r => r.Int("order_index")).ThenBy(r => r.StrOr("id"), StringComparer.Ordinal).ToList();

    // ---- capture ("Save as Template")

    /// <summary>Rows chosen by a capture, before they are cleaned.</summary>
    public sealed record CaptureSources(IReadOnlyList<JsonObject> Projects, IReadOnlyList<JsonObject> Sections, IReadOnlyList<JsonObject> Tasks, IReadOnlyList<JsonObject> ViewOrders);

    /// <summary>Selects the source rows for a project (with its subprojects), a section or a single task.</summary>
    public static CaptureSources SelectSources(ProjectTemplateKind kind, string id, Snapshot snapshot)
    {
        var allProjects = snapshot.Rows("projects"); var allTasks = snapshot.Rows("tasks"); var allSections = snapshot.Rows("sections");
        List<JsonObject> projects, sections, tasks;
        switch (kind)
        {
            case ProjectTemplateKind.Project:
                if (!allProjects.Any(p => p.Id() == id)) throw Fail("This project is no longer available.");
                var ids = ProjectOrganization.Descendants(id, allProjects);
                var chosen = allProjects.Where(p => ids.Contains(p.Id())).ToList();
                projects = ProjectHierarchy.Outline(chosen).Select(i => i.Project).Concat(ProjectHierarchy.Outline(chosen, archived: true).Select(i => i.Project)).ToList();
                sections = allSections.Where(s => ids.Contains(s.StrOr("project_id"))).ToList(); tasks = allTasks.Where(t => ids.Contains(t.StrOr("project_id"))).ToList();
                break;
            case ProjectTemplateKind.Section:
                var section = allSections.FirstOrDefault(s => s.Id() == id);
                var project = section is null ? null : allProjects.FirstOrDefault(p => p.Id() == section.StrOr("project_id"));
                if (section is null || project is null) throw Fail("This section is no longer available.");
                projects = [project]; sections = [section]; tasks = allTasks.Where(t => t.StrOr("section_id") == id).ToList();
                break;
            default:
                var task = allTasks.FirstOrDefault(t => t.Id() == id) ?? throw Fail("This task is no longer available.");
                projects = allProjects.Where(p => p.Id() == task.StrOr("project_id")).ToList(); sections = []; tasks = [task];
                break;
        }
        foreach (var rows in new[] { projects, sections, tasks })
            if (rows.Select(r => r.Id()).Distinct().Count() != rows.Count) throw Fail("This workflow has ambiguous references. Review the source before saving a template.");
        var groups = tasks.Select(Group).ToHashSet();
        return new CaptureSources(projects, sections, tasks, snapshot.Rows("view_orders").Where(v => groups.Contains(v.Id())).ToList());
    }

    /// <summary>
    /// Builds a template from live rows. Dates become day offsets from the earliest planned day (else earliest deadline, else <paramref name="now"/>'s day),
    /// labels become <c>{name, color}</c>, tasks keep their saved manual order, source ids stay as internal references.
    /// Child task rows (<c>parent_id</c>) are nested under their parent as <c>subtasks</c> when <paramref name="nestChildRows"/>.
    /// </summary>
    public static ProjectTemplate Capture(ProjectTemplateKind kind, string id, Snapshot snapshot, DateTimeOffset now, bool nestChildRows = true, ProjectTemplateHooks? hooks = null)
    {
        var sources = SelectSources(kind, id, snapshot);
        var selected = nestChildRows ? NestChildren(sources.Tasks, snapshot.Rows("tasks")) : sources.Tasks.ToList();
        var labels = snapshot.Rows("labels");
        var anchor = selected.Select(t => Wire.ParseDay(t.Str("due_date"))).Where(d => d is not null).Select(d => d!.Value).DefaultIfEmpty().Min();
        if (!selected.Any(t => Wire.ParseDay(t.Str("due_date")) is not null))
        {
            var deadlines = selected.Select(t => Wire.ParseDay(t.Str("deadline_date"))).Where(d => d is not null).Select(d => d!.Value).ToList();
            anchor = deadlines.Count > 0 ? deadlines.Min() : DateOnly.FromDateTime(now.UtcDateTime);
        }
        JsonNode? Offset(string? day) => Wire.ParseDay(day) is { } d ? d.DayNumber - anchor.DayNumber : null;
        JsonObject Clean(JsonObject task, int depth)
        {
            if (depth > 10) throw Fail("This task has too many subtask levels for a template.");
            if (KindOf(task) == "unsupported") throw Fail("This task type cannot be copied into a template yet. Its source is unchanged.");
            var fields = new JsonObject();
            foreach (var (k, v) in task) if (TaskFields.Contains(k)) fields[k] = v?.DeepClone();
            if (KindOf(task) != "heading") fields.Remove("is_heading");
            var seen = new HashSet<string>(); var outLabels = new JsonArray();
            foreach (var value in task.Arr("labels") ?? [])
            {
                var text = value is JsonValue lv && lv.TryGetValue<string>(out var s) ? s : "";
                var label = labels.FirstOrDefault(l => l.Id() == text || l.StrOr("name") == text);
                if (label is null || !seen.Add(label.Id())) continue;
                outLabels.Add(new JsonObject { ["name"] = label.StrOr("name"), ["color"] = label.StrOr("color").Length == 0 ? "#e31e4b" : label.StrOr("color") });
            }
            fields["labels"] = outLabels;
            fields["subtasks"] = new JsonArray((task.Arr("subtasks") ?? []).Select(c => (JsonNode?)Clean(c as JsonObject ?? new JsonObject(), depth + 1)).ToArray());
            void Put(string key, JsonNode? value) { if (value is null) fields.Remove(key); else fields[key] = value; }
            Put("planned_offset", Offset(task.Str("due_date"))); Put("deadline_offset", Offset(task.Str("deadline_date")));
            var pattern = task.Obj("recurrence_pattern")?.Clone() ?? new JsonObject();
            Put("repeat_start_offset", Offset(pattern.Str("startDate")));
            Put("repeat_end_offset", Offset(pattern.Str("endDate") ?? task.Str("recurrence_end_date")));
            pattern.Remove("startDate"); pattern.Remove("endDate");
            if (task.Bool("is_recurring")) fields["recurrence_pattern"] = pattern;
            if (kind == ProjectTemplateKind.Task) fields["section_id"] = null;
            return fields;
        }
        var ordered = selected.GroupBy(Group).OrderBy(g => g.Key, StringComparer.Ordinal).SelectMany(g =>
        {
            var ids = sources.ViewOrders.FirstOrDefault(v => v.Id() == g.Key)?.Arr("ids")?.Select(n => (n as JsonValue)?.TryGetValue<string>(out var x) == true ? x : "").ToList() ?? [];
            return ManualOrder(g.ToList(), ids);
        }).ToList();
        var projectIds = sources.Projects.Select(p => p.Id()).ToHashSet();
        var projectRows = sources.Projects.Select(row =>
        {
            var f = new JsonObject();
            foreach (var (k, v) in row) if (k is "id" or "name" or "description" or "color" or "parent_id" or "order_index") f[k] = v?.DeepClone();
            if (!projectIds.Contains(row.StrOr("parent_id"))) f["parent_id"] = null;
            return (JsonNode?)f;
        });
        var cleaned = ordered.Select(t => Clean(t, 0)).ToList();
        var headings = ContainsHeadings(cleaned);
        var definition = new JsonObject
        {
            ["version"] = headings ? 2 : 1, ["kind"] = kind.ToString().ToLowerInvariant(), ["projects"] = new JsonArray(projectRows.ToArray()),
            ["sections"] = new JsonArray(sources.Sections.Select(s =>
            {
                var f = new JsonObject();
                foreach (var (k, v) in s) if (k is "id" or "name" or "project_id" or "order_index") f[k] = v?.DeepClone();
                return (JsonNode?)f;
            }).ToArray()),
            ["tasks"] = new JsonArray(cleaned.Select(t => (JsonNode?)t).ToArray()),
        };
        if (headings) definition["capabilities"] = new JsonArray("task_headings");
        return new ProjectTemplate(definition, hooks);
    }

    static bool ContainsHeadings(IEnumerable<JsonObject> rows) => rows.Any(r => r.ContainsKey("is_heading") || ContainsHeadings(r.Arr("subtasks")?.OfType<JsonObject>() ?? []));

    static List<JsonObject> ManualOrder(List<JsonObject> tasks, List<string> ids)
    {
        var ranks = new Dictionary<string, int>();
        for (var i = 0; i < ids.Count; i++) ranks.TryAdd(ids[i], i);
        return tasks.Select((t, i) => (t, rank: ranks.TryGetValue(t.Id(), out var r) ? r : ids.Count + i)).OrderBy(x => x.rank).Select(x => x.t).ToList();
    }

    /// <summary>Selected tasks whose parent is not also selected, with their child rows nested under <c>subtasks</c> in sibling order (<c>child_order</c>).</summary>
    public static List<JsonObject> NestChildren(IReadOnlyList<JsonObject> selected, IReadOnlyList<JsonObject> all)
    {
        var kids = all.Where(t => t.StrOr("parent_id").Length > 0).GroupBy(t => t.StrOr("parent_id").ToLowerInvariant()).ToDictionary(g => g.Key, g => g.OrderBy(t => t.Int("child_order")).ThenBy(t => t.Id(), StringComparer.Ordinal).ToList());
        var byId = all.GroupBy(t => t.Id().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First());
        var chosen = selected.Select(t => t.Id().ToLowerInvariant()).ToHashSet();
        bool HasChosenAncestor(JsonObject row)
        {
            var seen = new HashSet<string>(); var cursor = row.StrOr("parent_id").ToLowerInvariant();
            while (cursor.Length > 0 && seen.Add(cursor))
            {
                if (chosen.Contains(cursor)) return true;
                cursor = byId.TryGetValue(cursor, out var p) ? p.StrOr("parent_id").ToLowerInvariant() : "";
            }
            return false;
        }
        JsonObject Nested(JsonObject row, int depth)
        {
            var copy = row.Clone();
            var children = depth < 10 && kids.TryGetValue(row.Id().ToLowerInvariant(), out var k) ? k : [];
            if (children.Count > 0) copy["subtasks"] = new JsonArray(children.Select(c => (JsonNode?)Nested(c, depth + 1)).ToArray());
            copy.Remove("parent_id"); copy.Remove("child_order");
            return copy;
        }
        return selected.Where(r => !HasChosenAncestor(r)).Select(r => Nested(r, 0)).ToList();
    }

    // ---- use ("Create from template")

    /// <summary>
    /// Turns the template into a fresh set of insert-only writes: new ids (deterministic per <paramref name="run"/>, so a retry after a lost reply
    /// repeats the same ids), projects (project templates), sections, labels that do not exist yet (matched by lower-cased name), tasks with
    /// dates shifted from <paramref name="start"/>, child task rows (parent first), and one <c>view_orders</c> row per group (not for a task template).
    /// </summary>
    public List<Mutation> Instantiate(string account, string name, string targetProject = "", DateOnly? start = null, IEnumerable<JsonObject>? labels = null,
        string? run = null, bool nestSubtasks = false, DateTimeOffset? now = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        run ??= Rec.NewId();
        if (account.Length == 0 || (Kind == ProjectTemplateKind.Project && name.Trim().Length == 0) || (Kind == ProjectTemplateKind.Section && targetProject.Length == 0))
            throw Fail("Choose a project name or destination before using this template.");
        string Fresh(string kind, string id) => WorkspaceBackup.StableId("template-run:" + run + ":" + kind, id);
        var changes = new List<Mutation>();
        var labelIds = new Dictionary<string, string>();
        foreach (var l in labels ?? []) labelIds.TryAdd(l.StrOr("name").ToLowerInvariant(), l.Id());
        var projectIds = new Dictionary<string, string>(); var sectionIds = new Dictionary<string, string>();
        foreach (var p in Projects) projectIds[p.StrOr("id")] = Kind == ProjectTemplateKind.Project ? Fresh("project", p.StrOr("id")) : targetProject;
        if (Kind == ProjectTemplateKind.Project)
        {
            var pending = Projects.Select(src =>
            {
                ct.ThrowIfCancellationRequested();
                var row = src.Clone();
                row["id"] = projectIds[src.StrOr("id")]; row["user_id"] = account;
                row["parent_id"] = projectIds.TryGetValue(src.StrOr("parent_id"), out var parent) ? parent : null;
                if (row.StrOr("parent_id").Length == 0) row["name"] = name.Trim();
                row["is_archived"] = false;
                return row;
            }).ToList();
            foreach (var item in ProjectHierarchy.Outline(pending)) changes.Add(new Mutation { Table = "projects", RecordId = item.Project.Id(), Method = Mutation.Post, Fields = item.Project });
        }
        foreach (var section in Sorted(Sections))
        {
            ct.ThrowIfCancellationRequested();
            var id = Fresh("section", section.StrOr("id")); sectionIds[section.StrOr("id")] = id;
            var row = section.Clone();
            row["id"] = id; row["user_id"] = account; row["project_id"] = projectIds.TryGetValue(section.StrOr("project_id"), out var pid) ? pid : targetProject;
            changes.Add(new Mutation { Table = "sections", RecordId = id, Method = Mutation.Post, Fields = row });
        }
        var stamp = now ?? DateTimeOffset.UtcNow;
        string? DayOf(JsonObject row, string field)
            => start is { } s && row.ContainsKey(field) && FeatureSupport.StrictInteger(row[field], -365000, 365000) is { } n
                ? s.AddDays((int)n).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        JsonObject Make(JsonObject source, string path)
        {
            ct.ThrowIfCancellationRequested();
            var row = MultiLineCapture.NewTask(account, projectIds.TryGetValue(source.StrOr("project_id"), out var pr) ? pr : targetProject, stamp);
            row["id"] = Fresh("task", path); row["task_generation"] = Fresh("generation", path);
            foreach (var f in new[] { "is_heading", "title", "description", "priority", "duration_minutes" }) if (source.ContainsKey(f)) row[f] = source[f]?.DeepClone();
            row["section_id"] = sectionIds.TryGetValue(source.StrOr("section_id"), out var sid) ? sid : null;
            row["due_date"] = DayOf(source, "planned_offset"); row["deadline_date"] = DayOf(source, "deadline_offset");
            if (row["due_date"] is not null) { row["due_time"] = source["due_time"]?.DeepClone(); row["time_zone"] = source["time_zone"]?.DeepClone(); }
            if (source.Bool("is_recurring"))
            {
                var pattern = source.Obj("recurrence_pattern")?.Clone() ?? new JsonObject();
                pattern["startDate"] = DayOf(source, "repeat_start_offset"); pattern["endDate"] = DayOf(source, "repeat_end_offset");
                row["is_recurring"] = true; row["recurrence_end_date"] = pattern["endDate"]?.DeepClone(); row["recurrence_pattern"] = pattern;
            }
            var ids = new JsonArray();
            foreach (var value in source.Arr("labels") ?? [])
            {
                ct.ThrowIfCancellationRequested();
                var obj = value as JsonObject ?? new JsonObject();
                var labelName = obj.StrOr("name"); var key = labelName.ToLowerInvariant();
                if (labelIds.TryGetValue(key, out var existing)) { ids.Add(existing); continue; }
                var lid = Fresh("label", key); labelIds[key] = lid;
                changes.Add(new Mutation { Table = "labels", RecordId = lid, Method = Mutation.Post, Fields = new JsonObject { ["id"] = lid, ["user_id"] = account, ["name"] = labelName, ["color"] = obj.StrOr("color").Length > 0 ? obj.StrOr("color") : "#e31e4b" } });
                ids.Add(lid);
            }
            row["labels"] = ids;
            var subs = source.Arr("subtasks") ?? [];
            row["subtasks"] = new JsonArray(subs.Select((c, i) => (JsonNode?)Make(c as JsonObject ?? new JsonObject(), path + ":" + i.ToString(CultureInfo.InvariantCulture))).ToArray());
            return row;
        }
        var taskChanges = new List<Mutation>(); var childChanges = new List<Mutation>();
        foreach (var source in Tasks)
        {
            var row = Make(source, Fresh("source", source.StrOr("id")));
            if (nestSubtasks) { taskChanges.Add(new Mutation { Table = "tasks", RecordId = row.Id(), Method = Mutation.Post, Fields = row }); continue; }
            var rows = FlattenChildren(row);
            taskChanges.Add(new Mutation { Table = "tasks", RecordId = rows[0].Id(), Method = Mutation.Post, Fields = rows[0] });
            childChanges.AddRange(rows.Skip(1).Select(r => new Mutation { Table = "tasks", RecordId = r.Id(), Method = Mutation.Post, Fields = r }));
        }
        var orders = new List<Mutation>();
        if (Kind != ProjectTemplateKind.Task)
            foreach (var g in taskChanges.GroupBy(c => Group(c.Fields)).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                orders.Add(new Mutation { Table = "view_orders", RecordId = g.Key, Method = Mutation.Post, Fields = new JsonObject { ["id"] = g.Key, ["user_id"] = account, ["ids"] = Rec.ArrayOf(g.Select(c => c.RecordId)) } });
            }
        var all = changes.Concat(taskChanges).Concat(childChanges).Concat(orders).ToList();
        foreach (var c in all) c.InsertOnly = true;
        return all;
    }

    /// <summary>A created root whose <c>subtasks</c> hold created nodes becomes the root followed by its descendants as rows with <c>parent_id</c> and <c>child_order</c>, parents first.</summary>
    public static List<JsonObject> FlattenChildren(JsonObject root)
    {
        var result = new List<JsonObject>();
        void Visit(JsonObject row, JsonObject? parent, int order)
        {
            var copy = row.Clone();
            var kids = (copy.Arr("subtasks") ?? []).OfType<JsonObject>().Select(k => k.Clone()).ToList();
            copy.Remove("subtasks");
            if (parent is not null)
            {
                copy["parent_id"] = parent.Id(); copy["child_order"] = order;
                foreach (var f in new[] { "user_id", "project_id", "section_id" }) copy[f] = root[f]?.DeepClone();
            }
            result.Add(copy);
            for (var i = 0; i < kids.Count; i++) Visit(kids[i], copy, i + 1);
        }
        Visit(root, null, 0);
        return result;
    }
}
