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

    /// <summary>The duration to use: <paramref name="ms"/>, or 0 when motion is reduced (<paramref name="reduced"/> defaults to the system setting).</summary>
    public static double Ms(double ms, bool? reduced = null) => (reduced ?? AppTheme.ReducedMotion) ? 0 : ms;

    public static TimeSpan Span(double ms, bool? reduced = null) => TimeSpan.FromMilliseconds(Ms(ms, reduced));

    /// <summary>True when changes should happen without animation.</summary>
    public static bool Reduced => AppTheme.ReducedMotion;

    /// <summary>A transition of a double property; zero length (so instant) when motion is reduced.</summary>
    public static DoubleTransition Double(AvaloniaProperty<double> property, double ms, bool? reduced = null)
        => new() { Property = property, Duration = Span(ms, reduced), Easing = new CubicEaseOut() };

    /// <summary>Opacity and height transitions for a row that folds away (see <see cref="CompletionLinger"/>).</summary>
    public static Transitions FoldTransitions(bool? reduced = null)
        => [Double(Visual.OpacityProperty, Fold, reduced), Double(Avalonia.Layout.Layoutable.HeightProperty, Fold, reduced)];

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
