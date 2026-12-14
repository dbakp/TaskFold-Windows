using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;

namespace Taskfold.App.Views;

/// <summary>The popover's card. It counts its own layout passes so the self test can prove that scrolling the content never lays the card out again.</summary>
internal sealed class PopoverCardBorder : Border
{
    public int Measures { get; private set; }
    public int Arranges { get; private set; }

    protected override Size MeasureOverride(Size availableSize) { Measures++; return base.MeasureOverride(availableSize); }
    protected override Size ArrangeOverride(Size finalSize) { Arranges++; return base.ArrangeOverride(finalSize); }
}

/// <summary>
/// The task popover (the Mac's <c>TaskDetailPresenter</c>, decisions of 1 December 2026): the editor of one task as a 440 px card beside its row.
/// A plain click opens it on release and leaves the keyboard with the list; Enter, a double-click, Ctrl+E and the Details button open it with the
/// title focused. It follows the selection, closes on Esc, on a click elsewhere in the window, when the list scrolls or a press becomes a drag,
/// and Ctrl+O turns it into a floating window. It is a layer inside the window (not an operating-system popup), so it renders the same everywhere.
/// The card is placed once when it opens (and again when its task, the list or the window moves it); a change of its content only resizes it, it never
/// moves to the other side of the row, and scrolling inside it does no layout at all. Its shadow is a separate, cheap element (see <see cref="SoftShadow"/>).
/// Ctrl+Shift+Enter, or the expand button in its header, opens the expanded view: a large centred editor over a scrim.
/// </summary>
public partial class WorkspaceView
{
    /// <summary>Width of the card.</summary>
    public const double PopoverWidth = 440;
    /// <summary>Width of the expanded task view (it shrinks to fit a narrow window).</summary>
    public const double ExpandedWidth = 720;
    const double Gap = 6, Margin_ = 12;

    string? _openTask;
    PopoverCardBorder? _card;
    SoftShadow? _shadow;
    TaskDetailView? _detail;
    // Where the card was put, so a later change of its content, a rebuilt list or a paste never moves it (see PlacePopover).
    Point? _placedAt;
    Size _placedArea;
    double _placedRowTop = double.NaN;
    bool _placeLocked, _rebuildSettling;
    bool _syncingSelection, _rebuilding, _pressing, _pressSingle, _pressMoved, _followDeferred, _anchorBelow = true;
    TaskLine? _pressRow;
    Point _pressAt;
    Point _lastClick;
    long? _lastClickTick;
    System.Collections.Generic.List<string>? _popoverKeep;

    /// <summary>How many times the card was placed (the self test checks that scrolling inside it adds none).</summary>
    internal int PopoverPlacements { get; private set; }

    /// <summary>Whether the popover is showing.</summary>
    public bool PopoverIsOpen => _card is not null;

    /// <summary>The card (null when closed); the self test looks inside it.</summary>
    internal Border? PopoverCard => _card;

    /// <summary>The card's layout counters (null when closed).</summary>
    internal (int Measures, int Arranges)? PopoverLayoutPasses => _card is null ? null : (_card.Measures, _card.Arranges);

    /// <summary>The task editor inside the card.</summary>
    internal TaskDetailView? PopoverEditor => _detail;

    void AttachPopover()
    {
        // On this view, tunnelled with handled events too: the list box takes the press itself, and the drag controller captures the pointer.
        AddHandler(PointerMovedEvent, OnPopoverPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPopoverPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, _) => { _pressRow = null; _pressing = false; }, RoutingStrategies.Bubble, handledEventsToo: true);
        // Scrolling the list keeps the card (it follows its row, see ScrollChanged below) until its row has scrolled out of view.
        ListScroll.AddHandler(PointerWheelChangedEvent, (_, _) => Dispatcher.UIThread.Post(CloseIfRowScrolledAway, DispatcherPriority.Loaded), RoutingStrategies.Tunnel, handledEventsToo: true);
        ListScroll.ScrollChanged += (_, _) => { if (_card is not null) PlacePopover(true); };
        PopoverLayer.SizeChanged += (_, _) => { if (_card is not null) PlacePopover(true); if (_expandLayer is not null) FitExpanded(); };
        TaskList.SelectionChanged += OnListSelectionChanged;
        _model.Rebuilding += () => { _popoverKeep = _card is null ? null : Selected.Select(r => r.Id).ToList(); _rebuilding = true; _rebuildSettling = true; };
        _model.Rebuilt += OnPopoverRebuilt;
        DetailHooks.ExpandTask = (id, focusTitle) => OpenExpanded(id, focusTitle);
        DetailHooks.CloseExpanded = () => CloseExpanded();
        DetailHooks.ExpandedIsOpen = () => _expandLayer is not null;
        DetailHooks.ExpandCurrent = ExpandCurrent;
    }

    /// <summary>After the list was scrolled by the wheel: the card of a task closes when that task's row is no longer visible (a batch editor has no row and stays).</summary>
    void CloseIfRowScrolledAway()
    {
        if (_card is null || _openTask is not { } id || _batchOpen) return;
        if (_model.Rows.OfType<TaskLine>().Any(r => r.Id == id) && RowRect(id) is null) CloseTaskPopover(false);
    }

    // ---- Opening ----

    /// <summary>Shows a task's popover with its title focused (Enter, a double-click, a search result, a board card). When it is already open on another task, the keyboard stays where it was.</summary>
    public void OpenTask(string id)
    {
        if (_expandLayer is not null) { OpenExpanded(id); return; }
        ShowPopover(id, _card is null || _openTask == id || FocusInPopover(), true);
    }

    /// <summary>Shows a task's popover; <paramref name="focus"/> false leaves the keyboard with the list (a single click).</summary>
    internal void OpenTask(string id, bool focus)
    {
        if (_expandLayer is not null) { OpenExpanded(id); return; }
        ShowPopover(id, focus, true);
    }

    /// <summary>Ctrl+E and the Details button: the selected task's popover, with the title focused.</summary>
    void ShowDetails()
    {
        var rows = Selected;
        if (rows.Count == 1) OpenTask(rows[0].Id);
        else if (rows.Count > 1) ShowBatchEditor();
        else if (_openTask is { } open) OpenTask(open);
        else ShowStrip("Select a task to see its details.", false);
    }

    void OnDetails(object? sender, RoutedEventArgs e)
    {
        if (_card is not null) CloseTaskPopover();
        else ShowDetails();
    }

    void ShowPopover(string id, bool focus, bool selectRow)
    {
        if (Shell.Detail is null || _host.Find("tasks", id) is null) return;
        if (selectRow) SelectRow(id);
        if (_card is not null && _openTask == id)
        {
            if (focus) FocusPopoverTitle();
            PlacePopover(true);
            return;
        }
        _detail?.Flush();
        var content = Shell.Detail(id);
        EnsureCard();
        _card!.Child = content;
        _detail = content as TaskDetailView;
        _batchOpen = false;
        _openTask = id;
        _placeLocked = false; _placedAt = null; _placedRowTop = double.NaN;
        PlacePopover(true);
        Dispatcher.UIThread.Post(() => { PlacePopover(false); if (_openTask == id && _card is not null) _placeLocked = true; }, DispatcherPriority.Loaded);
        if (focus) Dispatcher.UIThread.Post(FocusPopoverTitle, DispatcherPriority.Input);
    }

    /// <summary>Makes the card and its shadow when the popover is not showing yet.</summary>
    void EnsureCard()
    {
        if (_card is not null) return;
        _shadow = new SoftShadow { Tint = ShadowTint() };
        _card = new PopoverCardBorder
        {
            Width = PopoverWidth, ClipToBounds = true, BorderThickness = new Thickness(1),
            Background = K.Brush("Surface"), BorderBrush = K.Brush("Separator"),
        };
        _card.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("RadiusL"));
        Avalonia.Automation.AutomationProperties.SetName(_card, "Task details");
        _card.SizeChanged += (_, _) => PlacePopover(false);
        PopoverLayer.Children.Add(_shadow);
        PopoverLayer.Children.Add(_card);
    }

    // ---- The batch editor: several selected tasks in the same card (Enter, Ctrl+E or a double-click with a multi-selection) ----

    bool _batchOpen;
    string _batchAnchor = "";

    /// <summary>Whether the card shows the batch editor.</summary>
    internal bool BatchIsOpen => _batchOpen && _card is not null;

    /// <summary>The batch editor in the card (null when closed).</summary>
    internal Views.BulkEdit.BatchEditor? BatchEditorView => _batchOpen ? _card?.Child as Views.BulkEdit.BatchEditor : null;

    /// <summary>Shows the batch editor for the selected tasks (nothing unless several are selected).</summary>
    internal void ShowBatchEditor()
    {
        var rows = Selected;
        if (rows.Count < 2 || _expandLayer is not null || !TaskList.IsEffectivelyVisible) return;
        _detail?.Flush();
        EnsureCard();
        _detail = null; _openTask = null;
        _batchOpen = true;
        var inOrder = _model.Rows.OfType<TaskLine>().Where(r => rows.Any(s => s.Id == r.Id)).ToList();
        _batchAnchor = (inOrder.LastOrDefault() ?? rows[0]).Id;
        _card!.Child = new Views.BulkEdit.BatchEditor(_host, rows.Select(r => r.Id).ToList(), () => CloseTaskPopover());
        _placeLocked = false; _placedAt = null; _placedRowTop = double.NaN;
        PlacePopover(true);
        Dispatcher.UIThread.Post(() => { PlacePopover(false); if (_batchOpen && _card is not null) _placeLocked = true; }, DispatcherPriority.Loaded);
    }

    /// <summary>The batch editor for these tasks, whatever shows them (a board's selection; the list's own selection is <see cref="ShowBatchEditor"/>). Nothing unless several are given.</summary>
    internal void ShowBatchEditorFor(System.Collections.Generic.IReadOnlyList<string> ids)
    {
        if (ids.Count < 2 || _expandLayer is not null) return;
        _detail?.Flush();
        EnsureCard();
        _detail = null; _openTask = null;
        _batchOpen = true;
        _batchAnchor = ids[^1];
        _card!.Child = new Views.BulkEdit.BatchEditor(_host, ids.ToList(), () => CloseTaskPopover());
        _placeLocked = false; _placedAt = null; _placedRowTop = double.NaN;
        PlacePopover(true);
        Dispatcher.UIThread.Post(() => { PlacePopover(false); if (_batchOpen && _card is not null) _placeLocked = true; }, DispatcherPriority.Loaded);
    }

    /// <summary>A board's selection changed: an open batch editor follows it (or closes when fewer than two remain); an open task card closes when the selection no longer is that one task, or, from the keyboard, moves to the new single card.</summary>
    internal void BoardSelectionChanged(System.Collections.Generic.IReadOnlyList<string> ids, bool follow)
    {
        if (_card is null || _expandLayer is not null) return;
        if (ids.Count > 1 && _batchOpen) ShowBatchEditorFor(ids);
        else if (_batchOpen) CloseTaskPopover(false);
        else if (ids.Count == 1 && _openTask is { } open && !string.Equals(open, ids[0], StringComparison.OrdinalIgnoreCase)) { if (follow) ShowPopover(ids[0], FocusInPopover(), false); }
        else if (ids.Count != 1 && _openTask is not null) CloseTaskPopover(false);
    }

    Color ShadowTint() => ActualThemeVariant == ThemeVariant.Dark ? Color.FromArgb(0xA0, 0, 0, 0) : Color.FromArgb(0x38, 0, 0, 0);

    void FocusPopoverTitle() { if (_card is not null) _detail?.FocusTitle(); }

    /// <summary>Makes the row of a task the only selected one (without taking it for a click).</summary>
    void SelectRow(string id)
    {
        if (_model.Rows.OfType<TaskLine>().FirstOrDefault(r => r.Id == id) is not { } row || !TaskList.IsEffectivelyVisible) return;
        if (!(Selected is [var only] && only == row))
        {
            _syncingSelection = true;
            try { TaskList.SelectedItems?.Clear(); TaskList.SelectedItems?.Add(row); }
            finally { _syncingSelection = false; }
        }
        TaskList.ContainerFromItem(row)?.BringIntoView();
    }

    // ---- Closing ----

    /// <summary>Closes the popover (used by the self test).</summary>
    internal void ClosePopover() => CloseTaskPopover(false);

    /// <summary>Closes the popover, saving what was typed. The keyboard goes back to the list when it was inside the card.</summary>
    void CloseTaskPopover(bool restoreFocus = true)
    {
        if (_card is null) return;
        var card = _card; var shadow = _shadow;
        var wasInside = FocusInPopover() || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null;
        _detail?.Flush();
        _card = null; _shadow = null; _detail = null; _openTask = null; _followDeferred = false; _batchOpen = false;
        _placeLocked = false; _placedAt = null;
        PopoverLayer.Children.Remove(card);
        if (shadow is not null) PopoverLayer.Children.Remove(shadow);
        card.Child = null;
        if (restoreFocus && wasInside) FocusList();
    }

    /// <summary>The open task was deleted (from the "..." menu, say): the card closes and the keyboard moves to the row that took its place, so arrow keys carry on from there.</summary>
    void CloseVanishedPopover(int index)
    {
        var wasInside = FocusInPopover() || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null;
        CloseTaskPopover(false);
        if (!wasInside) return;
        var rows = _model.Rows.OfType<TaskLine>().ToList();
        if (rows.Count > 0 && index >= 0 && TaskList.IsEffectivelyVisible)
        {
            _syncingSelection = true;
            try { TaskList.SelectedItems?.Clear(); TaskList.SelectedItems?.Add(rows[Math.Min(index, rows.Count - 1)]); }
            finally { _syncingSelection = false; }
            TaskList.ContainerFromItem(rows[Math.Min(index, rows.Count - 1)])?.BringIntoView();
        }
        FocusList();
        Dispatcher.UIThread.Post(() => { if (_card is null && !FinderIsOpen && _expandLayer is null) FocusList(); }, DispatcherPriority.Loaded);   // the new row may not be realized yet
    }

    void FocusList() => FocusListCore();
    void FocusListCore()
    {
        if (!TaskList.IsEffectivelyVisible) { Focus(); return; }
        var target = TaskList.SelectedItems?.OfType<object>().FirstOrDefault() ?? _model.Rows.OfType<TaskLine>().FirstOrDefault();
        if (target is not null && TaskList.ContainerFromItem(target) is { } container && container.Focus()) return;
        if (!TaskList.Focus()) Focus();
    }

    bool FocusInPopover() => _card is not null && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is Visual f && (f == _card || _card.IsVisualAncestorOf(f));

    // ---- Following the selection ----

    void OnListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_card is null || _syncingSelection || _rebuilding) return;
        if (_pressing) { _followDeferred = true; return; }
        FollowSelection();
    }

    /// <summary>The popover goes where the selection went: another single task moves it, none or several close it.</summary>
    void FollowSelection()
    {
        _followDeferred = false;
        var rows = Selected;
        if (rows.Count == 1) { if (rows[0].Id != _openTask) ShowPopover(rows[0].Id, FocusInPopover(), false); }
        else if (rows.Count > 1 && _batchOpen) ShowBatchEditor();   // the batch editor follows a changing multi-selection
        else CloseTaskPopover(false);
    }

    void OnPopoverRebuilt()
    {
        _rebuilding = false;
        // The list moves a little under the open card when it is rebuilt (a saved edit changes a row); the card stays where it is until that has settled.
        Dispatcher.UIThread.Post(() => _rebuildSettling = false, DispatcherPriority.Background);
        if (_card is null) return;
        // The list was rebuilt under the open card (a save, a sync): keep its row selected.
        if (Selected.Count == 0 && _popoverKeep is { Count: > 0 } keep)
        {
            _syncingSelection = true;
            try { foreach (var row in _model.Rows.OfType<TaskLine>().Where(r => keep.Contains(r.Id))) TaskList.SelectedItems?.Add(row); }
            finally { _syncingSelection = false; }
        }
        Dispatcher.UIThread.Post(() => PlacePopover(true), DispatcherPriority.Loaded);
    }

    // ---- Pointer ----

    /// <summary>Called for every press in the window: remembers where it was, closes the popover for a click elsewhere and starts tracking a press on a row.</summary>
    void OnPopoverPressed(PointerPressedEventArgs e)
    {
        if (FinderIsOpen || _expandLayer is not null) return;   // the finder and the expanded view are modal: their scrim takes the press
        _lastClick = e.GetPosition(PopoverLayer);
        _lastClickTick = Environment.TickCount64;
        _pressRow = null; _pressing = false; _pressMoved = false;
        if (e.Source is not Visual source) return;
        var chain = source.GetSelfAndVisualAncestors().ToList();
        if (chain.Any(v => v is PopupRoot or OverlayPopupHost || v.GetType().Name == "LightDismissOverlayLayer")) return;   // a picker or menu opened from the card, or the press that only dismissed one (a menu's light dismiss passes that press on)
        var item = chain.OfType<ListBoxItem>().FirstOrDefault(i => i.DataContext is TaskLine && TaskList.IsVisualAncestorOf(i));
        if (_card is not null && chain.Contains(_card)) return;
        if (chain.Contains(DetailsButton)) return;
        if (item?.DataContext is TaskLine row)
        {
            // A plain click (no modifier, not on the ring or a button of the row) opens the popover when it is released.
            var onControl = chain.TakeWhile(v => v != item).Any(v => v is Button or CheckRing);
            var point = e.GetCurrentPoint(this);
            if (!onControl && e.KeyModifiers == KeyModifiers.None && point.Properties.IsLeftButtonPressed)
            {
                // The second press of a double-click is tracked too (a drag closes what the double-click opened), but only a single click opens on release.
                _pressRow = row; _pressSingle = e.ClickCount == 1; _pressAt = point.Position; _pressing = true;
            }
            return;
        }
        // A picker's own light dismiss consumes the click that closes it; a click on the card's neighbours elsewhere closes the card.
        CloseTaskPopover();
    }

    void OnPopoverPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_pressRow is null || _pressMoved) return;
        var d = e.GetPosition(this) - _pressAt;
        if (Math.Abs(d.X) + Math.Abs(d.Y) <= 4 && !Drag.IsDragging) return;
        // The press became a drag: it never opens the popover, and an open one gives way.
        _pressMoved = true;
        CloseTaskPopover(false);
    }

    void OnPopoverPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var row = _pressRow;
        var moved = _pressMoved || Drag.IsDragging;
        _pressRow = null; _pressing = false; _pressMoved = false;
        var deferred = _followDeferred; _followDeferred = false;
        if (row is null || moved || !_pressSingle) return;
        if (Selected is [var only] && only.Id == row.Id)
        {
            if (_openTask != row.Id) ShowPopover(row.Id, false, false);
        }
        else if (deferred && _card is not null) FollowSelection();
    }

    // ---- Placement ----

    /// <summary>The card's tallest size: 70% of the screen's working area, and never more than the window.</summary>
    double PopoverCap()
    {
        var layer = PopoverLayer.Bounds.Height;
        var screen = TopLevel.GetTopLevel(this)?.Screens?.ScreenFromVisual(this);
        var work = screen is null || screen.Scaling <= 0 ? layer : screen.WorkingArea.Height / screen.Scaling;
        return Math.Max(200, Math.Min(work * 0.7, layer - 2 * Margin_));
    }

    /// <summary>
    /// Puts the card under its row (above when there is no room), on the last click point, or top-centre. <paramref name="reanchor"/> chooses the side of the row again
    /// (a new task, a moved list, a resized window); without it the card keeps the side it has, so growing or shrinking its content never makes it jump.
    /// </summary>
    void PlacePopover(bool reanchor)
    {
        // The batch editor sits under the last selected row.
        var shown = _openTask ?? (_batchOpen ? _batchAnchor : null);
        if (_card is null || shown is not { } id) return;
        var area = PopoverLayer.Bounds.Size;
        if (area.Width <= 0 || area.Height <= 0) return;
        PopoverPlacements++;
        var cap = PopoverCap();
        var row = RowRect(id);
        // Once settled the card keeps its top-left corner: it is put again only when its row moved (the list scrolled) or the window was resized.
        // Growing (an image pasted into a comment, a long note) extends it downward, and only the clamp below shifts it up, just enough to stay inside the window.
        var fresh = !_placeLocked || _placedAt is null || _placedArea != area
            || (reanchor && row is { } moved && (double.IsNaN(_placedRowTop) || (!_rebuildSettling && Math.Abs(moved.Top - _placedRowTop) > 0.5)));
        reanchor = reanchor && fresh;
        // Beside a row the card takes the room under it or above it (content scrolls when that is less than it needs), as long as that is usable.
        double below, above;
        if (row is { } r0)
        {
            below = area.Height - Margin_ - (r0.Bottom + Gap);
            above = r0.Top - Gap - Margin_;
            if (reanchor) _anchorBelow = below >= above || below >= 420;
            var room = _anchorBelow ? below : above;
            if (room >= 300) cap = Math.Min(cap, room);
        }
        // Narrow window: the card shrinks so it still has the margin on both sides.
        var width = Math.Max(240, Math.Min(PopoverWidth, area.Width - 2 * Margin_));
        if (_card.Width != width) _card.Width = width;
        if (_card.MaxHeight != cap) _card.MaxHeight = cap;
        _card.Measure(new Size(width, cap));
        var height = Math.Min(cap, _card.DesiredSize.Height);
        double x, y;
        if (!fresh) { x = _placedAt!.Value.X; y = _placedAt.Value.Y; }
        else if (row is { } rr)
        {
            // Pointing at the title part of the row.
            x = rr.X + 36;
            y = _anchorBelow ? rr.Bottom + Gap : rr.Top - Gap - height;
        }
        else if (_lastClickTick is { } clicked && Environment.TickCount64 - clicked <= 1500)
        {
            x = _lastClick.X - 40;
            y = _lastClick.Y + 12;
            if (y + height > area.Height - Margin_) y = Math.Max(Margin_, _lastClick.Y - 12 - height);
        }
        else { x = (area.Width - width) / 2; y = 56; }
        if (fresh) { _placedAt = new Point(x, y); _placedArea = area; _placedRowTop = row?.Top ?? double.NaN; }
        var at = Clamp(area, new Point(x, y), new Size(width, height));
        if (Canvas.GetLeft(_card) != at.X) Canvas.SetLeft(_card, at.X);
        if (Canvas.GetTop(_card) != at.Y) Canvas.SetTop(_card, at.Y);
        if (_shadow is { } shadow)
        {
            shadow.Fit(new Size(width, height));
            Canvas.SetLeft(shadow, at.X - SoftShadow.Pad); Canvas.SetTop(shadow, at.Y - SoftShadow.Pad);
        }
    }

    /// <summary>Moves a card's top-left corner so the whole card lies inside <paramref name="area"/> with <see cref="Margin_"/> on every side (the left and top margin win when it does not fit).</summary>
    internal static Point Clamp(Size area, Point at, Size card)
        => new(Math.Max(Margin_, Math.Min(at.X, area.Width - card.Width - Margin_)), Math.Max(Margin_, Math.Min(at.Y, area.Height - card.Height - Margin_)));

    /// <summary>The space kept between the card and the window edge.</summary>
    internal static double PopoverMargin => Margin_;

    /// <summary>The row of a task in the visible list, in the popover layer's coordinates (null when it is not on screen).</summary>
    Rect? RowRect(string id)
    {
        if (!TaskList.IsEffectivelyVisible || _model.Rows.OfType<TaskLine>().FirstOrDefault(r => r.Id == id) is not { } row) return null;
        if (TaskList.ContainerFromItem(row) is not { } container || container.Bounds.Height <= 0) return null;
        if (container.TranslatePoint(default, PopoverLayer) is not { } origin) return null;
        var rect = new Rect(origin, container.Bounds.Size);
        if (ListScroll.TranslatePoint(default, PopoverLayer) is { } top && !new Rect(top, ListScroll.Bounds.Size).Intersects(rect)) return null;
        return rect;
    }

    // ---- The expanded view: a large centred editor over a scrim (Ctrl+Shift+Enter, the expand button) ----

    Grid? _expandLayer;
    Border? _expandCard;
    Grid? _expandHolder;
    TaskDetailView? _expandDetail;
    string? _expandTask;

    /// <summary>Whether the expanded task view is showing.</summary>
    internal bool ExpandedIsOpen => _expandLayer is not null;

    /// <summary>The expanded view's card (null when closed).</summary>
    internal Border? ExpandedCard => _expandCard;

    /// <summary>Closes the expanded view (self test).</summary>
    internal void CloseExpandedForTest() => CloseExpanded();

    /// <summary>The editor in the expanded view.</summary>
    internal TaskDetailView? ExpandedEditor => _expandDetail;

    /// <summary>The expanded view of the task the popover shows, else the selected task.</summary>
    void ExpandCurrent()
    {
        if (_expandLayer is not null) return;
        var id = _openTask ?? (Selected is [var only] ? only.Id : null);
        if (id is null) { ShowStrip("Select a task to expand it.", false); return; }
        OpenExpanded(id);
    }

    /// <summary>Opens the expanded view of a task (or switches it to another task when it is already open).</summary>
    internal void OpenExpanded(string id, bool focusTitle = true)
    {
        if (Shell.Detail is null || _host.Find("tasks", id) is null) return;
        if (_expandLayer is not null && _expandTask == id) return;
        if (_expandLayer is not null) { _expandDetail?.Flush(); }
        else
        {
            if (FinderIsOpen) CloseFinder(false);
            SelectRow(id);
            CloseTaskPopover(false);
        }
        var view = new TaskDetailView(id) { Expanded = true };
        _expandDetail = view; _expandTask = id;
        if (_expandLayer is null)
        {
            var scrim = new Grid { Background = K.Brush("Scrim"), Name = "ExpandedLayer" };
            _expandCard = new Border { ClipToBounds = true, BorderThickness = new Thickness(1), Background = K.Brush("Surface"), BorderBrush = K.Brush("Separator"), VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center };
            _expandCard.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("RadiusL"));
            Avalonia.Automation.AutomationProperties.SetName(_expandCard, "Task details, expanded");
            var holder = new Grid { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            _expandHolder = holder;
            holder.Children.Add(new SoftShadow { Tint = ShadowTint(), Margin = new Thickness(-SoftShadow.Pad) });
            holder.Children.Add(_expandCard);
            scrim.Children.Add(holder);
            // A click on the scrim (not on the card) closes the view and saves.
            scrim.PointerPressed += (_, e) => { if (!_expandCard.IsPointerOver) { e.Handled = true; CloseExpanded(); } };
            _expandLayer = scrim;
            if (PopoverLayer.Parent is Panel root) { Grid.SetColumnSpan(scrim, 2); root.Children.Add(scrim); }
            UpdateWindowDim();
        }
        _expandCard!.Child = view;
        FitExpanded();
        // Opened by keyboard: the title has the caret. Opened by mouse: the card itself holds the keyboard (so Esc works) and no caret shows.
        Dispatcher.UIThread.Post(() =>
        {
            if (_expandDetail != view) return;
            if (focusTitle) view.FocusTitle();
            else { _expandCard!.Focusable = true; _expandCard.Focus(); }
        }, DispatcherPriority.Input);
    }

    /// <summary>720 px wide (less in a narrow window), at most 85% of the window's height, never shorter than 60% of it so there is room to write.</summary>
    void FitExpanded()
    {
        if (_expandCard is null) return;
        var area = PopoverLayer.Bounds.Size;
        if (area.Width <= 0 || area.Height <= 0) return;
        _expandCard.Width = Math.Max(280, Math.Min(ExpandedWidth, area.Width - 48));
        _expandCard.MaxHeight = Math.Max(240, area.Height * 0.85);
        _expandCard.MinHeight = Math.Min(_expandCard.MaxHeight, Math.Max(320, area.Height * 0.6));
        // Top-anchored where a full-height card would be centred: the card grows downward with its content and its top edge never moves.
        if (_expandHolder is { } holder) { holder.VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top; holder.Margin = new Thickness(0, Math.Max(0, (area.Height - _expandCard.MaxHeight) / 2), 0, 0); }
    }

    /// <summary>Closes the expanded view, saving what was typed, and hands the keyboard back to the list.</summary>
    void CloseExpanded(bool restoreFocus = true)
    {
        if (_expandLayer is null) return;
        var layer = _expandLayer; var card = _expandCard;
        _expandDetail?.Flush();
        _expandLayer = null; _expandCard = null; _expandDetail = null; _expandTask = null;
        if (layer.Parent is Panel root) root.Children.Remove(layer);
        if (card is not null) card.Child = null;
        UpdateWindowDim();
        if (restoreFocus) FocusList();
    }


    /// <summary>The window's title bar dims with the scrim of the expanded view or the finder, so the whole window reads as modal.</summary>
    void UpdateWindowDim() => (TopLevel.GetTopLevel(this) as MainWindow)?.SetModalDim(_expandLayer is not null || _finder is not null);

    /// <summary>Esc closes the expanded view (and saves). Returns true when it handled the key.</summary>
    bool HandleExpandedKey(KeyEventArgs e)
    {
        if (_expandLayer is null) return false;
        if (e.Key != Key.Escape) return false;
        // A picker that is open takes the Esc first.
        if (_expandDetail is { PickerOpen: true } open) return open.CloseOpenPicker();
        CloseExpanded();
        return true;
    }
}
