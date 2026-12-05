using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Drag;
using Taskfold.Core;

namespace Taskfold.App.Views.Board;

/// <summary>
/// A list scope as a board: columns are the sections of a project, the days of Upcoming, or the projects of Today, labels,
/// the Inbox and filters. Drag a card to another column to move or reschedule it; add a card at the foot of a column.
/// </summary>
public sealed class BoardView : UserControl
{
    const double ColumnWidth = 284, Spacing = 14;

    readonly ShellModel _model;
    readonly AppHost _host;
    readonly TaskScope _scope;
    readonly ViewPreferences.Settings _settings;
    readonly List<LayoutColumn> _columns;
    readonly List<Border> _frames = new();
    readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, Spacing = Spacing, Margin = new Thickness(28, 6, 28, 24) };
    readonly Canvas _overlay = new() { IsHitTestVisible = false };

    readonly Dictionary<LayoutColumn, List<Border>> _cards = new();
    readonly Border _line = new() { Height = 2, CornerRadius = new CornerRadius(1), IsVisible = false, IsHitTestVisible = false };

    JsonObject? _dragTask; LayoutColumn? _dragFrom; Point _origin; bool _dragging; Border? _ghost; int _target = -1;
    DragSession? _session;
    /// <summary>The card the dragged one would land in front of (null: at the end of the column).</summary>
    string? _before;
    bool _hasSlot;

    /// <summary>The columns, in order (for the self test).</summary>
    internal IReadOnlyList<LayoutColumn> Columns => _columns;
    /// <summary>The card controls of a column, in order (for the self test).</summary>
    internal IReadOnlyList<Border> CardsOf(LayoutColumn column) => _cards.TryGetValue(column, out var list) ? list : [];
    /// <summary>The drop line while a card is held over a column, in the coordinates of the board strip's overlay (null when hidden).</summary>
    internal Rect? LineRect => _line.IsVisible ? new Rect(Canvas.GetLeft(_line), Canvas.GetTop(_line), _line.Width, _line.Height) : null;

    public BoardView(ShellModel model, TaskScope scope, ViewPreferences.Settings settings)
    {
        _model = model; _host = model.Host; _scope = scope; _settings = settings;
        _columns = BuildColumns();
        var root = new DockPanel();
        var title = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(28, 18, 28, 8) };
        if (scope.Kind == TaskScopeKind.Project && _host.Find("projects", scope.Id) is { } project)
            title.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 12, Height = 12, Fill = ShellModel.ProjectBrush(project), VerticalAlignment = VerticalAlignment.Center });
        title.Children.Add(new TextBlock { Text = ScopeTasks.Title(model, scope), Classes = { "screenTitle" } });
        DockPanel.SetDock(title, Dock.Top); root.Children.Add(title);

        foreach (var column in _columns) _strip.Children.Add(BuildColumn(column));
        var scroll = new ScrollViewer { Content = _strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var panel = new Panel();
        panel.Children.Add(scroll); panel.Children.Add(_overlay);
        _overlay.Children.Add(_line);
        root.Children.Add(panel);
        Content = root;

        _strip.PointerPressed += OnPressed; _strip.PointerMoved += OnMoved; _strip.PointerReleased += OnReleased;
        AttachedToVisualTree += (_, _) => ViewOptions.ViewOptionCommands.Sync();
    }

    List<LayoutColumn> BuildColumns()
    {
        var sections = ScopeTasks.Sections(_model, _scope, _settings);
        var today = _host.Today;
        if (_scope.Kind == TaskScopeKind.Project)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<LayoutColumn>();
            foreach (var section in sections)
            {
                var tasks = section.Tasks.Where(t => seen.Add(t.Id())).ToList();
                var ids = tasks.Select(t => t.Id()).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var none = section.Id is "" or "none";
                result.Add(new LayoutColumn
                {
                    Id = "section:" + section.Id, Kind = LayoutColumnKind.OfSection(_scope.Id, none ? "" : section.Id), Title = none || section.Title.Length == 0 ? "No section" : section.Title,
                    Tasks = tasks.Where(t => t.Str("parent_id") is not { Length: > 0 } p || !ids.Contains(p)).ToList(),
                });
            }
            // "No section" leads and only shows when it holds something (the first column is the unsectioned list).
            return result.Where(c => c.Kind.Section.Length > 0 || c.Tasks.Count > 0).ToList();
        }
        var flat = ScopeTasks.For(_model, _scope, _settings);
        if (_scope.Kind == TaskScopeKind.Upcoming) return UpcomingColumns.Build(flat, today, _host.ZoneId);
        return ProjectColumns.Build(flat, OrganizationOrder.Sorted(_host.Rows("projects").Where(p => !p.Bool("is_archived"))));
    }

    // ---- Columns and cards ----

    Control BuildColumn(LayoutColumn column)
    {
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(4, 0, 4, 8) };
        var titles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var overdue = column.Kind.Type == "overdue";
        titles.Children.Add(Ui.Text(column.Title, 14, overdue ? "Crimson" : "TextPrimary", FontWeight.SemiBold));
        if (column.Subtitle is not null) titles.Children.Add(Ui.Text(column.Subtitle, 12, "TextSecondary"));
        head.Children.Add(titles);
        var count = Ui.Text(column.OpenCount.ToString(), 12, "TextSecondary"); Grid.SetColumn(count, 1); head.Children.Add(count);

        var cards = new StackPanel { Spacing = 8 };
        var list = _cards[column] = new List<Border>();
        foreach (var task in column.Tasks) { var card = (Border)Card(task, column); list.Add(card); cards.Children.Add(card); }
        if (column.Tasks.Count == 0) cards.Children.Add(Ui.Text(column.Kind.Type == "day" ? "Nothing planned" : "No tasks", 12, "TextTertiary").WithMargin(4, 6, 0, 6));

        var addHost = new ContentControl();
        if (column.Kind.Type != "overdue") addHost.Content = AddButton(column, addHost);

        var body = new StackPanel { Spacing = 0 };
        body.Children.Add(head);
        body.Children.Add(new ScrollViewer { Content = cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 4000 });
        body.Children.Add(addHost.WithMargin(0, 8, 0, 0));
        var frame = new Border
        {
            Width = ColumnWidth, Background = Ui.B("Tray"), CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 12, 10, 10), VerticalAlignment = VerticalAlignment.Top,
            BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(1.5), Child = body,
        };
        _frames.Add(frame);
        return frame;
    }

    Control Card(JsonObject task, LayoutColumn column)
    {
        var done = task.Bool("completed");
        var ring = new CheckRing { Priority = Ui.PriorityOf(task), IsChecked = done, Diameter = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        ring.Toggled += async (_, _) => await TaskActions.Current.ToggleAsync(task);

        var text = new StackPanel { Spacing = 3 };
        text.Children.Add(new TextBlock { Text = task.StrOr("title"), FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Foreground = Ui.B(done ? "TextTertiary" : "TextPrimary"), TextDecorations = done ? TextDecorations.Strikethrough : null });
        var meta = new List<string>();
        var kind = column.Kind.Type;
        if (kind is not ("project" or "section") && Ui.ProjectOf(task, _host) is { } project) meta.Add(project.StrOr("name"));
        var clock = Ui.Clock(task);
        if (Wire.ParseDay(task.Str("due_date")) is { } due)
        {
            var today = _host.Today;
            if (kind == "overdue") meta.Add(ShellModel.ShortDay(due, today));
            else if (kind != "day") meta.Add(ShellModel.ShortDay(due, today));
        }
        if (clock.Length > 0) meta.Add(clock);
        if (Ui.Estimate(task) is { Length: > 0 } estimate) meta.Add(estimate);
        var labels = task.Strings("labels").Select(id => _host.Find("labels", id)?.StrOr("name")).Where(n => !string.IsNullOrEmpty(n)).Select(n => "#" + n);
        meta.AddRange(labels);
        if (meta.Count > 0) text.Children.Add(new TextBlock { Text = string.Join("  ·  ", meta), FontSize = 11.5, Foreground = Ui.B(kind == "overdue" ? "Crimson" : "TextSecondary"), TextWrapping = TextWrapping.Wrap });

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*") };
        grid.Children.Add(ring); Grid.SetColumn(text, 1); grid.Children.Add(text);
        var accent = Ui.ProjectBrush(task, _host);
        var card = new Border
        {
            Child = grid, Background = Ui.B("Surface"), BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 9), Tag = (task, column), Cursor = new Cursor(StandardCursorType.Hand),
        };
        card.ContextRequested += (_, e) => { if (CardMenu(task, column) is { } menu) { menu.Open(card); e.Handled = true; } };
        return card;
    }

    Control AddButton(LayoutColumn column, ContentControl host)
    {
        var button = new Button
        {
            Content = Ui.Text("+  Add task", 12.5, "TextSecondary"), Background = Brushes.Transparent, BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 6), CornerRadius = new CornerRadius(8),
        };
        button.Click += (_, _) =>
        {
            var box = new TextBox { Watermark = "New task", FontSize = 13 };
            box.KeyDown += async (_, e) =>
            {
                if (e.Key == Key.Escape) { e.Handled = true; host.Content = AddButton(column, host); return; }
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                var text = box.Text ?? "";
                if (text.Trim().Length == 0) return;
                box.Text = "";
                await TaskActions.Current.AddAsync(text, BoardMoves.Defaults(column.Kind, _scope, _model.Today));
            };
            host.Content = box;
            Dispatcher.UIThread.Post(() => box.Focus(), DispatcherPriority.Input);
        };
        return button;
    }

    // ---- Drag a card to another column ----

    static (JsonObject Task, LayoutColumn Column)? CardAt(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Control { Tag: ValueTuple<JsonObject, LayoutColumn> tag }) return tag;
        return null;
    }

    int ColumnAt(Point p) => (int)Math.Floor((p.X - 28) / (ColumnWidth + Spacing)) is var i && i >= 0 && i < _columns.Count && p.X - 28 - i * (ColumnWidth + Spacing) <= ColumnWidth ? i : -1;

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_strip).Properties.IsLeftButtonPressed || CardAt(e.Source) is not { } card) return;
        _dragTask = card.Task; _dragFrom = card.Column; _origin = e.GetPosition(_strip); _dragging = false;
        e.Pointer.Capture(_strip);
    }

    void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTask is null) return;
        var p = e.GetPosition(_strip);
        if (!_dragging && (Math.Abs(p.X - _origin.X) > 5 || Math.Abs(p.Y - _origin.Y) > 5))
        {
            _dragging = true;
            _ghost = new Border { Background = Ui.B("Surface"), BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 8), Opacity = 0.95, Width = 240, Child = new TextBlock { Text = _dragTask.StrOr("title"), FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Ui.B("TextPrimary") } };
            _overlay.Children.Add(_ghost);
        }
        if (!_dragging || _ghost is null) return;
        var onOverlay = e.GetPosition(_overlay);
        Canvas.SetLeft(_ghost, onOverlay.X + 8); Canvas.SetTop(_ghost, onOverlay.Y + 8);
        MoveTo(p);
    }

    /// <summary>Holds the dragged card over a point of the strip: picks the column, the place in it, and draws the drop line.</summary>
    internal void MoveTo(Point p)
    {
        var target = ColumnAt(p);
        if (_target >= 0 && _target != target) _frames[_target].BorderBrush = Brushes.Transparent;
        _target = target;
        _line.IsVisible = false; _hasSlot = false; _before = null;
        if (target < 0 || _dragTask is null || _dragFrom is null) return;
        var column = _columns[target];
        var key = TaskDrops.BoardKey(column.Kind);
        if (key is not null && (column == _dragFrom || BoardMoves.Drop(_dragFrom.Kind, column.Kind) is not null))
        {
            _session ??= NewSession();
            var cards = CardsOf(column).Where(c => c.Tag is ValueTuple<JsonObject, LayoutColumn> t && t.Item1.Id() != _dragTask.Id()).ToList();
            var before = cards.FirstOrDefault(c => (c.TranslatePoint(new Point(0, c.Bounds.Height / 2), _strip)?.Y ?? double.MaxValue) > p.Y);
            var beforeId = before is null ? null : ((ValueTuple<JsonObject, LayoutColumn>)before.Tag!).Item1.Id();
            _session.Propose(new DropSlot(key, beforeId));
            if (_session.Target is { } slot)
            {
                _before = slot.Before; _hasSlot = true;
                var anchor = slot.Before is null ? cards.LastOrDefault() : cards.FirstOrDefault(c => ((ValueTuple<JsonObject, LayoutColumn>)c.Tag!).Item1.Id() == slot.Before);
                if (anchor is not null && anchor.TranslatePoint(default, _overlay) is { } at)
                {
                    _line.Background = Ui.B("Crimson");
                    Canvas.SetLeft(_line, at.X); _line.Width = anchor.Bounds.Width;
                    Canvas.SetTop(_line, slot.Before is null ? at.Y + anchor.Bounds.Height + 3 : at.Y - 5);
                    _line.IsVisible = true;
                }
                else _frames[target].BorderBrush = Ui.B("Crimson");
            }
            return;
        }
        if (BoardMoves.Drop(_dragFrom.Kind, column.Kind) is not null) _frames[target].BorderBrush = Ui.B("Crimson");
    }

    DragSession NewSession()
    {
        var lists = new Dictionary<string, IReadOnlyList<string>>();
        var priorities = new Dictionary<string, int>();
        foreach (var column in _columns)
        {
            foreach (var t in column.Tasks) priorities[t.Id()] = Ui.PriorityOf(t);
            if (TaskDrops.BoardKey(column.Kind) is { } key) lists[key] = column.Tasks.Select(t => t.Id()).ToList();
        }
        return new DragSession([_dragTask!.Id()], lists, priorities);
    }

    async void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        var task = _dragTask; var from = _dragFrom; var dragging = _dragging; var target = _target;
        var before = _before; var hasSlot = _hasSlot;
        _dragTask = null; _dragFrom = null; _dragging = false; _target = -1; _session = null; _before = null; _hasSlot = false; _line.IsVisible = false;
        e.Pointer.Capture(null);
        if (_ghost is not null) { _overlay.Children.Remove(_ghost); _ghost = null; }
        foreach (var f in _frames) f.BorderBrush = Brushes.Transparent;
        if (task is null || from is null) return;
        if (!dragging) { Shell.OpenTask?.Invoke(task.Id()); return; }
        if (target < 0) return;
        if (hasSlot) await DropAt(task, from, _columns[target], before);
        else await Drop(task, from, _columns[target]);
    }

    /// <summary>Drops a card in front of another card of the column (null: at the end): a reorder inside its column, or a move to another day or section at that place.</summary>
    public async Task DropAt(JsonObject task, LayoutColumn from, LayoutColumn to, string? before)
    {
        var key = TaskDrops.BoardKey(to.Kind);
        if (key is null || (from != to && BoardMoves.Drop(from.Kind, to.Kind) is null)) { await Drop(task, from, to); return; }
        if (from == to && _settings.SortBy != "manual") { Shell.Toast?.Invoke("Switch sorting to Default Order to arrange tasks by hand."); return; }
        var visible = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var column in _columns) if (TaskDrops.BoardKey(column.Kind) is { } k) visible[k] = column.Tasks.Select(t => t.Id()).ToList();
        await TaskDropActions.Current.DropInListAsync([task.Id()], new DropSlot(key, before), visible);
    }

    /// <summary>Moves a card one place up or down inside its column (the menu and the keyboard way of dragging it).</summary>
    public async Task MoveWithin(JsonObject task, LayoutColumn column, int delta)
    {
        var ids = column.Tasks.Select(t => t.Id()).ToList();
        var index = ids.IndexOf(task.Id());
        var target = index + delta;
        if (index < 0 || target < 0 || target >= ids.Count) return;
        await DropAt(task, column, column, delta < 0 ? ids[target] : ids.ElementAtOrDefault(target + 1));
    }

    ContextMenu? CardMenu(JsonObject task, LayoutColumn column)
    {
        var menu = new ContextMenu();
        var canOrder = TaskDrops.BoardKey(column.Kind) is not null;
        var index = column.Tasks.FindIndex(t => t.Id() == task.Id());
        if (canOrder)
        {
            menu.Items.Add(new MenuItem { Header = "Move Up", IsEnabled = index > 0, Command = new Relay(() => _ = MoveWithin(task, column, -1)) });
            menu.Items.Add(new MenuItem { Header = "Move Down", IsEnabled = index >= 0 && index < column.Tasks.Count - 1, Command = new Relay(() => _ = MoveWithin(task, column, 1)) });
        }
        var targets = _columns.Where(c => c != column && BoardMoves.Drop(column.Kind, c.Kind) is not null).ToList();
        if (targets.Count > 0)
        {
            if (menu.Items.Count > 0) menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "Move to", ItemsSource = targets.Select(c => (object)new MenuItem { Header = c.Subtitle is null ? c.Title : c.Title + " · " + c.Subtitle, Command = new Relay(() => _ = Drop(task, column, c)) }).ToList() });
        }
        return menu.Items.Count > 0 ? menu : null;
    }

    /// <summary>Applies what dropping a card on a column means (a day: reschedule; a section or project: move).</summary>
    public async Task Drop(JsonObject task, LayoutColumn from, LayoutColumn to)
    {
        if (BoardMoves.Drop(from.Kind, to.Kind) is not { } move) return;
        var actions = TaskActions.Current;
        if (move.Day is { } day && Wire.ParseDay(day) is { } date) await actions.ScheduleAsync([task], date);
        else if (move.MovesProject) await actions.MoveAsync([task], move.ProjectId, move.SectionId);
    }
}
