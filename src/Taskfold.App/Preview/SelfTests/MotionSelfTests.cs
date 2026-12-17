using System;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Motion and feedback: the completion linger, re-click undo, the strip's words, the tray's linger and reduced motion.</summary>
internal static class MotionSelfTests
{
    public static void Run()
    {
        Group("motion", Linger);
        Group("motion", Strip);
        Group("motion", Reduced);
        Group("motion", Tray);
    }

    static WorkspaceView Workspace(MainWindow window) => First<WorkspaceView>(window)!;
    static TaskLine? Line(WorkspaceView ws, string title) => ws.Model.Rows.OfType<TaskLine>().FirstOrDefault(r => r.Title == title);
    static string StripText(WorkspaceView ws) => ws.FindControl<TextBlock>("StripText")!.Text ?? "";

    static void Click(Window window, Control c)
    {
        var p = c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value;
        window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left); Pump();
    }

    static CheckRing RingOf(Window window, string id) => All<CheckRing>(window).First(r => r.DataContext is TaskLine l && l.Id == id);

    static void Linger()
    {
        var host = Filled();
        var window = Main(host, "all");
        var ws = Workspace(window);
        TaskActions.Current.ClearHistory();
        CompletionLinger.Clear();
        var task = Task(host, "Water the plants")!;
        var id = task.Id();
        Check(Line(ws, "Water the plants") is { Completed: false }, "the open task is a plain row");

        var clock = Stopwatch.StartNew();
        Wait(TaskActions.Current.ToggleAsync(task)); Pump();
        Check(Task(host, "Water the plants")!.Bool("completed"), "the completion is saved at once");
        Check(Line(ws, "Water the plants") is { Completed: true } line && line.Record.Bool("completed"), "the row keeps its place, checked, while it lingers");
        Check(CompletionLinger.IsLingering(id), "the task counts as lingering");
        var index = ws.Model.Rows.ToList().FindIndex(r => r is TaskLine l && l.Title == "Water the plants");
        Check(Until(() => Line(ws, "Water the plants") is null, 4000), "the row leaves when the linger and fold are over");
        Check(clock.Elapsed.TotalSeconds >= CraftMoments.LingerDuration * 0.9, $"it stayed for the linger duration ({clock.Elapsed.TotalSeconds:0.00} s, linger {CraftMoments.LingerDuration} s)");
        Check(!CompletionLinger.IsLingering(id) && !CompletionLinger.Any, "nothing lingers afterwards");
        Check(index >= 0, "it had a place in the list");

        // Clicking the ring again while it lingers takes the completion back.
        var again = Task(host, "Plan week menu")!;
        var otherId = again.Id();
        // A longer linger for this part only: on a busy machine the 0.45 s could pass before the click lands, and the click then
        // missed a row that had already gone (the check failed under load, not in the app). Restored below.
        CompletionLinger.LingerSeconds = 5;
        Wait(TaskActions.Current.ToggleAsync(again)); Pump();
        Check(Line(ws, "Plan week menu") is { Completed: true }, "another completion lingers");
        var ring = RingOf(window, otherId);
        Click(window, ring);
        Check(Until(() => Task(host, "Plan week menu")?.Bool("completed") == false), "clicking the ring during the linger reopens the task");
        Check(Until(() => Line(ws, "Plan week menu") is { Completed: false }), "and the row is a plain open row again");
        Check(!CompletionLinger.IsLingering(otherId), "it no longer lingers");
        CompletionLinger.LingerSeconds = CraftMoments.LingerDuration;
        System.Threading.Thread.Sleep(0);
        Check(Until(() => false, 900) || Line(ws, "Plan week menu") is { Completed: false }, "it stays after the linger time would have passed");
        Check(TaskActions.Current.CanRedo, "the undo step was used (Redo is armed)");

        // The done disc takes the project colour.
        var done = Task(host, "Plan week menu")!;
        var project = host.Find("projects", done.StrOr("project_id"));
        // Same as above: under load the 0.45 s linger could end before the ring is looked up (CI failed on "no matching element").
        CompletionLinger.LingerSeconds = 5;
        Wait(TaskActions.Current.ToggleAsync(done)); Pump();
        var doneRing = All<CheckRing>(window).FirstOrDefault(r => r.DataContext is TaskLine l && l.Id == done.Id());
        var expected = (ShellModel.ProjectBrush(project) as SolidColorBrush)?.Color;
        Check(expected is not null && doneRing?.DoneFill is SolidColorBrush b && b.Color == expected, "the done ring is filled with the project colour");
        CompletionLinger.LingerSeconds = CraftMoments.LingerDuration;
        Until(() => !CompletionLinger.Any, 8000);

        // Ctrl+Z while a row lingers drops it at once.
        var third = host.Rows("tasks").First(t => !t.Bool("completed") && !t.Bool("is_recurring") && t.Str("parent_id") is null && t.Id() != otherId && !host.Rows("tasks").Any(k => k.Str("parent_id") == t.Id()));
        Wait(TaskActions.Current.ToggleAsync(third)); Pump();
        Press(window, Key.Z, KeyModifiers.Control); Pump();
        Check(!CompletionLinger.IsLingering(third.Id()) && host.Find("tasks", third.Id())!.Bool("completed") == false, "Ctrl+Z reopens it and ends the linger");
        Close(window);
    }

    static void Strip()
    {
        var host = Filled();
        var window = Main(host, "all");
        var ws = Workspace(window);
        TaskActions.Current.ClearHistory();
        CompletionLinger.Clear();
        Wait(TaskActions.Current.ToggleAsync(Task(host, "Water the plants")!)); Pump();
        Check(StripText(ws) == "Completed “Water the plants”", "the strip names the task: " + StripText(ws));
        Check(ws.FindControl<TextBlock>("StripHint")!.Text == "Ctrl+Z" && ws.FindControl<TextBlock>("StripHint")!.IsVisible && ws.FindControl<Button>("StripUndo")!.IsVisible, "with Undo and the Ctrl+Z hint");
        Until(() => !CompletionLinger.Any, 4000);

        var a = Task(host, "Plan week menu")!;
        Wait(TaskActions.Current.ScheduleAsync([a], host.Today.AddDays(1))); Pump();
        Check(StripText(ws) == "Moved to Tomorrow", "a day change says where it went: " + StripText(ws));

        var two = new[] { Task(host, "Plan week menu")!, Task(host, "Call the dentist") ?? host.Rows("tasks").First(t => t.StrOr("title") != "Plan week menu" && !t.Bool("completed")) };
        var work = Project(host, "Lisbon trip")!;
        Wait(TaskActions.Current.MoveAsync(two, work.Id())); Pump();
        Check(StripText(ws) == "Moved 2 tasks to Lisbon trip", "a move names the project and the count: " + StripText(ws));
        Wait(TaskActions.Current.DeleteAsync([Task(host, "Plan week menu")!])); Pump();
        Check(StripText(ws) == "Deleted “Plan week menu”", "a delete names the task: " + StripText(ws));
        Check(Strip(ws, "Strip").IsVisible, "the strip is up");

        var long1 = host.Rows("tasks").First(t => !t.Bool("completed"));
        TaskActions.Current.PatchAsync(long1, new System.Text.Json.Nodes.JsonObject { ["title"] = new string('w', 90) }).GetAwaiter().GetResult(); Pump();
        Wait(TaskActions.Current.ToggleAsync(host.Find("tasks", long1.Id())!)); Pump();
        Check(StripText(ws).Length < 60 && StripText(ws).EndsWith("…”"), "a long title is cut at the tail: " + StripText(ws));
        Until(() => !CompletionLinger.Any, 4000);
        Close(window);
    }

    static Border Strip(WorkspaceView ws, string name) => ws.FindControl<Border>(name)!;

    static void Reduced()
    {
        Check(!Motion.Animates(Motion.FoldTransitions(true)), "reduced motion: the fold has no transition");
        Check(Motion.Animates(Motion.FoldTransitions(false)), "with motion on the fold animates");
        Check(Motion.Ms(300, true) == 0 && Motion.Ms(300, false) == 300, "reduced motion zeroes every duration");
        Check(CompletionLinger.FoldSeconds(true) == 0 && Math.Abs(CompletionLinger.FoldSeconds(false) - CraftMoments.FoldPlan(false).Duration) < 1e-9, "the fold takes CraftMoments' 260 ms, or nothing when reduced");
        Check(Math.Abs(CompletionLinger.LingerSeconds - CraftMoments.LingerDuration) < 1e-9, "the linger is CraftMoments' 0.45 s");
        Check(!Motion.Animates(null) && !Motion.Animates([Motion.Double(Visual.OpacityProperty, 100, true)]), "a zero-length transition is not an animation");

        var ring = new CheckRing { Priority = 2 };
        var window = Show(ring, 120, 60);
        ring.IsChecked = true; Pump();
        Check(ring.FillProgress == 0 || Motion.Reduced || ring.Transitions is { Count: > 0 }, "the check fill animates (progress " + ring.FillProgress + ")");
        Until(() => ring.FillProgress >= 1, 1500);
        Check(ring.FillProgress >= 1, "and arrives at a full disc");
        ring.IsChecked = false; Until(() => ring.FillProgress <= 0, 1500);
        Check(ring.FillProgress <= 0, "and back to an open ring");
        Close(window);
    }

    static void Tray()
    {
        var host = Filled(Fixtures.AddPlanning);
        CompletionLinger.Clear();
        TaskActions.Current.ClearHistory();
        var flyout = TrayFlyout.ForPreview();
        flyout.Show(); Pump(6);
        var badge = flyout.FindControl<TextBlock>("CountBadge")!;
        var total = int.Parse(badge.Text!);
        var ring = All<CheckRing>(flyout).First();
        var row = (ring.DataContext as TrayRow)!;
        var id = row.Task.Id();
        Click(flyout, ring);
        Check(Until(() => host.Find("tasks", id)?.Bool("completed") == true), "the tray completes the task");
        Check(All<CheckRing>(flyout).Any(r => (r.DataContext as TrayRow)?.Task.Id() == id && (r.DataContext as TrayRow)!.Done), "the row stays, checked, while it lingers");
        Check(Until(() => badge.Text == (total - 1).ToString()), "the count no longer includes it");
        var notice = flyout.FindControl<Border>("Notice")!;
        Check(notice.IsVisible && flyout.FindControl<TextBlock>("NoticeText")!.Text!.StartsWith("Completed “") && flyout.FindControl<Button>("NoticeUndo")!.IsVisible, "the tray offers Undo: " + flyout.FindControl<TextBlock>("NoticeText")!.Text);
        Check(Until(() => All<CheckRing>(flyout).All(r => (r.DataContext as TrayRow)?.Task.Id() != id), 4000), "the row leaves when the linger is over");

        // Undo from the tray.
        Click(flyout, flyout.FindControl<Button>("NoticeUndo")!);
        Check(Until(() => host.Find("tasks", id)?.Bool("completed") == false), "Undo in the tray reopens it");

        // Quick add says where it went.
        var box = flyout.FindControl<TextBox>("AddBox")!;
        box.Focus(); Type(box, "Tray motion task");
        Press(flyout, Key.Enter);
        Check(Until(() => Task(host, "Tray motion task") is not null), "the tray adds a task");
        Check(Until(() => flyout.FindControl<TextBlock>("NoticeText")!.Text == "Added to Today"), "and says \"Added to Today\": " + flyout.FindControl<TextBlock>("NoticeText")!.Text);
        flyout.Close(); Pump();
    }
}
