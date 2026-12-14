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
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views.Rows;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>The month: whole weeks of day cells with task titles and "+N more". Click a day to select it; drag a title to another day.</summary>
public sealed class MonthView : Grid
{
    readonly MonthGrid _grid;
    readonly AppHost _host;
    readonly Grid _weeks = new();
    readonly Border[,] _cells;
    readonly Canvas _overlay = new() { IsHitTestVisible = false };
    readonly Action<DateOnly> _select, _add;
    readonly Func<DateOnly, Control?>? _quick;
    readonly Dictionary<DateOnly, Button> _plus = new();
    DateOnly _selectedDay;
    readonly Action<JsonObject> _open;
    readonly Func<JsonObject, DateOnly, Task> _drop;
    JsonObject? _dragTask; Point _origin; bool _dragging; Border? _ghost; (int Row, int Col)? _target;

    public MonthView(MonthGrid grid, DateOnly selected, AppHost host, int visible, Action<DateOnly> select, Action<DateOnly> addOn, Action<JsonObject> open, Func<JsonObject, DateOnly, Task> drop, Func<DateOnly, Control?>? quick = null)
    {
        _quick = quick; _selectedDay = selected;
        _grid = grid; _host = host; _select = select; _add = addOn; _open = open; _drop = drop;
        RowDefinitions = new RowDefinitions("Auto,*");
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*"), Height = 30 };
        for (var c = 0; c < 7; c++)
        {
            var label = Ui.Text(grid.WeekdaySymbols[c].ToUpperInvariant(), 12, "TextSecondary", FontWeight.SemiBold);
            label.HorizontalAlignment = HorizontalAlignment.Center; label.LetterSpacing = 0.6;
            Grid.SetColumn(label, c); head.Children.Add(label);
        }
        Children.Add(new Border { Child = head, BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(0, 0, 0, 1) });

        var rows = grid.Weeks.Count;
        _weeks.ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*");
        _weeks.RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("*", rows)));
        _cells = new Border[rows, 7];
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < 7; c++)
            {
                var cell = grid.Weeks[r][c];
                var border = Build(cell, cell.Date == selected, visible);
                _cells[r, c] = border;
                Grid.SetRow(border, r); Grid.SetColumn(border, c); _weeks.Children.Add(border);
            }
        var body = new Panel(); body.Children.Add(_weeks); body.Children.Add(_overlay);
        Grid.SetRow(body, 1); Children.Add(body);

        _weeks.PointerPressed += OnPressed; _weeks.PointerMoved += OnMoved; _weeks.PointerReleased += OnReleased;
    }

    Border Build(MonthGrid.Cell cell, bool selected, int visible)
    {
        var stack = new StackPanel { Spacing = 2, Margin = new Thickness(7, 6, 7, 4) };
        var number = Ui.Text(cell.DayNumber.ToString(), 12.5, cell.IsToday ? "OnCrimsonFill" : cell.InMonth ? "TextPrimary" : "TextSecondary", cell.IsToday ? FontWeight.SemiBold : FontWeight.Normal, false);
        number.HorizontalAlignment = HorizontalAlignment.Center;
        var badge = new Border
        {
            Child = number, MinWidth = 22, Height = 22, CornerRadius = new CornerRadius(11), HorizontalAlignment = HorizontalAlignment.Left,
            Background = cell.IsToday ? Ui.B("CrimsonFill") : Brushes.Transparent, Padding = new Thickness(cell.IsToday ? 4 : 0, 0), Margin = new Thickness(cell.IsToday ? -2 : 0, 0, 0, 2),
        };
        stack.Children.Add(badge);
        var field = _quick?.Invoke(cell.Date);
        if (field is not null) stack.Children.Add(field);
        var (shown, more) = CalendarPeriods.Overflow(cell.Tasks.Count, Math.Max(1, visible));
        foreach (var task in cell.Tasks.Take(shown)) stack.Children.Add(Chip(task, cell.InMonth));
        if (more is not null) stack.Children.Add(Ui.Text(more, 12, "TextSecondary", FontWeight.Medium).WithMargin(11, 1, 0, 0));
        var plus = DayQuickAdd.CellPlus("Add a task to " + Models.ShellModel.ShortDay(cell.Date, _host.Today), () => _add(cell.Date));
        _plus[cell.Date] = plus;
        var layers = new Grid();
        layers.Children.Add(stack);
        if (field is null) layers.Children.Add(plus);
        var border = new Border
        {
            Child = layers, BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(0, 0, 1, 1), ClipToBounds = true,
            Background = selected ? Ui.B("SelectionFill") : cell.IsToday ? Ui.Tint(Ui.B("Crimson"), 0.06) : Brushes.Transparent,
        };
        border.PointerEntered += (_, _) => plus.IsVisible = field is null;
        border.PointerExited += (_, _) => { if (!_dragging) plus.IsVisible = false; };
        return border;
    }

    /// <summary>The cell's hover "+" button (null for a day outside the grid). For tests and previews, which cannot hover.</summary>
    public Button? PlusOf(DateOnly day) => _plus.TryGetValue(day, out var b) ? b : null;

    /// <summary>Shows a day's hover "+" as if the pointer were over the cell.</summary>
    public void Hover(DateOnly day) { if (_plus.TryGetValue(day, out var b) && b.Parent is Grid g && g.Children.Count > 1) b.IsVisible = true; }

    static bool InField(object? source)
    {
        for (var v = source as Avalonia.Visual; v is not null; v = v.GetVisualParent())
            if (v is TextBox or Button) return true;
        return false;
    }

    Control Chip(JsonObject task, bool inMonth)
    {
        var done = TaskCardParts.DrawnDone(task);
        var text = new TextBlock
        {
            Text = task.StrOr("title"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Ui.B(done ? "TextTertiary" : !inMonth ? "TextSecondary" : "TextPrimary"),
            TextDecorations = done ? TextDecorations.Strikethrough : null, VerticalAlignment = VerticalAlignment.Center,
        };
        var host = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Tag = task, MinHeight = 20, Margin = new Thickness(0, 0, 0, 1) };
        host.Classes.Add("hoverRow");
        var dot = Ui.Dot(Ui.ProjectBrush(task, _host), 8); dot.Margin = new Thickness(3, 0, 5, 0);
        host.Children.Add(dot); Grid.SetColumn(text, 1); host.Children.Add(text);
        TaskMenu.Attach(host, _host, task, () => new TaskMenuOptions { Open = id => _open(task) });
        // The hover "..." (the same menu as a right click); small, so it floats over the end of the title.
        var actions = TaskCardParts.MoreOnly(() => TaskCardParts.MenuOf(_host, task, host, new TaskMenuOptions { Open = id => _open(task) }));
        Grid.SetColumn(actions, 2); host.Children.Add(actions);
        return host;
    }

    (int Row, int Col)? CellAt(Point p)
    {
        if (_weeks.Bounds.Width <= 0 || _weeks.Bounds.Height <= 0) return null;
        var c = (int)Math.Floor(p.X / (_weeks.Bounds.Width / 7)); var r = (int)Math.Floor(p.Y / (_weeks.Bounds.Height / _grid.Weeks.Count));
        return c is < 0 or > 6 || r < 0 || r >= _grid.Weeks.Count ? null : (r, c);
    }

    static JsonObject? ChipTask(object? source)
    {
        for (var v = source as Avalonia.Visual; v is not null; v = v.GetVisualParent())
            if (v is Control { Tag: JsonObject task }) return task;
        return null;
    }

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_weeks).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(_weeks);
        if (CellAt(p) is { } cell)
        {
            var day = _grid.Weeks[cell.Row][cell.Col].Date;
            if (InField(e.Source)) return;
            if (day != _selectedDay) { _selectedDay = day; _select(day); }
            if (e.ClickCount >= 2 && ChipTask(e.Source) is null) { _add(day); return; }
        }
        _dragTask = ChipTask(e.Source); _origin = p; _dragging = false;
        if (_dragTask is not null) e.Pointer.Capture(_weeks);
    }

    void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTask is null) return;
        var p = e.GetPosition(_weeks);
        if (!_dragging && (Math.Abs(p.X - _origin.X) > 5 || Math.Abs(p.Y - _origin.Y) > 5))
        {
            _dragging = true;
            _ghost = new Border { Background = Ui.B("Surface"), BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4), Opacity = 0.95, Child = Ui.Text(_dragTask.StrOr("title"), 12) };
            _overlay.Children.Add(_ghost);
        }
        if (!_dragging || _ghost is null) return;
        Canvas.SetLeft(_ghost, p.X + 8); Canvas.SetTop(_ghost, p.Y + 8);
        var target = CellAt(p);
        if (target != _target)
        {
            if (_target is { } old) Paint(old.Row, old.Col, false);
            _target = target;
            if (target is { } t) Paint(t.Row, t.Col, true);
        }
    }

    void Paint(int r, int c, bool on)
    {
        var cell = _grid.Weeks[r][c];
        _cells[r, c].Background = on ? Ui.Tint(Ui.B("Crimson"), 0.12) : cell.IsToday ? Ui.Tint(Ui.B("Crimson"), 0.06) : Brushes.Transparent;
    }

    async void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        var task = _dragTask; var dragging = _dragging; var target = _target;
        _dragTask = null; _dragging = false; _target = null;
        e.Pointer.Capture(null);
        if (_ghost is not null) { _overlay.Children.Remove(_ghost); _ghost = null; }
        if (task is null) return;
        if (target is { } t) Paint(t.Row, t.Col, false);
        if (!dragging) { _open(task); return; }
        if (target is { } to) await _drop(task, _grid.Weeks[to.Row][to.Col].Date);
    }
}
