using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;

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
        yield return ("detail", Views.Detail.DetailFixtures.Screen(false, null, 1500));
        yield return ("detail-comments", Views.Detail.DetailFixtures.Screen(false, null, 1750, true));
        yield return ("detail-date", Views.Detail.DetailFixtures.Screen(false, "when", 2050));
        yield return ("detail-selftest", Views.Detail.DetailFixtures.SelfTest());
        yield return ("detail-recurring", Views.Detail.DetailFixtures.Screen(true, "repeat", 1700));
    }
}
