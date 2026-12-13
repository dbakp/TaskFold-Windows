using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Detail;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Preview screens of the task popover (a short task, a long one with notes, subtasks and comments, a property picker open) and of the expanded view.</summary>
public static class TaskPopoverPreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        // The short task: a title and the project, nothing else.
        yield return ("task-popover", () =>
        {
            var (window, ws, host) = Open(null);
            var row = ws.Model.Rows.OfType<TaskLine>().Where(r => r.Depth == 0).Skip(1).First();
            ws.OpenTask(row.Id, false);
            Pump();
            return window;
        });
        // A long task: notes, properties, subtasks, a blocker, comments.
        yield return ("task-popover-long", () => Long(null, false));
        // ...and the same card scrolled to its end (comments, audio, the created caption).
        yield return ("task-popover-long-end", () =>
        {
            var window = Long(null, false);
            var view = window.GetVisualDescendants().OfType<TaskDetailView>().First();
            view.Scroller.Offset = new Avalonia.Vector(0, 100000); Pump();
            return window;
        });
        // A property picker open beside its row.
        yield return ("task-popover-picker", () => Long("when", false));
        yield return ("task-popover-picker-priority", () => Long("priority", false));
        yield return ("task-expanded", () => Long(null, true));
        // A title of about 200 characters: it wraps in full (never cut mid-line), in the popover, the expanded view and the task's own window.
        yield return ("task-popover-longtitle", () => Long(null, false, longTitle: true));
        yield return ("task-expanded-longtitle", () => Long(null, true, longTitle: true));
        yield return ("task-window-longtitle", () => LongWindow(true));
        yield return ("task-window", () => LongWindow(false));
    }

    internal static (MainWindow Window, WorkspaceView Workspace, AppHost Host) Open(Action<AppHost>? extra, double height = 860)
    {
        var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + Environment.ProcessId));
        Fixtures.AddPlanning(host);
        extra?.Invoke(host);
        host.Settings.Set(AppSettings.Section, "upcoming");
        FeatureRegistry.Register();
        var window = new MainWindow();
        window.Width = 1180; window.Height = height;
        window.Show();
        Pump();
        return (window, window.GetVisualDescendants().OfType<WorkspaceView>().First(), host);
    }

    /// <summary>A made-up title of about 200 characters.</summary>
    internal const string LongTitle = "Prepare the quarterly planning pack for the regional offices, collect the open questions from every team lead, reconcile the budget lines with last year and send the draft round for review before Friday noon";

    /// <summary>The task's own window (Ctrl+O), over the workspace fixture.</summary>
    static Window LongWindow(bool longTitle)
    {
        var window = Long(null, false, longTitle: longTitle);
        var ws = window.GetVisualDescendants().OfType<WorkspaceView>().First();
        var id = ws.PopoverEditor!.TaskId;
        ws.PopoverEditor.Detach();
        Pump();
        var detached = DetailWindow.Windows.First(w => w.GetVisualDescendants().OfType<TaskDetailView>().Any(v => v.TaskId == id));
        detached.Closed += (_, _) => window.Close();
        return detached;
    }

    static Window Long(string? picker, bool expanded, bool tall = false, bool longTitle = false)
    {
        string id = "";
        TaskDetailView.PreviewComments = true;
        var (window, ws, host) = Open(h =>
        {
            id = DetailFixtures.RichTask(h);
            var notes = "Cover DNS, redirects and the cache purge.\nBrief: https://example.com/launch-brief\nAsk Maria to double-check the analytics tags before we flip the switch on Thursday.";
            h.CommitAsync([new Mutation { Table = "tasks", RecordId = id, Method = Mutation.Patch, Fields = new JsonObject { ["description"] = notes, ["due_date"] = Wire.Day(h.Today) } }]).GetAwaiter().GetResult();
            if (longTitle) h.CommitAsync([new Mutation { Table = "tasks", RecordId = id, Method = Mutation.Patch, Fields = new JsonObject { ["title"] = LongTitle } }]).GetAwaiter().GetResult();
        }, tall ? 1500 : 860);
        TaskDetailView.AudioPanelFactory = _ => AudioRig.Sample(compact: true).Panel;
        window.Closed += (_, _) => { TaskDetailView.PreviewComments = false; TaskDetailView.AudioPanelFactory = null; };
        if (expanded) ws.OpenExpanded(id); else ws.OpenTask(id, false);
        Pump();
        if (picker is not null && ws.PopoverEditor is { } open) { open.OpenEditor(picker); Pump(); Pump(); }
        return window;
    }

    static void Pump() { for (var i = 0; i < 8; i++) { Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); } }
}
