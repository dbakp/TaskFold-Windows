using System;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>
/// Makes an all-day chip or a day-panel row a drag source for the Day hour grid (the Mac's drop on the timeline): while the pointer is over the grid a
/// dashed preview shows the start it would get (15-minute steps), releasing there gives the task that time. A press that does not move is a plain
/// click. Without a grid on screen (Week, Month) nothing is draggable and the click works as before.
/// </summary>
internal static class GridDrag
{
    const double Threshold = 5;

    public static void Attach(Control source, Func<JsonObject> task, Action click)
    {
        var origin = default(Point); var down = false; var dragging = false;
        source.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) return;
            if (e.Source is Visual v && (v is Button or CheckRing || v.FindAncestorOfType<Button>() is not null || v.FindAncestorOfType<CheckRing>() is not null)) return;
            origin = e.GetPosition(source); down = true; dragging = false;
        };
        source.PointerMoved += (_, e) =>
        {
            if (!down) return;
            // The release happened elsewhere (the pointer left before the button went up): this is a plain hover, not a drag.
            if (!e.GetCurrentPoint(source).Properties.IsLeftButtonPressed) { down = false; if (dragging) { dragging = false; e.Pointer.Capture(null); TimeGridCanvas.Current?.ExternalCancel(); } return; }
            var p = e.GetPosition(source);
            if (!dragging)
            {
                if (Math.Abs(p.X - origin.X) <= Threshold && Math.Abs(p.Y - origin.Y) <= Threshold) return;
                if (TimeGridCanvas.Current is null || task().Bool("completed")) return;
                dragging = true; e.Pointer.Capture(source);
                source.Cursor = new Cursor(StandardCursorType.DragMove);
            }
            if (TimeGridCanvas.Current is { } canvas) canvas.ExternalHover(task(), e.GetPosition(canvas));
        };
        source.PointerReleased += (_, e) =>
        {
            if (!down) return;
            var was = dragging; down = false; dragging = false;
            if (!was) { if (Math.Abs(e.GetPosition(source).X - origin.X) <= Threshold && Math.Abs(e.GetPosition(source).Y - origin.Y) <= Threshold) click(); return; }
            e.Pointer.Capture(null);
            source.Cursor = new Cursor(StandardCursorType.Hand);
            if (TimeGridCanvas.Current is { } canvas && !canvas.ExternalDrop(task(), e.GetPosition(canvas))) canvas.ExternalCancel();
        };
        source.PointerCaptureLost += (_, _) =>
        {
            if (!dragging) return;
            dragging = false; down = false;
            TimeGridCanvas.Current?.ExternalCancel();
        };
    }
}
