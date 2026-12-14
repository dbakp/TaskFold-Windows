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
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Views.Rows;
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
    /// <summary>Days whose finished tasks are shown in full (they collapse into a "3 done" line otherwise). Kept across rebuilds.</summary>
    static readonly HashSet<DateOnly> s_doneOpen = new();
    /// <summary>Days whose whole task list is shown (otherwise a long day ends in "+N more"). Kept across rebuilds.</summary>
    static readonly HashSet<DateOnly> s_moreOpen = new();
    /// <summary>Shows a day's whole list (no "+N more"); <see cref="Reset"/> folds them again. For the self test.</summary>
    internal static void ExpandDay(DateOnly day) => s_moreOpen.Add(day);
    internal static void Reset() => s_moreOpen.Clear();
    /// <summary>A card's rough height (a two-line title plus its time line), used to guess how many fit a column.</summary>
    const double CardSlot = 76;

    readonly AppHost _host;
    readonly IReadOnlyList<CalendarColumns.Column> _columns;
    readonly IReadOnlyList<JsonObject> _allTasks;
    readonly Action<DateOnly> _select;
    readonly Action<JsonObject> _open;
    readonly Func<JsonObject, DateOnly, Task> _drop;
    readonly Action<DateOnly>? _add;
    readonly Func<DateOnly, Control?>? _quick;
    readonly Border _holder = new();
    readonly Dictionary<int, Border> _fills = new();
    CalendarColumns.Fit _fit;
    Grid? _grid;
    double _builtFor = -1, _builtHeight = -1;

    // Drag state.
    JsonObject? _dragTask;
    Control? _dragCard;
    Point _origin;
    bool _dragging;
    int? _target;

    public DayColumnsView(AppHost host, IReadOnlyList<DateOnly> days, IReadOnlyList<JsonObject> tasks, IReadOnlyList<JsonObject> viewOrders, DateOnly selected,
        Action<DateOnly> select, Action<JsonObject> open, Func<JsonObject, DateOnly, Task> drop, Action<DateOnly>? add = null, Func<DateOnly, Control?>? quick = null)
    {
        _quick = quick;
        _host = host; _select = select; _open = open; _drop = drop; _add = add;
        _allTasks = tasks.Where(t => !t.Bool("is_heading")).ToList();
        _columns = CalendarColumns.Build(days, _allTasks, viewOrders, host.Today, selected, host.ZoneId);
        Content = _holder;
        Rebuild(900);
        SizeChanged += (_, e) => { if (e.NewSize.Width > 0 && (Math.Abs(e.NewSize.Width - _builtFor) > 0.5 || Math.Abs(e.NewSize.Height - _builtHeight) > 0.5)) Rebuild(e.NewSize.Width); };
        ActualThemeVariantChanged += (_, _) => Rebuild(_builtFor);
        AttachedToVisualTree += (_, _) => CompletionLinger.FoldStarted += OnFold;
        DetachedFromVisualTree += (_, _) => CompletionLinger.FoldStarted -= OnFold;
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
        _builtHeight = Bounds.Height;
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
        var field = _quick?.Invoke(column.Day);
        if (field is not null) cards.Children.Add(field);
        // Open tasks first; finished ones fold into one "3 done" line so they do not crowd out what is left to do.
        var open = column.Cards.Where(t => !t.Bool("completed")).ToList();
        var done = column.Cards.Where(t => t.Bool("completed")).ToList();
        // A day with more cards than the column holds ends in "+N more" (as the month does); it expands the day to its full, scrolling list.
        var (shown, more) = s_moreOpen.Contains(column.Day) ? (open.Count, null) : CalendarPeriods.Overflow(open.Count, Capacity(field is not null));
        foreach (var task in open.Take(shown)) cards.Children.Add(Card(task, column.Day));
        if (more is not null) cards.Children.Add(MoreButton(column.Day, more));
        if (done.Count > 0)
        {
            var expanded = s_doneOpen.Contains(column.Day);
            cards.Children.Add(DoneToggle(column.Day, done.Count, expanded));
            if (expanded) foreach (var task in done) cards.Children.Add(Card(task, column.Day));
        }
        if (column.Cards.Count == 0 && field is null) cards.Children.Add(Ui.Text("Nothing planned", 13, "TextTertiary", null, false).WithMargin(4, 10, 0, 0));
        dock.Children.Add(new ScrollViewer { Content = cards, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });

        var fill = new Border { Child = dock, Background = ColumnFill(column, false) };
        _fills[index] = fill;
        // Pressing empty space in a column selects its day.
        // A double click on empty space adds a task to that day.
        fill.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(fill).Properties.IsLeftButtonPressed || IsInCard(e.Source) || IsInField(e.Source)) return;
            if (e.ClickCount >= 2 && _add is not null) { _add(column.Day); return; }
            Post(() => _select(column.Day));
        };
        return fill;
    }

    /// <summary>How many cards a column shows before "+N more": the height of the view less the header and padding, over a card's rough height.</summary>
    int Capacity(bool hasField)
    {
        var height = _builtHeight > 0 ? _builtHeight : 720;
        return Math.Max(3, (int)Math.Floor((height - 66 - (hasField ? 44 : 0) - 28) / CardSlot));
    }

    Control MoreButton(DateOnly day, string text)
    {
        var button = new Button
        {
            Content = Ui.Text(text, 12, "TextSecondary", FontWeight.Medium, false), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 4), CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Left, Tag = "more",
        };
        Avalonia.Automation.AutomationProperties.SetName(button, text + " tasks on " + Ui.LongDay(day));
        ToolTip.SetTip(button, "Show all tasks on " + Ui.LongDay(day));
        button.Click += (_, _) => { s_moreOpen.Add(day); Rebuild(_builtFor); };
        return button;
    }

    Control DoneToggle(DateOnly day, int count, bool expanded)
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        label.Children.Add(new SymbolIcon { Symbol = expanded ? Symbol.ChevronDown : Symbol.ChevronRight, FontSize = 12, Foreground = Ui.B("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
        label.Children.Add(Ui.Text($"{count} done", 12, "TextSecondary", null, false));
        var button = new Button { Content = label, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(6, 4), CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Left, Tag = "done" };
        Avalonia.Automation.AutomationProperties.SetName(button, expanded ? $"Hide {count} done" : $"Show {count} done");
        button.Click += (_, _) => { if (!s_doneOpen.Remove(day)) s_doneOpen.Add(day); Rebuild(_builtFor); };
        return button;
    }

    static bool IsInCard(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Control { Tag: JsonObject }) return true;
        return false;
    }

    static bool IsInField(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is TextBox or Button) return true;
        return false;
    }

    static void Post(Action a) => Dispatcher.UIThread.Post(a, DispatcherPriority.Input);

    Control Header(CalendarColumns.Column column)
    {
        var day = column.Day;
        var name = Ui.Text(DayNames.ShortWeekdays[(int)day.DayOfWeek].ToUpperInvariant(), 12, column.IsToday ? "Crimson" : "TextSecondary", FontWeight.SemiBold, false);
        name.VerticalAlignment = VerticalAlignment.Center;
        name.LetterSpacing = 0.6;
        var number = Ui.Text(day.Day.ToString(), 20, column.IsToday ? "OnCrimsonFill" : "TextPrimary", FontWeight.SemiBold, false);
        number.VerticalAlignment = VerticalAlignment.Center;
        number.HorizontalAlignment = HorizontalAlignment.Center;
        var circle = column.IsToday ? Ui.B("CrimsonFill") : column.IsSelected ? Ui.B("SelectionFill") : Brushes.Transparent;
        var badge = new Border { Child = number, MinWidth = 34, Height = 34, CornerRadius = new CornerRadius(17), Background = circle, Padding = new Thickness(6, 0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 10, 4, 6) };
        row.Children.Add(name); row.Children.Add(badge);
        if (column.ShowsCount(_fit.Compact))
        {
            var count = Ui.Text(column.OpenCount.ToString(), 12, "TextSecondary", null, false);
            count.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(count);
        }
        Avalonia.Automation.AutomationProperties.SetName(row, $"{Ui.LongDay(day)}, {column.Summary}");
        row.Background = Brushes.Transparent;
        row.PointerPressed += (_, e) => { if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) Post(() => _select(day)); };
        if (_add is null) return row;
        // A "+" on every day, as on Upcoming's day headers: it adds a task to that day.
        var add = new Button
        {
            Content = new SymbolIcon { Symbol = Symbol.Add, IconVariant = FluentIcons.Common.IconVariant.Filled, FontSize = 14, Foreground = Ui.B("Crimson") },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Width = 28, Height = 28, Padding = new Thickness(0), CornerRadius = new CornerRadius(6),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 8, 0), Tag = "add",
        };
        var tip = "Add a task to " + Models.ShellModel.ShortDay(day, _host.Today);
        ToolTip.SetTip(add, tip); Avalonia.Automation.AutomationProperties.SetName(add, tip);
        add.Click += (_, e) => { e.Handled = true; _add(day); };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Background = Brushes.Transparent };
        head.Children.Add(row);
        Grid.SetColumn(add, 1); head.Children.Add(add);
        return head;
    }

    TaskDependencies.DependencyIndex? _deps;

    Control Card(JsonObject task, DateOnly day)
    {
        var compact = _fit.Compact;
        var brush = Ui.ProjectBrush(task, _host);
        var ring = TaskCardParts.Ring(task, _host, compact ? 16 : 17, new Thickness(compact ? 5 : 7, compact ? 6 : 7, 0, 0));

        var text = new StackPanel { Spacing = 1, Margin = new Thickness(2, 5, 6, 6) };
        text.Children.Add(TaskCardParts.Title(task, 13, 2));
        // Type never shrinks to fit (the design guide's 12 px floor); a narrow column only drops the parent line.
        // The time is the date button (it opens the date popover); the estimate and the indicators follow on the same wrapping line.
        var meta = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 2 };
        if (TaskCardParts.DateButton(task, _host, showDate: false) is { } time) meta.Children.Add(time);
        if (Ui.Estimate(task) is { Length: > 0 } estimate) meta.Children.Add(Ui.Text(estimate, 12, "TextSecondary", null, true));
        _deps ??= TaskIndicators.Index(_host);
        foreach (var item in TaskCardParts.IndicatorItems(TaskIndicators.Of(task, _deps))) meta.Children.Add(item);
        if (meta.Children.Count > 0) text.Children.Add(meta);
        if (!compact && ParentTitle(task) is { Length: > 0 } parent) text.Children.Add(Ui.Text("\u21b3 " + parent, 12, "TextTertiary"));

        var bar = new Border { Width = 3, Background = brush, CornerRadius = new CornerRadius(8, 0, 0, 8) };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("3,Auto,*,Auto") };
        grid.Children.Add(bar);
        Grid.SetColumn(ring, 1); Grid.SetColumn(text, 2);
        grid.Children.Add(ring); grid.Children.Add(text);
        var face = new Border { Child = grid };
        face.Classes.Add("hoverRow");

        var selected = s_selectedTask == task.Id();
        var card = new Border
        {
            Child = face, Tag = task, Background = Ui.B("Surface"), CornerRadius = new CornerRadius(8), ClipToBounds = true,
            BorderBrush = selected ? Ui.B("Crimson") : Ui.B("Separator"), BorderThickness = new Thickness(selected ? 1.5 : 1), Cursor = new Cursor(StandardCursorType.Hand),
        };
        Menu(card, task);
        // The "..." button of the hover actions: the same menu as a right click.
        var actions = TaskCardParts.MoreOnly(() => TaskCardParts.MenuOf(_host, task, card, new TaskMenuOptions { Keys = "card", Open = id => _open(task) }));
        actions.VerticalAlignment = VerticalAlignment.Top; actions.Margin = new Thickness(0, 4, 4, 0);
        Grid.SetColumn(actions, 3); grid.Children.Add(actions);
        card.PointerPressed += (_, e) => OnPressed(card, task, e);
        card.PointerMoved += (_, e) => OnMoved(card, e);
        card.PointerReleased += (_, e) => OnReleased(card, task, day, e);
        card.PointerCaptureLost += (_, _) => Cancel();
        return card;
    }

    /// <summary>A completed card folds away once its linger is over (the list's fold); the calendar rebuilds when it ends.</summary>
    void OnFold(string id)
    {
        foreach (var card in this.GetVisualDescendants().OfType<Border>())
            if (card.Tag is JsonObject t && string.Equals(t.Id(), id, StringComparison.OrdinalIgnoreCase)) { TaskCardParts.Fold(card); return; }
    }

    string? ParentTitle(JsonObject task)
        => task.Str("parent_id") is { Length: > 0 } id ? _allTasks.FirstOrDefault(t => t.Id() == id)?.StrOr("title") ?? _host.Find("tasks", id)?.StrOr("title") : null;

    ContextMenu Menu(Control card, JsonObject task) => TaskMenu.Attach(card, _host, task, () => new TaskMenuOptions { Keys = "card", Open = id => _open(task) });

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
