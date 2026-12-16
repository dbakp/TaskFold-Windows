using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// What the person has decided in a quick-add composer on top of the words they typed (the Mac's declined set plus <c>quickAddManual</c>).
/// A declined group is left alone by the parser, so its words stay in the title as plain text. A value picked by hand is a manual
/// field: it wins over the parsed one, and the parser group it replaces counts as declined.
/// </summary>
public sealed class QuickComposer
{
    /// <summary>Fields a composer lets the person set by hand (Mac manualFields).</summary>
    public static readonly string[] ManualFields = ["due_date", "due_time", "time_zone", "priority", "labels", "project_id", "section_id", "deadline_date",
        "duration_minutes", "is_recurring", "recurrence_pattern", "recurrence_end_date", "reminder_specs"];

    /// <summary>The parser group a manual choice for a field replaces (Mac supersedes).</summary>
    static readonly Dictionary<string, string> Supersedes = new()
    {
        ["due_date"] = "due_date", ["due_time"] = "due_time", ["priority"] = "priority", ["project_id"] = "project_id", ["section_id"] = "section_id",
        ["deadline_date"] = "deadline_date", ["duration_minutes"] = "duration_minutes", ["is_recurring"] = "recurrence", ["recurrence_pattern"] = "recurrence",
    };

    readonly HashSet<string> _declined = new(StringComparer.Ordinal);
    readonly JsonObject _manual = new();

    /// <summary>Raised after every change to the declined groups or the manual values.</summary>
    public event Action? Changed;

    /// <summary>Parser groups whose words stay in the title.</summary>
    public IReadOnlyCollection<string> Declined => _declined;

    /// <summary>Values picked by hand (a null value means "none", for example no date).</summary>
    public JsonObject Manual => _manual;

    /// <summary>True when nothing was declined and nothing picked.</summary>
    public bool IsEmpty => _declined.Count == 0 && _manual.Count == 0;

    /// <summary>Groups that a set of manual values has taken over.</summary>
    public static ISet<string> SupersededGroups(JsonObject manual)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, _) in manual) if (Supersedes.TryGetValue(key, out var group)) set.Add(group);
        return set;
    }

    /// <summary>The groups the parser must leave alone: declined, replaced by a manual choice, and any the surface adds (<paramref name="extra"/>).</summary>
    public ISet<string> Disabled(IEnumerable<string>? extra = null)
    {
        var set = new HashSet<string>(_declined, StringComparer.Ordinal);
        set.UnionWith(SupersededGroups(_manual));
        if (extra is not null) set.UnionWith(extra);
        return set;
    }

    /// <summary>The fields to save a new task with: the surface's defaults, with the manual values over them.</summary>
    public JsonObject Defaults(JsonObject? baseDefaults)
    {
        var result = baseDefaults?.Clone() ?? new JsonObject();
        foreach (var (key, value) in _manual) result[key] = value?.DeepClone();
        return result;
    }

    /// <summary>Declines parser groups: the words that made them stay in the title.</summary>
    public void Decline(IEnumerable<string> groups)
    {
        var changed = false;
        foreach (var group in groups) changed |= _declined.Add(group);
        if (changed) Changed?.Invoke();
    }

    /// <summary>Declines the group of a marked word (a click on it): the word stays in the title as plain text.</summary>
    public void Decline(QuickHighlightSpan span) => Decline([span.Token.Group]);

    /// <summary>Takes a declined group back so its words are read again.</summary>
    public void Restore(string group) { if (_declined.Remove(group)) Changed?.Invoke(); }

    /// <summary>Sets values by hand. Only <see cref="ManualFields"/> are accepted; a null value keeps an explicit "none".</summary>
    public void Set(JsonObject fields)
    {
        var changed = false;
        foreach (var (key, value) in fields)
        {
            if (!ManualFields.Contains(key)) continue;
            var before = _manual.TryGetPropertyValue(key, out var old) ? old : null;
            if (_manual.ContainsKey(key) && Row.Eq(before, value)) continue;
            _manual[key] = value?.DeepClone();
            changed = true;
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>Takes hand-picked values back, so the parsed or default ones show again.</summary>
    public void Clear(IEnumerable<string> fields)
    {
        var changed = false;
        foreach (var field in fields) changed |= _manual.Remove(field);
        if (changed) Changed?.Invoke();
    }

    /// <summary>Takes back every declined group (the field was emptied, as on the Mac), keeping hand-picked values.</summary>
    public void ClearDeclined() { if (_declined.Count == 0) return; _declined.Clear(); Changed?.Invoke(); }

    /// <summary>Forgets every decision (the field was emptied, or the task was added).</summary>
    public void Reset()
    {
        if (IsEmpty) return;
        _declined.Clear(); _manual.Clear();
        Changed?.Invoke();
    }
}

/// <summary>One chip of the composer: a recognised word or a property, with what its "x" and its picker do.</summary>
/// <param name="Kind">date, priority, label, project, section, person, reminder, deadline, estimate, other.</param>
/// <param name="Role">Colour role (date, project, label, priority, reminder, deadline, deadline-late, estimate, other).</param>
/// <param name="IsSet">False for the quiet "Date", "Priority", "Labels" and "Reminder" buttons that open a picker for something not set yet.</param>
/// <param name="DeclineGroups">Parser groups the "x" declines (their words stay in the title); empty when the value was picked by hand.</param>
/// <param name="ClearFields">Manual fields the "x" takes back when the value was picked by hand.</param>
/// <param name="Words">The typed words behind a parsed chip, for the "keep in the title" hint.</param>
public sealed record ComposerChip(string Id, string Kind, string Text, string Role, int Priority, bool IsSet, string[] DeclineGroups, string[] ClearFields, string Words)
{
    /// <summary>True when the chip has an "x".</summary>
    public bool CanRemove => DeclineGroups.Length > 0 || ClearFields.Length > 0;

    /// <summary>True when the value came from typed words, so the "x" keeps them as text.</summary>
    public bool Parsed => DeclineGroups.Length > 0;

    /// <summary>Hint on the "x".</summary>
    public string RemoveHint => Parsed ? "Keep “" + Words + "” in the title" : Kind switch
    {
        "date" => "Clear the chosen date", "priority" => "Clear the chosen priority", "label" => "Remove label “" + Text + "”",
        "project" => "Remove project “" + Text + "”", "section" => "Remove section “" + Text + "”",
        "deadline" => "Clear the chosen deadline", "estimate" => "Clear the chosen estimate", _ => "Remove",
    };
}

/// <summary>Builds the chips of a composer from the parsed entry and the hand-picked values (the Mac's tokenRow).</summary>
public static class QuickComposerChips
{
    static readonly string[] DateGroups = ["due_date", "due_time", "recurrence"];

    /// <summary>"Today", "Tomorrow", a weekday within the week, otherwise "6 Oct".</summary>
    public static string DayText(DateOnly day, DateOnly today)
    {
        var delta = day.DayNumber - today.DayNumber;
        return delta switch
        {
            0 => "Today", 1 => "Tomorrow", -1 => "Yesterday",
            > 1 and < 7 => day.ToString("dddd", System.Globalization.CultureInfo.CurrentCulture),
            _ => day.ToString(day.Year == today.Year ? "d MMM" : "d MMM yyyy", System.Globalization.CultureInfo.CurrentCulture),
        };
    }

    /// <summary>"Inbox", "Home" or "Home / Design": where the task goes.</summary>
    public static string Place(JsonObject effective, IEnumerable<JsonObject> projects, IEnumerable<JsonObject> sections)
    {
        var project = effective.Str("project_id") is { Length: > 0 } pid ? projects.FirstOrDefault(p => p.Id() == pid) : null;
        if (project is null) return "Inbox";
        var section = effective.Str("section_id") is { Length: > 0 } sid ? sections.FirstOrDefault(s => s.Id() == sid)?.StrOr("name") : null;
        return string.IsNullOrEmpty(section) ? project.StrOr("name", "Project") : project.StrOr("name", "Project") + " / " + section;
    }

    /// <summary>The footer line: "Adds to Inbox · Today", "Adds to Home", "Adds as a subtask · Tomorrow".</summary>
    public static string Footer(JsonObject effective, IEnumerable<JsonObject> projects, IEnumerable<JsonObject> sections, DateOnly today)
    {
        var head = effective.Str("parent_id") is { Length: > 0 } ? "Adds as a subtask" : "Adds to " + Place(effective, projects, sections);
        return Wire.ParseDay(effective.Str("due_date")) is { } day ? head + " \u00B7 " + DayText(day, today) : head;
    }

    /// <param name="entry">The parse of the typed words (already without declined groups).</param>
    /// <param name="effective">The task as it will be saved: defaults, hand-picked values and parsed words together.</param>
    /// <param name="composer">The decisions so far.</param>
    /// <param name="labels">The account's labels, to name picked label ids.</param>
    /// <param name="projects">The account's projects, to name a hand-picked one.</param>
    /// <param name="sections">The account's sections, to name a hand-picked one.</param>
    public static List<ComposerChip> Build(QuickEntry entry, JsonObject effective, QuickComposer composer, IReadOnlyList<JsonObject> labels, DateOnly today,
        IReadOnlyList<JsonObject>? projects = null, IReadOnlyList<JsonObject>? sections = null)
    {
        var chips = new List<ComposerChip>();
        var manual = composer.Manual;

        // Date, time and repeat: one chip, one "x" for the whole phrase ("tomorrow at 4pm" is one idea).
        var dateTokens = entry.Tokens.Where(t => DateGroups.Contains(t.Group)).ToList();
        var dateFields = new[] { "due_date", "due_time", "time_zone", "is_recurring", "recurrence_pattern", "recurrence_end_date" }.Where(manual.ContainsKey).ToArray();
        var day = Wire.ParseDay(effective.Str("due_date"));
        if (day is { } d)
        {
            var clock = effective.Str("due_time") is { Length: > 0 } time ? TimeFormat.Short(time) : null; // the culture the rest of the app shows times in ("15.00" in da-DK), not a fixed en-US
            var text = string.Join(" ", new[] { DayText(d, today), clock }.Where(s => !string.IsNullOrEmpty(s)));
            if (effective.Bool("is_recurring")) text += " · repeats";
            chips.Add(new ComposerChip("date", "date", text, "date", 0, true, dateTokens.Select(t => t.Group).Distinct().ToArray(), dateFields, string.Join(" ", dateTokens.Select(t => t.Text))));
        }
        else chips.Add(new ComposerChip("date", "date", "Date", "date", 0, false, [], [], ""));

        // Priority.
        var priority = effective.Int("priority", 4);
        var priorityTokens = entry.Tokens.Where(t => t.Group == "priority").ToList();
        if (priority is >= 1 and < 4)
            chips.Add(new ComposerChip("priority", "priority", "P" + priority, "priority", priority, true, priorityTokens.Select(t => t.Group).Distinct().ToArray(),
                manual.ContainsKey("priority") ? ["priority"] : [], string.Join(" ", priorityTokens.Select(t => t.Text))));
        else chips.Add(new ComposerChip("priority", "priority", "Priority", "priority", 0, false, [], [], ""));

        // Project and section: a typed #project or /section, or one picked by hand, is a chip (the footer still says where the task goes).
        // Click changes it from a picker; the "x" keeps typed words in the title, or takes a picked one back.
        var projectToken = entry.Tokens.FirstOrDefault(t => t.Group == "project_id");
        var projectId = effective.Str("project_id") ?? "";
        if (projectId.Length > 0 && (projectToken is not null || manual.ContainsKey("project_id")))
        {
            var name = projectToken?.Label is { Length: > 0 } typed ? typed : projects?.FirstOrDefault(p => p.Id() == projectId)?.StrOr("name") ?? "Project";
            chips.Add(projectToken is not null
                ? new ComposerChip("project", "project", name, "project", 0, true, ["project_id"], [], projectToken.Text)
                : new ComposerChip("project", "project", name, "project", 0, true, [], ["project_id", "section_id"], name));
        }
        var sectionToken = entry.Tokens.FirstOrDefault(t => t.Group == "section_id");
        var sectionId = effective.Str("section_id") ?? "";
        if (sectionId.Length > 0 && (sectionToken is not null || manual.ContainsKey("section_id")))
        {
            var name = sectionToken?.Label is { Length: > 0 } typed ? typed : sections?.FirstOrDefault(x => x.Id() == sectionId)?.StrOr("name") ?? "Section";
            chips.Add(sectionToken is not null
                ? new ComposerChip("section", "section", name, "project", 0, true, ["section_id"], [], sectionToken.Text)
                : new ComposerChip("section", "section", name, "project", 0, true, [], ["section_id"], name));
        }

        // Labels: one chip per typed @label, one per label picked by hand.
        var any = false;
        foreach (var token in entry.Tokens.Where(t => t.Group == "labels"))
        {
            chips.Add(new ComposerChip("label:" + token.Text, "label", token.Label.Length > 0 ? token.Label : token.Text, "label", 0, true, ["labels"], [], token.Text));
            any = true;
        }
        if (manual["labels"] is JsonArray picked)
            foreach (var id in picked.Select(Row.TextOf).Where(s => !string.IsNullOrEmpty(s)))
            {
                var name = labels.FirstOrDefault(l => l.Id() == id)?.StrOr("name") ?? id!;
                chips.Add(new ComposerChip("label:" + id, "label", name, "label", 0, true, [], [], name));
                any = true;
            }
        if (!any) chips.Add(new ComposerChip("labels", "label", "Labels", "label", 0, false, [], [], ""));

        // Reminders: typed ones keep their own chips; picked ones are counted.
        foreach (var token in entry.Tokens.Where(t => t.Group.StartsWith("reminder_specs", StringComparison.Ordinal)))
            chips.Add(new ComposerChip("reminder:" + token.Text, "reminder", token.Label.Length > 0 ? token.Label : token.Text, "reminder", 0, true, [token.Group], [], token.Text));
        var count = ReminderSpec.Rows(manual).Select(ReminderSpec.FromRow).Count(r => r is { Enabled: true } && r.Id != ReminderSpec.PlannedId);
        if (count > 0) chips.Add(new ComposerChip("reminders", "reminder", count == 1 ? "1 reminder" : count + " reminders", "reminder", 0, true, [], ["reminder_specs"], ""));
        else if (!entry.Tokens.Any(t => t.Group.StartsWith("reminder_specs", StringComparison.Ordinal))) chips.Add(new ComposerChip("reminders", "reminder", "Reminder", "reminder", 0, false, [], [], ""));

        // A deadline or estimate chosen by hand from the "more" menu (a typed one stays in the declinable row below).
        if (manual.ContainsKey("deadline_date") && Wire.ParseDay(effective.Str("deadline_date")) is { } deadline)
            chips.Add(new ComposerChip("deadline", "deadline", "Deadline " + DayText(deadline, today), deadline < today ? "deadline-late" : "deadline", 0, true, [], ["deadline_date"], ""));
        if (manual.ContainsKey("duration_minutes") && effective.Int("duration_minutes", 0) is > 0 and var minutes)
            chips.Add(new ComposerChip("estimate", "estimate", TimeFormat.Duration(minutes), "estimate", 0, true, [], ["duration_minutes"], ""));

        // Everything else that was recognised (a person, a deadline, an estimate, a planning slot).
        foreach (var token in entry.Tokens.Where(t => !DateGroups.Contains(t.Group) && t.Group is not ("priority" or "labels" or "project_id" or "section_id") && !t.Group.StartsWith("reminder_specs", StringComparison.Ordinal)))
            chips.Add(new ComposerChip("other:" + token.Id, token.Group == "assigned_to" ? "person" : "other", token.Label.Length > 0 ? token.Label : token.Text, QuickEntryHighlight.Role(token), 0, true, [token.Group], [], token.Text));
        return chips;
    }
}
