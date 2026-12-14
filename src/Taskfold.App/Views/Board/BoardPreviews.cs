using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Preview;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Board;

/// <summary>Preview screens of the board: a collapsed column beside open ones, and two selected cards.</summary>
internal static class BoardPreviews
{
    public static IEnumerable<(string Name, Func<Window> Build)> Screens()
    {
        yield return ("board-selection", () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-bsel" + Environment.ProcessId));
            Fixtures.AddPlanning(host);
            Calendar.CalendarSection.Reset();
            var project = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
            var scope = TaskScope.Project(project.Id());
            Fixtures.SetLayout(host, scope, "board");
            host.Settings.Set(AppSettings.Section, scope.PreferenceKey);
            var design = host.Rows("sections").First(s => s.StrOr("name") == "Design");
            host.Settings.Set("board.collapsed." + scope.PreferenceKey, "section:" + design.Id());
            var picked = new[] { "Draft launch announcement", "Prepare analytics dashboard" }.Select(t => host.Rows("tasks").First(x => x.StrOr("title") == t).Id()).ToList();
            BoardView.KeepSelection(scope.PreferenceKey, picked);
            Taskfold.App.FeatureRegistry.Register();
            return new Taskfold.App.MainWindow();
        });
    }
}
