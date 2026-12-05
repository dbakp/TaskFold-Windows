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
        // Platform: loading state, global quick add, tray flyout.
        Services.AppHost PreviewHost(string name)
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + name + Environment.ProcessId));
            FeatureRegistry.Register();
            return host;
        }
        yield return ("loading", () => new Window { Width = 1100, Height = 700, Content = new Views.LoadingView() });
        yield return ("quick-add", () =>
        {
            PreviewHost("qa");
            var window = new Views.QuickAddWindow();
            window.PreviewText("Call Sam tomorrow 3pm p1 #Home");
            return window;
        });
        yield return ("quick-add-empty", () => { PreviewHost("qae"); return new Views.QuickAddWindow(); });
        yield return ("quick-add-added", () =>
        {
            PreviewHost("qac");
            var window = new Views.QuickAddWindow();
            window.PreviewConfirmation("Added to Inbox");
            return window;
        });
        yield return ("tray-flyout", () => { PreviewHost("tf"); return new Views.TrayFlyout(); });
        yield return ("tray-flyout-clear", () =>
        {
            var host = PreviewHost("tfc");
            Services.TaskActions.Current.DeleteAsync(host.Rows("tasks").ToList()).GetAwaiter().GetResult();
            return new Views.TrayFlyout();
        });
    }
}
