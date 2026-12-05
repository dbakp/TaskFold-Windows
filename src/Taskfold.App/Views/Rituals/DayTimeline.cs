using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Models;
using Taskfold.Core;

namespace Taskfold.App.Views.Rituals;

/// <summary>
/// A compact read-mostly day: the working-hours window, calendar events, timed tasks and the proposal as dashed ghost blocks.
/// The vertical axis is elapsed real time, so a daylight-saving day is drawn honestly (64 pt per hour like the Mac).
/// </summary>
static class DayTimeline
{
    const double HourHeight = 48, Gutter = 46;

    public static Control Make(DateOnly day, IReadOnlyList<JsonObject> tasks, IReadOnlyList<PlannerEvent> events, WorkingHours? hours, TimeZoneInfo zone, ISet<string>? ghostIds = null)
    {
        ghostIds ??= new HashSet<string>();
        var timed = tasks.Where(t => DayPlan.IsTimed(t, zone) && Row.Completed(t) == false).ToList();
        var blocks = TaskPlanner.Blocks(timed, day, zone);
        var items = PlannerTimelineItem.Layout(blocks, events, day, zone);
        var bounds = PlannerClock.Bounds(day, zone);
        var window = hours?.Interval(day, zone);
        double Minute(DateTimeOffset t) => (t - bounds.Start).TotalSeconds / 60;
        double lower = window is { } w ? Minute(w.Start) : 9 * 60, upper = window is { } w2 ? Minute(w2.End) : 17 * 60;
        foreach (var item in items) { lower = Math.Min(lower, item.Minute); upper = Math.Max(upper, item.Minute + Math.Max(item.Length, 30)); }
        var start = Math.Floor(lower / 60) * 60; var end = Math.Max(start + 120, Math.Ceiling(upper / 60) * 60);
        var ppm = HourHeight / 60;
        var canvas = new Canvas { Height = (end - start) * ppm, ClipToBounds = true };
        var chrome = new Border { CornerRadius = new CornerRadius(10) }.Fill("Tray");
        canvas.Children.Add(chrome);
        var body = new Grid { Children = { canvas } };
        Border? windowBand = null;
        if (window is { } win)
        {
            windowBand = new Border { Height = (Minute(win.End) - Minute(win.Start)) * ppm }.Fill("Cell");
            Canvas.SetTop(windowBand, (Minute(win.Start) - start) * ppm);
            canvas.Children.Add(windowBand);
        }
        var lines = new List<(Border Line, double Y)>();
        for (var m = start; m < end; m += 60)
        {
            var y = (m - start) * ppm;
            var line = new Border { Height = 1 }.Fill("Separator"); Canvas.SetTop(line, y);
            var label = Kit.Text(Clock((int)(m / 60) % 24 * 60), "badge").Ink("TextTertiary"); label.Width = Gutter - 8; label.TextAlignment = TextAlignment.Right;
            Canvas.SetTop(label, Math.Max(2, y - 7));
            canvas.Children.Add(line); canvas.Children.Add(label); lines.Add((line, y));
        }
        var blockViews = new List<(Control View, PlannerTimelineItem Item)>();
        foreach (var item in items)
        {
            var view = Block(item, ghostIds, zone, item.Length * ppm < 40);
            view.Height = Math.Max(20, item.Length * ppm - 2);
            Canvas.SetTop(view, (item.Minute - start) * ppm);
            canvas.Children.Add(view); blockViews.Add((view, item));
        }
        canvas.SizeChanged += (_, e) =>
        {
            var width = Math.Max(1, e.NewSize.Width - Gutter);
            chrome.Width = e.NewSize.Width; chrome.Height = e.NewSize.Height;
            if (windowBand is not null) { windowBand.Width = width; Canvas.SetLeft(windowBand, Gutter); }
            foreach (var (line, _) in lines) { line.Width = width; Canvas.SetLeft(line, Gutter); }
            foreach (var (view, item) in blockViews)
            {
                var lane = width / Math.Max(1, item.LaneCount);
                view.Width = Math.Max(20, lane - 4);
                Canvas.SetLeft(view, Gutter + lane * item.Lane + 1);
            }
        };
        return body;
    }

    static string Clock(int minute) => $"{minute / 60:00}:{minute % 60:00}";

    static Control Block(PlannerTimelineItem item, ISet<string> ghosts, TimeZoneInfo zone, bool compact)
    {
        string time(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        if (item.Event is { } ev)
        {
            var box = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3), ClipToBounds = true,
                Child = compact ? Kit.Row(8, Kit.Text(ev.Title, "chip").Ink("TextPrimary"), Kit.Text(time(ev.Start) + "–" + time(ev.End), "badge").Ink("TextSecondary"))
                    : Kit.Stack(0, Kit.Text(ev.Title, "chip").Ink("TextPrimary"), Kit.Text(time(ev.Start) + "–" + time(ev.End), "badge").Ink("TextSecondary")) }.Fill("SurfaceSunken");
            return box;
        }
        var task = item.Block!.Task;
        var ghost = ghosts.Contains(task.Id());
        var project = RitualData.Project(task.Str("project_id"));
        var brush = ShellModel.ProjectBrush(project);
        var end = item.Block.End is { } e ? "–" + time(e) : "";
        var titleText = Kit.Text(task.StrOr("title"), "chip").Ink("TextPrimary");
        var timeText = Kit.Text(time(item.Block.Start) + (ghost ? "" : end), "badge").Ink("TextSecondary");
        Control text = compact ? Kit.Row(8, titleText, timeText) : Kit.Stack(0, titleText, timeText);
        var layer = new Grid();
        if (ghost)
        {
            layer.Children.Add(new Rectangle { RadiusX = 6, RadiusY = 6, Fill = Tint(brush, 0.14), Stroke = brush, StrokeThickness = 1.4, StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 3, 3 } });
        }
        else
        {
            layer.Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = Tint(brush, 0.18) });
            layer.Children.Add(new Border { Width = 3, HorizontalAlignment = HorizontalAlignment.Left, Background = brush, CornerRadius = new CornerRadius(2) });
        }
        layer.Children.Add(new Border { Padding = new Thickness(ghost ? 8 : 10, 3, 6, 3), Child = text, ClipToBounds = true });
        return layer;
    }

    static IBrush Tint(IBrush brush, double opacity)
        => brush is ISolidColorBrush s ? new SolidColorBrush(s.Color, opacity) : brush;
}
