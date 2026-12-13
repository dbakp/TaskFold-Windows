using System;
using Avalonia.Threading;
using Taskfold.App.Services;

namespace Taskfold.App.Platform;

/// <summary>Quiet, dismissible notices at the top of the main window (update available, offline, a recovered crash). One per key.</summary>
public static class Banners
{
    /// <summary>Shows or replaces the notice for <paramref name="key"/>. Safe from any thread; does nothing when there is no main window.</summary>
    public static void Show(string key, string message, string? actionLabel = null, Action? action = null, Action? dismissed = null)
        => Dispatcher.UIThread.Post(() => (Shell.Window as MainWindow)?.ShowBanner(key, message, actionLabel, action, dismissed));

    public static void Hide(string key)
        => Dispatcher.UIThread.Post(() => (Shell.Window as MainWindow)?.HideBanner(key));
}
