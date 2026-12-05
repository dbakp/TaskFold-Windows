using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// A template as a shareable file: <c>{"format":"taskfold-template","version","name","document"}</c> JSON (source ids replaced by file-local
/// references) or a Taskfold workflow CSV (Swift <c>WorkflowTemplateFile</c>).
/// </summary>
public sealed class ProjectTemplateFile
{
    /// <summary>Largest file (2.1 MB).</summary>
    public const int MaximumBytes = WorkflowTemplateCsv.MaximumBytes;
    static readonly HashSet<string> RepeatFields = ["type", "interval", "dayOfMonth", "daysOfMonth", "monthOfYear", "weekday", "weekdayOrdinal", "daysOfWeek", "count", "fromCompletion"];

    /// <summary>Trimmed name, 1..160 characters.</summary>
    public string Name { get; }
    /// <summary>The validated template.</summary>
    public ProjectTemplate Template { get; }

    /// <summary>Validates the name and document; a repeat rule with fields this version cannot share is refused.</summary>
    public ProjectTemplateFile(string name, JsonNode? document, ProjectTemplateHooks? hooks = null)
    {
        name = name.Trim();
        if (new StringInfo(name).LengthInTextElements is < 1 or > 160) throw new FeatureFailure("Use a template name between 1 and 160 characters.");
        Name = name; Template = new ProjectTemplate(document, hooks);
        void CheckRepeat(JsonObject row)
        {
            if (!(row.Obj("recurrence_pattern") ?? new JsonObject()).Select(p => p.Key).All(RepeatFields.Contains))
                throw new FeatureFailure("This template has repeat details that this version cannot share. Its saved definition is unchanged.");
            foreach (var child in (row.Arr("subtasks") ?? []).OfType<JsonObject>()) CheckRepeat(child);
        }
        foreach (var row in Template.Tasks) CheckRepeat(row);
    }

    /// <summary>Reads a template file (JSON or CSV, detected by its first 80 characters).</summary>
    public static ProjectTemplateFile Read(byte[] data, ProjectTemplateHooks? hooks = null)
    {
        if (data.Length > MaximumBytes) throw new FeatureFailure("Choose a template file no larger than 2.1 MB.");
        var prefix = Encoding.UTF8.GetString(data.Take(80).ToArray()).Replace("﻿", "");
        if (prefix.StartsWith("format,document_version,", StringComparison.Ordinal) || prefix.StartsWith("\"format\",\"document_version\",", StringComparison.Ordinal))
            return ProjectTemplateCsv.Decode(data, hooks);
        JsonObject root;
        try { root = Rec.Parse(Encoding.UTF8.GetString(data)) as JsonObject ?? throw new FormatException(); }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException) { throw new FeatureFailure("This isn’t a readable Taskfold template file."); }
        if (!root.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).SequenceEqual(["document", "format", "name", "version"])
            || root.StrOr("format") != "taskfold-template" || SharedWire.Integer(root["version"]) is not (1 or 2)
            || SharedWire.Integer(root.Obj("document")?["version"]) != SharedWire.Integer(root["version"]) || !(root["name"] is JsonValue nv && nv.TryGetValue<string>(out _)))
            throw new FeatureFailure("Choose a supported Taskfold template file. Workspace backups belong in Restore from file.");
        return new ProjectTemplateFile(root.StrOr("name"), root["document"], hooks);
    }

    /// <summary>The file bytes: ids replaced by <c>project-0001</c>, <c>section-0001</c> and <c>task-1-2</c> references, pretty-printed with sorted keys.</summary>
    public byte[] Encoded()
    {
        var projectIds = Template.Projects.Select(p => p.StrOr("id")).OrderBy(x => x, StringComparer.Ordinal).Select((id, i) => (id, i)).ToDictionary(x => x.id, x => "project-" + (x.i + 1).ToString("D4", CultureInfo.InvariantCulture));
        var sectionIds = Template.Sections.Select(p => p.StrOr("id")).OrderBy(x => x, StringComparer.Ordinal).Select((id, i) => (id, i)).ToDictionary(x => x.id, x => "section-" + (x.i + 1).ToString("D4", CultureInfo.InvariantCulture));
        var document = Template.Document.Clone();
        document["projects"] = new JsonArray(Template.Projects.Select(src =>
        {
            var row = src.Clone(); row["id"] = projectIds[src.StrOr("id")];
            row["parent_id"] = projectIds.TryGetValue(src.StrOr("parent_id"), out var p) ? p : null;
            return (JsonNode?)row;
        }).ToArray());
        document["sections"] = new JsonArray(Template.Sections.Select(src =>
        {
            var row = src.Clone(); row["id"] = sectionIds[src.StrOr("id")]; row["project_id"] = projectIds[src.StrOr("project_id")];
            return (JsonNode?)row;
        }).ToArray());
        JsonObject Task(JsonObject src, string path)
        {
            var row = src.Clone();
            row["id"] = path;
            row["project_id"] = projectIds.TryGetValue(src.StrOr("project_id"), out var p) ? p : null;
            row["section_id"] = sectionIds.TryGetValue(src.StrOr("section_id"), out var s) ? s : null;
            row["labels"] = new JsonArray((src.Arr("labels") ?? []).Select(l => (JsonNode?)new JsonObject
            {
                ["name"] = (l as JsonObject)?.StrOr("name") ?? "", ["color"] = (l as JsonObject)?.StrOr("color") is { Length: > 0 } c ? c : "#e31e4b",
            }).ToArray());
            row["subtasks"] = new JsonArray((src.Arr("subtasks") ?? []).Select((c, i) => (JsonNode?)Task(c as JsonObject ?? new JsonObject(), path + "-" + (i + 1).ToString(CultureInfo.InvariantCulture))).ToArray());
            return row;
        }
        document["tasks"] = new JsonArray(Template.Tasks.Select((t, i) => (JsonNode?)Task(t, "task-" + (i + 1).ToString(CultureInfo.InvariantCulture))).ToArray());
        _ = new ProjectTemplate(document);
        var file = new JsonObject { ["format"] = "taskfold-template", ["version"] = Template.Document["version"]?.DeepClone(), ["name"] = Name, ["document"] = document };
        var bytes = Encoding.UTF8.GetBytes(ProjectTemplateCsv.Sorted(file)!.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return bytes.Length <= MaximumBytes ? bytes : throw new FeatureFailure("This template is too large to share as a file.");
    }

    /// <summary>The same template as a Taskfold workflow CSV.</summary>
    public byte[] EncodedCsv() => ProjectTemplateCsv.Encode(this);
}

/// <summary>The Taskfold workflow CSV (<c>taskfold-workflow-v1</c>): one metadata row, then one row per project, section and task (Swift <c>WorkflowTemplateCSV</c>).</summary>
public static class ProjectTemplateCsv
{
    /// <summary>The header.</summary>
    public static readonly IReadOnlyList<string> Columns = ["format", "document_version", "workflow", "name", "capabilities", "entity", "id", "parent_id", "project_id", "section_id", "title", "notes", "type", "priority", "estimate_minutes", "color", "order_index", "labels", "planned_offset", "deadline_offset", "repeat_start_offset", "repeat_end_offset", "due_time", "time_zone", "is_recurring", "recurrence_pattern"];
    /// <summary>Most data rows.</summary>
    public const int MaximumRows = 20_000;

    static FeatureFailure Fail(string m) => new(m);

    internal static JsonNode? Sorted(JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Sorted).ToArray()),
        null => null,
        _ => n.DeepClone(),
    };

    static string Cell(JsonNode? value) => value switch { null => "", JsonValue v when v.TryGetValue<string>(out var s) => WorkflowTemplateCsv.Escape(s), _ => Sorted(value)!.ToJsonString() };

    /// <summary>Writes the CSV: UTF-8, CRLF, every cell quoted, text cells protected from spreadsheet formulas.</summary>
    public static byte[] Encode(ProjectTemplateFile file)
    {
        var portable = ProjectTemplateFile.Read(file.Encoded()).Template;
        var version = SharedWire.Integer(portable.Document["version"]);
        var metadata = new Dictionary<string, string>
        {
            ["format"] = "taskfold-workflow-v1", ["document_version"] = version.ToString()!, ["workflow"] = portable.Kind.ToString().ToLowerInvariant(),
            ["name"] = WorkflowTemplateCsv.Escape(file.Name), ["capabilities"] = version == 2 ? "task_headings" : "",
        };
        var rows = new List<IReadOnlyList<string>> { Columns };
        void Append(string entity, JsonObject row, string parent = "")
        {
            var cells = new Dictionary<string, string>(metadata) { ["entity"] = entity };
            if (entity != "workflow")
            {
                foreach (var key in new[] { "id", "project_id", "section_id", "color", "order_index", "labels", "planned_offset", "deadline_offset", "repeat_start_offset", "repeat_end_offset", "due_time", "time_zone", "is_recurring", "recurrence_pattern", "priority" }) cells[key] = Cell(row[key]);
                cells["parent_id"] = WorkflowTemplateCsv.Escape(entity == "project" ? row.StrOr("parent_id") : parent);
                cells["title"] = WorkflowTemplateCsv.Escape(entity == "task" ? row.StrOr("title") : row.StrOr("name"));
                cells["notes"] = WorkflowTemplateCsv.Escape(row.StrOr("description"));
                cells["estimate_minutes"] = Cell(row["duration_minutes"]);
                if (entity == "task") cells["type"] = ProjectTemplate.KindOf(row) == "heading" ? "heading" : "task";
            }
            rows.Add(Columns.Select(c => cells.GetValueOrDefault(c, "")).ToList());
            if (rows.Count > MaximumRows + 2) throw Fail("This workflow is too large for CSV. Use its JSON file instead.");
        }
        Append("workflow", new JsonObject());
        foreach (var p in portable.Projects) Append("project", p);
        foreach (var s in portable.Sections) Append("section", s);
        void Task(JsonObject row, string parent = "")
        {
            Append("task", row, parent);
            foreach (var child in (row.Arr("subtasks") ?? []).OfType<JsonObject>()) Task(child, row.StrOr("id"));
        }
        foreach (var t in portable.Tasks) Task(t);
        var data = Encoding.UTF8.GetBytes(string.Join("\r\n", rows.Select(r => string.Join(",", r.Select(WorkflowTemplateCsv.Quote)))) + "\r\n");
        return data.Length <= ProjectTemplateFile.MaximumBytes ? data : throw Fail("This CSV exceeds 2.1 MB. Use the workflow’s JSON file instead.");
    }

    /// <summary>Strict bounded UTF-8 CSV parsing, including quoted newlines and doubled quotes.</summary>
    public static List<List<string>> Rows(byte[] data, int maximumColumns = 26)
    {
        if (data.Length > ProjectTemplateFile.MaximumBytes) throw Fail("Choose template text no larger than 2.1 MB.");
        var bytes = data.AsSpan(); if (bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191) bytes = bytes[3..];
        var result = new List<List<string>>(); var row = new List<string>(); var cell = new List<byte>();
        bool quoted = false, closed = false, started = false; var index = 0;
        void Field()
        {
            string text;
            try { text = new UTF8Encoding(false, true).GetString(cell.ToArray()); } catch (DecoderFallbackException) { throw Fail("This CSV is not valid UTF-8 text."); }
            row.Add(text); cell.Clear(); closed = false; started = false;
            if (row.Count > maximumColumns) throw Fail("The CSV has extra columns. Its source is unchanged.");
        }
        void Record()
        {
            Field(); result.Add(row); row = [];
            if (result.Count > MaximumRows + 2) throw Fail("Review up to 20,000 workflow rows at a time.");
        }
        while (index < bytes.Length)
        {
            var b = bytes[index++];
            if (quoted)
            {
                if (b == 34) { if (index < bytes.Length && bytes[index] == 34) { cell.Add(34); index++; } else { quoted = false; closed = true; } }
                else cell.Add(b);
            }
            else if (b == 44) Field();
            else if (b is 10 or 13) { if (b == 13 && index < bytes.Length && bytes[index] == 10) index++; Record(); }
            else if (b == 34 && !started && !closed) { quoted = true; started = true; }
            else
            {
                if (closed || b == 34) throw Fail("The CSV has an invalid quoted field. Check its quotes before importing.");
                started = true; cell.Add(b);
            }
        }
        if (quoted) throw Fail("The CSV ends inside a quoted field. Nothing has been imported.");
        if (started || closed || cell.Count > 0 || row.Count > 0) Record();
        return result;
    }

    /// <summary>Reads a Taskfold workflow CSV back into a template file (complete header, one definition, no stray fields).</summary>
    public static ProjectTemplateFile Decode(byte[] data, ProjectTemplateHooks? hooks = null)
    {
        var rows = Rows(data);
        if (rows.Count < 2 || !rows[0].SequenceEqual(Columns) || !rows.All(r => r.Count == Columns.Count)) throw Fail("Choose a Taskfold workflow CSV with its complete header. Other task CSV formats need a reviewed mapping.");
        var tables = rows.Skip(1).Select(r => Columns.Zip(r).ToDictionary(x => x.First, x => x.Second)).ToList();
        var meta = tables[0];
        var kind = meta["workflow"] switch { "project" => (ProjectTemplateKind?)ProjectTemplateKind.Project, "section" => ProjectTemplateKind.Section, "task" => ProjectTemplateKind.Task, _ => null };
        if (meta["format"] != "taskfold-workflow-v1" || meta["document_version"] is not ("1" or "2") || meta["entity"] != "workflow" || kind is null
            || meta["capabilities"] != (meta["document_version"] == "2" ? "task_headings" : "")) throw Fail("This workflow CSV requires a supported format and heading capability.");
        var metaKeys = new[] { "format", "document_version", "workflow", "name", "capabilities" };
        if (!tables.All(r => metaKeys.All(k => r[k] == meta[k]))) throw Fail("The CSV combines different workflow definitions. Import each file separately.");
        string Text(Dictionary<string, string> r, string k) => WorkflowTemplateCsv.Unescape(r.GetValueOrDefault(k, ""));
        JsonNode? Integer(Dictionary<string, string> r, string k)
        {
            var raw = r.GetValueOrDefault(k, "");
            if (raw.Length == 0) return null;
            if (!long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) || n.ToString(CultureInfo.InvariantCulture) != raw || Math.Abs((double)n) > 9_007_199_254_740_991) throw Fail($"The CSV’s {k} must be a whole number.");
            return n;
        }
        JsonNode? Structured(Dictionary<string, string> r, string k)
        {
            var raw = r.GetValueOrDefault(k, "");
            if (raw.Length == 0) return null;
            try { return Rec.Parse(raw) ?? JsonValue.Create<string?>(null); } catch (Exception e) when (e is JsonException or FormatException) { throw Fail($"The CSV’s {k} is not a valid structured value."); }
        }
        var common = new HashSet<string>(metaKeys) { "entity" };
        if (!Columns.Where(c => !common.Contains(c)).All(c => meta[c].Length == 0)) throw Fail("The workflow metadata row contains unexpected task fields.");
        var allowed = new Dictionary<string, HashSet<string>>
        {
            ["project"] = ["id", "parent_id", "title", "notes", "color", "order_index"], ["section"] = ["id", "project_id", "title", "order_index"],
            ["task"] = ["id", "parent_id", "project_id", "section_id", "title", "notes", "type", "priority", "estimate_minutes", "labels", "planned_offset", "deadline_offset", "repeat_start_offset", "repeat_end_offset", "due_time", "time_zone", "is_recurring", "recurrence_pattern"],
        };
        var projects = new List<JsonObject>(); var sections = new List<JsonObject>(); var tasks = new Dictionary<string, JsonObject>(); var parents = new Dictionary<string, string>(); var order = new List<string>();
        var v2 = meta["document_version"] == "2";
        foreach (var row in tables.Skip(1))
        {
            var entity = row["entity"];
            if (entity is not ("project" or "section" or "task") || Text(row, "id").Length == 0) throw Fail("The CSV has an unsupported row or missing reference.");
            if (!Columns.All(c => common.Contains(c) || allowed[entity].Contains(c) || row[c].Length == 0)) throw Fail("A CSV row contains fields that do not belong to its entity. Nothing has been discarded or imported.");
            var item = new JsonObject { ["id"] = Text(row, "id") };
            item[entity == "task" ? "title" : "name"] = Text(row, "title");
            if (entity != "section") item["description"] = Text(row, "notes");
            foreach (var k in new[] { "project_id", "section_id", "color" }) if (row[k].Length > 0) item[k] = Text(row, k);
            if (Integer(row, "order_index") is { } oi) item["order_index"] = oi;
            if (entity == "project") { if (Text(row, "parent_id").Length > 0) item["parent_id"] = Text(row, "parent_id"); projects.Add(item); }
            else if (entity == "section") sections.Add(item);
            else
            {
                if (tasks.ContainsKey(item.StrOr("id")) || row["type"] is not ("task" or "heading") || (row["type"] == "heading" && !v2)) throw Fail("The CSV has a duplicate task or unsupported task type.");
                if (v2) item["is_heading"] = row["type"] == "heading";
                foreach (var k in new[] { "priority", "planned_offset", "deadline_offset", "repeat_start_offset", "repeat_end_offset" }) if (Integer(row, k) is { } n) item[k] = n;
                if (Integer(row, "estimate_minutes") is { } em) item["duration_minutes"] = em;
                foreach (var k in new[] { "due_time", "time_zone" }) if (row[k].Length > 0) item[k] = Text(row, k);
                item["labels"] = Structured(row, "labels") ?? new JsonArray();
                if (Structured(row, "recurrence_pattern") is { } rp) item["recurrence_pattern"] = rp;
                if (row["is_recurring"].Length > 0)
                {
                    if (row["is_recurring"] is not ("true" or "false")) throw Fail("The CSV’s repeat setting must be true or false.");
                    item["is_recurring"] = row["is_recurring"] == "true";
                }
                tasks[item.StrOr("id")] = item; parents[item.StrOr("id")] = Text(row, "parent_id"); order.Add(item.StrOr("id"));
            }
        }
        var children = new Dictionary<string, List<string>>(); var roots = new List<string>();
        foreach (var id in order)
        {
            if (parents.TryGetValue(id, out var parent) && parent.Length > 0)
            {
                if (!tasks.ContainsKey(parent)) throw Fail("A CSV subtask refers to a missing parent.");
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = [];
                list.Add(id);
            }
            else roots.Add(id);
        }
        var seen = new HashSet<string>();
        JsonNode Build(string id, int depth)
        {
            if (depth > 10 || !seen.Add(id) || !tasks.TryGetValue(id, out var row)) throw Fail("The CSV task hierarchy is cyclic or too deep.");
            var copy = row.Clone();
            copy["subtasks"] = new JsonArray((children.TryGetValue(id, out var kids) ? kids : []).Select(k => (JsonNode?)Build(k, depth + 1)).ToArray());
            return copy;
        }
        var nested = roots.Select(r => (JsonNode?)Build(r, 0)).ToArray();
        if (seen.Count != tasks.Count) throw Fail("The CSV contains a disconnected task cycle.");
        var document = new JsonObject
        {
            ["version"] = v2 ? 2 : 1, ["kind"] = kind.Value.ToString().ToLowerInvariant(), ["projects"] = new JsonArray(projects.Select(p => (JsonNode?)p).ToArray()),
            ["sections"] = new JsonArray(sections.Select(s => (JsonNode?)s).ToArray()), ["tasks"] = new JsonArray(nested),
        };
        if (v2) document["capabilities"] = new JsonArray("task_headings");
        return new ProjectTemplateFile(Text(meta, "name"), document, hooks);
    }
}
