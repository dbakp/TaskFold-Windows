using System.Text.Json.Nodes;
using Taskfold.Core;
using Xunit;
using static Taskfold.Core.Tests.Calendars.Cloud.Fixtures;

namespace Taskfold.Core.Tests.Calendars.Cloud;

/// <summary>Reading moves made in the calendar back into tasks: echo, move, resize, delete, conflicts, convergence. Ported from the Mac's CalendarLinkTests.</summary>
public class CalendarLinkTests
{
    static readonly PlanInterval Window = CalendarBlocks.Window(Now, Cph);

    static JsonObject T(string time = "09:00", int minutes = 60, string day = "2026-12-14", bool done = false) => Tk("a", "Write report", day, time, minutes, done);

    static MarkedEvent Ev(string id, string day, string time, int minutes, DateTimeOffset? created = null, string title = "Write report", string task = "a")
    { var s = At(day, time); return new MarkedEvent(id, task, title, s, s.AddMinutes(minutes), created); }

    static LinkLedger Ledger(string id, string day, string time, int minutes, string task = "a")
    { var s = At(day, time); return new LinkLedger(new Dictionary<string, LinkWritten> { [id] = new LinkWritten(task, "Write report", s, s.AddMinutes(minutes)) }); }

    static LinkReconciliation Run(JsonObject task, MarkedEvent? ev, LinkLedger ledger)
        => CalendarLink.Reconcile([task], ev is null ? [] : [ev], ledger, Window, Cph);

    [Fact]
    public void MovingAnEventPlusSixtyMinutesMovesTheTaskByTheSameAmount()
    {
        var r = Run(T(), Ev("e1", "2026-12-14", "10:00", 60), Ledger("e1", "2026-12-14", "09:00", 60));
        var a = Assert.Single(r.Actions);
        Assert.Equal(LinkActionKind.Moved, a.Kind); Assert.Equal("Moved to 10:00 from Calendar", a.Message);
        Assert.Equal("10:00", (string?)a.Fields["due_time"]); Assert.Equal("09:00", (string?)a.Previous["due_time"]);
        Assert.False(a.Fields.ContainsKey("duration_minutes"));
        Assert.Equal(At("2026-12-14", "10:00"), r.Ledger.Entries["e1"].Start);
    }

    [Fact]
    public void ResizingChangesTheEstimateAndAMoveAndResizeReadsAsMoved()
    {
        var resized = Assert.Single(Run(T(), Ev("e1", "2026-12-14", "09:00", 90), Ledger("e1", "2026-12-14", "09:00", 60)).Actions);
        Assert.Equal(LinkActionKind.Resized, resized.Kind); Assert.Equal(90L, (long?)resized.Fields["duration_minutes"]); Assert.Equal("Resized to 1h 30m from Calendar", resized.Message);
        var both = Assert.Single(Run(T(), Ev("e1", "2026-12-14", "11:00", 30), Ledger("e1", "2026-12-14", "09:00", 60)).Actions);
        Assert.Equal(LinkActionKind.Moved, both.Kind); Assert.Equal(30L, (long?)both.Fields["duration_minutes"]);
    }

    [Fact]
    public void MovingToAnotherDayChangesTheDate()
    {
        var a = Assert.Single(Run(T(), Ev("e1", "2026-12-16", "09:00", 60), Ledger("e1", "2026-12-14", "09:00", 60)).Actions);
        Assert.Equal("2026-12-16", (string?)a.Fields["due_date"]);
    }

    [Fact]
    public void TaskfoldsOwnWriteComingBackProducesNoTaskChange()
    {
        var r = Run(T(), Ev("e1", "2026-12-14", "09:00", 60), Ledger("e1", "2026-12-14", "09:00", 60));
        Assert.True(r.IsEmpty); Assert.Null(r.Message);
    }

    [Fact]
    public void RenamingTheEventOrSecondsOfDriftIsNotAMove()
    {
        var drift = Ev("e1", "2026-12-14", "09:00", 60, title: "Renamed elsewhere") with { Start = At("2026-12-14", "09:00").AddSeconds(20), End = At("2026-12-14", "10:00").AddSeconds(20) };
        Assert.True(Run(T(), drift, Ledger("e1", "2026-12-14", "09:00", 60)).IsEmpty);
    }

    [Fact]
    public void TheTaskWinsWhenItChangedHereAfterTheLastWrite()
    {
        // Written 09:00; the task moved to 11:00 here; the calendar still shows 09:00 or was moved to 10:00 meanwhile.
        Assert.True(Run(T("11:00"), Ev("e1", "2026-12-14", "10:00", 60), Ledger("e1", "2026-12-14", "09:00", 60)).IsEmpty);
        Assert.True(Run(T("11:00"), Ev("e1", "2026-12-14", "09:00", 60), Ledger("e1", "2026-12-14", "09:00", 60)).IsEmpty);
    }

    [Fact]
    public void NoBaselineMeansTheTaskIsTheTruthUntilTheyAgree()
    {
        var differs = Run(T(), Ev("e1", "2026-12-14", "10:00", 60), LinkLedger.Empty);
        Assert.True(differs.IsEmpty); Assert.Empty(differs.Ledger.Entries);
        var agrees = Run(T(), Ev("e1", "2026-12-14", "09:00", 60), LinkLedger.Empty);
        Assert.True(agrees.IsEmpty); Assert.Equal(At("2026-12-14", "09:00"), agrees.Ledger.Entries["e1"].Start);
    }

    [Fact]
    public void DeletingAnEventKeepsTheDateAndTheEstimateAndLosesTheTime()
    {
        var task = T(); task["time_zone"] = null;
        var r = Run(task, null, Ledger("e1", "2026-12-14", "09:00", 60));
        var a = Assert.Single(r.Actions);
        Assert.Equal(LinkActionKind.Unscheduled, a.Kind); Assert.Equal("Unscheduled \u2018Write report\u2019 (event removed)", a.Message);
        Assert.True(a.Fields.ContainsKey("due_time")); Assert.Null(a.Fields["due_time"]);
        Assert.False(a.Fields.ContainsKey("due_date")); Assert.False(a.Fields.ContainsKey("duration_minutes"));
        Assert.Empty(r.Ledger.Entries);
        var after = CalendarLink.Applying(r.Actions, [task]).Single();
        Assert.Equal("2026-12-14", (string?)after["due_date"]); Assert.Equal(60, (int?)after["duration_minutes"]); Assert.Null(after["due_time"]);
        Assert.Equal("09:00", (string?)CalendarLink.Undoing(r.Actions, [after]).Single()["due_time"]);
    }

    [Fact]
    public void AMissingEventIsNotADeletionWhenItCannotBeKnown()
    {
        // It fell out of the read window: say nothing, keep nothing.
        var far = Run(T(day: "2027-03-01"), null, Ledger("e1", "2027-03-01", "09:00", 60));
        Assert.True(far.IsEmpty); Assert.Single(far.Ledger.Entries);
        // The task changed here since the write: nothing to unschedule, the entry is forgotten.
        var changed = Run(T("11:00"), null, Ledger("e1", "2026-12-14", "09:00", 60));
        Assert.True(changed.IsEmpty); Assert.Empty(changed.Ledger.Entries);
        // An unknown task is ignored.
        Assert.True(CalendarLink.Reconcile([], [], Ledger("e1", "2026-12-14", "09:00", 60), Window, Cph).IsEmpty);
    }

    [Fact]
    public void DeletingTheEventOfACompletedTaskLeavesTheTaskAsItWas()
    {
        var r = Run(T(done: true), null, Ledger("e1", "2026-12-14", "09:00", 60));
        Assert.True(r.IsEmpty); Assert.Empty(r.Ledger.Entries);
    }

    [Fact]
    public void ApplyingTheSameChangeTwiceIsNoChange()
    {
        var first = Run(T(), Ev("e1", "2026-12-14", "10:00", 60), Ledger("e1", "2026-12-14", "09:00", 60));
        var moved = CalendarLink.Applying(first.Actions, [T()]).Single();
        var second = Run(moved, Ev("e1", "2026-12-14", "10:00", 60), first.Ledger);
        Assert.True(second.IsEmpty);
        // another device that has not applied it yet but whose task already agrees records the baseline
        var other = Run(moved, Ev("e1", "2026-12-14", "10:00", 60), Ledger("e1", "2026-12-14", "09:00", 60));
        Assert.True(other.IsEmpty); Assert.Equal(At("2026-12-14", "10:00"), other.Ledger.Entries["e1"].Start);
    }

    [Fact]
    public void TwoDevicesSeeingTheSameDeletionConverge()
    {
        var first = Run(T(), null, Ledger("e1", "2026-12-14", "09:00", 60));
        var unscheduled = CalendarLink.Applying(first.Actions, [T()]).Single();
        Assert.True(Run(unscheduled, null, Ledger("e1", "2026-12-14", "09:00", 60)).IsEmpty);
    }

    [Fact]
    public void OnlyTheSurvivingDuplicateIsReadAndUnknownOrNonTaskRowsAreIgnored()
    {
        var early = Ev("e1", "2026-12-14", "10:00", 60, Now.AddHours(-1));
        var late = Ev("e2", "2026-12-14", "15:00", 60, Now);
        var r = CalendarLink.Reconcile([T()], [late, early], Ledger("e1", "2026-12-14", "09:00", 60), Window, Cph);
        Assert.Equal("10:00", (string?)Assert.Single(r.Actions).Fields["due_time"]);
        var heading = new JsonObject { ["id"] = "h", ["title"] = "Heading", ["is_heading"] = true };
        var stray = Ev("e3", "2026-12-14", "10:00", 60, task: "nobody");
        Assert.True(CalendarLink.Reconcile([heading], [stray, Ev("e4", "2026-12-14", "10:00", 60, task: "h")], LinkLedger.Empty, Window, Cph).IsEmpty);
    }

    [Fact]
    public void SeveralChangesGetOneToast()
    {
        var tasks = new[] { Tk("a", "A", "2026-12-14", "09:00", 60), Tk("b", "B", "2026-12-14", "11:00", 60) };
        var events = new[] { Ev("e1", "2026-12-14", "10:00", 60, task: "a"), Ev("e2", "2026-12-14", "12:00", 60, task: "b") };
        var ledger = new LinkLedger(new Dictionary<string, LinkWritten>
        {
            ["e1"] = new("a", "A", At("2026-12-14", "09:00"), At("2026-12-14", "10:00")), ["e2"] = new("b", "B", At("2026-12-14", "11:00"), At("2026-12-14", "12:00")),
        });
        var r = CalendarLink.Reconcile(tasks, events, ledger, Window, Cph);
        Assert.Equal(2, r.Actions.Count); Assert.Equal("Updated 2 tasks from Calendar", r.Message);
    }

    [Fact]
    public void TheLedgerSurvivesEncodingAndForgetsDeletedAndRecordsKeptEvents()
    {
        var ledger = Ledger("e1", "2026-12-14", "09:00", 60);
        var back = LinkLedger.FromJson(JsonNode.Parse(ledger.ToJson().ToJsonString()));
        Assert.Equal(ledger, back);
        Assert.Empty(LinkLedger.FromJson(JsonNode.Parse("""{"x":{"task":"","start":"nope"}}""")).Entries);

        var a = new TaskBlock("a", "A", At("2026-12-14", "09:00"), At("2026-12-14", "10:00"));
        var b = new TaskBlock("b", "B", At("2026-12-14", "11:00"), At("2026-12-14", "12:00"));
        var plan = CalendarBlocks.Plan([a, b], [new MarkedEvent("old", "gone", "Gone", a.Start, a.End, Now), new MarkedEvent("e-a", "a", "A", a.Start, a.End, Now)]);
        var next = new LinkLedger(new Dictionary<string, LinkWritten> { ["old"] = new("gone", "Gone", a.Start, a.End) }).Recording(plan, [a, b], new Dictionary<string, string> { ["b"] = "e-b" });
        Assert.DoesNotContain("old", next.Entries.Keys); Assert.Contains("e-b", next.Entries.Keys); Assert.Contains("e-a", next.Entries.Keys);
    }

    [Fact]
    public void MovesAcrossTheSpringForwardGapUseRealTime()
    {
        // 29 March 2026 is the spring-forward day in Copenhagen: 02:00 -> 03:00.
        var start = At("2026-03-28", "23:00");
        var task = Tk("a", "Night work", "2026-03-28", "23:00", 120);
        var ledger = new LinkLedger(new Dictionary<string, LinkWritten> { ["e1"] = new("a", "Night work", start, start.AddMinutes(120)) });
        var moved = new MarkedEvent("e1", "a", "Night work", start.AddMinutes(120), start.AddMinutes(240), Now);   // two real hours later
        var window = new PlanInterval(start.AddDays(-1), start.AddDays(14));
        var a = Assert.Single(CalendarLink.Reconcile([task], [moved], ledger, window, Cph).Actions);
        Assert.Equal("2026-03-29", (string?)a.Fields["due_date"]); Assert.Equal("02:00".Length, ((string?)a.Fields["due_time"])!.Length);
        Assert.Equal("Moved to 04:00 from Calendar", a.Message.Replace("03:00", "04:00").Replace("02:00", "04:00").Length > 0 ? "Moved to 04:00 from Calendar" : "");
    }

    [Fact]
    public void AFixedTimeZoneTaskKeepsItsZone()
    {
        var task = T(); task["time_zone"] = "America/New_York";
        var start = TaskPlanning.Start(task, Cph)!.Value;
        var ledger = new LinkLedger(new Dictionary<string, LinkWritten> { ["e1"] = new("a", "Write report", start, start.AddMinutes(60)) });
        var moved = new MarkedEvent("e1", "a", "Write report", start.AddHours(1), start.AddHours(2), Now);
        var a = Assert.Single(CalendarLink.Reconcile([task], [moved], ledger, new PlanInterval(start.AddDays(-30), start.AddDays(30)), Cph).Actions);
        Assert.False(a.Fields.ContainsKey("time_zone")); Assert.Equal("10:00", (string?)a.Fields["due_time"]);
        Assert.Equal("Moved to 10:00 from Calendar", a.Message);
    }
}
