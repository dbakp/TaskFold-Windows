using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Preview;
using Taskfold.App.Preview.SelfTests;
using Taskfold.App.Services;
using Taskfold.App.Views.Daily;
using Taskfold.Core;

namespace Taskfold.App.Views.Drag;

/// <summary>Preview screens (fixture data only) for the plan tray, Fix it, and drags in progress.</summary>
public static class DragPreviews
{
    static AppHost Host(string name)
    {
        var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-drag-" + name + Environment.ProcessId));
        var hours = new JsonObject { ["id"] = "planner", ["user_id"] = AppHost.LocalUserId, ["working_hours"] = new WorkingHours(540, 1050, new[] { 1, 2, 3, 4, 5, 6, 7 }).Document() };
        host.CommitAsync([new Mutation { Table = "view_preferences", RecordId = "planner", Method = Mutation.Post, Fields = hours }]).GetAwaiter().GetResult();
        FeatureRegistry.Register();
        TodayHeaderView.SetTray(false);
        return host;
    }

    static JsonObject Task(AppHost host, string title) => host.Rows("tasks").First(t => t.StrOr("title") == title);

    static Point Inside(Control container, Visual to, double fy) => container.TranslatePoint(new Point(container.Bounds.Width / 2, container.Bounds.Height * fy), to) ?? default;

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("plan-tray", () =>
        {
            var host = Host("tray");
            var window = Qa.Main(host, "today");
            TodayHeaderView.SetTray(true); Qa.Pump(8);
            return window;
        });
        yield return ("fix-it", () =>
        {
            var host = Host("fix");
            TaskActions.Current.RunAsync([RowEdit.Patch(Task(host, "Water the plants"), new JsonObject { ["duration_minutes"] = 700 })]).GetAwaiter().GetResult();
            return Qa.Main(host, "today");
        });
        yield return ("drag-list", () =>
        {
            var host = Host("list");
            var window = Qa.Main(host, "project:" + host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch").Id());
            var ws = window.GetVisualDescendants().OfType<WorkspaceView>().First();
            var list = ws.FindControl<ListBox>("TaskList")!;
            var launch = host.Rows("sections").First(s => s.StrOr("name") == "Launch").Id();
            var rows = ws.Model.Rows.OfType<TaskLine>().Where(r => r.HeaderId == launch).ToList();
            ws.Drag.BeginTasks([rows[1].Id]); Qa.Pump(6);
            ws.Drag.MoveTo(Inside(list.ContainerFromItem(rows[0])!, ws, 0.2)); Qa.Pump(6);
            return window;
        });
        yield return ("drag-ring", () =>
        {
            var host = Host("ring");
            var window = Qa.Main(host, "today");
            var ws = window.GetVisualDescendants().OfType<WorkspaceView>().First();
            var overdue = ws.Model.Rows.OfType<TaskLine>().First(r => r.Title == "Send revised quote to the printer");
            ws.Drag.BeginTasks([overdue.Id]); Qa.Pump(6);
            var ring = window.GetVisualDescendants().OfType<Controls.DayRing>().First();
            ws.Drag.MoveTo(Inside(ring, ws, 0.5)); Qa.Pump(6);
            return window;
        });
    }
}
