using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

// Imports: the source-neutral import plan/preview model (Swift ImportPreview.swift) and the client side of the Todoist import
// (TodoistImport.swift). Skipped: ThingsImport (AppleScript), RemindersImport (EventKit), and TickTickImport (the CSV mapper), see port notes.

/// <summary>Where an import comes from.</summary>
public enum ImportSource { Reminders, TickTick, Things }
/// <summary>What one imported item is.</summary>
public enum ImportItemKind { Project, Section, Task, Label }

/// <summary>Labels for <see cref="ImportSource"/>.</summary>
public static class ImportSources
{
    /// <summary>The raw (lowercase) name used in source keys and metadata.</summary>
    public static string Raw(this ImportSource s) => s.ToString().ToLowerInvariant();
    /// <summary>"Reminders", "TickTick", "Things".</summary>
    public static string Title(this ImportSource s) => s switch { ImportSource.Reminders => "Reminders", ImportSource.TickTick => "TickTick", _ => "Things" };
    /// <summary>The marker label for everything one run brought in ("from-things").</summary>
    public static string SourceLabel(this ImportSource s) => "from-" + s.Raw();
}

/// <summary>A source item's identity: source, kind and the source's own id. Stored in <c>source_metadata</c>.</summary>
public readonly record struct ImportSourceKey(ImportSource Source, ImportItemKind Kind, string Id)
{
    /// <summary>"source:kind:id".</summary>
    public string RawValue => $"{Source.Raw()}:{Kind.ToString().ToLowerInvariant()}:{Id}";
    /// <summary>The <c>source_metadata</c> object.</summary>
    public JsonObject Metadata() => new() { ["provider"] = Source.Raw(), ["kind"] = Kind.ToString().ToLowerInvariant(), ["source_id"] = Id };

    /// <summary>Reads a key from <c>source_metadata</c>, or null.</summary>
    public static ImportSourceKey? FromMetadata(JsonNode? metadata)
    {
        if (metadata is not JsonObject o) return null;
        var source = Enum.GetValues<ImportSource>().Cast<ImportSource?>().FirstOrDefault(s => s!.Value.Raw() == o.Str("provider"));
        var kind = Enum.GetValues<ImportItemKind>().Cast<ImportItemKind?>().FirstOrDefault(k => k!.Value.ToString().ToLowerInvariant() == o.Str("kind"));
        return source is null || kind is null || o.StrOr("source_id").Length == 0 ? null : new ImportSourceKey(source.Value, kind.Value, o.StrOr("source_id"));
    }

    /// <summary>Every key already present in the rows (for the dedupe set).</summary>
    public static HashSet<ImportSourceKey> Existing(IEnumerable<JsonObject> rows) => rows.Select(r => FromMetadata(r["source_metadata"])).OfType<ImportSourceKey>().ToHashSet();
}

/// <summary>"In Things" to "In Taskfold" for one mapping row.</summary>
public readonly record struct ImportMapping(string From, string To);
/// <summary>A mapping row with its count.</summary>
public readonly record struct ImportMappingRow(string From, string To, int Count);
/// <summary>A civil date plus optional wall-clock time, in the user's own zone.</summary>
public sealed record ImportDateTime(string Day, string? Time = null);
/// <summary>A location reminder.</summary>
public sealed record ImportLocation(string Title, double Latitude, double Longitude, double Radius, bool Arriving);
/// <summary>A reminder: minutes before, at a date/time, or at a place (exactly one set).</summary>
public sealed record ImportReminder(int? BeforeMinutes = null, ImportDateTime? At = null, ImportLocation? Location = null);
/// <summary>Planning bucket.</summary>
public enum ImportPlanning { None, Evening, Someday }

/// <summary>A project (or area/folder grouping).</summary>
public sealed record ImportProject(ImportSourceKey Key, string Name, ImportMapping Mapping, string? Color = null, string Notes = "", ImportSourceKey? ParentKey = null, bool IsGrouping = false);
/// <summary>A section.</summary>
public sealed record ImportSection(ImportSourceKey Key, ImportSourceKey ProjectKey, string Name, ImportMapping Mapping);
/// <summary>A label; a null mapping marks the marker labels Taskfold adds itself.</summary>
public sealed record ImportLabel(ImportSourceKey Key, string Name, ImportMapping? Mapping);

/// <summary>A task or subtask. Priority is 1 (highest) to 4 (none).</summary>
public sealed record ImportTask(ImportSourceKey Key, string Title)
{
    /// <summary>Notes.</summary>
    public string Notes { get; init; } = "";
    /// <summary>Project.</summary>
    public ImportSourceKey? ProjectKey { get; init; }
    /// <summary>Section.</summary>
    public ImportSourceKey? SectionKey { get; init; }
    /// <summary>Parent task (subtasks inherit the project).</summary>
    public ImportSourceKey? ParentKey { get; init; }
    /// <summary>Priority.</summary>
    public int Priority { get; init; } = 4;
    /// <summary>Label names.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];
    /// <summary>Due day.</summary>
    public string? DueDate { get; init; }
    /// <summary>Due time.</summary>
    public string? DueTime { get; init; }
    /// <summary>Deadline day.</summary>
    public string? DeadlineDate { get; init; }
    /// <summary>Planning bucket.</summary>
    public ImportPlanning Planning { get; init; }
    /// <summary>An exact <c>recurrence_pattern</c> object.</summary>
    public JsonObject? Recurrence { get; init; }
    /// <summary>Reminders.</summary>
    public IReadOnlyList<ImportReminder> Reminders { get; init; } = [];
    /// <summary>Completed in the source.</summary>
    public bool Completed { get; init; }
    /// <summary>Completion instant.</summary>
    public string? CompletedAt { get; init; }
    /// <summary>Creation instant.</summary>
    public string? CreatedAt { get; init; }
    /// <summary>Mapping rows contributed.</summary>
    public IReadOnlyList<ImportMapping> Mappings { get; init; } = [];
    /// <summary>True when it has a parent.</summary>
    public bool IsSubtask => ParentKey is not null;
    /// <summary>True when it repeats.</summary>
    public bool IsRecurring => Recurrence is not null;
}

/// <summary>A "needs a look" line.</summary>
public sealed record ImportWarning(ImportSourceKey? Key, string ItemTitle, string Message)
{
    /// <summary>The display text: quoted title, colon, message.</summary>
    public string Text => ItemTitle.Length == 0 ? Message : $"“{ItemTitle}”: {Message}";
}

/// <summary>Counts shown in a preview.</summary>
public sealed record ImportCounts
{
    /// <summary>Groupings.</summary>
    public int Groupings { get; init; }
    /// <summary>Projects.</summary>
    public int Projects { get; init; }
    /// <summary>Sections.</summary>
    public int Sections { get; init; }
    /// <summary>Tasks.</summary>
    public int Tasks { get; init; }
    /// <summary>Subtasks.</summary>
    public int Subtasks { get; init; }
    /// <summary>Labels.</summary>
    public int Labels { get; init; }
    /// <summary>Recurring tasks.</summary>
    public int Recurring { get; init; }
    /// <summary>Completed tasks left out.</summary>
    public int CompletedSkipped { get; init; }
}

/// <summary>One wording for the summary, button, progress and done lines.</summary>
public static class ImportWording
{
    static string Part(int n, string one, string many, bool cap) { var w = n == 1 ? one : many; return n + " " + (cap ? char.ToUpperInvariant(w[0]) + w[1..] : w); }
    /// <summary>"3 tasks and 2 subtasks".</summary>
    public static string Items(int tasks, int subtasks, bool capitalized = false) =>
        subtasks == 0 ? Part(tasks, "task", "tasks", capitalized) : tasks == 0 ? Part(subtasks, "subtask", "subtasks", capitalized)
        : Part(tasks, "task", "tasks", capitalized) + " and " + Part(subtasks, "subtask", "subtasks", capitalized);
    /// <summary>"Added 11 tasks, 3 subtasks and 6 projects from Things."</summary>
    public static string Added(int tasks, int subtasks, int projects, string source)
    {
        var parts = new[] { (tasks, "task", "tasks"), (subtasks, "subtask", "subtasks"), (projects, "project", "projects") }.Where(p => p.Item1 > 0).Select(p => $"{p.Item1} " + (p.Item1 == 1 ? p.Item2 : p.Item3)).ToList();
        if (parts.Count == 0) parts = ["0 tasks"];
        var list = parts.Count == 1 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];
        return $"Added {list} from {source}.";
    }
}

/// <summary>What the person sees before importing.</summary>
public sealed record ImportPreview(ImportSource Source, ImportCounts Counts, IReadOnlyList<ImportMappingRow> Rows, IReadOnlyList<ImportWarning> Warnings, IReadOnlyList<string> Notes, int AlreadyImported, string Summary)
{
    /// <summary>Tasks plus subtasks.</summary>
    public int TaskTotal => Counts.Tasks + Counts.Subtasks;
    /// <summary>Warnings count.</summary>
    public int NeedsALook => Warnings.Count;
    /// <summary>Whether anything would be imported.</summary>
    public bool CanImport => TaskTotal + Counts.Projects + Counts.Groupings + Counts.Sections + Counts.Labels > 0;
    /// <summary>The button title.</summary>
    public string ImportTitle => "Import " + ImportWording.Items(Counts.Tasks, Counts.Subtasks, true);
    /// <summary>"N already imported" or null.</summary>
    public string? AlreadyImportedLine => AlreadyImported > 0 ? $"{AlreadyImported} already imported" : null;
}

/// <summary>The complete mapped result for one source. Parents come before children in every list.</summary>
public sealed class ImportPlan(ImportSource source)
{
    /// <summary>Source.</summary>
    public ImportSource Source { get; } = source;
    /// <summary>Projects.</summary>
    public List<ImportProject> Projects { get; set; } = [];
    /// <summary>Sections.</summary>
    public List<ImportSection> Sections { get; set; } = [];
    /// <summary>Labels.</summary>
    public List<ImportLabel> Labels { get; set; } = [];
    /// <summary>Tasks.</summary>
    public List<ImportTask> Tasks { get; set; } = [];
    /// <summary>Warnings.</summary>
    public List<ImportWarning> Warnings { get; set; } = [];
    /// <summary>Informational lines.</summary>
    public List<string> Notes { get; set; } = [];
    /// <summary>Completed tasks left out.</summary>
    public int CompletedSkipped { get; set; }
    /// <summary>"area", "folder" or null.</summary>
    public string? GroupingNoun { get; set; }

    /// <summary>Every key in the plan.</summary>
    public HashSet<ImportSourceKey> AllKeys => Projects.Select(p => p.Key).Concat(Sections.Select(s => s.Key)).Concat(Labels.Select(l => l.Key)).Concat(Tasks.Select(t => t.Key)).ToHashSet();

    /// <summary>The plan without anything an earlier run already brought in.</summary>
    public ImportPlan RemovingImported(ISet<ImportSourceKey> imported)
    {
        if (imported.Count == 0) return this;
        return new ImportPlan(Source)
        {
            Projects = Projects.Where(p => !imported.Contains(p.Key)).ToList(), Sections = Sections.Where(s => !imported.Contains(s.Key)).ToList(),
            Labels = Labels.Where(l => !imported.Contains(l.Key)).ToList(), Tasks = Tasks.Where(t => !imported.Contains(t.Key)).ToList(),
            Warnings = Warnings.Where(w => w.Key is not { } k || !imported.Contains(k)).ToList(), Notes = Notes, CompletedSkipped = CompletedSkipped, GroupingNoun = GroupingNoun,
        };
    }

    /// <summary>Counts, mapping rows and the one-line summary, ignoring anything already imported.</summary>
    public ImportPreview Preview(ISet<ImportSourceKey>? alreadyImported = null)
    {
        var imported = alreadyImported ?? new HashSet<ImportSourceKey>();
        var fresh = RemovingImported(imported);
        var groupings = fresh.Projects.Count(p => p.IsGrouping);
        var counts = new ImportCounts
        {
            Groupings = groupings, Projects = fresh.Projects.Count - groupings, Sections = fresh.Sections.Count, Labels = fresh.Labels.Count(l => l.Mapping is not null),
            Tasks = fresh.Tasks.Count(t => !t.IsSubtask), Subtasks = fresh.Tasks.Count(t => t.IsSubtask), Recurring = fresh.Tasks.Count(t => t.IsRecurring), CompletedSkipped = CompletedSkipped,
        };
        var order = new List<ImportMapping>(); var totals = new Dictionary<ImportMapping, int>();
        void Add(ImportMapping m) { if (!totals.ContainsKey(m)) order.Add(m); totals[m] = totals.GetValueOrDefault(m) + 1; }
        foreach (var p in fresh.Projects) Add(p.Mapping);
        foreach (var s in fresh.Sections) Add(s.Mapping);
        foreach (var t in fresh.Tasks) foreach (var m in t.Mappings) Add(m);
        foreach (var l in fresh.Labels) if (l.Mapping is { } m) Add(m);
        var rows = order.Select(m => new ImportMappingRow(m.From, m.To, totals[m])).ToList();
        var skipped = Tasks.Count(t => imported.Contains(t.Key));
        string? Part(int n, string one, string many) => n > 0 ? $"{n} " + (n == 1 ? one : many) : null;
        var pieces = new List<string?> { Part(counts.Tasks, "task", "tasks"), Part(counts.Subtasks, "subtask", "subtasks") };
        if (GroupingNoun is { } noun) pieces.Add(Part(counts.Groupings, noun, noun + "s"));
        pieces.Add(Part(counts.Projects, "project", "projects")); pieces.Add(Part(counts.Labels, "tag", "tags"));
        pieces.Add(Part(fresh.Warnings.Count, "needs a look", "need a look"));
        var summary = string.Join(" · ", pieces.OfType<string>());
        return new ImportPreview(Source, counts, rows, fresh.Warnings, Notes, skipped, summary.Length == 0 ? "Nothing new to import" : summary);
    }
}

/// <summary>Accumulates a plan while a mapper walks its source. Labels are shared case-insensitively.</summary>
public sealed class ImportPlanBuilder
{
    readonly Dictionary<string, string> labelNames = new();
    /// <summary>The plan so far.</summary>
    public ImportPlan Plan { get; }
    /// <summary>Starts a plan.</summary>
    public ImportPlanBuilder(ImportSource source, string? groupingNoun = null) { Plan = new ImportPlan(source) { GroupingNoun = groupingNoun }; }
    /// <summary>Adds a warning.</summary>
    public void Warn(ImportSourceKey? key, string title, string message) => Plan.Warnings.Add(new ImportWarning(key, title, message));
    /// <summary>Adds an informational line once.</summary>
    public void Note(string text) { if (!Plan.Notes.Contains(text)) Plan.Notes.Add(text); }
    /// <summary>Counts a skipped completed task.</summary>
    public void SkipCompleted() => Plan.CompletedSkipped++;
    /// <summary>Adds a project.</summary>
    public void Add(ImportProject p) => Plan.Projects.Add(p);
    /// <summary>Adds a section.</summary>
    public void Add(ImportSection s) => Plan.Sections.Add(s);
    /// <summary>Adds a task.</summary>
    public void Add(ImportTask t) => Plan.Tasks.Add(t);

    /// <summary>Registers a label once and returns the spelling to use on tasks (null for an empty name).</summary>
    public string? Label(string raw, ImportMapping? mapping)
    {
        var name = raw.Trim();
        if (name.Length == 0) return null;
        var folded = name.ToLowerInvariant();
        if (labelNames.TryGetValue(folded, out var existing)) return existing;
        labelNames[folded] = name;
        Plan.Labels.Add(new ImportLabel(new ImportSourceKey(Plan.Source, ImportItemKind.Label, folded), name, mapping));
        return name;
    }

    /// <summary>
    /// Applies a rule to a task: an exact rule becomes the recurrence; anything else leaves the task one-off, puts the rule text in its notes and
    /// adds one "needs a look" sentence. Never drops a rule silently.
    /// </summary>
    public ImportTask ApplyRecurrence(ImportRecurrenceRule? rule, string text, ImportTask task)
    {
        if (rule is null)
            return ImportText.Trimmed(text).Length > 0 ? Lossy(task, text, "its repeat rule can't be read") : task;
        if (rule.AnchorDay is null) rule = rule with { AnchorDay = task.DueDate };
        var result = rule.Pattern();
        return result.Pattern is { } p ? task with { Recurrence = p, Mappings = task.Mappings.Append(new ImportMapping("Repeating", "Recurrence")).ToList() } : Lossy(task, text, result.Reason!);
    }

    ImportTask Lossy(ImportTask task, string text, string reason)
    {
        var rule = ImportText.Trimmed(text);
        var edited = task with { Notes = ImportText.Appending("Repeats: " + (rule.Length == 0 ? "(rule not readable)" : rule), task.Notes) };
        Warn(task.Key, task.Title, $"Taskfold can't repeat this exactly ({reason}), so it is a single task and the rule is in its notes.");
        return edited;
    }
}

/// <summary>Text helpers shared by the mappers.</summary>
public static class ImportText
{
    /// <summary>A stable id for items without one: FNV-1a over the parts joined with U+001F, lowercase hex.</summary>
    public static string StableId(IEnumerable<string> parts)
    {
        ulong hash = 0xcbf29ce484222325;
        foreach (var b in Encoding.UTF8.GetBytes(string.Join("\u001F", parts))) hash = (hash ^ b) * 0x100000001b3;
        return hash.ToString("x", CultureInfo.InvariantCulture);
    }
    /// <summary>Distinct values, first occurrence wins.</summary>
    public static List<string> Unique(IEnumerable<string> values) { var seen = new HashSet<string>(); return values.Where(seen.Add).ToList(); }
    /// <summary>Trimmed text, never null.</summary>
    public static string Trimmed(string? v) => (v ?? "").Trim();
    /// <summary>Appends a paragraph to notes without disturbing what is there.</summary>
    public static string Appending(string line, string notes) { line = Trimmed(line); return line.Length == 0 ? notes : notes.Length == 0 ? line : notes + "\n\n" + line; }
    /// <summary>The first 10 characters when they form a real date.</summary>
    public static string? ValidDay(string? v) => v is { Length: >= 10 } && Wire.ParseDay(v) is not null ? v[..10] : null;
    /// <summary>The first 5 characters when they form HH:mm.</summary>
    public static string? ValidTime(string? v)
    {
        if (v is not { Length: >= 5 }) return null;
        var p = v[..5].Split(':');
        return p.Length == 2 && p[0].Length == 2 && p[1].Length == 2 && int.TryParse(p[0], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var h) && int.TryParse(p[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var m) && h is >= 0 and <= 23 && m is >= 0 and <= 59 ? v[..5] : null;
    }
    /// <summary>Whole days from one civil date to another.</summary>
    public static int? Days(string start, string end) => Wire.ParseDay(start) is { } a && Wire.ParseDay(end) is { } b ? b.DayNumber - a.DayNumber : null;
    /// <summary>"#RRGGBB" (uppercase, alpha dropped) from 6 or 8 hex digits, else null.</summary>
    public static string? Color(string? hex)
    {
        var t = Trimmed(hex); if (t.StartsWith('#')) t = t[1..];
        return (t.Length is 6 or 8) && t.All(Uri.IsHexDigit) ? "#" + t[..6].ToUpperInvariant() : null;
    }
}

/// <summary>Repeat frequency.</summary>
public enum ImportFrequency { Daily, Weekly, Monthly, Yearly }

/// <summary>A weekday with an optional ordinal. 0 is Sunday through 6 Saturday; ordinal 1 to 5 or -1 for last.</summary>
public readonly record struct ImportWeekday(int Weekday, int? Ordinal = null);

/// <summary>A repeat rule in source-neutral terms. <see cref="Pattern"/> either returns an exact Taskfold rule or says why not.</summary>
public sealed record ImportRecurrenceRule(ImportFrequency Frequency)
{
    /// <summary>Interval.</summary>
    public int Interval { get; init; } = 1;
    /// <summary>Weekdays.</summary>
    public IReadOnlyList<ImportWeekday> Weekdays { get; init; } = [];
    /// <summary>Month days.</summary>
    public IReadOnlyList<int> MonthDays { get; init; } = [];
    /// <summary>Months.</summary>
    public IReadOnlyList<int> Months { get; init; } = [];
    /// <summary>Set position.</summary>
    public int? SetPosition { get; init; }
    /// <summary>End day.</summary>
    public string? EndDay { get; init; }
    /// <summary>Occurrence count.</summary>
    public int? Count { get; init; }
    /// <summary>Repeat from completion.</summary>
    public bool FromCompletion { get; init; }
    /// <summary>Due day used when the rule leaves the day open.</summary>
    public string? AnchorDay { get; init; }

    /// <summary>An exact pattern, or the reason it is lossy.</summary>
    public readonly record struct Result(JsonObject? Pattern, string? Reason);

    static JsonArray Nums(IEnumerable<int> v) { var a = new JsonArray(); foreach (var i in v) a.Add(i); return a; }

    /// <summary>Converts to a Taskfold <c>recurrence_pattern</c> when that is exact.</summary>
    public Result Pattern()
    {
        static Result Lossy(string r) => new(null, r);
        if (Interval is < 1 or > 10000) return Lossy("the interval is out of range");
        var p = new JsonObject { ["interval"] = Interval };
        var sunday0 = Weekdays.Select(w => w.Weekday).ToList();
        if (!sunday0.All(d => d is >= 0 and <= 6)) return Lossy("it names a day Taskfold doesn't know");
        var anchor = AnchorDay is null ? null : Wire.ParseDay(AnchorDay);
        switch (Frequency)
        {
            case ImportFrequency.Daily:
                if (Weekdays.Count == 0 && MonthDays.Count == 0 && Months.Count == 0 && SetPosition is null) p["type"] = "daily";
                else if (Interval == 1 && sunday0.ToHashSet().SetEquals([1, 2, 3, 4, 5]) && Weekdays.All(w => w.Ordinal is null) && MonthDays.Count == 0 && Months.Count == 0 && SetPosition is null)
                { p["type"] = "weekly"; p["daysOfWeek"] = Nums([1, 2, 3, 4, 5]); }
                else return Lossy("it repeats daily on only some days");
                break;
            case ImportFrequency.Weekly:
                if (MonthDays.Count > 0 || Months.Count > 0 || SetPosition is not null || !Weekdays.All(w => w.Ordinal is null)) return Lossy("it combines weeks with positions or month days");
                p["type"] = "weekly";
                var days = sunday0.Distinct().Order().ToList();
                if (days.Count > 0) p["daysOfWeek"] = Nums(days);
                break;
            case ImportFrequency.Monthly:
                if (Months.Count > 0) return Lossy("it names months inside a monthly rule");
                p["type"] = "monthly";
                if (MonthDays.Count > 0)
                {
                    if (Weekdays.Count > 0 || SetPosition is not null) return Lossy("it mixes month days with weekdays");
                    if (!MonthDays.All(d => d is >= 1 and <= 31)) return Lossy("it repeats on the last days of the month");
                    var md = MonthDays.Distinct().Order().ToList();
                    if (md.Count == 1) p["dayOfMonth"] = md[0]; else p["daysOfMonth"] = Nums(md);
                }
                else if (Weekdays.Count > 0)
                {
                    if (Weekdays.Count != 1) return Lossy("it repeats on several weekdays of the month");
                    var day = Weekdays[0]; var ordinal = day.Ordinal ?? SetPosition;
                    if (ordinal is not { } o || !new[] { -1, 1, 2, 3, 4, 5 }.Contains(o)) return Lossy("it repeats on every such weekday of the month");
                    p["weekday"] = day.Weekday; p["weekdayOrdinal"] = o;
                }
                else if (SetPosition is not null) return Lossy("it uses a position rule");
                else if (anchor is { } a) p["dayOfMonth"] = a.Day;
                break;
            default:
                if (Weekdays.Count > 0 || SetPosition is not null) return Lossy("it repeats yearly on a weekday");
                if (Months.Count > 1 || MonthDays.Count > 1) return Lossy("it repeats on several months or days of the year");
                p["type"] = "yearly";
                int? month = Months.Count > 0 ? Months[0] : anchor?.Month, dom = MonthDays.Count > 0 ? MonthDays[0] : anchor?.Day;
                if (month is not (>= 1 and <= 12) || dom is not (>= 1 and <= 31)) return Lossy("the day of the year is unknown");
                p["monthOfYear"] = month; p["dayOfMonth"] = dom;
                break;
        }
        if (EndDay is not null) { if (ImportText.ValidDay(EndDay) is not { } d) return Lossy("its end date can't be read"); p["endDate"] = d; }
        if (Count is { } c) { if (c < 1) return Lossy("its count is invalid"); p["count"] = c; }
        if (FromCompletion) p["fromCompletion"] = true;
        return HabitRecurrence.Valid(p) ? new Result(p, null) : Lossy("Taskfold can't express it");
    }
}

/// <summary>The client side of the <c>import-todoist</c> edge function: a two-step (preview, then import) flow bound to a token and workspace.</summary>
public sealed class TodoistImportFlow
{
    /// <summary>One request to the edge function.</summary>
    public sealed class Request
    {
        /// <summary>Identity of this attempt (a late reply to an older attempt is ignored).</summary>
        public Guid Id { get; } = Guid.NewGuid();
        /// <summary>Trimmed API token.</summary>
        public string Token { get; init; } = "";
        /// <summary>Workspace the request belongs to.</summary>
        public string Workspace { get; init; } = "";
        /// <summary>True for a preview.</summary>
        public bool PreviewOnly { get; init; }
        /// <summary>The account the approved preview named (empty for a preview).</summary>
        public string SourceAccount { get; init; } = "";
        /// <summary>Whether this client can import headings.</summary>
        public bool SupportsHeadings { get; init; }
        /// <summary>The captured heading counts, when approved.</summary>
        public JsonObject? HeadingApproval { get; init; }
        /// <summary>The JSON body to POST.</summary>
        public JsonObject Body()
        {
            var v = new JsonObject { ["userToken"] = Token, ["preview"] = PreviewOnly, ["stream"] = false, ["sourceAccount"] = SourceAccount.Length == 0 ? null : SourceAccount };
            if (SupportsHeadings) v["capabilities"] = new JsonArray("task_headings");
            if (HeadingApproval is not null) v["headingApproval"] = HeadingApproval.DeepClone();
            return v;
        }
    }

    /// <summary>Counts a preview must carry.</summary>

    public static readonly string[] CountKeys = ["projects", "sections", "labels", "tasks", "subtasks", "comments"];
    /// <summary>Counts a receipt must carry.</summary>
    public static readonly string[] ResultKeys = ["projectsImported", "sectionsImported", "labelsImported", "tasksImported", "subtasksImported", "commentsImported", "projectsSkipped", "sectionsSkipped", "labelsSkipped", "tasksSkipped"];

    string? previewWorkspace;
    /// <summary>The token as typed.</summary>
    public string Token { get; private set; } = "";
    /// <summary>The approved preview row.</summary>
    public JsonObject? Preview { get; private set; }
    /// <summary>The import receipt.</summary>
    public JsonObject? Result { get; private set; }
    /// <summary>The request in flight.</summary>
    public Request? Active { get; private set; }
    /// <summary>A user-facing message about the last failure.</summary>
    public string? Message { get; private set; }

    /// <summary>A request is in flight.</summary>

    public bool Busy => Active is not null;
    /// <summary>Headings (roots plus subtasks) in the preview.</summary>
    public int HeadingCount => (int)((FeatureSupport.StrictInteger(Preview?.Obj("headings")?["roots"], 0, long.MaxValue / 2) ?? 0) + (FeatureSupport.StrictInteger(Preview?.Obj("headings")?["subtasks"], 0, long.MaxValue / 2) ?? 0));
    /// <summary>Headings absent or importable.</summary>
    public bool HeadingImportAvailable => HeadingCount == 0 || Preview?.Obj("headings")?["available"] is JsonValue v && v.GetValueKind() == JsonValueKind.True;
    /// <summary>A preview exists and nothing blocks the import.</summary>
    public bool CanImport => !Busy && Preview is not null && HeadingImportAvailable;
    /// <summary>Token length is 16 to 512.</summary>
    public bool CanPreview => !Busy && Token.Trim().Length is >= 16 and <= 512;
    /// <summary>Warnings from the preview or receipt.</summary>
    public IReadOnlyList<string> Warnings => (Preview ?? Result)?.Arr("warnings")?.Select(w => w?.GetValue<string>() ?? "").ToList() ?? [];

    /// <summary>Editing the token drops any preview, receipt and message (ignored while busy).</summary>
    public void UpdateToken(string value)
    {
        if (Busy || value == Token) return;
        Token = value; Preview = null; Result = null; previewWorkspace = null; Message = null;
    }

    /// <summary>Starts a preview or the import. An import needs a preview made in the same workspace.</summary>
    public Request Begin(bool previewOnly, string workspace, bool supportsHeadings = false)
    {
        if (!CanPreview) throw new FeatureFailure("Enter your Todoist API token before previewing.");
        if (!previewOnly)
        {
            if (previewWorkspace != workspace || Preview is null) throw new FeatureFailure("Preview this import again before importing.");
            if (!HeadingImportAvailable || (HeadingCount != 0 && !supportsHeadings))
                throw new FeatureFailure("This import contains headings. Keep this preview and use a supported workspace after heading import is enabled.");
        }
        JsonObject? approval = null;
        if (!previewOnly && Preview?.Has("headings") == true)
            approval = new JsonObject { ["roots"] = Preview.Obj("headings")?["roots"]?.DeepClone() ?? 0, ["subtasks"] = Preview.Obj("headings")?["subtasks"]?.DeepClone() ?? 0 };
        var request = new Request { Token = Token.Trim(), Workspace = workspace, PreviewOnly = previewOnly, SourceAccount = previewOnly ? "" : Preview!.StrOr("sourceAccount"), SupportsHeadings = supportsHeadings, HeadingApproval = approval };
        Active = request; Message = null;
        if (previewOnly) { Preview = null; Result = null; previewWorkspace = null; }
        return request;
    }

    static bool Count(JsonNode? n, long max = 1_000_000_000) => FeatureSupport.StrictInteger(n, 0, max) is not null;

    /// <summary>Validates a response; true only for a validated import receipt in the originating workspace. Throws <see cref="FeatureFailure"/> when it cannot be verified.</summary>
    public bool Accept(JsonObject row, Request request, string workspace)
    {
        if (Active?.Id != request.Id) return false;
        if (request.Workspace != workspace) { Reset(); Message = "The workspace changed. Preview the import again."; return false; }
        var account = row.Str("sourceAccount");
        if (string.IsNullOrEmpty(account) || account.EnumerateRunes().Count() > 200 || row["warnings"] is not JsonArray warnings
            || !warnings.All(w => w is JsonValue v && v.GetValueKind() == JsonValueKind.String))
            throw new FeatureFailure("Taskfold could not verify the import response. Preview and retry safely.");
        var keys = request.PreviewOnly ? CountKeys : ResultKeys;
        var counts = request.PreviewOnly ? row.Obj("counts") ?? new JsonObject() : row;
        var flag = (string k) => row[k] is JsonValue f && f.GetValueKind() == JsonValueKind.True;
        if (!keys.All(k => Count(counts[k])) || !(request.PreviewOnly ? flag("preview") : flag("success") && account == request.SourceAccount))
            throw new FeatureFailure("Taskfold did not confirm the import. Preview and retry safely using the same account.");
        if (request.PreviewOnly && request.SupportsHeadings && !row.Has("headings"))
            throw new FeatureFailure("The import service does not support heading review yet. Your source is unchanged; try again after the service is updated.");
        if (request.PreviewOnly && row.Has("headings"))
        {
            var info = row.Obj("headings") ?? new JsonObject();
            var ok = FeatureSupport.StrictInteger(info["version"], 1, 1) is not null && info["available"] is JsonValue av && av.GetValueKind() is JsonValueKind.True or JsonValueKind.False
                && new[] { "roots", "subtasks" }.All(k => FeatureSupport.StrictInteger(info[k], 0, FeatureSupport.StrictInteger(counts[k == "roots" ? "tasks" : "subtasks"], 0, long.MaxValue / 2) ?? 0) is not null)
                && (!(info["available"] is JsonValue a2 && a2.GetValueKind() == JsonValueKind.True) || request.SupportsHeadings);
            if (!ok) throw new FeatureFailure("Taskfold could not verify this heading preview. Preview again with a supported app.");
        }
        if (!request.PreviewOnly && request.HeadingApproval is { } approval
            && (FeatureSupport.StrictInteger(approval["roots"], 0, long.MaxValue / 2) ?? 0) + (FeatureSupport.StrictInteger(approval["subtasks"], 0, long.MaxValue / 2) ?? 0) > 0)
        {
            if (FeatureSupport.StrictInteger(row["formatVersion"], 2, 2) is null || !Rec.Same(row["capabilities"], new JsonArray("task_headings")))
                throw new FeatureFailure("Taskfold could not confirm the heading format. Your approved preview is kept for a safe retry.");
        }
        Active = null;
        if (request.PreviewOnly) { Preview = row; previewWorkspace = workspace; return false; }
        Result = row; Preview = null; previewWorkspace = null; Token = ""; return true;
    }

    /// <summary>Records a failed attempt (ignored for a superseded request). A lost reply to an import keeps the approved source for a safe retry.</summary>
    public void Fail(Exception error, Request request, string workspace)
    {
        if (Active?.Id != request.Id) return;
        if (request.Workspace != workspace) { Reset(); return; }
        Active = null;
        var transport = error is HttpRequestException or TimeoutException or TaskCanceledException or IOException;
        Message = !request.PreviewOnly && transport
            ? "Taskfold couldn’t confirm the import. It may already have saved. Retry this import safely: previously imported items and your Taskfold edits are preserved."
            : error.Message;
    }

    /// <summary>Clears everything.</summary>
    public void Reset() { Token = ""; Preview = null; Result = null; previewWorkspace = null; Active = null; Message = null; }

    /// <summary>"Tasks imported" or "Tasks already imported" for a receipt key.</summary>
    public static string ResultTitle(string key)
    {
        var skipped = key.EndsWith("Skipped", StringComparison.Ordinal);
        var noun = key[..^(skipped ? 7 : 8)];
        return char.ToUpperInvariant(noun[0]) + noun[1..] + (skipped ? " already imported" : " imported");
    }
}

/// <summary>Explicit repair for old imported copies whose original Todoist title began with "* ": convert to a heading, optionally dropping the marker.</summary>
public sealed class TodoistHeadingConversion
{
    /// <summary>The row as captured.</summary>
    public JsonObject Captured { get; }
    /// <summary>The original Todoist content.</summary>
    public string SourceTitle { get; }
    TodoistHeadingConversion(JsonObject row, string title) { Captured = row; SourceTitle = title; }

    /// <summary>Returns a conversion when the row is an open ordinary task imported from Todoist with a "* " prefixed original title.</summary>
    public static TodoistHeadingConversion? From(JsonObject row)
    {
        if (!row.IsNull("is_heading") && !(row["is_heading"] is JsonValue h && h.GetValueKind() == JsonValueKind.False)) return null;
        if (!(row.IsNull("completed") || row["completed"] is JsonValue c && c.GetValueKind() == JsonValueKind.False) || !row.IsNull("completed_at")) return null;
        var meta = row.Obj("source_metadata");
        if (meta?.Str("provider") != "todoist" || meta.Obj("original")?.Str("content") is not { } title) return null;
        if (!title.StartsWith("* ", StringComparison.Ordinal) || title[2..].Trim().Length == 0 || row.Str("title") is not { } cur || cur.Trim().Length == 0) return null;
        return new TodoistHeadingConversion(row, title);
    }

    /// <summary>The current title has a removable "* " marker.</summary>
    public bool CanRemoveMarker => Captured.StrOr("title").StartsWith("* ", StringComparison.Ordinal) && Captured.StrOr("title")[2..].Trim().Length > 0;
    /// <summary>The title was edited after import.</summary>
    public bool TitleChangedSinceImport => !string.Equals(Captured.StrOr("title"), SourceTitle, StringComparison.Ordinal);
    /// <summary>Whether the marker is removed unless the person chooses otherwise.</summary>
    public bool RemoveMarkerByDefault => CanRemoveMarker && !TitleChangedSinceImport;
    /// <summary>The row still equals the captured one exactly.</summary>
    public bool Matches(JsonObject current) => Rec.Same(Captured, current);
    /// <summary>The title that would result.</summary>
    public string Title(bool removingMarker) => removingMarker && CanRemoveMarker ? Captured.StrOr("title")[2..] : Captured.StrOr("title");

    /// <summary>The edited row. Throws when the row changed or headings are unavailable.</summary>
    public JsonObject Applying(JsonObject current, bool removingMarker, bool authoringEnabled)
    {
        if (!authoringEnabled || !Matches(current) || From(current) is null)
            throw new FeatureFailure("This task or heading availability changed. Close this review and reopen it from the current task. Your work is unchanged.");
        if (removingMarker && !CanRemoveMarker) throw new FeatureFailure("Keep the current title; it has no removable imported marker.");
        var edited = current.Clone(); edited["is_heading"] = true; edited["title"] = Title(removingMarker);
        return edited;
    }
}
