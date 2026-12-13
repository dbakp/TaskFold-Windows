using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The wording and bookkeeping of the "Add multiple tasks" review (Mac: MultiLineCaptureView): the facts shown under each line,
/// the button and strip texts, and the rows that are finally written. Pure; the dialog only draws it.
/// </summary>
public static class MultiTaskReview
{
    /// <summary>"1 task" / "3 tasks".</summary>
    public static string Count(int n, string noun = "task") => n.ToString(CultureInfo.InvariantCulture) + " " + noun + (n == 1 ? "" : "s");

    /// <summary>The review heading ("Review 3 tasks").</summary>
    public static string Heading(int n) => "Review " + Count(n);

    /// <summary>The save button ("Add 3 tasks").</summary>
    public static string AddButton(int n) => "Add " + Count(n);

    /// <summary>The undoable step and the strip text ("Added 3 tasks").</summary>
    public static string Label(int n) => "Added " + Count(n);

    /// <summary>
    /// The values that will be saved for a line, joined with " · ": project (Inbox when none), section, planned date and time,
    /// priority, deadline, estimate, assignee, repeat, reminders and labels.
    /// </summary>
    public static string Details(JsonObject task, Func<string, string?> projectName, Func<string, string?> sectionName,
        Func<string, string?> labelName, Func<string, string>? assigneeName = null)
    {
        var parts = new List<string> { task.StrOr("project_id") is { Length: > 0 } p ? projectName(p) ?? "Inbox" : "Inbox" };
        if (task.StrOr("section_id") is { Length: > 0 } s && sectionName(s) is { Length: > 0 } section) parts.Add(section);
        var due = task.StrOr("due_date");
        if (due.Length > 0) parts.Add(due + (task.StrOr("due_time") is { Length: > 0 } time ? " " + (time.Length >= 5 ? time[..5] : time) : ""));
        if (task.Int("priority", 4) < 4) parts.Add(PriorityLabel.Long(task.Int("priority", 4)));
        if (task.StrOr("deadline_date") is { Length: > 0 } deadline) parts.Add("Deadline " + deadline);
        if (task.Int("duration_minutes") > 0) parts.Add(TimeFormat.Duration(task.Int("duration_minutes")));
        if (task.StrOr("assigned_to") is { Length: > 0 } who) parts.Add(assigneeName?.Invoke(who) ?? who);
        if (task.Bool("is_recurring")) parts.Add("Repeats");
        var reminders = ReminderSpec.Rows(task).Count;
        if (reminders > 0) parts.Add(Count(reminders, "reminder"));
        foreach (var label in Row.ListOf(task["labels"]))
        {
            var id = label is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";
            if (id.Length > 0) parts.Add("@" + (labelName(id) ?? id));
        }
        return string.Join(" · ", parts);
    }

    /// <summary>True when the chosen lines can be added: at least one, and none with an empty title.</summary>
    public static bool CanAdd(IReadOnlyList<JsonObject> chosen) => chosen.Count > 0 && chosen.All(t => t.StrOr("title").Trim().Length > 0);

    /// <summary>
    /// The rows to write, in the order of the pasted lines: titles trimmed and defaults filled; each is stamped one second after the
    /// one before so hand order follows the paste.
    /// </summary>
    public static List<JsonObject> Rows(IEnumerable<JsonObject> chosen, DateTimeOffset start)
    {
        var rows = new List<JsonObject>();
        var i = 0;
        foreach (var task in chosen)
        {
            var row = task.Clone();
            row["title"] = task.StrOr("title").Trim();
            row["created_at"] = Wire.Instant(start.AddSeconds(i++));
            MutationCapture.FillTaskDefaults(row);
            rows.Add(row);
        }
        return rows;
    }
}
