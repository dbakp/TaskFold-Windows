using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Preview;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>Preview screens of the tray flyout while a focus session runs (the header shows the task and the time left).</summary>
public static class TrayPreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("tray-flyout-focus", () =>
        {
            var host = Fixtures.DailyHost(Path.Combine(Path.GetTempPath(), "taskfold-preview-tray-focus-" + Environment.ProcessId));
            FeatureRegistry.Register();
            var focus = Daily.FocusService.Instance;
            focus.EnsureAttached();
            var task = host.Rows("tasks").First(t => t.StrOr("title") == "Review homepage copy");
            focus.StartAsync(task.Id(), 45, false).GetAwaiter().GetResult();
            return new TrayFlyout();
        });
        // A task just completed from the tray: its row lingers, checked and dimmed, and the notice offers Undo.
        yield return ("tray-flyout-linger", () =>
        {
            var host = Fixtures.DailyHost(Path.Combine(Path.GetTempPath(), "taskfold-preview-tray-linger-" + Environment.ProcessId));
            FeatureRegistry.Register();
            CompletionLinger.LingerSeconds = 600;
            var flyout = new TrayFlyout();
            flyout.Show();
            var id = host.Rows("tasks").First(t => !t.Bool("completed") && t.Str("due_date") == Wire.Day(host.Today)).Id();
            TaskActions.Current.ToggleAsync(host.Find("tasks", id)!).GetAwaiter().GetResult();
            for (var i = 0; i < 8; i++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
            return flyout;
        });
    }
}
