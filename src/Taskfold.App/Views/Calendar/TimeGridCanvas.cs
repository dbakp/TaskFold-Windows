using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views.Rows;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>What the grid needs to know about one day column.</summary>
public sealed record GridDay(DateOnly Day, IReadOnlyList<PlannerTimelineItem> Items, (int Start, int End)? Working);

/// <summary>
/// The hour grid: one or more day columns, working-hours shading, the current-time line and the task blocks laid out in
/// overlap lanes. It owns the pointer work (move, resize, drag out an empty slot) and reports the result as events; the
/// section turns those into writes. The arithmetic is <see cref="TimeGridGeometry"/>.
/// </summary>
public sealed class TimeGridCanvas : Panel
{
    public const double HourHeight = 56;
    /// <summary>Room kept above the first visible hour line so that hour's label (centred on the line) is not cut off at the top of the scroll area.</summary>
    public const double LabelLead = 12;
    public const double Gutter = 62;
    const double EdgeZone = 7, DragThreshold = 4;

    sealed record BlockInfo(PlannerTimelineItem Item, JsonObject? Task, int DayIndex, double Minute, double Length, bool Estimated);
    enum Mode { None, Move, Resize, Slot, Event }

    IReadOnlyList<GridDay> _days = Array.Empty<GridDay>();
    TimeZoneInfo _zone = TimeZoneInfo.Local;
    DateOnly _today;
    readonly Dictionary<Control, BlockInfo> _blocks = new();
    readonly List<(FormattedText Text, double Minute)> _labels = new();
    TextBox? _editor;
    (int Day, int Start, int Minutes)? _editorSlot;
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(30) };

    // Drag state.
    Mode _mode;
    Control? _dragChild;
    BlockInfo? _dragInfo;
    Point _origin;
    bool _dragged;
    int _dragDay;
    double _dragMinute, _dragLength;
    (int Day, double Y0, double Y1)? _slot;
    bool _slotDouble;

    /// <summary>A block was clicked without dragging.</summary>
    public event Action<JsonObject>? Opened;
    /// <summary>A block was dropped on a day and a start minute.</summary>
    public event Action<JsonObject, DateOnly, int>? Moved;
    /// <summary>A block's bottom edge was dragged to a new estimate in minutes.</summary>
    public event Action<JsonObject, int>? Resized;
    /// <summary>A title was entered for a slot (day, start minute, estimate in minutes, text).</summary>
    public event Action<DateOnly, int, int, string>? Created;
    /// <summary>A calendar event block was clicked without dragging (events are read-only).</summary>
    public event Action<PlannerEvent>? EventOpened;
    /// <summary>A day column header area or empty slot was pressed (selects the day).</summary>
    public event Action<DateOnly>? DaySelected;

    sealed class Backdrop(TimeGridCanvas owner) : Control
    {
        public override void Render(DrawingContext context) => owner.Draw(context);
    }

    readonly Backdrop _backdrop;
    void Redraw() => _backdrop.InvalidateVisual();

    public TimeGridCanvas()
    {
        _backdrop = new Backdrop(this);
        Children.Add(_backdrop);
        ClipToBounds = true;
        Focusable = true;
        // Right-click on a task block: the shared task menu (events have their own sheet).
        ContextRequested += (_, e) =>
        {
            if (!e.TryGetPosition(this, out var at) || InfoAt(at, out var child) is not { Task: { } task } || child is null) return;
            TaskMenu.Build(AppHost.Current, [task], task, child, new TaskMenuOptions { Keys = "card", Open = id => Opened?.Invoke(task) }).Open(child);
            e.Handled = true;
        };
        _clock.Tick += (_, _) => Redraw();
        AttachedToVisualTree += (_, _) => _clock.Start();
        DetachedFromVisualTree += (_, _) => _clock.Stop();
        ActualThemeVariantChanged += (_, _) => Redraw();
    }

    public double ColumnWidth => _days.Count == 0 ? 0 : Math.Max(1, (Bounds.Width - Gutter) / _days.Count);

    public void Set(IReadOnlyList<GridDay> days, TimeZoneInfo zone, DateOnly today)
    {
        _days = days; _zone = zone; _today = today;
        CancelEditor();
        Children.Clear(); Children.Add(_backdrop); _blocks.Clear(); _labels.Clear();
        for (var hour = 1; hour < 24; hour++)
            _labels.Add((new FormattedText(TimeFormat.Short(new TimeOnly(hour, 0)), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default), 12, Ui.B("TextSecondary")), hour * 60));
        var host = AppHost.Current;
        for (var d = 0; d < days.Count; d++)
            foreach (var item in days[d].Items)
            {
                if (item.Event is { } calendarEvent)
                {
                    var bounds = PlannerClock.Bounds(days[d].Day, zone);
                    var at = TaskPlanner.WallMinute(PlannerClock.Max(calendarEvent.Start, bounds.Start), days[d].Day, zone);
                    var eventVisual = BuildEvent(calendarEvent, item.RenderLength, zone);
                    _blocks[eventVisual] = new BlockInfo(item, null, d, at, item.RenderLength, true);
                    Children.Add(eventVisual);
                    continue;
                }
                if (item.Block is not { } block) continue;
                var estimated = block.End is not null;
                var minute = TaskPlanner.WallMinute(block.ClippedStart, days[d].Day, zone);
                var info = new BlockInfo(item, block.Task, d, minute, item.RenderLength, estimated);
                var visual = BuildBlock(block.Task, host, estimated, item.RenderLength);
                AddActions(visual, block.Task);
                _blocks[visual] = info;
                Children.Add(visual);
            }
        InvalidateMeasure(); Redraw();
    }

    /// <summary>The brush for a calendar's colour (a hex string); neutral when the calendar has none.</summary>
    internal static IBrush EventBrush(string? color)
        => color is { Length: > 0 } && Color.TryParse(color, out var c) ? new SolidColorBrush(c) : Ui.B("TextTertiary");

    /// <summary>
    /// A read-only calendar event, as on the Mac: a neutral block with a 3pt bar in the calendar's colour, the title, the time range
    /// and (when tall enough) the calendar's name.
    /// </summary>
    static Control BuildEvent(PlannerEvent ev, double length, TimeZoneInfo zone)
    {
        var bar = EventBrush(ev.Color);
        var panel = new Panel { Background = Brushes.Transparent, IsHitTestVisible = true, Cursor = new Cursor(StandardCursorType.Hand) };
        panel.Children.Add(new Rectangle { RadiusX = 6, RadiusY = 6, Fill = Ui.B("Surface"), Stroke = Ui.B("TextTertiary"), StrokeThickness = 1 });
        panel.Children.Add(new Border { Width = 3, Background = bar, CornerRadius = new CornerRadius(6, 0, 0, 6), HorizontalAlignment = HorizontalAlignment.Left });
        var range = CalendarEventText.Range(ev, zone);
        var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Foreground = Ui.B("TextPrimary"), IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(9, 3, 5, 3), TextWrapping = TextWrapping.NoWrap };
        text.Inlines = new Avalonia.Controls.Documents.InlineCollection();
        text.Inlines.Add(new Avalonia.Controls.Documents.Run(ev.Title) { FontWeight = FontWeight.SemiBold });
        var tall = length * HourHeight / 60.0 >= 44;
        if (tall)
        {
            text.Inlines.Add(new Avalonia.Controls.Documents.LineBreak());
            text.Inlines.Add(new Avalonia.Controls.Documents.Run(range) { FontSize = 12, Foreground = Ui.B("TextSecondary") });
            if (length >= 50 && ev.Source.Length > 0)
            {
                text.Inlines.Add(new Avalonia.Controls.Documents.LineBreak());
                text.Inlines.Add(new Avalonia.Controls.Documents.Run(ev.Source) { FontSize = 12, Foreground = Ui.B("TextSecondary") });
            }
        }
        else text.Inlines.Add(new Avalonia.Controls.Documents.Run("  " + range) { FontSize = 12, Foreground = Ui.B("TextSecondary") });
        panel.Children.Add(text);
        ToolTip.SetTip(panel, $"{ev.Title}\n{range}\n{ev.Source}");
        return panel;
    }

    /// <summary>The block's hover layer: a fill and the "..." button (the same menu as a right click), on top of the block so a drag still starts on the block itself.</summary>
    void AddActions(Control block, JsonObject task)
    {
        if (block is not Panel panel) return;
        var actions = TaskCardParts.MoreOnly(() => TaskMenu.Build(AppHost.Current, [task], task, panel, new TaskMenuOptions { Keys = "card", Open = id => Opened?.Invoke(task) }));
        actions.VerticalAlignment = VerticalAlignment.Top; actions.Margin = new Thickness(0, 1, 1, 0);
        var face = new Border { Child = actions, CornerRadius = new CornerRadius(6) };
        face.Classes.Add("hoverRow");
        panel.Children.Add(face);
    }

    static Control BuildBlock(JsonObject task, AppHost host, bool estimated, double length)
    {
        var brush = Ui.ProjectBrush(task, host);
        var title = task.StrOr("title");
        var panel = new Panel { Background = Brushes.Transparent, IsHitTestVisible = true };
        var shape = new Rectangle
        {
            RadiusX = 6, RadiusY = 6, Fill = Ui.Tint(brush, 0.16),
            Stroke = estimated ? Ui.Tint(brush, 0.35) : brush, StrokeThickness = 1, StrokeDashArray = estimated ? null : new Avalonia.Collections.AvaloniaList<double> { 3, 2 },
        };
        panel.Children.Add(shape);
        if (estimated) panel.Children.Add(new Border { Width = 3, Background = brush, CornerRadius = new CornerRadius(6, 0, 0, 6), HorizontalAlignment = HorizontalAlignment.Left });
        var time = Ui.Clock(task);
        var meta = estimated ? Ui.Estimate(task) : "no estimate";
        var done = TaskCardParts.DrawnDone(task);
        var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Foreground = Ui.B(done ? "TextTertiary" : "TextPrimary"), IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(9, 3, 5, 3) };
        text.Inlines = new Avalonia.Controls.Documents.InlineCollection();
        text.Inlines.Add(new Avalonia.Controls.Documents.Run(title) { FontWeight = FontWeight.SemiBold, TextDecorations = done ? TextDecorations.Strikethrough : null });
        var detail = string.Join(" · ", new[] { time, meta }.Where(s => s.Length > 0));
        if (length * HourHeight / 60.0 >= 44) { text.Inlines.Add(new Avalonia.Controls.Documents.LineBreak()); text.Inlines.Add(new Avalonia.Controls.Documents.Run(detail) { FontSize = 12, Foreground = Ui.B("TextSecondary") }); text.TextWrapping = TextWrapping.NoWrap; }
        else text.Inlines.Add(new Avalonia.Controls.Documents.Run("  " + detail) { FontSize = 12, Foreground = Ui.B("TextSecondary") });
        panel.Children.Add(text);
        ToolTip.SetTip(panel, $"{title}\n{detail}");
        return panel;
    }

    // ---- Layout ----

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 800 : availableSize.Width;
        var size = new Size(width, HourHeight * 24);
        foreach (var child in Children) child.Measure(new Size(width, HourHeight * 24));
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var column = _days.Count == 0 ? 0 : (finalSize.Width - Gutter) / _days.Count;
        foreach (var child in Children)
        {
            if (child == _backdrop) { child.Arrange(new Rect(finalSize)); continue; }
            if (child == _editor && _editorSlot is { } slot)
            {
                var r = SlotRect(slot.Day, slot.Start, slot.Minutes, column);
                child.Arrange(r);
                continue;
            }
            if (!_blocks.TryGetValue(child, out var info)) { child.Arrange(new Rect()); continue; }
            var day = info.DayIndex; var minute = info.Minute; var length = info.Length; var lane = info.Item.Lane; var lanes = info.Item.LaneCount;
            if (ReferenceEquals(child, _dragChild) && _dragged)
            {
                day = _dragDay; minute = _dragMinute; length = _dragLength;
                if (_mode == Mode.Resize) day = info.DayIndex;
                if (_mode == Mode.Move) { lane = 0; lanes = 1; }
            }
            var (x, w) = TimeGridGeometry.LaneRect(lane, lanes, column);
            var y = TimeGridGeometry.YOf(minute, HourHeight);
            var h = Math.Max(18, TimeGridGeometry.YOf(length, HourHeight) - 1);
            child.Arrange(new Rect(Gutter + day * column + x, y, w, h));
        }
        return finalSize;
    }

    Rect SlotRect(int day, int start, int minutes, double column)
        => new(Gutter + day * column + 3, TimeGridGeometry.YOf(start, HourHeight), Math.Max(60, column - 8), Math.Max(26, TimeGridGeometry.YOf(minutes, HourHeight) - 1));

    // ---- Drawing ----

    void Draw(DrawingContext context)
    {
        var w = Bounds.Width; var h = Bounds.Height;
        context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));
        if (_days.Count == 0) return;
        var column = ColumnWidth;
        var shade = Ui.B("Tray"); var line = new Pen(Ui.B("Separator"), 1); var faint = new Pen(Ui.Tint(Ui.B("Separator"), 0.5), 1);
        for (var d = 0; d < _days.Count; d++)
        {
            var x = Gutter + d * column;
            var work = _days[d].Working;
            if (work is null) context.DrawRectangle(shade, null, new Rect(x, 0, column, h));
            else
            {
                var top = TimeGridGeometry.YOf(work.Value.Start, HourHeight); var bottom = TimeGridGeometry.YOf(work.Value.End, HourHeight);
                if (top > 0) context.DrawRectangle(shade, null, new Rect(x, 0, column, top));
                if (bottom < h) context.DrawRectangle(shade, null, new Rect(x, bottom, column, h - bottom));
            }
            if (_days[d].Day == _today && _days.Count > 1) context.DrawRectangle(Ui.Tint(Ui.B("Crimson"), 0.035), null, new Rect(x, 0, column, h));
        }
        for (var hour = 1; hour < 24; hour++)
        {
            var y = Math.Round(hour * HourHeight) + 0.5;
            context.DrawLine(line, new Point(Gutter, y), new Point(w, y));
            var y2 = y + HourHeight / 2;
            context.DrawLine(faint, new Point(Gutter + 6, y2), new Point(w, y2));
        }
        for (var d = 0; d < _days.Count; d++)
            context.DrawLine(line, new Point(Gutter + d * column + 0.5, 0), new Point(Gutter + d * column + 0.5, h));
        foreach (var (text, minute) in _labels)
            context.DrawText(text, new Point(Math.Max(2, Gutter - 8 - text.Width), Math.Max(1, TimeGridGeometry.YOf(minute, HourHeight) - text.Height / 2)));

        if (_mode == Mode.Slot && _slot is { } s && _dragged)
        {
            var (start, minutes) = TimeGridGeometry.DraggedSlot(s.Y0, s.Y1, HourHeight);
            var r = SlotRect(s.Day, start, minutes, column);
            context.DrawRectangle(Ui.Tint(Ui.B("Crimson"), 0.12), new Pen(Ui.B("Crimson"), 1), r, 6, 6);
        }

        var now = DateTimeOffset.Now;
        var todayIndex = _days.ToList().FindIndex(d => d.Day == DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, _zone).DateTime));
        if (todayIndex >= 0)
        {
            var y = TimeGridGeometry.YOf(TaskPlanner.WallMinute(now, _days[todayIndex].Day, _zone), HourHeight);
            var crimson = Ui.B("Crimson");
            var x0 = Gutter + todayIndex * column;
            context.DrawLine(new Pen(crimson, 1.5), new Point(x0, y), new Point(x0 + column, y));
            context.DrawEllipse(crimson, null, new Point(x0, y), 4, 4);
        }
    }

    // ---- Pointer ----

    BlockInfo? InfoAt(Point point, out Control? child)
    {
        child = null;
        for (var i = Children.Count - 1; i >= 0; i--)
        {
            var c = Children[i];
            if (_blocks.TryGetValue(c, out var info) && c.Bounds.Contains(point)) { child = c; return info; }
        }
        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(this);
        if (_editor is not null && _editor.Bounds.Contains(p)) return;
        CancelEditor();
        Focus();
        _origin = p; _dragged = false;
        if (InfoAt(p, out var child) is { } info && child is not null)
        {
            if (info.Task is null) { _mode = Mode.Event; _dragInfo = info; e.Pointer.Capture(this); e.Handled = true; return; }
            _dragChild = child; _dragInfo = info;
            _dragDay = info.DayIndex; _dragMinute = info.Minute; _dragLength = info.Length;
            _mode = child.Bounds.Bottom - p.Y <= EdgeZone && info.Item.Block is not null ? Mode.Resize : Mode.Move;
            if (info.Estimated == false && _mode == Mode.Resize) _dragLength = Math.Max(TimeGridGeometry.DefaultLength, info.Length);
        }
        else if (p.X >= Gutter && _days.Count > 0)
        {
            var day = TimeGridGeometry.DayIndexAt(p.X, Gutter, Bounds.Width, _days.Count);
            _mode = Mode.Slot; _slot = (day, p.Y, p.Y); _slotDouble = e.ClickCount >= 2;
            DaySelected?.Invoke(_days[day].Day);
        }
        else return;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var p = e.GetPosition(this);
        if (_mode == Mode.None)
        {
            var hit = InfoAt(p, out var c);
            Cursor = hit?.Task is not null && c is not null && c.Bounds.Bottom - p.Y <= EdgeZone ? new Cursor(StandardCursorType.SizeNorthSouth) : null;
            return;
        }
        if (!_dragged && (Math.Abs(p.X - _origin.X) > DragThreshold || Math.Abs(p.Y - _origin.Y) > DragThreshold)) _dragged = true;
        if (!_dragged) return;
        var column = ColumnWidth;
        switch (_mode)
        {
            case Mode.Move when _dragInfo is { } info:
                _dragDay = TimeGridGeometry.DayIndexAt(p.X, Gutter, Bounds.Width, _days.Count);
                _dragMinute = TimeGridGeometry.MovedStart(info.Minute, info.Length, p.Y - _origin.Y, HourHeight);
                _dragLength = info.Length;
                InvalidateArrange();
                break;
            case Mode.Resize when _dragInfo is { } info:
                _dragMinute = info.Minute;
                _dragLength = TimeGridGeometry.ResizedLength(info.Minute, info.Estimated ? info.Length : Math.Max(TimeGridGeometry.DefaultLength, info.Length), p.Y - _origin.Y, HourHeight);
                InvalidateArrange();
                break;
            case Mode.Slot when _slot is { } s:
                _slot = (s.Day, s.Y0, Math.Clamp(p.Y, 0, Bounds.Height));
                Redraw();
                break;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        var mode = _mode; var info = _dragInfo; var dragged = _dragged;
        _mode = Mode.None; _dragChild = null; _dragInfo = null; _dragged = false;
        e.Pointer.Capture(null);
        if (mode == Mode.None) return;
        if (mode == Mode.Slot && _slot is { } s)
        {
            _slot = null;
            if (dragged || _slotDouble)
            {
                var (start, minutes) = TimeGridGeometry.DraggedSlot(s.Y0, dragged ? s.Y1 : s.Y0, HourHeight);
                BeginCreate(s.Day, start, minutes);
            }
            Redraw();
            return;
        }
        if (mode == Mode.Event) { if (!dragged && info?.Item.Event is { } ev) EventOpened?.Invoke(ev); return; }
        if (info?.Task is not { } task) return;
        if (!dragged) { Opened?.Invoke(task); return; }
        if (mode == Mode.Move) Moved?.Invoke(task, _days[Math.Clamp(_dragDay, 0, _days.Count - 1)].Day, (int)_dragMinute);
        else Resized?.Invoke(task, (int)Math.Round(_dragLength));
        InvalidateArrange();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_mode != Mode.None) { _mode = Mode.None; _dragged = false; _dragChild = null; _slot = null; InvalidateArrange(); Redraw(); }
    }

    // ---- Inline editor ----

    public void BeginCreate(int dayIndex, int start, int minutes)
    {
        CancelEditor();
        _editorSlot = (dayIndex, start, minutes);
        var box = new TextBox
        {
            Watermark = "New task", FontSize = 12.5, Padding = new Thickness(8, 4), MinHeight = 0,
            Background = Ui.B("Surface"), BorderBrush = Ui.B("Crimson"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                var text = box.Text ?? "";
                var slot = _editorSlot;
                CancelEditor();
                if (text.Trim().Length > 0 && slot is { } sl) Created?.Invoke(_days[sl.Day].Day, sl.Start, sl.Minutes, text);
            }
            else if (e.Key == Key.Escape) { e.Handled = true; CancelEditor(); }
        };
        box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() => { if (_editor == box) CancelEditor(); });
        _editor = box;
        Children.Add(box);
        InvalidateArrange();
        Dispatcher.UIThread.Post(() => box.Focus(), DispatcherPriority.Input);
    }

    void CancelEditor()
    {
        if (_editor is null) return;
        Children.Remove(_editor); _editor = null; _editorSlot = null;
        InvalidateArrange();
    }
}
