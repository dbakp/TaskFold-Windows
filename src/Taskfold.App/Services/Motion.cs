using System;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Taskfold.App.Services;

/// <summary>
/// The motion vocabulary (the Mac's Motion.swift): short, calm, eased, and absent with "Animation effects" off in Windows.
/// Every duration goes through <see cref="Ms"/>, so reduced motion is one switch: no animation, instant changes.
/// </summary>
public static class Motion
{
    /// <summary>State flips: checks, chevrons, selection (the Mac's quick, 0.18 s).</summary>
    public const double Quick = 180;
    /// <summary>Rows entering, leaving or moving, and the strip (the Mac's layout, 0.3 s).</summary>
    public const double Layout = 300;
    /// <summary>The fold of a completed row (CraftMoments.FoldPlan, 0.26 s).</summary>
    public const double Fold = 260;

    /// <summary>The mark that flies from a completed row's ring to the Today ring (the Mac's fold flight, about 0.3 s after the crease).</summary>
    public const double Flight = 400;
    /// <summary>The Today ring settling to its new value once the mark has landed.</summary>
    public const double Settle = 320;

    /// <summary>The duration to use: <paramref name="ms"/>, or 0 when motion is reduced (<paramref name="reduced"/> defaults to the system setting).</summary>
    public static double Ms(double ms, bool? reduced = null) => (reduced ?? AppTheme.ReducedMotion) ? 0 : ms;

    public static TimeSpan Span(double ms, bool? reduced = null) => TimeSpan.FromMilliseconds(Ms(ms, reduced));

    /// <summary>True when changes should happen without animation.</summary>
    public static bool Reduced => ReducedOverride ?? AppTheme.ReducedMotion;

    /// <summary>Tests: forces reduced motion on or off (null follows Windows).</summary>
    public static bool? ReducedOverride { get; set; }

    /// <summary>A transition of a double property; zero length (so instant) when motion is reduced.</summary>
    public static DoubleTransition Double(AvaloniaProperty<double> property, double ms, bool? reduced = null)
        => new() { Property = property, Duration = Span(ms, reduced), Easing = new CubicEaseOut() };

    /// <summary>Opacity and height transitions for a row that folds away (see <see cref="CompletionLinger"/>).</summary>
    public static Transitions FoldTransitions(bool? reduced = null)
        => [Double(Visual.OpacityProperty, Fold, reduced), Double(Avalonia.Layout.Layoutable.HeightProperty, Fold, reduced)];

    // ---- The flight to the Today ring ----

    /// <summary>Preview and tests: draws flights frozen at this fraction (0..1) of their path and never lands them.</summary>
    public static double? FlightFreeze { get; set; }
    /// <summary>Marks in the air now (or waiting to take off).</summary>
    public static int FlightsActive { get; private set; }
    /// <summary>The last mark in the air has landed.</summary>
    public static event Action? FlightsLanded;

    public static void FlightStarted() => FlightsActive++;

    public static void FlightEnded()
    {
        if (FlightsActive > 0 && --FlightsActive == 0) FlightsLanded?.Invoke();
    }

    /// <summary>Forgets every flight (a window closing mid-air, or a test's clean-up); nothing is raised.</summary>
    public static void ResetFlights() { FlightsActive = 0; FlightFreeze = null; }

    /// <summary>Runs <paramref name="action"/> now, or once the marks in the air have landed.</summary>
    public static void WhenLanded(Action action)
    {
        if (FlightsActive == 0) { action(); return; }
        void Once() { FlightsLanded -= Once; action(); }
        FlightsLanded += Once;
    }

    /// <summary>Ease in and out (cubic), 0..1 to 0..1.</summary>
    public static double EaseInOut(double t) { t = Math.Clamp(t, 0, 1); return t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2; }

    /// <summary>The mark's place at <paramref name="t"/> (0..1, already eased): a shallow arc, lifted above the straight line.</summary>
    public static Point FlightPoint(Point from, Point to, double t)
    {
        t = Math.Clamp(t, 0, 1);
        var dx = to.X - from.X; var dy = to.Y - from.Y;
        var lift = Math.Min(48, Math.Sqrt(dx * dx + dy * dy) * 0.2);
        var control = new Point((from.X + to.X) / 2, Math.Min(from.Y, to.Y) - lift);
        var u = 1 - t;
        return new Point(u * u * from.X + 2 * u * t * control.X + t * t * to.X, u * u * from.Y + 2 * u * t * control.Y + t * t * to.Y);
    }

    /// <summary>True when <paramref name="transitions"/> would animate (any non-zero duration).</summary>
    public static bool Animates(Transitions? transitions)
    {
        if (transitions is null) return false;
        foreach (var t in transitions) if (t is Transition<double> d && d.Duration > TimeSpan.Zero) return true;
        return false;
    }

    // ---- Fade in on appearing (empty states); Controls/Fade.cs is the XAML switch for it ----

    /// <summary>Fades the control in once; nothing happens when motion is reduced.</summary>
    public static void FadeIn(Control c)
    {
        if (Reduced) { c.Opacity = 1; return; }
        c.Transitions = null;
        c.Opacity = 0;
        Dispatcher.UIThread.Post(() =>
        {
            c.Transitions = [Double(Visual.OpacityProperty, Layout)];
            c.Opacity = 1;
        }, DispatcherPriority.Render);
    }
}
