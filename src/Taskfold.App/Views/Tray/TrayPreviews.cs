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
    }
}
