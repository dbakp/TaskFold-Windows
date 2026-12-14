using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>The mid-flight frame of the mark flying from a completed row into the Today ring.</summary>
public static class RingFlightPreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("today-ring-flight", () =>
        {
            var host = Fixtures.DailyHost(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            host.Settings.Set(AppSettings.Section, "today");
            FeatureRegistry.Register();
            var window = new MainWindow { Width = 1380, Height = 840 };
            window.Show();
            Pump();
            CompletionLinger.LingerSeconds = 600;
            Motion.ReducedOverride = false;
            Motion.FlightFreeze = 0.55;
            var task = host.Rows("tasks").First(t => !t.Bool("completed") && t.Str("due_date") == Wire.Day(host.Today) && !t.Bool("is_recurring"));
            TaskActions.Current.ToggleAsync(task).GetAwaiter().GetResult();
            Pump();
            return window;
        });
    }

    static void Pump() { for (var i = 0; i < 8; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
}
