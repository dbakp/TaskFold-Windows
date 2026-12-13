using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Daily;
using Taskfold.Core;

namespace Taskfold.App.Views.Drag;

/// <summary>
/// The pointer side of dragging in the workspace: it turns pointer positions into the Core arithmetic (<see cref="DragSession"/>,
/// <see cref="TaskDrops"/>) and draws the drop line, the ghost and the target highlight on an overlay. Everything it writes goes through
/// <see cref="TaskDropActions"/>, which the self test calls directly. A drag covers task rows (one, or the whole selection), a subtask row
/// (reorders among its siblings) and the sidebar's favorites, projects and filters (reorder inside the group).
/// </summary>
public sealed class TaskDragController
{
    enum Mode { None, Tasks, Child, Sidebar }

    const double Threshold = 5;

    readonly Control _view;
    readonly ShellModel _model;
    readonly ListBox _list;
    readonly ScrollViewer _scroll;
    readonly ItemsControl _sidebar;
    readonly Canvas _layer;
    readonly Func<TodayHeaderView?> _header;
    readonly Action _remember;
    readonly Func<TaskDropActions> _drops;

    readonly Border _line = new() { Height = 2, CornerRadius = new CornerRadius(1), IsVisible = false, IsHitTestVisible = false };
    readonly Border _highlight = new() { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(8), IsVisible = false, IsHitTestVisible = false };
    readonly Border _ghost = new() { Padding = new Thickness(10, 6), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Opacity = 0.92, IsVisible = false, IsHitTestVisible = false, MaxWidth = 280 };
    readonly TextBlock _ghostText = new() { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Border _hint = new() { Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(6), IsVisible = false, IsHitTestVisible = false };
    readonly TextBlock _hintText = new() { Classes = { "caption" } };
    readonly DispatcherTimer _autoScroll = new() { Interval = TimeSpan.FromMilliseconds(40) };

    Mode _mode;
    bool _pending;
    Point _start, _last;
    object? _pressedRow;
    List<string> _pressSelection = new();
    bool _emptyGroupsShown;

    DragSession? _session;
    string _childId = "", _childParent = "";
    string? _childAnchor;
    string _sideGroup = "", _sideId = "";
    string? _sideBefore;
    bool _sideValid;
    TaskDrops.SidebarDrop? _sidebarTarget;
    bool _ringTarget;

    public TaskDragController(Control view, ShellModel model, ListBox list, ScrollViewer scroll, ItemsControl sidebar, Canvas layer,
        Func<TodayHeaderView?> header, Action remember, Func<TaskDropActions> drops)
    {
        _view = view; _model = model; _list = list; _scroll = scroll; _sidebar = sidebar; _layer = layer; _header = header; _remember = remember; _drops = drops;
        _ghost.Child = _ghostText;
        _hint.Child = _hintText;
        foreach (var piece in new Control[] { _highlight, _line, _hint, _ghost }) layer.Children.Add(piece);
        // Tunnelled with handled events too: the list box and the sidebar buttons take the press themselves.
        view.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
        _autoScroll.Tick += (_, _) => AutoScroll();
    }

    /// <summary>Whether a drag is in progress.</summary>
    public bool IsDragging => _mode != Mode.None;
    /// <summary>The session of a task drag (null otherwise).</summary>
    public DragSession? Session => _session;
    /// <summary>The drop line on the overlay, in view coordinates (null when it is hidden).</summary>
    public Rect? LineRect => _line.IsVisible ? new Rect(Canvas.GetLeft(_line), Canvas.GetTop(_line), _line.Width, _line.Height) : null;
    /// <summary>The highlighted target (a header, a sidebar row), in view coordinates.</summary>
    public Rect? HighlightRect => _highlight.IsVisible ? new Rect(Canvas.GetLeft(_highlight), Canvas.GetTop(_highlight), _highlight.Width, _highlight.Height) : null;
    /// <summary>The note beside the line ("Stays with P2"), or empty.</summary>
    public string HintText => _hint.IsVisible ? _hintText.Text ?? "" : "";
    /// <summary>Whether the ring is the drop target.</summary>
    public bool OverRing => _ringTarget;
    /// <summary>The sidebar destination under the pointer.</summary>
    public TaskDrops.SidebarDrop? SidebarTarget => _sidebarTarget;

    // ---- Pointer ----

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_mode != Mode.None) return;
        _pending = false;
        // Touch and pen drags on a row are row swipes (RowSwipeController); dragging with the mouse reorders.
        if (e.Pointer.Type != PointerType.Mouse) return;
        if (!e.GetCurrentPoint(_view).Properties.IsLeftButtonPressed || e.KeyModifiers != KeyModifiers.None || e.Source is not Visual source) return;
        var chain = source.GetSelfAndVisualAncestors().ToList();
        _start = _last = e.GetPosition(_view);

        if (chain.OfType<Button>().FirstOrDefault(b => b.DataContext is SidebarRow { IsItem: true } r && r.Group.Length > 0 && r.RecordId.Length > 0 && _sidebar.IsVisualAncestorOf(b)) is { } button)
        {
            var row = (SidebarRow)button.DataContext!;
            _sideGroup = row.Group; _sideId = row.RecordId; _pressedRow = row; _pending = true;
            return;
        }
        var item = chain.OfType<ListBoxItem>().FirstOrDefault(i => _list.IsVisualAncestorOf(i));
        if (item?.DataContext is not TaskLine task || task.Completed) return;
        foreach (var visual in chain)
        {
            if (visual == item) break;
            if (visual is Button or CheckRing or TextBox) return;
        }
        _pressedRow = task;
        _pressSelection = _list.SelectedItems?.OfType<TaskLine>().Select(r => r.Id).ToList() ?? new();
        _pending = true;
    }

    void OnMoved(object? sender, PointerEventArgs e)
    {
        if (!_pending && _mode == Mode.None) return;
        _last = e.GetPosition(_view);
        if (_mode == Mode.None)
        {
            var d = _last - _start;
            if (d.X * d.X + d.Y * d.Y < Threshold * Threshold) return;
            if (!Begin()) { _pending = false; return; }
            e.Pointer.Capture(_view);
        }
        Update(_last);
    }

    async void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        _pending = false;
        if (_mode == Mode.None) return;
        _last = e.GetPosition(_view);
        e.Pointer.Capture(null);
        await FinishAsync();
    }

    void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // A drop that is just finishing releases the capture itself; anything else (the window loses it) cancels.
        if (_mode != Mode.None && !_finishing) Cancel();
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _mode != Mode.None) { e.Handled = true; Cancel(); }
    }

    TopLevel? _topLevel;

    bool Begin()
    {
        // Escape is read on the window: the focus may sit anywhere (or nowhere) while the button is down.
        _topLevel = TopLevel.GetTopLevel(_view);
        _topLevel?.AddHandler(InputElement.KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        if (BeginMode()) return true;
        _topLevel?.RemoveHandler(InputElement.KeyDownEvent, OnKey);
        return false;
    }

    bool BeginMode()
    {
        switch (_pressedRow)
        {
            case SidebarRow row:
                _mode = Mode.Sidebar; _sideBefore = null; _sideValid = false;
                ShowGhost(row.Title);
                return true;
            case TaskLine { Depth: > 0 } child:
                _mode = Mode.Child; _childId = child.Id; _childParent = child.ParentId; _childAnchor = null;
                ShowGhost(child.Title);
                return true;
            case TaskLine task:
                var ids = _pressSelection.Contains(task.Id)
                    ? _model.Rows.OfType<TaskLine>().Where(r => _pressSelection.Contains(r.Id) && !r.Completed && r.Depth == 0).Select(r => r.Id).ToList()
                    : [task.Id];
                if (ids.Count == 0) ids = [task.Id];
                BeginTasks(ids);
                return true;
        }
        return false;
    }

    // ---- Task drags ----

    /// <summary>Starts a drag of these tasks (what a pointer drag does after the threshold). Public for the self test.</summary>
    internal void BeginTasks(IReadOnlyList<string> ids)
    {
        if (_topLevel is null) { _topLevel = TopLevel.GetTopLevel(_view); _topLevel?.AddHandler(InputElement.KeyDownEvent, OnKey, RoutingStrategies.Tunnel); }
        _mode = Mode.Tasks;
        _remember();
        // Empty This Evening and empty upcoming days become targets while a drag is on.
        if (_model.Scope?.Kind is TaskScopeKind.Today or TaskScopeKind.Upcoming) { _model.ShowEmptyGroups = true; _emptyGroupsShown = true; _model.RefreshList(); }
        var lists = new Dictionary<string, IReadOnlyList<string>>();
        var priorities = new Dictionary<string, int>();
        foreach (var row in _model.Rows)
        {
            if (row is HeaderRow { DropKey.Length: > 0 } h) lists.TryAdd(h.DropKey, new List<string>());
            else if (row is TaskLine { Depth: 0, DropKey.Length: > 0 } t)
            {
                if (!lists.TryGetValue(t.DropKey, out var list)) lists[t.DropKey] = list = new List<string>();
                ((List<string>)list).Add(t.Id);
                priorities[t.Id] = t.Priority;
            }
        }
        foreach (var t in _model.Rows.OfType<TaskLine>()) priorities.TryAdd(t.Id, t.Priority);
        _session = new DragSession(ids, lists, priorities);
        var first = _model.Rows.OfType<TaskLine>().FirstOrDefault(r => r.Id == ids[0])?.Title ?? "";
        ShowGhost(ids.Count > 1 ? $"{first}  +{ids.Count - 1}" : first);
        _autoScroll.Start();
    }

    void Update(Point p)
    {
        _last = p;
        _layerCursor(p);
        switch (_mode)
        {
            case Mode.Tasks: UpdateTasks(p); break;
            case Mode.Child: UpdateChild(p); break;
            case Mode.Sidebar: UpdateSidebar(p); break;
        }
    }

    void _layerCursor(Point p)
    {
        Canvas.SetLeft(_ghost, p.X + 14);
        Canvas.SetTop(_ghost, p.Y + 10);
    }

    List<Visual> ChainAt(Point p) => _view.InputHitTest(p) is Visual v ? v.GetSelfAndVisualAncestors().ToList() : new();

    /// <summary>Moves the pointer to a position (what pointer moves do). Public for the self test.</summary>
    internal void MoveTo(Point p) => Update(p);

    void UpdateTasks(Point p)
    {
        var session = _session!;
        var chain = ChainAt(p);
        _sidebarTarget = null; _ringTarget = false;
        HideTargets();

        // The day ring.
        var header = _header();
        if (header is not null && _view.TranslatePoint(p, header) is { } inHeader && header.HitsRing(inHeader) && header.ShowDropPreview(session.Ids))
        {
            _ringTarget = true; session.Propose(null);
            return;
        }
        header?.ClearDropPreview();

        // A sidebar destination.
        if (chain.OfType<Button>().FirstOrDefault(b => b.DataContext is SidebarRow { IsItem: true, Section.Scope: not null } && _sidebar.IsVisualAncestorOf(b)) is { } button
            && ((SidebarRow)button.DataContext!).Section!.Scope is { } scope && _drops().SidebarTargetOf(scope) is { } target)
        {
            _sidebarTarget = target; session.Propose(null);
            Highlight(button);
            return;
        }

        // A row or a header of the list.
        var item = chain.OfType<ListBoxItem>().FirstOrDefault(i => _list.IsVisualAncestorOf(i));
        switch (item?.DataContext)
        {
            case TaskLine row when row.DropKey.Length > 0:
            {
                // A subtask row stands for its top-level task (its lower half).
                var root = row;
                var upper = false;
                if (row.Depth > 0) root = RootOf(row) ?? row;
                else upper = p.Y < Centre(item);
                session.OverRow(root.DropKey, root.Id, upper);
                break;
            }
            case HeaderRow { DropKey.Length: > 0 } h:
                session.OverEnd(h.DropKey);
                break;
            default:
                session.Propose(null);
                break;
        }
        DrawTarget();
    }

    TaskLine? RootOf(TaskLine child)
    {
        var rows = _model.Rows;
        var index = rows.IndexOf(child);
        for (var i = index - 1; i >= 0; i--) if (rows[i] is TaskLine { Depth: 0 } root) return root;
        return null;
    }

    double Centre(Control c) => (c.TranslatePoint(default, _view)?.Y ?? 0) + c.Bounds.Height / 2;

    Rect RectOf(Control c) => new(c.TranslatePoint(default, _layer) ?? default, c.Bounds.Size);

    void DrawTarget()
    {
        var session = _session!;
        _hint.IsVisible = false;
        if (session.Target is not { } slot) return;
        if (slot.Before is { } before)
        {
            var index = IndexOfTask(before);
            if (index >= 0 && _list.ContainerFromIndex(index) is { } container) LineAt(RectOf(container), top: true);
        }
        else if (LastIndexInGroup(slot.Key) is var last && last >= 0)
        {
            if (_list.ContainerFromIndex(last) is { } container) LineAt(RectOf(container), top: false);
        }
        else if (HeaderIndex(slot.Key) is var header && header >= 0 && _list.ContainerFromIndex(header) is { } hc) Highlight(hc);
        if (session.Hint is { Length: > 0 } hint && _line.IsVisible)
        {
            _hintText.Text = hint;
            _hint.Background = Ui.Brush(_view, "ChipFill");
            _hintText.Foreground = Ui.Brush(_view, "TextSecondary");
            Canvas.SetLeft(_hint, Canvas.GetLeft(_line) + 12);
            Canvas.SetTop(_hint, Canvas.GetTop(_line) + 4);
            _hint.IsVisible = true;
        }
    }

    int IndexOfTask(string id) { for (var i = 0; i < _model.Rows.Count; i++) if (_model.Rows[i] is TaskLine { Depth: 0 } t && string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) return i; return -1; }

    int HeaderIndex(string key) { for (var i = 0; i < _model.Rows.Count; i++) if (_model.Rows[i] is HeaderRow h && h.DropKey == key) return i; return -1; }

    int LastIndexInGroup(string key)
    {
        var last = -1;
        for (var i = 0; i < _model.Rows.Count; i++) if (_model.Rows[i] is TaskLine { Depth: 0 } t && t.DropKey == key) last = i;
        if (last < 0) return -1;
        while (last + 1 < _model.Rows.Count && _model.Rows[last + 1] is TaskLine { Depth: > 0 }) last++;
        return last;
    }

    void LineAt(Rect rect, bool top)
    {
        _line.Background = Ui.Brush(_view, "Crimson");
        Canvas.SetLeft(_line, rect.X + 6);
        Canvas.SetTop(_line, (top ? rect.Y : rect.Bottom) - 1);
        _line.Width = Math.Max(8, rect.Width - 12);
        _line.IsVisible = true;
    }

    void Highlight(Control c)
    {
        var r = RectOf(c);
        _highlight.BorderBrush = Ui.Brush(_view, "Crimson");
        _highlight.Background = Ui.Brush(_view, "Crimson", 0.08);
        Canvas.SetLeft(_highlight, r.X); Canvas.SetTop(_highlight, r.Y);
        _highlight.Width = r.Width; _highlight.Height = r.Height;
        _highlight.IsVisible = true;
    }

    void HideTargets() { _line.IsVisible = false; _highlight.IsVisible = false; _hint.IsVisible = false; }

    void ShowGhost(string text)
    {
        _ghostText.Text = text;
        _ghost.Background = Ui.Brush(_view, "Surface");
        _ghost.BorderBrush = Ui.Brush(_view, "Separator");
        _ghostText.Foreground = Ui.Brush(_view, "TextPrimary");
        Canvas.SetLeft(_ghost, _last.X + 14); Canvas.SetTop(_ghost, _last.Y + 10);
        _ghost.IsVisible = true;
    }

    // ---- Subtask drags ----

    void UpdateChild(Point p)
    {
        HideTargets();
        _childAnchor = null;
        var item = ChainAt(p).OfType<ListBoxItem>().FirstOrDefault(i => _list.IsVisualAncestorOf(i));
        if (item?.DataContext is not TaskLine row || row.Depth == 0 || row.ParentId != _childParent || row.Id == _childId) return;
        _childAnchor = row.Id;
        var rows = _model.Rows;
        var movingUp = rows.IndexOf(row) < rows.OfType<ListRow>().ToList().FindIndex(r => r is TaskLine t && t.Id == _childId);
        LineAt(RectOf(item), top: movingUp);
    }

    // ---- Sidebar drags ----

    void UpdateSidebar(Point p)
    {
        HideTargets();
        _sideValid = false; _sideBefore = null;
        var button = ChainAt(p).OfType<Button>().FirstOrDefault(b => b.DataContext is SidebarRow { IsItem: true } r && r.Group == _sideGroup && _sidebar.IsVisualAncestorOf(b));
        if (button?.DataContext is not SidebarRow row || row.RecordId.Length == 0) return;
        var upper = p.Y < Centre(button);
        var (valid, before) = _drops().SidebarDropBefore(_sideGroup, _sideId, row.RecordId, upper);
        if (!valid) return;
        _sideValid = true; _sideBefore = before;
        LineAt(RectOf(button), top: upper);
    }

    // ---- Auto scroll ----

    void AutoScroll()
    {
        if (_mode is not (Mode.Tasks or Mode.Child) || !_scroll.IsEffectivelyVisible) return;
        var top = _scroll.TranslatePoint(default, _view)?.Y ?? 0;
        var bottom = top + _scroll.Bounds.Height;
        double delta = 0;
        if (_last.Y < top + 36 && _last.Y > top - 40) delta = -Math.Min(24, (top + 36 - _last.Y) / 2 + 4);
        else if (_last.Y > bottom - 36 && _last.Y < bottom + 40) delta = Math.Min(24, (_last.Y - (bottom - 36)) / 2 + 4);
        if (delta == 0) return;
        var offset = _scroll.Offset;
        _scroll.Offset = new Vector(offset.X, Math.Max(0, offset.Y + delta));
        Dispatcher.UIThread.Post(() => { if (_mode != Mode.None) Update(_last); }, DispatcherPriority.Loaded);
    }

    // ---- Finishing ----

    bool _finishing;

    /// <summary>Ends the drag with the drop where the pointer is (what releasing the button does). Public for the self test.</summary>
    internal async System.Threading.Tasks.Task FinishAsync()
    {
        var mode = _mode;
        _finishing = true;
        var session = _session;
        var ids = session?.Ids.ToList() ?? new List<string>();
        var ring = _ringTarget;
        var sidebar = _sidebarTarget;
        var slot = session?.Effective;
        var hadTarget = session?.Target is not null;
        var childId = _childId; var childAnchor = _childAnchor;
        var group = _sideGroup; var sideId = _sideId; var before = _sideBefore; var sideValid = _sideValid && before != _sideId;
        var sourceKey = session?.SourceKey;
        End();
        try
        {
            var drops = _drops();
            switch (mode)
            {
                case Mode.Tasks:
                    if (ring) await drops.PlanIntoTodayAsync(ids);
                    else if (sidebar is { } target) await drops.DropOnSidebarAsync(ids, target);
                    else if (slot is { } s)
                    {
                        if (sourceKey == s.Key && TaskDrops.KindOf(s.Key) != DropKeyKind.Evening && _model.View.SortBy != "manual")
                            Shell.Toast?.Invoke("Switch sorting to Default order to arrange tasks by hand.");
                        else await drops.DropInListAsync(ids, s, session!.Lists);
                    }
                    break;
                case Mode.Child:
                    if (childAnchor is not null) await drops.ReorderChildAsync(childId, childAnchor);
                    break;
                case Mode.Sidebar:
                    if (sideValid) await drops.ReorderSidebarAsync(group, sideId, before);
                    break;
            }
        }
        finally { _finishing = false; }
    }

    /// <summary>Abandons the drag; nothing is written.</summary>
    public void Cancel()
    {
        if (_mode == Mode.None) return;
        End();
    }

    void End()
    {
        _topLevel?.RemoveHandler(InputElement.KeyDownEvent, OnKey);
        _topLevel = null;
        _autoScroll.Stop();
        _header()?.ClearDropPreview();
        HideTargets();
        _ghost.IsVisible = false;
        _session?.End();
        _mode = Mode.None; _pending = false; _ringTarget = false; _sidebarTarget = null;
        if (_emptyGroupsShown)
        {
            _emptyGroupsShown = false;
            _model.ShowEmptyGroups = false;
            _model.RefreshList();
        }
        _session = null;
    }
}
