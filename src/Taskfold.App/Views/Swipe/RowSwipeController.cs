using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Swipe;

/// <summary>
/// The pointer side of row swipes (Mac: <c>MacSwipeEventHost</c>): precision-touchpad two-finger horizontal scrolling (wheel steps) and touch or
/// pen drags on a row. All decisions live in Core's <see cref="RowSwipeEngine"/>; this class turns events into samples, draws the reveal on the
/// row's <see cref="SwipeRow"/> and hands a finished command to the workspace. Mouse drags are left to row drag and drop; vertical scrolling
/// is never claimed.
/// </summary>
public sealed class RowSwipeController
{
    readonly Control _view;
    readonly ShellModel _model;
    readonly ListBox _list;
    readonly Func<bool> _dragging;
    readonly Func<string, RowSwipeCommand, Task> _run;
    readonly RowSwipeEngine _engine = new();
    readonly WheelSwipeSequencer _wheel = new();
    readonly DispatcherTimer _idle = new() { Interval = TimeSpan.FromMilliseconds(50) };
    readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(15) };

    SwipeRow? _row;
    IPointer? _pointer;
    Point _origin, _last;
    bool _touchBegun;
    double _settleFrom, _settleTo;
    DateTime _settleStart;

    public RowSwipeController(Control view, ShellModel model, ListBox list, Func<bool> dragging, Func<string, RowSwipeCommand, Task> run)
    {
        _view = view; _model = model; _list = list; _dragging = dragging; _run = run;
        _engine.IsAvailable = () => !_dragging() && _list.IsEffectivelyVisible && (_list.SelectedItems?.Count ?? 0) <= 1;
        _engine.Dispatched += OnDispatched;
        Configure();
        AppHost.Current.Settings.Changed += OnSetting;
        _model.Rebuilding += Cancel;

        view.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
        view.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        view.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Bubble, handledEventsToo: true);
        view.AddHandler(InputElement.KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        _idle.Tick += (_, _) => OnIdle();
        _settle.Tick += (_, _) => OnSettle();
    }

    /// <summary>The engine (for the self test).</summary>
    internal RowSwipeEngine Engine => _engine;
    /// <summary>The row currently displaced, or null.</summary>
    internal SwipeRow? ActiveRow => _row;

    /// <summary>Swipes a row by <paramref name="dx"/> of finger travel and lets go (previews and the self test; the pointer path does the same steps).</summary>
    internal void Swipe(string id, double dx)
    {
        var task = _model.Rows.OfType<TaskLine>().FirstOrDefault(r => r.Id == id);
        var item = task is null ? null : _list.ContainerFromItem(task) as Visual;
        _engine.Route(RowSwipePhase.Begin, dx, 0, () => Resolve(item));
        Present(animated: false);
        _engine.Route(RowSwipePhase.End, 0, 0, () => null);
        Present(animated: false);
    }

    /// <summary>Ends the wheel sequence now instead of after the quiet gap (the self test).</summary>
    internal void EndWheel() { _wheel.Reset(); _idle.Stop(); if (_engine.Surface is not null) { _engine.Route(RowSwipePhase.End, 0, 0, () => null); Present(animated: false); } }

    // ---- Preferences ----

    void OnSetting(string key)
    {
        if (key is RowSwipeSettings.LeadingKey or RowSwipeSettings.TrailingKey or RowSwipeSettings.FullSwipeKey) Dispatcher.UIThread.Post(Configure);
    }

    void Configure()
    {
        var settings = AppHost.Current.Settings;
        Cancel();
        _engine.Configure(
            RowSwipeSettings.Parse(settings.String(RowSwipeSettings.LeadingKey, RowSwipeSettings.Key(RowSwipeSettings.DefaultLeading))),
            RowSwipeSettings.Parse(settings.String(RowSwipeSettings.TrailingKey, RowSwipeSettings.Key(RowSwipeSettings.DefaultTrailing))),
            settings.Bool(RowSwipeSettings.FullSwipeKey, false),
            _view.FlowDirection == Avalonia.Media.FlowDirection.RightToLeft);
    }

    /// <summary>Closes any revealed row and drops the gesture.</summary>
    public void Cancel()
    {
        _engine.Cancel();
        _wheel.Reset(); _idle.Stop(); _touchBegun = false; _pointer = null;
        Present(animated: true);
    }

    // ---- Rows ----

    static ListBoxItem? ItemOf(Visual? source, Visual within)
        => source?.GetSelfAndVisualAncestors().OfType<ListBoxItem>().FirstOrDefault(i => within.IsVisualAncestorOf(i));

    static (TaskLine? Task, SwipeRow? Row) RowOf(Visual? source, Visual list)
    {
        var item = ItemOf(source, list);
        if (item?.DataContext is not TaskLine task) return (null, null);
        return (task, item.GetVisualDescendants().OfType<SwipeRow>().FirstOrDefault());
    }

    RowSwipeTarget? Resolve(Visual? source)
    {
        var (task, row) = RowOf(source, _list);
        if (task is null || row is null || row.Bounds.Width <= 0) return null;
        // Switch the displaced row: the one that was open closes as the next one begins.
        if (_row is not null && _row != row) { _row.Reset(); }
        _row = row;
        return new RowSwipeTarget(task.Id, row.Bounds.Width, task.Completed, !task.IsHeading);
    }

    /// <summary>Draws the engine's state on the active row (animating a return to rest or to the open position).</summary>
    void Present(bool animated)
    {
        if (_row is null) return;
        var id = (_row.DataContext as TaskLine)?.Id ?? RowId(_row);
        var target = _engine.OffsetFor(id ?? "");
        if (_engine.Claiming || !animated) { Apply(target); return; }
        _settleFrom = _row.Offset; _settleTo = target; _settleStart = DateTime.UtcNow;
        if (Math.Abs(_settleFrom - _settleTo) < 0.5) { Apply(target); return; }
        _settle.Start();
    }

    static string? RowId(SwipeRow row) => (row.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault()?.DataContext as TaskLine)?.Id;

    void Apply(double offset)
    {
        if (_row is null) return;
        var motion = _engine.Motion;
        var leading = motion.EffectiveLeading; var trailing = motion.EffectiveTrailing;
        if (motion.RightToLeft) (leading, trailing) = (trailing, leading);
        _row.Show(offset, leading, trailing, !motion.CanReschedule, motion.Armed);
        if (offset == 0 && !_engine.Claiming && _engine.Surface is null) { _row.Activated -= OnActivated; _row = null; }
        else { _row.Activated -= OnActivated; _row.Activated += OnActivated; }
    }

    void OnSettle()
    {
        if (_row is null) { _settle.Stop(); return; }
        var t = Math.Min(1, (DateTime.UtcNow - _settleStart).TotalMilliseconds / 140);
        var eased = 1 - Math.Pow(1 - t, 3);
        var value = _settleFrom + (_settleTo - _settleFrom) * eased;
        if (t >= 1) { _settle.Stop(); Apply(_settleTo); } else Apply(value);
    }

    void OnActivated(RowSwipeCommand command)
    {
        if (_row is null) return;
        var id = RowId(_row);
        if (id is null) return;
        _engine.Perform(command, id);
    }

    void OnDispatched(string id, RowSwipeCommand command)
    {
        _settle.Stop();
        if (_row is not null) { _row.Activated -= OnActivated; _row.Reset(); _row = null; }
        _ = _run(id, command);
    }

    // ---- Touchpad ----

    void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) { if (_engine.Surface is not null) Cancel(); return; }
        var dx = e.Delta.X; var dy = e.Delta.Y;
        // A mouse wheel (or its tilt) moves in whole notches; a precision touchpad reports fractions.
        if (dx == Math.Round(dx) && dy == Math.Round(dy)) { if (_engine.Surface is not null) Cancel(); return; }
        var now = Environment.TickCount64;
        var phase = _wheel.Step(now);
        var (px, py) = WheelSwipeSequencer.Pixels(dx, dy, ReverseTouchpad());
        var source = e.Source as Visual;
        var claimed = _engine.Route(phase, px, py, () => Resolve(source));
        if (claimed) { e.Handled = true; _idle.Start(); Present(animated: false); }
        else if (_engine.Surface is null) { _wheel.Reset(); _idle.Stop(); }
        else { _idle.Start(); }
    }

    void OnIdle()
    {
        var now = Environment.TickCount64;
        if (!_wheel.Expired(now)) return;
        _idle.Stop(); _wheel.Reset();
        if (_engine.Surface is null) return;
        _engine.Route(RowSwipePhase.End, 0, 0, () => null);
        Present(animated: true);
    }

    static bool ReverseTouchpad()
    {
        var reverse = AppHost.Current.Settings.Bool(RowSwipeSettings.ReverseTouchpadKey, false);
        return Platform.TouchpadDirection.IsNatural() ^ reverse;
    }

    // ---- Touch and pen ----

    void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        var strip = e.Source is Visual s && s.GetSelfAndVisualAncestors().OfType<SwipeRow>().Any(r => r.Strip.IsVisualAncestorOf(s) || r.Strip == s);
        if (_engine.Motion.State == RowSwipeMotion.Stage.Open && !strip)
        {
            // A press elsewhere closes the actions; on the shifted row it must not also toggle what moved under the pointer.
            var onRow = RowOf(e.Source as Visual, _list).Row == _row;
            Cancel();
            if (onRow) e.Handled = true;
            return;
        }
        _touchBegun = false; _pointer = null;
        if (e.Pointer.Type == PointerType.Mouse || strip || e.Source is not Visual source) return;
        if (!e.GetCurrentPoint(_view).Properties.IsLeftButtonPressed) return;
        if (source.GetSelfAndVisualAncestors().TakeWhile(v => v is not ListBoxItem).Any(v => v is Button or CheckRing or TextBox)) return;
        if (RowOf(source, _list).Task is null) return;
        _pointer = e.Pointer; _origin = _last = e.GetPosition(_view);
    }

    void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_pointer is null || e.Pointer != _pointer) return;
        var point = e.GetPosition(_view);
        var dx = point.X - _last.X; var dy = point.Y - _last.Y;
        var source = e.Source as Visual;
        bool claimed;
        if (!_touchBegun)
        {
            var total = point - _origin;
            // The first sample carries all travel since the press, so a quick flick still counts.
            _touchBegun = true;
            claimed = _engine.Route(RowSwipePhase.Begin, total.X, total.Y, () => Resolve(RowSourceAt(_origin) ?? source));
            if (_engine.Surface is null) { _pointer = null; return; }
        }
        else claimed = _engine.Route(RowSwipePhase.Change, dx, dy, () => null);
        _last = point;
        if (_engine.Motion.State == RowSwipeMotion.Stage.Rejected || _engine.Surface is null) { _pointer = null; _touchBegun = false; Present(animated: true); return; }
        if (claimed)
        {
            e.Pointer.Capture(_view);
            e.Handled = true;
            Present(animated: false);
        }
    }

    Visual? RowSourceAt(Point viewPoint) => _view.InputHitTest(viewPoint) as Visual;

    void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pointer is null || e.Pointer != _pointer) return;
        var owned = _engine.Claiming;
        _pointer = null; _touchBegun = false;
        if (_engine.Surface is null) return;
        _engine.Route(RowSwipePhase.End, 0, 0, () => null);
        if (owned) { e.Pointer.Capture(null); e.Handled = true; }
        Present(animated: true);
    }

    void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // Scrolling (or the window) took the pointer: nothing may finish from a half gesture.
        if (_pointer is null || e.Pointer != _pointer) return;
        if (_engine.Claiming && e.Pointer.Captured == _view) return;
        _pointer = null; _touchBegun = false;
        if (_engine.Surface is not null) { _engine.Route(RowSwipePhase.Cancel, 0, 0, () => null); Present(animated: true); }
    }

    void OnKey(object? sender, KeyEventArgs e)
    {
        if (_engine.Surface is null) return;
        var open = _engine.Motion.State == RowSwipeMotion.Stage.Open;
        Cancel();
        if (e.Key == Key.Escape && open) e.Handled = true;
    }
}
