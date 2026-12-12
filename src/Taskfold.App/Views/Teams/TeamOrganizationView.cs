using System;
using System.Collections.Generic;
using System.Globalization;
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

/// <summary>The seam previews and self tests use to swap the hosted organization service and the saved-request vault.</summary>
public static class TeamOrganizationServices
{
    public static ITeamOrganizationService? Override;
    public static TeamCommandVault? VaultOverride;
    static TeamCommandVault? _vault;

    public static ITeamOrganizationService Current => Override ?? new TeamOrganizationClient(CloudServices.Backend ?? throw new BackendException(BackendErrorKind.AuthRequired, "Sign in to sync your tasks."));
    public static TeamCommandVault Vault => VaultOverride ?? (_vault ??= new TeamCommandVault(PlatformServices.CreateSecretVault(AppHost.Current.Paths), "team-command-v1."));

    /// <summary>Settings shows "Your teams" only for a signed-in cloud account while the app switch is on (the Mac's <c>TeamOrganizationAvailability</c>).</summary>
    public static bool Available => TeamFeatureFlags.Current.TeamsEnabled && (CloudServices.IsFake || (AppHost.Current?.Mode == AccountMode.Cloud && CloudServices.Available));
}

/// <summary>
/// "Your teams" (the Mac's <c>TeamOrganizationView</c>): the teams you belong to, invitations, and one team's folders, members, invitations
/// and ownership, with the administration the person's role allows. When the service has teams switched off the screen says
/// "Teams aren't available for this account yet." instead of showing an error.
/// </summary>
public sealed class TeamOrganizationView : UserControl
{
    sealed class Edit
    {
        public TeamOrganizationAction Action; public string Team = ""; public double? Revision; public string? Folder; public string Name = "";
        public string State = "active"; public string Target = ""; public string? User, VerifiedEmail, Invitation, Transfer;
        public TeamOrganizationRole Role = TeamOrganizationRole.Member; public IReadOnlyList<TeamOrganizationRole> Roles = [TeamOrganizationRole.Member, TeamOrganizationRole.Guest];
        public string Email = "", Confirmation = "", Error = "";
    }

    /// <summary>The entry point (Settings, Teams, Your teams): <paramref name="close"/> closes the dialog.</summary>
    public static Control Build(Action close) => new TeamOrganizationView(null, close);

    readonly Action _close;
    readonly string? _initialTeam;
    string? _team;
    ITeamOrganizationService? _service;
    TeamOrganizationBrowser? _browser;
    TeamOrganizationCommandModel? _model;
    Edit? _edit;
    TeamOrganizationCommand? _clearing;
    string? _failure;
    bool _loaded, _busy;
    long _epoch;

    public bool Working => _busy || !_loaded;
    public string? Team => _team;

    internal TeamOrganizationView(string? team, Action close)
    {
        _initialTeam = _team = team; _close = close;
        if (TeamFeatureFlags.Current.TeamsEnabled)
        {
            try
            {
                _service = TeamOrganizationServices.Current;
                _browser = new TeamOrganizationBrowser(_service, () => true);
                _model = new TeamOrganizationCommandModel(_service, TeamOrganizationServices.Vault);
            }
            catch (Exception e) when (e is BackendException or InvalidOperationException)
            { _failure = e is BackendException { Kind: BackendErrorKind.AuthRequired } ? TeamMessages.SignInAgain : "Open your synced account to view its teams."; _loaded = true; }
        }
        else { _failure = TeamMessages.Unavailable; _loaded = true; }
        Rebuild();
        if (_browser is not null) _ = StartAsync();
        DetachedFromVisualTree += (_, _) => { _epoch++; _browser?.Invalidate(); _model?.Close(); };
    }

    static void OnUi(Action a) { if (Dispatcher.UIThread.CheckAccess()) a(); else Dispatcher.UIThread.Post(a); }

    async Task StartAsync()
    {
        await _model!.LoadAsync().ConfigureAwait(false);
        await RefreshAsync().ConfigureAwait(false);
    }

    async Task RefreshAsync()
    {
        var epoch = _epoch;
        OnUi(() => { _busy = true; Rebuild(); });
        await _browser!.RefreshAsync(_team).ConfigureAwait(false);
        OnUi(() => { if (epoch != _epoch) return; _busy = false; _loaded = true; Rebuild(); });
    }

    void Open(string? team) { _team = team; _edit = null; _ = RefreshAsync(); }

    // ------------------------------------------------------------------ commands

    TeamOrganizationAdministration? Policy => _browser?.Detail is { } d ? new TeamOrganizationAdministration(d, _browser.SetupEnabled) : null;
    bool CanBegin => _model is { Current: true, Busy: false, Pending: null } && !_busy;

    void Begin(TeamOrganizationAction action, TeamOrganizationDetail.Folder? folder = null, TeamOrganizationDetail.Member? member = null, TeamOrganizationDetail.Invitation? invitation = null)
    {
        if (!CanBegin || _model is null) return;
        if (action == TeamOrganizationAction.Create)
        {
            if (_browser?.Overview?.Enabled != true) return;
            _edit = new Edit { Action = action, Team = Rec.NewId() };
        }
        else if (_browser?.Detail is { } d && Policy is { } policy)
        {
            if (!policy.Allows(action, member, invitation) || (action.NeedsFolder() && !d.Folders.Any(f => f.Id == folder?.Id))) return;
            var label = folder?.Name ?? (member is null ? null : member.Title(d.Account)) ?? invitation?.Email ?? d.Team.Name;
            _edit = new Edit
            {
                Action = action, Team = d.Team.Id, Revision = d.Team.Revision, Folder = folder?.Id, Name = action is TeamOrganizationAction.FolderCreate or TeamOrganizationAction.Invite ? "" : label,
                State = d.Team.Archived ? "archived" : "active", Target = label, User = member?.Id, VerifiedEmail = member?.VerifiedEmail, Invitation = invitation?.Id, Transfer = d.PendingTransfer?.Id,
                Roles = policy.AssignableRoles, Role = member?.Role ?? invitation?.Role ?? TeamOrganizationRole.Member,
            };
        }
        else return;
        Rebuild();
    }

    void BeginInvitation(TeamOrganizationAction action, TeamOrganizationInvitation offer)
    {
        if (!CanBegin || _browser?.Overview is not { } overview || offer.Expires <= DateTimeOffset.UtcNow || !overview.Invitations.Contains(offer)) return;
        if (action == TeamOrganizationAction.AcceptInvitation && !overview.CanAccept(offer, DateTimeOffset.UtcNow)) return;
        _edit = new Edit { Action = action, Team = offer.Team, Revision = offer.Revision, Name = offer.Name, Invitation = offer.Id, Target = offer.Name, Role = offer.Role };
        Rebuild();
    }

    static bool ValidInput(Edit e)
        => (!e.Action.NeedsName() || TeamOrganizationValue.ValidName(e.Name.Trim()))
           && (e.Action != TeamOrganizationAction.Invite || TeamOrganizationValue.ValidEmail(e.Email.Trim().ToLowerInvariant()))
           && (!e.Action.NeedsRole() || e.Roles.Contains(e.Role)) && (e.Action != TeamOrganizationAction.Delete || e.Confirmation == e.Target);

    async Task SubmitAsync()
    {
        var e = _edit;
        if (e is null || _model is null || !ValidInput(e)) return;
        TeamOrganizationCommand command;
        try
        {
            command = TeamOrganizationCommand.Create(_model.Account, _model.Origin, e.Action, e.Team, e.Revision, e.Action.NeedsName() ? e.Name : null, e.Folder,
                e.Action == TeamOrganizationAction.Invite ? e.Email : null, e.Action.NeedsRole() ? e.Role : null, e.Action.NeedsUser() ? e.User : null,
                e.Action.NeedsInvitation() ? e.Invitation : null, e.Action == TeamOrganizationAction.TransferAccept ? e.Transfer : null, e.State);
        }
        catch (BackendException) { e.Error = "Choose a name between 1 and 100 characters, without line breaks."; Rebuild(); return; }
        _busy = true; Rebuild();
        await _model.SendAsync(command).ConfigureAwait(false);
        var leaves = _initialTeam is null && _team is not null && _model.AppliedAction is TeamOrganizationAction.Leave or TeamOrganizationAction.Delete;
        OnUi(() =>
        {
            _busy = false;
            if (_model.Pending is not null || _model.Success is not null) _edit = null; else e.Error = _model.Message ?? "The change couldn’t be saved. Try again.";
            if (_model.Receipt is not null) { if (leaves) _team = null; _ = RefreshAsync(); } else Rebuild();
        });
    }

    async Task RetryAsync() { _busy = true; Rebuild(); await _model!.RetryAsync().ConfigureAwait(false); OnUi(() => { _busy = false; if (_model.Receipt is not null) _ = RefreshAsync(); else Rebuild(); }); }
    async Task ClearAsync(TeamOrganizationCommand reviewed) { _clearing = null; await _model!.ClearReviewedRequestAsync(reviewed).ConfigureAwait(false); OnUi(Rebuild); }

    // ------------------------------------------------------------------ view

    static string Date(DateTimeOffset d) => d.LocalDateTime.ToString("d MMM yyyy", CultureInfo.CurrentCulture);

    void Rebuild()
    {
        var page = new StackPanel { Spacing = 10, Margin = new Thickness(28, 20, 28, 24) };
        var header = new DockPanel();
        if (_team is not null && _initialTeam is null) { var back = Ui.Action("Back", () => Open(null), "quiet", !_busy, Symbol.ArrowLeft); DockPanel.SetDock(back, Dock.Left); header.Children.Add(back); }
        var title = _browser?.Detail?.Team.Name ?? (_team is null ? "Your teams" : "Team");
        var done = Ui.Action("Done", _close, "quiet"); DockPanel.SetDock(done, Dock.Right);
        var refresh = Ui.Action("Refresh", () => { if (_browser is not null) _ = RefreshAsync(); }, "quiet", _browser is not null && !_busy, Symbol.ArrowClockwise); DockPanel.SetDock(refresh, Dock.Right);
        header.Children.Add(done); header.Children.Add(refresh);
        header.Children.Add(new TextBlock { Text = title, Classes = { "inspectorTitle" }, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) });
        page.Children.Add(header);

        if (_edit is { } edit) { page.Children.Add(EditForm(edit)); Content = new ScrollViewer { Content = page, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }; return; }

        Status(page);
        if (_failure is not null) page.Children.Add(Unavailable(_failure, false));
        else if (_busy || !_loaded) page.Children.Add(Ui.Text(_team is null ? "Refreshing teams…" : "Refreshing team…", "secondary"));
        else if (_browser?.Message is { } message) page.Children.Add(Unavailable(message, !_browser.Unavailable));
        else if (_browser?.Detail is { } detail) Detail(page, detail);
        else if (_browser?.Overview is { } overview) Overview(page, overview);
        else page.Children.Add(Unavailable("Refresh to view your teams.", true));
        Content = new ScrollViewer { Content = page, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    Control Unavailable(string text, bool retry)
    {
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(0, 24), HorizontalAlignment = HorizontalAlignment.Center };
        stack.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = Symbol.People, FontSize = 32, HorizontalAlignment = HorizontalAlignment.Center }.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "TextSecondary"));
        stack.Children.Add(Ui.Text("Your teams", "sectionHeader"));
        stack.Children.Add(new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap, TextAlignment = Avalonia.Media.TextAlignment.Center }.Res(TextBlock.ForegroundProperty, "TextSecondary"));
        if (retry) stack.Children.Add(Ui.Action("Try again", () => _ = RefreshAsync(), "quiet"));
        return stack;
    }

    void Status(StackPanel page)
    {
        if (_model is not { Current: true } model) return;
        if (model.Pending is { } pending)
        {
            var rows = new List<Control?>
            {
                Ui.Body(Ui.Text(pending.Action.Title(), "sectionHeader")),
            };
            if (pending.Name is { } n) rows.Add(Ui.Body(Ui.Text(n)));
            if (pending.Email is { } m) rows.Add(Ui.Body(Ui.Text(m)));
            rows.Add(Ui.Body(Ui.Text("The change may already have reached your team. Retry sends this same request; it won’t create a replacement.", "secondary")));
            if (!pending.Retryable(DateTimeOffset.UtcNow)) rows.Add(Ui.Body(Ui.Text("This request has expired. Check the latest team before clearing it.", "secondary")));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            buttons.Children.Add(Ui.Action("Retry saved request", () => _ = RetryAsync(), "primary", !model.Busy && pending.Retryable(DateTimeOffset.UtcNow)));
            buttons.Children.Add(Ui.Action("Check latest team", () => Open(pending.Team), "quiet", !model.Busy));
            buttons.Children.Add(Ui.Action("Clear saved request", () => { _clearing = pending; Rebuild(); }, "quiet", !model.Busy));
            rows.Add(Ui.Body(buttons));
            page.Children.Add(Ui.Heading("Saved team request"));
            page.Children.Add(Ui.Card(rows.ToArray()));
            if (_clearing is { } c && c.Equals(pending))
            {
                var ask = new StackPanel { Spacing = 8 };
                ask.Children.Add(Ui.Text("Clear saved request?", "sectionHeader"));
                ask.Children.Add(Ui.Text("Review the latest team details first. Clearing this device’s saved request does not cancel or undo a change that may already have been made.", "secondary"));
                var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                row.Children.Add(Ui.Action("Cancel", () => { _clearing = null; Rebuild(); }));
                row.Children.Add(Ui.Action("Clear saved request", () => _ = ClearAsync(c), "danger"));
                ask.Children.Add(row);
                page.Children.Add(Ui.Card(Ui.Body(ask)));
            }
        }
        if (model.Message is { } msg) page.Children.Add(Ui.Text(msg, "secondary"));
        if (model.Success is { } ok) page.Children.Add(Ui.Text(ok, "sectionHeader"));
    }

    // ---- person rows: a trimmed one-line name and detail, the role always visible, and the actions in one menu

    static TextBlock OneLine(string text, double size, string? classes = null)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = Avalonia.Media.TextWrapping.NoWrap, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        if (classes is not null) foreach (var c in classes.Split(' ')) block.Classes.Add(c);
        ToolTip.SetTip(block, text);
        return block;
    }

    /// <summary>A card row for a person or an email: the text trims to one line (the full text in a tooltip) so it never wraps against the role or the actions.</summary>
    static Grid PersonRow(string title, string? detail, Control? trailing, Symbol icon)
    {
        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(OneLine(title, 14));
        if (detail is not null) left.Children.Add(OneLine(detail, 13, "note"));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = Ui.RowInset, MinHeight = detail is null ? 28 : 36 };
        var glyph = new FluentIcons.Avalonia.SymbolIcon { Symbol = icon, FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        glyph.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "TextSecondary");
        grid.Children.Add(glyph);
        Grid.SetColumn(left, 1); grid.Children.Add(left);
        if (trailing is not null)
        {
            trailing.VerticalAlignment = VerticalAlignment.Center; trailing.HorizontalAlignment = HorizontalAlignment.Right; trailing.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(trailing, 2); grid.Children.Add(trailing);
        }
        return grid;
    }

    /// <summary>A "…" button that opens the person's actions, named for the person so assistive tools can tell the rows apart.</summary>
    static Button ActionsMenu(string who, IEnumerable<(string Title, Action Run, bool Enabled, bool Danger)> actions)
    {
        var flyout = new MenuFlyout();
        foreach (var (title, run, enabled, danger) in actions)
        {
            var item = new MenuItem { Header = title, IsEnabled = enabled };
            if (danger) item.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "Danger");
            item.Click += (_, _) => run();
            flyout.Items.Add(item);
        }
        var button = new Button { Content = new FluentIcons.Avalonia.SymbolIcon { Symbol = Symbol.MoreHorizontal, FontSize = 16 }, Flyout = flyout, MinWidth = 36, MinHeight = 36, Padding = new Thickness(8) };
        button.Classes.Add("ghost");
        ToolTip.SetTip(button, "Actions");
        Avalonia.Automation.AutomationProperties.SetName(button, "Actions for " + who);
        return button;
    }

    Control TeamRow(TeamOrganization team)
        => Ui.LinkRow(team.Name, () => Open(team.Id), team.Role.Title() + (team.Archived ? " · Archived" : ""), team.Archived ? Symbol.Archive : Symbol.People);

    void Overview(StackPanel page, TeamOrganizationOverview overview)
    {
        var hero = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6) };
        hero.Children.Add(Ui.Text("A place for shared work", "sectionHeader"));
        hero.Children.Add(Ui.Text("See the teams you belong to and how each one is organized.", "secondary"));
        page.Children.Add(Ui.Card(Ui.Body(hero)));
        if (overview.Enabled && CanBegin) page.Children.Add(Ui.Action("New team", () => Begin(TeamOrganizationAction.Create), "primary", true, Symbol.Add));
        if (!overview.Enabled) page.Children.Add(Ui.Card(Ui.Body(Ui.Text("Team setup is paused. Existing team details are still available.", "secondary"))));
        if (overview.Teams.Count == 0) page.Children.Add(Ui.Card(Ui.Body(Ui.Text("No teams yet. Your teams will appear here when you join one.", "secondary"))));
        else
        {
            var active = overview.Teams.Where(t => !t.Archived).ToList(); var archived = overview.Teams.Where(t => t.Archived).ToList();
            if (active.Count > 0) { page.Children.Add(Ui.Heading("Your teams")); page.Children.Add(Ui.Card(active.Select(TeamRow).ToArray())); }
            if (archived.Count > 0) { page.Children.Add(Ui.Heading("Archived")); page.Children.Add(Ui.Card(archived.Select(TeamRow).ToArray())); }
        }
        foreach (var offer in overview.Invitations.Where(i => i.Expires > DateTimeOffset.UtcNow))
        {
            page.Children.Add(Ui.Heading("Invitation"));
            var rows = new List<Control?> { Ui.Row(offer.Name, $"Invited as {offer.Role.Title().ToLowerInvariant()} · Expires {Date(offer.Expires)}", icon: Symbol.Mail) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (overview.Teams.Any(t => t.Id == offer.Team)) buttons.Children.Add(Ui.Text("Already a member", "secondary"));
            else buttons.Children.Add(Ui.Action("Join team", () => BeginInvitation(TeamOrganizationAction.AcceptInvitation, offer), "primary", overview.CanAccept(offer, DateTimeOffset.UtcNow) && CanBegin));
            buttons.Children.Add(Ui.Action("Decline invitation", () => BeginInvitation(TeamOrganizationAction.DeclineInvitation, offer), "quiet", CanBegin));
            rows.Add(Ui.Body(buttons));
            page.Children.Add(Ui.Card(rows.ToArray()));
        }
    }

    void Dialog(Func<string, Action, Control> make, string title, double width, double height, string teamId)
    {
        Control? content = null;
        content = make(teamId, () => { if (content is not null) Shell.CloseDialog(content); });
        _ = Shell.ShowDialogAsync(content, title, width, height);
    }

    void Detail(StackPanel page, TeamOrganizationDetail detail)
    {
        var policy = new TeamOrganizationAdministration(detail, _browser!.SetupEnabled);
        var hero = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6) };
        hero.Children.Add(Ui.Text(detail.Team.Name, "sectionHeader"));
        hero.Children.Add(Ui.Text("Your role: " + detail.Team.Role.Title(), "secondary"));
        if (detail.Team.Archived) hero.Children.Add(Ui.Text("Archived", "secondary"));
        page.Children.Add(Ui.Card(Ui.Body(hero)));

        var manage = new WrapPanel { Orientation = Orientation.Horizontal };
        void Add(string label, TeamOrganizationAction a, Symbol icon, bool danger = false) { if (policy.Allows(a)) { var b = Ui.Action(label, () => Begin(a), danger ? "danger" : "quiet", CanBegin, icon); b.Margin = new Thickness(0, 0, 8, 8); manage.Children.Add(b); } }
        if (CanBegin)
        {
            Add("Rename team", TeamOrganizationAction.Rename, Symbol.Edit); Add("New folder", TeamOrganizationAction.FolderCreate, Symbol.FolderAdd);
            Add("Invite to team", TeamOrganizationAction.Invite, Symbol.PersonAdd); Add("Archive team", TeamOrganizationAction.Archive, Symbol.Archive);
            Add("Reopen team", TeamOrganizationAction.Unarchive, Symbol.Archive); Add("Leave team", TeamOrganizationAction.Leave, Symbol.SignOut, true);
            Add("Delete team", TeamOrganizationAction.Delete, Symbol.Delete, true);
            if (manage.Children.Count > 0) page.Children.Add(manage);
        }

        var links = new List<Control?>
        {
            Ui.LinkRow("Projects", () => Dialog((t, c) => TeamProjectManagementView.Build(t, c), "Team projects", 760, 700, detail.Team.Id), icon: Symbol.Folder),
        };
        if (detail.Team.Role != TeamOrganizationRole.Guest)
            links.Add(Ui.LinkRow("Team templates", () => Dialog((t, c) => TeamTemplateLibraryView.Build(t, c), "Team templates", 720, 700, detail.Team.Id), icon: Symbol.Library));
        page.Children.Add(Ui.Card(links.ToArray()));

        if (detail.Team.Role != TeamOrganizationRole.Guest)
        {
            page.Children.Add(Ui.Heading("Folders"));
            var rows = new List<Control?>();
            if (detail.Folders.Count == 0) rows.Add(Ui.Body(Ui.Text("No folders yet", "secondary")));
            foreach (var f in detail.Folders)
            {
                Control? trailing = null;
                if (policy.Allows(TeamOrganizationAction.FolderRename) && _model?.Pending is null)
                    trailing = ActionsMenu(f.Name, [("Rename folder", () => Begin(TeamOrganizationAction.FolderRename, f), CanBegin, false), ("Remove folder", () => Begin(TeamOrganizationAction.FolderRemove, f), CanBegin, true)]);
                rows.Add(PersonRow(f.Name, null, trailing, Symbol.Folder));
            }
            page.Children.Add(Ui.Card(rows.ToArray()));
            page.Children.Add(Ui.Note("Folders organize the team. Project access is managed separately."));
        }

        if (detail.Team.Role.DirectoryVisible())
        {
            page.Children.Add(Ui.Heading("Members"));
            var rows = new List<Control?>();
            foreach (var m in detail.Members)
            {
                var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
                var role = Ui.Text(m.Role.Title(), "secondary", wrap: false); role.VerticalAlignment = VerticalAlignment.Center; trailing.Children.Add(role);
                var actions = new List<(string, Action, bool, bool)>();
                if (_model?.Pending is null)
                {
                    if (policy.Allows(TeamOrganizationAction.ChangeRole, m)) actions.Add(("Change role", () => Begin(TeamOrganizationAction.ChangeRole, member: m), CanBegin, false));
                    if (policy.Allows(TeamOrganizationAction.TransferOffer, m)) actions.Add(("Offer ownership", () => Begin(TeamOrganizationAction.TransferOffer, member: m), CanBegin, false));
                    if (policy.Allows(TeamOrganizationAction.RemoveMember, m)) actions.Add(("Remove member", () => Begin(TeamOrganizationAction.RemoveMember, member: m), CanBegin, true));
                }
                var who = m.Title(detail.Account);
                // A row without actions keeps the menu's width so every role label lines up.
                trailing.Children.Add(actions.Count > 0 ? ActionsMenu(who, actions) : new Border { Width = 36, Height = 36 });
                rows.Add(PersonRow(who, m.Subtitle(detail.Account), trailing, Symbol.Person));
            }
            page.Children.Add(Ui.Card(rows.ToArray()));
            page.Children.Add(Ui.Note("Profile names are chosen by members. Confirmed email addresses are visible only to the owner and admins."));
            var pending = detail.Invitations.Where(i => i.Expires > DateTimeOffset.UtcNow).ToList();
            if (pending.Count > 0)
            {
                page.Children.Add(Ui.Heading("Pending invitations"));
                page.Children.Add(Ui.Card(pending.Select(i => (Control?)PersonRow(i.Email, $"{i.Role.Title()} · Expires {Date(i.Expires)}",
                    policy.Allows(TeamOrganizationAction.RevokeInvitation, invitation: i) && _model?.Pending is null ? Ui.Action("Revoke invitation", () => Begin(TeamOrganizationAction.RevokeInvitation, invitation: i), "quiet", CanBegin) : null, Symbol.Mail)).ToArray()));
            }
        }
        else page.Children.Add(Ui.Note("The member directory is visible to team owners and admins."));

        if (detail.PendingTransfer is { } transfer && transfer.Expires > DateTimeOffset.UtcNow)
        {
            page.Children.Add(Ui.Heading("Ownership"));
            var body = new StackPanel { Spacing = 6 };
            body.Children.Add(Ui.Text(transfer.Target == detail.Account ? "You’ve been offered ownership" : "Ownership transfer pending", "sectionHeader"));
            body.Children.Add(Ui.Text("Expires " + transfer.Expires.LocalDateTime.ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture), "secondary"));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            if (policy.Allows(TeamOrganizationAction.TransferAccept) && _model?.Pending is null) buttons.Children.Add(Ui.Action("Accept ownership", () => Begin(TeamOrganizationAction.TransferAccept), "primary", CanBegin));
            if (policy.Allows(TeamOrganizationAction.TransferCancel) && _model?.Pending is null) buttons.Children.Add(Ui.Action("Cancel ownership offer", () => Begin(TeamOrganizationAction.TransferCancel), "danger", CanBegin));
            body.Children.Add(buttons);
            page.Children.Add(Ui.Card(Ui.Body(body)));
        }
    }

    // ------------------------------------------------------------------ the review form

    static string Explanation(TeamOrganizationAction a) => a switch
    {
        TeamOrganizationAction.Create => "Create a shared home for your team. Existing personal projects stay where they are.",
        TeamOrganizationAction.Rename => "Update the name everyone in this team sees.",
        TeamOrganizationAction.Archive => "Archive this team and pause ordinary changes. The team and its saved work remain available.",
        TeamOrganizationAction.Unarchive => "Reopen this team so people with permission can make changes again.",
        TeamOrganizationAction.FolderCreate => "Add a folder to organize your team. Project access is managed separately.",
        TeamOrganizationAction.FolderRename => "Update this folder’s name for everyone in the team.",
        TeamOrganizationAction.FolderRemove => "Remove this folder. Projects and tasks are kept.",
        TeamOrganizationAction.Invite => "Create an in-app invitation valid for seven days. The recipient must accept before joining.",
        TeamOrganizationAction.RevokeInvitation => "Remove this invitation so it can no longer be accepted. Existing memberships stay unchanged.",
        TeamOrganizationAction.AcceptInvitation => "Accept this invitation and join the team with the offered role. Project access is managed separately.",
        TeamOrganizationAction.DeclineInvitation => "Remove this invitation without changing your team memberships.",
        TeamOrganizationAction.ChangeRole => "Update this person’s team role. Invitations they created and ownership offers involving them will be cancelled. Project permissions are managed separately.",
        TeamOrganizationAction.RemoveMember => "End this person’s team membership. Invitations they created and ownership offers involving them will be cancelled. Team work stays with the team.",
        TeamOrganizationAction.Leave => "End your membership and team access. Team work stays with the team. An owner must transfer ownership before leaving.",
        TeamOrganizationAction.Delete => "Delete this team and its membership, folder and invitation settings. Its team template library is removed; existing private copies and created work are kept. Team access ends. This can’t be undone here.",
        TeamOrganizationAction.TransferOffer => "Offer ownership to this accepted member for one day. You remain owner until they accept.",
        TeamOrganizationAction.TransferAccept => "Become the team’s owner. The current owner becomes an admin, and pending invitations are cancelled.",
        _ => "Cancel the pending ownership offer. The current owner keeps ownership.",
    };

    static string RoleText(TeamOrganizationRole r) => r switch
    {
        TeamOrganizationRole.Owner => "Ownership changes require a separate accepted offer.",
        TeamOrganizationRole.Admin => "Admins manage team settings and most memberships. Only the owner can appoint or manage admins.",
        TeamOrganizationRole.Member => "Members see team folders. Project access is managed separately.",
        _ => "Guests see basic team details. Project access is managed separately.",
    };

    Control EditForm(Edit e)
    {
        var form = new StackPanel { Spacing = 10 };
        form.Children.Add(Ui.Text(e.Action.Title(), "sectionHeader"));
        if (e.Action.NeedsName())
        {
            var box = new TextBox { Text = e.Name, PlaceholderText = "Name" };
            box.TextChanged += (_, _) => { e.Name = box.Text ?? ""; };
            form.Children.Add(box);
        }
        else if (e.User is null && e.Target.Length > 0) form.Children.Add(Ui.Text(e.Target, "sectionHeader"));
        if (e.Action == TeamOrganizationAction.Invite)
        {
            var box = new TextBox { Text = e.Email, PlaceholderText = "Email" };
            box.TextChanged += (_, _) => { e.Email = box.Text ?? ""; };
            form.Children.Add(box);
            form.Children.Add(Ui.Note("They’ll see this invitation in Taskfold when signed in with that verified email. No email is sent."));
        }
        if (e.User is { } user)
        {
            form.Children.Add(Ui.Text("Member", "sectionHeader"));
            form.Children.Add(Ui.Text(e.Target));
            if (e.VerifiedEmail is { } email) form.Children.Add(Ui.Text("Confirmed email: " + email));
            form.Children.Add(Ui.Note(user));
            form.Children.Add(Ui.Note("Profile names are chosen by members. Check the confirmed email or account reference before changing access."));
        }
        if (e.Action.NeedsRole())
        {
            foreach (var option in e.Roles)
            {
                var o = option;
                var picked = e.Role == o;
                var row = Ui.Row(o.Title(), RoleText(o), picked ? new FluentIcons.Avalonia.SymbolIcon { Symbol = Symbol.CheckmarkCircle, FontSize = 18 }.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "Accent") : null);
                var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Classes = { "ghost" } };
                Avalonia.Automation.AutomationProperties.SetName(button, o.Title());
                button.Click += (_, _) => { e.Role = o; Rebuild(); };
                form.Children.Add(button);
            }
        }
        if (e.Action == TeamOrganizationAction.AcceptInvitation)
        {
            form.Children.Add(Ui.Text("Join as " + e.Role.Title().ToLowerInvariant()));
            form.Children.Add(Ui.Note("Project managers can see your profile name. The team owner and admins can also see your confirmed email address."));
        }
        if (e.Action == TeamOrganizationAction.Delete)
        {
            var box = new TextBox { Text = e.Confirmation, PlaceholderText = "Type team name" };
            box.TextChanged += (_, _) => { e.Confirmation = box.Text ?? ""; };
            form.Children.Add(box);
            form.Children.Add(Ui.Note($"Type {e.Target} to confirm."));
        }
        form.Children.Add(Ui.Text(Explanation(e.Action), "secondary"));
        if (e.Error.Length > 0) form.Children.Add(Ui.Text(e.Error, "secondary"));
        if (_busy) form.Children.Add(Ui.Text("Saving…", "secondary"));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Ui.Action("Cancel", () => { _edit = null; Rebuild(); }, "quiet", !_busy));
        var confirm = Ui.Action(e.Action.NeedsName() ? "Save" : "Confirm", () => _ = SubmitAsync(), e.Action is TeamOrganizationAction.Delete or TeamOrganizationAction.Leave or TeamOrganizationAction.RemoveMember ? "danger" : "primary", !_busy);
        buttons.Children.Add(confirm);
        form.Children.Add(buttons);
        // The form re-checks input as the person types, so the confirm button follows the rules without rebuilding the text boxes.
        foreach (var box in form.Children.OfType<TextBox>()) box.TextChanged += (_, _) => confirm.IsEnabled = !_busy && ValidInput(e);
        confirm.IsEnabled = !_busy && ValidInput(e);
        return Ui.Card(Ui.Body(form));
    }
}
