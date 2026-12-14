using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Calendar;
using Taskfold.App.Views.Drag;
using Taskfold.App.Views.Rows;
using Taskfold.Core;

namespace Taskfold.App.Views.Board;

/// <summary>
/// A list scope as a board: columns are the sections of a project, the days of Upcoming, or the projects of Today, labels,
/// the Inbox and filters. Drag a card to another column to move or reschedule it; add a card at the foot of a column.
/// </summary>
public sealed class BoardView : UserControl
{
    const double ColumnWidth = 284, Spacing = 14;
    /// <summary>The board's one side margin: title, strip and the column maths all start here.</summary>
    const double Inset = 28;

    readonly ShellModel _model;
    readonly AppHost _host;
    readonly TaskScope _scope;
    readonly ViewPreferences.Settings _settings;
    readonly List<LayoutColumn> _columns;
    readonly List<Border> _frames = new();
    readonly Dictionary<LayoutColumn, ScrollViewer> _columnScrolls = new();
    readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, Spacing = Spacing, Margin = new Thickness(Inset, 6, Inset, 24) };
    readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly DispatcherTimer _edge = new() { Interval = TimeSpan.FromMilliseconds(16) };
    DateTime _edgeLast; Point _pointerInScroll;
    TopLevel? _topLevel;
    readonly Canvas _overlay = new() { IsHitTestVisible = false };

    readonly Dictionary<LayoutColumn, List<Border>> _cards = new();
    readonly Border _line = new() { Height = 2, CornerRadius = new CornerRadius(1), IsVisible = false, IsHitTestVisible = false };

    JsonObject? _dragTask; LayoutColumn? _dragFrom; Point _origin; bool _dragging; Border? _ghost; int _target = -1;
    DragSession? _session;
    /// <summary>The card the dragged one would land in front of (null: at the end of the column).</summary>
    string? _before;
    bool _hasSlot;

    /// <summary>The scroller holding a column's cards (for the self test).</summary>
    internal ScrollViewer? ScrollOf(LayoutColumn column) => _columnScrolls.GetValueOrDefault(column);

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
        // The page title (with the project's dot) is on the workspace toolbar row, level with the view's actions.
        foreach (var column in _columns) _strip.Children.Add(BuildColumn(column));
        if (scope.Kind == TaskScopeKind.Project) _strip.Children.Add(AddSectionLane());
        _scroll.Content = _strip;
        // A column is as tall as the window allows (less the strip's margins and the horizontal scrollbar), then its cards scroll.
        _scroll.SizeChanged += (_, e) => FitColumns(e.NewSize.Height);
        FitColumns(Bounds.Height);
        var panel = new Panel();
        panel.Children.Add(_scroll); panel.Children.Add(_overlay);
        _overlay.Children.Add(_line);
        root.Children.Add(panel);
        Content = root;

        _strip.PointerPressed += OnPressed; _strip.PointerMoved += OnMoved; _strip.PointerReleased += OnReleased;
        _strip.PointerCaptureLost += OnCaptureLost;
        _edge.Tick += (_, _) => { var now = DateTime.UtcNow; var dt = Math.Min(0.1, (now - _edgeLast).TotalSeconds); _edgeLast = now; EdgeTick(dt); };
        DetachedFromVisualTree += (_, _) => { Views.Detail.DetailHooks.ReleaseOrder(this); StopEdge(); EndDrag(); CompletionLinger.FoldStarted -= OnFold; TaskCardParts.FlashRequested -= OnFlashRequested; _flashTimer.Stop(); };
        _flashTimer.Tick += (_, _) => TryFlash();
        AttachedToVisualTree += (_, _) =>
        {
            Views.Detail.DetailHooks.ClaimOrder(this, VisibleOrder);
            ViewOptions.ViewOptionCommands.Sync();
            CompletionLinger.FoldStarted += OnFold;
            TaskCardParts.FlashRequested += OnFlashRequested;
            _flashTimer.Start();
            Dispatcher.UIThread.Post(RestoreScroll, DispatcherPriority.Loaded);
            Dispatcher.UIThread.Post(() =>
            {
                RestoreScroll();
                if (_scrollHooked) return;   // once: a board attached again must not add a second set of handlers
                _scrollHooked = true;
                foreach (var s in _columnScrolls.Values) s.ScrollChanged += (_, _) => RememberScroll();
                _scroll.ScrollChanged += (_, _) => RememberScroll();
            }, DispatcherPriority.Background);
        };
    }

    /// <summary>The cards in the order they are shown (column by column, top to bottom): what Ctrl+Down / Ctrl+Up in an open card follow.</summary>
    internal IReadOnlyList<string> VisibleOrder() => _columns.SelectMany(c => c.Tasks).Select(t => t.Id()).ToList();

    void FitColumns(double height)
    {
        if (height <= 0) return;
        var max = Math.Max(240, height - _strip.Margin.Top - _strip.Margin.Bottom - 12);
        foreach (var frame in _frames) frame.MaxHeight = max;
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
        // A subtask hides under its parent only when the parent is in the same column; in another one it is a card of its own ("↳ Parent").
        var flat = ScopeTasks.For(_model, _scope, _settings, includeChildren: true);
        var columns = _scope.Kind == TaskScopeKind.Upcoming ? UpcomingColumns.Build(flat, today, _host.ZoneId)
            : ProjectColumns.Build(flat, OrganizationOrder.Sorted(_host.Rows("projects").Where(p => !p.Bool("is_archived"))));
        foreach (var column in columns)
        {
            var ids = column.Tasks.Select(t => t.Id()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            column.Tasks.RemoveAll(t => t.Str("parent_id") is { Length: > 0 } p && ids.Contains(p));
        }
        return columns;
    }

    // ---- Columns and cards ----

    Control BuildColumn(LayoutColumn column)
    {
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*"), Margin = new Thickness(4, 0, 4, 8) };
        var titles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var overdue = column.Kind.Type == "overdue";
        titles.Children.Add(Ui.Text(column.Title, 14, overdue ? "Crimson" : "TextPrimary", FontWeight.SemiBold));
        if (column.Subtitle is not null) titles.Children.Add(Ui.Text(column.Subtitle, 12, "TextSecondary"));
        // One plain count style, right after the title: regular weight, tabular digits, tertiary ink (as the Mac board header).
        var count = Ui.Text(column.OpenCount.ToString(), 14, "TextPrimary", FontWeight.Normal);
        count.Opacity = 0.75;
        count.FontFeatures = FontFeatureCollection.Parse("+tnum");
        titles.Children.Add(count);
        head.Children.Add(titles);
        AutomationProperties.SetName(head, $"{column.Title}, {column.OpenCount} {(column.OpenCount == 1 ? "task" : "tasks")}");

        var cards = new StackPanel { Spacing = 8 };
        var list = _cards[column] = new List<Border>();
        foreach (var task in column.Tasks) { var card = (Border)Card(task, column); list.Add(card); cards.Children.Add(card); }
        if (column.Tasks.Count == 0) cards.Children.Add(Ui.Text(column.Kind.Type == "day" ? "Nothing planned" : "No tasks", 12, "TextTertiary").WithMargin(4, 6, 0, 6));

        var addHost = new ContentControl();
        if (column.Kind.Type != "overdue") addHost.Content = AddButton(column, addHost);

        // The header and the "Add task" row stay put; the cards between them scroll on their own when the column is taller than the window.
        var body = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(head, Dock.Top); body.Children.Add(head);
        var addRow = addHost.WithMargin(0, 8, 0, 0);
        DockPanel.SetDock(addRow, Dock.Bottom); body.Children.Add(addRow);
        var scroller = new ScrollViewer { Content = cards, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        _columnScrolls[column] = scroller;
        body.Children.Add(scroller);
        var frame = new Border
        {
            // A plain tinted lane: no border of its own (the transparent one only exists so a drop target can light up without the layout moving).
            Width = ColumnWidth, Background = Ui.B("Tray"), CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 12, 10, 10), VerticalAlignment = VerticalAlignment.Top,
            BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(1.5), Child = body,
        };
        _frames.Add(frame);
        return frame;
    }

    /// <summary>
    /// A card is a row of the list laid out in a column: the same ring (project colour when done), hover fill, Schedule and "…" actions, date in its
    /// nearness colour, indicators and parent line (all from <see cref="TaskCardParts"/>), and the same linger when it is completed.
    /// </summary>
    Control Card(JsonObject task, LayoutColumn column)
    {
        var ring = TaskCardParts.Ring(task, _host, 18, new Thickness(0, 1, 0, 0));
        var text = new StackPanel { Spacing = 3 };
        text.Children.Add(TaskCardParts.Title(task, 14));
        if (_model.CardNote(task) is { Length: > 0 } note) text.Children.Add(new TextBlock { Text = note, Classes = { "note" }, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 });
        if (_model.CardParentLine(task) is { Length: > 0 } parent) text.Children.Add(new TextBlock { Text = parent, Classes = { "meta", "secondary" }, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 });
        Border? cardRef = null;   // assigned below; the "…" menu needs the card as its anchor (copying and Pick a date use it)
        var actions = TaskCardParts.Actions(task, _host, () => CardMenu(task, column, cardRef));
        actions.Margin = new Thickness(6, -5, -5, -5);

        // Metadata flows on one wrapping line of per-item controls: an item wraps whole, never mid-item, and a long one truncates.
        var meta = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 4 };
        var kind = column.Kind.Type;
        if (TaskCardParts.DateButton(task, _host, showDate: kind != "day") is { } date) meta.Children.Add(date);
        if (kind is not ("project" or "section") && Ui.ProjectOf(task, _host) is { } project)
            meta.Children.Add(MetaItem(project.StrOr("name"), "TextSecondary", FontWeight.Normal, Ui.ProjectBrush(task, _host)));
        if (Ui.Estimate(task) is { Length: > 0 } estimate) meta.Children.Add(MetaItem(estimate, "TextSecondary", FontWeight.Normal));
        if (_model.SubtaskProgress(task) is { Length: > 0 } progress) meta.Children.Add(MetaItem(progress, "TextSecondary", FontWeight.Normal));
        foreach (var name in task.Strings("labels").Select(id => _host.Find("labels", id)?.StrOr("name")).Where(n => !string.IsNullOrEmpty(n)))
            meta.Children.Add(MetaItem("#" + name, "TextSecondary", FontWeight.Normal));
        foreach (var item in TaskCardParts.IndicatorItems(_model.IndicatorsOf(task))) meta.Children.Add(item);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto") };
        grid.Children.Add(ring);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Grid.SetColumn(actions, 2); grid.Children.Add(actions);
        if (meta.Children.Count > 0) { Grid.SetRow(meta, 1); Grid.SetColumn(meta, 1); Grid.SetColumnSpan(meta, 2); meta.Margin = new Thickness(0, 3, 0, 0); grid.Children.Add(meta); }
        var face = new Border { Child = grid, Padding = new Thickness(10, 9) };
        face.Classes.Add("hoverRow");
        var card = cardRef = new Border
        {
            Child = face, Background = Ui.B("Surface"), BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), ClipToBounds = true,
            Tag = (task, column), Cursor = new Cursor(StandardCursorType.Hand), Focusable = true,
        };
        // Keyboard focus lifts the actions and the fill, as selection does in the list.
        card.GotFocus += (_, _) => face.Classes.Set("picked", card.IsKeyboardFocusWithin);
        card.LostFocus += (_, _) => face.Classes.Set("picked", card.IsKeyboardFocusWithin);
        AutomationProperties.SetName(card, task.StrOr("title"));
        card.KeyDown += (_, e) => OnCardKey(card, task, column, e);
        card.ContextRequested += (_, e) => { if (CardMenu(task, column, card) is { } menu) { menu.Open(card); e.Handled = true; } };
        return card;
    }

    /// <summary>Widest a metadata item may be: the card's inner width (column less its padding, card padding and the check column).</summary>
    const double MetaMaxWidth = ColumnWidth - 20 - 20 - 26;

    static Control MetaItem(string text, string ink, FontWeight weight, IBrush? pebble = null)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, MaxWidth = MetaMaxWidth };
        if (pebble is not null) row.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Fill = pebble, VerticalAlignment = VerticalAlignment.Center });
        var label = new TextBlock { Text = text, FontSize = 12, FontWeight = weight, Foreground = Ui.B(ink), TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, FontFeatures = FontFeatureCollection.Parse("+tnum") };
        row.Children.Add(label);
        return row;
    }

    Control AddButton(LayoutColumn column, ContentControl host)
    {
        var button = new Button
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new FluentIcons.Avalonia.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Add, FontSize = 14, Foreground = Ui.B("TextSecondary") }, Ui.Text("Add task", 14, "TextSecondary") } },
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(8, 6), CornerRadius = new CornerRadius(8),
        };
        button.Click += (_, _) =>
        {
            var box = new TextBox { Watermark = "New task", FontSize = 14 };
            Controls.QuickCompletionPopup.Attach(box, () => _scope.Kind == TaskScopeKind.Project ? _scope.Id : null);
            Controls.QuickHighlight.Mark(box, () => _scope.Kind == TaskScopeKind.Project ? _scope.Id : null);
            box.KeyDown += async (_, e) =>
            {
                if (e.Key == Key.Escape) { e.Handled = true; host.Content = AddButton(column, host); return; }
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                var text = box.Text ?? "";
                if (text.Trim().Length == 0) return;
                box.Text = "";
                await AddCard(text, column);
            };
            Controls.QuickCompletionPopup.Attach(box, () => column.Kind.Project.Length > 0 ? column.Kind.Project : _scope.Kind == TaskScopeKind.Project ? _scope.Id : null);
            // Click-away: what was typed is added (like Enter); an empty box just closes.
            box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (TopLevel.GetTopLevel(box) is null || box.IsKeyboardFocusWithin || !ReferenceEquals(host.Content, box)) return;
                var text = box.Text ?? "";
                host.Content = AddButton(column, host);
                if (text.Trim().Length > 0) _ = AddCard(text, column);
            }, DispatcherPriority.Input);
            host.Content = box;
            Dispatcher.UIThread.Post(() => box.Focus(), DispatcherPriority.Input);
        };
        return button;
    }

    /// <summary>Adds a task to a column and asks the board to scroll to its card and flash it once the board has rebuilt.</summary>
    async Task AddCard(string text, LayoutColumn column)
    {
        var added = await TaskActions.Current.AddAsync(text, BoardMoves.Defaults(column.Kind, _scope, _model.Today));
        if (added is not null) TaskCardParts.RequestFlash(added.Id());
    }

    // ---- Fold, flash and scroll ----

    static readonly Dictionary<string, (double X, Dictionary<string, double> Y)> s_scrolls = new();
    readonly DispatcherTimer _flashTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    bool _scrollHooked;

    /// <summary>A card was just added: look for it again (the timer may have stopped when nothing was pending).</summary>
    void OnFlashRequested() { if (!_flashTimer.IsEnabled) _flashTimer.Start(); }
    bool _restored;

    void OnFold(string id)
    {
        foreach (var card in _cards.Values.SelectMany(c => c))
            if (card.Tag is ValueTuple<JsonObject, LayoutColumn> t && string.Equals(t.Item1.Id(), id, StringComparison.OrdinalIgnoreCase)) { TaskCardParts.Fold(card); return; }
    }

    /// <summary>Finds the card just added (the board rebuilds after the add), scrolls to it inside its column and the strip, and flashes it.</summary>
    void TryFlash()
    {
        if (TaskCardParts.PendingFlash is not { } id) { _flashTimer.Stop(); return; }
        var card = _cards.Values.SelectMany(c => c).FirstOrDefault(c => c.Tag is ValueTuple<JsonObject, LayoutColumn> t && string.Equals(t.Item1.Id(), id, StringComparison.OrdinalIgnoreCase));
        if (card is null || card.Bounds.Height <= 0) return;
        _flashTimer.Stop();
        TaskCardParts.FlashDone();
        card.BringIntoView();
        if (card.Child is Border face) TaskCardParts.Flash(face);
    }

    void RememberScroll()
    {
        if (!_restored) return;
        s_scrolls[_scope.PreferenceKey] = (_scroll.Offset.X, _columnScrolls.ToDictionary(p => p.Key.Id, p => p.Value.Offset.Y));
    }

    void RestoreScroll()
    {
        if (s_scrolls.TryGetValue(_scope.PreferenceKey, out var saved))
        {
            _scroll.Offset = new Vector(saved.X, 0);
            foreach (var (column, scroller) in _columnScrolls) if (saved.Y.TryGetValue(column.Id, out var y)) scroller.Offset = new Vector(0, y);
        }
        _restored = true;
    }

    // ---- Drag a card to another column ----

    static (JsonObject Task, LayoutColumn Column)? CardAt(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Control { Tag: ValueTuple<JsonObject, LayoutColumn> tag }) return tag;
        return null;
    }

    static bool InButton(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Button or CheckRing) return true;
        return false;
    }

    int ColumnAt(Point p) => (int)Math.Floor((p.X - Inset) / (ColumnWidth + Spacing)) is var i && i >= 0 && i < _columns.Count && p.X - Inset - i * (ColumnWidth + Spacing) <= ColumnWidth ? i : -1;

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_strip).Properties.IsLeftButtonPressed || InButton(e.Source) || CardAt(e.Source) is not { } card) return;
        _dragTask = card.Task; _dragFrom = card.Column; _origin = e.GetPosition(_strip); _dragging = false; _pointerInScroll = e.GetPosition(_scroll);
        e.Pointer.Capture(_strip);
        // Escape is read on the window: the focus may sit anywhere while the button is down.
        _topLevel ??= TopLevel.GetTopLevel(this);
        _topLevel?.AddHandler(InputElement.KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _dragTask is not null) { e.Handled = true; CancelDrag(); }
    }

    void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_dragTask is not null) EndDrag();
    }

    /// <summary>Abandons the card drag: the card stays where it was and nothing is written (Escape, or the pointer capture going away).</summary>
    internal void CancelDrag()
    {
        if (_dragTask is null) return;
        EndDrag();
    }

    /// <summary>Clears all drag state, the ghost, the drop line and the edge scroll, without writing anything.</summary>
    void EndDrag()
    {
        StopEdge();
        _topLevel?.RemoveHandler(InputElement.KeyDownEvent, OnKey);
        _topLevel = null;
        _dragTask = null; _dragFrom = null; _dragging = false; _target = -1; _session = null; _before = null; _hasSlot = false; _line.IsVisible = false;
        if (_ghost is not null) { _overlay.Children.Remove(_ghost); _ghost = null; }
        for (var i = 0; i < _frames.Count; i++) Highlight(i, false);
    }

    void StopEdge() => _edge.Stop();

    /// <summary>The trailing lane of a project board: a dashed outline that adds a section.</summary>
    Control AddSectionLane()
    {
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, Children = { new FluentIcons.Avalonia.SymbolIcon { Symbol = FluentIcons.Common.Symbol.Add, FontSize = 14, Foreground = Ui.B("TextSecondary") }, Ui.Text("Add section", 14, "TextSecondary") } };
        var button = new Button { Content = label, Width = ColumnWidth * 0.62, Height = 44, VerticalAlignment = VerticalAlignment.Top, HorizontalContentAlignment = HorizontalAlignment.Center, Background = Brushes.Transparent, BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
        button.Click += (_, _) => Shell.Run("section.new");
        AutomationProperties.SetName(button, "Add section");
        return button;
    }

    /// <summary>Arrow keys between cards (up and down inside a column, left and right to the neighbouring column), Enter opens, Space completes.</summary>
    void OnCardKey(Border card, JsonObject task, LayoutColumn column, KeyEventArgs e)
    {
        var cards = CardsOf(column);
        var index = cards.ToList().IndexOf(card);
        Border? next = null;
        switch (e.Key)
        {
            case Key.Up when index > 0: next = cards[index - 1]; break;
            case Key.Down when index >= 0 && index < cards.Count - 1: next = cards[index + 1]; break;
            case Key.Left or Key.Right:
                var at = _columns.IndexOf(column) + (e.Key == Key.Left ? -1 : 1);
                while (at >= 0 && at < _columns.Count && CardsOf(_columns[at]).Count == 0) at += e.Key == Key.Left ? -1 : 1;
                if (at >= 0 && at < _columns.Count) next = CardsOf(_columns[at])[Math.Min(Math.Max(index, 0), CardsOf(_columns[at]).Count - 1)];
                break;
            case Key.Enter: Shell.OpenTask?.Invoke(task.Id()); e.Handled = true; return;
            case Key.Space: _ = TaskActions.Current.ToggleAsync(task); e.Handled = true; return;
            default: return;
        }
        e.Handled = true;
        if (next is null) return;
        next.Focus();
        next.BringIntoView();
    }

    void Highlight(int column, bool on)
    {
        if (column < 0 || column >= _frames.Count) return;
        _frames[column].BorderBrush = on ? Ui.B("Accent") : Brushes.Transparent;
        _frames[column].Background = on ? Ui.B("AccentTint") : Ui.B("Tray");
    }

    /// <summary>One step of the edge auto-scroll: moves the strip toward the edge the pointer is pushing against, in proportion to how deep it is in the zone.</summary>
    internal void EdgeTick(double seconds)
    {
        if (!_dragging) { StopEdge(); return; }
        if (_pointerInScroll.Y < 0 || _pointerInScroll.Y > _scroll.Bounds.Height) return;
        var v = BoardEdgeScroll.Velocity(_pointerInScroll.X, _scroll.Viewport.Width);
        if (v == 0) return;
        var x = BoardEdgeScroll.Offset(_scroll.Offset.X, v * seconds, _scroll.Extent.Width, _scroll.Viewport.Width);
        if (Math.Abs(x - _scroll.Offset.X) < 0.01) return;
        _scroll.Offset = new Vector(x, _scroll.Offset.Y);
        // The strip moved under a resting pointer: re-pick the column and the drop line from the pointer's new place on it.
        MoveTo(_scroll.TranslatePoint(_pointerInScroll, _strip) ?? default);
    }

    void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTask is null) return;
        var p = e.GetPosition(_strip);
        _pointerInScroll = e.GetPosition(_scroll);
        if (!_dragging && (Math.Abs(p.X - _origin.X) > 5 || Math.Abs(p.Y - _origin.Y) > 5))
        {
            _dragging = true;
            _ghost = new Border { Background = Ui.B("Surface"), BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 8), Opacity = 0.95, Width = 240, Child = new TextBlock { Text = _dragTask.StrOr("title"), FontSize = 14, TextWrapping = TextWrapping.Wrap, Foreground = Ui.B("TextPrimary") } };
            _overlay.Children.Add(_ghost);
            _edgeLast = DateTime.UtcNow; _edge.Start();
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
        if (_target >= 0 && _target != target) Highlight(_target, false);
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
            Highlight(target, true);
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
                else Highlight(target, true);
            }
            return;
        }
        if (BoardMoves.Drop(_dragFrom.Kind, column.Kind) is not null) Highlight(target, true);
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
        EndDrag();
        e.Pointer.Capture(null);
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

    internal ContextMenu? CardMenu(JsonObject task, LayoutColumn column, Visual? anchor = null)
    {
        var canOrder = TaskDrops.BoardKey(column.Kind) is not null;
        var index = column.Tasks.FindIndex(t => t.Id() == task.Id());
        IEnumerable<object> Planning()
        {
            var targets = _columns.Where(c => c != column && BoardMoves.Drop(column.Kind, c.Kind) is not null).ToList();
            if (targets.Count > 0)
                yield return new MenuItem { Header = "Move to column", ItemsSource = targets.Select(c => (object)new MenuItem { Header = c.Subtitle is null ? c.Title : c.Title + " \u00B7 " + c.Subtitle, Command = new Relay(() => _ = Drop(task, column, c)) }).ToList() };
        }
        IEnumerable<object> Arrange()
        {
            if (!canOrder) yield break;
            yield return new MenuItem { Header = "Move up", IsEnabled = index > 0, Command = new Relay(() => _ = MoveWithin(task, column, -1)) };
            yield return new MenuItem { Header = "Move down", IsEnabled = index >= 0 && index < column.Tasks.Count - 1, Command = new Relay(() => _ = MoveWithin(task, column, 1)) };
        }
        return TaskMenu.Build(_host, [task], task, anchor, new TaskMenuOptions { Keys = "card", Planning = Planning, Arrange = Arrange });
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
