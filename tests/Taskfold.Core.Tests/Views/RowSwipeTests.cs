namespace Taskfold.Core.Tests.Views;

public class RowSwipeTests
{
    static RowSwipeTarget Row(string id = "a", bool completed = false, bool canComplete = true, double width = 640) => new(id, width, completed, canComplete);

    static RowSwipeEngine Engine(RowSwipeAction leading = RowSwipeAction.Complete, RowSwipeAction trailing = RowSwipeAction.Tomorrow, bool full = false, List<(string, RowSwipeCommand)>? log = null)
    {
        var engine = new RowSwipeEngine();
        engine.Configure(leading, trailing, full);
        engine.Dispatched += (id, command) => log?.Add((id, command));
        return engine;
    }

    [Fact]
    public void Settings_parse_stored_values_and_disable_unknown_ones()
    {
        Assert.Equal(RowSwipeAction.Complete, RowSwipeSettings.Parse("complete"));
        Assert.Equal(RowSwipeAction.Tomorrow, RowSwipeSettings.Parse("tomorrow"));
        Assert.Equal(RowSwipeAction.Edit, RowSwipeSettings.Parse("edit"));
        Assert.Equal(RowSwipeAction.None, RowSwipeSettings.Parse("delete"));
        Assert.Equal(RowSwipeAction.None, RowSwipeSettings.Parse(null));
        foreach (var action in RowSwipeSettings.All) Assert.Equal(action, RowSwipeSettings.Parse(RowSwipeSettings.Key(action)));
        Assert.Equal("Complete / Reopen", RowSwipeSettings.Title(RowSwipeAction.Complete));
        Assert.False(RowSwipeSettings.PermitsFullSwipe(RowSwipeAction.Edit));
        Assert.Null(RowSwipeSettings.Command(RowSwipeAction.None));
    }

    [Fact]
    public void A_vertical_or_diagonal_move_is_rejected_so_scrolling_continues()
    {
        var motion = new RowSwipeMotion();
        motion.Begin(640);
        Assert.False(motion.Move(2, 7));
        Assert.Equal(RowSwipeMotion.Stage.Rejected, motion.State);

        motion.Begin(640);
        Assert.False(motion.Move(5, 3)); // too small to claim or reject yet
        Assert.Equal(RowSwipeMotion.Stage.Pending, motion.State);
        Assert.False(motion.Move(0, 3)); // vertical travel now passes the reject distance
        Assert.Equal(RowSwipeMotion.Stage.Rejected, motion.State);
    }

    [Fact]
    public void A_deliberate_horizontal_move_is_claimed_and_follows_the_finger()
    {
        var motion = new RowSwipeMotion();
        motion.Begin(640);
        Assert.False(motion.Move(4, 0)); // still below the claim distance
        Assert.True(motion.Move(30, 1));
        Assert.Equal(RowSwipeMotion.Stage.Tracking, motion.State);
        Assert.Equal(34, motion.Offset);
        Assert.Equal(RowSwipeAction.Complete, motion.Action);
    }

    [Fact]
    public void Past_the_reveal_width_the_row_resists()
    {
        var motion = new RowSwipeMotion();
        motion.Begin(640);
        motion.Move(RowSwipeMotion.LeadingWidth + 100, 0);
        Assert.InRange(motion.Offset, RowSwipeMotion.LeadingWidth, RowSwipeMotion.LeadingWidth + 24);
    }

    [Fact]
    public void Releasing_past_the_threshold_opens_the_row_and_short_of_it_closes_it()
    {
        var open = new RowSwipeMotion();
        open.Begin(640); open.Move(60, 0);
        Assert.Null(open.Finish());
        Assert.Equal(RowSwipeMotion.Stage.Open, open.State);
        Assert.Equal(RowSwipeMotion.LeadingWidth, open.Offset);

        var trailing = new RowSwipeMotion();
        trailing.Begin(640); trailing.Move(-60, 0);
        trailing.Finish();
        Assert.Equal(-RowSwipeMotion.TrailingWidth, trailing.Offset);

        var closed = new RowSwipeMotion();
        closed.Begin(640); closed.Move(20, 0);
        Assert.Null(closed.Finish());
        Assert.Equal(RowSwipeMotion.Stage.Idle, closed.State);
        Assert.Equal(0, closed.Offset);
    }

    [Fact]
    public void A_full_swipe_acts_only_when_enabled_and_only_for_complete_or_tomorrow()
    {
        var off = new RowSwipeMotion();
        off.Begin(640); off.Move(400, 0);
        Assert.False(off.Armed);
        Assert.Null(off.Finish());

        var on = new RowSwipeMotion { FullSwipe = true };
        on.Begin(640); on.Move(400, 0);
        Assert.True(on.Armed);
        Assert.Equal(RowSwipeAction.Complete, on.Finish());
        Assert.Equal(RowSwipeMotion.Stage.Idle, on.State);

        var edit = new RowSwipeMotion { FullSwipe = true, Leading = RowSwipeAction.Edit };
        edit.Begin(640); edit.Move(400, 0);
        Assert.False(edit.Armed);
        Assert.Null(edit.Finish());
        Assert.Equal(RowSwipeMotion.Stage.Open, edit.State);
    }

    [Fact]
    public void A_full_swipe_needs_both_enough_travel_and_enough_displacement()
    {
        var motion = new RowSwipeMotion { FullSwipe = true };
        motion.Begin(640); motion.Move(100, 0);
        Assert.False(motion.Armed);
    }

    [Fact]
    public void A_missing_action_is_never_offered()
    {
        var none = new RowSwipeMotion { Leading = RowSwipeAction.None };
        none.Begin(640);
        Assert.False(none.Move(40, 0));
        Assert.Equal(RowSwipeMotion.Stage.Rejected, none.State);

        var completed = new RowSwipeMotion { Trailing = RowSwipeAction.Tomorrow, CanReschedule = false };
        completed.Begin(640);
        Assert.False(completed.Move(-40, 0));
        Assert.Equal(RowSwipeMotion.Stage.Rejected, completed.State);

        var heading = new RowSwipeMotion { CanComplete = false };
        heading.Begin(640);
        Assert.False(heading.Move(40, 0));
    }

    [Fact]
    public void Right_to_left_mirrors_the_edges()
    {
        var motion = new RowSwipeMotion { RightToLeft = true, Leading = RowSwipeAction.Complete, Trailing = RowSwipeAction.Edit };
        motion.Begin(640);
        Assert.True(motion.Move(-40, 0)); // finger left is the leading edge in a mirrored layout
        Assert.Equal(RowSwipeAction.Complete, motion.Action);
        var engine = new RowSwipeEngine();
        engine.Configure(RowSwipeAction.Complete, RowSwipeAction.Tomorrow, false, rightToLeft: true);
        engine.Route(RowSwipePhase.Begin, -50, 0, () => Row());
        Assert.True(engine.OffsetFor("a") < 0);
    }

    [Fact]
    public void Non_finite_input_cancels()
    {
        var motion = new RowSwipeMotion();
        motion.Begin(640);
        Assert.False(motion.Move(double.NaN, 0));
        Assert.Equal(RowSwipeMotion.Stage.Idle, motion.State);
    }

    [Fact]
    public void The_engine_claims_a_horizontal_sequence_and_dispatches_a_full_swipe_once()
    {
        var log = new List<(string, RowSwipeCommand)>();
        var engine = Engine(full: true, log: log);
        Assert.True(engine.Route(RowSwipePhase.Begin, 20, 0, () => Row("t1")));
        Assert.True(engine.Claiming);
        Assert.True(engine.Route(RowSwipePhase.Change, 380, 0, () => null));
        Assert.True(engine.Route(RowSwipePhase.End, 0, 0, () => null));
        Assert.Equal([("t1", RowSwipeCommand.Complete)], log);
        Assert.Null(engine.Surface);
        // A second end (inertia) neither acts again nor is left claimed.
        Assert.False(engine.Route(RowSwipePhase.End, 0, 0, () => null));
        Assert.Single(log);
    }

    [Fact]
    public void The_tail_of_an_owned_sequence_is_swallowed_until_it_ends()
    {
        var engine = Engine();
        engine.Route(RowSwipePhase.Begin, 40, 0, () => Row());
        engine.Route(RowSwipePhase.End, 0, 0, () => null);
        Assert.True(engine.SwallowTail(false));
        Assert.True(engine.SwallowTail(true));
        Assert.False(engine.SwallowTail(false));
    }

    [Fact]
    public void A_vertical_sequence_is_not_claimed_and_leaves_no_row_shifted()
    {
        var engine = Engine();
        Assert.False(engine.Route(RowSwipePhase.Begin, 1, 9, () => Row()));
        Assert.False(engine.Claiming);
        Assert.Null(engine.Surface);
        Assert.Equal(0, engine.OffsetFor("a"));
    }

    [Fact]
    public void Nothing_under_the_pointer_or_an_unavailable_list_starts_nothing()
    {
        var engine = Engine();
        Assert.False(engine.Route(RowSwipePhase.Begin, 40, 0, () => null));
        engine.IsAvailable = () => false;
        Assert.False(engine.Route(RowSwipePhase.Begin, 40, 0, () => Row()));
        Assert.Null(engine.Surface);
    }

    [Fact]
    public void Losing_availability_mid_gesture_revokes_it_without_acting()
    {
        var log = new List<(string, RowSwipeCommand)>();
        var engine = Engine(full: true, log: log);
        var available = true;
        engine.IsAvailable = () => available;
        engine.Route(RowSwipePhase.Begin, 40, 0, () => Row());
        available = false;
        Assert.True(engine.Route(RowSwipePhase.Change, 300, 0, () => null)); // owned, so still swallowed
        Assert.False(engine.Claiming);
        Assert.Empty(log);
        available = true;
        Assert.True(engine.Route(RowSwipePhase.End, 0, 0, () => null)); // the rest of the owned sequence is still swallowed
        Assert.Empty(log);
    }

    [Fact]
    public void Cancelling_a_claimed_sequence_swallows_the_rest_and_never_finishes_the_task()
    {
        var log = new List<(string, RowSwipeCommand)>();
        var engine = Engine(full: true, log: log);
        engine.Route(RowSwipePhase.Begin, 40, 0, () => Row());
        engine.Cancel();
        Assert.True(engine.Route(RowSwipePhase.Change, 400, 0, () => null));
        Assert.True(engine.Route(RowSwipePhase.End, 0, 0, () => null));
        Assert.Empty(log);
        Assert.Null(engine.Surface);
    }

    [Fact]
    public void Reconfiguring_cancels_a_gesture()
    {
        var engine = Engine();
        engine.Route(RowSwipePhase.Begin, 60, 0, () => Row());
        engine.Route(RowSwipePhase.End, 0, 0, () => null);
        Assert.Equal("a", engine.Surface);
        engine.Configure(RowSwipeAction.Edit, RowSwipeAction.None, false);
        Assert.Null(engine.Surface);
        Assert.Equal(0, engine.OffsetFor("a"));
    }

    [Fact]
    public void A_revealed_button_delivers_once()
    {
        var log = new List<(string, RowSwipeCommand)>();
        var engine = Engine(log: log);
        engine.Route(RowSwipePhase.Begin, -70, 0, () => Row("t9"));
        engine.Route(RowSwipePhase.End, 0, 0, () => null);
        Assert.Equal(RowSwipeMotion.Stage.Open, engine.Motion.State);
        Assert.True(engine.ActionsContain(640 - 50, 640));
        Assert.False(engine.ActionsContain(100, 640));
        Assert.True(engine.Perform(RowSwipeCommand.Delete, "t9"));
        Assert.False(engine.Perform(RowSwipeCommand.Delete, "t9"));
        Assert.Equal([("t9", RowSwipeCommand.Delete)], log);
    }

    [Fact]
    public void A_button_for_another_row_or_a_closed_row_does_nothing()
    {
        var log = new List<(string, RowSwipeCommand)>();
        var engine = Engine(log: log);
        Assert.False(engine.Perform(RowSwipeCommand.Complete, "a"));
        engine.Route(RowSwipePhase.Begin, 70, 0, () => Row("a"));
        engine.Route(RowSwipePhase.End, 0, 0, () => null);
        Assert.False(engine.Perform(RowSwipeCommand.Complete, "b"));
        Assert.Empty(log);
    }

    [Fact]
    public void Swiping_an_open_row_continues_from_its_open_position()
    {
        var engine = Engine();
        engine.Route(RowSwipePhase.Begin, 70, 0, () => Row());
        engine.Route(RowSwipePhase.End, 0, 0, () => null);
        Assert.Equal(RowSwipeMotion.LeadingWidth, engine.OffsetFor("a"));
        engine.Route(RowSwipePhase.Begin, -20, 0, () => Row());
        Assert.Equal(RowSwipeMotion.LeadingWidth - 20, engine.OffsetFor("a"));
    }

    [Fact]
    public void A_completed_row_has_no_tomorrow_and_reopens_on_complete()
    {
        var engine = Engine();
        Assert.False(engine.Route(RowSwipePhase.Begin, -60, 0, () => Row(completed: true)));
        Assert.True(engine.Route(RowSwipePhase.Begin, 60, 0, () => Row(completed: true)));
    }

    [Fact]
    public void Wheel_steps_form_sequences_by_quiet_gaps()
    {
        var sequencer = new WheelSwipeSequencer();
        Assert.False(sequencer.Expired(0));
        Assert.Equal(RowSwipePhase.Begin, sequencer.Step(0));
        Assert.Equal(RowSwipePhase.Change, sequencer.Step(16));
        Assert.Equal(RowSwipePhase.Change, sequencer.Step(130));
        Assert.False(sequencer.Expired(200));
        Assert.True(sequencer.Expired(300));
        Assert.Equal(RowSwipePhase.Begin, sequencer.Step(400));
        sequencer.Reset();
        Assert.False(sequencer.Active);
    }

    [Fact]
    public void Wheel_steps_become_finger_pixels_and_reverse_on_request()
    {
        var (dx, dy) = WheelSwipeSequencer.Pixels(0.5, 0, false);
        Assert.Equal(30, dx);
        Assert.Equal(0, dy);
        Assert.Equal(-30, WheelSwipeSequencer.Pixels(0.5, 0, true).Dx);
        Assert.Equal(-60, WheelSwipeSequencer.Pixels(0, 1, false).Dy);
    }
}
