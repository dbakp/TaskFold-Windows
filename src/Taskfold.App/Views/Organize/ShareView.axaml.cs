using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>Collaborators of a project: members and invitations, invite by email with a role, change a role, remove, leave.</summary>
public partial class ShareView : UserControl
{
    static readonly (ShareRole Role, string Title)[] AllRoles = [(ShareRole.Editor, "Can edit"), (ShareRole.Viewer, "Can view")];
    readonly (ShareRole Role, string Title)[] Roles;

    readonly JsonObject _project;
    readonly ICollaboration _service;
    readonly bool _owner;
    IReadOnlyList<ShareMember> _members = [];
    bool _busy;

    public ShareView() : this(new JsonObject { ["id"] = "", ["name"] = "Project" }, new UnavailableCollaboration()) { }

    public ShareView(JsonObject project, ICollaboration service)
    {
        InitializeComponent();
        Roles = service.OffersViewerRole ? AllRoles : AllRoles[..1];
        _project = project;
        _service = service;
        _owner = OrganizeActions.IsOwner(project);
        TitleText.Text = "Share · " + project.StrOr("name");
        Subtitle.Text = "Collaborators can see and work on the tasks in this project. Subprojects are shared separately.";
        RoleBox.ItemsSource = Roles.Select(r => r.Title).ToList();
        RoleBox.SelectedIndex = 0;
        InvitePanel.IsVisible = _owner;
        EmailBox.TextChanged += (_, _) => UpdateInvite();
        if (!service.Available) { Banner.IsVisible = true; BannerText.Text = service.UnavailableReason; }
        UpdateInvite();
        AttachedToVisualTree += async (_, _) => await LoadAsync();
    }

    void UpdateInvite()
    {
        var text = EmailBox.Text?.Trim() ?? "";
        InviteButton.IsEnabled = _service.Available && !_busy && text.Contains('@') && text.IndexOf('@') > 0 && text.IndexOf('@') < text.Length - 1;
        EmailBox.IsEnabled = _service.Available;
        RoleBox.IsEnabled = _service.Available;
    }

    void Say(string? text, bool error)
    {
        MessageText.IsVisible = !string.IsNullOrEmpty(text);
        MessageText.Text = text ?? "";
        MessageText.Foreground = OrganizeUi.Brush(error ? "Crimson" : "TextSecondary");
    }

    /// <summary>Reads the member list from the service and redraws.</summary>
    public async Task LoadAsync()
    {
        try { _members = await _service.MembersAsync(_project.Id()); }
        catch (Exception e) { Say(e.Message, true); _members = []; }
        Redraw();
    }

    void Redraw()
    {
        Rows.Children.Clear();
        var you = _members.FirstOrDefault(m => m.IsYou);
        LeaveButton.IsVisible = !_owner && you is { Status: ShareStatus.Accepted };
        foreach (var member in _members) Rows.Children.Add(Row(member));
        EmptyText.IsVisible = _members.Count == 0;
        EmptyText.Text = !_service.Available ? "Collaborators will appear here." : "No collaborators yet. Invite someone by email.";
    }

    Control Row(ShareMember member)
    {
        var initials = string.Concat((member.Name.Length > 0 ? member.Name : member.Email).Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(w => char.ToUpperInvariant(w[0])));
        var avatar = new Border
        {
            Width = 32, Height = 32, CornerRadius = new CornerRadius(16), Background = OrganizeUi.Brush("ChipFill"),
            Child = new TextBlock { Text = initials, Classes = { "chip" }, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var display = member.Name.Length > 0 ? member.Name : member.Email;
        var status = member.Status switch
        {
            ShareStatus.Pending => "Invited",
            ShareStatus.Declined => "Declined",
            _ => member.Role == ShareRole.Owner ? "Owner" : member.Role == ShareRole.Viewer ? "Can view" : "Can edit",
        };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children =
        {
            new TextBlock { Text = display + (member.IsYou ? " (you)" : ""), TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Text = member.Name.Length > 0 && member.Email.Length > 0 ? member.Email + " · " + status : status, Classes = { "note" }, TextTrimming = TextTrimming.CharacterEllipsis },
        } };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 10, Margin = new Thickness(0, 6) };
        grid.Children.Add(avatar);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        if (_owner && member.Role != ShareRole.Owner)
        {
            var role = new ComboBox { ItemsSource = Roles.Select(r => r.Title).ToList(), SelectedIndex = member.Role == ShareRole.Viewer ? 1 : 0, MinWidth = 112, IsEnabled = _service.Available && member.Status == ShareStatus.Accepted };
            role.SelectionChanged += async (_, _) =>
            {
                var chosen = Roles[Math.Max(0, role.SelectedIndex)].Role;
                if (chosen != member.Role) await RunAsync(() => _service.ChangeRoleAsync(_project.Id(), member.Id, chosen), "Role changed.");
            };
            Grid.SetColumn(role, 2); grid.Children.Add(role);
            var remove = new Button { Classes = { "ghost" }, Content = new SymbolIcon { Symbol = Symbol.Dismiss, FontSize = 14 }, IsEnabled = _service.Available };
            ToolTip.SetTip(remove, member.Status == ShareStatus.Pending ? "Cancel invitation" : "Remove");
            Avalonia.Automation.AutomationProperties.SetName(remove, member.Status == ShareStatus.Pending ? "Cancel invitation" : "Remove " + display);
            remove.Click += async (_, _) => await RunAsync(() => _service.RemoveAsync(_project.Id(), member.Id), member.Status == ShareStatus.Pending ? "Invitation cancelled." : "Removed.");
            Grid.SetColumn(remove, 3); grid.Children.Add(remove);
        }
        return new Border { BorderBrush = OrganizeUi.Brush("Separator"), BorderThickness = new Thickness(0, 0, 0, 1), Child = grid };
    }

    async Task RunAsync(Func<Task<ShareResult>> call, string done)
    {
        _busy = true; UpdateInvite(); Say(null, false);
        try
        {
            var result = await call();
            Say(result.Ok ? done : result.Message ?? "That did not work.", !result.Ok);
            if (result.Ok) await LoadAsync();
        }
        catch (Exception e) { Say(e.Message, true); }
        finally { _busy = false; UpdateInvite(); }
    }

    void OnEmailKey(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter && InviteButton.IsEnabled) { OnInvite(sender, e); e.Handled = true; } }

    async void OnInvite(object? sender, RoutedEventArgs e)
    {
        var email = EmailBox.Text?.Trim() ?? "";
        var role = Roles[Math.Max(0, RoleBox.SelectedIndex)].Role;
        await RunAsync(() => _service.InviteAsync(_project.Id(), email, role), "Invitation sent.");
        if (MessageText.Text == "Invitation sent.") EmailBox.Text = "";
    }

    async void OnLeave(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDialog.AskAsync("Leave this project?", "You will no longer see its tasks. The owner can invite you again.", "Leave Project")) return;
        var result = await _service.LeaveAsync(_project.Id());
        if (result.Ok) Shell.CloseDialog(this); else Say(result.Message, true);
    }

    void OnDone(object? sender, RoutedEventArgs e) => Shell.CloseDialog(this);
}
