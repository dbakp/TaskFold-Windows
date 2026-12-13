using System.Text.Json.Nodes;

namespace Taskfold.Core;

/// <summary>
/// The workspace an agent works in: rows to read and one write path. The app implements it over its host and <c>TaskActions</c> (so
/// every agent write is queued for sync and is one undoable action, like a person's edit); tests use <see cref="MemoryAgentWorkspace"/>.
/// </summary>
public interface IAgentWorkspace
{
    /// <summary>The signed-in account (or the local workspace's fixed id).</summary>
    string UserId { get; }
    /// <summary>The device time zone.</summary>
    TimeZoneInfo Zone { get; }
    /// <summary>The current instant.</summary>
    DateTimeOffset Now { get; }
    /// <summary>False until the workspace is open (no account yet).</summary>
    bool Ready { get; }
    /// <summary>All rows of a table (tasks, projects, labels, …).</summary>
    IReadOnlyList<JsonObject> Rows(string table);
    /// <summary>Applies the edits through the normal mutation path as one undoable action named <paramref name="label"/>; false when they could not be saved.</summary>
    Task<bool> RunAsync(IReadOnlyList<RowEdit> edits, string label);
    /// <summary>Why the last write failed, if it did.</summary>
    string? LastError { get; }
    /// <summary>Calendar events that touch <paramref name="day"/> (busy time only); none unless the app has calendars connected.</summary>
    IReadOnlyList<PlannerEvent> Events(DateOnly day) => [];
    /// <summary>Whether any calendar is connected and counted as busy time.</summary>
    bool CalendarConnected => false;
}

/// <summary>Helpers over <see cref="IAgentWorkspace"/> that the tools share.</summary>
public static class AgentWorkspaceExtensions
{
    /// <summary>A row by id, or null.</summary>
    public static JsonObject? Find(this IAgentWorkspace workspace, string table, string id)
        => workspace.Rows(table).FirstOrDefault(r => string.Equals(r.Id(), id, StringComparison.OrdinalIgnoreCase));

    /// <summary>Today's civil day in the device zone.</summary>
    public static DateOnly Today(this IAgentWorkspace workspace) => Civil.Today(workspace.Now, workspace.Zone);

    /// <summary>Whether a project belongs to somebody else, a team, or has anyone besides its owner.</summary>
    public static bool IsShared(this IAgentWorkspace workspace, string? projectId)
    {
        if (string.IsNullOrEmpty(projectId)) return false;
        if (workspace.Find("projects", projectId) is not { } project) return false;
        if (!project.IsNull("team_id") && project.StrOr("team_id").Length > 0) return true;
        var owner = project.StrOr("user_id");
        if (owner.Length > 0 && !string.Equals(owner, workspace.UserId, StringComparison.OrdinalIgnoreCase)) return true;
        return workspace.Rows("project_collaborators").Any(c => string.Equals(c.StrOr("project_id"), project.Id(), StringComparison.OrdinalIgnoreCase)
            && c.StrOr("status") == "accepted" && !string.Equals(c.StrOr("user_id"), owner, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The name of a project ("Inbox" for none).</summary>
    public static string ProjectName(this IAgentWorkspace workspace, string? id)
        => string.IsNullOrEmpty(id) ? "Inbox" : workspace.Find("projects", id) is { } p && p.StrOr("name").Length > 0 ? p.StrOr("name") : "Project";

    /// <summary>The task as an agent may be shown it (before redaction).</summary>
    public static AgentTaskSnapshot Snapshot(this IAgentWorkspace workspace, JsonObject task)
    {
        var project = task.StrOr("project_id");
        string? id = project.Length == 0 ? null : project;
        var due = task.StrOr("due_date");
        return new AgentTaskSnapshot(task.Id(), task.StrOr("title"), task.Str("description"), id, workspace.IsShared(id), due.Length == 0 ? null : due,
            task.Int("priority", 4), Row.Completed(task));
    }

    /// <summary>The snapshot of a task by id, or null when it is gone.</summary>
    public static AgentTaskSnapshot? CurrentSnapshot(this IAgentWorkspace workspace, string? taskId)
        => taskId is not null && workspace.Find("tasks", taskId) is { } row ? workspace.Snapshot(row) : null;
}

/// <summary>
/// An in-memory workspace over a <see cref="Snapshot"/>, with the real write path (<c>RowEdit</c> → <c>Mutation</c> → <c>MutationCapture.Prepare</c> → apply).
/// Used by unit tests, previews and self tests; every write is recorded so tests can check what would have synced.
/// </summary>
public sealed class MemoryAgentWorkspace(Snapshot snapshot, string userId = "11111111-1111-4111-8111-111111111111", TimeZoneInfo? zone = null, DateTimeOffset? now = null) : IAgentWorkspace
{
    /// <summary>The rows.</summary>
    public Snapshot Snapshot { get; } = snapshot;
    /// <summary>Calendar events the workspace reports (none by default).</summary>
    public List<PlannerEvent> CalendarEvents { get; } = [];
    /// <inheritdoc/>
    public IReadOnlyList<PlannerEvent> Events(DateOnly day) => CalendarEvents;
    /// <inheritdoc/>
    public bool CalendarConnected => CalendarEvents.Count > 0;
    /// <summary>Settable clock.</summary>
    public DateTimeOffset Clock { get; set; } = now ?? DateTimeOffset.Parse("2026-10-26T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    /// <summary>Every prepared mutation, in order (what would be queued for sync).</summary>
    public List<Mutation> Sent { get; } = [];
    /// <summary>Labels of the undoable actions, in order.</summary>
    public List<string> Actions { get; } = [];
    /// <summary>Set to make the next write fail.</summary>
    public bool FailWrites { get; set; }

    /// <inheritdoc />
    public string UserId { get; } = userId;
    /// <inheritdoc />
    public TimeZoneInfo Zone { get; } = zone ?? TimeZoneInfo.Utc;
    /// <inheritdoc />
    public DateTimeOffset Now => Clock;
    /// <inheritdoc />
    public bool Ready => true;
    /// <inheritdoc />
    public string? LastError { get; private set; }
    /// <inheritdoc />
    public IReadOnlyList<JsonObject> Rows(string table) => Snapshot.RowsOf(table);

    /// <inheritdoc />
    public Task<bool> RunAsync(IReadOnlyList<RowEdit> edits, string label)
    {
        if (FailWrites) { LastError = "That change could not be saved."; return Task.FromResult(false); }
        foreach (var edit in edits)
        {
            var mutation = edit.ToMutation();
            mutation = mutation.Table == "tasks" && mutation.Method != Mutation.Order ? MutationCapture.Prepare(mutation, Snapshot.Find("tasks", mutation.RecordId)) : mutation;
            Snapshot.Apply(mutation);
            Sent.Add(mutation);
        }
        Actions.Add(label);
        LastError = null;
        return Task.FromResult(true);
    }
}
