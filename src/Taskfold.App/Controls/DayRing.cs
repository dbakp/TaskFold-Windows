using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Taskfold.Core;

namespace Taskfold.App.Controls;

/// <summary>One arc of the day ring: a task's estimate in its project colour.</summary>
public sealed record RingSegment(double Minutes, BrandPair Colour, bool Done, bool Ghost = false, string? TaskId = null);

/// <summary>
/// The 72 pt day ring: open segments 6 wide inside a 10 wide track, done segments the full 10,
/// 2 pt gaps, and the unplanned remainder as a dashed hairline.
/// </summary>
public sealed class DayRing : Control
{
    public static readonly StyledProperty<IReadOnlyList<RingSegment>?> SegmentsProperty = AvaloniaProperty.Register<DayRing, IReadOnlyList<RingSegment>?>(nameof(Segments));
    public static readonly StyledProperty<double> CapacityMinutesProperty = AvaloniaProperty.Register<DayRing, double>(nameof(CapacityMinutes), 480);
    public static readonly StyledProperty<double> DiameterProperty = AvaloniaProperty.Register<DayRing, double>(nameof(Diameter), Brand.Ring.Size);

    /// <summary>The task whose list row the pointer is over: its segment lifts (wider and full strength) and the others step back (the Mac's ring link).</summary>
    public static readonly StyledProperty<string?> LiftedIdProperty = AvaloniaProperty.Register<DayRing, string?>(nameof(LiftedId));
    public string? LiftedId { get => GetValue(LiftedIdProperty); set => SetValue(LiftedIdProperty, value); }

    public IReadOnlyList<RingSegment>? Segments { get => GetValue(SegmentsProperty); set => SetValue(SegmentsProperty, value); }
    public double CapacityMinutes { get => GetValue(CapacityMinutesProperty); set => SetValue(CapacityMinutesProperty, value); }
    public double Diameter { get => GetValue(DiameterProperty); set => SetValue(DiameterProperty, value); }

    static DayRing()
    {
        AffectsRender<DayRing>(SegmentsProperty, CapacityMinutesProperty, DiameterProperty, LiftedIdProperty);
        AffectsMeasure<DayRing>(DiameterProperty);
    }

    public DayRing() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    protected override Size MeasureOverride(Size availableSize) => new(Diameter, Diameter);

    public override void Render(DrawingContext context)
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var scale = Diameter / Brand.Ring.Size;
        var centre = new Point(Bounds.Width / 2, Bounds.Height / 2);
        var radius = Diameter / 2 - Brand.Ring.DoneWidth * scale / 2;
        var segments = Segments ?? Array.Empty<RingSegment>();
        double planned = 0;
        foreach (var s in segments) planned += Math.Max(0, s.Minutes);
        var total = Math.Max(CapacityMinutes, planned);
        var ink = CheckRing.ToColor(Brand.Ink.Value(dark));

        if (total <= 0 || planned <= 0)
        {
            context.DrawEllipse(null, new Pen(new SolidColorBrush(ink, 0.35), Brand.Ring.RemainderWidth, new DashStyle([3, 3], 0)), centre, radius, radius);
            return;
        }

        var gap = Brand.Ring.Gap * scale / radius; // radians
        double angle = -Math.PI / 2;
        foreach (var s in segments)
        {
            if (s.Minutes <= 0) continue;
            var sweep = s.Minutes / total * Math.PI * 2;
            var lifted = LiftedId is not null && s.TaskId is not null && string.Equals(s.TaskId, LiftedId, StringComparison.OrdinalIgnoreCase);
            var width = ((s.Done ? Brand.Ring.DoneWidth : Brand.Ring.OpenWidth) + (lifted ? 3 : 0)) * scale;
            var inset = Math.Min(sweep / 2, gap / 2 + width / 2 / radius);
            var strength = s.Ghost ? 0.4 : s.Done ? 1 : 0.9;
            if (LiftedId is not null && !lifted) strength *= 0.55;
            var colour = new SolidColorBrush(CheckRing.ToColor(s.Colour.Value(dark)), lifted ? 1 : strength);
            DrawArc(context, centre, radius, angle + inset, angle + sweep - inset, new Pen(colour, width, lineCap: PenLineCap.Round));
            angle += sweep;
        }
        var remainder = (total - planned) / total * Math.PI * 2;
        if (remainder > 0.02)
            DrawArc(context, centre, radius, angle + gap, angle + remainder - gap, new Pen(new SolidColorBrush(ink, 0.35), Brand.Ring.RemainderWidth, new DashStyle([3, 3], 0)));
    }

    static void DrawArc(DrawingContext context, Point c, double r, double from, double to, IPen pen)
    {
        if (to <= from) to = from + 0.001;
        var start = new Point(c.X + r * Math.Cos(from), c.Y + r * Math.Sin(from));
        var end = new Point(c.X + r * Math.Cos(to), c.Y + r * Math.Sin(to));
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(start, false);
            g.ArcTo(end, new Size(r, r), 0, to - from > Math.PI, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }
}
