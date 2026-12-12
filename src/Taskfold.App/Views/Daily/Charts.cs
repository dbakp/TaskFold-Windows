using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>A native-drawn bar chart of daily counts: rest days muted, today in crimson, an optional dashed goal line.</summary>
public sealed class BarChart : Control
{
    public IReadOnlyList<InsightsDay> Days { get; }
    public int? Goal { get; }
    readonly double _height;

    public BarChart(IReadOnlyList<InsightsDay> days, int? goal, double height = 150)
    {
        Days = days; Goal = goal; _height = height;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width, _height);

    public override void Render(DrawingContext context)
    {
        if (Days.Count == 0) return;
        const double labelHeight = 20, top = 20;
        var plotHeight = Bounds.Height - labelHeight - top;
        var max = Math.Max(Math.Max(Days.Max(d => d.Count), Goal ?? 0), 1);
        var gutter = Goal is > 0 ? 52.0 : 0.0; // room at the right for the goal label
        var slot = (Bounds.Width - gutter) / Days.Count;
        var barWidth = Math.Min(28, slot * 0.62);
        var axis = Ui.Brush(this, "Separator");
        var ink = Ui.Brush(this, "TextPrimary");
        var secondary = Ui.Brush(this, "TextSecondary");
        var face = new Typeface(FontFamily.Default);
        context.DrawLine(new Pen(axis, 1), new Point(0, top + plotHeight), new Point(Bounds.Width - gutter, top + plotHeight));

        for (var i = 0; i < Days.Count; i++)
        {
            var d = Days[i];
            var x = i * slot + (slot - barWidth) / 2;
            var h = d.Count == 0 ? 2 : Math.Max(4, d.Count / (double)max * plotHeight);
            var dark = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark;
            var fill = d.IsToday ? Ui.Brush(this, "Crimson") : d.Rest ? Ui.Brush(this, "SurfaceSunken") : Ui.Brush(this, "Crimson", d.Count == 0 ? 0.15 : dark ? 0.55 : 0.42);
            context.DrawRectangle(fill, d.Rest ? new Pen(axis, 1) : null, new Rect(x, top + plotHeight - h, barWidth, h), 4, 4);
            if (Days.Count <= 14 && d.Count > 0)
            {
                var count = Text(d.Count.ToString(CultureInfo.InvariantCulture), 12, d.IsToday ? ink : secondary, face);
                context.DrawText(count, new Point(x + (barWidth - count.Width) / 2, top + plotHeight - h - 18));
            }
            if (Days.Count <= 8 || i % 7 == Days.Count % 7 || i == Days.Count - 1 && Days.Count <= 14)
            {
                var label = Days.Count <= 8 ? d.Date.ToString("ddd", CultureInfo.InvariantCulture)[..1] : d.Date.ToString("d MMM", CultureInfo.InvariantCulture);
                var t = Text(label, 12, d.IsToday ? Ui.Brush(this, "Crimson") : secondary, face);
                context.DrawText(t, new Point(Math.Clamp(i * slot + slot / 2 - t.Width / 2, 0, Bounds.Width - gutter - t.Width), top + plotHeight + 3));
            }
        }
        if (Goal is { } g && g > 0)
        {
            var y = top + plotHeight - g / (double)max * plotHeight;
            context.DrawLine(new Pen(Ui.Brush(this, "Crimson", 0.7), 1), new Point(0, y), new Point(Bounds.Width - gutter + 4, y));
            var goalLabel = Text($"Goal {g}", 12, Ui.Brush(this, "Crimson"), face);
            context.DrawText(goalLabel, new Point(Bounds.Width - goalLabel.Width, Math.Max(0, y - goalLabel.Height / 2)));
        }
    }

    static FormattedText Text(string s, double size, IBrush brush, Typeface face) => new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, size, brush);
}

/// <summary>A ring gauge from 0 to 1 with the value in the middle.</summary>
public sealed class ArcGauge : Control
{
    readonly double _value; readonly string _center; readonly string _caption; readonly double _size;

    public ArcGauge(double value, string center, string caption, double size = 92)
    {
        _value = Math.Clamp(value, 0, 1); _center = center; _caption = caption; _size = size;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(_size, _size);

    public override void Render(DrawingContext context)
    {
        var c = new Point(_size / 2, _size / 2);
        var r = _size / 2 - 5;
        context.DrawEllipse(null, new Pen(Ui.Brush(this, "SurfaceSunken"), 7), c, r, r);
        if (_value > 0.001)
        {
            var geometry = new StreamGeometry();
            var end = -Math.PI / 2 + Math.Min(_value, 0.9999) * Math.PI * 2;
            using (var g = geometry.Open())
            {
                g.BeginFigure(new Point(c.X, c.Y - r), false);
                g.ArcTo(new Point(c.X + r * Math.Cos(end), c.Y + r * Math.Sin(end)), new Size(r, r), 0, _value > 0.5, SweepDirection.Clockwise);
                g.EndFigure(false);
            }
            context.DrawGeometry(null, new Pen(Ui.Brush(this, "Crimson"), 7, lineCap: PenLineCap.Round), geometry);
        }
        var face = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
        var big = new FormattedText(_center, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, _size * 0.3, Ui.Brush(this, "TextPrimary"));
        var small = new FormattedText(_caption, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default), 12, Ui.Brush(this, "TextSecondary"));
        context.DrawText(big, new Point(c.X - big.Width / 2, c.Y - big.Height / 2 - 4));
        context.DrawText(small, new Point(c.X - small.Width / 2, c.Y + big.Height / 2 - 7));
    }
}

/// <summary>A thin horizontal progress bar.</summary>
public sealed class ProgressBar2 : Control
{
    readonly double _fraction; readonly string _fillKey;
    public ProgressBar2(double fraction, string fillKey = "Crimson") { _fraction = Math.Clamp(fraction, 0, 1); _fillKey = fillKey; Height = 6; ActualThemeVariantChanged += (_, _) => InvalidateVisual(); }
    public override void Render(DrawingContext context)
    {
        context.DrawRectangle(Ui.Brush(this, "SurfaceSunken"), null, new Rect(0, 0, Bounds.Width, Bounds.Height), 3, 3);
        if (_fraction > 0) context.DrawRectangle(Ui.Brush(this, _fillKey), null, new Rect(0, 0, Math.Max(6, Bounds.Width * _fraction), Bounds.Height), 3, 3);
    }
}
