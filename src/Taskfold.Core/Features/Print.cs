using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Spreadsheet-safe CSV text helpers shared with the workflow CSV format (Swift <c>WorkflowTemplateCSV</c>).</summary>
public static class WorkflowTemplateCsv
{
    /// <summary>Largest CSV or template file (2.1 MB).</summary>
    public const int MaximumBytes = 2_100_000;
    static bool Whitespace(char c) => char.IsWhiteSpace(c);
    /// <summary>True when a cell could be read as a formula, or starts with an apostrophe that must round-trip.</summary>
    public static bool NeedsEscape(string value) =>
        value.StartsWith('\'') || (value.Length > 0 && "=+-@\t\r\n".Contains(value[0])) || (value.TrimStart().Length > 0 && Whitespace(value[0]) && "=+-@".Contains(value.TrimStart()[0]));
    /// <summary>Prefixes an apostrophe when <see cref="NeedsEscape"/>.</summary>
    public static string Escape(string value) => NeedsEscape(value) ? "'" + value : value;
    /// <summary>Reverses <see cref="Escape"/>.</summary>
    public static string Unescape(string value) => value.StartsWith('\'') && NeedsEscape(value[1..]) ? value[1..] : value;
    /// <summary>Wraps in double quotes, doubling inner quotes.</summary>
    public static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}

/// <summary>Column layout of the task-row CSV.</summary>
public static class TaskRowCsvFormat
{
    /// <summary>First-cell marker on every row.</summary>
    public const string Marker = "taskfold-task-rows-v1";
    /// <summary>The header.</summary>
    public static readonly IReadOnlyList<string> Columns = ["Taskfold format", "Row reference", "Parent reference", "Group", "Parent path", "Type", "Title", "Notes", "Completed", "Project", "Priority", "Planned date", "Time", "Time zone", "Scheduled instant", "Deadline", "Estimate minutes", "Labels", "Assigned to"];
}

/// <summary>One printable item (Swift <c>PrintDocument.Item</c>).</summary>
public sealed record PrintItem(string SourceId, string Title, string Metadata, string Notes, bool Completed, int Depth, bool Heading, bool Completable, CsvSource? Csv);

/// <summary>The CSV-relevant source values of an item.</summary>
public sealed record CsvSource(JsonObject Values, string Project, IReadOnlyList<string> Labels, string Assignee, string ParentPath, string ParentSource, bool Readable);

/// <summary>A titled group of items.</summary>
public sealed record PrintGroup(string Title, IReadOnlyList<PrintItem> Items);

/// <summary>
/// An immutable, credential-free printable model of a reviewed task list or note (Swift <c>PrintDocument</c>).
/// Seam: subtask nesting (Swift <c>TaskTree</c> and <c>ChildRowFilterScope</c>) is supplied through <see cref="PrintOptions.Children"/> and
/// <see cref="PrintOptions.Breadcrumb"/>; without them every row prints flat.
/// </summary>
public sealed record PrintDocument(string Title, string Subtitle, IReadOnlyList<PrintGroup> Groups, bool NoteOnly, bool HierarchyResults)
{
    /// <summary>Distinct completable top-level source ids.</summary>
    public int Count => Groups.SelectMany(g => g.Items.Where(i => i.Depth == 0 && i.Completable).Select(i => i.SourceId)).Distinct().Count();

    /// <summary>Whether a source row still equals the captured one (exact JSON comparison).</summary>
    public static bool MatchesSource(JsonObject? current, JsonObject captured) => current is not null && Rec.Same(current, captured);

    /// <summary>Builds the document. Throws <see cref="FeatureFailure"/> for over-large or too-deep selections.</summary>
    public static PrintDocument Capture(string title, string subtitle, IReadOnlyList<(string Title, IReadOnlyList<JsonObject> Tasks)> groups, IReadOnlyList<JsonObject> projects,
        IReadOnlyList<JsonObject> labels, bool noteOnly = false, Func<string, string>? assigneeName = null, PrintOptions? options = null)
    {
        options ??= new PrintOptions();
        assigneeName ??= _ => "";
        var labelLookup = new Dictionary<string, List<JsonObject>>();
        foreach (var label in labels)
        {
            if (!labelLookup.TryGetValue(label.Id(), out var l)) labelLookup[label.Id()] = l = []; l.Add(label);
            if (label.StrOr("name") != label.Id()) { if (!labelLookup.TryGetValue(label.StrOr("name"), out var n)) labelLookup[label.StrOr("name")] = n = []; n.Add(label); }
        }
        int count = 0; long bytes = Encoding.UTF8.GetByteCount(title) + Encoding.UTF8.GetByteCount(subtitle);
        var fields = new HashSet<string> { "title", "description", "completed", "priority", "due_date", "due_time", "time_zone", "scheduled_at", "deadline_date", "duration_minutes" };

        List<PrintItem> Item(JsonObject task, int depth, string project, IReadOnlyList<string> parentTitles)
        {
            if (depth > BackupTaskTree.MaximumAncestors) throw new FeatureFailure("These subtasks are too deeply nested to print completely. Export a smaller selection.");
            if (++count > 10_000) throw new FeatureFailure("Choose a smaller list to print. This selection has more than 10,000 items.");
            var name = task.StrOr("title").Length == 0 ? "Untitled task" : task.StrOr("title");
            var notes = task.StrOr("description");
            var detail = new List<string>();
            var heading = task["is_heading"] is JsonValue hv && hv.GetValueKind() == JsonValueKind.True;
            var unsupported = !task.IsNull("is_heading") && !heading && !FeatureSupport.MayComplete(task);
            var crumb = options.Breadcrumb?.Invoke(task.Id());
            if (unsupported) detail.Add("Task type needs review");
            if (depth == 0 && project.Length > 0) detail.Add(project);
            if (depth == 0 && !string.IsNullOrEmpty(crumb)) detail.Add("Subtask of " + crumb);
            var priority = (int)(FeatureSupport.StrictInteger(task["priority"], 0, 100) ?? 0);
            if (PriorityLabel.HasChip(priority)) detail.Add(PriorityLabel.Short(priority));
            string date = task.StrOr("due_date"), time = task.StrOr("due_time"), zone = task.StrOr("time_zone");
            if (date.Length > 0) detail.Add("Due " + date + (time.Length == 0 ? "" : " " + time) + (time.Length == 0 || zone.Length == 0 ? "" : " " + zone));
            if (task.StrOr("deadline_date").Length > 0) detail.Add("Deadline " + task.StrOr("deadline_date"));
            if (FeatureSupport.MayComplete(task) && FeatureSupport.StrictInteger(task["duration_minutes"], 1, 10080) is { } minutes) detail.Add(TimeFormat.Duration((int)minutes));
            foreach (var label in task.Arr("labels") ?? [])
                if (label is JsonValue lv && lv.GetValueKind() == JsonValueKind.String && labelLookup.TryGetValue(lv.GetValue<string>(), out var named)) detail.Add("@" + named[0].StrOr("name"));
            var assigned = task.StrOr("assigned_to").Length == 0 ? "" : assigneeName(task.Id());
            if (assigned.Length > 0) detail.Add("Assigned to " + assigned);
            if (depth > 6) detail.Add("Subtask level " + depth);
            var metadata = string.Join(" · ", detail);
            bytes += Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(notes) + Encoding.UTF8.GetByteCount(metadata);
            if (bytes > 16_000_000) throw new FeatureFailure("This selection is too large to print completely. Choose a smaller list.");
            var namedLabels = new List<string>();
            var readable = task.StrOr("project_id").Length == 0 || projects.Any(p => p.Id() == task.StrOr("project_id"));
            if (!task.IsNull("labels"))
            {
                if (task["labels"] is JsonArray values)
                    foreach (var value in values)
                    {
                        if (value is JsonObject o && o.Str("name") is { Length: > 0 } t) namedLabels.Add(t);
                        else if (value is JsonValue sv && sv.GetValueKind() == JsonValueKind.String)
                        {
                            var matches = labelLookup.GetValueOrDefault(sv.GetValue<string>()) ?? [];
                            if (matches.Count == 1 && matches[0].StrOr("name").Length > 0) namedLabels.Add(matches[0].StrOr("name")); else readable = false;
                        }
                        else readable = false;
                    }
                else readable = false;
            }
            if (!task.IsNull("assigned_to"))
            {
                if (task["assigned_to"] is JsonValue av && av.GetValueKind() == JsonValueKind.String) { if (task.StrOr("assigned_to").Length > 0 && assigned.Length == 0) readable = false; }
                else readable = false;
            }
            var values2 = new JsonObject();
            foreach (var (k, v) in task) if (fields.Contains(k)) values2[k] = v?.DeepClone();
            var parentSource = depth == 0 ? "" : options.Parent?.Invoke(task.Id()) ?? "";
            var csv = new CsvSource(values2, project, namedLabels, assigned, depth == 0 ? crumb ?? "" : string.Join(" › ", parentTitles), parentSource, readable);
            var result = new List<PrintItem> { new(task.Id(), name, metadata, notes, task.Bool("completed"), depth, heading, FeatureSupport.MayComplete(task), csv) };
            if (noteOnly || options.Children is null) return result;
            foreach (var child in options.Children(task.Id())) result.AddRange(Item(child, depth + 1, project, parentTitles.Append(name).ToList()));
            return result;
        }

        var captured = new List<PrintGroup>();
        foreach (var (groupTitle, tasks) in groups)
        {
            bytes += Encoding.UTF8.GetByteCount(groupTitle);
            var items = new List<PrintItem>();
            foreach (var task in tasks)
                items.AddRange(Item(task, 0, projects.FirstOrDefault(p => p.Id() == task.StrOr("project_id"))?.StrOr("name") ?? "", []));
            captured.Add(new PrintGroup(groupTitle, items));
        }
        if (bytes > 16_000_000) throw new FeatureFailure("Choose a smaller list to print completely.");
        return new PrintDocument(title, subtitle, captured, noteOnly, false);
    }
}

/// <summary>Seams for subtask nesting during <see cref="PrintDocument.Capture"/>.</summary>
public sealed class PrintOptions
{
    /// <summary>Shown child rows of a task, in display order. Null prints everything flat.</summary>
    public Func<string, IReadOnlyList<JsonObject>>? Children { get; init; }
    /// <summary>"Parent › Grandparent" trail for a child row printed on its own.</summary>
    public Func<string, string?>? Breadcrumb { get; init; }
    /// <summary>Parent task id of a nested row (for the CSV parent reference).</summary>
    public Func<string, string?>? Parent { get; init; }
}

/// <summary>Flat, reviewed task rows. References are file-local, never account or live task ids (Swift <c>TaskRowCSV</c>).</summary>
public static class TaskRowCsv
{
    /// <summary>Result: the bytes and the unescaped rows.</summary>
    public sealed record Output(byte[] Data, IReadOnlyList<IReadOnlyList<string>> Rows);

    /// <summary>Builds the CSV. Throws <see cref="FeatureFailure"/>.</summary>
    public static Output Make(PrintDocument document, bool notes = true, bool checklists = true)
    {
        if (document.NoteOnly) throw new FeatureFailure("Choose a task list for CSV export.");
        var rows = new List<IReadOnlyList<string>>();
        foreach (var group in document.Groups)
        {
            var items = group.Items.Where(i => checklists || i.Depth == 0).ToList();
            var references = Enumerable.Range(0, items.Count).Select(i => "row-" + (rows.Count + i + 1)).ToList();
            var topRefs = new Dictionary<string, List<string>>();
            for (var i = 0; i < items.Count; i++)
                if (items[i].Depth == 0) { if (!topRefs.TryGetValue(items[i].SourceId, out var l)) topRefs[items[i].SourceId] = l = []; l.Add(references[i]); }
            var stack = new Dictionary<int, string>();
            for (var index = 0; index < items.Count; index++)
            {
                var item = items[index];
                if (rows.Count >= 5000 || item.Csv is not { Readable: true } source)
                    throw new FeatureFailure("Choose up to 5,000 readable task rows. Refresh unavailable project, label or collaborator details before exporting.");
                string Text(string field)
                {
                    var v = source.Values[field];
                    if (v is null) return "";
                    if (v is JsonValue sv && sv.GetValueKind() == JsonValueKind.String) return sv.GetValue<string>();
                    throw new FeatureFailure($"A task’s {field.Replace('_', ' ')} uses an unsupported format. Its saved work is unchanged.");
                }
                string Number(string field, long low, long high)
                {
                    if (source.Values[field] is null) return "";
                    if (FeatureSupport.StrictInteger(source.Values[field], low, high) is not { } n)
                        throw new FeatureFailure($"A task’s {(field == "duration_minutes" ? "estimate" : "priority")} needs review before CSV export.");
                    return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                string completion;
                var c = source.Values["completed"];
                if (c is null) completion = "false";
                else if (c is JsonValue cv && cv.GetValueKind() is JsonValueKind.True or JsonValueKind.False) completion = cv.GetValueKind() == JsonValueKind.True ? "true" : "false";
                else throw new FeatureFailure("A task’s completion state needs review before CSV export.");
                string parent;
                if (item.Depth > 0)
                    parent = stack.TryGetValue(item.Depth - 1, out var r) ? r : throw new FeatureFailure("The displayed checklist hierarchy changed. Reopen the export from the list.");
                else if (topRefs.TryGetValue(source.ParentSource, out var cands) && cands.Count == 1) parent = cands[0];
                else parent = "";
                foreach (var k in stack.Keys.Where(k => k >= item.Depth).ToList()) stack.Remove(k);
                stack[item.Depth] = references[index];
                var labels = new JsonArray(); foreach (var l in source.Labels) labels.Add(l);
                rows.Add([TaskRowCsvFormat.Marker, references[index], parent, group.Title, source.ParentPath,
                    item.Heading ? "heading" : item.Completable ? "task" : "unavailable", Text("title"), notes ? Text("description") : "", completion, source.Project,
                    Number("priority", 1, 4), Text("due_date"), Text("due_time"), Text("time_zone"), Text("scheduled_at"), Text("deadline_date"), Number("duration_minutes", 1, 10080),
                    labels.ToJsonString(), source.Assignee]);
            }
        }
        if (rows.Count == 0) throw new FeatureFailure("There are no task rows to export.");
        var text = string.Concat(new[] { TaskRowCsvFormat.Columns }.Concat(rows.Select(r => (IReadOnlyList<string>)r.Select(WorkflowTemplateCsv.Escape).ToList()))
            .Select(r => string.Join(",", r.Select(WorkflowTemplateCsv.Quote)) + "\r\n"));
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > WorkflowTemplateCsv.MaximumBytes) throw new FeatureFailure("This CSV exceeds 2.1 MB. Exclude notes or choose a smaller list; no rows have been truncated.");
        return new Output(data, rows);
    }
}

/// <summary>
/// A plain, self-contained HTML rendering of a <see cref="PrintDocument"/> for printing through any browser or WebView. The Mac app draws a PDF
/// with CoreText instead; this is the portable equivalent for Windows, so pagination is left to the print engine.
/// </summary>
public static class PrintHtml
{
    /// <summary>Renders the document. Notes are plain text with line breaks; checklists and notes can be switched off.</summary>
    public static string Render(PrintDocument document, bool notes = true, bool checklists = true)
    {
        string E(string s) => WebUtility.HtmlEncode(s);
        var sb = new StringBuilder("<!DOCTYPE html>\n<html><head><meta charset=\"utf-8\"><title>").Append(E(document.Title)).Append("</title>")
            .Append("<style>body{font:12pt -apple-system,'Segoe UI',sans-serif;color:#1f1f1f;margin:2em}h1{font-size:26pt}h2{color:#c70f3d;font-size:14pt}.sub{color:#666;font-size:10pt}.meta{color:#666;font-size:9.5pt}.item{margin:.6em 0}.notes{white-space:pre-wrap;margin-left:1.2em}</style></head><body>\n")
            .Append("<h1>").Append(E(document.Title)).Append("</h1><div class=\"sub\">").Append(E(document.Subtitle)).Append("</div>\n");
        if (document.Groups.All(g => g.Items.Count == 0)) sb.Append("<p>No matching tasks</p>\n");
        foreach (var group in document.Groups.Where(g => g.Items.Count > 0))
        {
            if (group.Title.Length > 0) sb.Append("<h2>").Append(E(group.Title)).Append("</h2>\n");
            foreach (var item in group.Items.Where(i => i.Depth == 0 || checklists))
            {
                var inset = Math.Min(6, item.Depth) * 12;
                var printedNotes = (notes || document.NoteOnly) && item.Notes.Length > 0;
                sb.Append($"<div class=\"item\" style=\"margin-left:{inset}px\">");
                if (!document.NoteOnly)
                {
                    sb.Append("<strong>").Append(item.Completable ? item.Completed ? "☑ " : "☐ " : "").Append(E(item.Title)).Append("</strong>");
                    if (item.Metadata.Length > 0) sb.Append("<div class=\"meta\">").Append(E(item.Metadata)).Append("</div>");
                }
                if (printedNotes) sb.Append("<div class=\"notes\">").Append(E(item.Notes)).Append("</div>");
                sb.Append("</div>\n");
            }
        }
        return sb.Append("</body></html>\n").ToString();
    }
}
