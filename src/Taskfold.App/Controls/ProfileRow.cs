using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Controls;

/// <summary>
/// The sidebar's account row (Mac <c>ProfileRow</c>): a 30 px avatar with the name over the email, a crimson dot when sync has a problem.
/// Signed in it shows the profile; on this PC it keeps the "On this PC" note. Hosted inside a button, it reports one accessible name for the whole row.
/// </summary>
public sealed class ProfileRow : UserControl
{
    readonly ShellModel _model;
    readonly AvatarCircle _avatar = new() { Size = 30 };
    readonly SymbolIcon _local = new() { Symbol = Symbol.PersonCircle, FontSize = 24, Width = 30, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock _name = new() { FontSize = 14, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
    readonly TextBlock _email = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Ellipse _dot = new() { Width = 8, Height = 8, StrokeThickness = 1.5, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -3, -3, 0), IsVisible = false };
    string _photoUrl = "";

    public ProfileRow(ShellModel model)
    {
        _model = model;
        _name.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TextPrimary"));
        _email.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("TextSecondary"));
        _local.Bind(SymbolIcon.ForegroundProperty, this.GetResourceObservable("TextSecondary"));
        _dot.Bind(Shape.FillProperty, this.GetResourceObservable("Crimson"));
        _dot.Bind(Shape.StrokeProperty, this.GetResourceObservable("Sidebar"));

        var face = new Panel { Width = 30, Height = 30, VerticalAlignment = VerticalAlignment.Center, Children = { _avatar, _local, _dot } };
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { _name, _email } };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        grid.Children.Add(face);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        Content = grid;

        AttachedToVisualTree += (_, _) => { _model.PropertyChanged += OnModel; Update(); };
        DetachedFromVisualTree += (_, _) => _model.PropertyChanged -= OnModel;
        Update();
    }

    /// <summary>Raised after the row changed what it shows (the host re-reads <see cref="AccessibleName"/> and <see cref="Tooltip"/>).</summary>
    public event Action? Changed;

    /// <summary>"Name, email, Account" (email left out when empty or the same as the name), then the sync problem when there is one.</summary>
    public string AccessibleName { get; private set; } = "";
    /// <summary>"Photo" once the photo loaded, else "Initials AL".</summary>
    public string AccessibleValue { get; private set; } = "";
    /// <summary>The sync problem, else the name.</summary>
    public string Tooltip { get; private set; } = "";
    /// <summary>The name line.</summary>
    public string NameText => _name.Text ?? "";
    /// <summary>The email line, empty when hidden.</summary>
    public string EmailText => _email.IsVisible ? _email.Text ?? "" : "";
    public AvatarCircle Avatar => _avatar;

    void OnModel(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellModel.AccountName) or nameof(ShellModel.AccountEmail) or nameof(ShellModel.AvatarUrl) or nameof(ShellModel.AccountLine) or nameof(ShellModel.SyncLine) or nameof(ShellModel.SyncIssue) or nameof(ShellModel.IsLocal))
            Update();
    }

    /// <summary>Reads the model again.</summary>
    public void Update()
    {
        var local = _model.IsLocal || (_model.AccountName.Length == 0 && _model.AccountEmail.Length == 0);
        _avatar.IsVisible = !local;
        _local.IsVisible = local;
        _dot.IsVisible = _model.SyncIssue;
        string name, email;
        if (local)
        {
            name = _model.AccountLine; email = _model.SyncLine;
            _email.TextWrapping = TextWrapping.Wrap; _email.MaxLines = 2;
            _email.IsVisible = email.Length > 0;
        }
        else
        {
            name = _model.AccountName.Length > 0 ? _model.AccountName : _model.AccountEmail;
            email = _model.AccountEmail.Length > 0 && !string.Equals(_model.AccountEmail, name, StringComparison.OrdinalIgnoreCase) ? _model.AccountEmail : "";
            _email.TextWrapping = TextWrapping.NoWrap; _email.MaxLines = 1;
            _email.IsVisible = email.Length > 0;
            _avatar.Name = _model.AccountName; _avatar.Email = _model.AccountEmail;
            LoadPhoto(_model.AvatarUrl);
        }
        _name.Text = name; _email.Text = email;
        var accessible = email.Length > 0 && !local ? $"{name}, {email}, Account" : $"{name}, Account";
        if (_model.SyncIssue) accessible += ". " + _model.SyncLine;
        AccessibleName = accessible;
        AccessibleValue = local ? "" : _avatar.Source is not null ? "Photo" : _avatar.Initials.Length > 0 ? "Initials " + _avatar.Initials : "";
        Tooltip = _model.SyncIssue ? _model.SyncLine : name;
        Changed?.Invoke();
    }

    void LoadPhoto(string url)
    {
        if (url == _photoUrl) return;
        _photoUrl = url;
        _avatar.Source = url.Length > 0 ? AvatarCache.Peek(url) : null;
        if (url.Length == 0 || _avatar.Source is not null) return;
        _ = Fetch(url);
    }

    async System.Threading.Tasks.Task Fetch(string url)
    {
        var bitmap = await AvatarCache.LoadAsync(url);
        if (bitmap is null || url != _photoUrl) return;
        _avatar.Source = bitmap;
        Update();
    }
}

/// <summary>The menus behind the sidebar's account row and its tools button.</summary>
public static class ProfileMenu
{
    static MenuItem Item(string title, Action run, bool enabled = true)
    {
        var item = new MenuItem { Header = title, IsEnabled = enabled };
        item.Click += (_, _) => run();
        return item;
    }

    static void Command(List<object> items, string title, string id)
    {
        if (Shell.Commands.Exists(c => c.Id == id)) items.Add(Item(title, () => Shell.Run(id)));
    }

    /// <summary>The account menu: the sync problem and its retry, sign in, Account, Import, Invitations, Settings.</summary>
    public static ContextMenu Account(ShellModel model)
    {
        var items = new List<object>();
        var host = AppHost.Current;
        if (model.SyncIssue)
        {
            items.Add(new MenuItem { Header = model.SyncLine, IsEnabled = false, Icon = new SymbolIcon { Symbol = host.SyncState.Status == SyncStatus.Offline ? Symbol.PlugDisconnected : Symbol.Alert, FontSize = 14 } });
            items.Add(Item("Try again", () => host.SyncNow()));
            items.Add(new Separator());
        }
        if (host.Mode != AccountMode.Cloud) items.Add(Item("Sign in", () => host.CloseLocal()));
        items.Add(Item("Account", () => SettingsWindow.Open(SettingsTab.Account)));
        Command(items, "Import…", "file.import");
        Command(items, "Invitations…", "project.invitations");
        items.Add(new Separator());
        items.Add(Item("Settings", () => SettingsWindow.Open(SettingsTab.General)));
        return Make(items);
    }

    /// <summary>The tools menu: mentions, weekly review, insights, templates, then pinned notes, project pulse and archived projects.</summary>
    public static ContextMenu Tools(ShellModel model)
    {
        var items = new List<object>();
        var host = AppHost.Current;
        if (host.Mode != AccountMode.Cloud) items.Add(Item("Sign in to sync", () => host.CloseLocal()));
        else items.Add(Item(MentionState.Unread > 0 ? $"Mentions ({MentionState.Unread} unread)" : "Mentions", () => Shell.Go(new ShellSection(SectionKind.Mentions))));
        Command(items, "Weekly review", "plan.weekly");
        Command(items, "Insights", "view.insights");
        Command(items, "Templates…", "template.library");
        items.Add(new Separator());
        Command(items, "Pinned notes…", "view.pinnednotes");
        Command(items, "Project pulse", "view.pulse");
        Command(items, "Archived projects…", "project.archived");
        return Make(items);
    }

    static ContextMenu Make(List<object> items)
    {
        var menu = new ContextMenu { Placement = PlacementMode.TopEdgeAlignedLeft };
        foreach (var item in items) menu.Items.Add(item);
        return menu;
    }
}
