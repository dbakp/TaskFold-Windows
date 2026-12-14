using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;

namespace Taskfold.App.Platform;

/// <summary>
/// The notification-area icon. Left click opens the Today flyout; right click opens the menu (Open Taskfold, Quick Add,
/// today's count, Sync now, Quit). Visibility follows Settings ▸ Show in tray.
/// </summary>
public sealed class TrayController : IDisposable
{
    readonly AppHost _host;
    readonly TrayIcon _icon;
    readonly NativeMenuItem _count;
    /// <summary>The right-click menu (self tests read it).</summary>
    internal NativeMenu? Menu => _icon.Menu;
    readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public TrayController(AppHost host, Action open, Action quickAdd, Action quit, Action? settings = null)
    {
        _host = host;
        using var stream = AssetLoader.Open(new Uri("avares://Taskfold/Assets/Icon/Taskfold.ico"));
        _icon = new TrayIcon { Icon = new WindowIcon(stream), ToolTipText = "Taskfold", IsVisible = false };

        _count = new NativeMenuItem("All clear for today") { IsEnabled = false };
        var openItem = new NativeMenuItem("Open Taskfold");
        openItem.Click += (_, _) => open();
        var addItem = new NativeMenuItem("Quick add…");
        addItem.Click += (_, _) => quickAdd();
        var syncItem = new NativeMenuItem("Sync now");
        syncItem.Click += (_, _) => _host.SyncNow();
        var settingsItem = new NativeMenuItem("Settings…");
        settingsItem.Click += (_, _) => settings?.Invoke();
        var quitItem = new NativeMenuItem("Quit Taskfold");
        quitItem.Click += (_, _) => quit();
        _icon.Menu = new NativeMenu
        {
            openItem, addItem, new NativeMenuItemSeparator(), _count, new NativeMenuItemSeparator(), syncItem, settingsItem, new NativeMenuItemSeparator(), quitItem,
        };
        _icon.Clicked += (_, _) => TrayFlyout.Toggle();

        if (Application.Current is { } app) TrayIcon.SetIcons(app, new TrayIcons { _icon });
        _refresh.Tick += (_, _) => { _refresh.Stop(); Refresh(); };
        _host.DataChanged += QueueRefresh;
        _host.AccountChanged += QueueRefresh;
        _host.Settings.Changed += OnSettingChanged;
        Views.Daily.FocusService.Instance.Changed += QueueRefresh;
        // The focus time left and "next task" move with the clock: the tooltip is rewritten every 15 seconds while the icon shows.
        _clock.Tick += (_, _) => RefreshTooltip();
    }

    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(15) };
    string _countLine = "";

    void OnSettingChanged(string key) { if (key == AppSettings.ShowTrayTitle) Dispatcher.UIThread.Post(RefreshTooltip); }

    /// <summary>"Taskfold · ▸ Write report · 18m · 3 left today", within the 127 characters Windows shows.</summary>
    void RefreshTooltip()
    {
        try
        {
            var show = _host.Mode != AccountMode.SignedOut && _host.Settings.Bool(AppSettings.ShowTrayTitle, TrayTitle.ShowTaskByDefault);
            var item = show ? Views.TrayData.Now(_host, DateTimeOffset.Now) : NowNextItem.Clear;
            _icon.ToolTipText = TrayTitle.Tooltip(item, _countLine, show);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Tray tooltip failed: " + ex.Message); }
    }

    /// <summary>Whether the icon is in the notification area.</summary>
    public bool Visible => _icon.IsVisible;

    /// <summary>Shows or hides the icon and updates the count line.</summary>
    public void SetVisible(bool visible)
    {
        _icon.IsVisible = visible;
        if (visible) { Refresh(); _clock.Start(); } else _clock.Stop();
    }

    void QueueRefresh() { if (!_icon.IsVisible) return; _refresh.Stop(); _refresh.Start(); }

    void Refresh()
    {
        try
        {
            var line = _host.Mode == AccountMode.SignedOut ? "Not signed in" : TrayData.Load(_host).Digest.CountLine;
            _count.Header = line;
            _countLine = line;
            RefreshTooltip();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Tray refresh failed: " + ex.Message); }
    }

    public void Dispose()
    {
        _refresh.Stop(); _clock.Stop();
        _host.Settings.Changed -= OnSettingChanged;
        Views.Daily.FocusService.Instance.Changed -= QueueRefresh;
        _host.DataChanged -= QueueRefresh;
        _host.AccountChanged -= QueueRefresh;
        _icon.IsVisible = false;
        _icon.Dispose();
    }
}
