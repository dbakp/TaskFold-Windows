using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Views;
using Taskfold.App.Views.Detail;

namespace Taskfold.App.Preview;

/// <summary>Preview screens of smart words (priority, dates, #project, @label) marked while typing in a title.</summary>
public static class SmartWordsPreviews
{
    public const string Sample = "Email Priya p1 tomorrow 3pm #Home @errand";

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        // The task editor's title with the words marked, before Enter moves them into the properties.
        yield return ("smart-words-title", () =>
        {
            var (window, ws, _) = TaskPopoverPreviews.Open(null);
            var row = ws.Model.Rows.OfType<Models.TaskLine>().Where(r => r.Depth == 0).Skip(1).First();
            ws.OpenTask(row.Id, false);
            Pump();
            ws.PopoverEditor!.TitleBox.Text = Sample;
            Pump();
            return window;
        });
    }

    static void Pump() { for (var i = 0; i < 8; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
}
