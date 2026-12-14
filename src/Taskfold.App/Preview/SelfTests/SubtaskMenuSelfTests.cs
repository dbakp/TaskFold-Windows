using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Right-click and the "..." button on a subtask (and on a comment and an attachment) of the task view, with real headless mouse input, in the pop-up card,
/// the expanded view and the separate task window: the menu opens with items and its items act on the subtask, not the parent.
/// </summary>
internal static class SubtaskMenuSelfTests
{
    public static void Run() => Group("subtask menus", Menus);

    static void Menus()
    {
        TaskDetailView.PreviewComments = true;
        var host = Filled(h => Fixtures.AddPlanning(h));
        var parentId = DetailFixtures.RichTask(host);
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;
        ws.OpenTask(parentId); Pump(8);
        try
        {
            Surface(host, parentId, ws.PopoverEditor!, window, "popover");
            ws.CloseExpandedForTest(); ws.ClosePopover(); Pump(4);
            ws.OpenExpanded(parentId, false); Pump(10);
            if (ws.ExpandedEditor is { } expanded) Surface(host, parentId, expanded, window, "expanded view"); else Check(false, "the expanded view opened");
            ws.CloseExpandedForTest(); Pump(4);
            ws.OpenTask(parentId); Pump(8);
            ws.PopoverEditor!.Detach(); Pump(10);
            if (DetailWindow.Windows.FirstOrDefault() is { } own) Surface(host, parentId, First<TaskDetailView>(own)!, own, "task window"); else Check(false, "the task window opened");
        }
        finally
        {
            foreach (var w in DetailWindow.Windows.ToList()) Close(w);
            TaskDetailView.PreviewComments = false;
            CompletionLinger.Clear();
            Close(window);
        }
    }

    static Point Center(Visual v, Visual root) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), root) ?? default;

    static Point Edge(Visual v, Visual root) => v.TranslatePoint(new Point(3, 3), root) ?? default;

    static void Mouse(TopLevel w, Point at, MouseButton button)
    {
        w.MouseMove(at, RawInputModifiers.None); Pump(2);
        w.MouseDown(at, button, RawInputModifiers.None); Pump(2);
        w.MouseUp(at, button, RawInputModifiers.None); Pump(4);
    }

    static Border? SubRow(TaskDetailView view, string id) => All<Border>(view).FirstOrDefault(b => b.Classes.Contains("hoverrow") && b.Tag is string s && s == id);
    static Border? TagRow(TaskDetailView view, string tag) => All<Border>(view).FirstOrDefault(b => b.Tag as string == tag);

    static IEnumerable<MenuItem> Flat(IEnumerable<object?> items)
    {
        foreach (var item in items.OfType<MenuItem>()) { yield return item; foreach (var sub in Flat(item.Items.Cast<object?>())) yield return sub; }
    }

    static void Run(ContextMenu menu, string header)
    {
        var item = Flat(menu.Items.Cast<object?>()).FirstOrDefault(i => i.Header as string == header);
        Check(item is not null, "the menu has " + header);
        item?.Command?.Execute(null);
        Pump(8);
    }

    static void Surface(AppHost host, string parentId, TaskDetailView view, TopLevel top, string where)
    {
        var kids = new TaskTree(host.Rows("tasks")).Children(parentId).Select(c => c.Id()).ToList();
        var target = kids.First(k => host.Find("tasks", k)!.StrOr("title") == "Schedule the cache purge");
        var other = kids.First(k => host.Find("tasks", k)!.StrOr("title") == "List the old URLs to redirect");
        view.Scroller.Offset = default; Pump(2);
        var row = SubRow(view, target);
        Check(row is not null, where + ": the subtask row exists");
        if (row is null) return;
        row.BringIntoView(); Pump(3);

        // Hover: fill and the visible "...".
        top.MouseMove(Center(row, top), RawInputModifiers.None); Pump(4);
        var actions = All<StackPanel>(row).First(s => s.Classes.Contains("rowactions"));
        Check(row.IsPointerOver && row.Background is SolidColorBrush { Color.A: > 0 }, where + ": hovering a subtask fills the row");
        Check(actions.Opacity > 0.9, where + ": hovering shows the actions with the ... button");

        // Right-click.
        var parentPriority = host.Find("tasks", parentId)!.Int("priority", 4);
        Mouse(top, Center(row, top), MouseButton.Right);
        var menu = row.ContextMenu;
        Check(menu is not null && menu.IsOpen && menu.Items.Count >= 5, where + ": right-clicking a subtask opens a menu with items (" + (menu?.Items.Count ?? -1) + ")");
        Check(row.Classes.Contains("selected"), where + ": right-click selects the subtask first");
        if (menu is null) return;
        var titles = Flat(menu.Items.Cast<object?>()).Select(i => i.Header as string).ToList();
        Check(new[] { "Open", "Complete", "Schedule", "Priority", "Move to", "Duplicate", "Copy title", "Delete", "Outdent", "Make it a task" }.All(titles.Contains), where + ": the subtask menu has the shared items and the subtask ones: " + string.Join(", ", titles));
        Run(menu, "Priority 1");
        menu.Close(); Pump(4);
        Check(host.Find("tasks", target)!.Int("priority", 4) == 1, where + ": Priority 1 acts on the subtask");
        Check(host.Find("tasks", parentId)!.Int("priority", 4) == parentPriority, where + ": the parent's priority is untouched");

        // The "..." button.
        row = SubRow(view, target)!; row.BringIntoView(); Pump(3);
        top.MouseMove(Center(row, top), RawInputModifiers.None); Pump(3);
        var more = All<Button>(row).First(b => b.Tag as string == "subtaskMore");
        Mouse(top, Center(more, top), MouseButton.Left);
        menu = more.ContextMenu!;
        Check(menu.IsOpen && menu.Items.Count >= 5, where + ": clicking ... on a subtask opens the menu (" + menu.Items.Count + " items)");
        menu.Close(); Pump(4);

        // Keyboard.
        row = SubRow(view, target)!; row.Focus(); Pump(2);
        Press(top, Key.F10, KeyModifiers.Shift);
        Check(row.ContextMenu!.IsOpen, where + ": Shift+F10 opens the subtask menu");
        row.ContextMenu.Close(); Pump(3);
        row.Focus(); Press(top, Key.Apps);
        Check(row.ContextMenu!.IsOpen, where + ": the Menu key opens the subtask menu");
        row.ContextMenu.Close(); Pump(3);

        // Enter and double-click open the subtask.
        var opened = new List<string>();
        var was = Shell.OpenTask;
        Shell.OpenTask = id => opened.Add(id);
        try
        {
            row = SubRow(view, target)!; row.Focus(); Pump(2);
            Press(top, Key.Enter);
            Check(opened.Contains(target), where + ": Enter opens the subtask");
            opened.Clear();
            var spot = row.TranslatePoint(new Point(row.Bounds.Width * 0.6, row.Bounds.Height - 3), top) ?? default;
            Mouse(top, spot, MouseButton.Left); Mouse(top, spot, MouseButton.Left);
            Check(opened.Contains(target), where + ": double-clicking the row opens the subtask");
        }
        finally { Shell.OpenTask = was; }

        // Completing lingers in place, checking again undoes it.
        CompletionLinger.Clear();
        var seconds = CompletionLinger.LingerSeconds; CompletionLinger.LingerSeconds = 600;
        try
        {
            row = SubRow(view, other)!; row.BringIntoView(); Pump(3);
            var ring = All<CheckRing>(row).First();
            Mouse(top, Center(ring, top), MouseButton.Left);
            Check(Until(() => host.Find("tasks", other)!.Bool("completed")) && CompletionLinger.IsLingering(other) && SubRow(view, other) is not null, where + ": completing a subtask keeps it in place, lingering");
            ring = All<CheckRing>(SubRow(view, other)!).First();
            Mouse(top, Center(ring, top), MouseButton.Left);
            Check(Until(() => !host.Find("tasks", other)!.Bool("completed")) && !CompletionLinger.IsLingering(other), where + ": checking it again undoes the completion");
        }
        finally { CompletionLinger.LingerSeconds = seconds; CompletionLinger.Clear(); }

        // Delete acts on the subtask, and undo brings it back.
        row = SubRow(view, target)!; row.BringIntoView(); Pump(3);
        Mouse(top, Center(row, top), MouseButton.Right);
        Run(row.ContextMenu!, "Delete");
        row.ContextMenu!.Close(); Pump(4);
        Check(host.Find("tasks", target) is null && host.Find("tasks", parentId) is not null, where + ": Delete removes the subtask, not the parent");
        Wait(TaskActions.Current.UndoAsync()); Pump(8);
        Check(host.Find("tasks", target) is not null, where + ": undo brings the subtask back");

        // Comments and attachments: the "..." and the right-click menus open too.
        view.Scroller.Offset = default; Pump(2);
        if (TagRow(view, "commentRow") is { } comment)
        {
            comment.BringIntoView(); Pump(3);
            top.MouseMove(Center(comment, top), RawInputModifiers.None); Pump(3);
            var cm = All<Button>(comment).First(b => b.Tag as string == "commentMore");
            Mouse(top, Center(cm, top), MouseButton.Left);
            Check(cm.ContextMenu is { IsOpen: true, Items.Count: > 0 }, where + ": the comment's ... opens its menu (" + cm.ContextMenu?.IsOpen + " " + cm.Bounds + " " + Center(cm, top) + " " + cm.IsEffectivelyVisible + ")");
            cm.ContextMenu?.Close(); Pump(3);
            comment.ContextMenu?.Close(); Pump(3);
            Mouse(top, Edge(comment, top), MouseButton.Right);
            Check(comment.ContextMenu is { IsOpen: true }, where + ": right-clicking a comment opens its menu");
            comment.ContextMenu?.Close(); Pump(3);
        }
        else Check(false, where + ": a comment row exists");
        if (TagRow(view, "attachmentRow") is { } attachment)
        {
            attachment.BringIntoView(); Pump(3);
            Mouse(top, attachment.TranslatePoint(new Point(14, attachment.Bounds.Height / 2), top) ?? default, MouseButton.Right);
            Check(attachment.ContextMenu is { IsOpen: true, Items.Count: > 0 }, where + ": right-clicking an attachment opens its menu");
            attachment.ContextMenu?.Close(); Pump(3);
        }
    }
}
