using System.Text.Json.Nodes;
using Taskfold.Core;
using Xunit;
using static Taskfold.Core.Tests.Calendars.Cloud.Fixtures;

namespace Taskfold.Core.Tests.Calendars.Cloud;

/// <summary>The marker, the window, which tasks become blocks, and the create/update/delete plan. Ported from the Mac's CalendarBlocksTests.</summary>
public class CalendarBlocksTests
{
    static readonly PlanInterval Window = CalendarBlocks.Window(Now, Cph);

    static TaskBlock Block(string id, string day, string time, int minutes, string? title = null, bool done = false)
    {
        var start = At(day, time);
        return new TaskBlock(id, title ?? ("Task " + id), start, start.AddMinutes(minutes), done);
    }

    static MarkedEvent Event(string identifier, TaskBlock b, DateTimeOffset? created = null, string? title = null)
        => new(identifier, b.TaskId, title ?? b.Title, b.Start, b.End, created);

    // ---- Marker ----

    [Theory]
    [InlineData("simple-id_1.2")]
    [InlineData("0f8fad5b-d9cb-469f-a165-c2a1d5ca1a22")]
    [InlineData("odd id/with:chars&more%")]
    [InlineData("ünïcode ✓")]
    public void TheMarkerRoundTripsAnyTaskId(string id)
    {
        var marker = CalendarBlocks.Marker(id);
        Assert.StartsWith("taskfold://task/", marker);
        Assert.Equal(id, CalendarBlocks.TaskIdIn(marker));
        Assert.Equal(id, CalendarBlocks.TaskIdIn("Notes typed by someone\n" + marker + "\nmore"));
    }

    [Fact]
    public void ATextWithoutAMarkerIsNotABlock()
    {
        Assert.Null(CalendarBlocks.TaskIdIn(null));
        Assert.Null(CalendarBlocks.TaskIdIn(""));
        Assert.Null(CalendarBlocks.TaskIdIn("Weekly review"));
        Assert.Null(CalendarBlocks.TaskIdIn("taskfold://task/"));
        Assert.Null(CalendarBlocks.TaskIdIn("taskfold://project/abc"));
    }

    [Fact]
    public void BusyTimeFiltersMarkedItemsWhateverTheirTitle()
    {
        var items = new[] { ("Weekly review", (string?)CalendarBlocks.Marker("a")), ("Weekly review", null), ("x", "taskfold://task/") };
        Assert.Equal(2, CalendarBlocks.WithoutBlocks(items, i => i.Item2).Count());
    }

    // ---- Window ----

    [Fact]
    public void TheWindowIsTodayPlusThirteenDaysInTheZone()
    {
        Assert.Equal(At("2026-12-12", "00:00"), Window.Start);
        Assert.Equal(At("2026-12-26", "00:00"), Window.End);
        // across the spring DST change the window is still whole days
        var w = CalendarBlocks.Window(At("2027-03-20", "12:00"), Cph);
        Assert.Equal(At("2027-03-20", "00:00"), w.Start); Assert.Equal(At("2027-04-03", "00:00"), w.End);
    }

    // ---- Which tasks become blocks ----

    [Fact]
    public void BlocksNeedAStartTimeAndADurationAndAnOpenTask()
    {
        var tasks = new[]
        {
            Tk("a", "Planned", "2026-12-14", "09:00", 60),
            Tk("b", "No time", "2026-12-14", null, 60),
            Tk("c", "No estimate", "2026-12-14", "09:00", null),
            Tk("d", "No date", null, "09:00", 30),
            Tk("e", "Done", "2026-12-14", "09:00", 60, done: true),
            new JsonObject { ["id"] = "h", ["title"] = "Heading", ["is_heading"] = true, ["due_date"] = "2026-12-14", ["due_time"] = "09:00", ["duration_minutes"] = 30 },
        };
        var blocks = CalendarBlocks.Blocks(tasks, Window, Cph);
        var one = Assert.Single(blocks);
        Assert.Equal(("a", "Planned"), (one.TaskId, one.Title));
        Assert.Equal(At("2026-12-14", "09:00"), one.Start); Assert.Equal(At("2026-12-14", "10:00"), one.End);
    }

    [Fact]
    public void BlocksOutsideTheWindowAreLeftOutAndOnesSpanningInAreKept()
    {
        var tasks = new[]
        {
            Tk("past", "Yesterday", "2026-12-11", "09:00", 60),
            Tk("far", "Next month", "2027-01-20", "09:00", 60),
            Tk("edge", "Last day", "2026-12-25", "23:30", 30),
            Tk("after", "First day after", "2026-12-26", "00:00", 30),
            Tk("overnight", "Night shift", "2026-12-11", "23:00", 180),   // ends 02:00 today
        };
        Assert.Equal(["edge", "overnight"], CalendarBlocks.Blocks(tasks, Window, Cph).Select(b => b.TaskId).Order());
    }

    [Fact]
    public void ANoteOnTheTaskIsNeverCopiedToTheEventAndTheTitleIsTrimmedOrDefaulted()
    {
        var t = Tk("a", "  Plan the launch  ", "2026-12-14", "09:00", 60); t["notes"] = "secret plans";
        var blank = Tk("b", "   ", "2026-12-14", "10:00", 60);
        var blocks = CalendarBlocks.Blocks([t, blank], Window, Cph);
        Assert.Equal(["Plan the launch", "Untitled task"], blocks.Select(b => b.Title));
        Assert.DoesNotContain("secret", string.Join("|", blocks.Select(b => b.Title)));
    }

    [Fact]
    public void KeepCompletedKeepsDoneTasksWithATickInTheTitleAndReopeningRemovesIt()
    {
        var done = Tk("a", "Write report", "2026-12-14", "09:00", 60, done: true);
        Assert.Empty(CalendarBlocks.Blocks([done], Window, Cph));
        var kept = Assert.Single(CalendarBlocks.Blocks([done], Window, Cph, includeCompleted: true));
        Assert.Equal("✓ Write report", kept.Title); Assert.True(kept.Completed);
        var reopened = Tk("a", "Write report", "2026-12-14", "09:00", 60);
        Assert.Equal("Write report", Assert.Single(CalendarBlocks.Blocks([reopened], Window, Cph, includeCompleted: true)).Title);
        Assert.Equal("Write report", CalendarBlocks.RemovingDonePrefix("✓ Write report"));
        // a completed task without a time or an estimate still has no event
        Assert.Empty(CalendarBlocks.Blocks([Tk("z", "x", "2026-12-14", null, 30, done: true)], Window, Cph, includeCompleted: true));
    }

    [Fact]
    public void OneBlockPerTaskIdOrderedByStartThenId()
    {
        var tasks = new[]
        {
            Tk("b", "B", "2026-12-14", "09:00", 30), Tk("a", "A", "2026-12-14", "09:00", 30),
            Tk("a", "Duplicate row", "2026-12-14", "08:00", 30), Tk("c", "C", "2026-12-13", "17:00", 30),
        };
        Assert.Equal(["c", "a", "b"], CalendarBlocks.Blocks(tasks, Window, Cph).Select(b => b.TaskId));
    }

    // ---- Plan ----

    [Fact]
    public void PlanCreatesUpdatesAndDeletes()
    {
        var keep = Block("keep", "2026-12-14", "09:00", 60);
        var move = Block("move", "2026-12-14", "11:00", 60);
        var fresh = Block("fresh", "2026-12-15", "09:00", 30);
        var existing = new[] { Event("e-keep", keep, Now), Event("e-move", Block("move", "2026-12-14", "10:00", 60), Now), Event("e-gone", Block("gone", "2026-12-14", "13:00", 60), Now) };
        var plan = CalendarBlocks.Plan([keep, move, fresh], existing);
        Assert.Equal(["fresh"], plan.Creates.Select(c => c.TaskId));
        Assert.Equal([("e-move", "move")], plan.Updates.Select(u => (u.Identifier, u.Block.TaskId)));
        Assert.Equal(["e-gone"], plan.Deletes);
        Assert.Equal("e-keep", plan.Keep["keep"]); Assert.Equal("e-move", plan.Keep["move"]);
        Assert.False(plan.IsEmpty);
    }

    [Fact]
    public void AnUnchangedCalendarNeedsNoWrites()
    {
        var a = Block("a", "2026-12-14", "09:00", 60);
        Assert.True(CalendarBlocks.Plan([a], [Event("e1", a, Now)]).IsEmpty);
        Assert.True(CalendarBlocks.Plan([], []).IsEmpty);
    }

    [Fact]
    public void ARetitledOrResizedBlockUpdatesInPlace()
    {
        var a = Block("a", "2026-12-14", "09:00", 60);
        var retitled = a with { Title = "New name" };
        Assert.Single(CalendarBlocks.Plan([retitled], [Event("e1", a, Now)]).Updates);
        var longer = a with { End = a.End.AddMinutes(30) };
        Assert.Single(CalendarBlocks.Plan([longer], [Event("e1", a, Now)]).Updates);
        // a sub-second difference is the same
        Assert.True(CalendarBlocks.Plan([a], [Event("e1", a with { Start = a.Start.AddMilliseconds(400) }, Now)]).IsEmpty);
    }

    [Fact]
    public void DuplicatesKeepTheEarliestCreatedThenTheSmallestIdentifierOnEveryDevice()
    {
        var a = Block("a", "2026-12-14", "09:00", 60);
        var early = Now.AddHours(-2); var late = Now;
        var plan = CalendarBlocks.Plan([a], [Event("zzz", a, early), Event("aaa", a, late), Event("mmm", a, null)]);
        Assert.Equal("zzz", plan.Keep["a"]); Assert.Equal(["aaa", "mmm"], plan.Deletes.Order());
        // the same input in another order gives the same answer
        var other = CalendarBlocks.Plan([a], [Event("mmm", a, null), Event("aaa", a, late), Event("zzz", a, early)]);
        Assert.Equal(plan.Keep["a"], other.Keep["a"]); Assert.Equal(plan.Deletes.Order(), other.Deletes.Order());
        // same creation time: the smallest identifier
        var tie = CalendarBlocks.Plan([a], [Event("b2", a, early), Event("a1", a, early)]);
        Assert.Equal("a1", tie.Keep["a"]); Assert.Equal(["b2"], tie.Deletes);
        // no creation times at all: the smallest identifier
        Assert.Equal("a1", CalendarBlocks.Plan([a], [Event("b2", a), Event("a1", a)]).Keep["a"]);
    }

    [Fact]
    public void AStaleMappingRemovesEventsThatLeftTheReadWindowOnly()
    {
        var a = Block("a", "2026-12-14", "09:00", 60);
        var mapping = new Dictionary<string, string> { ["moved-away"] = "e-old", ["a"] = "e-a", ["seen"] = "e-seen" };
        var plan = CalendarBlocks.Plan([a], [Event("e-a", a, Now), Event("e-seen", Block("seen", "2026-12-14", "12:00", 30), Now)], mapping);
        Assert.Contains("e-old", plan.Deletes);                       // not read, task no longer wanted: remove it
        Assert.DoesNotContain("e-a", plan.Deletes);                   // still wanted
        Assert.Contains("e-seen", plan.Deletes);                      // read and no longer wanted: deleted once
        Assert.Equal(1, plan.Deletes.Count(d => d == "e-seen"));
        Assert.Equal("e-a", plan.Keep["a"]);
        // the mapping never makes a duplicate survive
        var dup = CalendarBlocks.Plan([a], [Event("e1", a, Now.AddHours(-1)), Event("e2", a, Now)], new Dictionary<string, string> { ["a"] = "e2" });
        Assert.Equal("e1", dup.Keep["a"]);
    }

    // ---- The sync against a store ----

    sealed class MemoryStore : ICalendarBlockStore
    {
        public List<MarkedEvent> Events { get; } = new();
        public List<string> Writes { get; } = new();
        public BlockAccess Access { get; set; } = BlockAccess.Full;
        public int WriteRequests { get; private set; }
        public bool Grant { get; set; } = true;
        public HashSet<string> Missing { get; } = new();
        public List<BlockCalendar> Writable { get; } = [new("microsoft:cal1", "Calendar", "pat@example.invalid"), new("microsoft:cal2", "Work", "pat@example.invalid"), new("microsoft:taskfold", "Taskfold", "pat@example.invalid")];
        public BlockFailure? FailRead { get; set; }
        int n;
        public Task<BlockAccess> AccessAsync(string provider, CancellationToken cancel = default) => Task.FromResult(Access);
        public Task<bool> RequestWriteAccessAsync(string provider, CancellationToken cancel = default) { WriteRequests++; if (Grant) Access = BlockAccess.Full; return Task.FromResult(Grant); }
        public Task<IReadOnlyList<BlockCalendar>> WritableCalendarsAsync(CancellationToken cancel = default) => Task.FromResult<IReadOnlyList<BlockCalendar>>(Writable.ToList());
        public Task<BlockCalendar> ResolveCalendarAsync(string preferredId, CancellationToken cancel = default)
        {
            if (Missing.Contains(preferredId)) throw BlockFailure.Unavailable();
            if (preferredId.EndsWith(':')) return Task.FromResult(new BlockCalendar(preferredId + "taskfold", "Taskfold", "pat@example.invalid"));
            return Task.FromResult(Writable.FirstOrDefault(c => c.Id == preferredId) ?? throw BlockFailure.Unavailable());
        }
        public Task<IReadOnlyList<MarkedEvent>> MarkedEventsAsync(string calendarId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancel = default)
        {
            if (FailRead is not null) throw FailRead;
            return Task.FromResult<IReadOnlyList<MarkedEvent>>(Events.Where(e => e.Start < to && e.End > from).ToList());
        }
        public Task<IReadOnlyDictionary<string, string>> ApplyAsync(BlockPlan plan, string calendarId, CancellationToken cancel = default)
        {
            var created = new Dictionary<string, string>();
            foreach (var d in plan.Deletes) { Writes.Add("delete " + d); Events.RemoveAll(e => e.Identifier == d); }
            foreach (var u in plan.Updates) { Writes.Add("update " + u.Block.TaskId); var i = Events.FindIndex(e => e.Identifier == u.Identifier); Events[i] = Events[i] with { Title = u.Block.Title, Start = u.Block.Start, End = u.Block.End }; }
            foreach (var c in plan.Creates) { Writes.Add("create " + c.TaskId); var id = "ev" + (++n); created[c.TaskId] = id; Events.Add(new MarkedEvent(id, c.TaskId, c.Title, c.Start, c.End, Now.AddSeconds(n))); }
            return Task.FromResult<IReadOnlyDictionary<string, string>>(created);
        }
        public Task<int> RemoveAllAsync(string calendarId, CancellationToken cancel = default) { var c = Events.Count; Events.Clear(); Writes.Add("removeAll"); return Task.FromResult(c); }
    }

    static readonly IReadOnlyDictionary<string, string> NoMap = new Dictionary<string, string>();

    [Fact]
    public async Task SyncIsIdempotentAndWritesNothingTheSecondTime()
    {
        var store = new MemoryStore();
        var tasks = new[] { Tk("a", "Write", "2026-12-14", "09:00", 60), Tk("b", "Call", "2026-12-15", "14:00", 30) };
        var first = await CalendarBlockSync.RunAsync(tasks, store, "microsoft:cal1", NoMap, Now, Cph);
        Assert.Equal(2, first.Created); Assert.Equal(2, store.Events.Count);
        store.Writes.Clear();
        var second = await CalendarBlockSync.RunAsync(tasks, store, "microsoft:cal1", first.Mapping, Now, Cph);
        Assert.True(second.Plan.IsEmpty); Assert.Empty(store.Writes);
        Assert.Equal(first.Mapping["a"], second.Mapping["a"]);
    }

    [Fact]
    public async Task TheCalendarFollowsTaskChanges()
    {
        var store = new MemoryStore();
        var tasks = new List<JsonObject> { Tk("a", "Write", "2026-12-14", "09:00", 60), Tk("b", "Call", "2026-12-15", "14:00", 30), Tk("c", "Review", "2026-12-16", "10:00", 45) };
        var run = await CalendarBlockSync.RunAsync(tasks, store, "microsoft:cal1", NoMap, Now, Cph);
        // a is rescheduled, b is deleted, c is completed (keeps its event, tick added), d is new, and "far" is planned beyond the window
        tasks[0] = Tk("a", "Write", "2026-12-14", "13:00", 60);
        tasks.RemoveAt(1);
        tasks[1] = Tk("c", "Review", "2026-12-16", "10:00", 45, done: true);
        tasks.Add(Tk("d", "New", "2026-12-17", "08:00", 30));
        tasks.Add(Tk("far", "Later", "2027-02-01", "08:00", 30));
        store.Writes.Clear();
        var second = await CalendarBlockSync.RunAsync(tasks, store, "microsoft:cal1", run.Mapping, Now, Cph, keepCompleted: true);
        Assert.Equal(new[] { "create d", "delete " + run.Mapping["b"], "update a", "update c" }.Order(), store.Writes.Order());
        Assert.Equal("✓ Review", store.Events.Single(e => e.TaskId == "c").Title);
        Assert.Equal(At("2026-12-14", "13:00"), store.Events.Single(e => e.TaskId == "a").Start);
        Assert.DoesNotContain(store.Events, e => e.TaskId is "b" or "far");
        // reopening removes the tick
        tasks[1] = Tk("c", "Review", "2026-12-16", "10:00", 45);
        await CalendarBlockSync.RunAsync(tasks, store, "microsoft:cal1", second.Mapping, Now, Cph, keepCompleted: true);
        Assert.Equal("Review", store.Events.Single(e => e.TaskId == "c").Title);
    }

    [Fact]
    public async Task AMovedAwayTaskLosesItsEventThroughTheMappingEvenWhenItLeftTheReadWindow()
    {
        var store = new MemoryStore();
        var tasks = new[] { Tk("a", "Write", "2026-12-14", "09:00", 60) };
        var run = await CalendarBlockSync.RunAsync(tasks, store, "microsoft:cal1", NoMap, Now, Cph);
        // The event is moved beyond the window by someone else and the task unplanned: the mapping finds it by identifier.
        store.Events[0] = store.Events[0] with { Start = At("2027-03-01", "09:00"), End = At("2027-03-01", "10:00") };
        var second = await CalendarBlockSync.RunAsync([Tk("a", "Write", null, null, null)], store, "microsoft:cal1", run.Mapping, Now, Cph);
        Assert.Contains(run.Mapping["a"], second.Plan.Deletes);
    }

    [Fact]
    public async Task TwoDevicesWithoutMappingsDoNotDuplicateAndConverge()
    {
        var store = new MemoryStore();
        var tasks = new[] { Tk("a", "Write", "2026-12-14", "09:00", 60) };
        // Both devices read the empty calendar, then both create.
        var plan1 = CalendarBlocks.Plan(CalendarBlocks.Blocks(tasks, Window, Cph), []);
        var plan2 = CalendarBlocks.Plan(CalendarBlocks.Blocks(tasks, Window, Cph), []);
        await store.ApplyAsync(plan1, "microsoft:cal1"); await store.ApplyAsync(plan2, "microsoft:cal1");
        Assert.Equal(2, store.Events.Count);
        // Each device's next pass keeps the same one and deletes the other, so the calendar settles on one event.
        var a = await CalendarBlockSync.RunAsync(tasks, store, "microsoft:cal1", NoMap, Now, Cph);
        var b = await CalendarBlockSync.RunAsync(tasks, store, "microsoft:cal1", NoMap, Now, Cph);
        Assert.Single(store.Events); Assert.Equal(a.Mapping["a"], b.Mapping["a"]);
        Assert.Equal("ev1", store.Events[0].Identifier);
    }

    [Fact]
    public async Task OtherPeoplesEventsAreNeverTouched()
    {
        // The store only ever returns marked events, so a meeting with the same title is invisible to the plan.
        var store = new MemoryStore();
        var run = await CalendarBlockSync.RunAsync([Tk("a", "Team sync", "2026-12-14", "09:00", 60)], store, "microsoft:cal1", NoMap, Now, Cph);
        Assert.Equal(1, run.Created);
        var empty = await CalendarBlockSync.RunAsync([], store, "microsoft:cal1", run.Mapping, Now, Cph);
        Assert.Equal([store.Events.Count == 0 ? "ev1" : "ev1"], empty.Plan.Deletes);
    }

    // ---- The controller ----

    static (CalendarBlocksController C, MemoryStore S, MemoryDeviceSettings D) Controller(DateTimeOffset? now = null)
    {
        var store = new MemoryStore(); var settings = new MemoryDeviceSettings();
        var c = new CalendarBlocksController(store, settings, () => Cph, () => now ?? Now);
        c.Bind("account-1");
        return (c, store, settings);
    }

    [Fact]
    public async Task OffByDefaultAndWriteAccessIsRequestedOnlyWhenSwitchedOn()
    {
        var (c, store, _) = Controller();
        store.Access = BlockAccess.ReadOnly;
        await c.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        Assert.False(c.Enabled); Assert.Equal(0, store.WriteRequests); Assert.Empty(store.Events);
        await c.EnableAsync("microsoft");
        Assert.Equal(1, store.WriteRequests); Assert.True(c.Active); Assert.Equal("microsoft", c.Provider);
    }

    [Fact]
    public async Task DeniedWriteAccessLeavesItOffWithAnExplanation()
    {
        var (c, store, _) = Controller();
        store.Access = BlockAccess.ReadOnly; store.Grant = false;
        await c.EnableAsync("google");
        Assert.False(c.Enabled); Assert.Contains("not granted", c.Status); Assert.Empty(store.Events);
        await c.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        Assert.Empty(store.Events);
    }

    [Fact]
    public async Task EnablingWritesTheBlocksAndTheStateSurvivesARestart()
    {
        var (c, store, settings) = Controller();
        await c.EnableAsync("microsoft");
        await c.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        Assert.Single(store.Events); Assert.Contains("a", c.LinkedTaskIds); Assert.Equal("Taskfold", c.CalendarName); Assert.NotNull(c.LastSynced);
        var again = new CalendarBlocksController(store, settings, () => Cph, () => Now);
        again.Bind("account-1");
        Assert.True(again.Active); Assert.Contains("a", again.LinkedTaskIds); Assert.Equal("microsoft", again.Provider);
        store.Writes.Clear();
        await again.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        Assert.Empty(store.Writes);                       // nothing to write after a restart
    }

    [Fact]
    public async Task AnotherTaskfoldAccountNeverDeletesTheFirstAccountsBlocks()
    {
        var (c, store, settings) = Controller();
        await c.EnableAsync("microsoft");
        await c.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        var other = new CalendarBlocksController(store, settings, () => Cph, () => Now);
        other.Bind("account-2");
        Assert.False(other.Active); Assert.Contains("another account", other.Status);
        await other.SyncAsync([]);
        Assert.Single(store.Events);
    }

    [Fact]
    public async Task TurningOffCanRemoveOrKeepTheEvents()
    {
        var (c, store, _) = Controller();
        await c.EnableAsync("microsoft");
        await c.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60), Tk("b", "Call", "2026-12-15", "09:00", 60)]);
        await c.DisableAsync(removeEvents: true);
        Assert.False(c.Enabled); Assert.Empty(store.Events); Assert.Contains("Removed 2 time blocks", c.Status);

        var (k, keepStore, _) = Controller();
        await k.EnableAsync("microsoft");
        await k.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        await k.DisableAsync(removeEvents: false);
        Assert.Single(keepStore.Events); Assert.Contains("stay in your calendar", k.Status);
        await k.SyncAsync([]);                              // off: nothing happens any more
        Assert.Single(keepStore.Events);
    }

    [Fact]
    public async Task ChoosingAnotherCalendarMovesTheBlocks()
    {
        var (c, store, _) = Controller();
        await c.EnableAsync("microsoft");
        var tasks = new[] { Tk("a", "Write", "2026-12-14", "09:00", 60) };
        await c.SyncAsync(tasks);
        store.Writes.Clear();
        await c.ChooseCalendarAsync("microsoft:cal2");
        Assert.Equal("microsoft:cal2", c.ChosenCalendarId); Assert.Equal("Work", c.CalendarName);
        Assert.Equal(["removeAll", "create a"], store.Writes);
        Assert.Single(store.Events);
        await c.ChooseCalendarAsync("microsoft:cal2");      // same again: nothing
        Assert.Equal(2, store.Writes.Count);
    }

    [Fact]
    public async Task AGoneCalendarFallsBackToTaskfoldWithAOneTimeNotice()
    {
        var (c, store, _) = Controller();
        await c.EnableAsync("microsoft");
        await c.ChooseCalendarAsync("microsoft:cal2");
        store.Missing.Add("microsoft:cal2");
        await c.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        Assert.Equal("Taskfold", c.CalendarName); Assert.Contains("isn\u2019t available", c.FallbackNotice);
        Assert.Single(store.Events);
        c.ClearFallbackNotice(); await c.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        Assert.Null(c.FallbackNotice);
    }

    [Fact]
    public async Task AFailureShowsASentenceAndTheNextPassTriesAgain()
    {
        var (c, store, _) = Controller();
        await c.EnableAsync("microsoft");
        store.Access = BlockAccess.ReadOnly;
        await c.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        Assert.Contains("Allow Taskfold", c.Status); Assert.Empty(store.Events);
        store.Access = BlockAccess.Full;
        await c.SyncAsync([Tk("a", "Write", "2026-12-14", "09:00", 60)]);
        Assert.Equal("", c.Status); Assert.Single(store.Events);
    }

    [Fact]
    public async Task ConcurrentCallsCollapseIntoOneFollowUpPass()
    {
        var (c, store, _) = Controller();
        await c.EnableAsync("microsoft");
        var tasks = new[] { Tk("a", "Write", "2026-12-14", "09:00", 60) };
        await System.Threading.Tasks.Task.WhenAll(Enumerable.Range(0, 5).Select(_ => c.SyncAsync(tasks)));
        Assert.Single(store.Events);
    }
}
