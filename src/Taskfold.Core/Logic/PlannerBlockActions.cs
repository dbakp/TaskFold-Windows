using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>One task the "Schedule a task" picker offers: its title, where it lives and a one-line summary of its plan.</summary>
public sealed record PlannerTaskOption(string Id, string Title, string Location, string Summary);

/// <summary>A page of picker results: the options shown and how many tasks matched in all.</summary>
public sealed record PlannerTaskPage(IReadOnlyList<PlannerTaskOption> Options, int Total);

/// <summary>
/// The searchable list behind the Day view's "Schedule a task…" (the Mac's <c>PlannerTaskCatalog</c>): the open, ordinary tasks, found
/// by title or project, a page at a time.
/// </summary>
public static class PlannerTaskCatalog
{
    public const int PageSize = 40;

    /// <summary>Open tasks (not done, not headings) whose title, project or section contains every word of <paramref name="query"/>.</summary>
    public static PlannerTaskPage Search(IEnumerable<JsonObject> tasks, IEnumerable<JsonObject> projects, IEnumerable<JsonObject> sections, string query, int limit, TimeZoneInfo zone)
    {
        var projectNames = projects.Where(p => p.StrOr("id").Length > 0).GroupBy(p => p.StrOr("id")).ToDictionary(g => g.Key, g => g.First().StrOr("name"));
        var sectionNames = sections.Where(s => s.StrOr("id").Length > 0).GroupBy(s => s.StrOr("id")).ToDictionary(g => g.Key, g => g.First().StrOr("name"));
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var found = new List<(JsonObject Task, PlannerTaskOption Option, int Rank)>();
        foreach (var task in tasks)
        {
            if (!Row.MayComplete(task) || Row.Completed(task) || task.StrOr("id").Length == 0) continue;
            var title = Row.Title(task);
            var project = projectNames.TryGetValue(task.StrOr("project_id"), out var p) && p.Length > 0 ? p : "Inbox";
            var section = sectionNames.TryGetValue(task.StrOr("section_id"), out var s) && s.Length > 0 ? s : "";
            var location = section.Length > 0 ? project + " · " + section : project;
            var haystack = title + " " + location;
            if (!words.All(w => haystack.Contains(w, StringComparison.CurrentCultureIgnoreCase))) continue;
            var rank = words.Length > 0 && title.StartsWith(words[0], StringComparison.CurrentCultureIgnoreCase) ? 0 : 1;
            found.Add((task, new PlannerTaskOption(task.StrOr("id"), title.Length == 0 ? "Untitled task" : title, location, Summary(task, zone)), rank));
        }
        // Tasks without a time first (those are the ones to time-block), then by how well the title matches and by title.
        var ordered = found.OrderBy(f => f.Rank).ThenBy(f => TaskPlanning.Start(f.Task, zone) is null ? 0 : 1).ThenBy(f => f.Option.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new PlannerTaskPage(ordered.Take(Math.Max(1, limit)).Select(f => f.Option).ToList(), ordered.Count);
    }

    /// <summary>"Dec 15, 9:30 AM · 1h", "Dec 15 · no time · no estimate": what the task has now.</summary>
    public static string Summary(JsonObject task, TimeZoneInfo zone)
    {
        var parts = new List<string>();
        if (TaskPlanning.Start(task, zone) is { } start)
            parts.Add(TimeFormat.DayAndTime(TimeZoneInfo.ConvertTime(start, zone).DateTime, false) );
        else if (Row.Due(task) is { } day) parts.Add(day.ToString("d MMM", CultureInfo.CurrentCulture) + ", no time");
        else parts.Add("No date");
        parts.Add(Row.DurationMinutes(task) is { } m ? TimeFormat.Duration(m) : "no estimate");
        return string.Join(" · ", parts);
    }
}

/// <summary>The edits a time block offers besides dragging: nudge by 15 minutes, change the length, take the time off (the Mac's block menu).</summary>
public static class PlannerBlockActions
{
    /// <summary>Minutes a nudge or a length step moves by.</summary>
    public const int Step = 15;

    /// <summary>The columns that put the task at its start plus <paramref name="minutes"/> (a fixed time stays fixed); null when the task has no time.</summary>
    public static JsonObject? NudgeFields(JsonObject task, int minutes, TimeZoneInfo zone)
    {
        if (minutes == 0 || TaskPlanning.Start(task, zone) is not { } start) return null;
        return TaskPlanner.TryFields(task, start.AddMinutes(minutes), zone, null, null, out var fields, out _) ? fields : null;
    }

    /// <summary>The start a nudge gives, or null when the task has no time.</summary>
    public static DateTimeOffset? Nudged(JsonObject task, int minutes, TimeZoneInfo zone) => TaskPlanning.Start(task, zone)?.AddMinutes(minutes);

    /// <summary>"Move to all day": the day stays, the clock goes (due_time, time_zone and scheduled_at become null).</summary>
    public static JsonObject RemoveTimeFields(JsonObject task, DateOnly day) => new()
    {
        ["due_time"] = null, ["time_zone"] = null, ["scheduled_at"] = null,
        ["due_date"] = task.StrOr("due_date").Length > 0 ? task.StrOr("due_date") : Civil.Key(day),
    };

    /// <summary>The estimate field after adding or taking away minutes (1..10080); null when the task has no estimate.</summary>
    public static JsonObject? ResizeFields(JsonObject task, int delta)
        => TaskPlanner.ResizedMinutes(task, delta) is { } minutes && minutes != Row.DurationMinutes(task) ? new JsonObject { ["duration_minutes"] = Row.Num(minutes) } : null;

    /// <summary>The columns the schedule form saves: the start, fixed or floating, and the estimate (null clears it).</summary>
    public static bool TrySchedule(JsonObject task, DateTimeOffset start, bool fixedTime, int? estimate, TimeZoneInfo zone, out JsonObject? fields, out string? error)
    {
        var zoneId = fixedTime ? (task.StrOr("time_zone").Length > 0 ? task.StrOr("time_zone") : zone.Id) : "";
        // Seconds from a picker never reach the store: a start is a whole minute.
        start = new DateTimeOffset(start.Year, start.Month, start.Day, start.Hour, start.Minute, 0, start.Offset);
        if (!TaskPlanner.TryFields(task, start, zone, estimate, zoneId, out fields, out error)) return false;
        if (estimate is null) fields!["duration_minutes"] = null;
        // An empty zone means floating: clear any fixed zone the task had.
        return true;
    }
}
