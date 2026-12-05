using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>
/// The Mac's multi-day calendar (3 days, 5 days, week): one card column per day, no hour grid. A column has a header (weekday,
/// date, open count) and the day's task cards in the column order of <see cref="CalendarColumns"/>. A click selects the card's day,
/// a double click opens the task, a drag to another column reschedules (the day and its order), and a period wider than the
/// window scrolls sideways. Sizing, ordering and the write of a drop are Core; this class is the drawing and the pointer.
/// </summary>
public sealed class DayColumnsView : UserControl
{
    const double DragThreshold = 5;

    static string? s_selectedTask;

    readonly AppHost _host;
    readonly IReadOnlyList<CalendarColumns.Column> _columns;
    readonly IReadOnlyList<JsonObject> _allTasks;
    readonly Action<DateOnly> _select;
    readonly Action<JsonObject> _open;
    readonly Func<JsonObject, DateOnly, Task> _drop;
    readonly Border _holder = new();
    readonly Dictionary<int, Border> _fills = new();
    CalendarColumns.Fit _fit;
    Grid? _grid;
    double _builtFor = -1;

    // Drag state.
    JsonObject? _dragTask;
    Control? _dragCard;
    Point _origin;
    bool _dragging;
    int? _target;

    public DayColumnsView(AppHost host, IReadOnlyList<DateOnly> days, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> viewOrders, DateOnly selected,
        Action<DateOnly> select, Action<JsonObject> open, Func<JsonObject, DateOnly, Task> drop)
    {
        _host = host; _select = select; _open = open; _drop = drop;
        _allTasks = tasks.Where(t => !t.Bool("is_heading")).ToList();
        _columns = CalendarColumns.Build(days, _allTasks, viewOrders, host.Today, selected, host.ZoneId);
        Content = _holder;
        Rebuild(900);
        SizeChanged += (_, e) => { if (e.NewSize.Width > 0 && Math.Abs(e.NewSize.Width - _builtFor) > 0.5) Rebuild(e.NewSize.Width); };
        ActualThemeVariantChanged += (_, _) => Rebuild(_builtFor);
    }

    /// <summary>How the columns fit the width the view was last laid out at.</summary>
    public CalendarColumns.Fit Fit => _fit;

    /// <summary>The days of the columns, left to right.</summary>
    public IReadOnlyList<DateOnly> Days => _columns.Select(c => c.Day).ToList();

    /// <summary>The number of columns.</summary>
    public int ColumnCount => _columns.Count;

    /// <summary>The cards (task ids) of a column, in order. For tests.</summary>
    public IReadOnlyList<string> CardIds(int column) => _columns[column].Cards.Select(t => t.Id()).ToList();

    void Rebuild(double width)
    {
        _builtFor = width;
        _fit = CalendarColumns.Measure(width, _columns.Count);
        _fills.Clear();
        var grid = new Grid();
        for (var i = 0; i < _columns.Count; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(_fit.ColumnWidth, GridUnitType.Pixel));
            if (i < _columns.Count - 1) grid.ColumnDefinitions.Add(new ColumnDefinition(CalendarColumns.Divider, GridUnitType.Pixel));
        }
        for (var i = 0; i < _columns.Count; i++)
        {
            var column = Column(i, _columns[i]);
            Grid.SetColumn(column, i * 2);
            grid.Children.Add(column);
            if (i < _columns.Count - 1)
            {
                var line = new Border { Background = Ui.B("Separator") };
                Grid.SetColumn(line, i * 2 + 1);
                grid.Children.Add(line);
            }
        }
        _grid = grid;
        if (_fit.Scrolls)
            _holder.Child = new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        else _holder.Child = grid;
    }

    IBrush ColumnFill(CalendarColumns.Column c, bool target)
        => target ? Ui.Tint(Ui.B("Crimson"), 0.12) : c.IsSelected ? Ui.Tint(Ui.B("SelectionFill"), 0.5) : c.IsToday ? Ui.Tint(Ui.B("Crimson"), 0.035) : Brushes.Transparent;

    Control Column(int index, CalendarColumns.Column column)
    {
        var dock = new DockPanel();
        var head = Header(column);
        DockPanel.SetDock(head, Dock.Top);
        dock.Children.Add(head);

        var cards = new StackPanel { Spacing = 6, Margin = new Thickness(8, 4, 8, 12) };
        foreach (var task in column.Cards) cards.Children.Add(Card(task, column.Day));
        if (column.Cards.Count == 0) cards.Children.Add(Ui.Text("Nothing planned", 12, "TextTertiary", null, false).WithMargin(4, 10, 0, 0));
        dock.Children.Add(new ScrollViewer { Content = cards, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });

        var fill = new Border { Child = dock, Background = ColumnFill(column, false) };
        _fills[index] = fill;
        // Pressing empty space in a column selects its day.
        fill.PointerPressed += (_, e) => { if (e.GetCurrentPoint(fill).Properties.IsLeftButtonPressed && !IsInCard(e.Source)) Post(() => _select(column.Day)); };
        return fill;
    }

    static bool IsInCard(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Control { Tag: JsonObject }) return true;
        return false;
    }

    static void Post(Action a) => Dispatcher.UIThread.Post(a, DispatcherPriority.Input);

    Control Header(CalendarColumns.Column column)
    {
        var day = column.Day;
        var name = Ui.Text(DayNames.ShortWeekdays[(int)day.DayOfWeek].ToUpperInvariant(), 11, column.IsToday ? "Crimson" : "TextSecondary", FontWeight.SemiBold, false);
        name.LetterSpacing = 0.6;
        var number = Ui.Text(day.Day.ToString(), 17, column.IsToday ? "OnCrimsonFill" : "TextPrimary", FontWeight.Medium, false);
        number.HorizontalAlignment = HorizontalAlignment.Center;
        var circle = column.IsToday ? Ui.B("CrimsonFill") : column.IsSelected ? Ui.B("SelectionFill") : Brushes.Transparent;
        var badge = new Border { Child = number, MinWidth = 30, Height = 30, CornerRadius = new CornerRadius(15), Background = circle, Padding = new Thickness(5, 0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(10, 8, 8, 4) };
        row.Children.Add(name); row.Children.Add(badge);
        if (column.ShowsCount(_fit.Compact))
        {
            var count = Ui.Text(column.OpenCount.ToString(), 11.5, "TextTertiary", null, false);
            count.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(count);
        }
        Avalonia.Automation.AutomationProperties.SetName(row, $"{Ui.LongDay(day)}, {column.Summary}");
        row.Background = Brushes.Transparent;
        row.PointerPressed += (_, e) => { if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) Post(() => _select(day)); };
        return row;
    }

    Control Card(JsonObject task, DateOnly day)
    {
        var compact = _fit.Compact;
        var done = task.Bool("completed");
        var brush = Ui.ProjectBrush(task, _host);
        var ring = new CheckRing { Priority = Ui.PriorityOf(task), IsChecked = done, Diameter = compact ? 15 : 17, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, compact ? 2 : 3, 0, 0) };
        ring.Toggled += async (_, _) => await TaskActions.Current.ToggleAsync(task);

        var text = new StackPanel { Spacing = 1, Margin = new Thickness(2, 5, 6, 6) };
        text.Children.Add(new TextBlock
        {
            Text = task.StrOr("title"), FontSize = compact ? 11.5 : 12.5, TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = compact ? 2 : 3,
            Foreground = Ui.B(done ? "TextTertiary" : "TextPrimary"), TextDecorations = done ? TextDecorations.Strikethrough : null,
        });
        var meta = string.Join("  ", new[] { Ui.Clock(task), Ui.Estimate(task) }.Where(s => s.Length > 0));
        if (meta.Length > 0) text.Children.Add(Ui.Text(meta, compact ? 10.5 : 11, "TextSecondary", null, false));
        if (!compact && ParentTitle(task) is { Length: > 0 } parent) text.Children.Add(Ui.Text(parent, 10.5, "TextTertiary"));

        var bar = new Border { Width = 3, Background = brush, CornerRadius = new CornerRadius(8, 0, 0, 8) };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3,Auto,*"), Background = Brushes.Transparent };
        grid.Children.Add(bar);
        Grid.SetColumn(ring, 1); Grid.SetColumn(text, 2);
        ring.Margin = new Thickness(compact ? 5 : 7, compact ? 6 : 7, 0, 0);
        grid.Children.Add(ring); grid.Children.Add(text);

        var selected = s_selectedTask == task.Id();
        var card = new Border
        {
            Child = grid, Tag = task, Background = Ui.B("Surface"), CornerRadius = new CornerRadius(8), ClipToBounds = true,
            BorderBrush = selected ? Ui.B("Crimson") : Ui.B("Separator"), BorderThickness = new Thickness(selected ? 1.5 : 1), Cursor = new Cursor(StandardCursorType.Hand),
        };
        card.ContextMenu = Menu(task);
        card.PointerPressed += (_, e) => OnPressed(card, task, e);
        card.PointerMoved += (_, e) => OnMoved(card, e);
        card.PointerReleased += (_, e) => OnReleased(card, task, day, e);
        card.PointerCaptureLost += (_, _) => Cancel();
        return card;
    }

    string? ParentTitle(JsonObject task)
        => task.Str("parent_id") is { Length: > 0 } id ? _allTasks.FirstOrDefault(t => t.Id() == id)?.StrOr("title") ?? _host.Find("tasks", id)?.StrOr("title") : null;

    ContextMenu Menu(JsonObject task)
    {
        var open = new MenuItem { Header = "Open" };
        open.Click += (_, _) => _open(task);
        var complete = new MenuItem { Header = task.Bool("completed") ? "Mark as not done" : "Complete" };
        complete.Click += async (_, _) => await TaskActions.Current.ToggleAsync(task);
        var delete = new MenuItem { Header = "Delete" };
        delete.Click += async (_, _) => await TaskActions.Current.DeleteAsync([task]);
        return new ContextMenu { ItemsSource = new object[] { open, complete, new Separator(), delete } };
    }

    // ---- Pointer ----

    void OnPressed(Control card, JsonObject task, PointerPressedEventArgs e)
    {
        var point = e.GetCurrentPoint(card);
        if (!point.Properties.IsLeftButtonPressed) return;
        if (e.ClickCount >= 2) { e.Handled = true; _open(task); return; }
        _dragTask = task; _dragCard = card; _origin = e.GetPosition(_grid); _dragging = false;
        e.Pointer.Capture(card);
    }

    void OnMoved(Control card, PointerEventArgs e)
    {
        if (_dragTask is null || _grid is null) return;
        var p = e.GetPosition(_grid);
        if (!_dragging && (Math.Abs(p.X - _origin.X) > DragThreshold || Math.Abs(p.Y - _origin.Y) > DragThreshold))
        {
            _dragging = true;
            card.Opacity = 0.55;
        }
        if (!_dragging) return;
        var target = CalendarColumns.ColumnAt(p.X, 0, _fit, _columns.Count);
        if (target == _target) return;
        if (_target is { } old && _fills.TryGetValue(old, out var oldFill)) oldFill.Background = ColumnFill(_columns[old], false);
        _target = target;
        if (target is { } t && _fills.TryGetValue(t, out var fill)) fill.Background = ColumnFill(_columns[t], true);
    }

    void Cancel()
    {
        if (_dragCard is not null) _dragCard.Opacity = 1;
        if (_target is { } t && _fills.TryGetValue(t, out var fill)) fill.Background = ColumnFill(_columns[t], false);
        _dragTask = null; _dragCard = null; _dragging = false; _target = null;
    }

    async void OnReleased(Control card, JsonObject task, DateOnly from, PointerReleasedEventArgs e)
    {
        var dragging = _dragging; var target = _target;
        e.Pointer.Capture(null);
        Cancel();
        if (!dragging)
        {
            s_selectedTask = task.Id();
            Post(() => _select(from));
            return;
        }
        if (target is { } index && _columns[index].Day != from) await _drop(task, _columns[index].Day);
    }

    /// <summary>Drops a task on a column as a drag would. For the self test, which cannot move a real pointer.</summary>
    public Task DropOn(JsonObject task, int column) => _drop(task, _columns[column].Day);
}
