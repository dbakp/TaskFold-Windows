namespace Taskfold.Core;

/// <summary>One line of the keyboard shortcut reference.</summary>
public sealed record ShortcutEntry(string Title, string Keys);

/// <summary>A titled group of shortcuts.</summary>
public sealed record ShortcutGroup(string Title, IReadOnlyList<ShortcutEntry> Entries);

/// <summary>Builds the keyboard shortcut reference from the registered commands plus the shortcuts of the task list.</summary>
public static class ShortcutCatalog
{
    static readonly string[] MenuOrder = ["File", "Edit", "View", "Plan", "Go", "Task", "Help"];

    /// <summary>Shortcuts that work in the task list (handled by the list, not registered as commands).</summary>
    public static readonly IReadOnlyList<ShortcutEntry> ListShortcuts =
    [
        new("Open task", "Enter"), new("Complete or reopen", "Space"), new("Delete", "Delete"),
        new("Schedule for today", "Ctrl+T"), new("Priority 1 to 4 (4 is none)", "Ctrl+1 … Ctrl+4"), new("Duplicate", "Ctrl+D"), new("Move up or down", "Alt+Up, Alt+Down"),
        new("Show subtasks", "Right"), new("Hide subtasks", "Left"), new("Close the open task", "Esc"),
    ];

    /// <summary>Groups commands that have a shortcut by menu, then adds the list shortcuts. Commands without a shortcut are left out; "Ctrl+Z" style text is kept as given.</summary>
    public static List<ShortcutGroup> Build(IEnumerable<(string Menu, string Title, string Keys)> commands)
    {
        var groups = new List<ShortcutGroup>();
        var withKeys = commands.Where(c => c.Keys.Length > 0).ToList();
        foreach (var menu in MenuOrder.Concat(withKeys.Select(c => c.Menu).Where(m => !MenuOrder.Contains(m)).Distinct()))
        {
            var entries = withKeys.Where(c => c.Menu == menu).Select(c => new ShortcutEntry(c.Title, c.Keys)).ToList();
            if (entries.Count > 0) groups.Add(new ShortcutGroup(menu, entries));
        }
        groups.Add(new ShortcutGroup("Task list", ListShortcuts));
        return groups;
    }
}
