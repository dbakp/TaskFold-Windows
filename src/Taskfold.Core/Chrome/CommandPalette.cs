using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>An app command offered in the command bar (the app's menu entries and shortcuts).</summary>
/// <param name="Id">Command id (for example <c>task.new</c>).</param>
/// <param name="Title">Menu title.</param>
/// <param name="Menu">Menu it lives in (File, Edit, View, Go ...).</param>
/// <param name="Shortcut">Shortcut text such as <c>Ctrl+N</c>, or empty.</param>
public sealed record PaletteCommand(string Id, string Title, string Menu, string Shortcut = "");

/// <summary>One row of the command bar.</summary>
/// <param name="Id">Stable id.</param>
/// <param name="Title">Main text.</param>
/// <param name="Detail">Secondary text ("Project", "Task · Home", "Command · Ctrl+N").</param>
/// <param name="Symbol">Icon hint: task, completed, destination, project, label, filter, command, recent.</param>
/// <param name="Kind">What Enter does.</param>
/// <param name="Target">Task id, sidebar key or command id, or the search text.</param>
public sealed record PaletteRow(string Id, string Title, string Detail, string Symbol, SearchTargetKind Kind, string Target);

/// <summary>
/// The command bar's results: <see cref="GlobalSearch"/> destinations and tasks plus every app command, ranked together
/// with <see cref="CommandRanking"/> (destinations boost 30, commands 40, completed tasks -40).
/// </summary>
public static class CommandPalette
{
    /// <summary>Rows for the query. An empty query lists recent searches, recent and standard destinations, then the commands.</summary>
    public static List<PaletteRow> Rows(GlobalSearch.Catalog catalog, IReadOnlyList<PaletteCommand> commands, string query)
    {
        var destinations = GlobalSearch.Destinations(catalog.Projects, catalog.Labels, catalog.SavedViews);
        var commandRows = commands.Select(c => new PaletteRow("command-" + c.Id, c.Title, c.Shortcut.Length > 0 ? c.Menu + " · " + c.Shortcut : c.Menu, "command", SearchTargetKind.Command, c.Id)).ToList();
        if (CommandRanking.Terms(query).Count == 0)
        {
            var rows = new List<PaletteRow>();
            rows.AddRange(catalog.RecentSearches.Select(s => new PaletteRow("search-" + s, s, "Recent search", "recent", SearchTargetKind.Search, s)));
            var recent = catalog.RecentDestinations.Select(k => destinations.FirstOrDefault(d => d.Id == "destination-" + k)).OfType<SearchResult>().ToList();
            var seen = recent.Select(r => r.Id).ToHashSet();
            rows.AddRange(recent.Select(r => Convert(r, "Recent")));
            rows.AddRange(destinations.Where(d => !seen.Contains(d.Id)).Take(12).Select(d => Convert(d)));
            rows.AddRange(commandRows);
            return rows;
        }

        var byId = new Dictionary<string, PaletteRow>();
        var candidates = new List<CommandCandidate>();
        foreach (var d in destinations) { var r = Convert(d); byId[r.Id] = r; candidates.Add(new(r.Id, r.Title, d.Detail, ["go to", "open"], 30)); }
        foreach (var c in commandRows)
        {
            byId[c.Id] = c;
            candidates.Add(new(c.Id, c.Title, "Command " + c.Detail, ["command", c.Detail.Split(" · ")[0].ToLowerInvariant()], 40));
        }
        var projectNames = new Dictionary<string, string>();
        foreach (var p in catalog.Projects) projectNames.TryAdd(p.Id(), TaskRow.Name(p));
        foreach (var task in catalog.Tasks.Where(t => t["is_heading"] is not JsonValue v || !v.TryGetValue<bool>(out var heading) || !heading))
        {
            var project = projectNames.TryGetValue(task.StrOr("project_id"), out var n) ? n : "Inbox";
            var done = TaskRow.Completed(task);
            var row = new PaletteRow("task-" + task.Id(), TaskRow.Title(task), (done ? "Completed" : "Task") + " · " + project, done ? "completed" : "task", SearchTargetKind.Task, task.Id());
            byId[row.Id] = row;
            candidates.Add(new(row.Id, row.Title, project + " " + task.StrOr("description"), task.Strings("labels"), done ? -40 : 0));
        }
        var taskCount = 0;
        var result = new List<PaletteRow>();
        foreach (var match in CommandRanking.Rank(candidates, query))
        {
            if (!byId.TryGetValue(match.Id, out var row)) continue;
            if (row.Kind == SearchTargetKind.Task && ++taskCount > GlobalSearch.TaskCap) continue;
            result.Add(row);
        }
        return result;
    }

    static PaletteRow Convert(SearchResult r, string? detail = null)
    {
        var key = r.Target;
        var symbol = key.StartsWith("project:", StringComparison.Ordinal) ? "project" : key.StartsWith("label:", StringComparison.Ordinal) ? "label"
            : key.StartsWith("view:", StringComparison.Ordinal) ? "filter" : "destination";
        return new PaletteRow(r.Id, r.Title, detail ?? r.Detail, symbol, r.Kind, r.Target);
    }
}
