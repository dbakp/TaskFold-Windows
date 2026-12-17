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
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views.Rows;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>What a block's menu and keys ask the section to do (the Mac's block menu: 15 minutes earlier / later, add / remove 15 minutes, Move to all day, Schedule…).</summary>
public enum GridBlockAction { Earlier, Later, Longer, Shorter, AllDay, Schedule, Complete }

/// <summary>A proposed block of Schedule my day, drawn dashed on the grid until it is applied.</summary>
public sealed record GridGhost(string TaskId, string Title, string Meta, IBrush Brush, DateTimeOffset Start, int Minutes, bool Flagged);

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
    enum Mode { None, Move, Resize, Slot, Event, Ghost }
    sealed record GhostInfo(GridGhost Ghost, double Minute);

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
    GhostInfo? _dragGhost;

    // The block (or proposed block) the keys act on; it outlives the control, which is rebuilt after every edit.
    static string? s_selected, s_selectedGhost;
    readonly Dictionary<Control, GhostInfo> _ghostViews = new();
    readonly Dictionary<Control, Rectangle> _outlines = new();
    readonly Dictionary<Control, string> _ghostOutlineIds = new();
    (int Day, int Minute, int Length)? _preview;
    readonly Preview _previewVisual;

    /// <summary>The grid that is on screen (the one a chip or a day-panel row can be dropped on), or null.</summary>
    public static TimeGridCanvas? Current { get; private set; }
    public static void ResetSelection() { s_selected = null; s_selectedGhost = null; }
    /// <summary>The menu a block's right click opened last (for the self test, which cannot read a popup).</summary>
    internal static ContextMenu? LastMenu;
    /// <summary>The proposed blocks on this grid with their visuals (for the self test).</summary>
    internal IEnumerable<(string Id, Control View)> GhostViews => _ghostViews.Select(kv => (kv.Value.Ghost.TaskId, kv.Key));
    public string? SelectedTaskId => s_selected;
    public string? SelectedGhostId => s_selectedGhost;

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
    /// <summary>An empty slot was clicked (day, start minute): the Mac opens "Schedule a task" for that time.</summary>
    public event Action<DateOnly, int>? SlotClicked;
    /// <summary>An action from a block's menu or keys.</summary>
    public event Action<JsonObject, GridBlockAction>? BlockAction;
    /// <summary>A task from outside the grid (an all-day chip, a day-panel row) was dropped on a day and a start minute.</summary>
    public event Action<JsonObject, DateOnly, int>? Dropped;
    /// <summary>A proposed block was selected, dragged to a start (5-minute steps), nudged by minutes or taken out.</summary>
    public event Action<string>? GhostSelected;
    public event Action<string, DateTimeOffset>? GhostMoved;
    public event Action<string, int>? GhostNudged;
    public event Action<string>? GhostRemoved;

    sealed class Backdrop(TimeGridCanvas owner) : Control
    {
        public override void Render(DrawingContext context) => owner.Draw(context);
    }

    /// <summary>The drop preview, on top of everything: a dashed block where a dragged task would land, with its start time.</summary>
    sealed class Preview(TimeGridCanvas owner) : Control
    {
        public override void Render(DrawingContext context) => owner.DrawPreview(context);
    }

    readonly Backdrop _backdrop;
    void Redraw() => _backdrop.InvalidateVisual();

    public TimeGridCanvas()
    {
        _backdrop = new Backdrop(this);
        _previewVisual = new Preview(this) { IsHitTestVisible = false };
        Children.Add(_backdrop);
        Children.Add(_previewVisual);
        ClipToBounds = true;
        Focusable = true;
        // Right-click on a task block: the shared task menu with the block's own items (events have their own sheet).
        ContextRequested += (_, e) =>
        {
            if (!e.TryGetPosition(this, out var at) || InfoAt(at, out var child) is not { Task: { } task } || child is null) return;
            Select(task.Id());
            var menu = TaskMenu.Build(AppHost.Current, [task], task, child, BlockMenu(task));
            LastMenu = menu;
            menu.Open(child);
            e.Handled = true;
        };
        _clock.Tick += (_, _) => Redraw();
        AttachedToVisualTree += (_, _) => { _clock.Start(); Current = this; };
        DetachedFromVisualTree += (_, _) => { _clock.Stop(); if (Current == this) Current = null; };
        ActualThemeVariantChanged += (_, _) => Redraw();
    }

    public double ColumnWidth => _days.Count == 0 ? 0 : Math.Max(1, (Bounds.Width - Gutter) / _days.Count);

    public void Set(IReadOnlyList<GridDay> days, TimeZoneInfo zone, DateOnly today)
    {
        _days = days; _zone = zone; _today = today;
        CancelEditor();
        Children.Clear(); Children.Add(_backdrop); _blocks.Clear(); _labels.Clear(); _ghostViews.Clear(); _outlines.Clear(); _ghostOutlineIds.Clear();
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
                if (visual is Panel shown)
                {
                    var outline = new Rectangle { RadiusX = 6, RadiusY = 6, Stroke = Ui.B("Crimson"), StrokeThickness = 2, IsHitTestVisible = false, IsVisible = s_selected == block.Task.Id() };
                    shown.Children.Add(outline); _outlines[visual] = outline;
                }
                _blocks[visual] = info;
                Children.Add(visual);
            }
        Children.Add(_previewVisual);
        InvalidateMeasure(); Redraw();
    }

    /// <summary>Shows Schedule my day's proposal as dashed ghost blocks (call after <see cref="Set"/>; an empty list takes them away).</summary>
    public void SetGhosts(IReadOnlyList<GridGhost> ghosts)
    {
        foreach (var old in _ghostViews.Keys.ToList()) Children.Remove(old);
        _ghostViews.Clear();
        Children.Remove(_previewVisual);
        foreach (var ghost in ghosts)
        {
            var visual = BuildGhost(ghost, s_selectedGhost == ghost.TaskId);
            var day = _days.Count > 0 ? _days[0].Day : _today;
            _ghostViews[visual] = new GhostInfo(ghost, TaskPlanner.WallMinute(ghost.Start, day, _zone));
            Children.Add(visual);
        }
        Children.Add(_previewVisual);
        InvalidateMeasure(); InvalidateArrange(); Redraw();
    }

    static Control BuildGhost(GridGhost ghost, bool selected)
    {
        var panel = new Panel { Background = Brushes.Transparent, IsHitTestVisible = true, Cursor = new Cursor(StandardCursorType.SizeAll), Tag = ghost.TaskId };
        var edge = ghost.Flagged ? Ui.B("Caution") : ghost.Brush;
        panel.Children.Add(new Rectangle
        {
            RadiusX = 6, RadiusY = 6, Fill = Ui.Tint(ghost.Brush, 0.14), Stroke = selected ? Ui.B("Crimson") : edge, StrokeThickness = selected ? 2 : 1.4,
            StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 3, 3 },
        });
        var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, FontSize = 12, Foreground = Ui.B("TextPrimary"), IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 3, 5, 3), TextWrapping = TextWrapping.NoWrap };
        text.Inlines = new Avalonia.Controls.Documents.InlineCollection();
        text.Inlines.Add(new Avalonia.Controls.Documents.Run(ghost.Title) { FontWeight = FontWeight.SemiBold });
        if (ghost.Minutes * HourHeight / 60.0 >= 44) { text.Inlines.Add(new Avalonia.Controls.Documents.LineBreak()); text.Inlines.Add(new Avalonia.Controls.Documents.Run(ghost.Meta) { FontSize = 12, Foreground = Ui.B("TextSecondary") }); }
        else text.Inlines.Add(new Avalonia.Controls.Documents.Run("  " + ghost.Meta) { FontSize = 12, Foreground = Ui.B("TextSecondary") });
        panel.Children.Add(text);
        ToolTip.SetTip(panel, $"Proposed: {ghost.Title}\n{ghost.Meta}\nDrag to move. Up and Down move it 15 minutes. Delete takes it out.");
        Avalonia.Automation.AutomationProperties.SetName(panel, $"Proposed, {ghost.Title}, {ghost.Meta}");
        return panel;
    }

    /// <summary>Marks a task block as the one the keys act on.</summary>
    public void Select(string? taskId)
    {
        s_selected = taskId; s_selectedGhost = null;
        foreach (var (visual, outline) in _outlines) outline.IsVisible = _blocks.TryGetValue(visual, out var info) && info.Task?.Id() == taskId && taskId is not null;
        RefreshGhostSelection();
    }

    /// <summary>Marks a proposed block as the one the keys act on.</summary>
    public void SelectGhost(string? taskId)
    {
        s_selectedGhost = taskId; s_selected = null;
        foreach (var outline in _outlines.Values) outline.IsVisible = false;
        RefreshGhostSelection();
    }

    void RefreshGhostSelection()
    {
        foreach (var (visual, info) in _ghostViews)
            if (visual is Panel { Children.Count: > 0 } p && p.Children[0] is Rectangle r)
            {
                var on = info.Ghost.TaskId == s_selectedGhost;
                r.Stroke = on ? Ui.B("Crimson") : info.Ghost.Flagged ? Ui.B("Caution") : info.Ghost.Brush; r.StrokeThickness = on ? 2 : 1.4;
            }
    }

    /// <summary>The block's right-click and "…" menu: the shared task menu plus the Mac's block items (Schedule…, 15 minutes earlier / later, add / remove 15 minutes, Move to all day).</summary>
    TaskMenuOptions BlockMenu(JsonObject task) => new()
    {
        Keys = "card", Open = id => Opened?.Invoke(task),
        Planning = () => BlockItems(task),
    };

    IEnumerable<object> BlockItems(JsonObject task)
    {
        var live = AppHost.Current.Find("tasks", task.Id()) ?? task;
        if (live.Bool("completed")) yield break;
        yield return new Separator();
        MenuItem Item(string header, GridBlockAction action, Key? key = null, KeyModifiers mods = KeyModifiers.None)
        {
            var item = new MenuItem { Header = header };
            if (key is { } k) item.InputGesture = new KeyGesture(k, mods);
            item.Click += (_, _) => BlockAction?.Invoke(live, action);
            return item;
        }
        yield return Item("Schedule…", GridBlockAction.Schedule);
        yield return Item("15 minutes earlier", GridBlockAction.Earlier, Key.Up);
        yield return Item("15 minutes later", GridBlockAction.Later, Key.Down);
        if (Row.DurationMinutes(live) is not null)
        {
            yield return Item("Add 15 minutes", GridBlockAction.Longer, Key.Down, KeyModifiers.Shift);
            yield return Item("Remove 15 minutes", GridBlockAction.Shorter, Key.Up, KeyModifiers.Shift);
        }
        yield return Item("Move to all day", GridBlockAction.AllDay, Key.Delete);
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
        var actions = TaskCardParts.MoreOnly(() => TaskMenu.Build(AppHost.Current, [task], task, panel, BlockMenu(task)));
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
            if (child == _backdrop || child == _previewVisual) { child.Arrange(new Rect(finalSize)); continue; }
            if (_ghostViews.TryGetValue(child, out var ghost))
            {
                var gm = ReferenceEquals(child, _dragChild) && _dragged ? _dragMinute : ghost.Minute;
                child.Arrange(new Rect(Gutter + 3, TimeGridGeometry.YOf(gm, HourHeight), Math.Max(20, column - 8), Math.Max(18, TimeGridGeometry.YOf(ghost.Ghost.Minutes, HourHeight) - 1)));
                continue;
            }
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

    void DrawPreview(DrawingContext context)
    {
        if (_preview is not { } p || _days.Count == 0) return;
        var column = ColumnWidth;
        var r = SlotRect(p.Day, p.Minute, p.Length, column);
        context.DrawRectangle(Ui.Tint(Ui.B("Crimson"), 0.14), new Pen(Ui.B("Crimson"), 1.5, new DashStyle([3, 2], 0)), r, 6, 6);
        var label = new FormattedText(TimeFormat.Short(TimeOnly.FromTimeSpan(TimeSpan.FromMinutes(p.Minute % 1440))), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), 12, Ui.B("Crimson"));
        context.DrawText(label, new Point(r.X + 8, r.Y + 3));
    }

    // ---- Dropping a task from outside the grid (an all-day chip, a day-panel row) ----

    /// <summary>Whether a point of this grid is inside the visible part of its scroll area (not under the all-day lane, the header or the day panel).</summary>
    bool Visible(Point at)
    {
        if (this.FindAncestorOfType<ScrollViewer>() is not { } scroll) return new Rect(Bounds.Size).Contains(at);
        return this.TranslatePoint(at, scroll) is { } q && q.X >= 0 && q.Y >= 0 && q.X <= scroll.Bounds.Width && q.Y <= scroll.Bounds.Height;
    }

    (int Day, int Minute, int Length)? Landing(JsonObject task, Point at)
    {
        if (_days.Count == 0 || at.X < Gutter || !Visible(at)) return null;
        var length = Row.DurationMinutes(task) ?? TimeGridGeometry.DefaultLength;
        var minute = (int)Math.Clamp(TimeGridGeometry.Snap(TimeGridGeometry.MinuteAt(at.Y, HourHeight)), 0, Math.Max(0, TimeGridGeometry.DayMinutes - Math.Max(length, TimeGridGeometry.MinLength)));
        return (TimeGridGeometry.DayIndexAt(at.X, Gutter, Bounds.Width, _days.Count), minute, length);
    }

    /// <summary>A dragged task is over the grid at <paramref name="at"/> (this control's coordinates): shows where it would land. False when it is not over the grid.</summary>
    public bool ExternalHover(JsonObject task, Point at)
    {
        var landing = Landing(task, at);
        if (this.FindAncestorOfType<ScrollViewer>() is { } scroll && this.TranslatePoint(at, scroll) is { } q && q.X >= 0 && q.X <= scroll.Bounds.Width)
        {
            // Near the top or bottom edge of the visible hours the grid scrolls along, so a slot out of view can be reached.
            if (q.Y >= -24 && q.Y < 28) scroll.Offset = new Vector(scroll.Offset.X, Math.Max(0, scroll.Offset.Y - 14));
            else if (q.Y > scroll.Bounds.Height - 28 && q.Y <= scroll.Bounds.Height + 24) scroll.Offset = new Vector(scroll.Offset.X, Math.Min(Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height), scroll.Offset.Y + 14));
        }
        if (_preview != landing) { _preview = landing; _previewVisual.InvalidateVisual(); }
        return landing is not null;
    }

    /// <summary>Where the preview is now: day index, start minute and length (for a test or a caller that needs it).</summary>
    public (int Day, int Minute, int Length)? PreviewSlot => _preview;

    /// <summary>The dragged task was released at <paramref name="at"/>: raises <see cref="Dropped"/> when that is over the grid. False when it was not.</summary>
    public bool ExternalDrop(JsonObject task, Point at)
    {
        var landing = Landing(task, at);
        ExternalCancel();
        if (landing is not { } l) return false;
        Dropped?.Invoke(task, _days[Math.Clamp(l.Day, 0, _days.Count - 1)].Day, l.Minute);
        return true;
    }

    public void ExternalCancel()
    {
        if (_preview is null) return;
        _preview = null; _previewVisual.InvalidateVisual();
    }

    // ---- Keys ----

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _editor is not null) return;
        var up = e.Key == Key.Up; var down = e.Key == Key.Down;
        var remove = e.Key is Key.Delete or Key.Back;
        if (s_selectedGhost is { } ghost && _ghostViews.Values.Any(g => g.Ghost.TaskId == ghost))
        {
            if ((up || down) && e.KeyModifiers == KeyModifiers.None) { GhostNudged?.Invoke(ghost, up ? -15 : 15); e.Handled = true; }
            else if (remove) { GhostRemoved?.Invoke(ghost); e.Handled = true; }
            return;
        }
        if (s_selected is not { } id || _blocks.Values.FirstOrDefault(b => b.Task?.Id() == id)?.Task is not { } task) return;
        if (AppHost.Current.Find("tasks", id) is { } live) task = live;
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None) { Opened?.Invoke(task); e.Handled = true; return; }
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None) { BlockAction?.Invoke(task, GridBlockAction.Complete); e.Handled = true; return; }
        if (task.Bool("completed")) return;
        if ((up || down) && e.KeyModifiers == KeyModifiers.None) { BlockAction?.Invoke(task, up ? GridBlockAction.Earlier : GridBlockAction.Later); e.Handled = true; }
        else if ((up || down) && e.KeyModifiers == KeyModifiers.Shift) { BlockAction?.Invoke(task, up ? GridBlockAction.Shorter : GridBlockAction.Longer); e.Handled = true; }
        else if (remove && e.KeyModifiers == KeyModifiers.None) { BlockAction?.Invoke(task, GridBlockAction.AllDay); e.Handled = true; }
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

    GhostInfo? GhostAt(Point point, out Control? child)
    {
        child = null;
        foreach (var (view, info) in _ghostViews) if (view.Bounds.Contains(point)) { child = view; return info; }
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
        if (GhostAt(p, out var ghostView) is { } ghostInfo && ghostView is not null)
        {
            _mode = Mode.Ghost; _dragChild = ghostView; _dragGhost = ghostInfo; _dragMinute = ghostInfo.Minute;
            SelectGhost(ghostInfo.Ghost.TaskId); GhostSelected?.Invoke(ghostInfo.Ghost.TaskId);
        }
        else if (InfoAt(p, out var child) is { } info && child is not null)
        {
            if (info.Task is not null) Select(info.Task.Id());
            if (info.Task is null) { _mode = Mode.Event; _dragInfo = info; e.Pointer.Capture(this); e.Handled = true; return; }
            _dragChild = child; _dragInfo = info;
            _dragDay = info.DayIndex; _dragMinute = info.Minute; _dragLength = info.Length;
            _mode = child.Bounds.Bottom - p.Y <= EdgeZone && info.Item.Block is not null ? Mode.Resize : Mode.Move;
            if (info.Estimated == false && _mode == Mode.Resize) _dragLength = Math.Max(TimeGridGeometry.DefaultLength, info.Length);
        }
        else if (p.X >= Gutter && _days.Count > 0)
        {
            var day = TimeGridGeometry.DayIndexAt(p.X, Gutter, Bounds.Width, _days.Count);
            _mode = Mode.Slot; _slot = (day, p.Y, p.Y);
            if (s_selected is not null || s_selectedGhost is not null) { var keepGhost = s_selectedGhost; Select(null); if (keepGhost is not null) SelectGhost(keepGhost); }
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
            case Mode.Ghost when _dragGhost is { } ghost:
                // Proposed blocks snap to 5 minutes, as on the Mac; the plan clamps them into working hours when released.
                _dragMinute = Math.Clamp(TimeGridGeometry.Snap(ghost.Minute + (p.Y - _origin.Y) / HourHeight * 60.0, 5), 0, TimeGridGeometry.DayMinutes - ghost.Ghost.Minutes);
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
        var mode = _mode; var info = _dragInfo; var dragged = _dragged; var ghost = _dragGhost; var ghostMinute = _dragMinute;
        _mode = Mode.None; _dragChild = null; _dragInfo = null; _dragged = false; _dragGhost = null;
        e.Pointer.Capture(null);
        if (mode == Mode.None) return;
        if (mode == Mode.Ghost)
        {
            if (dragged && ghost is not null)
            {
                var day = _days.Count > 0 ? _days[0].Day : _today;
                GhostMoved?.Invoke(ghost.Ghost.TaskId, TimeGridGeometry.InstantOf(day, (int)ghostMinute, _zone));
            }
            InvalidateArrange();
            return;
        }
        if (mode == Mode.Slot && _slot is { } s)
        {
            _slot = null;
            if (dragged)
            {
                var (start, minutes) = TimeGridGeometry.DraggedSlot(s.Y0, s.Y1, HourHeight);
                BeginCreate(s.Day, start, minutes);
            }
            else SlotClicked?.Invoke(_days[Math.Clamp(s.Day, 0, _days.Count - 1)].Day, TimeGridGeometry.SnapDown(TimeGridGeometry.MinuteAt(s.Y0, HourHeight)));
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
        if (_mode != Mode.None) { _mode = Mode.None; _dragged = false; _dragChild = null; _dragGhost = null; _slot = null; InvalidateArrange(); Redraw(); }
    }

    // ---- Inline editor ----

    /// <summary>
    /// The "New task" box drawn over a slot, kept across rebuilds of the calendar: any data change (a sync, the activity read, a write) builds a new
    /// grid, and the box used to vanish under the person's typing. The new grid opens it again (<see cref="ReopenDraft"/>) with the same text and caret.
    /// </summary>
    internal static (DateOnly Day, int Start, int Minutes, string Text, int Caret)? Draft;

    /// <summary>Opens the kept "New task" box again on this grid, if its day is shown.</summary>
    public void ReopenDraft()
    {
        if (Draft is not { } d) return;
        var index = _days.ToList().FindIndex(g => g.Day == d.Day);
        if (index >= 0) BeginCreate(index, d.Start, d.Minutes, d.Text, d.Caret);
    }

    public void BeginCreate(int dayIndex, int start, int minutes, string text = "", int caret = 0)
    {
        CancelEditor();
        _editorSlot = (dayIndex, start, minutes);
        var day = _days[dayIndex].Day;
        var box = new TextBox
        {
            Text = text,
            Watermark = "New task", FontSize = 12.5, Padding = new Thickness(8, 4), MinHeight = 0,
            Background = Ui.B("Surface"), BorderBrush = Ui.B("Crimson"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                var typed = box.Text ?? "";
                var slot = _editorSlot;
                CancelEditor();
                if (typed.Trim().Length > 0 && slot is { } sl) Created?.Invoke(_days[sl.Day].Day, sl.Start, sl.Minutes, typed);
            }
            else if (e.Key == Key.Escape) { e.Handled = true; CancelEditor(); }
        };
        void Remember() { if (_editor == box && TopLevel.GetTopLevel(box) is not null) Draft = (day, start, minutes, box.Text ?? "", box.CaretIndex); }
        box.TextChanged += (_, _) => Remember();
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.CaretIndexProperty) Remember(); };
        // A box taken away by a rebuild of the calendar is not a click-away: the new grid opens it again.
        box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() => { if (_editor == box && TopLevel.GetTopLevel(box) is not null && !box.IsKeyboardFocusWithin) CancelEditor(); });
        _editor = box;
        Draft = (day, start, minutes, text, caret);
        Children.Add(box);
        InvalidateArrange();
        Dispatcher.UIThread.Post(() =>
        {
            if (_editor != box || TopLevel.GetTopLevel(box) is null) return;
            box.Focus();
            box.CaretIndex = Math.Clamp(caret, 0, (box.Text ?? "").Length);
        }, DispatcherPriority.Input);
    }

    void CancelEditor()
    {
        if (_editor is null) return;
        Draft = null;
        Children.Remove(_editor); _editor = null; _editorSlot = null;
        InvalidateArrange();
    }
}
