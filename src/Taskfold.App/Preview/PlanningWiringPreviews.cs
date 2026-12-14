using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>A project's week ring under its title, and Today's ring asking for working hours.</summary>
public static class PlanningWiringPreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("project-week", () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-pw" + Environment.ProcessId));
            var work = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
            host.Settings.Set(AppSettings.Section, TaskScope.Project(work.Id()).PreferenceKey);
            FeatureRegistry.Register();
            var window = new MainWindow { Width = 1100, Height = 700 };
            window.Show();
            Pump();
            return window;
        });
        yield return ("today-set-hours", () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-sh" + Environment.ProcessId));
            host.Settings.Set(AppSettings.Section, "today");
            FeatureRegistry.Register();
            var window = new MainWindow { Width = 1100, Height = 700 };
            window.Show();
            Pump();
            return window;
        });
    }

    static void Pump() { for (var i = 0; i < 8; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
}
