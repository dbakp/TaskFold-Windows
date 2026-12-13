using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views.Calendar;

namespace Taskfold.App.Preview;

/// <summary>The calendar's add-a-task-to-a-day affordances: the month cell's hover "+", its inline quick-add, and the day panel's add row.</summary>
internal static class CalendarAddPreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        Func<Window> Make(string name, string mode, Action<AppHost>? before = null, string? type = null, Action<AppHost, Avalonia.Visual>? hover = null) => () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + name + Environment.ProcessId));
            Fixtures.AddPlanning(host);
            CalendarSection.Reset();
            before?.Invoke(host);
            host.Settings.Set(AppSettings.Section, "calendar");
            host.Settings.Set(AppSettings.CalendarMode, mode);
            FeatureRegistry.Register();
            var window = new MainWindow { Width = 1380, Height = 840 };
            CalendarSection.PreviewAfterBuild = calendar =>
            {
                if (type is not null && calendar.GetVisualDescendants().OfType<DayQuickAdd>().FirstOrDefault() is { } q) q.Box.Text = type;
                hover?.Invoke(host, calendar);
            };
            return window;
        };

        // A day cell under the pointer shows its "+".
        yield return ("calendar-month-add-hover", Make("cah", "month", hover: (host, w) => w.GetVisualDescendants().OfType<MonthView>().FirstOrDefault()?.Hover(host.Today.AddDays(3))));
        // The "+" or a double click opens the inline field in the cell.
        yield return ("calendar-month-quickadd", Make("caq", "month", h => CalendarSection.PreviewQuick(h.Today.AddDays(2), false), "Book the venue tomorrow 3pm"));
        // The day panel's "+ Add task" ghost row, and the field it opens.
        yield return ("calendar-day-panel-add", Make("cap", "week"));
        yield return ("calendar-day-panel-add-open", Make("cao", "week", h => CalendarSection.PreviewQuick(h.Today, true), "Draft the agenda"));
        yield return ("calendar-week-quickadd", Make("caw", "week", h => CalendarSection.PreviewQuick(h.Today.AddDays(1), false)));
    }
}
