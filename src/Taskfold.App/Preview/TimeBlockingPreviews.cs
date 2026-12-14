using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Time blocking on the Day view: the "Schedule a task" chooser and form, and Schedule my day as ghost blocks on the grid.</summary>
internal static class TimeBlockingPreviews
{
    static AppHost PreviewHost(string name)
    {
        var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + name + Environment.ProcessId));
        Fixtures.AddPlanning(host); Fixtures.AddRitualData(host);
        CalendarSection.Reset();
        var at = host.Today.ToDateTime(new TimeOnly(8, 0));
        RitualData.Clock = () => new DateTimeOffset(at, host.Zone.GetUtcOffset(at));
        return host;
    }

    static Window Sheet(Control content, double height) => new() { Width = 520, Height = height, Content = content };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        ScheduleTaskSheet.Save save = (_, _) => System.Threading.Tasks.Task.FromResult<string?>(null);
        var nine = new Func<AppHost, DateTimeOffset>(h => Taskfold.Core.TimeGridGeometry.InstantOf(h.Today, 9 * 60, h.Zone));
        yield return ("schedule-task-chooser", () => { var host = PreviewHost("stc"); FeatureRegistry.Register(); return Sheet(ScheduleTaskSheet.Build(host, null, nine(host), save), 600); });
        yield return ("schedule-task-form", () =>
        {
            var host = PreviewHost("stf"); FeatureRegistry.Register();
            var task = host.Rows("tasks").First(t => t.StrOr("title") == "Email Maria about the schedule");
            return Sheet(ScheduleTaskSheet.Build(host, task, Taskfold.Core.TimeGridGeometry.InstantOf(host.Today, 10 * 60, host.Zone), save), 560);
        });
        yield return ("calendar-day-ghosts", () =>
        {
            var host = PreviewHost("cdg");
            foreach (var name in new[] { "Write thank-you notes", "Sort the receipts folder", "Email Maria about the schedule" })
                TaskActions.Current.PatchAsync(host.Rows("tasks").First(t => t.StrOr("title") == name), new JsonObject { ["duration_minutes"] = 15 }, "estimate").GetAwaiter().GetResult();
            TaskActions.Current.AddAsync("Marathon review", new JsonObject { ["due_date"] = Wire.Day(host.Today), ["duration_minutes"] = 720 }).GetAwaiter().GetResult();
            host.Settings.Set(AppSettings.Section, "calendar");
            host.Settings.Set(AppSettings.CalendarMode, "day");
            FeatureRegistry.Register();
            var started = false;
            CalendarSection.PreviewAfterBuild = calendar =>
            {
                if (started) return;
                started = true;
                Dispatcher.UIThread.Post(() => calendar.StartProposal(), DispatcherPriority.Background);
            };
            return new MainWindow { Width = 1380, Height = 840 };
        });
    }
}
