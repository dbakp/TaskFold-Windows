using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>One personal project branch root that can be offered for a transfer.</summary>
public sealed record TeamProjectAdoptionSource(string Id, string Name, bool Archived);

/// <summary>A team project the person manages, offered as the parent of the transferred branches.</summary>
public sealed record TeamProjectAdoptionParent(string Id, string Name);

/// <summary>What the transfer screen needs from the app: the person's own projects, the destination parents, the clean-workspace stamp and the refresh. Faked by previews and self tests.</summary>
public sealed class TeamProjectAdoptionContext
{
    public required string Account { get; init; }
    public required string Origin { get; init; }
    /// <summary>Projects the person owns that belong to no team.</summary>
    public required Func<IReadOnlyList<TeamProjectAdoptionSource>> PersonalProjects { get; init; }
    /// <summary>Active projects of a team the person manages.</summary>
    public required Func<string, IReadOnlyList<TeamProjectAdoptionParent>> ParentProjects { get; init; }
    /// <summary>The Mac's author stamp: null while anything is unsent or the projects are not the person's own; the same value while nothing relevant changed.</summary>
    public required Func<TeamProjectAdoptionScope, IReadOnlyList<string>, string?> AuthorStamp { get; init; }
    /// <summary>Reloads the workspace after a confirmed transfer; true when it was refreshed.</summary>
    public required Func<TeamProjectAdoptionReceipt, Task<bool>> RefreshAfter { get; init; }
    public Func<bool> Current { get; init; } = () => true;
}

/// <summary>The seam previews and self tests use to swap the hosted service, the saved-request vault and the app context.</summary>
public static class TeamProjectAdoptionServices
{
    public static ITeamProjectAdoptionService? Override;
    public static TeamCommandVault? VaultOverride;
    public static Func<TeamProjectAdoptionContext?>? ContextOverride;
    public static IProjectFilePreparationService? FilesOverride;
    public static TeamCommandVault? FilesVaultOverride;
    static TeamCommandVault? _vault, _filesVault;

    /// <summary>The <c>project-files</c> gateway that prepares private copies of stored files (faked by previews and self tests).</summary>
    public static IProjectFilePreparationService FilesCurrent => FilesOverride ?? new ProjectFilePreparationClient(CloudServices.Backend ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks."), CloudServices.Transport);

    /// <summary>The saved file preparation request, kept in the secret vault apart from the saved transfer.</summary>
    public static TeamCommandVault FilesVault => FilesVaultOverride ?? (_filesVault ??= new TeamCommandVault(PlatformServices.CreateSecretVault(AppHost.Current.Paths), ProjectFilePreparationRequest.StoragePrefix, ProjectFilePreparationRequest.MaximumStoredBytes));

    public static ITeamProjectAdoptionService Current => Override ?? new TeamProjectAdoptionClient(CloudServices.Backend ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks."));

    public static TeamCommandVault Vault => VaultOverride ?? (_vault ??= new TeamCommandVault(PlatformServices.CreateSecretVault(AppHost.Current.Paths), TeamProjectAdoptionCommand.StoragePrefix, TeamProjectAdoptionCommand.MaximumStoredBytes));

    /// <summary>The app context, or null when there is no signed-in cloud account.</summary>
    public static TeamProjectAdoptionContext? Context()
    {
        if (ContextOverride is { } over) return over();
        var host = AppHost.Current;
        if (host is null || host.Mode != AccountMode.Cloud || CloudServices.Backend is not { Session: not null } backend) return null;
        var account = host.UserId.ToLowerInvariant();
        bool Own(string id) => host.Engine?.Boundary is { } b && b.Projects.TryGetValue(id, out var p) && !p.IsTeam && p.Role == "owner"
            && string.Equals(host.Find("projects", id)?.Str("user_id"), account, StringComparison.OrdinalIgnoreCase);
        return new TeamProjectAdoptionContext
        {
            Account = account, Origin = TeamRpc.Origin(backend),
            PersonalProjects = () => host.Engine?.Boundary is { } b
                ? b.PersonalProjects.Where(p => Own(p.Id)).Select(p => new TeamProjectAdoptionSource(p.Id, host.Find("projects", p.Id)?.Str("name") ?? "Project " + p.Id[^8..], host.Find("projects", p.Id)?.Bool("is_archived") == true))
                    .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList() : [],
            ParentProjects = team => host.Engine?.Boundary is { } b
                ? b.TeamProjects.Where(p => p.TeamId == team && p.Role == "manager" && !p.Archived).Select(p => new TeamProjectAdoptionParent(p.Id, host.Find("projects", p.Id)?.Str("name") ?? "Project " + p.Id[^8..]))
                    .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList() : [],
            AuthorStamp = (scope, ids) =>
            {
                if (host.Engine?.Boundary is not { } b || host.Snapshot.Pending.Count != 0 || scope.Account != account || scope.Origin != TeamRpc.Origin(backend)
                    || !scope.Roots.All(ids.Contains) || !ids.All(Own)) return null;
                return b.Token + "|" + host.Snapshot.Rows("projects").Count + "|" + host.Snapshot.Rows("tasks").Count;
            },
            RefreshAfter = _ => { host.SyncNow(); return Task.FromResult(true); },
            Current = () => host.Mode == AccountMode.Cloud && host.UserId.Equals(host.Backend.Session?.User.Id, StringComparison.OrdinalIgnoreCase),
        };
    }
}

/// <summary>
/// "Bring projects to a team": choose personal project branches and a destination, review exactly what comes with them and who keeps access, then
/// transfer them as one request (the Mac's <c>TeamProjectAdoptionView</c>). A lost reply keeps the original request for a safe retry. Stored files move as private
/// copies: they are prepared first, the person consents to share the copies, and originals stay private. Whether files can be prepared is decided by the
/// service alone (as on the Mac, where the task-file upload switch does not apply to a transfer); without it the screen says the files need a supported service.
/// </summary>
public sealed class TeamProjectAdoptionView : UserControl
{
    public const string FilesCustodyNote = "Files need a separate access review before these projects can move. Your original files stay where they are.";
    public const string FilesNeedService = "These stored files need a supported, enabled transfer service. Older or unavailable file references need separate review.";

    /// <summary>The entry point: <paramref name="preselectedProjectId"/> is a personal project to start with (or null), <paramref name="close"/> closes the dialog and
    /// <paramref name="openProjects"/> opens a team's project list (to check the latest projects while a transfer is saved).</summary>
    public static Control Build(string? preselectedProjectId, Action close, Action<string>? openProjects = null) => new TeamProjectAdoptionView(preselectedProjectId, close, openProjects, null);

    readonly string? _preselected;
    readonly Action _close;
    readonly Action<string>? _openProjects;
    readonly TeamProjectAdoptionContext? _ctx;
    readonly ITeamProjectAdoptionService? _service;
    readonly TeamProjectAdoptionModel? _model;
    ProjectFilePreparationModel? _files;
    TeamOrganizationOverview? _overview;
    List<TeamOrganization> _eligible = [];
    TeamOrganizationDetail? _detail;
    TeamProjectAdoptionInspection? _inspection;
    TeamProjectAdoptionReview? _review;
    TeamProjectAdoptionReceipt? _receipt;
    TeamProjectAdoptionCommand? _clearing;
    readonly HashSet<string> _selected = [];
    readonly Dictionary<string, TeamProjectAdoptionChoice> _choices = [];
    string _team = "", _folder = "", _parent = "";
    TeamProjectAdoptionVisibility _visibility = TeamProjectAdoptionVisibility.Private;
    bool _pause, _recordingConsent, _stopConsent, _keepConsent, _shareFiles;
    bool _preparing, _loaded, _teamsLoading, _teamsLoaded, _needsRefresh, _selectedOnce, _filesAttempted;
    string? _stamp, _message, _teamsMessage;
    long _epoch;

    /// <summary>True while a request, review or load is running (self tests wait for it).</summary>
    public bool Working => _preparing || _model?.Busy == true || _files?.Busy == true || !_loaded || _teamsLoading;

    /// <summary>The file preparation model (self tests read it).</summary>
    internal ProjectFilePreparationModel? Files => _files;

    internal TeamProjectAdoptionView(string? preselected, Action close, Action<string>? openProjects, TeamProjectAdoptionContext? context)
    {
        _preselected = preselected; _close = close; _openProjects = openProjects;
        if (TeamFeatureFlags.Current.TeamsEnabled)
        {
            _ctx = context ?? TeamProjectAdoptionServices.Context();
            if (_ctx is not null)
            {
                try
                {
                    _service = TeamProjectAdoptionServices.Current;
                    _model = new TeamProjectAdoptionModel(_ctx.Account, _ctx.Origin, TeamProjectAdoptionServices.Vault, _service, () => _ctx.Current());
                }
                catch (Exception e) when (e is BackendException or InvalidOperationException) { _model = null; }
            }
        }
        Rebuild();
        if (_model is not null) _ = StartAsync();
        DetachedFromVisualTree += (_, _) => { _epoch++; _model?.Close(); _files?.Close(); };
    }

    void Ui_(Action a) { if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a); }

    bool Current => _ctx is not null && _model is { Current: true } && _ctx.Current();

    // ------------------------------------------------------------------ loading

    async Task StartAsync()
    {
        await _model!.LoadAsync().ConfigureAwait(false);
        Ui_(() => { _loaded = true; Rebuild(); });
        if (_model.RecoveryLoaded) await LoadFilesAsync().ConfigureAwait(false);
        if (_model.RecoveryLoaded && _model.Pending is null) await LoadTeamsAsync(null).ConfigureAwait(false);
    }

    /// <summary>Reads this device's saved file preparation (and asks the service what became of it). Nothing new is started.</summary>
    async Task LoadFilesAsync()
    {
        if (_ctx is null || !Current) return;
        Ui_(() => _files?.Close());
        ProjectFilePreparationModel? value = null;
        try { value = new ProjectFilePreparationModel(_ctx.Account, _ctx.Origin, TeamProjectAdoptionServices.FilesVault, TeamProjectAdoptionServices.FilesCurrent, () => _ctx.Current() && _model is { Current: true }); }
        catch (Exception e) when (e is BackendException or InvalidOperationException) { }
        Ui_(() => { _files = value; if (value is not null) value.Changed += () => Ui_(Rebuild); Rebuild(); });
        if (value is not null) await value.LoadAsync().ConfigureAwait(false);
        Ui_(() => _filesAttempted = true);
        Ui_(Rebuild);
    }

    async Task LoadTeamsAsync(string? team)
    {
        if (_service is null || _ctx is null || _teamsLoading) return;
        var epoch = _epoch;
        Ui_(() => { _teamsLoading = true; _teamsMessage = null; Rebuild(); });
        try
        {
            var overview = await _service.TeamsAsync().ConfigureAwait(false);
            if (overview.Account != _service.Account || overview.Origin != _service.Origin) throw TeamProjectAdoptionValue.Invalid;
            var eligible = overview.Enabled ? overview.Teams.Where(t => !t.Archived && t.Role != TeamOrganizationRole.Guest).ToList() : [];
            var chosen = team is not null && eligible.Any(t => t.Id == team) ? team : eligible.FirstOrDefault()?.Id;
            var detail = chosen is null ? null : await _service.TeamAsync(chosen).ConfigureAwait(false);
            Ui_(() =>
            {
                if (epoch != _epoch) return;
                _overview = overview; _eligible = eligible; _team = chosen ?? ""; _detail = detail; _folder = ""; _parent = "";
                if (!overview.Enabled) _teamsMessage = TeamMessages.Unavailable;
                if (!_selectedOnce && _preselected is not null && _ctx.PersonalProjects().Any(p => p.Id == _preselected)) _selected.Add(_preselected);
                _selectedOnce = true;
            });
        }
        catch (Exception e) when (e is not OperationCanceledException) { Ui_(() => _teamsMessage = TeamMessages.ForReadFailure(e)); }
        Ui_(() => { _teamsLoading = false; _teamsLoaded = true; Rebuild(); });
    }

    async Task ChangeTeamAsync(string team)
    {
        if (_service is null || team == _team) return;
        _team = team; _folder = ""; _parent = ""; _detail = null; Rebuild();
        var epoch = _epoch;
        try
        {
            var detail = await _service.TeamAsync(team).ConfigureAwait(false);
            Ui_(() => { if (epoch == _epoch && _team == team) _detail = detail; });
        }
        catch (Exception e) when (e is not OperationCanceledException) { Ui_(() => _teamsMessage = TeamMessages.ForReadFailure(e)); }
        Ui_(Rebuild);
    }

    // ------------------------------------------------------------------ state rules

    IReadOnlyList<string> InspectedIds => _inspection?.Projects.Select(p => p.Id).ToList() ?? [];

    bool ReviewCurrent()
    {
        if (_ctx is null || !Current || _inspection is null || _stamp is null) return false;
        return _ctx.AuthorStamp(_inspection.Scope, InspectedIds) == _stamp;
    }

    bool RecordingConsentsMet(TeamProjectAdoptionInspection i)
    {
        if (!i.NeedsRecordingCustody) return true;
        if (i.SupportedRecordingPolicy is null || i.RecordingInventory is not { } inventory) return false;
        return (inventory.Published == 0 || _recordingConsent) && (inventory.Pending == 0 || _stopConsent) && (inventory.Retained == 0 || _keepConsent);
    }

    /// <summary>A review without file copies needs no consent; one with them needs the person's switch and the very same ready, unexpired preparation.</summary>
    bool FileConsentHolds(TeamProjectAdoptionReview r) => r.FileConsent is null || (_shareFiles && Equals(r.FileConsent, _files?.ConsentFor(r.Inspection)));

    bool FileConsentsMet(TeamProjectAdoptionInspection i) => i.ProviderFiles == 0 || (i.FilePreparationSupported && _shareFiles && _files?.ConsentFor(i) is not null);

    void InvalidateReview() { _shareFiles = false; _recordingConsent = false; _stopConsent = false; _keepConsent = false; if (_inspection is null || _receipt is not null) return; _epoch++; _preparing = false; _review = null; _message = null; }

    void ResetReview()
    {
        _shareFiles = false; _epoch++; _inspection = null; _review = null; _stamp = null; _choices.Clear(); _pause = false; _recordingConsent = false; _stopConsent = false; _keepConsent = false; _message = null;
    }

    static string Failure(Exception e, string fallback) => e switch
    {
        BackendException { Kind: BackendErrorKind.AuthRequired } => TeamMessages.SignInAgain,
        TeamWorkspaceUnavailable => TeamMessages.Unavailable,
        _ => fallback,
    };

    // ------------------------------------------------------------------ actions

    async Task InspectAsync()
    {
        if (_service is null || _ctx is null || !Current || _preparing || _selected.Count == 0 || _team.Length == 0) return;
        var epoch = ++_epoch;
        _preparing = true; _message = null; Rebuild();
        try
        {
            var scope = new TeamProjectAdoptionScope(_ctx.Account, _ctx.Origin, _team, _selected, _visibility, _folder.Length == 0 ? null : _folder, _parent.Length == 0 ? null : _parent);
            var before = _ctx.AuthorStamp(scope, scope.Roots) ?? throw TeamProjectAdoptionValue.Invalid;
            var value = await _service.InspectAsync(scope).ConfigureAwait(false);
            Ui_(() =>
            {
                if (epoch != _epoch || !Current || before != _ctx.AuthorStamp(scope, value.Projects.Select(p => p.Id).ToList())) throw TeamProjectAdoptionValue.Invalid;
                _inspection = value; _stamp = before; _choices.Clear(); _pause = false; _shareFiles = false; _recordingConsent = false; _stopConsent = false; _keepConsent = false; _review = null;
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Ui_(() => { if (epoch == _epoch) _message = Failure(e, "The contents couldn’t be reviewed. Finish any pending sync or task edits, then refresh the team and try again."); });
        }
        Ui_(() => { if (epoch == _epoch) _preparing = false; Rebuild(); });
    }

    async Task PrepareReviewAsync(TeamProjectAdoptionInspection i)
    {
        if (_service is null || !ReviewCurrent() || _preparing) return;
        var epoch = ++_epoch;
        _preparing = true; _message = null; Rebuild();
        try
        {
            var decisions = i.People.Select(p => new TeamProjectAdoptionDecision(p.Project, p.User ?? throw TeamProjectAdoptionValue.Invalid, _choices.TryGetValue(p.DecisionId!, out var c) ? c : throw TeamProjectAdoptionValue.Invalid)).ToList();
            var value = await _service.ReviewAsync(i, decisions, _pause ? TeamProjectConnectionPolicy.Pause : null, i.NeedsRecordingCustody && RecordingConsentsMet(i) ? i.SupportedRecordingPolicy : null, _shareFiles ? _files?.ConsentFor(i) : null).ConfigureAwait(false);
            Ui_(() => { if (epoch != _epoch || !ReviewCurrent()) throw TeamProjectAdoptionValue.Invalid; _review = value; });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Ui_(() => { if (epoch == _epoch) _message = Failure(e, "The saved contents or access may have changed. Start a fresh review before transferring."); });
        }
        Ui_(() => { if (epoch == _epoch) _preparing = false; Rebuild(); });
    }

    async Task ConfirmAsync(TeamProjectAdoptionReview r)
    {
        if (_model is null || !ReviewCurrent() || !Equals(_review, r) || !FileConsentHolds(r) || !RecordingConsentsMet(r.Inspection)) { _message = "Finish any edits and refresh this review before transferring."; Rebuild(); return; }
        TeamProjectAdoptionCommand command;
        try { command = TeamProjectAdoptionCommand.FromReview(r); }
        catch (BackendException) { _message = "This review expired or changed. Review the transfer again."; Rebuild(); return; }
        var send = _model.SendAsync(command, () => ReviewCurrent() && Equals(_review, r) && FileConsentHolds(r) && RecordingConsentsMet(r.Inspection));
        Rebuild();
        await send.ConfigureAwait(false);
        await ReceivedAsync().ConfigureAwait(false);
    }

    async Task RetryAsync()
    {
        if (_model is null) return;
        var retry = _model.RetryAsync(); Ui_(Rebuild);
        await retry.ConfigureAwait(false);
        await ReceivedAsync().ConfigureAwait(false);
    }

    async Task ReceivedAsync()
    {
        if (_model?.Receipt is not { } receipt || _ctx is null) { Ui_(Rebuild); return; }
        Ui_(() => { _receipt = receipt; _inspection = null; _review = null; _choices.Clear(); _shareFiles = false; _preparing = true; Rebuild(); });
        // The service has applied the transfer: the saved file preparation it used is finished and can be forgotten here.
        if (receipt.Command.FileConsent is { } consent && _files is { } files && consent.Request.Equals(files.Request)) { try { await files.ClearCommittedAsync().ConfigureAwait(false); } catch (Exception e) when (e is BackendException or InvalidOperationException) { } }
        var refreshed = await _ctx.RefreshAfter(receipt).ConfigureAwait(false);
        Ui_(() => { _needsRefresh = !refreshed; _preparing = false; Rebuild(); });
    }

    async Task RefreshAsync()
    {
        if (_receipt is not { } receipt || _ctx is null) return;
        _preparing = true; Rebuild();
        var ok = await _ctx.RefreshAfter(receipt).ConfigureAwait(false);
        Ui_(() => { _needsRefresh = !ok; _preparing = false; Rebuild(); });
    }

    async Task ClearAsync(TeamProjectAdoptionCommand pending)
    {
        if (_model is null) return;
        await _model.ClearAsync(pending).ConfigureAwait(false);
        Ui_(() => { _clearing = null; if (_model.Pending is null) ResetReview(); Rebuild(); });
        if (_model.Pending is null) await LoadTeamsAsync(null).ConfigureAwait(false);
    }

    void CheckSaved() { if (_model is null) return; var load = _model.LoadAsync(); Rebuild(); _ = AfterLoadAsync(load); }

    async Task AfterLoadAsync(Task load)
    {
        await load.ConfigureAwait(false);
        Ui_(Rebuild);
        if (_model!.RecoveryLoaded) await LoadFilesAsync().ConfigureAwait(false);
        if (_model!.RecoveryLoaded && _model.Pending is null) await LoadTeamsAsync(null).ConfigureAwait(false);
    }

    void Finish() { _epoch++; _close(); }

    // ------------------------------------------------------------------ view

    static StackPanel Group(string? heading, params Control?[] content)
    {
        var s = new StackPanel { Spacing = 8 };
        if (heading is not null) s.Children.Add(Settings.Ui.Heading(heading));
        foreach (var c in content.OfType<Control>()) s.Children.Add(c);
        return s;
    }

    static Control Notice(string text, Symbol icon, string? classes = "secondary")
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
        row.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = icon, FontSize = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) }.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "TextSecondary"));
        var label = Settings.Ui.Text(text, classes);
        label.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        return row;
    }

    static Control Note(string text) => Settings.Ui.Body(Settings.Ui.Note(text));
    static string Short(string id) => id[^8..];
    static string Plural(int n, string one, string many) => n == 1 ? one : many;

    void Rebuild()
    {
        var content = new StackPanel { Spacing = 12, Margin = new Thickness(24) };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        header.Children.Add(Settings.Ui.Text("Bring projects to a team", "inspectorTitle"));
        var busy = _preparing || _model?.Busy == true || _files?.Busy == true;
        var closeButton = Settings.Ui.Action(_receipt is not null ? "Done" : _model?.Pending is not null || _files?.Request is not null ? "Close" : "Cancel", Finish, "quiet", !busy);
        Grid.SetColumn(closeButton, 1);
        header.Children.Add(closeButton);
        content.Children.Add(header);

        if (!TeamFeatureFlags.Current.TeamsEnabled) content.Children.Add(Notice(TeamMessages.Unavailable, Symbol.LockClosed));
        else if (_model is null || _ctx is null || !Current)
            content.Children.Add(Group(null, Notice("Transfer unavailable", Symbol.Person, null), Settings.Ui.Text("Return to the original synced account to continue.", "secondary")));
        else Fill(content);
        Content = new ScrollViewer { Content = content, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    void Fill(StackPanel content)
    {
        var model = _model!;
        var busy = _preparing || model.Busy || _files?.Busy == true;
        if (_receipt is { } receipt) Success(content, receipt, busy);
        else if (!_loaded) { }
        else if (!model.RecoveryLoaded)
            content.Children.Add(Group(null, Notice("Check saved transfers first", Symbol.ArrowUpload, null),
                Settings.Ui.Text("This device’s private recovery must be read before starting another transfer. Any saved request is kept.", "secondary"),
                Settings.Ui.Action("Check saved transfer", CheckSaved, "quiet", !busy)));
        else if (model.Pending is { } pending) Recovery(content, pending, busy);
        else if (_filesAttempted && _files?.RecoveryLoaded != true)
        {
            var rows = new List<Control?> { Settings.Ui.Text("Check this device’s saved file preparation before starting another transfer.", "secondary"), Settings.Ui.Action("Check saved file preparation", () => _ = LoadFilesAsync(), "quiet", !busy) };
            if (!string.IsNullOrEmpty(_files?.Message)) rows.Add(Settings.Ui.Text(_files!.Message, "secondary"));
            content.Children.Add(Group(null, rows.ToArray()));
        }
        else if (_inspection is { } i)
        {
            if (ReviewCurrent())
            {
                Header(content, i.TeamName);
                Contents(content, i);
                if (_review is { } r) FinalReview(content, r, busy); else Decisions(content, i, busy);
            }
            else
                content.Children.Add(Group(null, Notice("Refresh this review", Symbol.ArrowSync, null),
                    Settings.Ui.Text("Saved work, open editors or project access changed. Finish any edits, then review the current projects again.", "secondary"),
                    Settings.Ui.Action("Choose projects again", () => { ResetReview(); Rebuild(); }, "quiet")));
        }
        else if (_files?.Request is { } savedFiles) SavedFiles(content, savedFiles, busy);
        else Authoring(content, busy);

        if (!_loaded || _preparing || model.Busy || _teamsLoading || (_files?.Busy == true && _files.Page is null))
            content.Children.Add(Settings.Ui.Text(!_loaded ? "Loading…" : model.Busy ? "Confirming transfer…" : _preparing ? "Reviewing projects…" : _files?.Busy == true ? "Preparing private copies…" : "Loading teams…", "secondary"));
        if (!string.IsNullOrEmpty(model.Message)) content.Children.Add(Settings.Ui.Text(model.Message, "secondary"));
        if (!string.IsNullOrEmpty(_files?.Message) && !(_filesAttempted && _files.RecoveryLoaded != true)) content.Children.Add(Settings.Ui.Text(_files!.Message, "secondary"));
        if (!string.IsNullOrEmpty(_message)) content.Children.Add(Notice(_message, Symbol.ErrorCircle));
    }

    static void Header(StackPanel content, string teamName)
        => content.Children.Add(Group(null,
            Settings.Ui.Text("Make room for shared work", "sectionHeader"),
            Settings.Ui.Text("Bring a personal project branch into " + teamName + ", with its history and details intact.", "secondary"),
            Notice("Review first. Transfer together.", Symbol.ShieldLock)));

    // ---- choosing

    void Authoring(StackPanel content, bool busy)
    {
        var team = _eligible.FirstOrDefault(t => t.Id == _team);
        if (!_teamsLoaded && !_teamsLoading) _ = LoadTeamsAsync(null);
        Header(content, team?.Name ?? "a team");
        if (_teamsMessage is { } teamsMessage) content.Children.Add(Notice(teamsMessage, Symbol.LockClosed));
        if (_teamsLoaded && team is null)
        {
            if (_teamsMessage is null)
                content.Children.Add(Group(null, Notice("No saved transfer", Symbol.ArrowUpload, null), Settings.Ui.Text("Transfers you need to confirm appear here. Start a new transfer from a team’s project list.", "secondary")));
            return;
        }
        if (team is null) return;

        var personal = _ctx!.PersonalProjects();
        var rows = personal.Select(p => Settings.Ui.LinkRow(p.Name, () => { if (!_selected.Remove(p.Id)) _selected.Add(p.Id); Rebuild(); }, p.Archived ? "Archived" : null,
            _selected.Contains(p.Id) ? Symbol.CheckmarkCircle : Symbol.Circle, !busy && (_selected.Contains(p.Id) || _selected.Count < 100))).ToList<Control?>();
        if (personal.Count == 0) rows.Add(Settings.Ui.Body(Settings.Ui.Text("No owned personal projects are available.", "secondary")));
        rows.Add(Note("Every descendant is included, along with archived projects and completed work. Select separate branches; the review lists everything that moves."));
        content.Children.Add(Group("Choose project branches", Settings.Ui.Card(rows.ToArray())));

        var parents = _ctx.ParentProjects(_team);
        var location = new List<Control?>();
        location.Add(Settings.Ui.Row("Team", null, Settings.Ui.Combo(_eligible.Select(t => (t.Name, t.Id)), _team, id => { _ = ChangeTeamAsync(id); }, enabled: !busy && _eligible.Count > 1)));
        location.Add(Settings.Ui.Row("Who can see these projects", null, Settings.Ui.Segmented([("Private", "private"), ("Team-visible", "team")], _visibility.Wire(),
            v => { _visibility = v == "team" ? TeamProjectAdoptionVisibility.Team : TeamProjectAdoptionVisibility.Private; Ui_(Rebuild); }, 90)));
        location.Add(Note(_visibility == TeamProjectAdoptionVisibility.Private ? "Only project grants and team administrators provide access."
            : "Team members have editor access unless a project grant overrides it. Guests need an explicit grant."));
        location.Add(Settings.Ui.Row("Folder", null, Settings.Ui.Combo(new[] { ("No folder", "") }.Concat((_detail?.Folders ?? []).Select(f => (f.Name, f.Id))), _folder, id => _folder = id, enabled: !busy)));
        location.Add(Settings.Ui.Row("Parent project", null, Settings.Ui.Combo(new[] { ("Team level", "") }.Concat(parents.Select(p => (p.Name, p.Id))), _parent, id => _parent = id, enabled: !busy)));
        content.Children.Add(Group("Team location", Settings.Ui.Card(location.ToArray())));

        content.Children.Add(Group(null, Settings.Ui.Action("Review contents and access", () => _ = InspectAsync(), "primary", _selected.Count > 0 && !busy && _detail is not null, Symbol.PeopleSettings),
            Settings.Ui.Note("Save or discard queued work and close task editors for these projects before continuing.")));
    }

    // ---- what comes with you

    void Contents(StackPanel content, TeamProjectAdoptionInspection i)
    {
        var rows = new List<Control?>
        {
            Settings.Ui.CountRow("Projects", i.Projects.Count.ToString()),
            Settings.Ui.CountRow("Tasks, including completed", i.Count("tasks").ToString()),
            Settings.Ui.CountRow("Task history entries", i.Count("task_activity").ToString()),
        };
        if (i.SupportsChildHistory) rows.Add(Settings.Ui.CountRow("Subtask history entries", i.Count("task_node_activity").ToString()));
        rows.Add(Settings.Ui.CountRow("Discussion comments", i.Count("task_comments").ToString()));
        rows.Add(Settings.Ui.CountRow("Attachments, including comments and subtasks", i.Attachments.ToString()));
        if (i.FileInventory is { Count: > 0 } files)
        {
            rows.Add(Settings.Ui.CountRow("Stored file references", files.Stored.ToString()));
            if (files.Legacy > 0) rows.Add(Settings.Ui.CountRow("Older file references", files.Legacy.ToString()));
            if (files.Unavailable > 0) rows.Add(Settings.Ui.CountRow("References needing attention", files.Unavailable.ToString()));
        }
        if (i.FileInventory is { Count: > 0 }) rows.Add(Note(FilesCustodyNote));
        if (i.RecordingInventory is { Count: > 0 } recordings)
        {
            rows.Add(Settings.Ui.CountRow("Published recordings", recordings.Published.ToString()));
            if (recordings.Pending > 0) rows.Add(Settings.Ui.CountRow("Unfinished recordings", recordings.Pending.ToString()));
            if (recordings.Retained > 0) rows.Add(Settings.Ui.CountRow("Removed recordings", recordings.Retained.ToString()));
            if (recordings.Unavailable > 0) rows.Add(Settings.Ui.CountRow("Recordings needing attention", recordings.Unavailable.ToString()));
            rows.Add(Note(i.SupportedRecordingPolicy == TeamProjectRecordingPolicy.PrivateHistory ? "Removed recordings will stay private. Review any published recordings or unfinished sends below."
                : i.SupportedRecordingPolicy == TeamProjectRecordingPolicy.StopUnfinished ? "Published recordings can move with these projects. Review the separate choice to stop unfinished sends before continuing."
                : i.RecordingTransferSupported ? "Published recordings move with these projects. Their access follows the team settings you review below."
                : "These recordings need attention or transfer support before the projects can move."));
        }
        if (i.SupportsChildRecordCustody)
        {
            rows.Add(Note("Saved copies of deleted subtasks stay private. Previous subtask Undo actions cannot restore work into the team; refresh any pending subtask edits after the transfer."));
            if (i.PrivateSubtaskUndoCount > 0) rows.Add(Settings.Ui.CountRow("Your private deleted-subtask copies", i.PrivateSubtaskUndoCount.ToString()));
        }
        foreach (var p in i.Projects)
        {
            var note = p.Depth == 1 ? "Selected branch" : "Subproject · level " + p.Depth;
            if (p.Archived) note += " · Stays archived";
            else if (i.InheritsArchiveAfter(p)) note += " · Archived with parent";
            else if (p.Inherited) note += " · Inherited archive will clear at this destination";
            rows.Add(Settings.Ui.Row(p.Name ?? "Project " + Short(p.Id), note, null, icon: Symbol.Folder));
        }
        if (i.DestinationArchived) rows.Add(Settings.Ui.Body(Notice("The destination is archived. These projects will inherit that state.", Symbol.Archive)));
        rows.Add(Note("Notes, dates, checklists and saved history stay with their task. External links keep their provider’s access rules."));
        content.Children.Add(Group("What comes with you", Settings.Ui.Card(rows.ToArray())));
    }

    // ---- decisions

    void ChoiceChanged(string id, string value)
    {
        if (TeamProjectAdoptionChoices.Parse(value) is { } c) _choices[id] = c;
        else if (value == "retire") _choices[id] = TeamProjectAdoptionChoice.Retire;
        else _choices.Remove(id);
        InvalidateReview();
        Dispatcher.UIThread.Post(Rebuild);
    }

    void Decisions(StackPanel content, TeamProjectAdoptionInspection i, bool busy)
    {
        var rows = new List<Control?>();
        foreach (var person in i.People)
        {
            var id = person.DecisionId!;
            var options = new List<(string, string)> { ("Choose access…", "") };
            if (person.Eligible) { options.Add(("Keep as editor", "editor")); options.Add(("Keep as viewer", "viewer")); }
            options.Add(("Retire personal access", "retire"));
            var selected = _choices.TryGetValue(id, out var choice) ? (choice == TeamProjectAdoptionChoice.Retire ? "retire" : choice.Wire()!) : "";
            rows.Add(Settings.Ui.Row(person.Email ?? "Collaborator " + Short(person.User ?? "00000000"), i.Projects.FirstOrDefault(p => p.Id == person.Project)?.Name ?? "Selected project",
                Settings.Ui.Combo(options, selected, v => ChoiceChanged(id, v), enabled: !busy)));
            if (!person.Eligible) rows.Add(Note("Not currently an eligible member of this team. This transfer will not invite them."));
        }
        if (i.People.Count == 0) rows.Add(Settings.Ui.Body(Settings.Ui.Text("No accepted personal collaborators need a decision.", "secondary")));
        rows.Add(Note("Retiring a personal grant does not remove access supplied by team visibility or an administrator role. The next step shows the effective access."));
        rows.Add(Note("All " + i.Collaborators.Count + " personal invitation records will close, including pending invitations. No team membership or invitation is created."));
        content.Children.Add(Group("Personal collaborators", Settings.Ui.Card(rows.ToArray())));

        if (i.HasConnections && i.SupportsConnectionPause)
        {
            var c = new List<Control?>
            {
                Settings.Ui.Row("Pause connections for these projects", null, Settings.Ui.Switch(_pause, v => { _pause = v; InvalidateReview(); Dispatcher.UIThread.Post(Rebuild); }, !busy)),
                Note("Email addresses and verified project webhooks stay paused. Unfinished project webhook setups are cancelled. Queued outgoing updates for this work are discarded."),
                Note("Global webhooks keep their other personal work. Addresses, secrets and endpoints are not moved into the team. A team connection needs separate authorization."),
            };
            if (i.InflightUpdates > 0) c.Add(Settings.Ui.Body(Notice("An update is still sending. Wait a minute, then choose projects again for a fresh review.", Symbol.Clock)));
            content.Children.Add(Group("Personal connections", Settings.Ui.Card(c.ToArray())));
        }

        if (i.NeedsRecordingCustody && i.SupportedRecordingPolicy is not null && i.RecordingInventory is { } inv)
        {
            var r = new List<Control?> { Note("People with access to the destination projects can listen. Previously downloaded copies cannot be recalled.") };
            if (inv.Published > 0) r.Add(Settings.Ui.Row("Move " + inv.Published + " published " + Plural(inv.Published, "recording", "recordings") + " with these projects", null,
                Settings.Ui.Switch(_recordingConsent, v => { _recordingConsent = v; Dispatcher.UIThread.Post(Rebuild); }, !busy)));
            if (inv.Pending > 0)
            {
                r.Add(Settings.Ui.Row("Stop " + inv.Pending + " unfinished " + Plural(inv.Pending, "send", "sends"), null, Settings.Ui.Switch(_stopConsent, v => { _stopConsent = v; Dispatcher.UIThread.Post(Rebuild); }, !busy)));
                r.Add(Note("These sends cannot finish in the team. Saved recordings on their authors’ devices stay unchanged."));
            }
            if (inv.Retained > 0)
            {
                r.Add(Settings.Ui.Row("Keep " + inv.Retained + " removed " + Plural(inv.Retained, "recording", "recordings") + " private", null, Settings.Ui.Switch(_keepConsent, v => { _keepConsent = v; Dispatcher.UIThread.Post(Rebuild); }, !busy)));
                r.Add(Note("Removed recordings keep their cleanup schedule. Saved local copies stay unchanged; sharing one later needs a fresh audience review."));
            }
            content.Children.Add(Group("Recording access", Settings.Ui.Card(r.ToArray())));
        }

        FileChoices(content, i, busy);

        var ready = !busy && _choices.Count == i.People.Count && !(i.HasConnections && i.SupportsConnectionPause && !_pause) && RecordingConsentsMet(i) && FileConsentsMet(i) && _files?.Busy != true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Settings.Ui.Action("Back to projects", () => { ResetReview(); Rebuild(); }, "quiet", !busy));
        buttons.Children.Add(Settings.Ui.Action("Review the transfer", () => _ = PrepareReviewAsync(i), "primary", ready));
        content.Children.Add(buttons);
    }

    // ---- final review

    void Effects(List<Control?> rows, TeamProjectConnectionEffects effects)
    {
        rows.Add(Settings.Ui.CountRow("Email routes kept paused", effects.Values["email_routes_paused"].ToString()));
        rows.Add(Settings.Ui.CountRow("Project webhooks kept paused", effects.Values["project_webhooks_paused"].ToString()));
        rows.Add(Settings.Ui.CountRow("Unfinished webhook setups cancelled", effects.Values["pending_webhooks_cancelled"].ToString()));
        rows.Add(Settings.Ui.CountRow("Global webhooks keeping personal scope", effects.Values["global_webhooks_excluded"].ToString()));
        rows.Add(Settings.Ui.CountRow("Queued updates discarded", effects.Values["queued_updates_discarded"].ToString()));
    }

    void FinalReview(StackPanel content, TeamProjectAdoptionReview r, bool busy)
    {
        var i = r.Inspection;
        if (r.ConnectionEffects is { } effects)
        {
            var c = new List<Control?>(); Effects(c, effects);
            c.Add(Note("Other personal projects keep their connections. Paused personal connections cannot resume into this team; connect a supported team destination separately."));
            content.Children.Add(Group("Connections after transfer", Settings.Ui.Card(c.ToArray())));
        }
        var folder = i.Scope.Folder is { } f ? _detail?.Folders.FirstOrDefault(x => x.Id == f)?.Name ?? "Selected folder" : "No folder";
        var parent = i.Scope.Parent is { } p ? _ctx!.ParentProjects(i.Scope.Team).FirstOrDefault(x => x.Id == p)?.Name ?? "Selected project" : "Team level";
        content.Children.Add(Group("Reviewed destination", Settings.Ui.Card(Settings.Ui.CountRow("Team", i.TeamName), Settings.Ui.CountRow("Visibility", i.Scope.Visibility.Title()),
            Settings.Ui.CountRow("Folder", folder), Settings.Ui.CountRow("Parent project", parent))));

        var access = new List<Control?>();
        foreach (var d in r.Decisions)
        {
            var person = i.People.FirstOrDefault(x => x.DecisionId == d.Id);
            var effective = r.EffectiveRoles.TryGetValue(d.Id, out var role) ? role.ToString() : "None";
            access.Add(Settings.Ui.Row(person?.Email ?? "Collaborator " + Short(d.User), d.Choice.Title() + " · Effective access: " + effective));
        }
        access.Add(Settings.Ui.CountRow("Assignments cleared", r.AssignmentsCleared.ToString()));
        access.Add(Settings.Ui.CountRow("Personal invitations closed", r.InvitationsClosed.ToString()));
        access.Add(Note("You become a manager of these projects. Team administrators retain management access."));
        content.Children.Add(Group("Access after transfer", Settings.Ui.Card(access.ToArray())));

        var rows = new List<Control?>();
        if (i.NeedsRecordingCustody && r.RecordingPolicy is null) rows.Add(Settings.Ui.Body(Notice("Review recording access before transferring these projects.", Symbol.MicSparkle)));
        if (r.RecordingCount is > 0 and var published) rows.Add(Settings.Ui.CountRow("Published recordings moving", published.ToString()));
        if (r.UnfinishedRecordingCount is > 0 and var unfinished) rows.Add(Settings.Ui.CountRow("Unfinished sends stopping", unfinished.ToString()));
        if (r.RetainedRecordingCount is { } retained) rows.Add(Settings.Ui.CountRow("Removed recordings kept private", retained.ToString()));
        if (r.FileConsent is { } consent)
        {
            rows.Add(Settings.Ui.CountRow("Private copies shared", consent.Count.ToString()));
            rows.Add(Note("Original files stay private. People with access to the destination can download the copies; previously downloaded copies cannot be recalled."));
        }
        if (r.NeedsFileCustody) rows.Add(Settings.Ui.Body(Notice("Some files need a custody review before this branch can transfer.", Symbol.Attach)));
        if (r.NeedsIntegrationPause) rows.Add(Settings.Ui.Body(Notice("Personal email or webhook connections need a pause or destination review first.", Symbol.Link)));
        if (i.InflightUpdates > 0) rows.Add(Settings.Ui.Body(Settings.Ui.Text("An outgoing update is still finishing. Wait a minute, then refresh the project review.", "secondary")));
        if (!r.CanCommit && i.InflightUpdates == 0 && !r.NeedsFileCustody && !r.NeedsIntegrationPause && !i.NeedsRecordingCustody)
            rows.Add(Settings.Ui.Body(Settings.Ui.Text("Project transfers have not been enabled for this service yet.", "secondary")));
        rows.Add(Settings.Ui.Body(Settings.Ui.Text("These projects will belong to the team. Returning them to personal ownership is a separate transfer; there is no automatic Undo.")));
        content.Children.Add(Settings.Ui.Card(rows.ToArray()));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Settings.Ui.Action("Back to access choices", () => { _review = null; _shareFiles = false; _recordingConsent = false; _stopConsent = false; _keepConsent = false; Rebuild(); }, "quiet", !busy));
        buttons.Children.Add(Settings.Ui.Action("Transfer to team", () => _ = ConfirmAsync(r), "primary", !busy && r.CanCommit && r.Expires > DateTimeOffset.UtcNow, Symbol.FolderArrowRight));
        content.Children.Add(buttons);
    }

    // ---- stored files

    /// <summary>The "File access" section: private copies are prepared first, then shared only after the person's own switch and a review that carries them.</summary>
    void FileChoices(StackPanel content, TeamProjectAdoptionInspection i, bool busy)
    {
        if ((i.FileInventory?.Stored ?? 0) == 0) return;
        var rows = new List<Control?> { Note("Prepare private copies first. They become available to people with access to the destination only after you confirm the transfer. Original files stay private.") };
        if (_files?.Request is { } request)
        {
            if (request.Matches(i))
            {
                FileProgress(rows, _files, i.FilePreparationSupported);
                if (!i.FilePreparationSupported)
                    rows.Add(Settings.Ui.Body(Settings.Ui.Text("File transfers are currently unavailable. Your saved preparation and originals remain private. You can check or cancel it, then review again when transfers are available.", "secondary")));
                if (_files.ConsentFor(i) is { } consent)
                    rows.Add(Settings.Ui.Row("Share " + consent.Count + " prepared " + Plural(consent.Count, "file", "files") + " with these projects", null,
                        Settings.Ui.Switch(_shareFiles, v => { _shareFiles = v; _review = null; Dispatcher.UIThread.Post(Rebuild); }, !busy)));
            }
            else rows.Add(Settings.Ui.Body(Settings.Ui.Text("A different file preparation is saved. Close this review to check or cancel that preparation first.", "secondary")));
        }
        else if (i.FilePreparationSupported)
        {
            rows.Add(Settings.Ui.Body(Settings.Ui.Action("Prepare private file copies", () => { if (!ReviewCurrent()) return; _shareFiles = false; _ = _files?.PrepareAsync(i); }, "quiet", !busy && _files is not null, Symbol.Copy)));
            rows.Add(Settings.Ui.Note("Up to 5 MB per stored file. Preparing copies does not share them or change the originals."));
        }
        else rows.Add(Settings.Ui.Body(Settings.Ui.Text(FilesNeedService, "secondary")));
        content.Children.Add(Group("File access", Settings.Ui.Card(rows.ToArray())));
    }

    /// <summary>Progress, state and the Stop, Continue, Check and Cancel buttons of a saved file preparation.</summary>
    void FileProgress(List<Control?> rows, ProjectFilePreparationModel files, bool canContinue = true)
    {
        if (files.Page is { } page)
        {
            if (page.State == ProjectFilePreparationState.Committed)
            {
                rows.Add(Settings.Ui.Body(Notice("This transfer already completed", Symbol.CheckmarkCircle, null)));
                rows.Add(Note("Check the latest team projects before clearing this device’s preparation record."));
                rows.Add(Settings.Ui.Body(Settings.Ui.Action("Clear completed preparation", () => _ = ClearPreparationAsync(files), "quiet", !files.Busy)));
            }
            else if (page.State is ProjectFilePreparationState.Cancelled or ProjectFilePreparationState.Expired)
                rows.Add(Settings.Ui.Body(Settings.Ui.Text(page.State == ProjectFilePreparationState.Expired ? "This preparation expired. Cancel it and review the current projects again." : "This preparation is cancelled; originals are unchanged.", "secondary")));
            else
            {
                var bar = new Avalonia.Controls.ProgressBar { Minimum = 0, Maximum = Math.Max(1, page.Total), Value = page.Prepared, Height = 6 };
                Avalonia.Automation.AutomationProperties.SetName(bar, page.Prepared + " of " + page.Total + " files prepared");
                rows.Add(Settings.Ui.Body(new StackPanel { Spacing = 6, Children = { Settings.Ui.Text(page.Prepared + " of " + page.Total + " files prepared", "secondary"), bar } }));
                foreach (var item in page.Items.Take(3)) rows.Add(Settings.Ui.Row(item.Label, null, null, icon: item.Phase == ProjectFileItemPhase.Ready ? Symbol.CheckmarkCircle : Symbol.Document));
                if (page.State == ProjectFilePreparationState.Ready) rows.Add(Settings.Ui.Body(Notice("Private copies are ready for your review", Symbol.LockClosed, null)));
            }
        }
        else
        {
            if (files.Busy) rows.Add(Settings.Ui.Body(Settings.Ui.Text("Preparing private copies…", "secondary")));
            rows.Add(Settings.Ui.Body(Settings.Ui.Text("The saved preparation needs confirmation. Nothing is shared by checking it.", "secondary")));
        }
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (files.Busy) actions.Children.Add(Settings.Ui.Action("Stop preparing", () => { _shareFiles = false; files.Stop(); }, "quiet", true, Symbol.Stop));
        else if (files.Page?.State != ProjectFilePreparationState.Committed)
        {
            if (canContinue && files.Page?.State is not (ProjectFilePreparationState.Cancelled or ProjectFilePreparationState.Expired) && files.Consent is null)
                actions.Children.Add(Settings.Ui.Action("Continue preparing files", () => { _shareFiles = false; _ = files.ResumeAsync(); }, "quiet"));
            if (!canContinue) actions.Children.Add(Settings.Ui.Action("Check saved file preparation", () => { _shareFiles = false; _ = files.LoadAsync(); }, "quiet"));
            actions.Children.Add(Settings.Ui.Action("Cancel file preparation", () => { _shareFiles = false; _review = null; _ = files.CancelAsync(); }, "danger"));
        }
        if (actions.Children.Count > 0) rows.Add(Settings.Ui.Body(actions));
    }

    async Task ClearPreparationAsync(ProjectFilePreparationModel files)
    {
        await files.ClearCommittedAsync().ConfigureAwait(false);
        Ui_(() => { ResetReview(); Rebuild(); });
    }

    /// <summary>An interrupted preparation found at start: check it, then review the original projects again to continue.</summary>
    void SavedFiles(StackPanel content, ProjectFilePreparationRequest request, bool busy)
    {
        var rows = new List<Control?> { Note("This device kept an interrupted file preparation. Check its original projects before continuing. No file is shared without the final transfer confirmation.") };
        if (_files is not null) FileProgress(rows, _files);
        if (_files?.Page?.State != ProjectFilePreparationState.Committed)
            rows.Add(Settings.Ui.Body(Settings.Ui.Action("Review original projects", () => _ = ResumeFileReviewAsync(request), "primary", !busy)));
        content.Children.Add(Group("Saved file preparation", Settings.Ui.Card(rows.ToArray())));
    }

    /// <summary>Inspects the original projects of a saved preparation again; the review continues only if it is still the same source.</summary>
    async Task ResumeFileReviewAsync(ProjectFilePreparationRequest request)
    {
        if (_service is null || _ctx is null || !Current || _preparing || !request.Equals(_files?.Request) || _ctx.AuthorStamp(request.Scope, request.Scope.Roots) is not { } before)
        {
            _message = "Refresh the workspace and finish any open edits before reviewing these projects."; Rebuild(); return;
        }
        var epoch = ++_epoch;
        _preparing = true; _message = null; Rebuild();
        try
        {
            var value = await _service.InspectAsync(request.Scope).ConfigureAwait(false);
            Ui_(() =>
            {
                if (epoch != _epoch || !Current || !request.Matches(value) || before != _ctx.AuthorStamp(request.Scope, value.Projects.Select(p => p.Id).ToList())) throw ProjectFilePreparationRequest.Invalid;
                _inspection = value; _stamp = before; _choices.Clear(); _pause = false; _shareFiles = false; _recordingConsent = false; _stopConsent = false; _keepConsent = false; _review = null;
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Ui_(() => { if (epoch == _epoch) _message = "The saved source changed or access is unavailable. Your originals are kept; cancel this private preparation before starting a fresh review."; });
        }
        Ui_(() => { if (epoch == _epoch) _preparing = false; Rebuild(); });
    }

    // ---- saved transfer and result

    void Recovery(StackPanel content, TeamProjectAdoptionCommand c, bool busy)
    {
        var body = new List<Control?>();
        body.Add(Settings.Ui.Body(Notice("The result needs confirmation", Symbol.ArrowUpload, null)));
        body.Add(Settings.Ui.CountRow("Reviewed projects", c.Projects.Count.ToString()));
        body.Add(Settings.Ui.CountRow("Visibility", c.Scope.Visibility.Title()));
        body.Add(Note("Retry sends the exact saved request, even if the review expired or team access changed. Task contents are refreshed separately."));
        if (c.RecordingCount is > 0 and var published) body.Add(Settings.Ui.CountRow("Reviewed published recordings", published.ToString()));
        if (c.UnfinishedRecordingCount is > 0 and var unfinished) body.Add(Settings.Ui.CountRow("Reviewed unfinished sends to stop", unfinished.ToString()));
        if (c.RetainedRecordingCount is { } retained) body.Add(Settings.Ui.CountRow("Reviewed removed recordings kept private", retained.ToString()));
        if (c.FileConsent is { } consent)
        {
            body.Add(Settings.Ui.CountRow("Reviewed file copies", consent.Count.ToString()));
            body.Add(Note("Retry confirms the same reviewed copies. Original files remain private."));
        }
        if (c.ConnectionEffects is { } effects)
        {
            body.Add(Note("This saved request includes these connection actions. Retry preserves later changes."));
            Effects(body, effects);
        }
        content.Children.Add(Group("Saved transfer", Settings.Ui.Card(body.ToArray())));
        if (_clearing is not null)
        {
            content.Children.Add(Group("Clear this saved transfer?",
                Settings.Ui.Text("Check the latest projects first. This removes the retry from this device; it does not undo a transfer that may already have succeeded.", "secondary"),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
                {
                    Settings.Ui.Action("Keep request", () => { _clearing = null; Rebuild(); }, "quiet"),
                    Settings.Ui.Action("Clear saved request", () => _ = ClearAsync(c), "danger", !busy),
                } }));
            return;
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(Settings.Ui.Action("Retry saved transfer", () => _ = RetryAsync(), "primary", !busy));
        if (_openProjects is not null && TeamFeatureFlags.Current.TeamsEnabled) buttons.Children.Add(Settings.Ui.Action("Check latest projects", () => _openProjects(c.Scope.Team), "quiet", !busy));
        buttons.Children.Add(Settings.Ui.Action("Review clearing this request", () => { _clearing = c; Rebuild(); }, "quiet", !busy));
        content.Children.Add(buttons);
    }

    void Success(StackPanel content, TeamProjectAdoptionReceipt r, bool busy)
    {
        var rows = new List<Control?>
        {
            Settings.Ui.Body(Notice("Projects transferred", Symbol.CheckmarkCircle, null)),
            Settings.Ui.Body(Settings.Ui.Text("All " + r.Command.Projects.Count + " projects have transferred. Saved work and history are preserved.")),
        };
        if (r.Command.FileConsent is { } copies)
        {
            rows.Add(Settings.Ui.CountRow("File copies transferred", copies.Count.ToString()));
            rows.Add(Settings.Ui.Body(Settings.Ui.Text("Original files remain in your private storage.", "secondary")));
        }
        if (r.Command.RecordingCount is > 0 and var published) rows.Add(Settings.Ui.CountRow("Recordings transferred", published.ToString()));
        if (r.Command.UnfinishedRecordingCount is > 0 and var unfinished) rows.Add(Settings.Ui.CountRow("Unfinished sends stopped", unfinished.ToString()));
        if (r.Command.RetainedRecordingCount is { } retained) rows.Add(Settings.Ui.CountRow("Removed recordings kept private", retained.ToString()));
        content.Children.Add(Settings.Ui.Card(rows.ToArray()));
        if (_needsRefresh)
            content.Children.Add(Group(null, Settings.Ui.Text("The transfer is confirmed. Refresh the workspace to review current access and any preserved drafts.", "secondary"),
                Settings.Ui.Action("Refresh workspace", () => _ = RefreshAsync(), "quiet", !busy)));
        else content.Children.Add(Settings.Ui.Text("Your current accessible projects have been refreshed.", "secondary"));
    }
}
