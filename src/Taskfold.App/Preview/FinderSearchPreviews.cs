using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Views;

namespace Taskfold.App.Preview;

/// <summary>Preview screens of the toolbar search (idle, "This list", "Everywhere"), the finder overlay and the soft text selection.</summary>
public static class FinderSearchPreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("toolbar-search", () => Workspace(ws => { }));
        yield return ("toolbar-search-list", () => Workspace(ws => { ws.Search.FocusBox(); ws.Search.Box.Text = "bank"; }));
        yield return ("toolbar-search-everywhere", () => Workspace(ws =>
        {
            ws.Search.FocusBox();
            ws.Search.SetScope(SearchScope.Everywhere); ws.Search.Box.Text = "review";
        }));
        yield return ("finder-overlay", () => Workspace(ws => ws.OpenFinder("re")));
        yield return ("popover-selection", () => Workspace(ws =>
        {
            var row = ws.Model.Rows.OfType<TaskLine>().Where(r => r.Depth == 0).Skip(1).First();
            ws.OpenTask(row.Id, true);
            Pump();
            ws.PopoverEditor!.TitleBox.SelectAll();
        }));
    }

    static Window Workspace(Action<WorkspaceView> arrange)
    {
        var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
        Fixtures.AddPlanning(host);
        host.Settings.Set(Services.AppSettings.Section, "today");
        FeatureRegistry.Register();
        var window = new MainWindow();
        window.Show();
        Pump();
        arrange(window.GetVisualDescendants().OfType<WorkspaceView>().First());
        Pump();
        return window;
    }

    static void Pump() { for (var i = 0; i < 6; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
}
