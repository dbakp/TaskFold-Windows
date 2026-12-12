using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Views;

namespace Taskfold.App.Preview;

/// <summary>Preview screen of the task popover: a list with the popover open on a row.</summary>
public static class TaskPopoverPreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("task-popover", () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            Fixtures.AddPlanning(host);
            host.Settings.Set(Services.AppSettings.Section, "today");
            FeatureRegistry.Register();
            var window = new MainWindow();
            window.Show();
            Pump();
            var ws = window.GetVisualDescendants().OfType<WorkspaceView>().First();
            var row = ws.Model.Rows.OfType<TaskLine>().Where(r => r.Depth == 0).Skip(1).First();
            ws.OpenTask(row.Id, false);
            Pump();
            return window;
        });
    }

    static void Pump() { for (var i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
}
