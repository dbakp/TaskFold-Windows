using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Taskfold.App.Controls;

/// <summary>
/// The mouse wheel over a calendar scrolls the form or picker the calendar sits in; it never flips the months.
/// Avalonia's Calendar takes the wheel to change the month, so a picker scrolled with the pointer over its calendar
/// stopped scrolling there and the dates jumped instead, leaving what lies below the calendar out of reach.
/// The month arrows still change the month. Installed once for every calendar in the app.
/// </summary>
internal static class CalendarWheel
{
    /// <summary>Pixels per wheel notch, as a ScrollViewer scrolls by itself.</summary>
    const double Step = 50;

    static bool _installed;

    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        // Tunnel: runs before the calendar's own parts see the wheel, and handling it here keeps them from flipping the month.
        InputElement.PointerWheelChangedEvent.AddClassHandler<Calendar>(OnWheel, RoutingStrategies.Tunnel);
    }

    static void OnWheel(Calendar calendar, PointerWheelEventArgs e)
    {
        e.Handled = true;
        if (calendar.FindAncestorOfType<ScrollViewer>() is not { } scroller) return;
        var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
        var y = Math.Clamp(scroller.Offset.Y - e.Delta.Y * Step, 0, max);
        scroller.Offset = scroller.Offset.WithY(y);
    }
}
