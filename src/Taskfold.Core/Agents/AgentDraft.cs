using System.Globalization;

namespace Taskfold.Core;

// What the Connect and Edit sheets edit, and the short labels the Agents page shows. Port of the Mac's AgentDraft and AgentsSettings extensions.

/// <summary>The sheet's working copy of a connection. Applying it never grants Delete: <see cref="AgentConnection"/> strips it again.</summary>
public sealed class AgentDraft
{
    /// <summary>A new connection's draft: the default scopes, every project, no notes.</summary>
    public AgentDraft(IReadOnlyList<string> candidates, AgentKind kind = AgentKind.ClaudeDesktop)
    {
        Kind = kind; Name = kind.Title(); Scopes = AgentConnection.DefaultScopes.ToHashSet();
        Projects = candidates.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>A draft of an existing connection.</summary>
    public AgentDraft(AgentConnection connection, IReadOnlyList<string> candidates)
    {
        Kind = connection.Kind; Name = connection.DisplayName; Scopes = connection.Scopes.ToHashSet();
        Projects = connection.ProjectLimit.Ids is { } ids ? ids.ToHashSet(StringComparer.Ordinal) : candidates.ToHashSet(StringComparer.Ordinal);
        IncludeNotes = connection.IncludeNotes; IncludeShared = connection.IncludeShared;
    }

    /// <summary>The kind of agent.</summary>
    public AgentKind Kind { get; set; }
    /// <summary>The name.</summary>
    public string Name { get; set; }
    /// <summary>The permissions.</summary>
    public HashSet<AutomationScope> Scopes { get; }
    /// <summary>The projects it is limited to ("inbox" stands for the Inbox).</summary>
    public HashSet<string> Projects { get; }
    /// <summary>Whether notes are included.</summary>
    public bool IncludeNotes { get; set; }
    /// <summary>Whether shared projects are included.</summary>
    public bool IncludeShared { get; set; }

    /// <summary>The name follows the kind until it was changed by hand.</summary>
    public void ChangeKind(AgentKind kind)
    {
        if (Name == Kind.Title()) Name = kind.Title();
        Kind = kind;
    }

    /// <summary>Everything ticked means "all projects", so a project made later is covered too.</summary>
    public AgentProjectLimit Limit(IReadOnlyList<string> candidates) => Projects.IsSupersetOf(candidates) ? AgentProjectLimit.All : AgentProjectLimit.Only(Projects);

    /// <summary>The connection this draft describes; <paramref name="existing"/> keeps its history (created, last used, paused).</summary>
    public AgentConnection ToConnection(string code, AgentConnection? existing, IReadOnlyList<string> candidates, DateTimeOffset now)
        => new(code, Name, Kind, Scopes, Limit(candidates), IncludeNotes, IncludeShared, existing?.CreatedAt ?? now, existing?.LastUsedAt, existing?.Paused ?? false);
}

/// <summary>Short labels for the Agents page and its sheets.</summary>
public static class AgentLabels
{
    /// <summary>Choices for "Ask me before an agent changes more than".</summary>
    public static readonly IReadOnlyList<int> Thresholds = [5, 10, 25, 50];
    /// <summary>Choices for "Show ‘added by’ on tasks for".</summary>
    public static readonly IReadOnlyList<int> AttributionChoices = [1, 6, 24, 72, 168];
    /// <summary>Choices for the log's retention in days.</summary>
    public static readonly IReadOnlyList<int> RetentionChoices = [7, 30, 90];

    /// <summary>The wording under the main switch.</summary>
    public const string HelpText = "Agents connect through a helper inside Taskfold. Taskfold sends nothing anywhere. What an agent reads is sent to that agent’s own service, for example its maker’s cloud model.";
    /// <summary>The line under the Safety section.</summary>
    public const string SafetyText = "Agents can never delete tasks, change sharing, or see your account. Remove a connection and its helper stops working at once.";
    /// <summary>"Read", "Add", "Change", "Complete".</summary>
    public static string Pill(AutomationScope scope) => scope switch
    {
        AutomationScope.Read => "Read", AutomationScope.Create => "Add", AutomationScope.Update => "Change", AutomationScope.Complete => "Complete", _ => "Delete",
    };

    /// <summary>"1 hour", "6 hours", "24 hours", "3 days", "7 days".</summary>
    public static string Hours(int value)
    {
        if (value >= 24 && value % 24 == 0) { var days = value / 24; return days == 1 ? "24 hours" : days + " days"; }
        return value == 1 ? "1 hour" : value + " hours";
    }

    /// <summary>The choices plus the current value when it is none of them, sorted.</summary>
    public static List<int> Options(IEnumerable<int> choices, int current) => choices.Append(current).Distinct().OrderBy(x => x).ToList();

    /// <summary>"Work, Writing · no notes", "All projects · no notes".</summary>
    public static string Summary(AgentConnection connection, Func<string, string?> projectName)
    {
        var parts = new List<string>();
        if (connection.ProjectLimit.Ids is null) parts.Add("All projects");
        else
        {
            var names = new List<string>();
            if (connection.ProjectLimit.Ids.Contains(AgentProjectLimit.InboxId)) names.Add("Inbox");
            names.AddRange(connection.ProjectLimit.Ids.Where(id => id != AgentProjectLimit.InboxId).Select(projectName).OfType<string>().OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase));
            parts.Add(names.Count == 0 ? "No projects" : string.Join(", ", names));
        }
        parts.Add(connection.IncludeNotes ? "notes" : "no notes");
        if (connection.IncludeShared) parts.Add("shared projects");
        return string.Join(" · ", parts);
    }

    /// <summary>"Paused" or "Paused · not used for 30 days".</summary>
    public static string PausedText(AgentConnection connection, DateTimeOffset now)
        => (now - (connection.LastUsedAt ?? connection.CreatedAt)).TotalSeconds >= AgentConnection.AutoPauseDays * 86_400.0 ? "Paused · not used for 30 days" : "Paused";

    /// <summary>The mark on a task row: "Added by Claude", "Changed by Claude", "Completed by Claude", "Reopened by Claude".</summary>
    public static string Attribution(AgentAttribution a) => a.Kind switch
    {
        AgentActivityKind.Added => "Added by ", AgentActivityKind.Changed => "Changed by ", AgentActivityKind.Completed => "Completed by ",
        AgentActivityKind.Reopened => "Reopened by ", _ => "By ",
    } + a.ShortName;

    /// <summary>"Added by Claude · 10:41".</summary>
    public static string AddedBy(string name, DateTimeOffset time, TimeZoneInfo zone, CultureInfo? culture = null)
        => $"Added by {name} · {TimeZoneInfo.ConvertTime(time, zone).ToString("t", culture ?? CultureInfo.CurrentCulture)}";
}

/// <summary>Which projects a connection can be limited to: the Inbox and every project nobody else is in.</summary>
public static class AgentProjectPicks
{
    /// <summary>"inbox" plus the ids of every non-archived, unshared project, in the app's project order.</summary>
    public static List<string> Candidates(IAgentWorkspace workspace)
        => [AgentProjectLimit.InboxId, .. Projects(workspace).Select(p => p.Id())];

    /// <summary>The unshared, non-archived projects in the app's project order.</summary>
    public static List<System.Text.Json.Nodes.JsonObject> Projects(IAgentWorkspace workspace)
        => OrganizationOrder.Sorted(workspace.Rows("projects").Where(p => !p.Bool("is_archived") && !workspace.IsShared(p.Id()))).ToList();
}
