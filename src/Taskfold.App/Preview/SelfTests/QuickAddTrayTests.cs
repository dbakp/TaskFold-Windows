using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Avalonia.Input;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The Quick Add window and the tray flyout: add a task, check one off.</summary>
internal static class QuickAddTrayTests
{
    public static void Run()
    {
        Group("quickadd", QuickAdd);
        Group("tray", Tray);
        Group("quickadd", EmptyWorkspace);
    }

    static void QuickAdd()
    {
        var host = Filled(Fixtures.AddPlanning);
        var before = host.Rows("tasks").Count;
        QuickAddWindow.Open(); Pump(6);
        var window = QuickAddWindow.Current!;
        Check(QuickAddWindow.IsOpen, "QuickAddWindow.Open shows the pop-up");
        var box = window.FindControl<TextBox>("Box")!;
        var button = window.FindControl<Button>("AddButton")!;
        Check(!button.IsEnabled, "Add Task is disabled while the field is empty");
        box.Focus(); Type(box, "Call Sam tomorrow 3pm p1 #\"Lisbon trip\"");
        Check(button.IsEnabled && window.FindControl<ItemsControl>("Chips")!.ItemCount >= 2, "typing shows chips for the date, time and priority");
        Check(window.FindControl<TextBlock>("Destination")!.Text == "Add to Lisbon trip", "the destination follows #project (" + window.FindControl<TextBlock>("Destination")!.Text + ")");
        Press(window, Key.Enter, KeyModifiers.Control);
        Check(Until(() => Task(host, "Call Sam") is not null), "Ctrl+Enter adds the task");
        var sam = Task(host, "Call Sam")!;
        Check(sam.Str("due_date") == Day(host, 1) && (sam.Str("due_time") ?? "").StartsWith("15:") && (int)(sam.Double("priority") ?? 4) == 1, "with the parsed date, time and priority");
        Check(sam.Str("project_id") == Project(host, "Lisbon trip")!.Id(), "in the named project");
        Check(window.IsVisible && string.IsNullOrEmpty(box.Text) && window.FindControl<TextBlock>("Destination")!.Text!.StartsWith("Added to"), "Ctrl+Enter keeps the window open, empty, with a confirmation");

        Type(box, "Sweep the porch");
        Click(button);
        Check(Until(() => Task(host, "Sweep the porch") is not null), "the Add Task button adds the task");
        Check(Task(host, "Sweep the porch")!.StrOr("project_id").Length == 0, "to the Inbox when no project is named");
        Check(Until(() => !window.IsVisible), "and closes the window");
        Check(host.Rows("tasks").Count == before + 2, "exactly two tasks were added");

        QuickAddWindow.Open(); Pump(4);
        var second = QuickAddWindow.Current!;
        var b2 = second.FindControl<TextBox>("Box")!;
        b2.Focus(); Type(b2, "never added"); Press(second, Key.Escape);
        Check(!second.IsVisible && Task(host, "never added") is null, "Escape closes without adding");
        Check(!QuickAddWindow.IsOpen, "the pop-up forgets itself when closed");
    }

    static void Tray()
    {
        var host = Filled(Fixtures.AddPlanning);
        var flyout = TrayFlyout.ForPreview();
        flyout.Show(); Pump(6);
        Check(HasText(flyout, "Today") && All<CheckRing>(flyout).Any(), "the flyout lists today's tasks");
        var badge = flyout.FindControl<TextBlock>("CountBadge")!;
        var total = int.Parse(badge.Text!);
        var box = flyout.FindControl<TextBox>("AddBox")!;
        box.Focus(); Type(box, "Tray task 4pm");
        Press(flyout, Key.Enter);
        Check(Until(() => Task(host, "Tray task") is not null), "Enter in the flyout adds a task");
        var added = Task(host, "Tray task")!;
        Check(added.Str("due_date") == Day(host) && (added.Str("due_time") ?? "").StartsWith("16:"), "dated today at the typed time");
        Check(Until(() => badge.Text == (total + 1).ToString()), "the count in the header goes up by one (was " + total + ", now " + badge.Text + ", data says " + Views.TrayData.Load(host).Digest.Total + ")");

        var ring = All<CheckRing>(flyout).First();
        var id = (ring.DataContext as TrayRow)!.Task.Id();
        var p = ring.TranslatePoint(new Point(ring.Bounds.Width / 2, ring.Bounds.Height / 2), flyout)!.Value;
        flyout.MouseDown(p, MouseButton.Left); flyout.MouseUp(p, MouseButton.Left); Pump();
        Check(Until(() => host.Find("tasks", id)?.Bool("completed") == true), "clicking a ring completes that task");
        Check(Until(() => badge.Text == total.ToString()), "and the count goes down again");
        Check(All<CheckRing>(flyout).All(r => (r.DataContext as TrayRow)!.Task.Id() != id), "the task leaves the list");
        flyout.Close(); Pump();
    }

    static void EmptyWorkspace()
    {
        var host = Empty();
        var flyout = TrayFlyout.ForPreview();
        flyout.Show(); Pump(6);
        Check(HasText(flyout, "All clear") || HasText(flyout, "Nothing planned"), "the tray flyout shows the empty state with no rows");
        var box = flyout.FindControl<TextBox>("AddBox")!;
        box.Focus(); Type(box, "First ever"); Press(flyout, Key.Enter);
        Check(Until(() => Task(host, "First ever") is not null), "a task can be added to an empty workspace from the tray");
        flyout.Close(); Pump();
        var qa = new QuickAddWindow(); qa.Show(); Pump(4);
        Check(qa.FindControl<TextBox>("Box") is not null, "Quick Add constructs on an empty workspace");
        qa.Close(); Pump();
    }
}
