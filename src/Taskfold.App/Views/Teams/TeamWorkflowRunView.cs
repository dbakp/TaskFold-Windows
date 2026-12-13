using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.App.Views.Templates;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>The seam previews and self tests use to swap the hosted run service and the saved-request vault.</summary>
public static class TeamWorkflowRunServices
{
    public static ITeamWorkflowRunService? Override;
    public static TeamCommandVault? VaultOverride;
    static TeamCommandVault? _vault;

    public static ITeamWorkflowRunService Current => Override ?? new TeamWorkflowRunClient(CloudServices.Backend ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks."), TemplateService.Hooks);

    public static TeamCommandVault Vault => VaultOverride ?? (_vault ??= new TeamCommandVault(PlatformServices.CreateSecretVault(AppHost.Current.Paths), TeamWorkflowRunCommand.StoragePrefix, TeamWorkflowRunCommand.MaximumStoredBytes));

    public static ProjectTemplateHooks Hooks => TemplateService.Hooks;
}

/// <summary>
/// "Use in shared workspace": starts a fresh workflow from a private or team template inside a team (the Mac's <c>TeamWorkflowRunView</c>). Choose the team and
/// destination, review exactly what will be created and who can see it, then create it as one request. A lost reply keeps the original request for a safe retry.
/// </summary>
public sealed class TeamWorkflowRunView : UserControl
{
    /// <summary>The entry point (workflow sheet, Use shared workflow): <paramref name="personalTemplateId"/> is one of the person's own templates.</summary>
    public static Control Build(string personalTemplateId, Action close) => new TeamWorkflowRunView(personalTemplateId, null, null, close, null);

    /// <summary>Starts from a team template already read (Team templates, Use in a shared workflow); <paramref name="team"/> is its team and the first choice.</summary>
    public static Control BuildFor(string team, TeamWorkflowSource source, Action close) => new TeamWorkflowRunView(null, source, team, close, null);

    /// <summary>Only the saved request, if one exists (Settings, Shared workflow requests).</summary>
    public static Control BuildSaved(Action close) => new TeamWorkflowRunView(null, null, null, close, null);

    sealed record Prepared(TeamWorkflowRunPlan Plan, TeamWorkflowRunCommand Command);

    readonly string? _personalId;
    readonly Action _close;
    readonly ITeamWorkflowRunService? _service;
    readonly TeamWorkflowRunModel? _model;
    readonly TeamWorkflowDestinations? _catalog;
    readonly Func<bool> _current;
    TeamWorkflowSource? _source, _changed;
    ProjectTemplate? _definition;
    Prepared? _prepared;
    string _team = "", _project = "", _folder = "", _parent = "", _name = "";
    TeamWorkflowVisibility _visibility = TeamWorkflowVisibility.Team;
    bool _dated, _accepted, _working, _loaded, _sourceReadable, _askRetry, _askStop;
    DateTime _date = DateTime.Today;
    string? _message;
    long _epoch;

    /// <summary>True while a request, review or load is running (self tests wait for it).</summary>
    public bool Working => _working || !_loaded || _model?.Busy == true || _catalog?.Loading == true;

    internal TeamWorkflowRunView(string? personalId, TeamWorkflowSource? source, string? team, Action close, Func<bool>? current)
    {
        _personalId = personalId; _close = close; _source = source; _current = current ?? (() => true); _team = team ?? "";
        if (source is not null) _definition = source.Shared?.Supported ?? Definition(source);
        if (TeamFeatureFlags.Current.TeamsEnabled)
        {
            try
            {
                _service = TeamWorkflowRunServices.Current;
                _model = new TeamWorkflowRunModel(_service, TeamWorkflowRunServices.Vault, _current, TeamWorkflowRunServices.Hooks);
                _catalog = new TeamWorkflowDestinations(_service, _current);
            }
            catch (Exception e) when (e is BackendException or InvalidOperationException) { _message = e is BackendException { Kind: BackendErrorKind.AuthRequired } ? TeamMessages.SignInAgain : TeamMessages.Unavailable; _loaded = true; }
        }
        else { _message = TeamMessages.Unavailable; _loaded = true; }
        if (source is not null) _name = source.Name;
        Rebuild();
        if (_model is not null) _ = StartAsync();
        DetachedFromVisualTree += (_, _) => { _epoch++; _model?.Close(); _catalog?.Invalidate(); };
    }

    static ProjectTemplate? Definition(TeamWorkflowSource source) { try { return new ProjectTemplate(source.Document, TeamWorkflowRunServices.Hooks); } catch (FeatureFailure) { return null; } }

    void Ui_(Action a) { if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a); }

    bool HasSource => _personalId is not null || _source is not null;
    bool Disabled => _working || _model is null || _model.Busy || _model.Pending is not null || !_model.RecoveryLoaded;
    IEnumerable<TeamWorkflowProject> Eligible => (_catalog?.Projects ?? []).Where(TeamWorkflowDestinations.Editable);
    string? NameIssue => _definition?.Kind == ProjectTemplateKind.Project && !TeamOrganizationValue.ValidName(_name.Trim()) ? "Use a project name of 1 to 100 characters without line breaks." : null;

    // ------------------------------------------------------------------ loading

    async Task StartAsync()
    {
        await _model!.LoadAsync().ConfigureAwait(false);
        Ui_(() => { _loaded = true; Rebuild(); });
        if (HasSource) await RefreshAsync().ConfigureAwait(false);
    }

    async Task<TeamWorkflowSource> ReadSourceAsync()
    {
        if (_personalId is not null) return TeamWorkflowSource.FromPersonal(await _service!.PersonalSourceAsync(_personalId).ConfigureAwait(false));
        var shared = _source!.Shared!;
        return TeamWorkflowSource.FromShared(await TeamTemplateServices.Current.DetailAsync(shared.Scope.Team, shared.Metadata.Id).ConfigureAwait(false));
    }

    async Task RefreshAsync()
    {
        if (_service is null || _catalog is null || _working || _model?.Busy == true) return;
        var epoch = _epoch;
        Ui_(() => { _working = true; _sourceReadable = false; _message = null; Rebuild(); });
        try
        {
            var latest = await ReadSourceAsync().ConfigureAwait(false);
            await _catalog.LoadAsync(_team.Length == 0 ? null : _team).ConfigureAwait(false);
            Ui_(() =>
            {
                if (epoch != _epoch) return;
                if (_catalog.Overview is null) { _message = _catalog.Message; return; }
                if (_source is not null && !_source.Same(latest)) { _changed = latest; }
                else { _source = latest; _definition = Definition(latest); _sourceReadable = true; if (_name.Length == 0) _name = latest.Name; }
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Ui_(() => _message = e is BackendException { Kind: BackendErrorKind.AuthRequired } ? TeamMessages.SignInAgain : "The template couldn’t be verified. Refresh its access before continuing.");
        }
        Ui_(() => { if (epoch == _epoch) { _working = false; Rebuild(); } });
    }

    // ------------------------------------------------------------------ actions

    TeamWorkflowDestination Destination()
    {
        var organization = _catalog?.Organization;
        if (organization is null || organization.Team.Id != _team) throw TeamWorkflowValue.Invalid;
        if (_definition?.Kind == ProjectTemplateKind.Project)
        {
            var parent = _parent.Length == 0 ? null : Eligible.FirstOrDefault(p => p.Id == _parent && p.Role == TeamProjectRole.Manager);
            if ((_parent.Length > 0 && parent is null) || (_folder.Length > 0 && organization.Folders.All(f => f.Id != _folder))) throw TeamWorkflowValue.Invalid;
            return TeamWorkflowDestination.NewProject(_visibility, _folder.Length == 0 ? null : _folder, parent);
        }
        return TeamWorkflowDestination.Existing(Eligible.FirstOrDefault(p => p.Id == _project) ?? throw TeamWorkflowValue.Invalid);
    }

    async Task<bool> HeadingSupportAsync(TeamWorkflowSource source)
    {
        if (!(Definition(source)?.RequiresHeadingSupport ?? false)) return false;
        if (!await _service!.SupportsHeadingsAsync().ConfigureAwait(false)) throw new BackendException(BackendErrorKind.InvalidRequest, TeamWorkflowRunPlan.HeadingWorkspaceUnavailableMessage);
        return true;
    }

    async Task PrepareAsync()
    {
        if (Disabled || _source is null || _service is null || _catalog is null) return;
        var epoch = _epoch; var seed = _source;
        Ui_(() => { _working = true; _sourceReadable = false; _message = null; Rebuild(); });
        string? message = null; Prepared? prepared = null;
        try
        {
            var latest = await ReadSourceAsync().ConfigureAwait(false);
            await _catalog.LoadAsync(_team).ConfigureAwait(false);
            if (!seed.Same(latest) || _catalog.Organization is not { } organization) { _changed = latest; throw TeamWorkflowValue.Invalid; }
            var headings = await HeadingSupportAsync(latest).ConfigureAwait(false);
            var destination = Destination();
            var plan = new TeamWorkflowRunPlan(latest, _service.Account, _service.Origin, organization.Team, destination, _name, _dated ? DateOnly.FromDateTime(_date) : null, supportsHeadings: headings, hooks: TeamWorkflowRunServices.Hooks);
            var orders = await _service.BaseOrdersAsync(plan).ConfigureAwait(false);
            prepared = new Prepared(plan, TeamWorkflowRunCommand.From(plan, orders, TeamWorkflowRunServices.Hooks));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            message = e is BackendException { Kind: BackendErrorKind.InvalidRequest } be && be.Message == TeamWorkflowRunPlan.HeadingWorkspaceUnavailableMessage ? be.Message
                : "This workflow couldn’t be prepared. Review the source and destination, then try again.";
        }
        Ui_(() =>
        {
            if (epoch != _epoch) return;
            _prepared = prepared; _accepted = false; _message = message; _sourceReadable = prepared is not null || _changed is null && _source is not null;
            _working = false; Rebuild();
        });
    }

    async Task CreateAsync()
    {
        if (_prepared is not { } value || !_accepted || Disabled || _model is null || _service is null || _catalog is null) return;
        var epoch = _epoch;
        Ui_(() => { _working = true; _message = null; Rebuild(); });
        string? message = null; bool sent = false;
        try
        {
            var latest = await ReadSourceAsync().ConfigureAwait(false);
            await _catalog.LoadAsync(value.Plan.Team.Id).ConfigureAwait(false);
            if (_catalog.Organization is not { } organization) throw TeamWorkflowValue.PlanInvalid;
            if (value.Plan.SupportsHeadings && !await HeadingSupportAsync(latest).ConfigureAwait(false)) throw TeamWorkflowValue.PlanInvalid;
            var destination = Destination();
            value.Plan.Verify(latest, organization.Team, destination);
            var orders = await _service.BaseOrdersAsync(value.Plan).ConfigureAwait(false);
            if (!Rec.Same(value.Plan.RequestBody(orders), value.Command.Body)) throw TeamWorkflowValue.PlanInvalid;
            sent = true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            message = "The source, destination or list order changed. Nothing new was sent. Review the latest workflow before creating it.";
        }
        if (sent)
        {
            await _model.SendAsync(value.Command, () => _current() && _prepared == value && epoch == _epoch).ConfigureAwait(false);
            Ui_(() => { if (_model.Receipt is not null) { _prepared = null; _accepted = false; } _message = _model.Message; });
        }
        else Ui_(() => { _prepared = null; _accepted = false; _message = message; });
        Ui_(() => { if (epoch == _epoch) { _working = false; Rebuild(); } });
    }

    async Task RetryAsync()
    {
        if (_model?.Pending is not { } pending) return;
        _askRetry = false;
        var retry = _model.RetryAsync(pending); Ui_(Rebuild);
        await retry.ConfigureAwait(false);
        Ui_(Rebuild);
    }

    async Task StopAsync()
    {
        if (_model?.Pending is not { } pending) return;
        _askStop = false;
        await _model.StopRetryingAsync(pending).ConfigureAwait(false);
        Ui_(Rebuild);
    }

    // ------------------------------------------------------------------ screen

    void Rebuild()
    {
        var body = new List<Control?>();
        if (_message is not null) body.Add(Ui.Note(_message).Res(TextBlock.ForegroundProperty, "Danger"));
        if (_model?.Message is { } error && error != _message) body.Add(Ui.Note(error).Res(TextBlock.ForegroundProperty, "Danger"));
        if (_model?.Success is { } success) body.Add(Ui.Card(Ui.Row(success, "The new work is in the shared workspace after the next sync.", icon: Symbol.CheckmarkCircle)));
        if (_model is not null)
        {
            if (_model.Pending is { } pending) body.AddRange(Recovery(pending));
            else if (_model.RecoveryLoaded && _model.Receipt is null)
            {
                if (_prepared is { } prepared) body.AddRange(Review(prepared));
                else if (_working || _catalog?.Loading == true) body.Add(Ui.Note("Verifying workflow…"));
                else if (HasSource) body.AddRange(Setup());
                else body.Add(Ui.Card(Ui.Row("No saved workflow request", "Confirmed workflows can be found in their destination workspace.", icon: Symbol.CheckmarkCircle)));
            }
        }
        Content = Frame(HasSource ? "Use in shared workspace" : "Saved workflow request", body);
    }

    Control Frame(string title, List<Control?> body)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(24, 20, 24, 8) };
        header.Children.Add(new TextBlock { Text = title, Classes = { "inspectorTitle" }, VerticalAlignment = VerticalAlignment.Center });
        var done = Ui.Action("Done", _close, "quiet"); Grid.SetColumn(done, 1); header.Children.Add(done);
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(24, 0, 24, 24) };
        foreach (var c in body.OfType<Control>()) stack.Children.Add(c);
        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(new ScrollViewer { Content = stack, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        return root;
    }

    List<Control?> Recovery(TeamWorkflowRunCommand pending)
    {
        var list = new List<Control?>
        {
            Ui.Heading("Saved workflow"),
            Ui.Card(Ui.Body(new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    Ui.Text("The original request is saved on this device. Its result has not been confirmed here."),
                    Ui.Note("Retry checks the original request. Stopping retry does not undo work that was already created."),
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
                    {
                        Ui.Action("Retry original request", () => { _askRetry = true; _askStop = false; Rebuild(); }, "primary", _model is { Busy: false }),
                        Ui.Action("Stop retrying", () => { _askStop = true; _askRetry = false; Rebuild(); }, "quiet", _model is { Busy: false }),
                    } },
                },
            })),
        };
        if (_askRetry) list.Add(Ui.Card(Ui.Body(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Ui.Text("Retry the original workflow?", "inspectorTitle"),
                Ui.Note("Confirm the exact saved request with its original destination, dates and task identities. No new workflow will be substituted."),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Ui.Action("Confirm original request", () => _ = RetryAsync(), "primary"), Ui.Action("Cancel", () => { _askRetry = false; Rebuild(); }, "quiet") } },
            },
        })));
        if (_askStop) list.Add(Ui.Card(Ui.Body(new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Ui.Text("Stop retrying this workflow?", "inspectorTitle"),
                Ui.Note("This removes the saved request only on this device. A workflow already created in the shared workspace stays there. Check that workspace before starting another run."),
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Ui.Action("Stop retrying", () => _ = StopAsync(), "danger"), Ui.Action("Cancel", () => { _askStop = false; Rebuild(); }, "quiet") } },
            },
        })));
        return list;
    }

    List<Control?> Setup()
    {
        var list = new List<Control?>();
        if (_changed is not null)
        {
            list.Add(Ui.Card(Ui.Body(new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    Ui.Text("The source definition or access changed. Review the latest definition before creating a workflow."),
                    Ui.Action("Review latest definition", () => { _source = _changed; _definition = Definition(_changed!); _changed = null; _sourceReadable = true; _message = null; Rebuild(); }, "primary"),
                },
            })));
            return list;
        }
        if (!_sourceReadable)
        {
            list.Add(Ui.Card(Ui.Body(new StackPanel { Spacing = 8, Children = { Ui.Text("Refresh to verify the template and destinations."), Ui.Action("Refresh", () => _ = RefreshAsync(), "primary", !_working) } })));
            return list;
        }
        if (_definition is not { } definition || _source is null)
        {
            list.Add(Ui.Card(Ui.Row("Update Taskfold to use this template", "The latest definition uses a format this app can’t safely create. Its contents are preserved.", icon: Symbol.Warning)));
            return list;
        }
        list.Add(Ui.Card(Ui.Row(_source.Name, "Start a fresh workflow in a shared workspace. The reusable template and existing work stay unchanged.", icon: Symbol.Rocket)));
        list.Add(Ui.Heading("Destination"));
        var teams = (_catalog?.Overview?.Teams ?? []).Where(t => !t.Archived && (definition.Kind != ProjectTemplateKind.Project || t.Role != TeamOrganizationRole.Guest)).ToList();
        var rows = new List<Control?>
        {
            Ui.Row("Team", null, Ui.Combo(new[] { ("Choose a team", "") }.Concat(teams.Select(t => (t.Name, t.Id))), _team, id => { _team = id; _project = ""; _folder = ""; _parent = ""; _prepared = null; _ = RefreshAsync(); }, enabled: !Disabled)),
        };
        if (_catalog?.Organization is { } organization && organization.Team.Id == _team)
        {
            if (definition.Kind == ProjectTemplateKind.Project)
            {
                var box = new TextBox { Text = _name, Watermark = "New project name", MaxLength = 100 };
                AutomationProperties.SetName(box, "New project name");
                box.TextChanged += (_, _) => { _name = box.Text ?? ""; };
                rows.Add(Ui.Body(box));
                if (NameIssue is { } issue) rows.Add(Ui.Body(Ui.Note(issue)));
                rows.Add(Ui.Row("Who can access it", _visibility == TeamWorkflowVisibility.Team ? "Team members receive their team permissions. Guests need explicit project access." : "Access starts with you and team managers. Granting access is a separate action.",
                    Ui.Segmented([("Team", "team"), ("Private", "private")], _visibility.Wire(), v => { _visibility = TeamWorkflowVisibilities.Parse(v) ?? TeamWorkflowVisibility.Team; Rebuild(); }, 80)));
                rows.Add(Ui.Row("Folder", null, Ui.Combo(new[] { ("No folder", "") }.Concat(organization.Folders.Select(f => (f.Name, f.Id))), _folder, id => _folder = id)));
                rows.Add(Ui.Row("Inside project", null, Ui.Combo(new[] { ("Top level", "") }.Concat(Eligible.Where(p => p.Role == TeamProjectRole.Manager).Select(p => (p.Name ?? "Available project", p.Id))), _parent, id => _parent = id)));
            }
            else
            {
                rows.Add(Ui.Row("Project", Eligible.Any() ? null : "No active projects are currently available for editing.", Ui.Combo(new[] { ("Choose a project", "") }.Concat(Eligible.Select(p => (p.Name ?? "Available project", p.Id))), _project, id => { _project = id; Rebuild(); })));
            }
            var date = new CalendarDatePicker { SelectedDate = _date, IsEnabled = _dated, MinWidth = 180 };
            AutomationProperties.SetName(date, "Start date");
            date.SelectedDateChanged += (_, _) => { if (date.SelectedDate is { } d) _date = d; };
            rows.Add(Ui.Row("Schedule from a start date", _dated ? "Planned days and deadlines keep their spacing from this date. Undated tasks stay undated." : "New tasks start without planned days or deadlines.", Ui.Switch(_dated, on => { _dated = on; Rebuild(); })));
            if (_dated) rows.Add(Ui.Row("Start date", null, date));
        }
        list.Add(Ui.Card(rows.ToArray()));
        var blocked = definition.RequiresHeadingSupport && !HeadingsAvailable;
        if (blocked) list.Add(Ui.Note(TeamWorkflowRunPlan.HeadingClientUnavailableMessage));
        var ready = _catalog?.Organization?.Team.Id == _team && NameIssue is null && (definition.Kind == ProjectTemplateKind.Project || _project.Length > 0) && !blocked;
        list.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0), Children = { Ui.Action("Review workflow", () => _ = PrepareAsync(), "primary", ready && !Disabled) } });
        if (_catalog?.Message is { } catalogMessage) list.Add(Ui.Note(catalogMessage));
        list.Add(Ui.Heading("Template contents"));
        list.Add(Ui.Card(Ui.Body(Ui.Text(ProjectTemplateEditing.ReviewText(_source.Document, TeamWorkflowRunServices.Hooks), "secondary"))));
        return list;
    }

    /// <summary>This app can author heading rows in shared work (the Windows task editor does).</summary>
    static bool HeadingsAvailable => true;

    List<Control?> Review(Prepared value)
    {
        var plan = value.Plan;
        var audience = plan.Destination.IsNew
            ? plan.Destination.Visibility == TeamWorkflowVisibility.Team ? "Audience: team members; guests need explicit access" : "Audience: you and team managers initially"
            : plan.Destination.Project!.Visibility == TeamWorkflowVisibility.Team ? "Audience: people with access to this team project" : "Audience: people granted access and team managers";
        var lines = new List<string> { audience };
        if (plan.Destination.Parent is { } parent) lines.Add("Inside " + (parent.Name ?? "selected parent"));
        if (plan.Destination.Folder is { } folder && _catalog?.Organization?.Folders.FirstOrDefault(f => f.Id == folder)?.Name is { } folderName) lines.Add("Folder: " + folderName);
        lines.Add(plan.ContentsSummary);
        var list = new List<Control?>
        {
            Ui.Heading("Create in this workspace"),
            Ui.Card(Ui.Row(plan.Team.Name, string.Join("\n", lines), icon: Symbol.People), Ui.Body(Ui.Note("New tasks are unassigned and incomplete. Discussions, files and completion history are excluded. Existing tasks and list order are preserved."))),
            Ui.Heading("What will be created"),
            Ui.Card(Ui.Body(Contents(plan))),
        };
        var box = new CheckBox { Content = "I reviewed these contents and who can access them", IsChecked = _accepted };
        box.IsCheckedChanged += (_, _) => { _accepted = box.IsChecked == true; Rebuild(); };
        list.Add(Ui.Card(Ui.Body(box)));
        list.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 8, 0, 0),
            Children = { Ui.Action("Create workflow", () => _ = CreateAsync(), "primary", _accepted && !Disabled), Ui.Action("Back to destination", () => { _prepared = null; _accepted = false; Rebuild(); }, "quiet", !Disabled) },
        });
        list.Add(Ui.Note("Create sends this complete workflow together. A lost reply keeps the original request for a safe retry."));
        return list;
    }

    /// <summary>The new projects, sections, tasks and checklist items in reading order.</summary>
    static Control Contents(TeamWorkflowRunPlan plan)
    {
        var stack = new StackPanel { Spacing = 4 };
        void Line(string text, int depth, bool strong, string? note = null)
        {
            var row = new StackPanel { Spacing = 0, Margin = new Thickness(Math.Min(depth, 8) * 14, 0, 0, 0) };
            row.Children.Add(new TextBlock { Text = text, FontSize = 14, FontWeight = strong ? Avalonia.Media.FontWeight.SemiBold : Avalonia.Media.FontWeight.Normal, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
            if (note is { Length: > 0 }) row.Children.Add(Ui.Note(note));
            stack.Children.Add(row);
        }
        foreach (var p in plan.Projects) Line("Project: " + p.StrOr("name"), 0, true);
        foreach (var s in plan.Sections) Line("Section: " + s.StrOr("name"), 0, true);
        void Add(JsonObject row, int depth)
        {
            var heading = ProjectTemplate.KindOf(row) == "heading";
            var details = new List<string>();
            if (heading) details.Add("Heading, stays open");
            else
            {
                details.Add(PriorityLabel.Long(int.TryParse(row["priority"]?.ToString(), out var level) ? level : 4));
                if (row.Str("due_date") is { Length: > 0 } due) details.Add("Planned " + due);
                if (row.Str("deadline_date") is { Length: > 0 } dl) details.Add("Deadline " + dl);
                if (row.Arr("labels") is { Count: > 0 } labels) details.Add("Labels: " + string.Join(", ", labels.Select(l => l?.ToString())));
            }
            Line(row.StrOr("title"), depth, depth == 0, string.Join(" · ", details));
            foreach (var child in (row.Arr("subtasks") ?? []).OfType<JsonObject>()) Add(child, depth + 1);
        }
        foreach (var t in plan.Tasks) Add(t, 0);
        return stack;
    }
}
