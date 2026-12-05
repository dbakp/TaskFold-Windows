using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views;

namespace Taskfold.App.Platform;

/// <summary>
/// The notification-area icon. Left click opens the Today flyout; right click opens the menu (Open Taskfold, Quick Add,
/// today's count, Sync Now, Quit). Visibility follows Settings ▸ Show in tray.
/// </summary>
public sealed class TrayController : IDisposable
{
    readonly AppHost _host;
    readonly TrayIcon _icon;
    readonly NativeMenuItem _count;
    readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromMilliseconds(500) };

    public TrayController(AppHost host, Action open, Action quickAdd, Action quit)
    {
        _host = host;
        using var stream = AssetLoader.Open(new Uri("avares://Taskfold/Assets/Icon/Taskfold.ico"));
        _icon = new TrayIcon { Icon = new WindowIcon(stream), ToolTipText = "Taskfold", IsVisible = false };

        _count = new NativeMenuItem("All clear for today") { IsEnabled = false };
        var openItem = new NativeMenuItem("Open Taskfold");
        openItem.Click += (_, _) => open();
        var addItem = new NativeMenuItem("Quick Add…");
        addItem.Click += (_, _) => quickAdd();
        var syncItem = new NativeMenuItem("Sync Now");
        syncItem.Click += (_, _) => _host.SyncNow();
        var quitItem = new NativeMenuItem("Quit Taskfold");
        quitItem.Click += (_, _) => quit();
        _icon.Menu = new NativeMenu
        {
            openItem, addItem, new NativeMenuItemSeparator(), _count, new NativeMenuItemSeparator(), syncItem, new NativeMenuItemSeparator(), quitItem,
        };
        _icon.Clicked += (_, _) => TrayFlyout.Toggle();

        if (Application.Current is { } app) TrayIcon.SetIcons(app, new TrayIcons { _icon });
        _refresh.Tick += (_, _) => { _refresh.Stop(); Refresh(); };
        _host.DataChanged += QueueRefresh;
        _host.AccountChanged += QueueRefresh;
    }

    /// <summary>Whether the icon is in the notification area.</summary>
    public bool Visible => _icon.IsVisible;

    /// <summary>Shows or hides the icon and updates the count line.</summary>
    public void SetVisible(bool visible)
    {
        _icon.IsVisible = visible;
        if (visible) Refresh();
    }

    void QueueRefresh() { if (!_icon.IsVisible) return; _refresh.Stop(); _refresh.Start(); }

    void Refresh()
    {
        try
        {
            var line = _host.Mode == AccountMode.SignedOut ? "Not signed in" : TrayData.Load(_host).Digest.CountLine;
            _count.Header = line;
            _icon.ToolTipText = "Taskfold · " + line;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("Tray refresh failed: " + ex.Message); }
    }

    public void Dispose()
    {
        _refresh.Stop();
        _host.DataChanged -= QueueRefresh;
        _host.AccountChanged -= QueueRefresh;
        _icon.IsVisible = false;
        _icon.Dispose();
    }
}
