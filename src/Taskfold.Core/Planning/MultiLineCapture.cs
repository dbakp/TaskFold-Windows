using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core;

/// <summary>A user-facing failure of multi-line capture.</summary>
public sealed class MultiLineCaptureFailure : Exception
{
    /// <summary>Creates the failure.</summary>
    public MultiLineCaptureFailure(string message) : base(message) { }
}

/// <summary>One recognised line: the task as Quick Add would read it and its warnings.</summary>
/// <param name="Task">The parsed task row.</param>
/// <param name="Warnings">Parser warnings.</param>
public sealed record MultiLineParse(JsonObject Task, IReadOnlyList<string> Warnings);

/// <summary>
/// Seam for the Quick Add parser (QuickEntry(title, now, context, task).applying(to: task) plus warnings).
/// Receives the title and the draft task; returns the task with the line's recognised fields applied.
/// </summary>
public delegate MultiLineParse MultiLineLineParser(string title, JsonObject draft);

/// <summary>One reviewed line.</summary>
/// <param name="Number">1-based source line number (blank lines still count).</param>
/// <param name="Task">Draft task row.</param>
/// <param name="Warnings">Parser warnings.</param>
public sealed record MultiLineCaptureLine(int Number, JsonObject Task, IReadOnlyList<string> Warnings);

/// <summary>
/// Pasted text becomes one draft task per non-empty line (list markers and checkbox markers stripped).
/// The Swift original has no indentation-to-subtask rule, so none is ported. Self-contained.
/// </summary>
public static class MultiLineCapture
{
    /// <summary>At most this many lines per paste.</summary>
    public const int MaximumLines = 200;

    private static readonly string[] InheritedKeys =
    {
        "due_date", "due_time", "scheduled_at", "time_zone", "deadline_date", "duration_minutes", "priority", "labels",
        "reminders", "reminder_specs", "is_recurring", "recurrence_pattern", "recurrence_end_date"
    };
    private static readonly Regex Bullet = new(@"^(?:[-*•]\s+|\d+[.)]\s+)", RegexOptions.CultureInvariant);
    private static readonly Regex Checkbox = new(@"^\[[ xX]\]\s*", RegexOptions.CultureInvariant);

    /// <summary>A fresh task row with the same defaults as Swift <c>Record.task</c>.</summary>
    public static JsonObject NewTask(string user, string project, DateTimeOffset now) => new()
    {
        ["id"] = Guid.NewGuid().ToString("D").ToLowerInvariant(), ["user_id"] = user, ["title"] = "", ["description"] = "",
        ["completed"] = false, ["completion_version"] = 0, ["task_generation"] = Guid.NewGuid().ToString("D").ToLowerInvariant(),
        ["priority"] = 4, ["project_id"] = project.Length == 0 ? null : project, ["due_date"] = null,
        ["created_at"] = now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        ["labels"] = new JsonArray(), ["comments"] = new JsonArray(), ["attachments"] = new JsonArray(),
        ["reminders"] = new JsonArray(), ["is_recurring"] = false
    };

    private static bool IsNewline(char c) => c is '\n' or '\r' or (char)0x0B or (char)0x0C or (char)0x85 or (char)0x2028 or (char)0x2029;

    /// <summary>
    /// Builds the review lines. With <paramref name="recognize"/> false lines stay literal; otherwise
    /// <paramref name="parser"/> (when given) reads each title like Quick Add.
    /// </summary>
    public static List<MultiLineCaptureLine> Preview(string text, string account, string project = "", bool recognize = true,
        IReadOnlyDictionary<string, JsonNode?>? defaults = null, DateTimeOffset? now = null, MultiLineLineParser? parser = null)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(text) > 100_000) throw new MultiLineCaptureFailure("Paste up to 100 KB of task text at a time.");
        var stamp = now ?? DateTimeOffset.UtcNow;
        var raw = text.Replace("\r\n", "\n");
        var parts = new List<string>(); var current = new System.Text.StringBuilder();
        foreach (var c in raw) { if (IsNewline(c)) { parts.Add(current.ToString()); current.Clear(); } else current.Append(c); }
        parts.Add(current.ToString());
        var lines = new List<(int, string)>();
        for (var i = 0; i < parts.Count; i++)
        {
            var title = TrimWhitespace(parts[i]);
            title = Bullet.Replace(title, "");
            title = Checkbox.Replace(title, "");
            if (title.Length > 0) lines.Add((i + 1, title));
        }
        if (lines.Count > MaximumLines) throw new MultiLineCaptureFailure("Review up to 200 tasks at a time. Nothing has been added.");
        var result = new List<MultiLineCaptureLine>();
        foreach (var (number, title) in lines)
        {
            var task = NewTask(account, project, stamp);
            // Inherit capture choices only. Never reuse identity, completion, notes, discussion, files or child trees.
            if (defaults is not null)
            {
                foreach (var key in InheritedKeys) if (defaults.TryGetValue(key, out var value)) task[key] = value?.DeepClone();
                if (defaults.TryGetValue("project_id", out var p) && p is JsonValue pv && pv.TryGetValue<string>(out var ps) && ps == project)
                {
                    task["section_id"] = defaults.TryGetValue("section_id", out var s) ? s?.DeepClone() : null;
                    task["assigned_to"] = defaults.TryGetValue("assigned_to", out var a) ? a?.DeepClone() : null;
                }
            }
            task["title"] = title;
            if (recognize && parser is not null) { var parsed = parser(title, task); result.Add(new MultiLineCaptureLine(number, parsed.Task, parsed.Warnings)); }
            else result.Add(new MultiLineCaptureLine(number, task, Array.Empty<string>()));
        }
        return result;
    }

    private static string TrimWhitespace(string s)
    {
        var start = 0; var end = s.Length;
        while (start < end && IsSpace(s[start])) start++;
        while (end > start && IsSpace(s[end - 1])) end--;
        return s[start..end];
    }
    private static bool IsSpace(char c) => c == '\t' || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;
}
