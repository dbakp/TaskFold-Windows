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

    // ---- Collapse and selection state ----

    /// <summary>The parts of a column that the collapse chevron changes.</summary>
    sealed record ColumnParts(Border Frame, Button Toggle, FluentIcons.Avalonia.SymbolIcon Chevron, ScrollViewer Scroll, Control AddRow);
    readonly Dictionary<LayoutColumn, ColumnParts> _parts = new();
    /// <summary>The ids of the collapsed columns of this board (kept in the device settings under the board's key).</summary>
    readonly HashSet<string> _collapsed = new(StringComparer.Ordinal);
    string CollapsedKey => "board.collapsed." + _scope.PreferenceKey;

    /// <summary>The selected cards (by task id), the card a Shift range starts from, and the cards the drag in progress carries.</summary>
    readonly HashSet<string> _selected = new(StringComparer.OrdinalIgnoreCase);
    string? _anchor;
    List<JsonObject> _dragSet = new();
    HashSet<string> _dragIds = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A plain press on a card inside a multi-selection: the selection narrows to it on release unless the press became a drag.</summary>
    string? _pendingNarrow;
    /// <summary>What the board keeps while it is rebuilt under the user (every data change rebuilds it): the selection, and the card the keyboard was on.</summary>
    static (string Scope, List<string> Ids, string? Anchor)? s_kept;
    static (string Scope, string Id)? s_focus;
    static BoardView? s_active;
    static BoardView? s_holder;

    /// <summary>True while a card is held (pressed or being dragged) on a board. The workspace puts off rebuilding the board for data changes until it ends: a rebuild would drop the card in hand.</summary>
    internal static bool Holding => s_holder is not null;

    /// <summary>Raised when the card in hand is let go, cancelled, or the board went away.</summary>
    internal static event Action? HoldEnded;

    /// <summary>Preview only: the next board of this scope opens with these cards selected.</summary>
    internal static void KeepSelection(string scopeKey, IEnumerable<string> ids) { var list = ids.ToList(); s_kept = (scopeKey, list, list.LastOrDefault()); }

    /// <summary>
    /// The board on screen, if any. This is the hook for commands that act on a selection (the Task menu, shortcuts): the selected cards of the
    /// board in board order, as the records are now. Empty when no board is showing or nothing is selected.
    /// </summary>
    public static IReadOnlyList<JsonObject> ActiveSelection => s_active?.SelectedTasks ?? [];

    /// <summary>Raised whenever the selection of any board changes (commands may refresh their enabled state).</summary>
    public static event Action? SelectionChanged;

    /// <summary>The selected cards' tasks in board order (as the records are now).</summary>
    public IReadOnlyList<JsonObject> SelectedTasks => VisibleCards().Select(c => TaskOf(c)).Where(t => _selected.Contains(t.Id())).Select(t => _host.Find("tasks", t.Id()) ?? t).ToList();

    /// <summary>The ids of the selected cards in board order.</summary>
    internal IReadOnlyList<string> SelectedIds => VisibleCards().Select(IdOf).Where(_selected.Contains).ToList();

    /// <summary>Whether a column is collapsed (for the self test).</summary>
    internal bool IsCollapsed(LayoutColumn column) => _collapsed.Contains(column.Id);

    /// <summary>The collapse button in a column's header (for the self test).</summary>
    internal Button? ToggleOf(LayoutColumn column) => _parts.GetValueOrDefault(column)?.Toggle;

    /// <summary>Collapses or expands a column and remembers it for this board.</summary>
    internal void SetCollapsed(LayoutColumn column, bool collapsed)
    {
        if (collapsed == _collapsed.Contains(column.Id)) return;
        if (collapsed) _collapsed.Add(column.Id); else _collapsed.Remove(column.Id);
        _host.Settings.Set(CollapsedKey, string.Join("\n", _collapsed.OrderBy(x => x, StringComparer.Ordinal)));
        ApplyCollapsed(column, true);
    }

    static ValueTuple<JsonObject, LayoutColumn> TagOf(Border card) => (ValueTuple<JsonObject, LayoutColumn>)card.Tag!;
    static JsonObject TaskOf(Border card) => TagOf(card).Item1;
    static string IdOf(Border card) => TaskOf(card).Id();

    /// <summary>The cards that can be seen and picked: those of the columns that are not collapsed, in board order.</summary>
    IEnumerable<Border> VisibleCards() => _columns.Where(c => !_collapsed.Contains(c.Id)).SelectMany(CardsOf);
    IEnumerable<Border> AllCards() => _cards.Values.SelectMany(c => c);

    /// <summary>The scroller holding a column's cards (for the self test).</summary>
    internal ScrollViewer? ScrollOf(LayoutColumn column) => _columnScrolls.GetValueOrDefault(column);

    /// <summary>The columns, in order (for the self test).</summary>
    internal IReadOnlyList<LayoutColumn> Columns => _columns;
    /// <summary>The card controls of a column, in order (for the self test).</summary>
    internal IReadOnlyList<Border> CardsOf(LayoutColumn column) => _cards.TryGetValue(column, out var list) ? list : [];
    /// <summary>The drop line while a card is held over a column, in the coordinates of the board strip's overlay (null when hidden).</summary>
    /// <summary>The drop line control itself (for the self test, which counts how often it is toggled).</summary>
    internal Border DropLine => _line;
    /// <summary>A card is held (pressed, or being dragged) on this board.</summary>
    internal bool IsHeld => _dragTask is not null;
    /// <summary>The ghost that follows the pointer, while a drag is on (for the self test).</summary>
    internal Border? Ghost => _ghost;
    /// <summary>The column the held card is over (-1: none), for the self test.</summary>
    internal int TargetColumn => _target;
    internal Rect? LineRect => _line.IsVisible ? new Rect(Canvas.GetLeft(_line), Canvas.GetTop(_line), _line.Width, _line.Height) : null;

    public BoardView(ShellModel model, TaskScope scope, ViewPreferences.Settings settings)
    {
        _model = model; _host = model.Host; _scope = scope; _settings = settings;
        _columns = BuildColumns();
        foreach (var id in _host.Settings.String(CollapsedKey).Split('\n', StringSplitOptions.RemoveEmptyEntries)) _collapsed.Add(id);
        var root = new DockPanel();
        // The page title (with the project's dot) is on the workspace toolbar row, level with the view's actions.
        foreach (var column in _columns) _strip.Children.Add(BuildColumn(column));
        if (scope.Kind == TaskScopeKind.Project) _strip.Children.Add(AddSectionLane());
        foreach (var column in _columns) ApplyCollapsed(column, false);
        RestoreSelection();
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
        DetachedFromVisualTree += (_, _) =>
        {
            // A rebuild puts a new board of the same scope in place at once; leaving the board (another view) forgets an open add box.
            var scope = _scope.PreferenceKey;
            Dispatcher.UIThread.Post(() => { if (s_openAdd is { } open && open.Scope == scope && s_active?._scope.PreferenceKey != scope) s_openAdd = null; }, DispatcherPriority.Background);
        };
        DetachedFromVisualTree += (_, _) => { if (ReferenceEquals(s_active, this)) s_active = null; Views.Detail.DetailHooks.ReleaseOrder(this); StopEdge(); EndDrag(); CompletionLinger.FoldStarted -= OnFold; TaskCardParts.FlashRequested -= OnFlashRequested; _flashTimer.Stop(); };
        _flashTimer.Tick += (_, _) => TryFlash();
        AttachedToVisualTree += (_, _) =>
        {
            s_active = this;
            Views.Detail.DetailHooks.ClaimOrder(this, VisibleOrder);
            Dispatcher.UIThread.Post(RestoreFocus, DispatcherPriority.Loaded);
            ViewOptions.ViewOptionCommands.Sync();
            CompletionLinger.FoldStarted += OnFold;
            TaskCardParts.FlashRequested += OnFlashRequested;
            _flashTimer.Start();
            RestoreDuringLayout();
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
    internal IReadOnlyList<string> VisibleOrder() => _columns.Where(c => !_collapsed.Contains(c.Id)).SelectMany(c => c.Tasks).Select(t => t.Id()).ToList();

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
        var chevron = new FluentIcons.Avalonia.SymbolIcon { Symbol = FluentIcons.Common.Symbol.ChevronDown, FontSize = 12, Foreground = Ui.B("TextSecondary"), VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(chevron);
        var overdue = column.Kind.Type == "overdue";
        titles.Children.Add(Ui.Text(column.Title, 14, overdue ? "Crimson" : "TextPrimary", FontWeight.SemiBold));
        if (column.Subtitle is not null) titles.Children.Add(Ui.Text(column.Subtitle, 12, "TextSecondary"));
        // One plain count style, right after the title: regular weight, tabular digits, tertiary ink (as the Mac board header).
        var count = Ui.Text(column.OpenCount.ToString(), 14, "TextPrimary", FontWeight.Normal);
        count.Opacity = 0.75;
        count.FontFeatures = FontFeatureCollection.Parse("+tnum");
        titles.Children.Add(count);
        // The whole title is the collapse button, as on the Mac (chevron, title, count).
        var toggle = new Button
        {
            Content = titles, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(4, 3), Margin = new Thickness(-4, -3),
            HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(6), Cursor = new Cursor(StandardCursorType.Hand), Tag = "board-collapse",
        };
        toggle.Click += (_, e) => { e.Handled = true; SetCollapsed(column, !_collapsed.Contains(column.Id)); };
        head.Children.Add(toggle);

        var cards = new StackPanel { Spacing = 8 };
        var list = _cards[column] = new List<Border>();
        foreach (var task in column.Tasks) { var card = (Border)Card(task, column); list.Add(card); cards.Children.Add(card); }
        if (column.Tasks.Count == 0) cards.Children.Add(Ui.Text(column.Kind.Type == "day" ? "Nothing planned" : "No tasks", 12, "TextTertiary").WithMargin(4, 6, 0, 6));

        var addHost = new ContentControl();
        if (column.Kind.Type != "overdue")
            addHost.Content = s_openAdd is { } open && open.Scope == _scope.PreferenceKey && open.Column == column.Id
                ? AddBox(column, addHost, open.Text, open.Caret, open.Declines)
                : AddButton(column, addHost);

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
        _parts[column] = new ColumnParts(frame, toggle, chevron, scroller, addRow);
        return frame;
    }

    /// <summary>Shows a column as collapsed (header only, the chevron pointing right) or expanded, and says so to assistive tech.</summary>
    void ApplyCollapsed(LayoutColumn column, bool user)
    {
        if (!_parts.TryGetValue(column, out var p)) return;
        var collapsed = _collapsed.Contains(column.Id);
        p.Scroll.IsVisible = !collapsed;
        p.AddRow.IsVisible = !collapsed;
        p.Chevron.Symbol = collapsed ? FluentIcons.Common.Symbol.ChevronRight : FluentIcons.Common.Symbol.ChevronDown;
        var n = column.OpenCount;
        AutomationProperties.SetName(p.Toggle, $"{column.Title}, {n} {(n == 1 ? "task" : "tasks")}, {(collapsed ? "collapsed" : "expanded")}");
        ToolTip.SetTip(p.Toggle, collapsed ? "Expand column" : "Collapse column");
        if (!user || !collapsed) return;
        // Hidden cards leave the selection (their keyboard focus moves to the header, so the keys carry on from there).
        var hidden = CardsOf(column).Select(IdOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_selected.Overlaps(hidden)) SetSelection(_selected.Where(id => !hidden.Contains(id)), null, follow: false);
        if (CardsOf(column).Any(c => c.IsKeyboardFocusWithin)) p.Toggle.Focus();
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
        card.GotFocus += (_, _) => { Look(card); s_focus = (_scope.PreferenceKey, task.Id()); };
        card.LostFocus += (_, _) =>
        {
            Look(card);
            // Focus that left for somewhere else is forgotten; a rebuild (this card is then no longer on screen) keeps it for the new board.
            Dispatcher.UIThread.Post(() =>
            {
                if (TopLevel.GetTopLevel(this) is not { } top || (top.FocusManager?.GetFocusedElement() is Visual f && (f == this || this.IsVisualAncestorOf(f)))) return;
                if (s_focus is { } kept && kept.Id == task.Id() && kept.Scope == _scope.PreferenceKey) s_focus = null;
            }, DispatcherPriority.Background);
        };
        AutomationProperties.SetName(card, task.StrOr("title"));
        card.KeyDown += (_, e) => OnCardKey(card, task, column, e);
        card.ContextRequested += (_, e) => { if (CardMenu(task, column, card) is { } menu) { menu.Open(card); e.Handled = true; } };
        return card;
    }

    /// <summary>The look of a card: lifted (hover fill and actions) while it is selected or holds the keyboard.</summary>
    void Look(Border card)
    {
        if (card.Child is Border face) face.Classes.Set("picked", _selected.Contains(IdOf(card)) || card.IsKeyboardFocusWithin);
    }

    // ---- Selection ----

    /// <summary>Selects exactly these cards (those on screen, in board order). <paramref name="follow"/>: an open task card follows to the new single selection (the keyboard way).</summary>
    internal void SetSelection(IEnumerable<string> ids, string? anchor, bool notify = true, bool follow = false)
    {
        var wanted = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ordered = VisibleCards().Select(IdOf).Where(wanted.Contains).ToList();
        var changed = !_selected.SetEquals(ordered);
        _selected.Clear();
        foreach (var id in ordered) _selected.Add(id);
        _anchor = anchor ?? ordered.LastOrDefault();
        foreach (var card in AllCards()) Look(card);
        s_kept = (_scope.PreferenceKey, ordered, _anchor);
        if (!notify) return;
        if (changed) SelectionChanged?.Invoke();
        if (changed || follow) this.FindAncestorOfType<WorkspaceView>()?.BoardSelectionChanged(ordered, follow);
    }

    /// <summary>A rebuilt board (any change to the data rebuilds it) gets the selection back, minus cards that are gone.</summary>
    void RestoreSelection()
    {
        if (s_kept is not { } kept || kept.Scope != _scope.PreferenceKey) { s_kept = null; return; }
        var present = VisibleCards().Select(IdOf).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = kept.Ids.Where(present.Contains).ToList();
        foreach (var id in ids) _selected.Add(id);
        _anchor = kept.Anchor is { } a && present.Contains(a) ? a : ids.LastOrDefault();
        foreach (var card in AllCards()) Look(card);
        s_kept = (kept.Scope, ids, _anchor);
    }

    /// <summary>The keyboard goes back to the card it was on when the board was rebuilt under it (a completed or edited task rebuilds the board).</summary>
    void RestoreFocus()
    {
        if (s_focus is not { } kept || kept.Scope != _scope.PreferenceKey || TopLevel.GetTopLevel(this) is not { } top) return;
        var focused = top.FocusManager?.GetFocusedElement();
        if (focused is TextBox || (focused is Visual v && v != top && !this.IsVisualAncestorOf(v) && v is not Window)) return;
        if (AllCards().FirstOrDefault(c => string.Equals(IdOf(c), kept.Id, StringComparison.OrdinalIgnoreCase)) is { } card && card.IsEffectivelyVisible) card.Focus();
    }

    /// <summary>Cards between two cards (inclusive) in board order, for a Shift range.</summary>
    IEnumerable<string> Range(string from, string to)
    {
        var order = VisibleCards().Select(IdOf).ToList();
        var a = order.FindIndex(x => string.Equals(x, from, StringComparison.OrdinalIgnoreCase));
        var b = order.FindIndex(x => string.Equals(x, to, StringComparison.OrdinalIgnoreCase));
        if (a < 0) return b < 0 ? [] : [order[b]];
        if (b < 0) return [order[a]];
        return order.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1);
    }

    /// <summary>Applies a Ctrl or Shift click (or key) on a card to the selection: Ctrl toggles it, Shift extends from the anchor, both together add the range.</summary>
    void Pick(string id, bool ctrl, bool shift)
    {
        if (shift)
        {
            var range = Range(_anchor ?? id, id);
            SetSelection(ctrl ? _selected.Concat(range) : range, _anchor ?? id);
        }
        else if (ctrl)
        {
            var next = _selected.ToList();
            if (next.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase)) == 0) next.Add(id);
            SetSelection(next, id);
        }
        else SetSelection([id], id);
    }

    /// <summary>The tasks an action on this card applies to: the whole selection when the card is part of it, else the card alone.</summary>
    List<JsonObject> ActingOn(JsonObject task)
        => _selected.Contains(task.Id()) ? SelectedTasks.ToList() is { Count: > 0 } selected ? selected : [task] : [task];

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
        button.Click += (_, _) => host.Content = AddBox(column, host, "", 0, new QuickComposer());
        return button;
    }

    /// <summary>
    /// The add box open at the foot of a column, kept across rebuilds of the board: any data change (a sync, the activity read, a write) builds
    /// a new board, and the box used to vanish under the person's typing. The new board opens it again with the same text, caret and kept words.
    /// </summary>
    static (string Scope, string Column, string Text, int Caret, QuickComposer Declines)? s_openAdd;

    /// <summary>The add box of a column: Enter adds a card and keeps the box for the next one, Esc closes it, a click away adds what was typed.</summary>
    Control AddBox(LayoutColumn column, ContentControl host, string text, int caret, QuickComposer declines)
    {
        var box = new TextBox { Watermark = "New task", FontSize = 14, Text = text };
        var scope = _scope.PreferenceKey;
        void Remember() { if (TopLevel.GetTopLevel(box) is not null || s_openAdd is null) s_openAdd = (scope, column.Id, box.Text ?? "", box.CaretIndex, declines); }
        void Close() { s_openAdd = null; host.Content = AddButton(column, host); }
        // Words kept as text (Esc on a suggestion, or a click on a marked word) stay in the title.
        string? Project() => column.Kind.Project.Length > 0 ? column.Kind.Project : _scope.Kind == TaskScopeKind.Project ? _scope.Id : null;
        Controls.QuickCompletionPopup.Attach(box, Project, declines: declines);
        Controls.QuickHighlight.Mark(box, Project, declines: declines);
        box.TextChanged += (_, _) => { if ((box.Text ?? "").Trim().Length == 0) declines.ClearDeclined(); Remember(); };
        box.PropertyChanged += (_, e) => { if (e.Property == TextBox.CaretIndexProperty) Remember(); };
        box.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape) { e.Handled = true; Close(); return; }
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            var typed = box.Text ?? "";
            if (typed.Trim().Length == 0) return;
            var kept = declines.Disabled();
            box.Text = "";
            await AddCard(typed, column, kept);
        };
        // Click-away: what was typed is added (like Enter); an empty box just closes. A box taken away by a rebuild of the board is not a click-away.
        box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(box) is null || box.IsKeyboardFocusWithin || !ReferenceEquals(host.Content, box)) return;
            var typed = box.Text ?? "";
            var kept = declines.Disabled();
            Close();
            if (typed.Trim().Length > 0) _ = AddCard(typed, column, kept);
        }, DispatcherPriority.Input);
        s_openAdd = (scope, column.Id, text, caret, declines);
        Dispatcher.UIThread.Post(() =>
        {
            if (TopLevel.GetTopLevel(box) is null) return;
            box.Focus();
            box.CaretIndex = Math.Clamp(caret, 0, (box.Text ?? "").Length);
        }, DispatcherPriority.Input);
        return box;
    }

    /// <summary>Adds a task to a column and asks the board to scroll to its card and flash it once the board has rebuilt.</summary>
    async Task AddCard(string text, LayoutColumn column, ISet<string>? kept = null)
    {
        var added = await TaskActions.Current.AddAsync(text, BoardMoves.Defaults(column.Kind, _scope, _model.Today), kept);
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

    /// <summary>
    /// Puts each scroller back at its remembered place inside the new board's first layout pass, as soon as it knows its size, so the first frame
    /// already shows it there. Restoring only after the board was drawn (Loaded) made a scrolled column flash to its top and jump back on every
    /// change anywhere on the board, since a change rebuilds it.
    /// </summary>
    void RestoreDuringLayout()
    {
        if (!s_scrolls.TryGetValue(_scope.PreferenceKey, out var saved)) return;
        var armed = new System.Collections.Generic.List<(ScrollViewer Viewer, EventHandler<AvaloniaPropertyChangedEventArgs> Handler)>();
        void Arm(ScrollViewer viewer, Vector target)
        {
            if (target.X <= 0 && target.Y <= 0) return;
            EventHandler<AvaloniaPropertyChangedEventArgs>? handler = null;
            handler = (_, e) =>
            {
                if (e.Property != ScrollViewer.ExtentProperty && e.Property != ScrollViewer.ViewportProperty) return;
                if (viewer.Viewport.Width <= 0 || viewer.Viewport.Height <= 0) return;
                var maxX = Math.Max(0, viewer.Extent.Width - viewer.Viewport.Width);
                var maxY = Math.Max(0, viewer.Extent.Height - viewer.Viewport.Height);
                var at = new Vector(Math.Min(target.X, maxX), Math.Min(target.Y, maxY));
                if (viewer.Offset != at) viewer.Offset = at;
                if (maxX >= target.X - 0.5 && maxY >= target.Y - 0.5) viewer.PropertyChanged -= handler;
            };
            viewer.PropertyChanged += handler;
            armed.Add((viewer, handler));
        }
        Arm(_scroll, new Vector(saved.X, 0));
        foreach (var (column, scroller) in _columnScrolls) if (saved.Y.TryGetValue(column.Id, out var y)) Arm(scroller, new Vector(0, y));
        // Only the first layout is this method's business: once the board has settled, later size changes must not pull a scroller back.
        Dispatcher.UIThread.Post(() => { foreach (var (viewer, handler) in armed) viewer.PropertyChanged -= handler; }, DispatcherPriority.Background);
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

    static Border? CardControlAt(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Border { Tag: ValueTuple<JsonObject, LayoutColumn> } card) return card;
        return null;
    }

    static bool InButton(object? source)
    {
        for (var v = source as Visual; v is not null; v = v.GetVisualParent())
            if (v is Button or CheckRing) return true;
        return false;
    }

    /// <summary>
    /// The column under a point of the strip. The strip's own coordinates start at its first column (its margin lies outside them), and the gap between
    /// two columns belongs to the nearer one, so there is no dead strip where the drop line blinks out or the neighbouring column is lit.
    /// </summary>
    int ColumnAt(Point p) => (int)Math.Floor((p.X + Spacing / 2) / (ColumnWidth + Spacing)) is var i && i >= 0 && i < _columns.Count ? i : -1;

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(_strip).Properties.IsLeftButtonPressed || InButton(e.Source) || CardAt(e.Source) is not { } card) return;
        var control = CardControlAt(e.Source);
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        // Ctrl or Shift with a click picks cards (no drag, no open); a plain press on a card outside the selection selects just it.
        if (ctrl || shift) { control?.Focus(); Pick(card.Task.Id(), ctrl, shift); e.Handled = true; return; }
        if (!_selected.Contains(card.Task.Id())) SetSelection([card.Task.Id()], card.Task.Id());
        else if (_selected.Count > 1) _pendingNarrow = card.Task.Id();
        control?.Focus();
        _dragSet = ActingOn(card.Task); _dragIds = _dragSet.Select(t => t.Id()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        s_holder = this;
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
        var held = ReferenceEquals(s_holder, this);
        if (held) s_holder = null;
        StopEdge();
        _topLevel?.RemoveHandler(InputElement.KeyDownEvent, OnKey);
        _topLevel = null;
        _dragSet = new(); _dragIds = new(StringComparer.OrdinalIgnoreCase); _pendingNarrow = null;
        _dragTask = null; _dragFrom = null; _dragging = false; _target = -1; _lit = -1; _session = null; _before = null; _hasSlot = false; _line.IsVisible = false;
        if (_ghost is not null) { _overlay.Children.Remove(_ghost); _ghost = null; }
        for (var i = 0; i < _frames.Count; i++) Highlight(i, false);
        if (held) HoldEnded?.Invoke();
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

    /// <summary>
    /// Keys on a card. Arrows move between cards (up and down inside a column, left and right to the neighbouring open column) and select the one they land on;
    /// Shift extends the selection, Ctrl moves the keyboard without selecting and Ctrl+Space picks the card. Ctrl+A selects the column. Enter opens
    /// (several selected: the batch editor), Space completes, Delete deletes, Esc clears the selection.
    /// </summary>
    void OnCardKey(Border card, JsonObject task, LayoutColumn column, KeyEventArgs e)
    {
        if (e.Source is TextBox) return;
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var plain = e.KeyModifiers == KeyModifiers.None;
        var id = task.Id();
        var cards = CardsOf(column);
        var index = cards.ToList().IndexOf(card);
        Border? next = null;
        switch (e.Key)
        {
            case Key.Up when index > 0 && !e.KeyModifiers.HasFlag(KeyModifiers.Alt): next = cards[index - 1]; break;
            case Key.Down when index >= 0 && index < cards.Count - 1 && !e.KeyModifiers.HasFlag(KeyModifiers.Alt): next = cards[index + 1]; break;
            case Key.Up or Key.Down: e.Handled = !e.KeyModifiers.HasFlag(KeyModifiers.Alt); return;
            case Key.Left or Key.Right:
                var step = e.Key == Key.Left ? -1 : 1;
                var at = _columns.IndexOf(column) + step;
                while (at >= 0 && at < _columns.Count && (CardsOf(_columns[at]).Count == 0 || _collapsed.Contains(_columns[at].Id))) at += step;
                if (at >= 0 && at < _columns.Count) next = CardsOf(_columns[at])[Math.Min(Math.Max(index, 0), CardsOf(_columns[at]).Count - 1)];
                break;
            case Key.A when ctrl && !shift:
                SetSelection(cards.Select(IdOf), id);
                e.Handled = true; return;
            case Key.Space when ctrl && !shift:
                Pick(id, true, false);
                e.Handled = true; return;
            case Key.Escape when plain && _selected.Count > 0:
                SetSelection([], null, follow: true);
                e.Handled = true; return;
            case Key.Enter when plain || (ctrl && !shift):
                e.Handled = true;
                if (ActingOn(task) is { Count: > 1 } many) OpenBatchEditor(many.Select(t => t.Id()).ToList());
                else Shell.OpenTask?.Invoke(id);
                return;
            case Key.Space when plain:
                e.Handled = true;
                var toggle = ActingOn(task);
                _ = Platform.UiGuard.Run(async () => { if (toggle.Count == 1) await TaskActions.Current.ToggleAsync(toggle[0]); else await TaskActions.Current.CompleteSelectionAsync(toggle); }, "BoardKey");
                return;
            case Key.Delete when plain:
                e.Handled = true;
                var doomed = ActingOn(task);
                _ = Platform.UiGuard.Run(async () => { if (!TaskActions.Current.ReviewSharedDelete(doomed)) await TaskActions.Current.DeleteAsync(doomed); }, "BoardKey");
                return;
            default: return;
        }
        e.Handled = true;
        if (next is null) return;
        next.Focus();
        next.BringIntoView();
        var nextId = IdOf(next);
        if (shift) SetSelection(ctrl ? _selected.Concat(Range(_anchor ?? id, nextId)) : Range(_anchor ?? id, nextId), _anchor ?? id);
        else if (!ctrl) SetSelection([nextId], nextId, follow: true);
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
            _ghost = new Border { Background = Ui.B("Surface"), BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 8), Opacity = 0.95, Width = 240, Child = new TextBlock { Text = _dragSet.Count > 1 ? $"{_dragSet.Count} tasks" : _dragTask.StrOr("title"), FontSize = 14, TextWrapping = TextWrapping.Wrap, Foreground = Ui.B("TextPrimary") } };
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
        _target = target;
        var lit = -1; Rect? line = null;
        _hasSlot = false; _before = null;
        if (target >= 0 && _dragTask is not null && _dragFrom is not null)
        {
            var column = _columns[target];
            var key = TaskDrops.BoardKey(column.Kind);
            if (key is not null && (column == _dragFrom || BoardMoves.Drop(_dragFrom.Kind, column.Kind) is not null))
            {
                _session ??= NewSession();
                // A collapsed column shows no cards: a drop on it lands at its end, and only the column lights up.
                var cards = _collapsed.Contains(column.Id) ? new List<Border>() : CardsOf(column).Where(c => c.Tag is ValueTuple<JsonObject, LayoutColumn> t && !_dragIds.Contains(t.Item1.Id())).ToList();
                var before = cards.FirstOrDefault(c => (c.TranslatePoint(new Point(0, c.Bounds.Height / 2), _strip)?.Y ?? double.MaxValue) > p.Y);
                var beforeId = before is null ? null : ((ValueTuple<JsonObject, LayoutColumn>)before.Tag!).Item1.Id();
                _session.Propose(new DropSlot(key, beforeId));
                lit = target;
                if (_session.Target is { } slot)
                {
                    _before = slot.Before; _hasSlot = true;
                    var anchor = slot.Before is null ? cards.LastOrDefault() : cards.FirstOrDefault(c => ((ValueTuple<JsonObject, LayoutColumn>)c.Tag!).Item1.Id() == slot.Before);
                    if (anchor is not null && anchor.TranslatePoint(default, _overlay) is { } at)
                        line = new Rect(at.X, slot.Before is null ? at.Y + anchor.Bounds.Height + 3 : at.Y - 5, anchor.Bounds.Width, _line.Height);
                }
            }
            else if (BoardMoves.Drop(_dragFrom.Kind, column.Kind) is not null) lit = target;
        }
        // Only what changed is touched: the pointer moves many times over one slot, and toggling the line or the column look on every move re-lays-out the board.
        Light(lit);
        ShowLine(line);
    }

    int _lit = -1;

    /// <summary>Lights one column as the drop target (-1: none); a column that already has the look is left alone.</summary>
    void Light(int column)
    {
        if (column == _lit) return;
        Highlight(_lit, false);
        _lit = column;
        Highlight(column, true);
    }

    /// <summary>Puts the drop line at a place (null: hides it), changing only what differs from where it already is.</summary>
    void ShowLine(Rect? at)
    {
        if (at is not { } r) { if (_line.IsVisible) _line.IsVisible = false; return; }
        _line.Background ??= Ui.B("Crimson");
        if (Canvas.GetLeft(_line) != r.X) Canvas.SetLeft(_line, r.X);
        if (Canvas.GetTop(_line) != r.Y) Canvas.SetTop(_line, r.Y);
        if (_line.Width != r.Width) _line.Width = r.Width;
        if (!_line.IsVisible) _line.IsVisible = true;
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
        return new DragSession(_dragSet.Select(t => t.Id()).ToList(), lists, priorities);
    }

    async void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        var task = _dragTask; var from = _dragFrom; var dragging = _dragging; var target = _target;
        var before = _before; var hasSlot = _hasSlot; var set = _dragSet; var narrow = _pendingNarrow;
        EndDrag();
        e.Pointer.Capture(null);
        if (task is null || from is null) return;
        if (!dragging)
        {
            // A click inside a multi-selection narrows it to the card, then opens that task (as a click in the list does).
            if (narrow is not null) SetSelection([narrow], narrow);
            Shell.OpenTask?.Invoke(task.Id());
            return;
        }
        if (target < 0) return;
        if (hasSlot) await DropAt(set, from, _columns[target], before);
        else await Drop(set, from, _columns[target]);
    }

    /// <summary>Drops a card in front of another card of the column (null: at the end): a reorder inside its column, or a move to another day or section at that place.</summary>
    public Task DropAt(JsonObject task, LayoutColumn from, LayoutColumn to, string? before) => DropAt([task], from, to, before);

    /// <summary>The same for several cards at once (the selection that was dragged); they land together, in board order.</summary>
    public async Task DropAt(IReadOnlyList<JsonObject> tasks, LayoutColumn from, LayoutColumn to, string? before)
    {
        // Each card follows the rule of its OWN column (as MoveSet does): cards that cannot go to the target are left alone, cards already there reorder.
        var key = TaskDrops.BoardKey(to.Kind);
        var eligible = tasks.Where(t => OwnColumn(t, from) is { } src && (src == to || BoardMoves.Drop(src.Kind, to.Kind) is not null)).ToList();
        if (eligible.Count == 0) return;
        if (key is null) { await Drop(eligible, from, to); return; }
        if (eligible.Any(t => OwnColumn(t, from) == to) && _settings.SortBy != "manual")
        {
            eligible = eligible.Where(t => OwnColumn(t, from) != to).ToList();
            if (eligible.Count == 0) { Shell.Toast?.Invoke("Switch sorting to Default Order to arrange tasks by hand."); return; }
        }
        tasks = eligible;
        var visible = new Dictionary<string, IReadOnlyList<string>>();
        foreach (var column in _columns) if (TaskDrops.BoardKey(column.Kind) is { } k) visible[k] = column.Tasks.Select(t => t.Id()).ToList();
        await TaskDropActions.Current.DropInListAsync(tasks.Select(t => t.Id()).ToList(), new DropSlot(key, before), visible);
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

    /// <summary>The column a task sits in on this board (the clicked card's own column is passed in).</summary>
    LayoutColumn? ColumnOf(JsonObject task, JsonObject clicked, LayoutColumn clickedColumn)
        => task.Id() == clicked.Id() ? clickedColumn : BoardMoves.ColumnOf(_columns, task);

    /// <summary>
    /// The menu of a card. When the card is part of the selection it is the menu of the whole selection (the list's items: Complete, Schedule, Priority,
    /// Move to, deadlines, estimates, delete, and "Edit N tasks…"); a card outside the selection is selected first, so the menu is always about what is highlighted.
    /// </summary>
    internal ContextMenu? CardMenu(JsonObject task, LayoutColumn column, Visual? anchor = null)
    {
        if (!_selected.Contains(task.Id())) SetSelection([task.Id()], task.Id());
        var tasks = ActingOn(task);
        var multi = tasks.Count > 1;
        var canOrder = TaskDrops.BoardKey(column.Kind) is not null;
        var index = column.Tasks.FindIndex(t => t.Id() == task.Id());
        IEnumerable<object> Planning()
        {
            var targets = _columns.Where(c => tasks.Any(t => ColumnOf(t, task, column) is { } src && src != c && BoardMoves.Drop(src.Kind, c.Kind) is not null)).ToList();
            if (targets.Count > 0)
                yield return new MenuItem { Header = "Move to column", ItemsSource = targets.Select(c => (object)new MenuItem { Header = c.Subtitle is null ? c.Title : c.Title + " · " + c.Subtitle, Command = new Relay(() => _ = MoveSet(tasks, task, column, c)) }).ToList() };
        }
        IEnumerable<object> Arrange()
        {
            if (!canOrder) yield break;
            yield return new MenuItem { Header = "Move up", IsEnabled = index > 0, Command = new Relay(() => _ = MoveWithin(task, column, -1)) };
            yield return new MenuItem { Header = "Move down", IsEnabled = index >= 0 && index < column.Tasks.Count - 1, Command = new Relay(() => _ = MoveWithin(task, column, 1)) };
        }
        return TaskMenu.Build(_host, tasks, task, anchor, new TaskMenuOptions
        {
            Keys = "card", Planning = Planning, Arrange = Arrange,
            EditBatch = multi ? () => OpenBatchEditor(tasks.Select(t => t.Id()).ToList()) : null,
        });
    }

    /// <summary>Opens the batch editor (the workspace's card) for several tasks; false when no workspace is showing.</summary>
    internal bool OpenBatchEditor(IReadOnlyList<string> ids)
    {
        if (this.FindAncestorOfType<WorkspaceView>() is not { } workspace) return false;
        workspace.ShowBatchEditorFor(ids);
        return true;
    }

    /// <summary>Moves the cards that are not already there to another column (a day: reschedule; a section or project: move), keeping their order.</summary>
    async Task MoveSet(IReadOnlyList<JsonObject> tasks, JsonObject clicked, LayoutColumn clickedColumn, LayoutColumn to)
    {
        var moving = tasks.Where(t => ColumnOf(t, clicked, clickedColumn) is { } src && src != to).ToList();
        if (moving.Count == 0 || ColumnOf(moving[0], clicked, clickedColumn) is not { } first) return;
        await Drop(moving, first, to);
    }

    /// <summary>Applies what dropping a card on a column means (a day: reschedule; a section or project: move).</summary>
    public Task Drop(JsonObject task, LayoutColumn from, LayoutColumn to) => Drop([task], from, to);

    /// <summary>The same for several cards at once.</summary>
    public async Task Drop(IReadOnlyList<JsonObject> tasks, LayoutColumn from, LayoutColumn to)
    {
        // Each card applies the rule of its own column: those already in the target (or that cannot go there) are left alone.
        foreach (var group in tasks.Select(t => (Task: t, Col: OwnColumn(t, from))).Where(o => o.Col is not null).GroupBy(o => o.Col!))
        {
            if (BoardMoves.Drop(group.Key.Kind, to.Kind) is not { } move) continue;
            var actions = TaskActions.Current;
            var list = group.Select(o => o.Task).ToList();
            if (move.Day is { } day && Wire.ParseDay(day) is { } date) await actions.ScheduleAsync(list, date);
            else if (move.MovesProject) await actions.MoveAsync(list, move.ProjectId, move.SectionId);
        }
    }

    /// <summary>The column a dragged card sits in: the grabbed card's column when it is there, else wherever the board shows it.</summary>
    LayoutColumn? OwnColumn(JsonObject task, LayoutColumn grabbedFrom)
        => grabbedFrom.Tasks.Any(t => t.Id() == task.Id()) ? grabbedFrom : BoardMoves.ColumnOf(_columns, task);
}
