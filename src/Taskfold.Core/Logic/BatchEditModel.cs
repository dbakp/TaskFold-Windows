using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>What a batch editor row shows: one value every task has, nothing, or "Mixed" with a hint of what the tasks have.</summary>
public sealed record BatchSummary(bool IsMixed, string Value, string Hint)
{
    /// <summary>True when every task has no value.</summary>
    public bool IsNone => !IsMixed && Value.Length == 0;

    /// <summary>The text of the row: the shared value, "None", or "Mixed" with its hint after a dot.</summary>
    public string Text => IsMixed ? (Hint.Length == 0 ? "Mixed" : "Mixed  · " + Hint) : Value.Length == 0 ? "None" : Value;
}

/// <summary>The labels of a selection: on every task, or on some of them (with how many).</summary>
public sealed record BatchLabels(IReadOnlyList<string> Shared, IReadOnlyList<(string Id, int Count)> Partial);

/// <summary>
/// The batch editor of several selected tasks (the Mac's BatchTaskEditor): what the tasks share or where they differ, and the field patches
/// that apply one choice to all of them. Pure; the view only draws it and runs the edits as one undoable step.
/// </summary>
public static class BatchEditModel
{
    /// <summary>"3 tasks".</summary>
    public static string Title(int count) => count + " tasks";

    /// <summary>Several values into one row: a single distinct value, or Mixed with up to three of the values as the hint.</summary>
    public static BatchSummary Summarize(IEnumerable<string> values)
    {
        var distinct = values.Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count <= 1) return new(false, distinct.Count == 1 ? distinct[0] : "", "");
        return new(true, "", string.Join(", ", distinct.Where(v => v.Length > 0).Take(3)));
    }

    /// <summary>"P1" … "P3", or "None" for the lowest.</summary>
    public static string PriorityName(int priority) => priority is >= 1 and <= 3 ? "P" + priority : "None";

    /// <summary>The priority row.</summary>
    public static BatchSummary Priority(IEnumerable<JsonObject> tasks)
        => Summarize(tasks.Select(t => PriorityName(t.Int("priority"))).Distinct().OrderBy(n => n == "None" ? "Z" : n, StringComparer.Ordinal));

    /// <summary>The When row. <paramref name="day"/> names a planned day ("Today", "Tue 12 Dec"); a time of day follows it.</summary>
    public static BatchSummary When(IEnumerable<JsonObject> tasks, Func<DateOnly, string> day, System.Globalization.CultureInfo? culture = null)
        => Summarize(tasks.Select(t => Wire.ParseDay(t.Str("due_date")) is { } d ? (day(d) + (TimeFormat.Short(t.StrOr("due_time"), culture) is { } clock ? " " + clock : "")) : ""));

    /// <summary>The Deadline row.</summary>
    public static BatchSummary Deadline(IEnumerable<JsonObject> tasks, Func<DateOnly, string> day)
        => Summarize(tasks.Select(t => Wire.ParseDay(t.Str("deadline_date")) is { } d ? day(d) : ""));

    /// <summary>The Project row: the ids of the projects the tasks are in (an empty id is the Inbox); one id means they share it.</summary>
    public static IReadOnlyList<string> Projects(IEnumerable<JsonObject> tasks) => tasks.Select(t => t.StrOr("project_id")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The labels on all of the tasks, and the labels on only some of them with how many have each, in the order of <paramref name="knownLabelIds"/>.</summary>
    public static BatchLabels Labels(IReadOnlyList<JsonObject> tasks, IEnumerable<string> knownLabelIds)
    {
        var per = tasks.Select(t => t.Strings("labels").ToHashSet(StringComparer.OrdinalIgnoreCase)).ToList();
        var shared = new List<string>();
        var partial = new List<(string, int)>();
        foreach (var id in knownLabelIds)
        {
            var count = per.Count(set => set.Contains(id));
            if (count == 0) continue;
            if (count == per.Count) shared.Add(id); else partial.Add((id, count));
        }
        return new(shared, partial);
    }

    /// <summary>The fields that put one label on, or take it off, a task; null when the task already is as asked.</summary>
    public static JsonObject? LabelPatch(JsonObject task, string labelId, bool on)
    {
        var current = task.Strings("labels").ToList();
        var has = current.Contains(labelId, StringComparer.OrdinalIgnoreCase);
        if (has == on) return null;
        if (on) current.Add(labelId); else current.RemoveAll(l => string.Equals(l, labelId, StringComparison.OrdinalIgnoreCase));
        var array = new JsonArray();
        foreach (var l in current) array.Add(l);
        return new JsonObject { ["labels"] = array };
    }

    /// <summary>The strip text after a label change: "Added #deep-work to 3 tasks".</summary>
    public static string LabelSummary(string name, bool on, int count) => (on ? "Added #" : "Removed #") + name + (on ? " to " : " from ") + count + (count == 1 ? " task" : " tasks");
}
