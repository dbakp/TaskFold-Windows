using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>Seam the inspector uses to learn what the workspace boundary allows for team projects (previews and self tests replace it).</summary>
public static class TeamInspectorServices
{
    public static Func<TeamWorkspaceAccess?>? AccessOverride;

    /// <summary>The boundary rules for the signed-in cloud account, or null (no account, no boundary yet).</summary>
    public static TeamWorkspaceAccess? Access()
    {
        if (AccessOverride is { } over) return over();
        var host = AppHost.Current;
        if (host is null || host.Mode != AccountMode.Cloud || host.Engine?.Boundary is not { } boundary || CloudServices.Backend is not { Session: not null } backend) return null;
        return new TeamWorkspaceAccess(boundary, TeamRpc.Origin(backend), host.Snapshot.Pending);
    }
}

/// <summary>
/// The shared-task (team project) side of the editor, as on the Mac: the title and notes commit when left, the project is moved through
/// "Move shared task…", labels, reminders, repeat and assignee open their own team editors, comments and personal-only items are gone, and a
/// viewer (or a paused project) sees the task read only. A task of a personal project goes through none of this.
/// </summary>
public sealed partial class TaskDetailView
{
    /// <summary>What the boundary says about the open task.</summary>
    internal sealed record TeamState(bool IsTeam, bool CanEdit, string? ReadOnlyReason, TeamWorkspaceAccess? Access);

    static readonly TeamState NotTeam = new(false, true, null, null);
    TeamState? _team;
    readonly Dictionary<string, string> _teamNames = new(StringComparer.OrdinalIgnoreCase);
    readonly Border _teamBanner = new() { IsVisible = false, CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10) };
    readonly TextBlock _teamBannerTitle = K.Text("", null, weight: Avalonia.Media.FontWeight.SemiBold);
    readonly TextBlock _teamBannerText = K.Text("", "meta", "TextSecondary");

    internal TeamState Team => _team ??= ComputeTeam();
    internal bool IsTeamTask => Team.IsTeam;
    internal bool TeamReadOnly => Team.IsTeam && !Team.CanEdit;

    TeamState ComputeTeam()
    {
        if (Task is not { } task) return NotTeam;
        var access = TeamInspectorServices.Access();
        var project = task.Str("project_id");
        if (access is null || !access.IsTeamProject(project)) return NotTeam;
        return new TeamState(true, access.CanEditTasks(project), access.ReadOnlyReason(project), access);
    }

    string TeamSignature(JsonObject task) => Team.IsTeam ? "t" + (Team.CanEdit ? "e" : "r") : "-";

    void BuildTeamBanner()
    {
        var icon = new SymbolIcon { Symbol = Symbol.LockClosed, FontSize = 16, Foreground = K.Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
        var text = K.Stack(2, _teamBannerTitle, _teamBannerText);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        row.Children.Add(icon); Grid.SetColumn(text, 1); row.Children.Add(text);
        _teamBanner.Child = row;
        _teamBanner.Bind(Border.BackgroundProperty, _teamBanner.GetResourceObservable("ChipFill"));
        Avalonia.Automation.AutomationProperties.SetName(_teamBanner, "View-only access");
    }

    /// <summary>Read-only look for a viewer or a paused project: nothing can be typed or toggled, the banner says why.</summary>
    void ApplyTeamState()
    {
        var team = Team;
        var readOnly = team.IsTeam && !team.CanEdit;
        _title.IsReadOnly = _notes.IsReadOnly = readOnly;
        _ring.IsEnabled = !readOnly;
        foreach (var s in _sections) s.Host.IsEnabled = !readOnly;
        _teamBanner.IsVisible = readOnly;
        if (!readOnly) return;
        var viewer = team.Access?.RoleOf(Task?.Str("project_id")) == TeamProjectRole.Viewer;
        _teamBannerTitle.Text = viewer ? "View-only access" : "Editing paused";
        _teamBannerText.Text = team.ReadOnlyReason ?? TeamWorkspaceAccess.UnavailableMessage;
    }

    /// <summary>The Mac's <c>InspectorTextSave</c>: a team title or notes edit waits for the field to be left (or Enter, switching, closing).</summary>
    internal bool DefersTeamSave()
    {
        if (!Team.IsTeam || Task is not { } task) return false;
        var changed = new HashSet<string>();
        if ((_title.Text ?? "") != task.StrOr("title")) changed.Add("title");
        if ((_notes.Text ?? "") != task.StrOr("description")) changed.Add("description");
        var focused = _title.IsKeyboardFocusWithin || _title.IsFocused || _notes.IsKeyboardFocusWithin || _notes.IsFocused;
        return InspectorTextSave.DefersAutosave(true, focused, changed);
    }

    /// <summary>True when the title and notes on screen are what is saved (nothing is waiting to be committed).</summary>
    bool TeamTextClean => Task is { } task && (_title.Text ?? "") == task.StrOr("title") && (_notes.Text ?? "") == task.StrOr("description");

    void ShowTeamDialog(Func<Action, Control> make, string title, double width, double height)
    {
        Control? view = null;
        view = make(() => { if (view is not null) Shell.CloseDialog(view); });
        _ = Shell.ShowDialogAsync(view, title, width, height);
    }

    // ---- Move shared task… ----

    /// <summary>"Move shared task…" (the inspector's ⋯ menu): the destination review and the recent moves.</summary>
    public void OpenTeamMove()
    {
        if (!Team.IsTeam || !Team.CanEdit || !TeamTextClean) return;
        Flush();
        ShowTeamDialog(close => TeamTaskMoveView.Build(_id, close), "Move shared task", 540, 640);
    }

    // ---- Saving a team field ----

    /// <summary>Saves one shared-task column as an ordinary scoped team edit once the editor is sure the task is still as it opened.</summary>
    internal string? ApplyTeamField(string column, JsonNode? opening, JsonNode? value, string changedMessage, string label)
    {
        if (!Team.IsTeam || !Team.CanEdit) return "Project access changed. Reopen this task before saving.";
        if (Task is not { } live) return "This task is no longer available.";
        if (!Rec.Same(live[column], opening)) return changedMessage;
        if (Rec.Same(value, opening)) return null;
        Flush();
        _ = Actions.PatchAsync(live, new JsonObject { [column] = value?.DeepClone() }, label);
        return null;
    }

    // ---- Labels ----

    public void OpenTeamLabels()
    {
        if (!Team.IsTeam || !Team.CanEdit || Task is not { } task) return;
        var opening = task["labels"]?.DeepClone();
        var project = task.StrOr("project_id");
        var siblings = Host.Rows("tasks").Where(t => string.Equals(t.StrOr("project_id"), project, StringComparison.OrdinalIgnoreCase)).ToList();
        ShowTeamDialog(close => TeamTaskLabelsEditor.Build(task, siblings, () => Team.CanEdit,
            value => ApplyTeamField("labels", opening, value, "Labels changed while this editor was open. Close it and review the task’s current labels.", "Updated labels"), close), "Shared labels", 520, 640);
    }

    void TeamLabelsRow(StackPanel panel, JsonObject task)
    {
        var draft = new TeamTaskLabelsDraft(task["labels"]);
        var names = draft.Supported ? draft.Entries.Select(e => e.Name ?? "Saved label").ToList() : ["Saved labels"];
        if (names.Count == 0 && !_revealed.Contains("labels")) return;
        panel.Children.Add(PropRow("labels", "Labels", names.Count == 0 ? Value("None", true) : Value(string.Join(", ", names)), null, OpenTeamLabels));
    }

    // ---- Reminders ----

    public void OpenTeamReminders()
    {
        if (!Team.IsTeam || !Team.CanEdit || Task is not { } task) return;
        var opening = task["reminder_specs"]?.DeepClone();
        ShowTeamDialog(close => TeamTaskRemindersEditor.Build(task, () => Team.CanEdit,
            value => ApplyTeamField("reminder_specs", opening, value, "Reminders changed while this editor was open. Close it and review the current choices.", "Updated reminders"), close, Host.Zone), "Shared reminders", 540, 680);
    }

    // ---- Repeat ----

    public void OpenTeamRepeat()
    {
        if (!Team.IsTeam || !Team.CanEdit || Task is not { } task) return;
        var opening = task.Clone();
        ShowTeamDialog(close => TeamTaskRecurrenceEditor.Build(opening, () => Team.CanEdit, value => ApplyTeamRepeat(opening, value), close, Today, Host.ZoneId), "Repeat", 540, 700);
    }

    internal string? ApplyTeamRepeat(JsonObject opening, JsonObject value)
    {
        if (!Team.IsTeam || !Team.CanEdit) return "Project access changed. Your repeat draft is still here.";
        if (Task is not { } live) return "This task is no longer available.";
        try
        {
            var changes = TeamTaskRecurrence.ReviewedChanges(opening, value);
            if (changes.Count == 0) return null;
            TeamTaskRecurrence.RequireCurrent(CompletionRevision.EditBaseline(changes, opening), live);
            Flush();
            _ = Actions.PatchAsync(live, changes, "Updated repeat");
            return null;
        }
        catch (BackendException e) { return e.Message; }
    }

    // ---- Assignee ----

    string TeamAssigneeName(JsonObject task)
    {
        var id = task.StrOr("assigned_to");
        if (id.Length == 0) return "Unassigned";
        if (string.Equals(id, Host.UserId, StringComparison.OrdinalIgnoreCase)) return "You";
        return _teamNames.TryGetValue(id, out var name) ? name : "Team member";
    }

    void TeamAssigneeRow(StackPanel panel, JsonObject task)
    {
        if (task.Bool("is_heading")) return;
        var assigned = task.StrOr("assigned_to").Length > 0;
        if (!assigned && !_revealed.Contains("assignee")) return;
        panel.Children.Add(PropRow("assignee", "Assignee", assigned ? Value(TeamAssigneeName(task)) : Value("Unassigned", true), null, OpenTeamAssignee));
    }

    public void OpenTeamAssignee()
    {
        if (!Team.IsTeam || !Team.CanEdit || Task is not { } task || Team.Access is not { } access) return;
        var project = task.StrOr("project_id");
        if (access.TeamOf(project) is not { } team || access.RoleOf(project) is not { } role) return;
        var context = new TeamTaskRecipientContext(access.Account, access.Origin, team, project, access.Boundary.Token, role);
        ShowTeamDialog(close => TeamTaskAssigneePicker.Build(context, task.StrOr("assigned_to"), () => Team.CanEdit && Task is not null, ChooseTeamAssignee, close), "Assign task", 480, 600);
    }

    /// <summary>The picker's choice (null = unassigned) saved as an ordinary scoped team edit; a reason when it is refused.</summary>
    internal string? ChooseTeamAssignee(TeamTaskRecipientCatalog.Person? person)
    {
        if (!Team.IsTeam || !Team.CanEdit || Task is not { } live) return "Project access changed. Reopen this task before assigning it.";
        if (person is not null) _teamNames[person.Id] = person.DisplayName ?? "Team member";
        Flush();
        _ = Actions.PatchAsync(live, new JsonObject { ["assigned_to"] = person?.Id }, person is null ? "Unassigned" : "Assigned");
        return null;
    }

    // ---- Project ----

    /// <summary>The project of a team task cannot be changed from here: the Mac disables the picker and "Move shared task…" does it.</summary>
    const string ProjectLockedNote = "To change this task’s project, use Move shared task… in the more actions menu.";
}
