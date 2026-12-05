using System.Globalization;
using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>The kinds of task scope a sidebar entry can open (Swift <c>TaskScope</c>).</summary>
public enum TaskScopeKind { Today, Inbox, Upcoming, All, Completed, Project, Label, Saved }

/// <summary>A task scope plus its id (project, label or saved view). The <see cref="PreferenceKey"/> names its view_preferences / favorites row.</summary>
public sealed record TaskScope(TaskScopeKind Kind, string Id = "")
{
    /// <summary>Today.</summary>
    public static readonly TaskScope Today = new(TaskScopeKind.Today);
    /// <summary>Inbox.</summary>
    public static readonly TaskScope Inbox = new(TaskScopeKind.Inbox);
    /// <summary>Upcoming.</summary>
    public static readonly TaskScope Upcoming = new(TaskScopeKind.Upcoming);
    /// <summary>All tasks.</summary>
    public static readonly TaskScope All = new(TaskScopeKind.All);
    /// <summary>Completed.</summary>
    public static readonly TaskScope Completed = new(TaskScopeKind.Completed);
    /// <summary>A project scope.</summary>
    public static TaskScope Project(string id) => new(TaskScopeKind.Project, id);
    /// <summary>A label scope.</summary>
    public static TaskScope Label(string id) => new(TaskScopeKind.Label, id);
    /// <summary>A saved-filter scope.</summary>
    public static TaskScope Saved(string id) => new(TaskScopeKind.Saved, id);

    /// <summary>Generic title (names of projects, labels and filters come from their rows).</summary>
    public string Title => Kind switch
    {
        TaskScopeKind.Today => "Today", TaskScopeKind.Inbox => "Inbox", TaskScopeKind.Upcoming => "Upcoming", TaskScopeKind.All => "All tasks",
        TaskScopeKind.Completed => "Completed", TaskScopeKind.Project => "Project", TaskScopeKind.Label => "Label", _ => "Saved filter",
    };

    /// <summary>Row id in <c>view_preferences</c> and <c>favorites</c>: <c>today</c>, <c>project:&lt;id&gt;</c>, <c>label:&lt;id&gt;</c>, <c>view:&lt;id&gt;</c>.</summary>
    public string PreferenceKey => Kind switch
    {
        TaskScopeKind.Today => "today", TaskScopeKind.Inbox => "inbox", TaskScopeKind.Upcoming => "upcoming", TaskScopeKind.All => "all",
        TaskScopeKind.Completed => "completed", TaskScopeKind.Project => "project:" + Id, TaskScopeKind.Label => "label:" + Id, _ => "view:" + Id,
    };

    /// <summary>Key of the manual-order list (<c>view_orders</c>) of the scope's own rows: <c>scope:&lt;preferenceKey&gt;</c>.</summary>
    public string ScopeOrderKey => "scope:" + PreferenceKey;

    /// <summary>Parses a preference key; null when it names no scope.</summary>
    public static TaskScope? FromPreferenceKey(string key)
    {
        switch (key)
        {
            case "today": return Today;
            case "inbox": return Inbox;
            case "upcoming": return Upcoming;
            case "all": return All;
            case "completed": return Completed;
        }
        if (key.StartsWith("project:", StringComparison.Ordinal) && Characters(key) > 8) return Project(key[8..]);
        if (key.StartsWith("label:", StringComparison.Ordinal) && Characters(key) > 6) return Label(key[6..]);
        if (key.StartsWith("view:", StringComparison.Ordinal) && Characters(key) > 5) return Saved(key[5..]);
        return null;
    }

    static int Characters(string s) => new StringInfo(s).LengthInTextElements;

    /// <summary>Key of a project section's manual order: <c>group:&lt;projectId&gt;:&lt;sectionId|none&gt;</c>.</summary>
    public static string GroupOrderKey(string projectId, string? sectionId) => "group:" + projectId + ":" + (string.IsNullOrEmpty(sectionId) ? "none" : sectionId);
}

/// <summary>Row classification used by the view logic: headings are display-only (Swift <c>TaskKind</c>).</summary>
internal static class ViewRows
{
    /// <summary>True for an ordinary task (is_heading null or false); headings and unknown values cannot complete.</summary>
    internal static bool MayComplete(JsonObject row) => row["is_heading"] is null || (row["is_heading"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False);

    internal static bool IsHeading(JsonObject row) => row.Bool("is_heading");
}
