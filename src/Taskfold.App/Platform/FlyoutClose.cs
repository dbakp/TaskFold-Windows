using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Services;

namespace Taskfold.App.Platform;

/// <summary>
/// Closing a system-level flyout (quick add, the tray flyout, the command bar window) because it lost the activation.
/// Closing inside <c>Deactivated</c> happens while Windows is still choosing the next active window, and a window that closes
/// in that moment can hand the activation to some other application. So the close is posted, and when the user was going back to
/// the main Taskfold window, that window is activated again explicitly after the flyout is gone.
/// </summary>
public static class FlyoutClose
{
    /// <summary>Closes <paramref name="flyout"/> after the current activation change has finished.</summary>
    public static void Defer(Window flyout)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!flyout.IsVisible) return;
            var main = Shell.Window;
            var returning = main is { IsVisible: true } && main != flyout && main.IsActive;
            flyout.Close();
            if (returning) Dispatcher.UIThread.Post(() => { if (main is { IsVisible: true }) main.Activate(); }, DispatcherPriority.Background);
        }, DispatcherPriority.Background);
    }
}
