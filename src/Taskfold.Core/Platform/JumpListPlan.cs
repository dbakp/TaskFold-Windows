namespace Taskfold.Core;

/// <summary>One entry of the taskbar jump list: the text, the command line it starts the app with, and the icon.</summary>
/// <param name="Title">Shown in the list.</param>
/// <param name="Arguments">The command-line arguments (already quoted); the running instance routes them through <see cref="LaunchRouter"/>.</param>
/// <param name="Description">The tooltip.</param>
/// <param name="Icon">Which of the app's icons to show ("add", "today", …); the executable's own icon is used for all of them until Windows-side art exists.</param>
public sealed record JumpListItem(string Title, string Arguments, string Description, string Icon = "app");

/// <summary>A titled group of entries (a custom category of the jump list).</summary>
public sealed record JumpListGroup(string Title, IReadOnlyList<JumpListItem> Items);

/// <summary>What the jump list contains. Pure: the Windows side only turns this into shell links.</summary>
public sealed record JumpListPlan(IReadOnlyList<JumpListItem> Tasks, IReadOnlyList<JumpListGroup> Groups)
{
    /// <summary>How many projects the "Projects" group lists.</summary>
    public const int MaxProjects = 5;
    /// <summary>The longest title shown for a project.</summary>
    public const int MaxTitle = 48;

    /// <summary>
    /// The fixed tasks (New Task, Today, Inbox, Upcoming, Search, Focus) plus a "Projects" group of the first few
    /// <paramref name="projects"/> (the caller passes them in the order the person wants, for example their favourites first).
    /// </summary>
    public static JumpListPlan Build(IEnumerable<(string Id, string Name)>? projects = null)
    {
        var tasks = new List<JumpListItem>
        {
            new("New Task", Quote("--quick-add"), "Add a task", "add"),
            new("Today", Quote(TaskfoldLink.TodayUrl), "Open Today", "today"),
            new("Inbox", Quote(TaskfoldLink.InboxUrl), "Open Inbox", "inbox"),
            new("Upcoming", Quote(TaskfoldLink.UpcomingUrl), "Open Upcoming", "upcoming"),
            new("Search", Quote(TaskfoldLink.SearchUrl), "Search every task, project and label", "search"),
            new("Focus", Quote(TaskfoldLink.FocusUrl), "Open the focus window", "focus"),
        };

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<JumpListItem>();
        foreach (var (id, name) in projects ?? [])
        {
            var title = Shorten(name);
            if (id.Length == 0 || title.Length == 0 || !seen.Add(id)) continue;
            items.Add(new JumpListItem(title, Quote(TaskfoldLink.ForProject(id)), "Open " + title, "project"));
            if (items.Count == MaxProjects) break;
        }
        var groups = items.Count == 0 ? [] : new List<JumpListGroup> { new("Projects", items) };
        return new JumpListPlan(tasks, groups);
    }

    /// <summary>Wraps one argument in quotes for a shell link (the URL or flag has no quote of its own).</summary>
    public static string Quote(string argument) => argument.Contains(' ') || argument.Contains('"') ? "\"" + argument.Replace("\"", "\\\"") + "\"" : argument;

    /// <summary>A project name cut to fit a jump list line, whitespace collapsed.</summary>
    public static string Shorten(string? name)
    {
        var text = string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length <= MaxTitle ? text : text[..(MaxTitle - 1)].TrimEnd() + "…";
    }

    /// <summary>A stable text for the plan, so the app can tell when the list needs rewriting.</summary>
    public string Signature => string.Join("|", Tasks.Select(t => t.Title + "=" + t.Arguments).Concat(Groups.SelectMany(g => g.Items.Select(i => g.Title + ":" + i.Title + "=" + i.Arguments))));
}
