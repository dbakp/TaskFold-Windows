using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Preview;
using Taskfold.App.Services;

namespace Taskfold.App.Views.Swipe;

/// <summary>Preview screens (fixture data only) of a swiped task row.</summary>
public static class SwipePreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        Func<Window> Revealed(double dx, Action<AppSettings>? prefs = null, bool completed = false) => () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-swipe-" + Environment.ProcessId + (dx < 0 ? "l" : "r") + (completed ? "c" : "")));
            prefs?.Invoke(host.Settings);
            FeatureRegistry.Register();
            var window = Preview.SelfTests.Qa.Main(host, "today");
            var ws = window.GetVisualDescendants().OfType<WorkspaceView>().First();
            var row = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Water the plants");
            ws.Swipe.Swipe(row.Id, dx);
            Preview.SelfTests.Qa.Pump(6);
            return window;
        };
        yield return ("swipe-leading", Revealed(70));
        yield return ("swipe-trailing", Revealed(-70));
    }
}
