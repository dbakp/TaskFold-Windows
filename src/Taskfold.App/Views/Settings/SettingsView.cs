using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings pages, in navigation order. Existing values keep their names so older callers still land on the right page.</summary>
public enum SettingsTab { General, Planning, Reminders, Calendars, Appearance, Desktop, Agents, Account, Data, Privacy, About }

/// <summary>
/// The Settings screen, laid out like Windows 11 Settings: a navigation list on the left, the selected page on the right.
/// Every page is a titled column of cards built with <see cref="Ui"/>, so rows, controls and spacing line up across pages.
/// </summary>
public sealed class SettingsView : UserControl
{
    public sealed record Page(SettingsTab Tab, string Title, Symbol Icon);

    /// <summary>Pages that start a new group in the navigation (a gap above them): the app, then your account, then About.</summary>
    static readonly SettingsTab[] GroupStarts = [SettingsTab.Account, SettingsTab.About];

    public static readonly Page[] Pages =
    [
        new(SettingsTab.General, "General", Symbol.Settings),
        new(SettingsTab.Appearance, "Appearance", Symbol.PaintBrush),
        new(SettingsTab.Desktop, "Desktop", Symbol.Desktop),
        new(SettingsTab.Planning, "Planning", Symbol.CalendarClock),
        new(SettingsTab.Reminders, "Reminders", Symbol.Alert),
        new(SettingsTab.Calendars, "Calendars", Symbol.Calendar),
        new(SettingsTab.Account, "Account", Symbol.Person),
        new(SettingsTab.Data, "Data", Symbol.Database),
        new(SettingsTab.Privacy, "Privacy", Symbol.ShieldLock),
        new(SettingsTab.Agents, "Agents", Symbol.PlugConnected),
        new(SettingsTab.About, "About", Symbol.Info),
    ];

    readonly ContentControl _pane = new();
    readonly ListBox _nav;
    readonly Control _navColumn;
    TextBox? _filter;
    readonly AccountInfo? _previewAccount;
    SettingsTab _tab;
    bool _selecting;

    public SettingsView(SettingsTab tab = SettingsTab.General, AccountInfo? previewAccount = null)
    {
        _tab = tab; _previewAccount = previewAccount;
        _nav = BuildNav();
        _navColumn = BuildNavColumn();
        var navHost = new Border { Width = 232, Padding = new Thickness(8, 12), Child = _navColumn }.Res(Border.BackgroundProperty, "Sidebar");
        var divider = new Border { Width = 1 }.Res(Border.BackgroundProperty, "Separator");
        var grid = new DockPanel();
        DockPanel.SetDock(navHost, Dock.Left); DockPanel.SetDock(divider, Dock.Left);
        grid.Children.Add(navHost); grid.Children.Add(divider); grid.Children.Add(_pane);
        Content = grid;
        Select(tab);

        AttachedToVisualTree += (_, _) =>
        {
            if (_previewAccount is not null) return;
            var host = AppHost.Current;
            host.AccountChanged += OnAccountChanged; host.SyncStateChanged += OnSyncChanged;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_previewAccount is not null) return;
            var host = AppHost.Current;
            host.AccountChanged -= OnAccountChanged; host.SyncStateChanged -= OnSyncChanged;
        };
    }

    void OnAccountChanged() => Select(_tab);

    void OnSyncChanged()
    {
        if (_tab is not (SettingsTab.Account or SettingsTab.Data)) return;
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) return;
        Select(_tab);
    }

    public SettingsTab Tab => _tab;

    public void Select(SettingsTab tab)
    {
        _tab = tab;
        _selecting = true;
        var shown = _nav.ItemsSource as Page[] ?? Pages;
        _nav.SelectedIndex = Array.FindIndex(shown, p => p.Tab == tab);
        _selecting = false;
        var account = _previewAccount ?? AccountInfo.Current();
        Action<string> toast = text => Shell.Toast?.Invoke(text);
        _pane.Content = tab switch
        {
            SettingsTab.General => GeneralPane.Build(() => Select(_tab)),
            SettingsTab.Planning => PlanningPane.Build(),
            SettingsTab.Reminders => RemindersPane.Build(() => Select(_tab)),
            SettingsTab.Calendars => CalendarsPane.Build(),
            SettingsTab.Appearance => AppearancePane.Build(),
            SettingsTab.Desktop => DesktopPane.Build(),
            SettingsTab.Agents => AgentsPane.Build(),
            SettingsTab.Account => AccountPane.Build(account, toast),
            SettingsTab.Data => DataPane.Build(account, toast),
            SettingsTab.About => AboutPane.Build(),
            _ => PrivacyPane.Build(Select),
        };
    }

    /// <summary>The navigation: a filter box over the page list. Ctrl+F focuses the filter.</summary>
    Control BuildNavColumn()
    {
        var filter = new TextBox { PlaceholderText = "Find a setting", Margin = new Thickness(4, 0, 4, 8) };
        AutomationProperties.SetName(filter, "Find a setting");
        _filter = filter;
        filter.TextChanged += (_, _) =>
        {
            var q = (filter.Text ?? "").Trim();
            var shown = q.Length == 0 ? Pages : Pages.Where(p => p.Title.Contains(q, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            _selecting = true;
            _nav.ItemsSource = shown;
            _nav.SelectedIndex = Array.FindIndex(shown, p => p.Tab == _tab);
            _selecting = false;
        };
        KeyDown += (_, e) => { if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control) { filter.Focus(); filter.SelectAll(); e.Handled = true; } };
        var column = new DockPanel();
        DockPanel.SetDock(filter, Dock.Top);
        column.Children.Add(filter); column.Children.Add(_nav);
        return column;
    }

    ListBox BuildNav()
    {
        var list = new ListBox { ItemsSource = Pages, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0) };
        AutomationProperties.SetName(list, "Settings pages");
        // Quiet selection, as in Windows Settings: a tinted row with a short accent bar, never a full accent fill.
        foreach (var key in new[] { "ListBoxItemBackgroundSelected", "ListBoxItemBackgroundSelectedPointerOver", "ListBoxItemBackgroundSelectedPressed" })
            if (Ui.Brush("SelectionFill") is { } fill) list.Resources[key] = fill;
        foreach (var key in new[] { "ListBoxItemForegroundSelected", "ListBoxItemForegroundSelectedPointerOver", "ListBoxItemForegroundSelectedPressed" })
            if (Ui.Brush("TextPrimary") is { } ink) list.Resources[key] = ink;
        if (Ui.Brush("HoverFill") is { } hover) list.Resources["ListBoxItemBackgroundPointerOver"] = hover;
        list.ItemTemplate = new FuncDataTemplate<Page>((page, _) =>
        {
            var bar = new Border { Width = 3, Height = 16, CornerRadius = new CornerRadius(2), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            bar.Res(Border.BackgroundProperty, "Accent");
            bar.Bind(IsVisibleProperty, new Avalonia.Data.Binding("IsSelected") { RelativeSource = new Avalonia.Data.RelativeSource { Mode = Avalonia.Data.RelativeSourceMode.FindAncestor, AncestorType = typeof(ListBoxItem) } });
            var placeholder = new Border { Width = 13 };
            placeholder.Bind(IsVisibleProperty, new Avalonia.Data.Binding("!IsSelected") { RelativeSource = new Avalonia.Data.RelativeSource { Mode = Avalonia.Data.RelativeSourceMode.FindAncestor, AncestorType = typeof(ListBoxItem) } });
            var icon = new SymbolIcon { Symbol = page.Icon, FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
            var label = new TextBlock { Text = page.Title, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Height = 36, Children = { bar, placeholder, icon, label } };
            AutomationProperties.SetName(row, page.Title);
            return row;
        });
        list.Styles.Add(new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>())
        {
            Setters =
            {
                new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(0, 0, 12, 0)),
                new Avalonia.Styling.Setter(ListBoxItem.MarginProperty, new Thickness(0, 1)),
                new Avalonia.Styling.Setter(ListBoxItem.CornerRadiusProperty, new CornerRadius(6)),
                new Avalonia.Styling.Setter(ListBoxItem.MinHeightProperty, 36.0),
            },
        });
        list.ContainerPrepared += (_, e) =>
        {
            if (e.Container is ListBoxItem item && item.DataContext is Page page)
                item.Margin = new Thickness(0, GroupStarts.Contains(page.Tab) && _filter?.Text is not { Length: > 0 } ? 13 : 1, 0, 1);
        };
        list.SelectionChanged += (_, _) =>
        {
            if (_selecting || list.SelectedItem is not Page page || page.Tab == _tab) return;
            Select(page.Tab);
        };
        return list;
    }
}

/// <summary>
/// The Settings window (one at a time, not modal). One size for every page, so switching pages never resizes it
/// (the Mac's fixed-size Settings, be4fd7b5); taller pages scroll. It stays resizable, as Windows users expect.
/// </summary>
public sealed class SettingsWindow : Window
{
    public static SettingsWindow? Instance { get; private set; }

    public static void Open(SettingsTab? tab = null)
    {
        if (Instance is { } existing) { if (tab is { } t) existing.View.Select(t); existing.Activate(); return; }
        var window = new SettingsWindow(tab ?? SettingsTab.General);
        Instance = window;
        window.Closed += (_, _) => Instance = null;
        if (Shell.Window is { IsVisible: true } owner) window.Show(owner); else window.Show();
    }

    public SettingsView View { get; }

    SettingsWindow(SettingsTab tab)
    {
        Title = "Settings"; Width = 960; Height = 680; MinWidth = 720; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        View = new SettingsView(tab);
        Content = View;
        KeyDown += (_, e) => { if (e.Key == Key.Escape && !e.Handled && e.Source is not TextBox) Close(); };
    }
}
