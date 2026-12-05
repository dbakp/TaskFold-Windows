using System.Linq;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.App.Views;

namespace Taskfold.App.Features;

/// <summary>Registers the platform commands: the quick-add pop-up and quitting.</summary>
public static class PlatformFeature
{
    public static void Register()
    {
        // The capture card on a page without a task list falls back to this command (see WorkspaceView.ShowCapture).
        Shell.Add("task.quickadd", "Quick Add…", "File", null, () => QuickAddWindow.Open(), separator: true);
        if (!Shell.Commands.Any(c => c.Id == "app.quit"))
            Shell.Add("app.quit", "Quit Taskfold", "File", "Ctrl+Q", AppLifecycle.Quit, separator: true);
    }
}
