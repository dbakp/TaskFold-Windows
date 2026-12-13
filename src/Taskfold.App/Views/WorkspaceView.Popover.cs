using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;

namespace Taskfold.App.Views;

/// <summary>
/// The task popover (the Mac's <c>TaskDetailPresenter</c>, decisions of 1 December 2026): the editor of one task as a 440 px card beside its row.
/// A plain click opens it on release and leaves the keyboard with the list; Enter, a double-click, Ctrl+E and the Details button open it with the
/// title focused. It follows the selection, closes on Esc, on a click elsewhere in the window, when the list scrolls or a press becomes a drag,
/// and Ctrl+O turns it into a floating window. It is a layer inside the window (not an operating-system popup), so it renders the same everywhere.
/// </summary>
public partial class WorkspaceView
{
    /// <summary>Width of the card.</summary>
    public const double PopoverWidth = 440;
    const double Gap = 6, Margin_ = 12;

    string? _openTask;
    Border? _card;
    TaskDetailView? _detail;
    bool _syncingSelection, _rebuilding, _pressing, _pressSingle, _pressMoved, _followDeferred;
    TaskLine? _pressRow;
    Point _pressAt;
    Point _lastClick;
    long _lastClickTick = long.MinValue;
    System.Collections.Generic.List<string>? _popoverKeep;

    /// <summary>Whether the popover is showing.</summary>
    public bool PopoverIsOpen => _card is not null;

    /// <summary>The card (null when closed); the self test looks inside it.</summary>
    internal Border? PopoverCard => _card;

    /// <summary>The task editor inside the card.</summary>
    internal TaskDetailView? PopoverEditor => _detail;

    void AttachPopover()
    {
        // On this view, tunnelled with handled events too: the list box takes the press itself, and the drag controller captures the pointer.
        AddHandler(PointerMovedEvent, OnPopoverPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnPopoverPointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, _) => { _pressRow = null; _pressing = false; }, RoutingStrategies.Bubble, handledEventsToo: true);
        ListScroll.AddHandler(PointerWheelChangedEvent, (_, _) => CloseTaskPopover(false), RoutingStrategies.Tunnel, handledEventsToo: true);
        ListScroll.ScrollChanged += (_, _) => { if (_card is not null) PlacePopover(); };
        PopoverLayer.SizeChanged += (_, _) => { if (_card is not null) PlacePopover(); };
        TaskList.SelectionChanged += OnListSelectionChanged;
        _model.Rebuilding += () => { _popoverKeep = _card is null ? null : Selected.Select(r => r.Id).ToList(); _rebuilding = true; };
        _model.Rebuilt += OnPopoverRebuilt;
    }

    // ---- Opening ----

    /// <summary>Shows a task's popover with its title focused (Enter, a double-click, a search result, a board card). When it is already open on another task, the keyboard stays where it was.</summary>
    public void OpenTask(string id) => ShowPopover(id, _card is null || _openTask == id || FocusInPopover(), true);

    /// <summary>Shows a task's popover; <paramref name="focus"/> false leaves the keyboard with the list (a single click).</summary>
    internal void OpenTask(string id, bool focus) => ShowPopover(id, focus, true);

    /// <summary>Ctrl+E and the Details button: the selected task's popover, with the title focused.</summary>
    void ShowDetails()
    {
        var rows = Selected;
        if (rows.Count == 1) OpenTask(rows[0].Id);
        else if (rows.Count > 1) ShowStrip("Select one task to see its details.", false);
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
            PlacePopover();
            return;
        }
        _detail?.Flush();
        var content = Shell.Detail(id);
        if (_card is null)
        {
            _card = new Border
            {
                Width = PopoverWidth, ClipToBounds = true, BorderThickness = new Thickness(1),
                Background = K.Brush("Surface"), BorderBrush = K.Brush("Separator"),
                BoxShadow = new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 10, Blur = 32, Color = Color.FromArgb(0x40, 0, 0, 0) }),
            };
            _card.Bind(Border.CornerRadiusProperty, this.GetResourceObservable("RadiusL"));
            Avalonia.Automation.AutomationProperties.SetName(_card, "Task details");
            _card.SizeChanged += (_, _) => PlacePopover();
            PopoverLayer.Children.Add(_card);
        }
        _card.Child = content;
        _detail = content as TaskDetailView;
        _openTask = id;
        PlacePopover();
        Dispatcher.UIThread.Post(PlacePopover, DispatcherPriority.Loaded);
        if (focus) Dispatcher.UIThread.Post(FocusPopoverTitle, DispatcherPriority.Input);
    }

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
        var card = _card;
        var wasInside = FocusInPopover() || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null;
        _detail?.Flush();
        _card = null; _detail = null; _openTask = null; _followDeferred = false;
        PopoverLayer.Children.Remove(card);
        card.Child = null;
        if (restoreFocus && wasInside) FocusList();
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
        else CloseTaskPopover(false);
    }

    void OnPopoverRebuilt()
    {
        _rebuilding = false;
        if (_card is null) return;
        // The list was rebuilt under the open card (a save, a sync): keep its row selected.
        if (Selected.Count == 0 && _popoverKeep is { Count: > 0 } keep)
        {
            _syncingSelection = true;
            try { foreach (var row in _model.Rows.OfType<TaskLine>().Where(r => keep.Contains(r.Id))) TaskList.SelectedItems?.Add(row); }
            finally { _syncingSelection = false; }
        }
        Dispatcher.UIThread.Post(PlacePopover, DispatcherPriority.Loaded);
    }

    // ---- Pointer ----

    /// <summary>Called for every press in the window: remembers where it was, closes the popover for a click elsewhere and starts tracking a press on a row.</summary>
    void OnPopoverPressed(PointerPressedEventArgs e)
    {
        if (FinderIsOpen) return;                      // the finder is modal: the scrim takes the press
        _lastClick = e.GetPosition(PopoverLayer);
        _lastClickTick = Environment.TickCount64;
        _pressRow = null; _pressing = false; _pressMoved = false;
        if (e.Source is not Visual source) return;
        var chain = source.GetSelfAndVisualAncestors().ToList();
        if (chain.Any(v => v is PopupRoot or OverlayPopupHost)) return;                  // a picker or menu opened from the card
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

    /// <summary>Puts the card under its row (above when there is no room), on the last click point, or top-centre.</summary>
    void PlacePopover()
    {
        if (_card is null || _openTask is not { } id) return;
        var area = PopoverLayer.Bounds.Size;
        if (area.Width <= 0 || area.Height <= 0) return;
        var cap = PopoverCap();
        var row = RowRect(id);
        // Beside a row the card takes the room under it or above it (content scrolls when that is less than it needs), as long as that is usable.
        double below = 0, above = 0;
        var useBelow = true;
        if (row is { } r0)
        {
            below = area.Height - Margin_ - (r0.Bottom + Gap);
            above = r0.Top - Gap - Margin_;
            useBelow = below >= above || below >= 420;
            var room = useBelow ? below : above;
            if (room >= 300) cap = Math.Min(cap, room);
        }
        // Narrow window: the card shrinks so it still has the margin on both sides.
        var width = Math.Max(240, Math.Min(PopoverWidth, area.Width - 2 * Margin_));
        if (_card.Width != width) _card.Width = width;
        _card.MaxHeight = cap;
        _card.Measure(new Size(width, cap));
        var height = Math.Min(cap, _card.DesiredSize.Height);
        double x, y;
        if (row is { } rr)
        {
            // Pointing at the title part of the row.
            x = rr.X + 36;
            y = useBelow ? rr.Bottom + Gap : rr.Top - Gap - height;
        }
        else if (Environment.TickCount64 - _lastClickTick <= 1500)
        {
            x = _lastClick.X - 40;
            y = _lastClick.Y + 12;
            if (y + height > area.Height - Margin_) y = Math.Max(Margin_, _lastClick.Y - 12 - height);
        }
        else { x = (area.Width - width) / 2; y = 56; }
        var at = Clamp(area, new Point(x, y), new Size(width, height));
        if (Canvas.GetLeft(_card) != at.X) Canvas.SetLeft(_card, at.X);
        if (Canvas.GetTop(_card) != at.Y) Canvas.SetTop(_card, at.Y);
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
}
