using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>The seam previews and self tests use to swap the hosted project service and the saved-request vault; the lead calls <see cref="TeamProjectManagementView.Build"/>.</summary>
public static class TeamProjectManagementServices
{
    public static ITeamProjectManagementService? Override;
    public static TeamCommandVault? VaultOverride;
    /// <summary>Runs after a confirmed change so the workspace is read again; the default syncs the signed-in account.</summary>
    public static Action? AfterChangeOverride;
    static TeamCommandVault? _vault;

    public static ITeamProjectManagementService Current => Override ?? new TeamProjectManagementClient(CloudServices.Backend ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks."));

    public static TeamCommandVault Vault => VaultOverride ?? (_vault ??= new TeamCommandVault(PlatformServices.CreateSecretVault(AppHost.Current.Paths), TeamProjectCommand.StoragePrefix));

    /// <summary>False once the signed-in account is no longer the one the screen started with.</summary>
    public static bool IsCurrent(ITeamProjectManagementService service)
        => Override is not null || (AppHost.Current is { Mode: AccountMode.Cloud } host && host.UserId.Equals(service.Account, StringComparison.OrdinalIgnoreCase));

    public static void Changed()
    {
        if (AfterChangeOverride is { } over) { over(); return; }
        if (AppHost.Current is { Mode: AccountMode.Cloud } host) host.SyncNow();
    }
}

/// <summary>
/// "Projects" for one team (the Mac's <c>TeamProjectManagementView</c>): the projects the person can access, one project's settings and access, and
/// the nine administration changes (new project, settings, rename, archive, reopen, move, new subproject, member access, reset access). Every
/// change is reviewed on the page, saved before it is sent, and retried unchanged after a lost reply. Task editing is not part of this screen.
/// </summary>
public sealed class TeamProjectManagementView : UserControl
{
    /// <summary>The entry point (team detail, Projects): <paramref name="teamId"/> is the team, <paramref name="close"/> closes the dialog.</summary>
    public static Control Build(string teamId, Action close) => new TeamProjectManagementView(teamId, close);

    /// <summary>One change being prepared on its own page: which action, for which project and member, and what the service reviewed.</summary>
    sealed record Edit(TeamProjectAction Action, TeamProjectManagementDetail? Detail, TeamOrganizationDetail.Member? Member, TeamProjectStructureReview? Review, TeamProjectHierarchyReview? Hierarchy = null, string? DestinationName = null);

    readonly string _team;
    readonly Action _close;
    readonly ITeamProjectManagementService? _service;
    readonly TeamProjectBrowser? _browser;
    readonly TeamProjectCommandModel? _model;
    readonly List<string> _trail = [];
    string? _project;
    string? _message, _reviewError;
    bool _loaded, _preparing, _askClear;
    long _epoch;

    // the page being edited
    Edit? _edit;
    string _name = "";
    TeamProjectVisibility _visibility = TeamProjectVisibility.Private;
    string? _folder;
    TeamProjectRole _role = TeamProjectRole.Viewer;
    string? _formError;
    Button? _confirm;
    Func<bool>? _canConfirm;

    // the destination picker for a move
    TeamProjectBrowser? _picker;
    TeamProjectManagementDetail? _moveSource;
    bool _pickerLoaded;
    string? _pickerError;

    /// <summary>True while a load, review or request is running (self tests wait for it).</summary>
    public bool Working => _preparing || !_loaded || _browser?.Loading == true || _model?.Busy == true || (_picker is not null && (!_pickerLoaded || _picker.Loading));

    public TeamProjectManagementView(string team, Action close)
    {
        _team = team; _close = close;
        if (TeamFeatureFlags.Current.TeamsEnabled)
        {
            try
            {
                _service = TeamProjectManagementServices.Current;
                var service = _service;
                _browser = TeamProjectBrowser.For(service, team, () => TeamProjectManagementServices.IsCurrent(service));
                _model = new TeamProjectCommandModel(service, TeamProjectManagementServices.Vault, () => TeamProjectManagementServices.IsCurrent(service));
            }
            catch (Exception e) when (e is BackendException or InvalidOperationException)
            {
                _browser = null; _model = null; _loaded = true;
                _message = e is BackendException { Kind: BackendErrorKind.AuthRequired } ? TeamProjectBrowser.SignInMessage : TeamMessages.Unavailable;
            }
        }
        else { _message = TeamMessages.Unavailable; _loaded = true; }
        Rebuild();
        if (_browser is not null) _ = StartAsync();
        DetachedFromVisualTree += (_, _) => { _epoch++; _browser?.Invalidate(); _picker?.Invalidate(); _model?.Close(); };
    }

    async Task StartAsync()
    {
        await _model!.LoadAsync();
        await RefreshAsync();
    }

    async Task RefreshAsync()
    {
        var epoch = _epoch;
        _loaded = false; Rebuild();
        await _browser!.RefreshAsync(_project);
        if (epoch != _epoch) return;
        _loaded = true; Rebuild();
    }

    // ------------------------------------------------------------------ navigation

    void Open(string? project, bool push = true)
    {
        if (push) _trail.Add(_project ?? "");
        _project = project; ResetPage(); _ = RefreshAsync();
    }

    void Back()
    {
        var previous = _trail.Count > 0 ? _trail[^1] : "";
        if (_trail.Count > 0) _trail.RemoveAt(_trail.Count - 1);
        _project = previous.Length == 0 ? null : previous; ResetPage(); _ = RefreshAsync();
    }

    void ResetPage()
    {
        _edit = null; _picker?.Invalidate(); _picker = null; _moveSource = null; _reviewError = null; _formError = null; _askClear = false;
        _model?.DismissNotices();
    }

    TeamOrganizationDetail? TeamDetail => _browser?.Team;
    bool Idle => _model is { Busy: false, Pending: null } && !_preparing && _loaded;

    string? FolderName(string? id) => id is null ? null : TeamDetail?.Folders.FirstOrDefault(f => f.Id == id)?.Name;

    TeamOrganizationDetail.Member Identity(TeamOrganizationDetail.Member member)
    {
        if (TeamDetail?.Members.FirstOrDefault(m => m.Id == member.Id && m.Role == member.Role) is not { } known) return member;
        return member with { VerifiedEmail = known.VerifiedEmail, DisplayName = member.DisplayName ?? known.DisplayName };
    }

    // ------------------------------------------------------------------ beginning a change

    void Begin(TeamProjectAction action, TeamOrganizationDetail.Member? member = null)
    {
        if (_preparing || _model is not { Current: true, Pending: null, Busy: false } || TeamDetail is not { } team) return;
        var detail = _browser?.Detail;
        if (action == TeamProjectAction.Create)
        {
            if (team.Team.Role == TeamOrganizationRole.Guest || team.Team.Archived || _browser?.SetupPaused != false) return;
        }
        else
        {
            if (detail is null || !detail.Access.CanManageAccess) return;
            if (action is TeamProjectAction.Settings or TeamProjectAction.Rename or TeamProjectAction.Unarchive || action.Hierarchical()) { if (!detail.Editable) return; }
            if (action == TeamProjectAction.Rename || action.Structural())
            {
                if (detail.Access.Archive is not { } archive) return;
                if (action.Structural() && (archive.Own == (action == TeamProjectAction.Archive) || (action == TeamProjectAction.Unarchive && archive.Inherited))) return;
            }
            if (action == TeamProjectAction.SetAccess && (member is null || detail.Roles(member).Count == 0)) return;
            if (action == TeamProjectAction.ResetAccess && (member is null || !detail.CanReset(member))) return;
        }
        _reviewError = null; _formError = null;
        if (action == TeamProjectAction.CreateSubproject && detail?.Access.Hierarchy is not null) { _ = PrepareSubprojectAsync(team, detail); return; }
        if (action.Structural() && detail is not null) { _ = PrepareStructureAsync(team, detail, action); return; }
        StartForm(new Edit(action, detail, member is null ? null : Identity(member), null));
    }

    async Task PrepareSubprojectAsync(TeamOrganizationDetail team, TeamProjectManagementDetail detail)
    {
        _preparing = true; Rebuild();
        var epoch = _epoch;
        try
        {
            var reviewed = await _service!.HierarchyReviewAsync(_team, Rec.NewId(), detail.Access.Id, TeamProjectAction.CreateSubproject);
            if (epoch != _epoch || _browser?.Detail?.Access != detail.Access || _model is not { Current: true, Pending: null } || reviewed.ParentRevision != detail.Access.Revision || reviewed.TeamRevision != team.Team.Revision) throw new OperationCanceledException();
            StartForm(new Edit(TeamProjectAction.CreateSubproject, detail, null, null, reviewed, detail.Access.Name ?? "Selected project"));
        }
        catch (Exception) when (epoch == _epoch) { _reviewError = "This parent couldn’t be reviewed. Refresh and check your management access."; }
        _preparing = false; if (epoch == _epoch) Rebuild();
    }

    async Task PrepareStructureAsync(TeamOrganizationDetail team, TeamProjectManagementDetail detail, TeamProjectAction action)
    {
        _preparing = true; Rebuild();
        var epoch = _epoch;
        try
        {
            var review = await _service!.StructureReviewAsync(_team, detail.Access.Id, action);
            if (epoch != _epoch || _browser?.Detail?.Access != detail.Access || _model is not { Current: true, Pending: null } || review.Revision != detail.Access.Revision || review.TeamRevision != team.Team.Revision || review.Archive != detail.Access.Archive) throw new OperationCanceledException();
            StartForm(new Edit(action, detail, null, review));
        }
        catch (Exception) when (epoch == _epoch) { _reviewError = "This project branch couldn’t be reviewed. Refresh and check that you can manage every subproject."; }
        _preparing = false; if (epoch == _epoch) Rebuild();
    }

    void StartForm(Edit edit)
    {
        _edit = edit; _formError = null;
        _name = edit.Action == TeamProjectAction.Rename ? edit.Detail?.Access.Name ?? "" : "";
        _visibility = edit.Action == TeamProjectAction.CreateSubproject ? TeamProjectVisibility.Private : edit.Detail?.Access.Visibility ?? TeamProjectVisibility.Private;
        _folder = edit.Action == TeamProjectAction.CreateSubproject ? null : edit.Detail?.Access.Folder;
        _role = edit.Member is { } m ? edit.Detail?.Grants.GetValueOrDefault(m.Id) ?? edit.Detail?.Effective(m) ?? TeamProjectRole.Viewer : TeamProjectRole.Viewer;
        Rebuild();
    }

    void BeginMove(TeamProjectManagementDetail detail)
    {
        if (_preparing || !detail.Editable || detail.Access.Hierarchy is null || _model is not { Current: true, Pending: null, Busy: false } || _service is null) return;
        var service = _service;
        _moveSource = detail; _pickerLoaded = false; _pickerError = null;
        _picker = TeamProjectBrowser.For(service, _team, () => TeamProjectManagementServices.IsCurrent(service));
        Rebuild();
        _ = LoadPickerAsync();
    }

    async Task LoadPickerAsync()
    {
        var epoch = _epoch; var picker = _picker!;
        await picker.RefreshAsync();
        if (epoch != _epoch || picker != _picker) return;
        _pickerLoaded = true; Rebuild();
    }

    bool PickerValid()
        => _picker is { } p && _moveSource is { } source && _model is { Current: true, Pending: null } && p.Team?.Team.Revision == TeamDetail?.Team.Revision
            && p.Projects.FirstOrDefault(x => x.Id == source.Access.Id) == source.Access;

    async Task ChooseDestinationAsync(string? parent, string name)
    {
        if (!PickerValid() || _preparing || _moveSource is not { } source || TeamDetail is not { } team || _picker is not { } picker) return;
        _preparing = true; _pickerError = null; Rebuild();
        var epoch = _epoch;
        try
        {
            var result = await _service!.HierarchyReviewAsync(_team, source.Access.Id, parent, TeamProjectAction.Move);
            if (epoch != _epoch || !PickerValid() || result.Parent != parent || result.Revision != source.Access.Revision || result.TeamRevision != team.Team.Revision) throw new OperationCanceledException();
            if (parent is not null && result.ParentRevision != picker.Projects.FirstOrDefault(p => p.Id == parent)?.Revision) throw new OperationCanceledException();
            StartForm(new Edit(TeamProjectAction.Move, source, null, null, result, name));
        }
        catch (Exception) when (epoch == _epoch) { _pickerError = "This branch couldn’t be reviewed. Close and refresh, then check that you can manage every subproject and the destination."; }
        _preparing = false; if (epoch == _epoch) Rebuild();
    }

    // ------------------------------------------------------------------ sending

    bool NameValid => TeamOrganizationValue.ValidName(_name.Trim());

    bool CanConfirm(Edit edit) => edit.Action switch
    {
        TeamProjectAction.Move => edit.Hierarchy is not null,
        TeamProjectAction.CreateSubproject => edit.Hierarchy is not null && NameValid,
        TeamProjectAction.Archive or TeamProjectAction.Unarchive => edit.Review is not null,
        TeamProjectAction.Rename => _name.Trim() != edit.Detail?.Access.Name && NameValid,
        TeamProjectAction.Create => NameValid,
        TeamProjectAction.Settings => _visibility != edit.Detail?.Access.Visibility || _folder != edit.Detail?.Access.Folder,
        TeamProjectAction.SetAccess => edit.Member is { } m && edit.Detail?.Grants.GetValueOrDefault(m.Id) != _role,
        _ => true,
    };

    async Task SubmitAsync(Edit edit)
    {
        if (!CanConfirm(edit) || _model is not { Current: true } || TeamDetail is not { } team || _service is null) return;
        TeamProjectCommand command;
        try
        {
            var settings = edit.Action.Creation() || edit.Action == TeamProjectAction.Settings;
            command = TeamProjectCommand.Create(_service.Account, _service.Origin, edit.Action, team.Team.Id, edit.Hierarchy?.Project ?? edit.Detail?.Access.Id ?? Rec.NewId(), team.Team.Revision,
                edit.Action.Creation() ? null : edit.Detail?.Access.Revision, edit.Action.Creation() || edit.Action == TeamProjectAction.Rename ? _name : null,
                settings ? _visibility : null, settings ? _folder : null, edit.Member?.Id, edit.Action == TeamProjectAction.SetAccess ? _role : null, edit.Review, edit.Hierarchy);
        }
        catch (BackendException) { _formError = "This change couldn’t be prepared. Check the project and try again."; Rebuild(); return; }
        var send = _model.SendAsync(command);
        Rebuild();
        await send;
        if (_model.Pending is not null || _model.Success is not null) { _edit = null; _picker?.Invalidate(); _picker = null; _moveSource = null; }
        else _formError = _model.Message ?? "The change couldn’t be saved. Try again.";
        Rebuild();
        await ReceivedAsync();
    }

    async Task RetryAsync()
    {
        if (_model?.Pending is null) return;
        var retry = _model.RetryAsync(); Rebuild();
        await retry;
        await ReceivedAsync();
    }

    async Task ClearAsync(TeamProjectCommand command)
    {
        if (_model is null) return;
        _askClear = false;
        var clear = _model.ClearReviewedRequestAsync(command); Rebuild();
        await clear;
        Rebuild();
    }

    async Task ReceivedAsync()
    {
        if (_model?.Receipt is null) { Rebuild(); return; }
        _edit = null; _picker?.Invalidate(); _picker = null; _moveSource = null;
        TeamProjectManagementServices.Changed();
        await RefreshAsync();
    }

    // ------------------------------------------------------------------ screen

    void Rebuild()
    {
        _confirm = null; _canConfirm = null;
        var body = new List<Control?>();
        string title;
        Control? footer = null;
        if (_browser is null) { body.Add(Ui.Note(_message ?? TeamMessages.Unavailable)); title = "Projects"; }
        else if (_browser.Unavailable) { body.Add(Ui.Note(TeamMessages.Unavailable)); title = "Projects"; }
        else if (_edit is { } edit) { title = edit.Action.Title(); body.AddRange(FormBody(edit)); footer = FormFooter(edit); }
        else if (_picker is not null) { title = "Move project"; body.AddRange(PickerBody()); }
        else
        {
            body.AddRange(Status());
            if (!_loaded) body.Add(Ui.Note(_project is null ? "Refreshing projects…" : "Refreshing project…"));
            else if (_browser.Message is { } message) body.Add(Ui.Note(message).Res(TextBlock.ForegroundProperty, "Danger"));
            else if (_browser.Detail is { } detail) body.AddRange(DetailBody(detail));
            else if (_browser.Team is { } team) body.AddRange(ListBody(team));
            title = _project is null ? "Projects" : _browser.Detail?.Access.Title ?? "Project";
        }
        Content = Frame(title, body, footer);
    }

    Control Frame(string title, List<Control?> body, Control? footer)
    {
        var back = _browser is not null && (_edit is not null || _picker is not null || _project is not null);
        var heading = new TextBlock { Text = title, Classes = { "inspectorTitle" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (back)
        {
            Action goBack = _edit is not null && _moveSource is not null && _picker is not null ? () => { _edit = null; _formError = null; Rebuild(); }
                : _edit is not null ? () => { _edit = null; _formError = null; _picker?.Invalidate(); _picker = null; _moveSource = null; Rebuild(); }
                : _picker is not null ? () => { _picker.Invalidate(); _picker = null; _moveSource = null; Rebuild(); }
                : Back;
            left.Children.Add(Ui.Action("Back", goBack, "quiet", _model?.Busy != true, Symbol.ChevronLeft));
        }
        left.Children.Add(heading);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var onPage = _edit is null && _picker is null && _browser is not null && !_browser.Unavailable;
        if (onPage && _loaded && _model is { Pending: null, Busy: false } && TeamDetail is { } team)
        {
            if (_project is null && team.Team.Role != TeamOrganizationRole.Guest && !team.Team.Archived && !_browser!.SetupPaused)
                right.Children.Add(Ui.Action("New project", () => Begin(TeamProjectAction.Create), "primary", !_preparing, Symbol.Add));
            else if (_browser!.Detail?.Editable == true)
                right.Children.Add(Ui.Action("Project settings", () => Begin(TeamProjectAction.Settings), "quiet", !_preparing, Symbol.Options));
        }
        if (onPage) right.Children.Add(Ui.Action("Refresh", () => _ = RefreshAsync(), "quiet", _loaded && _model?.Busy != true, Symbol.ArrowClockwise));
        right.Children.Add(Ui.Action("Done", _close, "quiet", _model?.Busy != true));
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(24, 20, 24, 8) };
        header.Children.Add(left); Grid.SetColumn(right, 1); header.Children.Add(right);
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(24, 0, 24, 24) };
        foreach (var c in body.OfType<Control>()) stack.Children.Add(c);
        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        if (footer is not null) { DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer); }
        root.Children.Add(new ScrollViewer { Content = stack, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        return root;
    }

    // ---- the saved request and the outcome of the last change

    List<Control?> Status()
    {
        var list = new List<Control?>();
        if (_model is null) return list;
        if (_model.Pending is { } pending) list.Add(SavedRequest(pending));
        if (_model.Message is { } message) list.Add(Ui.Note(message).Res(TextBlock.ForegroundProperty, "Danger"));
        if (_model.Success is { } success)
        {
            var rows = new List<Control?> { Ui.Row(success, null, icon: Symbol.CheckmarkCircle) };
            if (_model.AppliedAction == TeamProjectAction.CreateSubproject && _model.Receipt is { } receipt)
                rows.Add(Ui.LinkRow("Open subproject", () => Open(receipt.Project), icon: Symbol.Folder));
            list.Add(Ui.Card(rows.ToArray()));
        }
        if (_model.Busy) list.Add(Ui.Note("Saving project change…"));
        if (_preparing) list.Add(Ui.Note("Reviewing project branch…"));
        if (_reviewError is not null) list.Add(Ui.Note(_reviewError).Res(TextBlock.ForegroundProperty, "Danger"));
        return list;
    }

    Control SavedRequest(TeamProjectCommand pending)
    {
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Ui.Text("Saved project request", "inspectorTitle"));
        panel.Children.Add(Ui.Text(pending.Action.Title(), "sectionHeader"));
        if (pending.Body.Str("name") is { } name) panel.Children.Add(Ui.Text(name));
        if (TeamProjectVisibilities.Parse(pending.Body.Str("visibility")) is { } visibility)
        {
            panel.Children.Add(Ui.Text(visibility == TeamProjectVisibility.Team ? "Requested visibility: Team-visible" : "Requested visibility: Private", "secondary"));
            if (pending.Body.IsNull("folder_id")) panel.Children.Add(Ui.Text("Requested folder: No folder", "secondary"));
            else if (pending.Body.Str("folder_id") is { } id)
                panel.Children.Add(Ui.Text(FolderName(id) is { } folder ? "Requested folder: " + folder : "Requested folder reference: " + id, "secondary"));
        }
        if (pending.Action.Hierarchical())
        {
            panel.Children.Add(Ui.Text(pending.Body.IsNull("parent_id") ? "Destination: Team level" : "Destination: Selected project", "secondary"));
            panel.Children.Add(Ui.Note("Retry keeps the exact destination and branch you reviewed."));
        }
        if (pending.Body.Long("affected_count") is { } count)
            panel.Children.Add(Ui.Text("Reviewed branch: " + (count == 1 ? "1 project" : count.ToString(CultureInfo.InvariantCulture) + " projects") + ". Tasks and explicit subproject archive settings are preserved.", "secondary"));
        if (pending.Body.Str("user_id") is { } user) panel.Children.Add(Ui.Text("Member reference: " + user, "secondary"));
        if (pending.Body.Str("role") is { } role) panel.Children.Add(Ui.Text("Requested access: " + char.ToUpperInvariant(role[0]) + role[1..], "secondary"));
        panel.Children.Add(Ui.Note("The result is uncertain. Retry sends the same saved request, even after relaunch."));
        if (!pending.CanRetry) panel.Children.Add(Ui.Note("This review has expired. Check the project before clearing it."));
        var busy = _model!.Busy;
        panel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0),
            Children =
            {
                Ui.Action("Retry saved request", () => _ = RetryAsync(), "primary", !busy && pending.CanRetry),
                Ui.Action("Check latest project", () => { _edit = null; Open(pending.Project); }, "quiet", !busy),
                Ui.Action("Clear saved request", () => { _askClear = true; Rebuild(); }, "quiet", !busy),
            },
        });
        if (_askClear)
        {
            panel.Children.Add(Ui.Text("Clear saved project request?", "sectionHeader"));
            panel.Children.Add(Ui.Note("Check the latest project first. Clearing this device’s saved request does not undo a change that may already have been accepted."));
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Ui.Action("Clear saved request", () => _ = ClearAsync(pending), "danger", !busy), Ui.Action("Keep it", () => { _askClear = false; Rebuild(); }, "quiet") } });
        }
        return Ui.Card(Ui.Body(panel));
    }

    // ---- the project list

    string ParentTitle(TeamProjectHierarchy hierarchy)
    {
        if (hierarchy.ParentUnavailable) return "Parent project unavailable";
        if (hierarchy.Parent is not { } parent) return "Team level";
        return _browser!.Projects.FirstOrDefault(p => p.Id == parent)?.Name is { } n ? "In " + n : "Subproject";
    }

    List<Control?> ListBody(TeamOrganizationDetail team)
    {
        var list = new List<Control?> { Ui.Text(team.Team.Name, "contentTitle"), Ui.Note("Projects you can access in this team") };
        if (_browser!.SetupPaused) list.Add(Ui.Note("Team setup is paused. Existing projects stay readable."));
        if (_browser.Projects.Count == 0) { list.Add(Ui.Card(Ui.Row("No projects yet", null, icon: Symbol.Folder))); return list; }
        list.Add(Ui.Card(_browser.Projects.Select(project =>
        {
            var lines = new List<string> { project.Role.Title() + " · " + (project.Visibility == TeamProjectVisibility.Team ? "Team-visible" : "Private") };
            if (project.Archive is { } archive) lines.Add(archive.Title);
            if (project.Hierarchy is { } hierarchy) lines.Add(ParentTitle(hierarchy));
            if (FolderName(project.Folder) is { } folder) lines.Add("Folder: " + folder);
            return Ui.LinkRow(project.Title, () => Open(project.Id), string.Join("\n", lines), project.Archive?.Effective == true ? Symbol.Archive : Symbol.Folder);
        }).ToArray<Control?>()));
        return list;
    }

    // ---- one project

    List<Control?> DetailBody(TeamProjectManagementDetail detail)
    {
        var access = detail.Access;
        var list = new List<Control?>();
        var head = new StackPanel { Spacing = 6 };
        head.Children.Add(Ui.Text(access.Title, "contentTitle"));
        if (access.Archive is { } archive) head.Children.Add(Ui.Text(archive.Title, "secondary"));
        head.Children.Add(Ui.Text("Your access: " + access.Role.Title(), "secondary"));
        head.Children.Add(Ui.Text(access.Visibility == TeamProjectVisibility.Team ? "Team-visible" : "Private", "sectionHeader"));
        if (FolderName(access.Folder) is { } folder) head.Children.Add(Ui.Text("Folder: " + folder, "secondary"));
        head.Children.Add(Ui.Note(access.Visibility == TeamProjectVisibility.Team
            ? "Team members have Editor access unless a project override changes it. Guests need explicit access."
            : "Only people with project access, plus the team owner and admins, can view this project."));
        list.Add(Ui.Card(Ui.Body(head)));
        if (access.Hierarchy is { } hierarchy)
        {
            if (hierarchy.Parent is { } parent) list.Add(Ui.Card(Ui.LinkRow("Open parent project", () => Open(parent), icon: Symbol.ArrowUp)));
            else list.Add(Ui.Note(hierarchy.ParentUnavailable ? "Parent project unavailable" : "Team-level project"));
        }
        if (access.CanManageAccess && access.Archive is { } state)
        {
            var free = Idle;
            var rows = new List<Control?>();
            if (detail.Editable) rows.Add(Ui.LinkRow("Rename project", () => Begin(TeamProjectAction.Rename), icon: Symbol.Edit, enabled: free));
            if (detail.Editable && access.Hierarchy is not null)
            {
                rows.Add(Ui.LinkRow("New subproject", () => Begin(TeamProjectAction.CreateSubproject), icon: Symbol.FolderAdd, enabled: free));
                rows.Add(Ui.LinkRow("Move project", () => BeginMove(detail), icon: Symbol.ArrowTurnDownRight, enabled: free));
            }
            if (state.Own)
            {
                if (detail.Editable && !state.Inherited) rows.Add(Ui.LinkRow("Reopen project", () => Begin(TeamProjectAction.Unarchive), icon: Symbol.ArchiveArrowBack, enabled: free));
                else if (state.Inherited) rows.Add(Ui.Row("Reopen the parent project first.", null, icon: Symbol.Info));
            }
            else rows.Add(Ui.LinkRow("Archive project", () => Begin(TeamProjectAction.Archive), icon: Symbol.Archive, enabled: free));
            list.Add(Ui.Heading("Organize project"));
            list.Add(Ui.Card(rows.ToArray()));
        }
        list.Add(Ui.Note("Task editing isn’t available in this preview."));
        if (access.CanManageAccess)
        {
            list.Add(Ui.Heading("Project access"));
            list.Add(Ui.Card(detail.Members.Select(member => MemberRow(detail, member)).ToArray<Control?>()));
            list.Add(Ui.Note("Profile names are chosen by members. Email is shown only when your team role allows it. Project management does not grant access to other projects."));
        }
        return list;
    }

    Control MemberRow(TeamProjectManagementDetail detail, TeamOrganizationDetail.Member member)
    {
        var account = detail.Access.Account;
        var person = Identity(member);
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(Ui.Text(person.Title(account), "sectionHeader"));
        panel.Children.Add(Ui.Note(person.Subtitle(account)));
        panel.Children.Add(Ui.Text(detail.Effective(member)?.Title() ?? "No project access", "secondary"));
        if (member.Role.DirectoryVisible()) panel.Children.Add(Ui.Note("Managed through their team role"));
        else if (_model?.Pending is null)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            var free = _model is { Busy: false } && !_preparing;
            if (detail.Roles(member).Count > 0) buttons.Children.Add(Ui.Action("Change access", () => Begin(TeamProjectAction.SetAccess, member), "quiet", free));
            if (detail.CanReset(member)) buttons.Children.Add(Ui.Action("Reset to team permissions", () => Begin(TeamProjectAction.ResetAccess, member), "quiet", free));
            if (buttons.Children.Count > 0) panel.Children.Add(buttons);
        }
        return Ui.Body(panel);
    }

    // ---- the page of one change

    static string RoleDescription(TeamProjectRole role) => role switch
    {
        TeamProjectRole.Manager => "Manage this project’s settings and access.",
        TeamProjectRole.Editor => "Edit this project’s tasks when team task editing is available.",
        _ => "Read this project without editing it.",
    };

    Control Choice(string title, string? detail, bool selected, Action click)
    {
        Control check = selected ? new SymbolIcon { Symbol = Symbol.CheckmarkCircle, FontSize = 20 }.Res(TemplatedControl.ForegroundProperty, "Accent") : new Border { Width = 20, Height = 20 };
        var row = Ui.Row(title, string.IsNullOrEmpty(detail) ? null : detail, check);
        row.Margin = new Thickness(0);
        var button = new Button
        {
            Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = Ui.RowInset, CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent,
        };
        button.Classes.Add("ghost");
        button.Res(TemplatedControl.ForegroundProperty, "TextPrimary");
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => click();
        return button;
    }

    List<Control?> FormBody(Edit edit)
    {
        var list = new List<Control?>();
        if (_model is not { Current: true } || TeamDetail is not { } team) { list.Add(Ui.Note("Return to the original workspace and review this change again.")); return list; }
        if (edit.Action.Creation() || edit.Action == TeamProjectAction.Rename)
        {
            var box = new TextBox { Text = _name, Watermark = "Project name", MaxLength = 100 };
            AutomationProperties.SetName(box, "Project name");
            box.TextChanged += (_, _) => { _name = box.Text ?? ""; if (_confirm is not null && _canConfirm is not null) _confirm.IsEnabled = _canConfirm() && _model?.Busy != true; };
            list.Add(Ui.Card(Ui.Body(box)));
        }
        else list.Add(Ui.Text(edit.Detail?.Access.Title ?? "Project", "sectionHeader"));
        if (edit.Hierarchy is { } hierarchy)
        {
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(Ui.Text(hierarchy.Count == 1 ? "1 project" : hierarchy.Count + " projects", "sectionHeader"));
            panel.Children.Add(Ui.Text("Destination: " + (edit.DestinationName ?? "Selected project"), "sectionHeader"));
            if (hierarchy.DestinationArchived) panel.Children.Add(Ui.Text("This destination is archived. The project and its tasks will stay hidden from active views until the archived parent branch is reopened."));
            if (hierarchy.Archived) panel.Children.Add(Ui.Text("This project keeps its own archived status."));
            if (edit.Action == TeamProjectAction.Move && _moveSource is not null)
                panel.Children.Add(Ui.Action("Change destination", () => { _edit = null; _formError = null; Rebuild(); }, "quiet", _model.Busy != true && _model.Pending is null));
            panel.Children.Add(Ui.Note(edit.Action == TeamProjectAction.CreateSubproject
                ? "Choose visibility and a folder for the new project. Parent permissions do not carry over."
                : "All tasks, discussions and files stay saved. Each project keeps its permissions, folder and own archive setting."));
            list.Add(Ui.Heading("Review project branch"));
            list.Add(Ui.Card(Ui.Body(panel)));
        }
        if (edit.Review is { } review)
        {
            var panel = new StackPanel { Spacing = 6 };
            panel.Children.Add(Ui.Text(review.Count == 1 ? "1 project" : review.Count + " projects", "sectionHeader"));
            panel.Children.Add(Ui.Text(edit.Action == TeamProjectAction.Archive
                ? "This project and its subprojects will be hidden from active task views. All tasks, discussions and files stay saved."
                : "This project will return to active views. Subprojects that were archived individually will stay archived."));
            panel.Children.Add(Ui.Note("Each subproject keeps its own archive setting. No task is completed, rescheduled or deleted."));
            list.Add(Ui.Heading("Review project branch"));
            list.Add(Ui.Card(Ui.Body(panel)));
        }
        if (edit.Action.Creation() || edit.Action == TeamProjectAction.Settings)
        {
            list.Add(Ui.Heading("Visibility"));
            list.Add(Ui.Card(
                Choice("Private", "Explicit project access, plus the team owner and admins.", _visibility == TeamProjectVisibility.Private, () => { _visibility = TeamProjectVisibility.Private; Rebuild(); }),
                Choice("Team-visible", "Team members default to Editor. Guests still need explicit access.", _visibility == TeamProjectVisibility.Team, () => { _visibility = TeamProjectVisibility.Team; Rebuild(); })));
            list.Add(Ui.Heading("Folder"));
            var folders = new List<Control?> { Choice("No folder", "Keep this project outside team folders.", _folder is null, () => { _folder = null; Rebuild(); }) };
            folders.AddRange(team.Folders.Select(f => Choice(f.Name, null, _folder == f.Id, () => { _folder = f.Id; Rebuild(); })));
            list.Add(Ui.Card(folders.ToArray()));
        }
        if (edit.Member is { } member)
        {
            var panel = new StackPanel { Spacing = 4 };
            panel.Children.Add(Ui.Text(member.Title(team.Account), "sectionHeader"));
            if (member.VerifiedEmail is { } email) panel.Children.Add(Ui.Text(email));
            panel.Children.Add(Ui.Note(member.Id));
            if (member.Id == team.Account) panel.Children.Add(Ui.Note("This changes your own access. You may need a team admin to restore management permissions."));
            list.Add(Ui.Heading("Member"));
            list.Add(Ui.Card(Ui.Body(panel)));
            if (edit.Action == TeamProjectAction.SetAccess)
                list.Add(Ui.Card((member.Role == TeamOrganizationRole.Guest ? [TeamProjectRole.Editor, TeamProjectRole.Viewer] : TeamProjectRoles.All)
                    .Select(r => Choice(r.Title(), RoleDescription(r), _role == r, () => { _role = r; Rebuild(); })).ToArray<Control?>()));
            else list.Add(Ui.Note(edit.Detail?.ResetDescription(member) ?? "Review the team’s default permissions."));
        }
        if (_formError is not null) list.Add(Ui.Note(_formError).Res(TextBlock.ForegroundProperty, "Danger"));
        if (_model.Busy) list.Add(Ui.Note("Saving project change…"));
        return list;
    }

    Control? FormFooter(Edit edit)
    {
        if (_model is not { Current: true }) return null;
        _canConfirm = () => CanConfirm(edit) && _model.Pending is null;
        _confirm = Ui.Action(edit.Action.Creation() ? "Create" : "Confirm", () => _ = SubmitAsync(edit), "primary", _canConfirm() && !_model.Busy);
        var cancel = Ui.Action("Cancel", () => { _edit = null; _formError = null; _picker?.Invalidate(); _picker = null; _moveSource = null; Rebuild(); }, "quiet", !_model.Busy);
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(24, 12, 24, 16), Children = { cancel, _confirm } };
        var border = new Border { Child = bar, BorderThickness = new Thickness(0, 1, 0, 0) };
        border.Res(Border.BorderBrushProperty, "Separator");
        return border;
    }

    // ---- choosing where a project moves

    List<Control?> PickerBody()
    {
        var list = new List<Control?>();
        var picker = _picker!; var source = _moveSource!;
        if (_model is not { Current: true }) { list.Add(Ui.Note("Return to the original workspace and review this move again.")); return list; }
        if (!_pickerLoaded || picker.Loading) { list.Add(Ui.Note("Finding destinations…")); return list; }
        if (picker.Message is { } message)
        {
            list.Add(Ui.Note(message).Res(TextBlock.ForegroundProperty, "Danger"));
            list.Add(new StackPanel { Orientation = Orientation.Horizontal, Children = { Ui.Action("Try again", () => { _pickerLoaded = false; Rebuild(); _ = LoadPickerAsync(); }, "quiet") } });
            return list;
        }
        if (!PickerValid()) { list.Add(Ui.Note("The project changed. Close this screen and refresh before moving it.")); return list; }
        list.Add(Ui.Note("Choose where to move " + (source.Access.Name ?? "this project") + ". Its subprojects move with it."));
        if (source.Access.Hierarchy is { } h && (h.Parent is not null || h.ParentUnavailable))
            list.Add(Ui.Card(Ui.LinkRow("Team level", () => _ = ChooseDestinationAsync(null, "Team level"), icon: Symbol.Grid, enabled: !_preparing)));
        list.Add(Ui.Heading("Projects you manage"));
        var options = TeamProjectMoveOptions.Destinations(source.Access, picker.Projects);
        if (options.Count == 0) list.Add(Ui.Note("No other destinations available"));
        else list.Add(Ui.Card(options.Select(project =>
        {
            var lines = new List<string>();
            if (project.Archive is { } archive) lines.Add(archive.Title);
            if (options.Count(o => o.Name == project.Name) > 1) lines.Add("Project reference: " + project.Id[^8..]);
            return Ui.LinkRow(project.Title, () => _ = ChooseDestinationAsync(project.Id, project.Name ?? "Selected project"), lines.Count == 0 ? null : string.Join("\n", lines), Symbol.Folder, enabled: !_preparing);
        }).ToArray<Control?>()));
        if (_preparing) list.Add(Ui.Note("Reviewing project branch…"));
        if (_pickerError is not null) list.Add(Ui.Note(_pickerError).Res(TextBlock.ForegroundProperty, "Danger"));
        return list;
    }
}
