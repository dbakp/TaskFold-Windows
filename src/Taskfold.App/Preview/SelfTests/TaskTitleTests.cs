using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>A long title always shows in full (popover, expanded view, the task's own window), in the system font; the own window has no system caption bar and a close button.</summary>
internal static class TaskTitleTests
{
    public static void Run() => Group("task title and own window", Body);

    static void FullTitle(TaskDetailView view, string where)
    {
        var box = view.TitleBox;
        Check(box.MaxHeight is double.PositiveInfinity, where + ": the title has no maximum height");
        Check(box.Bounds.Height > 100 && Math.Abs(box.DesiredSize.Height - box.Bounds.Height) < 0.5, where + ": the title takes the height its wrapped text needs (desired " + box.DesiredSize.Height + ", bounds " + box.Bounds.Height + ")");
        var clipped = false;
        for (Visual? v = box; v is not null && !ReferenceEquals(v, view); v = v.GetVisualParent())
            if (v is Control c && v != box && c.Bounds.Height + 0.5 < box.Bounds.Height && c is not ScrollViewer) { clipped = true; break; }
        Check(!clipped, where + ": no parent is shorter than the title (nothing clips it)");
        var tf = Avalonia.Application.Current!.FindResource("TitleFace");
        Check(!Equals(box.FontFamily, tf), where + ": the title is not set in the display face (" + box.FontFamily + ")");
        Check(box.FontWeight == Avalonia.Media.FontWeight.SemiBold, where + ": the title is semibold");
    }

    static void Body()
    {
        TaskDetailView.PreviewComments = true;
        var host = Filled(h => Fixtures.AddPlanning(h));
        var id = DetailFixtures.RichTask(host);
        host.CommitAsync([new Mutation { Table = "tasks", RecordId = id, Method = Mutation.Patch, Fields = new JsonObject { ["title"] = TaskPopoverPreviews.LongTitle } }]).GetAwaiter().GetResult();
        var window = Main(host, "today");
        window.Width = 1180; window.Height = 860; Pump(4);
        var ws = First<WorkspaceView>(window)!;

        ws.OpenTask(id); Pump(8);
        var view = ws.PopoverEditor!;
        Check(view.TitleBox.FontSize == 20 && view.TitleBox.LineHeight == 26, "popover title: 20 px on a 26 px line (" + view.TitleBox.FontSize + "/" + view.TitleBox.LineHeight + ")");
        FullTitle(view, "popover");
        Check(Until(() => view.TitleBox.Bounds.Height > 100), "(the popover title has wrapped)");
        // Whether the header is pinned or scrolls with the body, the rows stay reachable.
        var prop = view.RowButton("when");
        prop?.BringIntoView(); Pump(3);
        Check(prop is not null && prop.TranslatePoint(default, ws.PopoverCard!) is { } at && at.Y >= -1 && at.Y + prop.Bounds.Height <= ws.PopoverCard!.Bounds.Height + 1, "a property row can be scrolled into the card");
        view.Scroller.Offset = default; Pump(2);
        ws.ClosePopover(); Pump(4);

        ws.OpenExpanded(id); Pump(8);
        var big = ws.ExpandedEditor!;
        Check(big.TitleBox.FontSize == 28 && big.TitleBox.LineHeight == 36, "expanded title: 28 px on a 36 px line (" + big.TitleBox.FontSize + "/" + big.TitleBox.LineHeight + ")");
        FullTitle(big, "expanded view");
        Press(window, Avalonia.Input.Key.Escape); Pump(4);

        // A title taking more than 40% of a short card lets the header scroll with the body.
        ws.OpenTask(id); Pump(8);
        view = ws.PopoverEditor!;
        var card = ws.PopoverCard!;
        window.Height = 520; Pump(8);
        Check(Until(() => view.HeaderScrolls), "a header over 40% of the card scrolls with the body (header " + view.HeaderBlock.Bounds.Height + ", card " + card.Bounds.Height + ")");
        FullTitle(view, "popover (header scrolling)");
        ws.ClosePopover(); Pump(4);

        ws.OpenTask(id); Pump(8);
        ws.PopoverEditor!.Detach(); Pump(8);
        var own = DetailWindow.Windows.FirstOrDefault();
        Check(own is not null, "Open in a window creates the window");
        if (own is not null)
        {
            var detached = First<TaskDetailView>(own)!;
            Check(own.WindowDecorations == WindowDecorations.BorderOnly, "the window has no system caption bar (" + own.WindowDecorations + ")");
            Check(Until(() => detached.TitleBox.Bounds.Height > 100), "(the title in the window has wrapped)");
            FullTitle(detached, "own window");
            Check(detached.TitleBox.FontSize == 20, "own window title: 20 px");
            Check(own.Bounds.Width == 440 || Math.Abs(own.ClientSize.Width - 440) < 1, "the window is as wide as the card (" + own.ClientSize.Width + ")");
            Check(detached.CloseButton.IsVisible && Avalonia.Controls.ToolTip.GetTip(detached.CloseButton) as string == "Close (Esc)", "the header has a Close (Esc) button");
            Check(Avalonia.Automation.AutomationProperties.GetName(detached.CloseButton).Length > 0, "...with an accessible name");
            var box = detached.CommentBox;
            detached.Scroller.Offset = new Vector(0, 100000); Pump(3);
            var pos = box.TranslatePoint(default, own);
            Check(pos is { } p && p.Y >= 0 && p.Y + box.Bounds.Height <= own.ClientSize.Height + 1, "the comment box can be scrolled into the window (y " + pos?.Y + ", window " + own.ClientSize.Height + ")");
            detached.CloseButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Pump(4);
            Check(DetailWindow.Windows.Count == 0, "the close button closes the window");
        }
        foreach (var w in DetailWindow.Windows.ToList()) Close(w);
        TaskDetailView.PreviewComments = false;
        Close(window);
    }
}
