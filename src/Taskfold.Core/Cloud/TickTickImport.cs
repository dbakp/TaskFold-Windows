using System.Globalization;
using System.Text;

namespace Taskfold.Core;

// TickTick CSV backup -> Taskfold (Swift TickTickImport.swift). Pure text in, ImportPlan out. The file starts with a few preamble lines
// (date, version, a multi-line status legend); the header row follows, then one row per task or checklist task. Unknown columns are ignored
// and missing ones default, because TickTick changes the column set between versions. Built on the shared Imports.cs model.

/// <summary>The backup isn't readable. <see cref="Line"/> is the 1-based line of the first problem.</summary>
public sealed class TickTickBackupException(int line, string message) : Exception(message)
{
    /// <summary>1-based line of the first problem.</summary>
    public int Line { get; } = line;
}

/// <summary>Options for <see cref="TickTickBackupImport.Plan"/>.</summary>
public sealed record TickTickImportOptions
{
    /// <summary>Import completed and archived rows too.</summary>
    public bool IncludeCompleted { get; init; }
    /// <summary>"from-ticktick"; null turns the marker label off.</summary>
    public string? SourceLabel { get; init; } = ImportSource.TickTick.SourceLabel();
}

/// <summary>One CSV record: the 1-based line where it starts and its cells.</summary>
public sealed record TickTickCsvRecord(int Line, IReadOnlyList<string> Cells);

/// <summary>The TickTick mapper.</summary>
public static class TickTickBackupImport
{
    static readonly string[] Truthy = ["y", "yes", "true", "1"];

    /// <summary>Swift <c>.whitespaces</c>: spaces, tabs and other horizontal separators, not line breaks.</summary>
    static string TrimSpaces(string s)
    {
        static bool Horizontal(char c) => c == '\t' || char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
        int a = 0, b = s.Length;
        while (a < b && Horizontal(s[a])) a++;
        while (b > a && Horizontal(s[b - 1])) b--;
        return s[a..b];
    }

    static bool IsNewline(char c) => c is '\n' or '\r' or '\u000B' or '\u000C' or '\u0085' or (char)0x2028 or (char)0x2029;

    static int? Int(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;

    // MARK: CSV

    /// <summary>RFC 4180 reader: quoted fields, doubled quotes, commas and line breaks inside quotes, CRLF or LF, BOM.</summary>
    public static List<TickTickCsvRecord> ParseCsv(string text)
    {
        var records = new List<TickTickCsvRecord>();
        var cells = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false, justClosed = false;
        int line = 1, recordLine = 1, quoteLine = 1;
        int index = text.Length > 0 && text[0] == '﻿' ? 1 : 0;
        void EndRecord()
        {
            cells.Add(field.ToString()); field.Clear();
            records.Add(new TickTickCsvRecord(recordLine, cells)); cells = [];
        }
        while (index < text.Length)
        {
            var c = text[index];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (index + 1 < text.Length && text[index + 1] == '"') { field.Append('"'); index++; }
                    else { inQuotes = false; justClosed = true; }
                }
                else
                {
                    if (c == '\n') line++;
                    field.Append(c);
                }
            }
            else
            {
                switch (c)
                {
                    case '"':
                        if (field.Length == 0 && !justClosed) { inQuotes = true; quoteLine = line; }
                        else field.Append(c); // a stray quote inside an unquoted field is kept as text
                        break;
                    case ',': cells.Add(field.ToString()); field.Clear(); justClosed = false; break;
                    case '\r':
                        if (index + 1 < text.Length && text[index + 1] == '\n') index++;
                        EndRecord(); justClosed = false; line++; recordLine = line;
                        break;
                    case '\n': EndRecord(); justClosed = false; line++; recordLine = line; break;
                    default: field.Append(c); justClosed = false; break;
                }
            }
            index++;
        }
        if (inQuotes) throw new TickTickBackupException(quoteLine, "A quoted field starting on this line never closes.");
        if (field.Length > 0 || cells.Count > 0) EndRecord();
        return records;
    }

    // MARK: Plan

    sealed record Row(int Line, string Folder, string List, string Title, string Kind, string Tags, string Content, string Start, string Due,
        string Reminder, string Repeating, string Priority, string Status, string Created, string CompletedTime, string Zone, string AllDay,
        string Floating, string Column, string Id, string Parent, bool Checklist);

    /// <summary>Throws <see cref="TickTickBackupException"/> only when the text isn't a TickTick backup at all.</summary>
    public static ImportPlan Plan(string csv, TickTickImportOptions? options = null)
    {
        options ??= new TickTickImportOptions();
        var records = ParseCsv(csv);
        // Preamble rows have one cell. The first wider row has to be the header.
        var headerIndex = records.FindIndex(r => r.Cells.Count > 1);
        if (headerIndex < 0) throw new TickTickBackupException(Math.Max(1, records.Count > 0 ? records[^1].Line : 0), "This isn't a TickTick backup file.");
        var header = records[headerIndex];
        var names = header.Cells.Select(c => c.Trim().ToLowerInvariant()).ToList();
        if (!names.Contains("title") || !(names.Contains("list name") || names.Contains("folder name")))
            throw new TickTickBackupException(header.Line, "This isn't a TickTick backup file.");
        int? Column(params string[] choices)
        {
            foreach (var choice in choices) { var i = names.IndexOf(choice); if (i >= 0) return i; }
            return null;
        }
        int? cFolder = Column("folder name"), cList = Column("list name"), cTitle = Column("title"), cKind = Column("kind");
        int? cTags = Column("tags"), cContent = Column("content", "description"), cChecklist = Column("is check list", "is checklist");
        int? cStart = Column("start date"), cDue = Column("due date"), cReminder = Column("reminder"), cRepeat = Column("repeat");
        int? cPriority = Column("priority"), cStatus = Column("status"), cCreated = Column("created time"), cCompleted = Column("completed time");
        int? cZone = Column("timezone"), cAllDay = Column("is all day"), cFloating = Column("is floating"), cColumn = Column("column name");
        int? cTask = Column("taskid"), cParent = Column("parentid");

        var rows = new List<Row>();
        var builder = new ImportPlanBuilder(ImportSource.TickTick, "folder");
        builder.Note("Habits aren't imported. TickTick leaves them out of the backup.");
        foreach (var record in records.Skip(headerIndex + 1))
        {
            if (record.Cells.All(c => c.Trim().Length == 0)) continue;
            string Cell(int? i) => i is { } k && k < record.Cells.Count ? TrimSpaces(record.Cells[k]) : "";
            string Raw(int? i) => i is { } k && k < record.Cells.Count ? record.Cells[k] : "";
            if (record.Cells.Count == 1)
            {
                builder.Warn(null, "", $"Line {record.Line} isn't a task row and was skipped.");
                continue;
            }
            var isChecklist = Truthy.Contains(Cell(cChecklist).ToLowerInvariant()) || Cell(cKind).ToUpperInvariant() == "CHECKLIST";
            rows.Add(new Row(record.Line, Cell(cFolder), Cell(cList), Cell(cTitle), Cell(cKind).ToUpperInvariant(), Cell(cTags), Raw(cContent),
                Cell(cStart), Cell(cDue), Cell(cReminder), Cell(cRepeat), Cell(cPriority), Cell(cStatus), Cell(cCreated), Cell(cCompleted),
                Cell(cZone), Cell(cAllDay), Cell(cFloating), Cell(cColumn), Cell(cTask), Cell(cParent), isChecklist));
        }

        // Stable ids: TickTick's taskId, or a hash of what identifies the row when the column is missing.
        string RowId(Row r) => r.Id.Length == 0 ? ImportText.StableId([r.Folder, r.List, r.Title, r.Created, r.Start, r.Due, r.Column]) : r.Id;
        var firstById = new Dictionary<string, int>();
        for (var i = 0; i < rows.Count; i++) firstById.TryAdd(RowId(rows[i]), i);
        int Depth(int i)
        {
            int d = 0, current = i;
            var seen = new HashSet<int> { i };
            while (rows[current].Parent.Length > 0 && firstById.TryGetValue(rows[current].Parent, out var next) && seen.Add(next)) { d++; current = next; }
            return d;
        }
        var order = Enumerable.Range(0, rows.Count).OrderBy(Depth).ThenBy(i => i).ToList();

        var projectKeys = new Dictionary<string, ImportSourceKey>();
        var sectionKeys = new Dictionary<string, ImportSourceKey>();
        var imported = new Dictionary<string, int>();
        bool IsDone(Row r) => r.Status is "1" or "2";
        ImportSourceKey? Project(string folder, string list)
        {
            if (folder.Length == 0 && (list.Length == 0 || list.ToLowerInvariant() == "inbox")) return null;
            ImportSourceKey? parent = null;
            if (folder.Length > 0)
            {
                var folderId = "folder:" + folder.ToLowerInvariant();
                parent = projectKeys.TryGetValue(folderId, out var found) ? found : null;
                if (parent is null)
                {
                    var key = new ImportSourceKey(ImportSource.TickTick, ImportItemKind.Project, folderId);
                    projectKeys[folderId] = key; parent = key;
                    builder.Add(new ImportProject(key, folder, new ImportMapping("Folders", "Projects"), ParentKey: null, IsGrouping: true));
                }
                if (list.Length == 0) return parent;
            }
            var name = list.Length == 0 ? folder : list;
            var id = "list:" + folder.ToLowerInvariant() + "/" + name.ToLowerInvariant();
            if (projectKeys.TryGetValue(id, out var existing)) return existing;
            var listKey = new ImportSourceKey(ImportSource.TickTick, ImportItemKind.Project, id);
            projectKeys[id] = listKey;
            builder.Add(new ImportProject(listKey, name, parent is null ? new ImportMapping("Lists", "Projects") : new ImportMapping("Lists", "Sub-projects"), ParentKey: parent));
            return listKey;
        }

        foreach (var i in order)
        {
            var r = rows[i];
            if (IsDone(r) && !options.IncludeCompleted) { builder.SkipCompleted(); continue; }
            var id = RowId(r);
            if (imported.ContainsKey(id)) { builder.Warn(null, r.Title, $"Line {r.Line} repeats an earlier task id and was skipped."); continue; }
            if (r.Title.Length == 0 && ImportText.Trimmed(r.Content).Length == 0) { builder.Warn(null, "", $"Line {r.Line} has no title and was skipped."); continue; }
            var key = new ImportSourceKey(ImportSource.TickTick, ImportItemKind.Task, id);
            ImportSourceKey? parentKey = null;
            if (r.Parent.Length > 0)
            {
                if (firstById.TryGetValue(r.Parent, out var p) && imported.ContainsKey(RowId(rows[p]))) parentKey = new ImportSourceKey(ImportSource.TickTick, ImportItemKind.Task, RowId(rows[p]));
                else builder.Warn(key, r.Title, "Its parent task isn't in the backup (or was completed), so it is a task of its own.");
            }
            imported[id] = i;
            var title = r.Title.Length == 0 ? "Untitled" : r.Title;
            var task = new ImportTask(key, title);
            var mappings = new List<ImportMapping>();
            if (parentKey is { } pk) task = task with { ParentKey = pk };
            else
            {
                var projectKey = Project(r.Folder, r.List);
                task = task with { ProjectKey = projectKey };
                if (r.Column.Length > 0 && projectKey is { } owner)
                {
                    var sid = owner.Id + "#" + r.Column.ToLowerInvariant();
                    var section = new ImportSourceKey(ImportSource.TickTick, ImportItemKind.Section, sid);
                    if (!sectionKeys.ContainsKey(sid))
                    {
                        sectionKeys[sid] = section;
                        builder.Add(new ImportSection(section, owner, r.Column, new ImportMapping("Kanban columns", "Sections")));
                    }
                    task = task with { SectionKey = section };
                }
            }
            mappings.Add(task.IsSubtask ? new ImportMapping("Subtasks", "Subtasks") : new ImportMapping("Tasks", "Tasks"));
            var priority = PriorityOf(r.Priority);
            task = task with { Priority = priority };
            if (priority != 4) mappings.Add(new ImportMapping("Priority", "P1–P3"));
            var items = new List<(string Title, bool Done)>();
            if (r.Checklist) items = ChecklistItems(r.Content); else task = task with { Notes = ImportText.Trimmed(r.Content) };
            if (r.Checklist && items.Count == 0) task = task with { Notes = ImportText.Trimmed(r.Content) };
            var labels = new List<string>();
            foreach (var tag in r.Tags.Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var name = TrimSpaces(tag);
                if (name.StartsWith('#')) name = name[1..];
                if (builder.Label(name, new ImportMapping("Tags", "Labels")) is { } l) labels.Add(l);
            }
            if (options.SourceLabel is { } marker && builder.Label(marker, null) is { } m) labels.Add(m);
            task = task with { Labels = ImportText.Unique(labels) };
            // Dates: the due date wins; a start date alone stands in for it.
            var allDay = Truthy.Contains(r.AllDay.ToLowerInvariant());
            var floating = Truthy.Contains(r.Floating.ToLowerInvariant());
            var due = ParseDate(r.Due, r.Zone, floating, allDay);
            var start = ParseDate(r.Start, r.Zone, floating, allDay);
            if (r.Due.Length > 0 && due is null) builder.Warn(key, title, "Its due date can't be read and was left out.");
            if ((due ?? start) is { } when)
            {
                task = task with { DueDate = when.Day, DueTime = allDay ? null : when.Time };
                mappings.Add(new ImportMapping("Due dates", "Due dates"));
                if (due is not null && start is not null && start.Day != when.Day) builder.Warn(key, title, $"Its start date ({start.Day}) isn't kept; the due date is.");
            }
            if (r.Reminder.Length > 0)
            {
                var minutes = r.Reminder.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(ReminderMinutes).OfType<int>().ToList();
                if (minutes.Count == 0) builder.Warn(key, title, $"Its reminder ({r.Reminder}) can't be read and was left out.");
                else if (task.DueDate is null) builder.Warn(key, title, "It has a reminder but no date, so the reminder was left out.");
                else
                {
                    task = task with { Reminders = minutes.Select(n => new ImportReminder(BeforeMinutes: n)).ToList() };
                    mappings.Add(new ImportMapping("Reminders", "Reminders"));
                }
            }
            task = task with { CreatedAt = ImportText.ValidDay(ParseDate(r.Created, r.Zone, false, true)?.Day), Mappings = mappings };
            if (r.Repeating.Length > 0) task = builder.ApplyRecurrence(ParseRepeat(r.Repeating, task.DueDate), r.Repeating, task);
            if (IsDone(r)) task = task with { Completed = true, CompletedAt = ParseDate(r.CompletedTime, r.Zone, false, true)?.Day };
            builder.Add(task);
            for (var n = 0; n < items.Count; n++)
            {
                builder.Add(new ImportTask(new ImportSourceKey(ImportSource.TickTick, ImportItemKind.Task, id + "#" + n), items[n].Title)
                {
                    ParentKey = key, Completed = items[n].Done, Mappings = [new ImportMapping("Checklist items", "Subtasks")],
                });
            }
        }
        return builder.Plan;
    }

    // MARK: Fields

    /// <summary>0 none, 1 low, 3 medium, 5 high -> P4, P3, P2, P1.</summary>
    public static int PriorityOf(string value) => (Int(TrimSpaces(value)) ?? 0) switch { >= 5 => 1, 3 or 4 => 2, 1 or 2 => 3, _ => 4 };

    /// <summary>Checklist tasks keep their items as lines: "▫" open, "▪" done (older exports use "- [ ]").</summary>
    public static List<(string Title, bool Done)> ChecklistItems(string content)
    {
        var result = new List<(string, bool)>();
        foreach (var raw in new string(content.Select(c => IsNewline(c) ? '\n' : c).ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = TrimSpaces(raw);
            var done = false;
            foreach (var marker in new[] { "▪", "☑", "✅", "- [x]", "- [X]", "* [x]" })
                if (text.StartsWith(marker, StringComparison.Ordinal)) { done = true; text = text[marker.Length..]; break; }
            if (!done)
                foreach (var marker in new[] { "▫", "☐", "- [ ]", "* [ ]", "- ", "* " })
                    if (text.StartsWith(marker, StringComparison.Ordinal)) { text = text[marker.Length..]; break; }
            text = TrimSpaces(text);
            if (text.Length > 0) result.Add((text, done));
        }
        return result;
    }

    /// <summary>"2024-03-05T09:00:00+0000" read in the row's own zone, so an all-day task keeps the day the user picked.</summary>
    public static ImportDateTime? ParseDate(string text, string zone, bool floating, bool allDay)
    {
        var value = TrimSpaces(text);
        if (value.Length < 10 || ImportText.ValidDay(value) is not { } day) return null;
        if (value.Length < 16) return new ImportDateTime(day);
        var clock = value.Substring(11, 5);
        var literal = new ImportDateTime(day, ImportText.ValidTime(clock));
        if (floating) return literal;
        // Offset suffix after the seconds: Z, +0000, +00:00, optionally after fractional seconds.
        var tail = value[16..].TrimStart(c => c is ':' or '.' || char.IsDigit(c));
        var seconds = 0;
        if (tail.Length > 0 && tail[0] is '+' or '-')
        {
            var digits = new string(tail[1..].Where(char.IsDigit).ToArray());
            if (digits.Length != 4 || Int(digits[..2]) is not { } h || Int(digits[2..]) is not { } mi) return literal;
            seconds = (h * 3600 + mi * 60) * (tail[0] == '-' ? -1 : 1);
        }
        else if (tail.Length == 0 || tail[0] != 'Z') return literal;
        if (Math.Abs(seconds) > 18 * 3600) return literal;
        var parts = day.Split('-').Select(Int).ToList();
        var time = clock.Split(':').Select(Int).ToList();
        if (parts.Count != 3 || time.Count != 2 || parts.Any(p => p is null) || time.Any(p => p is null)) return literal;
        TimeZoneInfo target;
        try { target = TimeZoneInfo.FindSystemTimeZoneById(zone); } catch (Exception) { return literal; } // no usable zone: the offset's own clock
        DateTime local;
        try
        {
            var wall = new DateTime(parts[0]!.Value, parts[1]!.Value, parts[2]!.Value, 0, 0, 0, DateTimeKind.Unspecified).AddHours(time[0]!.Value).AddMinutes(time[1]!.Value);
            var utc = DateTime.SpecifyKind(wall.AddSeconds(-seconds), DateTimeKind.Utc);
            local = TimeZoneInfo.ConvertTimeFromUtc(utc, target);
        }
        catch (Exception) { return literal; }
        return new ImportDateTime(local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), local.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    static string TrimStart(this string s, Func<char, bool> drop) { var i = 0; while (i < s.Length && drop(s[i])) i++; return s[i..]; }

    /// <summary>"TRIGGER:-PT30M", "TRIGGER:PT0S", "-P1D", "TRIGGER:-P1DT9H". Minutes before the due time.</summary>
    public static int? ReminderMinutes(string text)
    {
        var value = TrimSpaces(text).ToUpperInvariant();
        if (value.StartsWith("TRIGGER:", StringComparison.Ordinal)) value = value[8..];
        if (value.StartsWith("TRIGGER;", StringComparison.Ordinal) && value.IndexOf(':') is var colon and >= 0) value = value[(colon + 1)..];
        var negative = false;
        if (value.StartsWith('-')) { negative = true; value = value[1..]; } else if (value.StartsWith('+')) value = value[1..];
        if (!value.StartsWith('P')) return null;
        value = value[1..];
        long total = 0;
        var number = new StringBuilder();
        bool inTime = false, any = false;
        foreach (var ch in value)
        {
            if (ch == 'T') { inTime = true; continue; }
            if (char.IsDigit(ch)) { number.Append(ch); continue; }
            if (!long.TryParse(number.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n > int.MaxValue) return null;
            number.Clear(); any = true;
            switch (ch, inTime)
            {
                case ('W', false): total += n * 7 * 1440; break;
                case ('D', false): total += n * 1440; break;
                case ('H', true): total += n * 60; break;
                case ('M', true): total += n; break;
                case ('S', true): total += n / 60; break;
                default: return null;
            }
            if (total > int.MaxValue) return null;
        }
        if (!any || number.Length > 0) return null;
        // A trigger after the due time (positive) can't be a "before" reminder.
        return negative || total == 0 ? (int)total : null;
    }

    // MARK: Repeat

    /// <summary>TickTick writes RFC 5545 rules, sometimes prefixed "RRULE:" or "ERULE:" and sometimes carrying extra keys.</summary>
    public static ImportRecurrenceRule? ParseRepeat(string text, string? due)
    {
        var body = TrimSpaces(text);
        foreach (var prefix in new[] { "RRULE:", "ERULE:" })
            if (body.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) body = body[prefix.Length..];
        var fields = new Dictionary<string, string>();
        foreach (var part in body.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && eq < part.Length - 1) fields[part[..eq].ToUpperInvariant()] = part[(eq + 1)..];
        }
        if (!fields.TryGetValue("FREQ", out var freq)) return null;
        ImportFrequency frequency;
        switch (freq.ToUpperInvariant())
        {
            case "DAILY": frequency = ImportFrequency.Daily; break;
            case "WEEKLY": frequency = ImportFrequency.Weekly; break;
            case "MONTHLY": frequency = ImportFrequency.Monthly; break;
            case "YEARLY": frequency = ImportFrequency.Yearly; break;
            default: return null;
        }
        // Keys that change the meaning in ways Taskfold has no field for (skip holidays, from-completion variants, minutely).
        if (fields.Keys.Any(k => k.StartsWith("TT_", StringComparison.Ordinal) || k is "BYHOUR" or "BYMINUTE" or "BYWEEKNO" or "BYYEARDAY")) return null;
        var rule = new ImportRecurrenceRule(frequency);
        if (fields.TryGetValue("INTERVAL", out var interval)) { if (Int(interval) is not { } n) return null; rule = rule with { Interval = n }; }
        var codes = new Dictionary<string, int> { ["SU"] = 0, ["MO"] = 1, ["TU"] = 2, ["WE"] = 3, ["TH"] = 4, ["FR"] = 5, ["SA"] = 6 };
        if (fields.TryGetValue("BYDAY", out var byDay))
        {
            var weekdays = new List<ImportWeekday>();
            foreach (var token in byDay.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var t = token.ToUpperInvariant();
                var code = t.Length >= 2 ? t[^2..] : t;
                var ordinal = t.Length >= 2 ? t[..^2] : "";
                if (!codes.TryGetValue(code, out var weekday)) return null;
                if (ordinal.Length > 0 && Int(ordinal) is null) return null;
                weekdays.Add(new ImportWeekday(weekday, ordinal.Length == 0 ? null : Int(ordinal)));
            }
            rule = rule with { Weekdays = weekdays };
        }
        if (fields.TryGetValue("BYMONTHDAY", out var byMonthDay))
        {
            var items = byMonthDay.Split(',', StringSplitOptions.RemoveEmptyEntries);
            var days = items.Select(Int).OfType<int>().ToList();
            if (days.Count != items.Length) return null;
            rule = rule with { MonthDays = days };
        }
        if (fields.TryGetValue("BYMONTH", out var byMonth))
        {
            var items = byMonth.Split(',', StringSplitOptions.RemoveEmptyEntries);
            var months = items.Select(Int).OfType<int>().ToList();
            if (months.Count != items.Length) return null;
            rule = rule with { Months = months };
        }
        if (fields.TryGetValue("BYSETPOS", out var pos)) { if (Int(pos) is not { } n) return null; rule = rule with { SetPosition = n }; }
        if (fields.TryGetValue("COUNT", out var count)) { if (Int(count) is not { } n) return null; rule = rule with { Count = n }; }
        if (fields.TryGetValue("UNTIL", out var until))
        {
            if (until.Length < 8 || !until[..8].All(char.IsDigit)) return null;
            rule = rule with { EndDay = $"{until[..4]}-{until[4..6]}-{until[6..8]}" };
        }
        return rule with { AnchorDay = due };
    }
}
