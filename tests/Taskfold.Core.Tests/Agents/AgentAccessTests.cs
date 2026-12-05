using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Agents;

// Port of the Mac's AgentAccessTests: the connection, the authorisation rules, the guards, the activity log, Undo and attribution.
public class AgentAccessTests
{
    static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
    static readonly AgentSettings On = new() { MainSwitch = true };
    const double Day = 86_400.0;

    static AgentConnection Connection(IEnumerable<AutomationScope>? scopes = null, AgentProjectLimit? limit = null, bool notes = false, bool shared = false, AgentKind kind = AgentKind.ClaudeDesktop)
        => new("7Q4-K2M", "Claude Desktop", kind, scopes ?? [AutomationScope.Read, AutomationScope.Create], limit ?? AgentProjectLimit.All, notes, shared, T0);

    static AgentTaskSnapshot Task(string id, string? project = null, bool shared = false, string? notes = "secret", bool done = false)
        => new(id, "Task " + id, notes, project, shared, "2027-01-15", 2, done);

    static AgentDecision Check(AgentConnection c, AgentTool tool, IReadOnlyList<AgentTarget>? targets = null, int? count = null, AgentSettings? settings = null)
        => AgentAccess.Check(c, tool, targets, count, settings ?? On);

    static AgentActivityEntry Added(string id, DateTimeOffset at, AgentConnection? c = null) => AgentActivityEntry.Added(c ?? Connection(), at, Task(id));

    // ---- Connection ----

    [Fact]
    public void Delete_IsNeverGrantable()
    {
        Assert.DoesNotContain(AutomationScope.Delete, AgentConnection.GrantableScopes);
        var c = Connection([AutomationScope.Read, AutomationScope.Delete]);
        Assert.Equal([AutomationScope.Read], c.Scopes);
        c.Scopes = new HashSet<AutomationScope> { AutomationScope.Read, AutomationScope.Delete, AutomationScope.Update };
        Assert.Equal(new[] { AutomationScope.Read, AutomationScope.Update }.ToHashSet(), c.Scopes.ToHashSet());
        var decoded = AgentConnection.FromJson(JsonNode.Parse("""{"id":"AAA-BBB","displayName":"X","kind":"other","scopes":["tasks:delete","tasks:read"],"projectLimit":{"all":true},"createdAt":"2027-01-01T00:00:00.000Z"}""") as JsonObject)!;
        Assert.Equal([AutomationScope.Read], decoded.Scopes);
        Assert.True(Check(c, AgentTool.ListTasks).IsAllowed);
        foreach (var tool in Enum.GetValues<AgentTool>()) Assert.NotEqual(AutomationScope.Delete, tool.RequiredScope());
    }

    [Fact]
    public void Defaults_AndJsonRoundTrip()
    {
        var c = AgentConnection.New("  ", AgentKind.ClaudeCode, T0);
        Assert.Equal(new[] { AutomationScope.Read, AutomationScope.Create }.ToHashSet(), c.Scopes.ToHashSet());
        Assert.False(c.IncludeNotes); Assert.False(c.IncludeShared); Assert.False(c.Paused);
        Assert.True(c.ProjectLimit.IsAll);
        Assert.Equal("Claude Code", c.DisplayName);
        Assert.Equal("Claude", c.ShortName);
        Assert.Equal("taskfold.agent." + c.Id, c.SecretReference);
        var d = Connection(limit: AgentProjectLimit.Only(["inbox", "work"]), notes: true);
        d.LastUsedAt = T0;
        var back = AgentConnection.FromJson(Rec.ParseObject(d.ToJson().ToJsonString()))!;
        Assert.Equal(d, back);
        Assert.DoesNotContain("secret", d.ToJson().ToJsonString().Replace("secretReference", ""));
        Assert.Equal("Cursor", new AgentConnection("A", "Cursor IDE", AgentKind.Other, createdAt: T0).ShortName);
    }

    [Fact]
    public void PairingCodes()
    {
        for (var i = 0; i < 200; i++)
        {
            var code = AgentConnection.MakePairingCode();
            Assert.Equal(7, code.Length);
            Assert.Equal(code, AgentConnection.NormalizedPairingCode(code));
            Assert.DoesNotContain(code, ch => "01OIL".Contains(ch));
        }
        Assert.Equal("7Q4-K2M", AgentConnection.NormalizedPairingCode(" 7q4k2m "));
        Assert.Equal("7Q4-K2M", AgentConnection.NormalizedPairingCode("7q4-k2m"));
        Assert.Null(AgentConnection.NormalizedPairingCode("7Q4-K2"));
        Assert.Null(AgentConnection.NormalizedPairingCode("7Q4-K20"));
    }

    [Fact]
    public void AutoPause_AfterThirtyDays_AndResume()
    {
        var c = Connection(); c.LastUsedAt = T0;
        Assert.False(c.ShouldAutoPause(T0.AddSeconds(30 * Day - 1)));
        Assert.True(c.ShouldAutoPause(T0.AddSeconds(30 * Day)));
        c.ApplyAutoPause(T0.AddSeconds(31 * Day));
        Assert.True(c.Paused);
        var later = T0.AddSeconds(40 * Day);
        Assert.Equal(AgentDenialKind.Paused, Check(c, AgentTool.ListTasks).Denial!.Value.Kind);
        Assert.Equal("This connection is paused in Taskfold Settings ▸ Agents.", new AgentDenial(AgentDenialKind.Paused).Message);
        c.Resume(later);
        Assert.False(c.Paused); Assert.False(c.ShouldAutoPause(later.AddSeconds(Day)));
        var unused = Connection(); // never used: counts from creation
        Assert.True(unused.ShouldAutoPause(T0.AddSeconds(31 * Day)));
        var used = unused.Copy(); used.MarkUsed(T0.AddSeconds(20 * Day));
        Assert.False(used.ShouldAutoPause(T0.AddSeconds(31 * Day)));
    }

    // ---- Authorisation ----

    [Fact]
    public void ScopeMapping()
    {
        var expected = new Dictionary<AgentTool, AutomationScope>
        {
            [AgentTool.ListTasks] = AutomationScope.Read, [AgentTool.GetTask] = AutomationScope.Read, [AgentTool.ListProjects] = AutomationScope.Read,
            [AgentTool.GetDay] = AutomationScope.Read, [AgentTool.ProposeSchedule] = AutomationScope.Read, [AgentTool.AddTasks] = AutomationScope.Create,
            [AgentTool.UpdateTask] = AutomationScope.Update, [AgentTool.CompleteTask] = AutomationScope.Complete, [AgentTool.ReopenTask] = AutomationScope.Complete,
        };
        Assert.Equal(Enum.GetValues<AgentTool>().ToHashSet(), expected.Keys.ToHashSet());
        foreach (var (tool, scope) in expected) Assert.Equal(scope, tool.RequiredScope());
        Assert.False(AgentTool.ListTasks.IsWrite()); Assert.True(AgentTool.AddTasks.IsWrite());
    }

    [Fact]
    public void ReadAndCreate_RejectComplete_WithScopeError()
    {
        var c = Connection([AutomationScope.Read, AutomationScope.Create]);
        Assert.Equal(AgentDenial.Missing(AutomationScope.Complete), Check(c, AgentTool.CompleteTask, [new AgentTarget(TaskId: "1")]).Denial);
        Assert.Equal(AgentDenial.Missing(AutomationScope.Complete), Check(c, AgentTool.ReopenTask).Denial);
        Assert.Equal(AgentDenial.Missing(AutomationScope.Update), Check(c, AgentTool.UpdateTask).Denial);
        Assert.True(Check(c, AgentTool.ListTasks).IsAllowed);
        Assert.True(Check(c, AgentTool.AddTasks, count: 1).IsAllowed);
        Assert.Equal(AgentDenial.Missing(AutomationScope.Read), Check(Connection([AutomationScope.Create]), AgentTool.GetDay).Denial);
        Assert.True(Check(Connection([AutomationScope.Read, AutomationScope.Complete, AutomationScope.Update]), AgentTool.CompleteTask, [new AgentTarget(TaskId: "1")]).IsAllowed);
        Assert.Equal("This connection isn’t allowed to complete or reopen tasks. Change it in Taskfold Settings ▸ Agents.", AgentDenial.Missing(AutomationScope.Complete).Message);
    }

    [Fact]
    public void MainSwitchOff_DeniesEverything_AndPausedToo()
    {
        var c = Connection([AutomationScope.Read, AutomationScope.Create, AutomationScope.Update, AutomationScope.Complete]);
        foreach (var tool in Enum.GetValues<AgentTool>())
            Assert.Equal(AgentDenialKind.MainSwitchOff, Check(c, tool, count: 1, settings: new AgentSettings { MainSwitch = false }).Denial!.Value.Kind);
        c.Paused = true;
        foreach (var tool in Enum.GetValues<AgentTool>()) Assert.Equal(AgentDenialKind.Paused, Check(c, tool, count: 1).Denial!.Value.Kind);
    }

    [Fact]
    public void ProjectLimit()
    {
        var c = Connection([AutomationScope.Read, AutomationScope.Update], AgentProjectLimit.Only(["inbox", "work"]));
        Assert.True(Check(c, AgentTool.GetTask, [new AgentTarget("work")]).IsAllowed);
        Assert.True(Check(c, AgentTool.GetTask, [new AgentTarget(null)]).IsAllowed);
        Assert.Equal(AgentDenialKind.ProjectOutsideLimit, Check(c, AgentTool.GetTask, [new AgentTarget("writing")]).Denial!.Value.Kind);
        Assert.Equal(AgentDenialKind.ProjectOutsideLimit, Check(c, AgentTool.UpdateTask, [new AgentTarget("work"), new AgentTarget("writing")]).Denial!.Value.Kind);
        Assert.False(AgentProjectLimit.Only([]).Allows(null));
        Assert.True(AgentProjectLimit.All.Allows("anything"));
    }

    [Fact]
    public void SharedProjects_ExcludedUnlessAllowed()
    {
        var shared = new AgentTarget("team", true);
        Assert.Equal(AgentDenialKind.SharedProjectExcluded, Check(Connection(), AgentTool.GetTask, [shared]).Denial!.Value.Kind);
        Assert.True(Check(Connection(shared: true), AgentTool.GetTask, [shared]).IsAllowed);
        // The limit still applies to a shared project that is allowed.
        Assert.Equal(AgentDenialKind.ProjectOutsideLimit, Check(Connection(limit: AgentProjectLimit.Only(["work"]), shared: true), AgentTool.GetTask, [shared]).Denial!.Value.Kind);
    }

    [Fact]
    public void AddTasks_CapOfTwentyFive()
    {
        var c = Connection();
        Assert.True(Check(c, AgentTool.AddTasks, count: 25).IsAllowed);
        Assert.Equal(AgentDenial.TooMany(25), Check(c, AgentTool.AddTasks, count: 26).Denial);
        Assert.Equal(AgentDenialKind.NothingToAdd, Check(c, AgentTool.AddTasks, count: 0).Denial!.Value.Kind);
        Assert.Equal("Add at most 25 tasks per call.", AgentDenial.TooMany(25).Message);
        Assert.Equal(AgentDenialKind.ProjectOutsideLimit, Check(Connection(limit: AgentProjectLimit.Only(["work"])), AgentTool.AddTasks, [new AgentTarget("writing")], 3).Denial!.Value.Kind);
    }

    [Fact]
    public void Redaction_FiltersProjects_Shared_AndNotes()
    {
        var tasks = new[] { Task("a", "work"), Task("b", "writing"), Task("c", "work", shared: true), Task("d", null) };
        var c = Connection(limit: AgentProjectLimit.Only(["work", "inbox"]));
        var output = AgentAccess.Redact(tasks, c);
        Assert.Equal(["a", "d"], output.Select(t => t.Id));
        Assert.All(output, t => Assert.Null(t.Notes));
        Assert.Equal("secret", AgentAccess.Redact(tasks, Connection(limit: AgentProjectLimit.Only(["work", "inbox"]), notes: true)).First().Notes);
        Assert.Equal(["a", "c", "d"], AgentAccess.Redact(tasks, Connection(limit: AgentProjectLimit.Only(["work", "inbox"]), shared: true)).Select(t => t.Id));
        Assert.Null(AgentAccess.Redact(Task("x", "writing"), c));
        Assert.Equal("secret", tasks[0].Notes); // the input is untouched
        var projects = new[] { new AgentProjectInfo("work", "Work"), new AgentProjectInfo("writing", "Writing"), new AgentProjectInfo("team", "Team", true) };
        Assert.Equal(["work"], AgentAccess.VisibleProjects(projects, Connection(limit: AgentProjectLimit.Only(["work", "team"]))).Select(p => p.Id));
        Assert.Equal(["work", "writing", "team"], AgentAccess.VisibleProjects(projects, Connection(shared: true)).Select(p => p.Id));
    }

    // ---- Guards ----

    [Fact]
    public void BulkThreshold()
    {
        Assert.False(AgentGuards.BulkGate(10).NeedsConfirmation);
        Assert.Equal(new AgentGate(true, 11), AgentGuards.BulkGate(11));
        Assert.Equal(new AgentGate(true, 14), AgentGuards.BulkGate(14));
        Assert.False(AgentGuards.BulkGate(14, 20).NeedsConfirmation);
        Assert.Equal(new AgentGate(true, 3), AgentGuards.BulkGate(3, 2));
        Assert.False(AgentGuards.BulkGate(1, 0).NeedsConfirmation);
        Assert.Equal(10, new AgentSettings().BulkThreshold);
    }

    [Fact]
    public void RateLimit_BurstAndEdges()
    {
        var limiter = new AgentRateLimiter();
        for (var i = 0; i < 60; i++) Assert.True(limiter.Consume(1, T0).Allowed);
        Assert.Equal(AgentRateLimiter.Result.Limited(1), limiter.Consume(1, T0));
        Assert.Equal(AgentRateLimiter.Result.Limited(1), limiter.Consume(1, T0.AddSeconds(0.5)));
        Assert.True(limiter.Consume(1, T0.AddSeconds(1)).Allowed);
        Assert.Equal(AgentRateLimiter.Result.Limited(1), limiter.Consume(1, T0.AddSeconds(1)));
        // A full minute later the bucket is full again, and never over capacity.
        Assert.True(limiter.Consume(60, T0.AddSeconds(1000)).Allowed);
        Assert.Equal(AgentRateLimiter.Result.Limited(1), limiter.Consume(1, T0.AddSeconds(1000)));
    }

    [Fact]
    public void RateLimit_MultiAndClockEdges()
    {
        var limiter = new AgentRateLimiter();
        Assert.True(limiter.Consume(25, T0).Allowed);
        Assert.True(limiter.Consume(25, T0).Allowed);
        Assert.Equal(AgentRateLimiter.Result.Limited(15), limiter.Consume(25, T0)); // all or nothing: 10 left, needs 15 more
        Assert.True(limiter.Consume(10, T0).Allowed);
        Assert.Equal(AgentRateLimiter.Result.Limited(double.PositiveInfinity), limiter.Consume(61, T0));
        // Clock moving backwards neither refills nor crashes.
        Assert.Equal(AgentRateLimiter.Result.Limited(1), limiter.Consume(1, T0.AddSeconds(-30)));
        Assert.True(limiter.Consume(1, T0.AddSeconds(1)).Allowed);
    }

    [Fact]
    public void RateLimits_AreIndependentPerConnection()
    {
        var limits = new AgentRateLimits();
        Assert.True(limits.Consume(60, "AAA-AAA", T0).Allowed);
        Assert.Equal(AgentRateLimiter.Result.Limited(1), limits.Consume(1, "AAA-AAA", T0));
        Assert.True(limits.Consume(1, "BBB-BBB", T0).Allowed);
    }

    // ---- Activity log ----

    [Fact]
    public void ReadSummary()
    {
        Assert.Equal("Read 42 tasks in Today, Work and Writing", AgentActivityLog.ReadSummary(42, ["Today", "Work", "Writing"]));
        Assert.Equal("Read 1 task in Inbox", AgentActivityLog.ReadSummary(1, ["Inbox"]));
        Assert.Equal("Read 5 tasks in Today and Work", AgentActivityLog.ReadSummary(5, ["Today", "Work"]));
        Assert.Equal("Read 0 tasks", AgentActivityLog.ReadSummary(0, []));
        Assert.Equal("Read 42 tasks in Today", AgentActivityEntry.Read(Connection(), T0, 42, ["Today"]).Summary);
    }

    [Fact]
    public void SessionGrouping_GapUnderTwoMinutes()
    {
        var a = Connection();
        var b = new AgentConnection("BBB-BBB", "Other", AgentKind.Other, createdAt: T0);
        var log = new AgentActivityLog();
        foreach (var s in new[] { 0.0, 60, 119, 238, 239 }) log.Append(Added("t" + (int)s, T0.AddSeconds(s), a)); // chain: gaps 60, 59, 119, 1
        log.Append(Added("x", T0.AddSeconds(240), a));
        log.Append(Added("y", T0.AddSeconds(500), a));                                                              // gap 260: new session
        log.Append(Added("o", T0.AddSeconds(10), b));
        log.Append(Added("p", T0.AddSeconds(130), b));                                                              // gap exactly 120: new session
        var sessions = log.Sessions();
        Assert.Equal(4, sessions.Count);
        Assert.Equal([1, 6], sessions.Where(s => s.ConnectionId == a.Id).Select(s => s.Entries.Count).OrderBy(x => x));
        Assert.Equal([1, 1], sessions.Where(s => s.ConnectionId == b.Id).Select(s => s.Entries.Count));
        Assert.Equal("y", sessions[0].Entries[0].TaskId); // newest first
        var big = sessions.First(s => s.Entries.Count == 6);
        Assert.Equal(T0, big.Start); Assert.Equal(T0.AddSeconds(240), big.End); Assert.Equal(6, big.ChangeCount);
    }

    [Fact]
    public void Session_SeparatesReadsFromChanges_AndOutOfOrderInput()
    {
        var log = new AgentActivityLog();
        log.Append(AgentActivityEntry.Added(Connection(), T0.AddSeconds(30), Task("n")));
        log.Append(AgentActivityEntry.Read(Connection(), T0, 42, ["Today", "Work", "Writing"]));
        var s = log.Sessions();
        Assert.Single(s);
        Assert.Equal([AgentActivityKind.Read, AgentActivityKind.Added], s[0].Entries.Select(e => e.Kind));
        Assert.Equal(1, s[0].ChangeCount);
        Assert.Equal(["Read 42 tasks in Today, Work and Writing"], s[0].ReadSummaries);
        Assert.Equal("Claude", s[0].ConnectionName);
        Assert.Empty(new AgentActivityLog().Sessions());
    }

    [Fact]
    public void RetentionPruning()
    {
        var now = T0.AddSeconds(100 * Day);
        var log = new AgentActivityLog();
        log.Append(Added("old", now.AddSeconds(-30 * Day - 1)));
        log.Append(Added("edge", now.AddSeconds(-30 * Day)));
        log.Append(Added("new", now.AddSeconds(-1 * Day)));
        Assert.Equal(["edge", "new"], log.Pruned(now).Entries.Select(e => e.TaskId));
        Assert.Equal(["new"], log.Pruned(now, 7).Entries.Select(e => e.TaskId));
        Assert.Equal(3, log.Entries.Count); // pure
    }

    [Fact]
    public void LogJsonRoundTrip()
    {
        var log = new AgentActivityLog();
        log.Append(Added("a", T0));
        log.Append(AgentActivityEntry.Read(Connection(), T0, 3, ["Work"]));
        var back = AgentActivityLog.FromJson(Rec.ParseArray(log.ToJson().ToJsonString()));
        Assert.Equal(log.Entries, back.Entries);
    }

    // ---- Undo ----

    [Fact]
    public void ChangedEntry_RecordsOnlyDifferingFields()
    {
        var before = Task("1"); var after = before with { Title = "New", Priority = 1 };
        var entry = AgentActivityEntry.Changed(Connection(), T0, before, after);
        Assert.Equal(new[] { "priority", "title" }, entry.After.Keys.OrderBy(k => k));
        Assert.Equal(new Dictionary<string, string> { ["title"] = "Task 1", ["priority"] = "2" }, entry.Before.ToDictionary(p => p.Key, p => p.Value));
        Assert.Equal("New", entry.TaskTitle);
    }

    [Fact]
    public void UndoInverses()
    {
        var c = Connection([AutomationScope.Read, AutomationScope.Create, AutomationScope.Update, AutomationScope.Complete]);
        var original = Task("1");
        var edited = original with { Title = "Edited", DueDay = null };
        // add: delete the created task (the only delete agents can cause)
        Assert.Equal(new AgentUndoAction.DeleteCreatedTask("1"), AgentUndo.Plan(AgentActivityEntry.Added(c, T0, original), original).Action);
        // change: restore before-values
        var changed = AgentActivityEntry.Changed(c, T0, original, edited);
        var plan = AgentUndo.Plan(changed, edited);
        Assert.True(plan.IsAvailable);
        var restore = Assert.IsType<AgentUndoAction.RestoreFields>(plan.Action);
        Assert.Equal("1", restore.TaskId);
        Assert.Equal(new Dictionary<string, string> { ["title"] = "Task 1", ["due"] = "2027-01-15" }, restore.Values.ToDictionary(p => p.Key, p => p.Value));
        // complete <-> reopen
        var done = original with { IsDone = true };
        Assert.Equal(new AgentUndoAction.Reopen("1"), AgentUndo.Plan(AgentActivityEntry.Completed(c, T0, original), done).Action);
        Assert.Equal(new AgentUndoAction.Complete("1"), AgentUndo.Plan(AgentActivityEntry.Reopened(c, T0, done), original).Action);
    }

    [Fact]
    public void ChangedSince_DisablesUndo()
    {
        var c = Connection();
        var original = Task("1");
        var edited = original with { Title = "Edited" };
        var changed = AgentActivityEntry.Changed(c, T0, original, edited);
        var later = edited with { Title = "Someone else" };
        Assert.Equal(AgentUndoState.ChangedSince, AgentUndo.Plan(changed, later).State);
        Assert.True(AgentUndo.ChangedSince(changed, later));
        // a field the agent didn't touch changing later does not block the undo
        var otherField = edited with { Priority = 4 };
        var plan = AgentUndo.Plan(changed, otherField);
        Assert.True(plan.IsAvailable);
        Assert.Equal(new Dictionary<string, string> { ["title"] = "Task 1" }, ((AgentUndoAction.RestoreFields)plan.Action!).Values.ToDictionary(p => p.Key, p => p.Value));
        // completed by the agent, then reopened by the user
        Assert.Equal(AgentUndoState.ChangedSince, AgentUndo.Plan(AgentActivityEntry.Completed(c, T0, original), original).State);
        // added, then edited later
        Assert.Equal(AgentUndoState.ChangedSince, AgentUndo.Plan(AgentActivityEntry.Added(c, T0, original), edited).State);
    }

    [Fact]
    public void UndoUnavailableStates()
    {
        var c = Connection(); var original = Task("1");
        Assert.Equal(AgentUndoState.TaskGone, AgentUndo.Plan(AgentActivityEntry.Added(c, T0, original), null).State);
        Assert.Equal(AgentUndoState.NotUndoable, AgentUndo.Plan(AgentActivityEntry.Read(c, T0, 1, []), original).State);
        var undone = AgentActivityEntry.Added(c, T0, original); undone.UndoneAt = T0;
        Assert.Equal(AgentUndoState.AlreadyUndone, AgentUndo.Plan(undone, original).State);
    }

    [Fact]
    public void UndoAll_SkipsChangedSince_AndUnwindsNewestFirst()
    {
        var c = Connection([AutomationScope.Read, AutomationScope.Create, AutomationScope.Update, AutomationScope.Complete]);
        var a = Task("a"); var b = Task("b"); var n = Task("n");
        var edited = a with { Title = "A2" };
        var log = new AgentActivityLog();
        log.Append(AgentActivityEntry.Added(c, T0, n));
        log.Append(AgentActivityEntry.Changed(c, T0.AddSeconds(10), a, edited));
        log.Append(AgentActivityEntry.Completed(c, T0.AddSeconds(20), b));
        log.Append(AgentActivityEntry.Read(c, T0.AddSeconds(25), 3, []));
        var session = log.Sessions()[0];
        var bDone = b with { IsDone = true };
        var nTouched = n with { Title = "Edited by me" };
        var plans = AgentUndo.PlanAll(session, new Dictionary<string, AgentTaskSnapshot> { ["a"] = edited, ["b"] = bDone, ["n"] = nTouched });
        Assert.Equal([AgentActivityKind.Completed, AgentActivityKind.Changed, AgentActivityKind.Added], plans.Select(p => p.Entry.Kind));
        Assert.Equal(new AgentUndoAction.Reopen("b"), plans[0].Plan.Action);
        Assert.Equal(new Dictionary<string, string> { ["title"] = "Task a" }, ((AgentUndoAction.RestoreFields)plans[1].Plan.Action!).Values.ToDictionary(p => p.Key, p => p.Value));
        Assert.Equal(AgentUndoState.ChangedSince, plans[2].Plan.State);
    }

    // ---- Attribution ----

    [Fact]
    public void Attribution_WindowTwentyFourHours()
    {
        const double hour = 3_600.0;
        var log = new AgentActivityLog();
        log.Append(AgentActivityEntry.Added(Connection(), T0, Task("fresh")));
        log.Append(AgentActivityEntry.Added(Connection(), T0.AddSeconds(-2 * hour), Task("edge")));
        log.Append(AgentActivityEntry.Added(Connection(), T0.AddSeconds(-30 * hour), Task("stale")));
        log.Append(AgentActivityEntry.Read(Connection(), T0, 1, []));
        var map = log.Attributions(T0.AddSeconds(22 * hour));
        Assert.Equal(["edge", "fresh"], map.Keys.OrderBy(k => k)); // edge is exactly 24 h old: still shown
        Assert.Equal("Claude", map["fresh"].ShortName);
        Assert.Equal(AgentActivityKind.Added, map["fresh"].Kind);
        Assert.Empty(log.Attributions(T0.AddSeconds(24 * hour + 1))); // both past 24 h
        Assert.Equal(["edge", "fresh"], log.Attributions(T0.AddSeconds(25 * hour), 48).Keys.OrderBy(k => k));
        Assert.Contains("fresh", log.Attributions(T0, 0).Keys);
        Assert.DoesNotContain("fresh", log.Attributions(T0.AddSeconds(1), 0).Keys);
    }

    [Fact]
    public void Attribution_UsesLatestWrite_AndSkipsUndone()
    {
        var c = Connection([AutomationScope.Read, AutomationScope.Create, AutomationScope.Update, AutomationScope.Complete]);
        var a = Task("a"); var edited = a with { Title = "A2" };
        var log = new AgentActivityLog();
        log.Append(AgentActivityEntry.Added(c, T0, a));
        log.Append(AgentActivityEntry.Changed(c, T0.AddSeconds(60), a, edited));
        Assert.Equal(AgentActivityKind.Changed, log.Attributions(T0.AddSeconds(120))["a"].Kind);
        log.Entries[1].UndoneAt = T0.AddSeconds(90);
        Assert.Equal(AgentActivityKind.Added, log.Attributions(T0.AddSeconds(120))["a"].Kind);
        Assert.Equal(T0, log.AddedBy("a")!.Time);
        Assert.Null(log.AddedBy("zzz"));
    }
}
