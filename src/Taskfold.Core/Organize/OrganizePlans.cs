using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// Planned writes of the organize screens, as <see cref="RowEdit"/>s so one Undo can reverse them. Tables other than tasks carry
/// field-level baselines only (no task columns).
/// </summary>
public static class OrganizeEdits
{
    /// <summary>A PATCH of <paramref name="fields"/> over <paramref name="before"/> in <paramref name="table"/>.</summary>
    public static RowEdit Patch(string table, JsonObject before, JsonObject fields)
    {
        var edit = RowEdit.Patch(before, fields);
        edit.Table = table;
        if (table != "tasks")
        {
            var baseline = new JsonObject();
            foreach (var (key, _) in fields) baseline[key] = before[key]?.DeepClone();
            edit.Baseline = baseline;
        }
        return edit;
    }

    /// <summary>A DELETE of a row.</summary>
    public static RowEdit Delete(string table, JsonObject before)
    {
        var edit = RowEdit.Delete(before);
        edit.Table = table;
        if (table != "tasks") edit.Baseline = null;
        return edit;
    }

    /// <summary>An insert of a complete row.</summary>
    public static RowEdit Insert(string table, JsonObject row)
    {
        var edit = RowEdit.Insert(row);
        edit.Table = table;
        return edit;
    }

    /// <summary>The edits that undo <paramref name="edits"/>, in the order to apply them.</summary>
    public static List<RowEdit> Inverse(IEnumerable<RowEdit> edits)
    {
        var inverse = new List<RowEdit>();
        foreach (var edit in edits.Reverse())
        {
            if (edit.Method == Mutation.Patch && edit.Before is { } before)
            {
                var fields = new JsonObject();
                foreach (var (key, _) in edit.Fields) fields[key] = before[key]?.DeepClone();
                inverse.Add(Patch(edit.Table, edit.After ?? before, fields));
            }
            else if (edit.Method == Mutation.Post && (edit.After ?? edit.Fields) is { } created) inverse.Add(Delete(edit.Table, created));
            else if (edit.Method == Mutation.Delete && edit.Before is { } gone) inverse.Add(Insert(edit.Table, gone.Clone()));
        }
        return inverse;
    }
}

/// <summary>What deleting a project does, and the edits that do it (the Mac keeps every task: they move to the Inbox).</summary>
public sealed record ProjectDeletion(List<RowEdit> Edits, int Tasks, int Sections, int Subprojects)
{
    /// <summary>
    /// Deleting a project: its tasks lose project and section (they go to the Inbox), its sections are deleted, direct subprojects become
    /// top-level projects (and stop inheriting an archive), the project's own favorite row goes, then the project.
    /// </summary>
    public static ProjectDeletion Plan(JsonObject project, IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> sections, IEnumerable<JsonObject> projects, IEnumerable<JsonObject> favorites)
    {
        var id = project.Id();
        var edits = new List<RowEdit>();
        var children = projects.Where(p => p.StrOr("parent_id") == id).ToList();
        foreach (var child in children) edits.Add(OrganizeEdits.Patch("projects", child, new JsonObject { ["parent_id"] = null, ["ancestor_archived"] = false }));
        // Parents first: the server refuses to move a subtask out of its parent's project, and a parent's move carries its subtasks.
        var moved = TaskOrder.ParentsFirst(tasks.Where(t => t.StrOr("project_id") == id).ToList());
        foreach (var task in moved) edits.Add(OrganizeEdits.Patch("tasks", task, new JsonObject { ["project_id"] = null, ["section_id"] = null }));
        var own = sections.Where(s => s.StrOr("project_id") == id).ToList();
        foreach (var section in own) edits.Add(OrganizeEdits.Delete("sections", section));
        var key = TaskScope.Project(id).PreferenceKey;
        if (favorites.FirstOrDefault(f => f.Id() == key) is { } favorite) edits.Add(OrganizeEdits.Delete("favorites", favorite));
        edits.Add(OrganizeEdits.Delete("projects", project));
        return new ProjectDeletion(edits, moved.Count, own.Count, children.Count);
    }

    /// <summary>The confirmation sentence: how many tasks, sections and subprojects are affected and what happens to them.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        parts.Add(Tasks == 0 ? "It has no tasks." : $"Its {Count(Tasks, "task")} will move to the Inbox.");
        if (Sections > 0) parts.Add($"Its {Count(Sections, "section")} will be deleted.");
        if (Subprojects > 0) parts.Add($"{(Subprojects == 1 ? "Its subproject" : $"Its {Subprojects} subprojects")} will stay, at the top level.");
        return string.Join(" ", parts);
    }

    static string Count(int n, string noun) => n == 1 ? "1 " + noun : $"{n} {noun}s";
}

/// <summary>What deleting a label does: it is removed from every task that carries it.</summary>
public sealed record LabelDeletion(List<RowEdit> Edits, int Tasks)
{
    /// <summary>Patches each task that carries the label (by id), drops the label's favorite row and deletes the label.</summary>
    public static LabelDeletion Plan(JsonObject label, IEnumerable<JsonObject> tasks, IReadOnlyList<JsonObject> labels, IEnumerable<JsonObject> favorites)
    {
        var edits = new List<RowEdit>();
        var id = label.Id();
        var affected = 0;
        foreach (var task in tasks)
        {
            var values = TaskLabels.Normalized(task.Arr("labels")?.ToList() ?? [], labels);
            if (!values.Any(v => v is JsonValue s && s.GetValueKind() == System.Text.Json.JsonValueKind.String && s.GetValue<string>() == id)) continue;
            var kept = new JsonArray();
            foreach (var v in values.Where(v => !(v is JsonValue s && s.GetValueKind() == System.Text.Json.JsonValueKind.String && s.GetValue<string>() == id))) kept.Add(v?.DeepClone());
            edits.Add(OrganizeEdits.Patch("tasks", task, new JsonObject { ["labels"] = kept }));
            affected++;
        }
        var key = TaskScope.Label(id).PreferenceKey;
        if (favorites.FirstOrDefault(f => f.Id() == key) is { } favorite) edits.Add(OrganizeEdits.Delete("favorites", favorite));
        edits.Add(OrganizeEdits.Delete("labels", label));
        return new LabelDeletion(edits, affected);
    }

    /// <summary>The confirmation sentence.</summary>
    public string Describe() => Tasks == 0 ? "No task uses it." : Tasks == 1 ? "It will be removed from 1 task. The task stays." : $"It will be removed from {Tasks} tasks. The tasks stay.";
}

/// <summary>Sections of a project: delete and reorder.</summary>
public static class SectionPlans
{
    /// <summary>Deleting a section keeps its tasks: they lose the section and stay in the project.</summary>
    public static List<RowEdit> Delete(JsonObject section, IEnumerable<JsonObject> tasks)
    {
        var id = section.Id();
        var edits = tasks.Where(t => t.StrOr("section_id") == id).Select(t => OrganizeEdits.Patch("tasks", t, new JsonObject { ["section_id"] = null })).ToList();
        edits.Add(OrganizeEdits.Delete("sections", section));
        return edits;
    }

    /// <summary>A new section placed after the project's existing ones.</summary>
    public static JsonObject Create(string userId, string projectId, string name, IEnumerable<JsonObject> sections)
        => new()
        {
            ["id"] = Rec.NewId(), ["user_id"] = userId, ["project_id"] = projectId, ["name"] = name.Trim(),
            ["order_index"] = sections.Count(s => s.StrOr("project_id") == projectId),
        };

    /// <summary>The ids of the project's sections after moving one place.</summary>
    public static List<string> Moved(IEnumerable<JsonObject> sections, string projectId, string id, int distance)
    {
        var ids = OrganizationOrder.Sorted(sections.Where(s => s.StrOr("project_id") == projectId)).Select(s => s.Id()).ToList();
        var index = ids.IndexOf(id); var next = index + distance;
        if (index < 0 || next < 0 || next >= ids.Count) return ids;
        (ids[index], ids[next]) = (ids[next], ids[index]);
        return ids;
    }
}

/// <summary>Archive and restore of a project.</summary>
public static class ProjectArchive
{
    /// <summary>The PATCH that archives or restores a project; null when it already is in that state.</summary>
    public static RowEdit? Set(JsonObject project, bool archived)
        => project.Bool("is_archived") == archived ? null : OrganizeEdits.Patch("projects", project, new JsonObject { ["is_archived"] = archived });
}
