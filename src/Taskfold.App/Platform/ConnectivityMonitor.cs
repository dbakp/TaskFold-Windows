using System;
using System.Net.NetworkInformation;
using Avalonia.Threading;
using Taskfold.App.Services;

namespace Taskfold.App.Platform;

/// <summary>
/// Shows a quiet "You're offline" notice once the device has been offline for a minute with a cloud account (local workspaces never need
/// the network), and removes it when the connection returns. Changes keep saving on the device and sync later.
/// </summary>
public sealed class ConnectivityMonitor : IDisposable
{
    public const string Key = "offline";
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(60);
    readonly AppHost _host;
    readonly DispatcherTimer _timer;
    bool _disposed;

    public ConnectivityMonitor(AppHost host)
    {
        _host = host;
        _timer = new DispatcherTimer { Interval = Grace };
        _timer.Tick += (_, _) => { _timer.Stop(); Evaluate(show: true); };
        NetworkChange.NetworkAvailabilityChanged += OnChanged;
        host.AccountChanged += OnAccount;
        Evaluate(show: false);
        if (!Online()) _timer.Start();
    }

    static bool Online() { try { return NetworkInterface.GetIsNetworkAvailable(); } catch (Exception) { return true; } }

    void OnChanged(object? sender, NetworkAvailabilityEventArgs e) => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed) return;
        _timer.Stop();
        if (e.IsAvailable) Banners.Hide(Key); else _timer.Start();
    });

    void OnAccount() => Dispatcher.UIThread.Post(() => { if (!_disposed && _host.Mode != AccountMode.Cloud) Banners.Hide(Key); });

    void Evaluate(bool show)
    {
        if (Online() || _host.Mode != AccountMode.Cloud) { Banners.Hide(Key); return; }
        if (show) Banners.Show(Key, "You're offline. Changes are saved on this device and will sync when you're back online.", "Try again", () =>
        {
            if (Online()) { Banners.Hide(Key); _host.SyncNow(); }
        });
    }

    public void Dispose()
    {
        _disposed = true;
        NetworkChange.NetworkAvailabilityChanged -= OnChanged;
        _host.AccountChanged -= OnAccount;
        _timer.Stop();
    }
}
