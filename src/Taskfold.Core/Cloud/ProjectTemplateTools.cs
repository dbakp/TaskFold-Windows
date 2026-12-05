using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One project in an outline with its depth.</summary>
public sealed record ProjectOutlineItem(JsonObject Project, int Depth)
{
    /// <summary>The project id.</summary>
    public string Id => Project.Id();
}

/// <summary>
/// Project nesting, archive and move rules (the rest of Swift <c>ProjectOrganization</c>; <see cref="ProjectOrganization"/> already holds
/// <c>ArchivedIds</c> and <c>Descendants</c>): the outline, whether a move or archive is allowed, and which parents may be chosen.
/// </summary>
public static class ProjectHierarchy
{
    /// <summary>The projects as an outline (parents before children, siblings by order), either the active or the archived ones.</summary>
    public static List<ProjectOutlineItem> Outline(IReadOnlyList<JsonObject> projects, bool archived = false)
    {
        var sorted = ProjectTemplate.Sorted(projects);
        var hidden = ProjectOrganization.ArchivedIds(projects);
        var visible = sorted.Where(r => hidden.Contains(r.Id()) == archived).ToList();
        var ids = visible.Select(r => r.Id()).ToHashSet();
        var grouped = visible.GroupBy(r => r.StrOr("parent_id")).ToDictionary(g => g.Key, g => g.ToList());
        var result = new List<ProjectOutlineItem>(); var seen = new HashSet<string>();
        void Append(JsonObject row, int depth)
        {
            var pending = new Stack<(JsonObject, int)>();
            pending.Push((row, depth));
            while (pending.Count > 0)
            {
                var (next, level) = pending.Pop();
                if (!seen.Add(next.Id())) continue;
                result.Add(new ProjectOutlineItem(next, level));
                if (grouped.TryGetValue(next.Id(), out var kids))
                    for (var i = kids.Count - 1; i >= 0; i--) pending.Push((kids[i], Math.Min(ProjectOrganization.MaximumDepth, level + 1)));
            }
        }
        foreach (var row in visible.Where(r => !ids.Contains(r.StrOr("parent_id")))) Append(row, 0);
        foreach (var row in visible.Where(r => !seen.Contains(r.Id()))) Append(row, 0);
        return result;
    }

    /// <summary>
    /// Checks a project edit. A project needs a name. When its parent or archive flag changes (or it is new) only the owner may do it, the parent chain
    /// must exist, belong to the same owner, contain no loop, and stay under 20 levels.
    /// </summary>
    public static void Validate(JsonObject project, JsonObject? previous, string account, IReadOnlyList<JsonObject> projects)
    {
        if (project.StrOr("id").Length == 0 || project.StrOr("name").Trim().Length == 0) throw new FeatureFailure("Give the project a name.");
        var changed = previous is null || !Rec.Same(previous["parent_id"], project["parent_id"]) || previous.Bool("is_archived") != project.Bool("is_archived");
        if (!changed) return;
        if (project.StrOr("user_id") != account) throw new FeatureFailure("Only the project owner can move or archive it.");
        var proposed = projects.Where(p => p.Id() != project.Id()).Append(project).ToList();
        var rows = new Dictionary<string, JsonObject>();
        foreach (var p in proposed) rows.TryAdd(p.Id(), p);
        foreach (var id in ProjectOrganization.Descendants(project.Id(), proposed))
        {
            var current = id; var seen = new HashSet<string>(); var depth = 0;
            while (rows.TryGetValue(current, out var row))
            {
                if (!seen.Add(current)) throw new FeatureFailure("A project cannot be placed inside itself or one of its subprojects.");
                var parent = row.StrOr("parent_id");
                if (parent.Length == 0) break;
                if (!rows.TryGetValue(parent, out var next) || next.StrOr("user_id") != project.StrOr("user_id")) throw new FeatureFailure("Choose an available parent project that you own.");
                depth++;
                if (depth >= ProjectOrganization.MaximumDepth) throw new FeatureFailure("Projects can be nested up to 20 levels.");
                current = parent;
            }
        }
    }

    /// <summary>The projects that <paramref name="project"/> may be moved into: owned by <paramref name="account"/>, not inside the project itself, and not deep enough to push its subtree past 20 levels.</summary>
    public static List<ProjectOutlineItem> ParentChoices(JsonObject project, string account, IReadOnlyList<JsonObject> projects)
    {
        if (project.StrOr("id").Length == 0 || project.StrOr("name").Trim().Length == 0 || project.StrOr("user_id") != account) return [];
        var excluded = ProjectOrganization.Descendants(project.Id(), projects);
        var rows = new Dictionary<string, JsonObject>();
        foreach (var p in projects.Where(p => p.Id() != project.Id())) rows.TryAdd(p.Id(), p);
        var longest = 0;
        foreach (var start in excluded)
        {
            var cursor = start; var distance = 0; var seen = new HashSet<string>();
            while (cursor != project.Id() && rows.TryGetValue(cursor, out var row))
            {
                if (!seen.Add(cursor)) return [];
                var parent = row.StrOr("parent_id");
                if (parent.Length == 0) break;
                if (!(parent == project.Id() || rows.TryGetValue(parent, out var pr) && pr.StrOr("user_id") == account)) return [];
                distance++;
                if (distance >= ProjectOrganization.MaximumDepth) return [];
                cursor = parent;
            }
            if (cursor == project.Id()) longest = Math.Max(longest, distance);
        }
        return Outline(projects).Where(item =>
        {
            if (excluded.Contains(item.Id) || item.Project.StrOr("user_id") != account) return false;
            if (item.Id.Length == 0) return longest < ProjectOrganization.MaximumDepth;
            var cursor = item.Id; var depth = 1; var seen = new HashSet<string>();
            while (rows.TryGetValue(cursor, out var row))
            {
                if (cursor == project.Id() || depth + longest >= ProjectOrganization.MaximumDepth || !seen.Add(cursor) || row.StrOr("user_id") != account) return false;
                var parent = row.StrOr("parent_id");
                if (parent.Length == 0) return true;
                cursor = parent; depth++;
            }
            return false;
        }).ToList();
    }

    /// <summary>The archive write: sets <c>is_archived</c> on an owned project (the Mac's <c>archiveProject</c>); null when nothing changes.</summary>
    public static Mutation? SetArchived(JsonObject project, bool archived, string account, IReadOnlyList<JsonObject> projects)
    {
        if (project.StrOr("user_id") != account) throw new FeatureFailure("Only the project owner can archive or restore it.");
        if (project.Bool("is_archived") == archived) return null;
        var next = project.Clone(); next["is_archived"] = archived;
        Validate(next, project, account, projects);
        return new Mutation
        {
            Table = "projects", RecordId = project.Id(), Method = Mutation.Patch, Fields = new JsonObject { ["is_archived"] = archived },
            Baseline = new JsonObject { ["is_archived"] = project["is_archived"]?.DeepClone() },
        };
    }

    /// <summary>The move write: sets <c>parent_id</c> (empty or null for top level) after <see cref="Validate"/>; null when unchanged.</summary>
    public static Mutation? SetParent(JsonObject project, string? parent, string account, IReadOnlyList<JsonObject> projects)
    {
        var target = string.IsNullOrEmpty(parent) ? null : parent;
        var next = project.Clone(); next["parent_id"] = target;
        if ((project.Str("parent_id") ?? "") == (target ?? "")) return null;
        Validate(next, project, account, projects);
        return new Mutation
        {
            Table = "projects", RecordId = project.Id(), Method = Mutation.Patch, Fields = new JsonObject { ["parent_id"] = target },
            Baseline = new JsonObject { ["parent_id"] = project["parent_id"]?.DeepClone() },
        };
    }
}

/// <summary>Edits to a template's document: each returns a new validated document; the caller saves it through <see cref="ProjectTemplateRows"/>.</summary>
public static class ProjectTemplateEditing
{
    /// <summary>A task inside a template: its position (<c>Root</c> index then child indexes) and a copy of its row.</summary>
    public sealed record TaskItem(int Root, IReadOnlyList<int> Path, JsonObject Record, int SiblingCount)
    {
        /// <summary>Nesting depth, 0 for a top-level task.</summary>
        public int Depth => Path.Count;
        /// <summary>The dotted position, e.g. <c>0.2.1</c>.</summary>
        public string Id => string.Join(".", new[] { Root }.Concat(Path).Select(i => i.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>Every task and subtask, parents first.</summary>
    public static List<TaskItem> Tasks(JsonObject document)
    {
        var result = new List<TaskItem>();
        void Visit(JsonObject row, int root, List<int> path, int count)
        {
            if (path.Count > 10) return;
            result.Add(new TaskItem(root, path, row.Clone(), count));
            var kids = (row.Arr("subtasks") ?? []).OfType<JsonObject>().ToList();
            for (var i = 0; i < kids.Count; i++) Visit(kids[i], root, [.. path, i], kids.Count);
        }
        var tasks = (document.Arr("tasks") ?? []).OfType<JsonObject>().ToList();
        for (var i = 0; i < tasks.Count; i++) Visit(tasks[i], i, [], tasks.Count);
        return result;
    }

    /// <summary>
    /// One task edit. A stale item (its row changed since it was read) is refused. Changing the task type to or from a heading needs
    /// <paramref name="headingsEnabled"/> and promotes a version 1 document to version 2 with the <c>task_headings</c> capability.
    /// </summary>
    public static JsonObject EditingTask(JsonObject document, TaskItem item, JsonObject fields, bool headingsEnabled, ProjectTemplateHooks? hooks = null)
    {
        _ = new ProjectTemplate(document, hooks);
        var current = Tasks(document).FirstOrDefault(t => t.Id == item.Id);
        if (current is null || !Rec.Same(current.Record, item.Record)) throw new FeatureFailure("This template task changed. Reopen its current details before saving.");
        var edit = fields.Clone(); var root = document.Clone();
        if (edit.ContainsKey("is_heading"))
        {
            if (edit["is_heading"] is not JsonValue v || !v.TryGetValue<bool>(out var heading)) throw new FeatureFailure("Choose a supported template task type.");
            if (ProjectTemplate.KindOf(item.Record) == (heading ? "heading" : "task")) edit.Remove("is_heading");
            else
            {
                if (!headingsEnabled) throw new FeatureFailure("Changing template task types isn’t available in this app version. Your definition is unchanged.");
                if (SharedWire.Integer(root["version"]) == 1) { root["version"] = 2; root["capabilities"] = new JsonArray("task_headings"); }
            }
        }
        return Changing(root, item, edit, false, hooks);
    }

    /// <summary>Replaces fields of a task (or removes it). Null <c>planned_offset</c>/<c>deadline_offset</c> values are dropped, not stored.</summary>
    public static JsonObject Changing(JsonObject document, TaskItem item, JsonObject fields, bool remove = false, ProjectTemplateHooks? hooks = null)
    {
        var root = document.Clone();
        var rows = (root.Arr("tasks") ?? []).Select(n => n?.DeepClone()).ToList();
        void Change(List<JsonNode?> list, IReadOnlyList<int> path)
        {
            if (path.Count == 0 || path[0] < 0 || path[0] >= list.Count) throw new FeatureFailure("This template changed. Reopen its current task.");
            var index = path[0];
            if (path.Count == 1)
            {
                if (remove) { list.RemoveAt(index); return; }
                var row = (JsonObject)list[index]!;
                foreach (var (k, v) in fields) row[k] = v?.DeepClone();
                foreach (var k in new[] { "planned_offset", "deadline_offset" }) if (row.ContainsKey(k) && row[k] is null) row.Remove(k);
                list[index] = row;
            }
            else
            {
                var row = (JsonObject)list[index]!;
                var kids = (row.Arr("subtasks") ?? []).Select(n => n?.DeepClone()).ToList();
                Change(kids, path.Skip(1).ToList());
                row["subtasks"] = new JsonArray(kids.ToArray());
            }
        }
        Change(rows, new[] { item.Root }.Concat(item.Path).ToList());
        root["tasks"] = new JsonArray(rows.ToArray());
        return new ProjectTemplate(root, hooks).Document;
    }

    /// <summary>Swaps a task with the previous (<c>-1</c>) or next (<c>1</c>) sibling.</summary>
    public static JsonObject Moving(JsonObject document, TaskItem item, int delta, ProjectTemplateHooks? hooks = null)
    {
        if (delta is not (-1 or 1)) throw new FeatureFailure("Choose a sibling move.");
        var root = document.Clone();
        List<JsonNode?> Move(List<JsonNode?> rows, IReadOnlyList<int> path)
        {
            if (path.Count == 0 || path[0] < 0 || path[0] >= rows.Count) throw new FeatureFailure("This template changed.");
            var index = path[0];
            if (path.Count == 1)
            {
                if (index + delta < 0 || index + delta >= rows.Count) throw new FeatureFailure("This task is already at the end of its group.");
                (rows[index], rows[index + delta]) = (rows[index + delta], rows[index]);
            }
            else
            {
                var row = (JsonObject)rows[index]!;
                row["subtasks"] = new JsonArray(Move((row.Arr("subtasks") ?? []).Select(n => n?.DeepClone()).ToList(), path.Skip(1).ToList()).ToArray());
            }
            return rows;
        }
        root["tasks"] = new JsonArray(Move((root.Arr("tasks") ?? []).Select(n => n?.DeepClone()).ToList(), new[] { item.Root }.Concat(item.Path).ToList()).ToArray());
        return new ProjectTemplate(root, hooks).Document;
    }

    /// <summary>Adds a "New task" at the end (or as a subtask of <paramref name="parent"/>, up to ten levels). A task template has exactly one main task.</summary>
    public static JsonObject Adding(JsonObject document, TaskItem? parent = null, string? newId = null, ProjectTemplateHooks? hooks = null)
    {
        var definition = new ProjectTemplate(document, hooks);
        var row = new JsonObject
        {
            ["id"] = newId ?? Rec.NewId(), ["title"] = "New task", ["description"] = "", ["priority"] = 4, ["labels"] = new JsonArray(), ["subtasks"] = new JsonArray(),
        };
        if (parent is not null)
        {
            if (parent.Depth >= 10) throw new FeatureFailure("Use up to ten subtask levels in a template.");
            row["project_id"] = parent.Record["project_id"]?.DeepClone();
            var children = (parent.Record.Arr("subtasks") ?? []).Select(n => n?.DeepClone()).ToList();
            children.Add(row);
            return Changing(document, parent, new JsonObject { ["subtasks"] = new JsonArray(children.ToArray()) }, false, hooks);
        }
        if (definition.Kind == ProjectTemplateKind.Task) throw new FeatureFailure("A task template has one main task. Add a subtask instead.");
        row["project_id"] = definition.Projects.FirstOrDefault()?.StrOr("id");
        row["section_id"] = definition.Kind == ProjectTemplateKind.Section ? definition.Sections.FirstOrDefault()?.StrOr("id") : null;
        var root = document.Clone();
        var rows = definition.Tasks.Select(t => (JsonNode?)t.Clone()).ToList(); rows.Add(row);
        root["tasks"] = new JsonArray(rows.ToArray());
        return new ProjectTemplate(root, hooks).Document;
    }

    /// <summary>Renames a project or section inside the document.</summary>
    public static JsonObject Renamed(JsonObject document, string table, string id, string name, ProjectTemplateHooks? hooks = null)
    {
        if (table is not ("projects" or "sections")) throw new FeatureFailure("Choose a project or section.");
        var root = document.Clone();
        var rows = (root.Arr(table) ?? []).Select(n => n?.DeepClone()).ToList();
        var index = rows.FindIndex(r => r is JsonObject o && o.StrOr("id") == id);
        if (index < 0) throw new FeatureFailure("This template changed.");
        ((JsonObject)rows[index]!)["name"] = name.Trim();
        root[table] = new JsonArray(rows.ToArray());
        return new ProjectTemplate(root, hooks).Document;
    }

    /// <summary>One-line summary of a task row ("No priority · 30 min · Planned day 2 · 09:00 UTC · errands").</summary>
    public static string TaskSummary(JsonObject task, ProjectTemplateHooks? hooks = null)
    {
        hooks ??= new ProjectTemplateHooks();
        var priority = task.Int("priority");
        var parts = new List<string> { priority == 4 ? "No priority" : $"Priority {priority}" };
        if (ProjectTemplate.KindOf(task) == "heading") parts.Insert(0, "Heading · stays open");
        if (task["duration_minutes"] is not null && SharedWire.Integer(task["duration_minutes"]) is { } minutes) parts.Add($"{minutes} min");
        foreach (var (key, title) in new[] { ("planned_offset", "Planned day"), ("deadline_offset", "Deadline day"), ("repeat_start_offset", "Repeat starts day"), ("repeat_end_offset", "Repeat ends day") })
            if (task[key] is JsonValue v && v.TryGetValue<double>(out var d)) parts.Add(title + " " + ((long)d).ToString(CultureInfo.InvariantCulture));
        if (task.StrOr("due_time").Length > 0) parts.Add(task.StrOr("due_time") + (task.StrOr("time_zone").Length == 0 ? " local time" : " " + task.StrOr("time_zone")));
        var labels = (task.Arr("labels") ?? []).Select(l => (l as JsonObject)?.StrOr("name") ?? "").Where(n => n.Length > 0).ToList();
        if (labels.Count > 0) parts.Add(string.Join(", ", labels));
        if (task.Bool("is_recurring")) parts.Add(hooks.Summary(task.Obj("recurrence_pattern") ?? new JsonObject()));
        return string.Join(" · ", parts);
    }

    /// <summary>"1 project · 2 sections · 5 tasks and subtasks · 1 heading".</summary>
    public static string Summary(JsonObject document, ProjectTemplateHooks? hooks = null)
    {
        ProjectTemplate definition;
        try { definition = new ProjectTemplate(document, hooks); } catch (FeatureFailure) { return "Unsupported template definition"; }
        var items = Tasks(definition.Document);
        var headings = items.Count(i => ProjectTemplate.KindOf(i.Record) == "heading");
        var count = items.Count - headings;
        static string Label(int n, string noun) => $"{n} {noun}" + (n == 1 ? "" : "s");
        return Label(definition.Projects.Count, "project") + " · " + Label(definition.Sections.Count, "section") + " · " + (count == 1 ? "1 task" : $"{count} tasks and subtasks") + (headings == 0 ? "" : " · " + Label(headings, "heading"));
    }

    /// <summary>The full review text shown before a template is used.</summary>
    public static string ReviewText(JsonObject document, ProjectTemplateHooks? hooks = null)
    {
        ProjectTemplate definition;
        try { definition = new ProjectTemplate(document, hooks); } catch (FeatureFailure) { return "This definition needs a newer Taskfold version. Its content is preserved."; }
        var projects = definition.Projects.ToDictionary(p => p.StrOr("id"), p => p.StrOr("name"));
        var sections = definition.Sections.ToDictionary(s => s.StrOr("id"), s => s.StrOr("name"));
        var lines = new List<string> { Summary(document, hooks) };
        foreach (var item in ProjectHierarchy.Outline(definition.Projects))
        {
            var row = item.Project;
            lines.Add("Project: " + row.StrOr("name") + (row.StrOr("parent_id").Length == 0 ? "" : " · inside " + (projects.GetValueOrDefault(row.StrOr("parent_id")) ?? "project")));
            if (row.StrOr("description").Length > 0) lines.Add(row.StrOr("description"));
            if (row.StrOr("color").Length > 0) lines.Add("Color: " + row.StrOr("color"));
        }
        foreach (var row in ProjectTemplate.Sorted(definition.Sections)) lines.Add("Section: " + row.StrOr("name") + " · " + (projects.GetValueOrDefault(row.StrOr("project_id")) ?? "Chosen destination"));
        foreach (var item in Tasks(definition.Document))
        {
            var row = item.Record;
            lines.Add((item.Depth == 0 ? "Task: " : $"Subtask level {item.Depth}: ") + row.StrOr("title"));
            if (row.StrOr("description").Length > 0) lines.Add(row.StrOr("description"));
            if (definition.Kind == ProjectTemplateKind.Project && item.Depth == 0)
                lines.Add((projects.GetValueOrDefault(row.StrOr("project_id")) ?? "Project") + (sections.TryGetValue(row.StrOr("section_id"), out var sn) ? " · " + sn : ""));
            lines.Add(TaskSummary(row, hooks));
        }
        return string.Join("\n\n", lines);
    }
}

/// <summary>Writes for the template table: save, rename/edit, delete and duplicate. Each is applied through the existing sync writer (<c>Backend.SendAsync</c>), which already routes PATCH and DELETE of templates to <c>taskfold_edit_template</c>.</summary>
public static class ProjectTemplateRows
{
    /// <summary>The insert for "Save as Template": a new <c>{id, user_id, name, document}</c> row. The name is trimmed and must be 1..160 characters.</summary>
    public static Mutation Save(string account, string name, JsonObject document, string? id = null, ProjectTemplateHooks? hooks = null)
    {
        name = ValidName(name);
        _ = new ProjectTemplate(document, hooks);
        id ??= Rec.NewId();
        return new Mutation
        {
            Table = ProjectTemplate.Table, RecordId = id, Method = Mutation.Post, InsertOnly = true,
            Fields = new JsonObject { ["id"] = id, ["user_id"] = account, ["name"] = name, ["document"] = document.Clone() },
        };
    }

    /// <summary>A copy under a new id with a trimmed, validated name (the original name plus " copy" by default).</summary>
    public static Mutation Duplicate(JsonObject source, string account, string? name = null, string? id = null, ProjectTemplateHooks? hooks = null)
        => Save(account, name ?? (source.StrOr("name") + " copy"), source.Obj("document") ?? throw new FeatureFailure("This template has no definition."), id, hooks);

    /// <summary>Validates a name edit or document edit against the template as it is now. The draft is refused when the template changed or vanished.</summary>
    public static JsonObject Edit(JsonObject original, string name, JsonObject document, JsonObject? current, ProjectTemplateHooks? hooks = null)
    {
        name = ValidName(name);
        if (current is null || current.Id() != original.Id() || !Rec.Same(current["name"], original["name"]) || !Rec.Same(current["document"], original["document"]))
            throw new FeatureFailure("The template changed or was removed. Your draft is still here; reopen the current template before saving.");
        _ = new ProjectTemplate(document, hooks);
        var saved = current.Clone(); saved["name"] = name; saved["document"] = document.Clone();
        return saved;
    }

    /// <summary>
    /// The PATCH for an edit. The baseline is the whole row as last read (the server's <c>taskfold_edit_template</c> merges against it);
    /// only fields that changed are sent as <c>_changes</c>. Null when nothing changed.
    /// </summary>
    public static Mutation? Patch(JsonObject baseline, JsonObject edited)
    {
        var changed = new JsonObject();
        foreach (var f in new[] { "name", "document" }) if (!Rec.Same(baseline[f], edited[f])) changed[f] = edited[f]?.DeepClone();
        return changed.Count == 0 ? null : new Mutation { Table = ProjectTemplate.Table, RecordId = baseline.Id(), Method = Mutation.Patch, Fields = changed, Baseline = baseline.Clone() };
    }

    /// <summary>The DELETE for a template; its baseline must carry <c>name</c> and <c>document</c> so the server can check nothing changed.</summary>
    public static Mutation Delete(JsonObject baseline)
        => new() { Table = ProjectTemplate.Table, RecordId = baseline.Id(), Method = Mutation.Delete, Baseline = baseline.Clone() };

    static string ValidName(string name)
    {
        name = name.Trim();
        return new StringInfo(name).LengthInTextElements is >= 1 and <= 160 ? name : throw new FeatureFailure("Use a template name between 1 and 160 characters.");
    }
}
