namespace Taskfold.Core;

/// <summary>What a swipe edge does (the Mac's <c>RowGestureAction</c>). Stored per device as <c>complete</c>, <c>tomorrow</c>, <c>edit</c> or <c>none</c>.</summary>
public enum RowSwipeAction
{
    /// <summary>Complete an open task, reopen a completed one.</summary>
    Complete,
    /// <summary>Plan an open task for tomorrow.</summary>
    Tomorrow,
    /// <summary>Open the task for editing.</summary>
    Edit,
    /// <summary>The edge has no gesture.</summary>
    None,
}

/// <summary>What a revealed button does once it is activated (the Mac's <c>RowGestureCommand</c>); Delete is only ever a button.</summary>
public enum RowSwipeCommand { Complete, Tomorrow, Edit, Delete }

/// <summary>Device preferences for the row swipe gestures: their keys, defaults and the words shown for them.</summary>
public static class RowSwipeSettings
{
    /// <summary>Key of the action at the leading edge (swipe right).</summary>
    public const string LeadingKey = "mac.rowGesture.leading";
    /// <summary>Key of the action at the trailing edge (swipe left).</summary>
    public const string TrailingKey = "mac.rowGesture.trailing";
    /// <summary>Key of "full swipe to act".</summary>
    public const string FullSwipeKey = "mac.rowGesture.fullSwipe";
    /// <summary>Key of "reverse touchpad direction" (Windows only; natural scrolling is read from the system when unset).</summary>
    public const string ReverseTouchpadKey = "rowGesture.reverseTouchpad";

    /// <summary>Default leading action.</summary>
    public const RowSwipeAction DefaultLeading = RowSwipeAction.Complete;
    /// <summary>Default trailing action.</summary>
    public const RowSwipeAction DefaultTrailing = RowSwipeAction.Tomorrow;

    /// <summary>The stored value of an action.</summary>
    public static string Key(RowSwipeAction action) => action switch
    {
        RowSwipeAction.Complete => "complete", RowSwipeAction.Tomorrow => "tomorrow", RowSwipeAction.Edit => "edit", _ => "none",
    };

    /// <summary>Reads a stored value; anything unknown disables the edge (an invalid future value never changes tasks).</summary>
    public static RowSwipeAction Parse(string? value) => value switch
    {
        "complete" => RowSwipeAction.Complete, "tomorrow" => RowSwipeAction.Tomorrow, "edit" => RowSwipeAction.Edit, _ => RowSwipeAction.None,
    };

    /// <summary>The picker wording.</summary>
    public static string Title(RowSwipeAction action) => action switch
    {
        RowSwipeAction.Complete => "Complete / Reopen", RowSwipeAction.Tomorrow => "Tomorrow", RowSwipeAction.Edit => "Edit", _ => "None",
    };

    /// <summary>The actions in picker order.</summary>
    public static IReadOnlyList<RowSwipeAction> All { get; } = [RowSwipeAction.Complete, RowSwipeAction.Tomorrow, RowSwipeAction.Edit, RowSwipeAction.None];

    /// <summary>Full swipes may only complete/reopen or move to tomorrow; Edit and Delete always need a click.</summary>
    public static bool PermitsFullSwipe(RowSwipeAction action) => action is RowSwipeAction.Complete or RowSwipeAction.Tomorrow;

    /// <summary>The command a gesture action stands for; null for None.</summary>
    public static RowSwipeCommand? Command(RowSwipeAction action) => action switch
    {
        RowSwipeAction.Complete => RowSwipeCommand.Complete, RowSwipeAction.Tomorrow => RowSwipeCommand.Tomorrow, RowSwipeAction.Edit => RowSwipeCommand.Edit, _ => null,
    };
}

/// <summary>
/// Logical leading/trailing movement of one row, independent of how input arrives and how it is drawn (the Mac's <c>RowGestureMotion</c>).
/// Deltas describe finger movement. A swipe is claimed only when it is deliberately horizontal; vertical or diagonal input is rejected so
/// scrolling and drag and drop keep working.
/// </summary>
public sealed class RowSwipeMotion
{
    /// <summary>Stages of one gesture.</summary>
    public enum Stage { Idle, Pending, Rejected, Tracking, Open }

    /// <summary>Width of the leading action button.</summary>
    public const double LeadingWidth = 104;
    /// <summary>Width of the trailing buttons (Delete plus the primary action share it).</summary>
    public const double TrailingWidth = 192;
    /// <summary>Horizontal travel before a swipe is claimed.</summary>
    public const double ClaimDistance = 8;
    /// <summary>Vertical travel that rejects a swipe in favour of scrolling.</summary>
    public const double RejectDistance = 6;
    /// <summary>A claim needs horizontal travel to exceed vertical travel by this factor.</summary>
    public const double HorizontalBias = 1.6;
    /// <summary>Finger travel of a full swipe.</summary>
    public const double FullSwipeTravel = 120;

    double _x, _y, _initial;

    /// <summary>Action at the leading edge.</summary>
    public RowSwipeAction Leading { get; set; } = RowSwipeSettings.DefaultLeading;
    /// <summary>Action at the trailing edge.</summary>
    public RowSwipeAction Trailing { get; set; } = RowSwipeSettings.DefaultTrailing;
    /// <summary>Whether a long swipe acts without a button.</summary>
    public bool FullSwipe { get; set; }
    /// <summary>False for a completed row: Tomorrow is not offered.</summary>
    public bool CanReschedule { get; set; } = true;
    /// <summary>False for a row that cannot be completed (a heading).</summary>
    public bool CanComplete { get; set; } = true;
    /// <summary>Right-to-left layouts mirror the edges.</summary>
    public bool RightToLeft { get; set; }
    /// <summary>Current stage.</summary>
    public Stage State { get; private set; } = Stage.Idle;
    /// <summary>Signed logical displacement of the row content (positive reveals the leading edge).</summary>
    public double Offset { get; private set; }
    /// <summary>Width of the row.</summary>
    public double Width { get; private set; } = 640;

    RowSwipeAction Allowed(RowSwipeAction action)
        => action == RowSwipeAction.Tomorrow && !CanReschedule || action == RowSwipeAction.Complete && !CanComplete ? RowSwipeAction.None : action;

    /// <summary>The leading action as this row can use it (None when it cannot be completed or rescheduled).</summary>
    public RowSwipeAction EffectiveLeading => Allowed(Leading);
    /// <summary>The trailing action as this row can use it.</summary>
    public RowSwipeAction EffectiveTrailing => Allowed(Trailing);

    /// <summary>The action the current displacement would run.</summary>
    public RowSwipeAction Action => Allowed(Offset >= 0 ? Leading : Trailing);

    /// <summary>True while a full swipe would act on release.</summary>
    public bool Armed
        => State == Stage.Tracking && FullSwipe && RowSwipeSettings.PermitsFullSwipe(Action) && Math.Abs(_x) >= FullSwipeTravel
           && Math.Abs(Offset) >= Math.Max(120, Math.Min(240, Width * 0.55));

    /// <summary>Starts tracking; <paramref name="initialOffset"/> continues from an already revealed row.</summary>
    public void Begin(double width, double initialOffset = 0)
    {
        Cancel();
        Width = double.IsFinite(width) ? Math.Max(1, width) : 640;
        _initial = double.IsFinite(initialOffset) ? initialOffset : 0;
        Offset = _initial; State = Stage.Pending;
    }

    /// <summary>Adds finger movement. Returns true only once a horizontal sequence is claimed.</summary>
    public bool Move(double dx, double dy)
    {
        if (!double.IsFinite(dx) || !double.IsFinite(dy)) { Cancel(); return false; }
        if (State is not (Stage.Pending or Stage.Tracking)) return false;
        _x += dx; _y += dy;
        if (!double.IsFinite(_x) || !double.IsFinite(_y)) { Cancel(); return false; }
        var logical = _x * (RightToLeft ? -1 : 1);
        if (State == Stage.Pending)
        {
            if (Math.Abs(_x) >= ClaimDistance && Math.Abs(_x) > Math.Abs(_y) * HorizontalBias)
            {
                if (Allowed(logical > 0 ? Leading : Trailing) == RowSwipeAction.None) { State = Stage.Rejected; return false; }
                State = Stage.Tracking;
            }
            else if (Math.Abs(_y) >= RejectDistance) { State = Stage.Rejected; return false; }
            else return false;
        }
        var raw = _initial + logical;
        var edge = Allowed(raw >= 0 ? Leading : Trailing);
        if (edge == RowSwipeAction.None) { Offset = 0; return true; }
        var reveal = Math.Min(Width, raw >= 0 ? LeadingWidth : TrailingWidth);
        var cap = FullSwipe && RowSwipeSettings.PermitsFullSwipe(edge) ? Width : Math.Min(Width, reveal + 24);
        var magnitude = Math.Min(cap, Math.Abs(raw) <= reveal ? Math.Abs(raw) : reveal + (Math.Abs(raw) - reveal) * 0.55);
        Offset = raw < 0 ? -magnitude : magnitude;
        return true;
    }

    /// <summary>Ends the gesture. Returns the action of a full swipe, or null (the row settles open or closed).</summary>
    public RowSwipeAction? Finish()
    {
        if (State != Stage.Tracking) { Cancel(); return null; }
        if (Armed) { var result = Action; Cancel(); return result; }
        var reveal = Math.Min(Width, Offset >= 0 ? LeadingWidth : TrailingWidth);
        if (Math.Abs(Offset) >= Math.Min(36, reveal * 0.35) && Action != RowSwipeAction.None)
        {
            Offset = Offset < 0 ? -reveal : reveal; State = Stage.Open;
        }
        else Cancel();
        return null;
    }

    /// <summary>Returns to rest.</summary>
    public void Cancel() { State = Stage.Idle; Offset = 0; _x = 0; _y = 0; _initial = 0; }
}

/// <summary>One step of an input sequence.</summary>
public enum RowSwipePhase { Begin, Change, End, Cancel }

/// <summary>A row that can take a swipe, as the view describes it when a sequence begins.</summary>
/// <param name="Id">Identity of the row (the task id).</param>
/// <param name="Width">Width of the row.</param>
/// <param name="Completed">Whether the task is completed.</param>
/// <param name="CanComplete">False for rows that are not tasks.</param>
public sealed record RowSwipeTarget(string Id, double Width, bool Completed, bool CanComplete = true);

/// <summary>
/// One owner of the swipe gesture per list (the Mac's <c>MacRowSwipeController</c> without the AppKit parts). It claims a horizontal
/// sequence for one row, tells the view how far to draw it, and delivers a command at most once. Anything that could make the action
/// stale (another gesture, scrolling, a drag, a preference change, the row going away) revokes it first.
/// </summary>
public sealed class RowSwipeEngine
{
    readonly RowSwipeMotion _motion = new();
    string? _surface;
    RowSwipeTarget? _target;
    bool _suppressTail;
    bool _abandoned;

    /// <summary>Raised with the row id and command when a swipe or a revealed button acts. Raised once per gesture.</summary>
    public event Action<string, RowSwipeCommand>? Dispatched;

    /// <summary>Whether a swipe may start at all (false while a drag, search or multi-selection is in progress).</summary>
    public Func<bool> IsAvailable { get; set; } = () => true;

    /// <summary>The motion (for the view to read the offset, stage and edge actions).</summary>
    public RowSwipeMotion Motion => _motion;
    /// <summary>The row the gesture belongs to, or null.</summary>
    public string? Surface => _surface;
    /// <summary>True while a claimed horizontal sequence is under way (vertical scroll and drag must stay out).</summary>
    public bool Claiming => _motion.State == RowSwipeMotion.Stage.Tracking;
    /// <summary>The row's displacement for drawing, in layout coordinates (already mirrored for right-to-left).</summary>
    public double OffsetFor(string id) => _surface == id ? _motion.Offset * (_motion.RightToLeft ? -1 : 1) : 0;

    /// <summary>Applies the preferences; any gesture in progress is cancelled.</summary>
    public void Configure(RowSwipeAction leading, RowSwipeAction trailing, bool fullSwipe, bool rightToLeft = false)
    {
        Cancel();
        _motion.Leading = leading; _motion.Trailing = trailing; _motion.FullSwipe = fullSwipe; _motion.RightToLeft = rightToLeft;
    }

    /// <summary>Revokes any gesture and puts the row back.</summary>
    public void Cancel()
    {
        if (_surface is null && _motion.State == RowSwipeMotion.Stage.Idle) return;
        if (_motion.State == RowSwipeMotion.Stage.Tracking) { _abandoned = true; _suppressTail = true; }
        _target = null;
        _motion.Cancel(); _surface = null;
    }

    /// <summary>Whether the pointer at <paramref name="x"/> (row-relative) is on a revealed action rather than the shifted content.</summary>
    public bool ActionsContain(double x, double rowWidth)
    {
        if (_motion.State != RowSwipeMotion.Stage.Open || _surface is null) return false;
        var offset = OffsetFor(_surface);
        return offset > 0 ? x < offset : x > rowWidth + offset;
    }

    /// <summary>
    /// Feeds one input step. <paramref name="resolve"/> finds the row under the pointer when a sequence begins. Returns true when the input
    /// belongs to a claimed swipe and must not scroll or drag.
    /// </summary>
    public bool Route(RowSwipePhase phase, double dx, double dy, Func<RowSwipeTarget?> resolve)
    {
        if (phase == RowSwipePhase.Begin)
        {
            _abandoned = false; _suppressTail = false;
            if (!IsAvailable() || resolve() is not { } row) { Cancel(); _abandoned = false; _suppressTail = false; return false; }
            var previous = _surface == row.Id && _motion.State == RowSwipeMotion.Stage.Open ? _motion.Offset : 0;
            Cancel(); _abandoned = false; _suppressTail = false;
            _target = row; _surface = row.Id;
            _motion.CanReschedule = !row.Completed; _motion.CanComplete = row.CanComplete;
            _motion.Begin(row.Width, previous);
        }
        if (_abandoned)
        {
            if (phase is RowSwipePhase.End or RowSwipePhase.Cancel) _abandoned = false;
            return true;
        }
        if (_target is null || !IsAvailable())
        {
            var owned = _motion.State == RowSwipeMotion.Stage.Tracking;
            Cancel(); return owned;
        }
        switch (phase)
        {
            case RowSwipePhase.Cancel:
            {
                var owned = _motion.State == RowSwipeMotion.Stage.Tracking; Cancel(); _abandoned = false; return owned;
            }
            case RowSwipePhase.Begin or RowSwipePhase.Change:
            {
                if (!double.IsFinite(dx) || !double.IsFinite(dy)) { var owned = _motion.State == RowSwipeMotion.Stage.Tracking; Cancel(); return owned; }
                var consumed = _motion.Move(dx, dy);
                // Keep the native vertical sequence, and close a row that was open.
                if (_motion.State == RowSwipeMotion.Stage.Rejected) { _target = null; _surface = null; }
                return consumed;
            }
            default:
            {
                _motion.Move(dx, dy);
                var owned = _motion.State == RowSwipeMotion.Stage.Tracking;
                var id = _surface;
                var action = _motion.Finish();
                _suppressTail = owned;
                if (action is { } a && RowSwipeSettings.Command(a) is { } command && id is not null)
                {
                    _target = null; _surface = null;
                    Dispatched?.Invoke(id, command);
                }
                else if (_motion.State != RowSwipeMotion.Stage.Open) { _target = null; _surface = null; }
                return owned;
            }
        }
    }

    /// <summary>Swallows the tail (inertia) of a sequence this engine owned. Returns true while it should be swallowed.</summary>
    public bool SwallowTail(bool tailEnded)
    {
        var swallow = _suppressTail;
        if (tailEnded) _suppressTail = false;
        return swallow;
    }

    /// <summary>A revealed button was activated. Delivered once; a second activation after the first finds nothing.</summary>
    public bool Perform(RowSwipeCommand command, string id)
    {
        if (_surface != id || _motion.State != RowSwipeMotion.Stage.Open || !IsAvailable()) return false;
        Cancel();
        Dispatched?.Invoke(id, command);
        return true;
    }
}

/// <summary>
/// Turns a stream of precision-touchpad wheel steps (which carry no begin/end of their own) into swipe sequences: a step after a quiet
/// gap begins a sequence and a quiet gap ends it. Pure, driven by the caller's clock.
/// </summary>
public sealed class WheelSwipeSequencer
{
    /// <summary>Quiet time after the last step that ends a sequence, in milliseconds.</summary>
    public const double IdleGapMs = 140;
    /// <summary>Pixels of finger travel one wheel notch stands for.</summary>
    public const double PixelsPerNotch = 60;

    double _lastMs = double.NegativeInfinity;
    bool _active;

    /// <summary>Whether a sequence is under way.</summary>
    public bool Active => _active;

    /// <summary>The phase a step at <paramref name="nowMs"/> has: Begin after a quiet gap, Change inside a sequence.</summary>
    public RowSwipePhase Step(double nowMs)
    {
        var begins = !_active || nowMs - _lastMs > IdleGapMs;
        _active = true; _lastMs = nowMs;
        return begins ? RowSwipePhase.Begin : RowSwipePhase.Change;
    }

    /// <summary>True when a sequence ran and has been quiet long enough to end.</summary>
    public bool Expired(double nowMs) => _active && nowMs - _lastMs > IdleGapMs;

    /// <summary>Ends the sequence.</summary>
    public void Reset() { _active = false; _lastMs = double.NegativeInfinity; }

    /// <summary>Finger movement in pixels for a wheel step. <paramref name="reverse"/> flips it (natural scrolling reads the other way).</summary>
    public static (double Dx, double Dy) Pixels(double wheelX, double wheelY, bool reverse)
    {
        var sign = reverse ? -1 : 1;
        // Wheel Y is positive for "scroll up"; finger travel on screen is downward for that, hence the sign flip on Y only.
        return (wheelX * PixelsPerNotch * sign, -wheelY * PixelsPerNotch * sign);
    }
}
