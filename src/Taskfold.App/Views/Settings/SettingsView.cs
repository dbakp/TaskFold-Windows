using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;

namespace Taskfold.App.Views.Settings;

public enum SettingsTab { General, Reminders, Appearance, Agents, Account, Privacy }

/// <summary>The Settings screen: a tab strip (icon over label, as on the Mac) above the selected pane.</summary>
public sealed class SettingsView : UserControl
{
    static readonly (SettingsTab Tab, string Title, Symbol Icon)[] Tabs =
    [
        (SettingsTab.General, "General", Symbol.Settings), (SettingsTab.Reminders, "Reminders", Symbol.Alert), (SettingsTab.Appearance, "Appearance", Symbol.PaintBrush),
        (SettingsTab.Agents, "Agents", Symbol.PlugConnected), (SettingsTab.Account, "Account", Symbol.PersonCircle), (SettingsTab.Privacy, "Privacy", Symbol.HandRight),
    ];

    readonly ContentControl _pane = new();
    readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Spacing = 6, Margin = new Thickness(0, 8, 0, 8) };
    readonly TextBlock _title = new() { HorizontalAlignment = HorizontalAlignment.Center, FontWeight = FontWeight.SemiBold };
    readonly AccountInfo? _previewAccount;
    SettingsTab _tab;
    bool _built;

    public SettingsView(SettingsTab tab = SettingsTab.General, AccountInfo? previewAccount = null)
    {
        _tab = tab; _previewAccount = previewAccount;
        var divider = new Border { Height = 1 }.Res(Border.BackgroundProperty, "Separator");
        var header = new StackPanel { Children = { _strip, divider } };
        var grid = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        grid.Children.Add(header);
        grid.Children.Add(_pane);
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
        if (_tab != SettingsTab.Account) return;
        if (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is TextBox) return;
        Select(_tab);
    }

    public SettingsTab Tab => _tab;

    public void Select(SettingsTab tab)
    {
        _tab = tab;
        BuildStrip();
        _pane.Content = tab switch
        {
            SettingsTab.General => GeneralPane.Build(() => Select(_tab)),
            SettingsTab.Reminders => RemindersPane.Build(),
            SettingsTab.Appearance => AppearancePane.Build(),
            SettingsTab.Agents => AgentsPane.Build(),
            SettingsTab.Account => AccountPane.Build(_previewAccount ?? AccountInfo.Current(), text => Shell.Toast?.Invoke(text)),
            _ => PrivacyPane.Build(Select),
        };
        if (TopLevel.GetTopLevel(this) is Window w) w.Title = "Settings · " + Tabs[(int)tab].Title;
    }

    void BuildStrip()
    {
        _strip.Children.Clear();
        foreach (var (tab, title, icon) in Tabs)
        {
            var selected = tab == _tab;
            var content = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
            var glyph = new SymbolIcon { Symbol = icon, FontSize = 22, HorizontalAlignment = HorizontalAlignment.Center };
            var label = new TextBlock { Text = title, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center };
            var colour = selected ? "Accent" : "TextSecondary";
            glyph.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, colour); label.Res(TextBlock.ForegroundProperty, colour);
            content.Children.Add(glyph); content.Children.Add(label);
            var button = new Button { Content = content, MinWidth = 66, Padding = new Thickness(8, 6), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(0), Name = "tab-" + tab };
            if (selected) button.Res(Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, "AccentTint"); else button.Background = Brushes.Transparent;
            var captured = tab;
            button.Click += (_, _) => Select(captured);
            ToolTip.SetTip(button, title);
            _strip.Children.Add(button);
        }
    }
}

/// <summary>The Settings window (one at a time, not modal), 620 wide like the Mac's.</summary>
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
        Title = "Settings"; Width = 660; Height = 700; MinWidth = 560; MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        View = new SettingsView(tab);
        Content = View;
        KeyDown += (_, e) => { if (e.Key == Key.Escape && !e.Handled && e.Source is not TextBox) Close(); };
    }
}
