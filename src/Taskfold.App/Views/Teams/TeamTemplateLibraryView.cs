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

/// <summary>The seam previews and self tests use to swap the hosted library, the saved-request vault and the person's private templates.</summary>
public static class TeamTemplateServices
{
    public static ITeamTemplateService? Override;
    public static TeamCommandVault? VaultOverride;
    /// <summary>The person's private templates (rows of <c>project_templates</c>); defaults to the app's library.</summary>
    public static Func<IReadOnlyList<JsonObject>>? PrivateTemplatesOverride;
    /// <summary>Saves a private copy; defaults to the app's template service. True when the write was accepted.</summary>
    public static Func<string, ProjectTemplate, Task<bool>>? SavePrivateOverride;
    static TeamCommandVault? _vault;

    public static ITeamTemplateService Current => Override ?? new TeamTemplateClient(CloudServices.Backend ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks."), TemplateService.Hooks);

    public static TeamCommandVault Vault => VaultOverride ?? (_vault ??= new TeamCommandVault(PlatformServices.CreateSecretVault(AppHost.Current.Paths), TeamTemplateCommand.StoragePrefix, TeamTemplateCommand.MaximumStoredBytes));

    public static IReadOnlyList<JsonObject> PrivateTemplates() => PrivateTemplatesOverride?.Invoke() ?? TemplateService.Library;

    public static Task<bool> SavePrivateAsync(string name, ProjectTemplate template) => SavePrivateOverride?.Invoke(name, template) ?? TemplateService.SaveAsync(name, template);

    public static ProjectTemplateHooks Hooks => TemplateService.Hooks;
}

/// <summary>
/// "Team templates": the shared library of one team (the Mac's <c>TeamTemplateLibraryView</c>). Everyone on the team reads it; owners and admins
/// publish, replace and remove. A lost reply keeps the saved request for a safe retry. Use in a shared workflow, or keep a private copy.
/// </summary>
public sealed class TeamTemplateLibraryView : UserControl
{
    enum Mode { List, Detail, Publish, Replace, Copy }

    /// <summary>The entry point (team detail, Team templates): <paramref name="teamId"/> is the team, <paramref name="close"/> closes the dialog.</summary>
    public static Control Build(string teamId, Action close) => new TeamTemplateLibraryView(teamId, close, null);

    readonly string _team;
    readonly Action _close;
    readonly ITeamTemplateService? _service;
    readonly TeamTemplateBrowser? _browser;
    readonly TeamTemplateCommandModel? _model;
    readonly Func<bool> _current;
    Mode _mode = Mode.List;
    string? _selected;
    string? _message, _success;
    string _name = "";
    string? _privateChoice;
    bool _loaded, _busy;
    long _epoch;

    /// <summary>True while a load or request is running (self tests wait for it).</summary>
    public bool Working => _busy || !_loaded || _browser?.Loading == true || _model?.Busy == true;

    internal TeamTemplateLibraryView(string team, Action close, Func<bool>? current)
    {
        _team = team; _close = close; _current = current ?? (() => true);
        if (TeamFeatureFlags.Current.TeamsEnabled)
        {
            try
            {
                _service = TeamTemplateServices.Current;
                _browser = new TeamTemplateBrowser(_service, team, _current);
                _model = new TeamTemplateCommandModel(_service, TeamTemplateServices.Vault, _current, TeamTemplateServices.Hooks);
            }
            catch (Exception e) when (e is BackendException or InvalidOperationException) { _browser = null; _model = null; _message = e is BackendException { Kind: BackendErrorKind.AuthRequired } ? TeamTemplateValue.SignInMessage : TeamMessages.Unavailable; _loaded = true; }
        }
        else { _message = TeamMessages.Unavailable; _loaded = true; }
        Rebuild();
        if (_browser is not null) _ = StartAsync();
        DetachedFromVisualTree += (_, _) => { _epoch++; _browser?.Invalidate(); _model?.Close(); };
    }

    void Ui_(Action a) { if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a); }

    async Task StartAsync()
    {
        await _model!.LoadAsync().ConfigureAwait(false);
        await RefreshAsync(null).ConfigureAwait(false);
    }

    async Task RefreshAsync(string? template)
    {
        var epoch = _epoch;
        Ui_(() => { _busy = true; Rebuild(); });
        await _browser!.RefreshAsync(template).ConfigureAwait(false);
        Ui_(() =>
        {
            if (epoch != _epoch) return;
            _busy = false; _loaded = true;
            if (template is not null && _browser.Detail is null && _browser.Message is null) _message = "This template is no longer in the library.";
            Rebuild();
        });
    }

    TeamTemplateMetadata? Selected => _selected is null ? null : _browser?.Items.FirstOrDefault(i => i.Id == _selected) ?? _browser?.Detail?.Metadata;
    bool CanManage => _browser?.Scope?.CanManage == true;

    // ------------------------------------------------------------------ actions

    sealed record Confirm(TeamTemplateCommand Command, string Title, string Message, bool Danger);
    Confirm? _confirm;
    bool _askStop;

    /// <summary>Shows what is about to be sent and waits for the person to confirm it on the page.</summary>
    void Ask(TeamTemplateCommand command, string title, string message, bool danger = false)
    {
        if (_model is null || _model.Busy) return;
        _confirm = new Confirm(command, title, message, danger); _message = null; _success = null; Rebuild();
    }

    async Task SendAsync(TeamTemplateCommand command)
    {
        if (_model is null || _model.Busy) return;
        _confirm = null;
        var send = _model.SendAsync(command, () => CanManage && _current());
        Ui_(Rebuild);
        await send.ConfigureAwait(false);
        await ReceivedAsync().ConfigureAwait(false);
    }

    async Task RetryAsync()
    {
        if (_model?.Pending is not { } pending) return;
        var retry = _model.RetryAsync(pending); Ui_(Rebuild);
        await retry.ConfigureAwait(false);
        await ReceivedAsync().ConfigureAwait(false);
    }

    async Task StopRetryingAsync()
    {
        if (_model?.Pending is not { } pending) return;
        _askStop = false;
        await _model.StopRetryingAsync(pending).ConfigureAwait(false);
        Ui_(Rebuild);
    }

    async Task ReceivedAsync()
    {
        var confirmed = _model!.Receipt is not null;
        Ui_(() => { _message = _model.Message; _success = _model.Success; if (confirmed) { _mode = Mode.List; _selected = null; _name = ""; } Rebuild(); });
        if (confirmed) await RefreshAsync(null).ConfigureAwait(false);
    }

    void Publish(JsonObject row)
    {
        try
        {
            var command = TeamTemplateCommand.Create(_service!.Account, _service.Origin, TeamTemplateAction.Publish, _team, Rec.NewId(), name: Name(row), document: row.Obj("document"), supportsHeadings: true, hooks: TeamTemplateServices.Hooks);
            Ask(command, "Publish to team","Everyone on the team can read this template. Its tasks, notes and dates become visible to them.");
        }
        catch (Exception e) when (e is BackendException or FeatureFailure) { _message = TeamTemplateCommand.InvalidMessage; Rebuild(); }
    }

    void Replace(JsonObject row, TeamTemplateMetadata current)
    {
        try
        {
            var command = TeamTemplateCommand.Create(_service!.Account, _service.Origin, TeamTemplateAction.Replace, _team, current.Id, revision: current.Revision, name: Name(row), document: row.Obj("document"), supportsHeadings: true, hooks: TeamTemplateServices.Hooks);
            Ask(command, "Replace template","The team’s copy is replaced from revision " + current.Revision.ToString("0", CultureInfo.InvariantCulture) + ". If someone changed it since, this is refused and nothing is lost.");
        }
        catch (Exception e) when (e is BackendException or FeatureFailure) { _message = TeamTemplateCommand.InvalidMessage; Rebuild(); }
    }

    string Name(JsonObject row) => string.IsNullOrWhiteSpace(_name) ? row.StrOr("name") : _name.Trim();

    void Remove(TeamTemplateMetadata current)
    {
        try
        {
            var command = TeamTemplateCommand.Create(_service!.Account, _service.Origin, TeamTemplateAction.Delete, _team, current.Id, revision: current.Revision);
            Ask(command, "Remove from library","The template is removed for everyone on the team. Work already created from it stays.", danger: true);
        }
        catch (BackendException) { _message = TeamTemplateCommand.InvalidMessage; Rebuild(); }
    }

    async Task KeepCopyAsync(TeamTemplateDetail detail)
    {
        if (_service is null || _busy) return;
        _busy = true; _message = null; _success = null; Rebuild();
        try
        {
            var review = new TeamTemplateTransferReview(detail, _service.Account, hooks: TeamTemplateServices.Hooks);
            var latest = await _service.DetailAsync(_team, detail.Metadata.Id).ConfigureAwait(true);
            review.Verify(latest, _service.Account);
            var copy = review.PrivateCopy(string.IsNullOrWhiteSpace(_name) ? detail.Metadata.Name : _name);
            var ok = await TeamTemplateServices.SavePrivateAsync(copy.StrOr("name"), detail.Supported!).ConfigureAwait(true);
            _success = ok ? "Saved to your private templates" : null; _message = ok ? null : "The copy couldn’t be saved. Try again.";
            if (ok) { _mode = Mode.Detail; _name = ""; }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _message = e is BackendException { Kind: BackendErrorKind.AuthRequired } ? TeamTemplateValue.SignInMessage : "This template changed. Open it again to review it before copying.";
        }
        _busy = false; Rebuild();
    }

    void UseInWorkflow(TeamTemplateDetail detail)
    {
        var source = TeamWorkflowSource.FromShared(detail);
        Control? view = null;
        view = TeamWorkflowRunView.BuildFor(_team, source, () => { if (view is not null) Shell.CloseDialog(view); });
        _ = Shell.ShowDialogAsync(view, "Use shared workflow", 640, 760);
    }

    // ------------------------------------------------------------------ screen

    void Rebuild()
    {
        var body = new List<Control?>();
        if (_message is not null) body.Add(Ui.Note(_message).Res(Avalonia.Controls.TextBlock.ForegroundProperty, "Danger"));
        if (_success is not null) body.Add(Ui.Note(_success));
        if (_browser is null) { body.Add(Ui.Note(_message ?? TeamMessages.Unavailable)); }
        else if (_browser.Unavailable) body.Add(Ui.Note(TeamMessages.Unavailable));
        else
        {
            if (_confirm is { } ask) body.Add(ConfirmCard(ask));
            if (_model?.Pending is { } pending) body.Add(Saved(pending));
            switch (_mode)
            {
                case Mode.Detail when _browser.Detail is { } detail: body.AddRange(DetailBody(detail)); break;
                case Mode.Publish: body.AddRange(PickBody("Publish a template", "Choose one of your private templates. It is copied to the team library; your private template is unchanged.", "Publish to team", null)); break;
                case Mode.Replace when _browser.Detail is { } d: body.AddRange(PickBody("Replace this template", "Choose one of your private templates to replace the team’s copy.", "Replace template", d.Metadata)); break;
                case Mode.Copy when _browser.Detail is { } c: body.AddRange(CopyBody(c)); break;
                default: body.AddRange(ListBody()); break;
            }
        }
        var title = _mode == Mode.List || _browser is null ? "Team templates" : _mode switch { Mode.Publish => "Publish a template", Mode.Replace => "Replace template", Mode.Copy => "Save a private copy", _ => _browser.Detail?.Metadata.Name ?? "Template" };
        Content = Frame(title, body);
    }

    Control Frame(string title, List<Control?> body)
    {
        var back = _mode != Mode.List && _browser is not null;
        var heading = new TextBlock { Text = title, Classes = { "inspectorTitle" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        var left = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (back) left.Children.Add(Ui.Action("Back", () => { _mode = Mode.List; _selected = null; _name = ""; _message = null; _success = null; _ = RefreshAsync(null); }, "quiet", icon: Symbol.ChevronLeft));
        left.Children.Add(heading);
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (_browser is not null && _mode == Mode.List) right.Children.Add(Ui.Action("Refresh", () => _ = RefreshAsync(null), "quiet", !_busy, Symbol.ArrowClockwise));
        right.Children.Add(Ui.Action("Done", _close, "quiet"));
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(24, 20, 24, 8) };
        header.Children.Add(left); Grid.SetColumn(right, 1); header.Children.Add(right);
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(24, 0, 24, 24) };
        foreach (var c in body.OfType<Control>()) stack.Children.Add(c);
        var root = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        root.Children.Add(new ScrollViewer { Content = stack, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        return root;
    }

    Control ConfirmCard(Confirm ask) => Ui.Card(Ui.Body(new StackPanel
    {
        Spacing = 8,
        Children =
        {
            Ui.Text(ask.Title, "inspectorTitle"),
            Ui.Note(ask.Message),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Ui.Action("Confirm", () => _ = SendAsync(ask.Command), ask.Danger ? "danger" : "primary"), Ui.Action("Cancel", () => { _confirm = null; Rebuild(); }, "quiet") } },
        },
    }));

    Control Saved(TeamTemplateCommand pending)
    {
        var what = pending.Action switch { TeamTemplateAction.Publish => "publishing a template", TeamTemplateAction.Replace => "replacing a template", _ => "removing a template" };
        var retry = Ui.Action("Retry", () => _ = RetryAsync(), "primary", _model is { Busy: false });
        var stop = Ui.Action("Stop retrying", () => { _askStop = true; Rebuild(); }, "quiet", _model is { Busy: false });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { retry, stop } };
        var panel = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                Ui.Text("A saved request is waiting", "inspectorTitle"),
                Ui.Note("Your request for " + what + " was saved on this device before it was sent. Retry sends it again unchanged; the library never applies it twice."),
                buttons,
            },
        };
        if (_askStop)
        {
            panel.Children.Add(Ui.Note("This removes the saved request only on this device. It does not undo a change the library may already have accepted."));
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { Ui.Action("Remove saved request", () => _ = StopRetryingAsync(), "danger"), Ui.Action("Keep it", () => { _askStop = false; Rebuild(); }, "quiet") } });
        }
        return Ui.Card(Ui.Body(panel));
    }

    List<Control?> ListBody()
    {
        var list = new List<Control?>();
        if (_browser!.Loading && _browser.Items.Count == 0) { list.Add(Ui.Note("Loading the library…")); return list; }
        if (_browser.Scope is null) { list.Add(Ui.Note(_browser.Message ?? "Open the library again to read it.")); return list; }
        var team = _browser.Organization?.Team.Name;
        list.Add(Ui.Note((team is null ? "Templates" : "Templates for " + team) + " are shared with everyone on the team. " + (CanManage ? "You can publish, replace and remove them." : "Only owners and admins can change them.")));
        if (_browser.Scope.Archived) list.Add(Ui.Note("This team is archived. Its library is read-only."));
        if (_browser.Items.Count == 0) list.Add(Ui.Card(Ui.Row("No team templates yet", CanManage ? "Publish one of your private templates to start the library." : "An owner or admin can publish one.", icon: Symbol.DocumentCopy)));
        else list.Add(Ui.Card(_browser.Items.Select(i => Ui.LinkRow(i.Name, () => { _selected = i.Id; _mode = Mode.Detail; _message = null; _success = null; _ = RefreshAsync(i.Id); }, "Revision " + i.Revision.ToString("0", CultureInfo.InvariantCulture) + " · updated " + i.Updated.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture), Symbol.DocumentCopy)).ToArray<Control?>()));
        if (CanManage) list.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0), Children = { Ui.Action("Publish a template", () => { _mode = Mode.Publish; _name = ""; _privateChoice = null; _message = null; _success = null; Rebuild(); }, "primary", _model is { Pending: null }, Symbol.Add) } });
        return list;
    }

    List<Control?> DetailBody(TeamTemplateDetail detail)
    {
        var list = new List<Control?>();
        var meta = detail.Metadata;
        list.Add(Ui.Note("Revision " + meta.Revision.ToString("0", CultureInfo.InvariantCulture) + " · created " + meta.Created.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture) + " · updated " + meta.Updated.ToLocalTime().ToString("d MMM yyyy", CultureInfo.CurrentCulture)));
        if (detail.Supported is null)
        {
            list.Add(Ui.Card(Ui.Row("This template needs a newer Taskfold", "It was made with a format this version can’t read, so it can’t be previewed or used here. It is shown as it is stored and stays unchanged.", icon: Symbol.Warning)));
        }
        else
        {
            list.Add(Ui.Heading("What it creates"));
            list.Add(Ui.Card(Ui.Body(Ui.Text(TemplateService.Review(detail.Document), "secondary"))));
            list.Add(Ui.Heading("Use it"));
            list.Add(Ui.Card(
                Ui.LinkRow("Use in a shared workflow", () => UseInWorkflow(detail), "Create shared work from this template.", Symbol.Rocket, enabled: !detail.Scope.Archived),
                Ui.LinkRow("Save a private copy", () => { _mode = Mode.Copy; _name = meta.Name; _message = null; _success = null; Rebuild(); }, "Keep your own editable copy in your templates.", Symbol.Save)));
        }
        if (CanManage)
        {
            var free = _model is { Pending: null, Busy: false };
            list.Add(Ui.Heading("Manage"));
            list.Add(Ui.Card(
                Ui.LinkRow("Replace with a private template", () => { _mode = Mode.Replace; _name = meta.Name; _privateChoice = null; _message = null; _success = null; Rebuild(); }, "Publishes a new revision. Refused if someone changed this one first.", Symbol.ArrowSync, enabled: free),
                Ui.LinkRow("Remove from library", () => Remove(meta), "Removes it for everyone on the team.", Symbol.Delete, enabled: free, danger: true)));
        }
        return list;
    }

    List<Control?> CopyBody(TeamTemplateDetail detail)
    {
        var box = new TextBox { Text = _name, Watermark = "Template name", MaxLength = 160 };
        AutomationProperties.SetName(box, "Name of your private copy");
        box.TextChanged += (_, _) => _name = box.Text ?? "";
        var save = Ui.Action("Save copy", () => _ = KeepCopyAsync(detail), "primary", !_busy);
        return
        [
            Ui.Note("A private copy is yours alone. It has a new identity and carries nothing from the team’s library."),
            Ui.Card(Ui.Body(box)),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { save } },
        ];
    }

    List<Control?> PickBody(string heading, string note, string confirm, TeamTemplateMetadata? replacing)
    {
        var rows = TeamTemplateServices.PrivateTemplates().Where(r => TeamTemplateValue.Supported(r.Obj("document"), TeamTemplateServices.Hooks) is not null).ToList();
        var list = new List<Control?> { Ui.Note(note) };
        if (rows.Count == 0)
        {
            list.Add(Ui.Card(Ui.Row("No private templates yet", "Save a project, section or task as a template first, then publish it here.", icon: Symbol.DocumentCopy)));
            return list;
        }
        var choice = rows.FirstOrDefault(r => r.Id() == _privateChoice) ?? rows[0];
        _privateChoice = choice.Id();
        var combo = Ui.Combo(rows.Select(r => (r.StrOr("name"), r.Id())), _privateChoice, id => { _privateChoice = id; if (string.IsNullOrWhiteSpace(_name) || rows.Any(r => r.StrOr("name") == _name)) _name = rows.First(r => r.Id() == id).StrOr("name"); Rebuild(); });
        if (string.IsNullOrWhiteSpace(_name)) _name = choice.StrOr("name");
        var box = new TextBox { Text = _name, Watermark = "Name in the library", MaxLength = 160 };
        AutomationProperties.SetName(box, "Name in the library");
        box.TextChanged += (_, _) => _name = box.Text ?? "";
        list.Add(Ui.Card(Ui.Row("Private template", null, combo), Ui.Body(box)));
        list.Add(Ui.Note(TemplateService.Summary(choice)));
        var go = Ui.Action(confirm, () => { if (replacing is null) Publish(choice); else Replace(choice, replacing); }, "primary", _model is { Pending: null, Busy: false });
        list.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { go } });
        return list;
    }
}
