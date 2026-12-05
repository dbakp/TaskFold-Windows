using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>Where a search result leads.</summary>
public enum SearchTargetKind { Task, Destination, Command, Search }

/// <summary>One row of the command bar (Swift <c>FinderView.Result</c>).</summary>
/// <param name="Id">Stable id (<c>task-&lt;id&gt;</c>, <c>destination-&lt;key&gt;</c>, <c>command-&lt;name&gt;</c>, <c>search-&lt;term&gt;</c>).</param>
/// <param name="Title">Main text.</param>
/// <param name="Detail">Secondary line.</param>
/// <param name="Symbol">SF Symbol name used on the Mac (hint for icon choice).</param>
/// <param name="Kind">Target kind.</param>
/// <param name="Target">Task id, sidebar key, command name or search term.</param>
public sealed record SearchResult(string Id, string Title, string Detail, string Symbol, SearchTargetKind Kind, string Target);

/// <summary>Global search (command bar) and the in-list "search this list" matcher.</summary>
public static class GlobalSearch
{
    /// <summary>Maximum task rows kept after ranking.</summary>
    public const int TaskCap = 80;
    /// <summary>Recent searches remembered.</summary>
    public const int RecentLimit = 6;

    static readonly string[] CommandNames = ["new", "project", "plan", "focus", "filter"];

    static readonly Dictionary<string, string[]> CommandKeywords = new()
    {
        ["command-new"] = ["add", "create", "capture"], ["command-project"] = ["add", "create"],
        ["command-plan"] = ["planner", "day", "schedule"], ["command-focus"] = ["pomodoro", "timer", "session"],
        ["command-filter"] = ["search", "list"],
    };

    /// <summary>Whether a task row matches list-search text in its title or notes (case-insensitive substring).</summary>
    public static bool MatchesTask(JsonObject task, string text) => TaskLists.ContainsText(TaskRow.Title(task) + " " + task.StrOr("description"), text);

    /// <summary>Remembers a search: trimmed, deduplicated case-insensitively, newest first, at most six.</summary>
    public static List<string> RememberSearch(IEnumerable<string> recent, string term)
    {
        var trimmed = term.Trim();
        var list = recent.ToList();
        if (trimmed.Length == 0) return list;
        list = list.Where(r => !string.Equals(r, trimmed, StringComparison.CurrentCultureIgnoreCase)).ToList();
        list.Insert(0, trimmed);
        return list.Take(RecentLimit).ToList();
    }

    /// <summary>Navigation destinations: the fixed lists, then projects, labels and saved filters.</summary>
    public static List<SearchResult> Destinations(IEnumerable<JsonObject> projects, IEnumerable<JsonObject> labels, IEnumerable<JsonObject> savedViews)
    {
        (string Key, string Title, string Symbol)[] standard =
        [
            ("today", "Today", "sun.max"), ("inbox", "Inbox", "tray"), ("someday", "Someday", "moon.zzz"), ("habits", "Habits", "repeat"),
            ("upcoming", "Upcoming", "calendar.day.timeline.left"), ("calendar", "Calendar", "calendar"), ("all", "All Tasks", "tray.full"), ("completed", "Completed", "checkmark.circle"),
        ];
        var list = standard.Select(s => new SearchResult("destination-" + s.Key, s.Title, "Go to", s.Symbol, SearchTargetKind.Destination, s.Key)).ToList();
        list.AddRange(projects.Select(p => new SearchResult("destination-project:" + p.Id(), TaskRow.Name(p), "Project", "folder", SearchTargetKind.Destination, "project:" + p.Id())));
        list.AddRange(labels.Select(l => new SearchResult("destination-label:" + l.Id(), TaskRow.Name(l), "Label", "tag", SearchTargetKind.Destination, "label:" + l.Id())));
        list.AddRange(savedViews.Select(v => new SearchResult("destination-saved:" + v.Id(), TaskRow.Name(v), "Filter", "line.3.horizontal.decrease.circle", SearchTargetKind.Destination, "view:" + v.Id())));
        return list;
    }

    /// <summary>Commands; Plan Today and Start Focus need an account (or local mode), Filter Current List is hidden on the calendar.</summary>
    public static List<SearchResult> Commands(bool signedIn, bool onCalendar)
    {
        var all = new List<SearchResult>
        {
            new("command-new", "New Task", "Command · ⌘N", "plus", SearchTargetKind.Command, "new"),
            new("command-project", "New Project", "Command · ⇧⌘N", "folder.badge.plus", SearchTargetKind.Command, "project"),
            new("command-plan", "Plan Today", "Command · ⌥⌘P", "sun.max", SearchTargetKind.Command, "plan"),
            new("command-focus", "Start Focus", "Command", "timer", SearchTargetKind.Command, "focus"),
            new("command-filter", "Filter Current List", "Command · ⇧⌘F", "line.3.horizontal.decrease", SearchTargetKind.Command, "filter"),
        };
        return all.Where(r => r.Id != "command-filter" || !onCalendar).Where(r => !(r.Id is "command-plan" or "command-focus") || signedIn).ToList();
    }

    /// <summary>Everything the command bar can search.</summary>
    public sealed class Catalog
    {
        /// <summary>Task rows.</summary>
        public List<JsonObject> Tasks { get; set; } = new();
        /// <summary>Project rows.</summary>
        public List<JsonObject> Projects { get; set; } = new();
        /// <summary>Label rows.</summary>
        public List<JsonObject> Labels { get; set; } = new();
        /// <summary>Saved-view rows.</summary>
        public List<JsonObject> SavedViews { get; set; } = new();
        /// <summary>Signed in or local mode.</summary>
        public bool SignedIn { get; set; } = true;
        /// <summary>The calendar is the current section.</summary>
        public bool OnCalendar { get; set; }
        /// <summary>Recent searches, newest first.</summary>
        public List<string> RecentSearches { get; set; } = new();
        /// <summary>Sidebar keys of recently opened destinations, newest first (hook).</summary>
        public List<string> RecentDestinations { get; set; } = new();
    }

    /// <summary>
    /// Command-bar rows. An empty query lists recent searches, recent destinations, up to 12 other destinations and the commands.
    /// Otherwise destinations (boost 30), commands (boost 40) and tasks (completed tasks -40) are ranked together;
    /// task rows beyond <see cref="TaskCap"/> are dropped after ranking.
    /// </summary>
    public static List<SearchResult> Results(Catalog catalog, string query)
    {
        var destinations = Destinations(catalog.Projects, catalog.Labels, catalog.SavedViews);
        var commands = Commands(catalog.SignedIn, catalog.OnCalendar);
        if (CommandRanking.Terms(query).Count == 0)
        {
            var searches = catalog.RecentSearches.Select(s => new SearchResult("search-" + s, s, "Recent search", "clock.arrow.circlepath", SearchTargetKind.Search, s));
            var recent = catalog.RecentDestinations.Select(k => destinations.FirstOrDefault(d => d.Id == "destination-" + k)).Where(d => d is not null)
                .Select(d => d! with { Detail = "Recent" }).ToList();
            var ids = recent.Select(r => r.Id).ToHashSet();
            return searches.Concat(recent).Concat(destinations.Where(d => !ids.Contains(d.Id)).Take(12)).Concat(commands).ToList();
        }
        var projectNames = new Dictionary<string, string>();
        foreach (var p in catalog.Projects) projectNames.TryAdd(p.Id(), TaskRow.Name(p));
        var byId = new Dictionary<string, SearchResult>(); var candidates = new List<CommandRanking.Candidate>();
        foreach (var d in destinations) { byId[d.Id] = d; candidates.Add(new(d.Id, d.Title, d.Detail, ["go to", "open"], 30)); }
        foreach (var c in commands) { byId[c.Id] = c; candidates.Add(new(c.Id, c.Title, "Command", CommandKeywords.GetValueOrDefault(c.Id) ?? [], 40)); }
        foreach (var task in catalog.Tasks.Where(ViewRows.MayComplete))
        {
            var project = projectNames.TryGetValue(task.StrOr("project_id"), out var n) ? n : "Inbox";
            var done = TaskRow.Completed(task);
            var result = new SearchResult("task-" + task.Id(), TaskRow.Title(task), (done ? "Completed" : "Task") + " · " + project, done ? "checkmark.circle" : "circle", SearchTargetKind.Task, task.Id());
            byId[result.Id] = result;
            candidates.Add(new(result.Id, TaskRow.Title(task), project + " " + task.StrOr("description"), task.Strings("labels"), done ? -40 : 0));
        }
        int taskCount = 0; var rows = new List<SearchResult>();
        foreach (var match in CommandRanking.Rank(candidates, query))
        {
            if (!byId.TryGetValue(match.Id, out var r)) continue;
            if (r.Kind == SearchTargetKind.Task && ++taskCount > TaskCap) continue;
            rows.Add(r);
        }
        return rows;
    }
}
