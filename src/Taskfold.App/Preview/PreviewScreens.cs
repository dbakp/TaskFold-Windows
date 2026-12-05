using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>The screens rendered by <c>--capture</c>, each built on fixture data only.</summary>
public static class PreviewScreens
{
    public static IEnumerable<(string Name, Func<Window> Make)> All(string[] args)
    {
        var only = args.FirstOrDefault(a => a.StartsWith("--screen=", StringComparison.Ordinal))?["--screen=".Length..];
        foreach (var screen in Screens())
            if (only is null || screen.Name == only) yield return screen;
    }

    static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        Func<Window> Workspace(string key) => () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            host.Settings.Set(Services.AppSettings.Section, key);
            FeatureRegistry.Register();
            return new MainWindow();
        };
        yield return ("main", Workspace("today"));
        yield return ("inbox", Workspace("inbox"));
        yield return ("upcoming", Workspace("upcoming"));
        yield return ("all", Workspace("all"));
        yield return ("auth", () => new Window { Width = 1100, Height = 700, Content = new Views.AuthView() });
        Func<Window> Planning(string mode, string? project = null, string? layout = null) => () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
            Fixtures.AddPlanning(host);
            Views.Calendar.CalendarSection.Reset();
            if (project is null) { host.Settings.Set(Services.AppSettings.Section, "calendar"); host.Settings.Set(Services.AppSettings.CalendarMode, mode); }
            else
            {
                var scope = Taskfold.Core.TaskScope.Project(host.Rows("projects").First(p => p.StrOr("name") == project).Id());
                Fixtures.SetLayout(host, scope, layout ?? "board");
                host.Settings.Set(Services.AppSettings.Section, scope.PreferenceKey);
            }
            FeatureRegistry.Register();
            return new MainWindow();
        };
        yield return ("calendar-week", Planning("week"));
        yield return ("calendar-day", Planning("day"));
        yield return ("calendar-month", Planning("month"));
        yield return ("calendar-year", Planning("year"));
        yield return ("board", Planning("", "Website relaunch"));
        yield return ("calendar-3day", Planning("3day"));
        yield return ("project-calendar", Planning("", "Website relaunch", "calendar"));
    }
}
