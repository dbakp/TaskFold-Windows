using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class SyncEngineTests
{
    const string Boundary = "/rest/v1/rpc/taskfold_workspace_boundary";
    const string PatchRpc = "/rest/v1/rpc/taskfold_patch_task";

    static string WorkspaceFile(Fx fx) => Path.Combine(fx.Dir, "workspace-" + Fx.Account + ".json");

    static Mutation NewTask(string title, string? project = null)
    {
        var row = MutationCapture.NewTask(Fx.Account, project);
        row["title"] = title;
        return MutationCapture.ForSave("tasks", row, null)!;
    }

    /// <summary>Makes the fake server accept task inserts (it stores them, as the real one would) and echo the row.</summary>
    static void AcceptInserts(Fx fx, string table = "tasks")
        => fx.Http.On(r => r.Is("POST", $"/rest/v1/{table}?on_conflict="), (r, _) =>
        {
            var row = r.Json;
            lock (fx.Remote) { fx.Remote.TryAdd(table, []); fx.Remote[table].RemoveAll(x => x.Id() == row.Id()); fx.Remote[table].Add(row); }
            return Task.FromResult(FakeHandler.Response(201, "[" + row.ToJsonString() + "]"));
        });

    // ------------------------------------------------------------------ commit and durability

    [Fact]
    public async Task ACommitIsOnDiskBeforeItReturns()
    {
        await using var fx = new Fx();
        var engine = fx.NewEngine(Fx.Quiet());
        var changed = 0;
        engine.Changed += () => changed++;
        var write = NewTask("Buy milk");

        Assert.True(await engine.CommitAsync(write));

        Assert.Equal(1, engine.PendingCount);
        Assert.Equal("Buy milk", engine.Snapshot.Find("tasks", write.RecordId)!.Str("title"));
        var file = Rec.ParseObject(File.ReadAllText(WorkspaceFile(fx)));
        Assert.Equal(Fx.Account, file.Str("account"));
        Assert.Equal(write.Id, Snapshot.FromJson(file).Pending.Single().Id);
        Assert.Equal(1, changed);
        Assert.Empty(fx.Http.Requests); // quiet engine: nothing was sent
    }

    [Fact]
    public async Task WritesAreAtomicAndLeaveNoTemporaryFiles()
    {
        await using var fx = new Fx();
        var engine = fx.NewEngine(Fx.Quiet());
        for (var i = 0; i < 6; i++) await engine.CommitAsync(NewTask("Task " + i));
        Assert.Equal([WorkspaceFile(fx)], Directory.GetFiles(fx.Dir));
    }

    [Fact]
    public async Task TheQueueSurvivesARestartAndIsSentAfterwards()
    {
        await using var fx = new Fx();
        var before = fx.NewEngine(Fx.Quiet());
        var write = NewTask("Written offline");
        await before.CommitAsync(write);
        await before.DisposeAsync();

        // "Restart": a new engine over the same directory.
        var after = fx.NewEngine(Fx.Quiet());
        Assert.Equal(0, after.PendingCount);
        await after.InitializeAsync();
        Assert.Equal(1, after.PendingCount);
        Assert.Equal("Written offline", after.Snapshot.Find("tasks", write.RecordId)!.Str("title"));

        fx.ServeReads(); AcceptInserts(fx);
        var state = await after.SyncNowAsync();

        Assert.Equal(SyncStatus.Idle, state.Status);
        Assert.Equal(0, after.PendingCount);
        var sent = fx.Http.Matching("POST", "/rest/v1/tasks?on_conflict=id").Single();
        Assert.Equal(write.RecordId, sent.Json.Id());
        Assert.Equal(write.Id.ToLowerInvariant(), sent.Json.Str("task_generation"));
    }

    [Fact]
    public async Task APendingEditSurvivesARestartWithItsBaseline()
    {
        await using var fx = new Fx();
        fx.Remote["tasks"] = [Fx.TaskRow("t1", "Old")];
        fx.ServeReads();
        var first = fx.NewEngine(Fx.Quiet());
        await first.SyncNowAsync();
        await first.CommitAsync(MutationCapture.ForPatch("tasks", first.Snapshot.Find("tasks", "t1")!, new JsonObject { ["title"] = "Edited offline" }));
        await first.DisposeAsync();

        var second = fx.NewEngine(Fx.Quiet());
        await second.InitializeAsync();

        var pending = second.Snapshot.Pending.Single();
        Assert.Equal("Old", pending.Baseline!.Str("title"));
        Assert.Equal("Edited offline", second.Snapshot.Find("tasks", "t1")!.Str("title"));
    }

    [Fact]
    public async Task ACorruptFileIsSetAsideNeverDeleted()
    {
        await using var fx = new Fx();
        File.WriteAllText(WorkspaceFile(fx), "{ this is not json");
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.InitializeAsync();
        Assert.Equal(0, engine.PendingCount);
        Assert.False(File.Exists(WorkspaceFile(fx)));
        var aside = Assert.Single(Directory.GetFiles(fx.Dir, "*.corrupt-*"));
        Assert.Equal("{ this is not json", File.ReadAllText(aside));
    }

    [Fact]
    public async Task AnotherAccountsFileIsNeverLoaded()
    {
        await using var fx = new Fx();
        var foreign = new Snapshot(); foreign.Tables["tasks"] = [Fx.TaskRow("theirs")];
        var json = foreign.ToJson(); json["account"] = "99999999-0000-4000-8000-000000000000";
        File.WriteAllText(WorkspaceFile(fx), json.ToJsonString());
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.InitializeAsync();
        Assert.Empty(engine.Snapshot.RowsOf("tasks"));
    }

    [Fact]
    public async Task EachAccountHasItsOwnFile()
    {
        await using var fx = new Fx();
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.CommitAsync(NewTask("x"));
        Assert.EndsWith("workspace-" + Fx.Account + ".json", Directory.GetFiles(fx.Dir).Single());
    }

    [Fact]
    public async Task ACommitRecordedAgainstAnEarlierTaskIncarnationIsRefusedAndChangesNothing()
    {
        await using var fx = new Fx();
        fx.Remote["tasks"] = [Fx.TaskRow("t1", "Current", generation: "g-new")];
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.SyncNowAsync();
        var stale = MutationCapture.ForPatch("tasks", Fx.TaskRow("t1", "Old", generation: "g-old"), new JsonObject { ["title"] = "Stale" });

        Assert.False(await engine.CommitAsync(stale));

        Assert.Equal(0, engine.PendingCount);
        Assert.Equal("Current", engine.Snapshot.Find("tasks", "t1")!.Str("title"));
    }

    [Fact]
    public async Task SeveralMutationsInOneCommitAreQueuedTogetherInOrder()
    {
        await using var fx = new Fx();
        var engine = fx.NewEngine(Fx.Quiet());
        var a = NewTask("A"); var b = NewTask("B");
        Assert.True(await engine.CommitAsync([a, b]));
        Assert.Equal([a.Id, b.Id], engine.Snapshot.Pending.Select(m => m.Id).ToArray());
    }

    // ------------------------------------------------------------------ the sync run

    [Fact]
    public async Task ASyncPushesTheQueueFirstThenReadsAndBracketsTheReadWithTheBoundary()
    {
        await using var fx = new Fx();
        fx.ServeReads(); AcceptInserts(fx);
        var engine = fx.NewEngine(Fx.Quiet());
        var write = NewTask("Pushed");
        await engine.CommitAsync(write);

        var state = await engine.SyncNowAsync();

        Assert.Equal(SyncStatus.Idle, state.Status);
        Assert.NotNull(state.LastSynced);
        var calls = fx.Http.Requests.Select(r => r.Method.Method + " " + r.Path.Split('?')[0]).ToList();
        Assert.Equal("POST " + Boundary, calls[0]);
        Assert.Equal("POST /rest/v1/tasks", calls[1]);
        Assert.Equal("POST " + Boundary, calls[^1]);
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal("Pushed", engine.Snapshot.Find("tasks", write.RecordId)!.Str("title"));
        Assert.NotNull(engine.Boundary);
    }

    [Fact]
    public async Task TheReadReplacesLocalRowsAndPersistsThem()
    {
        await using var fx = new Fx();
        fx.Remote["tasks"] = [Fx.TaskRow("t1", "From server"), Fx.TaskRow("t2")];
        fx.Remote["projects"] = [Fx.Project("p1")];
        fx.BoundaryProjects.Add(("p1", null));
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());

        await engine.SyncNowAsync();

        Assert.Equal(2, engine.Snapshot.Tables["tasks"].Count);
        Assert.Equal("From server", engine.Snapshot.Find("tasks", "t1")!.Str("title"));
        var persisted = Snapshot.FromJson(Rec.ParseObject(File.ReadAllText(WorkspaceFile(fx))));
        Assert.Equal(2, persisted.Tables["tasks"].Count);
        Assert.NotNull(Rec.ParseObject(File.ReadAllText(WorkspaceFile(fx))).Str("lastSynced"));
    }

    [Fact]
    public async Task QueuedWritesAreSentFirstInFirstOut()
    {
        await using var fx = new Fx();
        fx.ServeReads(); AcceptInserts(fx);
        var engine = fx.NewEngine(Fx.Quiet());
        var ids = new List<string>();
        for (var i = 0; i < 4; i++) { var m = NewTask("T" + i); ids.Add(m.RecordId); await engine.CommitAsync(m); }

        await engine.SyncNowAsync();

        Assert.Equal(ids, fx.Http.Matching("POST", "/rest/v1/tasks?on_conflict=").Select(r => r.Json.Id()).ToList());
    }

    [Fact]
    public async Task AWriteTheServerCannotSendStopsTheQueueAndKeepsTheRest()
    {
        await using var fx = new Fx();
        fx.ServeReads();
        var calls = 0;
        fx.Http.ReplyWith("POST", "/rest/v1/tasks?on_conflict=", _ => { calls++; return (503, "{}"); });
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.CommitAsync([NewTask("A"), NewTask("B"), NewTask("C")]);

        var state = await engine.SyncNowAsync();

        Assert.Equal(SyncStatus.Error, state.Status);
        Assert.Equal(1, calls);                 // B and C were not attempted behind A
        Assert.Equal(3, engine.PendingCount);   // nothing was lost
        Assert.Equal(0, fx.Http.Requests.Count(r => r.Method == HttpMethod.Get)); // and no read overwrote local state
    }

    [Fact]
    public async Task AnAcknowledgedWriteStaysAcknowledgedWhenTheReadThatFollowsFails()
    {
        await using var fx = new Fx();
        AcceptInserts(fx);
        fx.Http.Reply("POST", Boundary, 200, fx.BoundaryJson());
        fx.Http.Reply("GET", "/rest/v1/", 500, "{}");
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.CommitAsync(NewTask("Saved"));

        var state = await engine.SyncNowAsync();

        Assert.Equal(SyncStatus.Error, state.Status);
        Assert.Equal(0, engine.PendingCount);
        await engine.DisposeAsync();
        var restarted = fx.NewEngine(Fx.Quiet());
        await restarted.InitializeAsync();
        Assert.Equal(0, restarted.PendingCount); // the acknowledgement was durable: it is never sent twice
    }

    [Fact]
    public async Task WithoutASessionSyncAsksForSignInAndSendsNothing()
    {
        await using var fx = new Fx(signedIn: false);
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.CommitAsync(NewTask("Offline"));
        var state = await engine.SyncNowAsync();
        Assert.Equal(SyncStatus.NeedsSignIn, state.Status);
        Assert.Equal(1, state.PendingCount);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ARejectedSessionNeedsSignInAndDoesNotRetryOnItsOwn()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 401, "{}");
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=refresh_token", 400, """{"error_code":"refresh_token_not_found"}""");
        var engine = fx.NewEngine(Fx.Quiet());
        var state = await engine.SyncNowAsync();
        Assert.Equal(SyncStatus.NeedsSignIn, state.Status);
        Assert.Equal(0, fx.Time.PendingTimers);
    }

    [Fact]
    public async Task SigningOutDuringASyncDiscardsItsResult()
    {
        await using var fx = new Fx();
        fx.Remote["tasks"] = [Fx.TaskRow("t1")];
        fx.Http.Reply("POST", Boundary, 200, fx.BoundaryJson());
        var gate = fx.Http.Hold("GET", "/rest/v1/projects");
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());

        var run = engine.SyncNowAsync();
        await Wait.Until(() => fx.Http.Count("GET", "/rest/v1/projects") == 1, "the first table read");
        await fx.Backend.ClearSessionAsync();
        gate.SetResult((200, "[]"));
        var state = await run;

        Assert.Equal(SyncStatus.NeedsSignIn, state.Status);
        Assert.Empty(engine.Snapshot.RowsOf("tasks"));
    }

    // ------------------------------------------------------------------ failures and retry

    [Fact]
    public async Task OfflineKeepsTheQueueAndRetriesWithBackoff()
    {
        await using var fx = new Fx();
        fx.Http.Fail("POST", Boundary, new HttpRequestException("offline"));
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.CommitAsync(NewTask("Queued"));

        var state = await engine.SyncNowAsync();

        Assert.Equal(SyncStatus.Offline, state.Status);
        Assert.Contains("offline", state.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, state.PendingCount);
        Assert.Equal([TimeSpan.FromSeconds(1)], fx.Time.PendingDelays);
        Assert.Equal(1, engine.RetryAttempts);
    }

    [Fact]
    public async Task TheRetryDelayDoublesWithEachFailureAndResetsOnSuccess()
    {
        await using var fx = new Fx();
        fx.Http.Fail("POST", Boundary, new HttpRequestException("offline"));
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.SyncNowAsync();
        Assert.Equal([TimeSpan.FromSeconds(1)], fx.Time.PendingDelays);

        fx.Time.Advance(TimeSpan.FromSeconds(1));
        await Wait.Until(() => engine.RetryAttempts == 2 && fx.Time.PendingDelays.Contains(TimeSpan.FromSeconds(2)), "the second failure");

        fx.Time.Advance(TimeSpan.FromSeconds(2));
        await Wait.Until(() => engine.RetryAttempts == 3 && fx.Time.PendingDelays.Contains(TimeSpan.FromSeconds(4)), "the third failure");

        // The network is back.
        fx.Http.Clear(); fx.ServeReads();
        fx.Time.Advance(TimeSpan.FromSeconds(4));
        await Wait.Until(() => engine.State.Status == SyncStatus.Idle, "recovery");
        await engine.WaitForIdleAsync();
        Assert.Equal(0, engine.RetryAttempts);
        Assert.Equal(0, fx.Time.PendingTimers);
    }

    [Fact]
    public async Task RetryJitterIsBetweenThreeQuartersAndTheFullDelay()
    {
        await using var fx = new Fx();
        fx.Http.Fail("POST", Boundary, new HttpRequestException("offline"));
        var options = Fx.Quiet(); options.Jitter = () => 0.999999;
        var engine = fx.NewEngine(options);
        await engine.SyncNowAsync();
        var delay = Assert.Single(fx.Time.PendingDelays);
        Assert.InRange(delay.TotalSeconds, 0.75, 0.76);
    }

    [Fact]
    public async Task AServerErrorIsAnErrorStateWithARetryNotAnOfflineOne()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 503, "{}");
        var engine = fx.NewEngine(Fx.Quiet());
        var state = await engine.SyncNowAsync();
        Assert.Equal(SyncStatus.Error, state.Status);
        Assert.Equal(1, fx.Time.PendingTimers);
    }

    [Fact]
    public async Task AWriteThatCannotBeConfirmedStaysQueuedAndSaysSo()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 200, fx.BoundaryJson());
        fx.Http.Reply("POST", "/rest/v1/tasks?on_conflict=", 201, "[]");
        fx.Http.Reply("GET", "/rest/v1/tasks?id=eq.", 200, "[]");
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.CommitAsync(NewTask("Unconfirmed"));
        var state = await engine.SyncNowAsync();
        Assert.Equal(SyncStatus.Error, state.Status);
        Assert.Contains("couldn't be confirmed", state.Message);
        Assert.Equal(1, engine.PendingCount);
    }

    [Fact]
    public async Task ALegacyServerIsSyncedWithoutABoundary()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 404, """{"code":"PGRST202","message":"missing"}""");
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_teams", 404, """{"code":"PGRST202","message":"missing"}""");
        fx.Http.On(r => r.Method == HttpMethod.Get, (_, _) => Task.FromResult(FakeHandler.Response(200, "[]")));
        var engine = fx.NewEngine(Fx.Quiet());
        var state = await engine.SyncNowAsync();
        Assert.Equal(SyncStatus.Idle, state.Status);
        Assert.Null(engine.Boundary);
    }

    [Fact]
    public async Task ALegacyServerIsRefusedWhenTheOptionIsOff()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 404, """{"code":"PGRST202","message":"missing"}""");
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_teams", 404, """{"code":"PGRST202","message":"missing"}""");
        var options = Fx.Quiet(); options.AllowLegacyWorkspace = false;
        var state = await fx.NewEngine(options).SyncNowAsync();
        Assert.Equal(SyncStatus.Error, state.Status);
        Assert.Equal(0, fx.Http.Requests.Count(r => r.Method == HttpMethod.Get));
    }

    // ------------------------------------------------------------------ coalescing and state

    [Fact]
    public async Task RequestsDuringARunAreCoalescedIntoExactlyOneFollowUp()
    {
        await using var fx = new Fx();
        var gate = fx.Http.Hold("POST", Boundary);
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());

        var first = engine.SyncNowAsync();
        await Wait.Until(() => fx.Http.Count("POST", Boundary) == 1, "the first run to start");
        var second = engine.SyncNowAsync();
        var third = engine.SyncNowAsync();
        var fourth = engine.SyncNowAsync();
        gate.SetResult((200, fx.BoundaryJson()));
        await Task.WhenAll(first, second, third, fourth);

        // A run asks for the boundary twice (before and after its reads). Two runs, not four and not one.
        Assert.Equal(4, fx.Http.Count("POST", Boundary));
        Assert.Equal(2 * (Backend.WorkspaceTables.Count + Backend.OptionalWorkspaceTables.Count), fx.Http.Requests.Count(r => r.Method == HttpMethod.Get));
    }

    [Fact]
    public async Task SyncsNeverOverlap()
    {
        await using var fx = new Fx();
        var inFlight = 0; var peak = 0;
        fx.Http.On(r => r.Is("POST", Boundary), async (_, _) =>
        {
            var n = Interlocked.Increment(ref inFlight);
            lock (fx) peak = Math.Max(peak, n);
            await Task.Delay(15);
            Interlocked.Decrement(ref inFlight);
            return FakeHandler.Response(200, fx.BoundaryJson());
        });
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => engine.SyncNowAsync()));
        Assert.Equal(1, peak);
    }

    [Fact]
    public async Task ARequestAfterTheRunFinishedStartsANewRun()
    {
        await using var fx = new Fx();
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.SyncNowAsync();
        var after1 = fx.Http.Count("POST", Boundary);
        await engine.SyncNowAsync();
        Assert.Equal(after1 * 2, fx.Http.Count("POST", Boundary));
    }

    [Fact]
    public async Task WaitForIdleCompletesWhenNothingIsRunning()
    {
        await using var fx = new Fx();
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.WaitForIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AQuickSyncNeverFlashesTheSyncingState()
    {
        await using var fx = new Fx();
        fx.ServeReads();
        var states = new ConcurrentQueue<SyncStatus>();
        var engine = fx.NewEngine(Fx.Quiet());
        engine.StateChanged += s => states.Enqueue(s.Status);
        await engine.SyncNowAsync();
        Assert.DoesNotContain(SyncStatus.Syncing, states);
        Assert.Equal(0, fx.Time.PendingTimers); // the indicator timer was cancelled
    }

    [Fact]
    public async Task ASlowSyncShowsSyncingAfterHalfASecond()
    {
        await using var fx = new Fx();
        var gate = fx.Http.Hold("POST", Boundary);
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        var run = engine.SyncNowAsync();
        await Wait.Until(() => fx.Http.Count("POST", Boundary) == 1, "the request");
        await Wait.Until(() => fx.Time.PendingTimers >= 1, "the indicator timer");
        fx.Time.Advance(TimeSpan.FromMilliseconds(499));
        await Wait.Settle();
        Assert.NotEqual(SyncStatus.Syncing, engine.State.Status);
        fx.Time.Advance(TimeSpan.FromMilliseconds(2));
        await Wait.Until(() => engine.State.Status == SyncStatus.Syncing, "the Syncing state");
        gate.SetResult((200, fx.BoundaryJson()));
        Assert.Equal(SyncStatus.Idle, (await run).Status);
    }

    [Fact]
    public async Task StateChangesAreAnnouncedOnceEach()
    {
        await using var fx = new Fx();
        fx.ServeReads();
        var options = Fx.Quiet(); options.SyncingIndicatorDelay = TimeSpan.Zero;
        var engine = fx.NewEngine(options);
        var states = new ConcurrentQueue<SyncState>();
        engine.StateChanged += states.Enqueue;
        await engine.SyncNowAsync();
        Assert.Equal([SyncStatus.Syncing, SyncStatus.Idle], states.Select(s => s.Status).ToArray());
    }

    [Fact]
    public async Task ACommitWithAutoSyncPushesWithoutBeingAsked()
    {
        await using var fx = new Fx();
        fx.ServeReads(); AcceptInserts(fx);
        var engine = fx.NewEngine(new SyncEngineOptions { Jitter = () => 0 });
        await engine.CommitAsync(NewTask("Auto"));
        await Wait.Until(() => engine.PendingCount == 0 && engine.State.LastSynced is not null, "the automatic sync");
        Assert.Equal(1, fx.Http.Count("POST", "/rest/v1/tasks?on_conflict="));
    }

    // ------------------------------------------------------------------ team projects

    [Fact]
    public async Task AnUnscopedWriteToATeamProjectStaysQueuedIsNeverSentAndNothingIsDeleted()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add(("mine", null));
        fx.BoundaryProjects.Add(("team-p", "team-1"));
        fx.Remote["projects"] = [Fx.Project("mine"), Fx.Project("team-p")];
        fx.Remote["tasks"] = [Fx.TaskRow("team-task", project: "team-p"), Fx.TaskRow("my-task", project: "mine")];
        fx.ServeReads(); AcceptInserts(fx);
        var engine = fx.NewEngine(Fx.Quiet());
        // Queued before the first sync, so before the boundary is known: an older queue never carries a team scope.
        var write = NewTask("Into the team project", "team-p");
        await engine.CommitAsync(write);

        var state = await engine.SyncNowAsync();

        Assert.True(state.Blocked);
        Assert.Equal(SyncStatus.Idle, state.Status);
        Assert.Equal(1, engine.PendingCount);
        Assert.Equal(0, fx.Http.Count("POST", "/rest/v1/tasks?on_conflict="));
        Assert.Equal(0, fx.Http.Count("POST", "/rest/v1/rpc/taskfold_team_task_lifecycle"));
        Assert.DoesNotContain(fx.Http.Requests, r => r.Method == HttpMethod.Delete);
        Assert.DoesNotContain(fx.Http.Requests, r => r.Method == HttpMethod.Patch);
        // The team content is shown, read only until the write can be sent.
        Assert.NotNull(engine.Snapshot.Find("tasks", "team-task"));
        Assert.NotNull(engine.Snapshot.Find("projects", "team-p"));
        Assert.NotNull(engine.Snapshot.Find("tasks", "my-task"));
    }

    const string TeamId = "aaaaaaaa-0000-4000-8000-0000000000a1", TeamProject = "aaaaaaaa-0000-4000-8000-0000000000b1";

    [Fact]
    public async Task AnEditorsNewTaskInATeamProjectIsScopedAndSentToTheTeamLifecycleEndpoint()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add((TeamProject, TeamId));
        fx.Remote["projects"] = [Fx.Project(TeamProject)];
        fx.ServeReads();
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_task_lifecycle", r =>
        {
            var body = r.Json.Obj("_body")!; var record = body.Obj("record")!;
            var task = record.Clone(); task["completion_version"] = 0; task["completed"] = false;
            return (200, new JsonObject
            {
                ["task"] = task, ["account"] = Fx.Account, ["task_id"] = body.Str("task_id"), ["team_id"] = TeamId, ["protocol"] = 1, ["replayed"] = false,
                ["operation"] = "create", ["project_id"] = TeamProject, ["request_id"] = body.Str("request_id"), ["unavailable"] = false, ["task_generation"] = body.Str("task_generation"),
            }.ToJsonString());
        });
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.SyncNowAsync();    // learns the boundary

        var write = MutationCapture.ForSave("tasks", MutationCapture.NewTask(Fx.Account, TeamProject).With("title", "Plan the offsite"), null)!;
        Assert.True(await engine.CommitAsync(write));
        Assert.NotNull(TeamTaskEditScope.Of(engine.Snapshot.Pending.Single()));

        var state = await engine.SyncNowAsync();

        Assert.False(state.Blocked);
        Assert.Equal(0, engine.PendingCount);
        var sent = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_task_lifecycle").Single();
        Assert.Equal("create", sent.Json.Str("_action"));
        Assert.Equal(0, fx.Http.Count("POST", "/rest/v1/tasks?on_conflict="));
    }

    [Fact]
    public async Task AViewersWriteToATeamProjectIsRefusedBeforeItIsQueued()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add((TeamProject, TeamId));
        fx.BoundaryRoles[TeamProject] = "viewer";
        fx.Remote["projects"] = [Fx.Project(TeamProject)];
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.SyncNowAsync();

        var write = MutationCapture.ForSave("tasks", MutationCapture.NewTask(Fx.Account, TeamProject).With("title", "No"), null)!;

        Assert.False(await engine.CommitAsync(write));
        Assert.Equal(TeamWorkspaceAccess.ViewerMessage, engine.Refusal);
        Assert.Equal(0, engine.PendingCount);
    }

    [Fact]
    public async Task APersonalWriteQueuedBeforeATeamWriteIsStillSent()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add(("team-p", "team-1"));
        fx.ServeReads(); AcceptInserts(fx);
        var engine = fx.NewEngine(Fx.Quiet());
        var personal = NewTask("Mine"); var team = NewTask("Team", "team-p");
        await engine.CommitAsync([personal, team]);

        await engine.SyncNowAsync();

        Assert.Equal([personal.RecordId], fx.Http.Matching("POST", "/rest/v1/tasks?on_conflict=").Select(r => r.Json.Id()).ToArray());
        Assert.Equal([team.Id], engine.Snapshot.Pending.Select(m => m.Id).ToArray());
    }

    // ------------------------------------------------------------------ conflicts

    static async Task<(Fx Fx, SyncEngine Engine, ConcurrentQueue<SyncConflictInfo> Conflicts)> WithTask(string title = "Old")
    {
        var fx = new Fx();
        fx.Remote["tasks"] = [Fx.TaskRow("t1", title)];
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        var conflicts = new ConcurrentQueue<SyncConflictInfo>();
        engine.ConflictSurfaced += conflicts.Enqueue;
        await engine.SyncNowAsync();
        return (fx, engine, conflicts);
    }

    [Fact]
    public async Task AConflictIsRebasedOnTheSyncedRowAndSentAgain()
    {
        var (fx, engine, conflicts) = await WithTask("Old");
        await using var _ = fx;
        var remote = Fx.TaskRow("t1", "Old"); remote["description"] = "Written on another device";
        var attempts = 0;
        fx.Http.ReplyWith("POST", PatchRpc, r =>
        {
            if (++attempts == 1) return (409, """{"code":"PT409","message":"TASKFOLD_CONFLICT: Task changed"}""");
            var saved = remote.Clone(); saved["title"] = "Mine";
            fx.Remote["tasks"] = [saved];
            return (200, saved.ToJsonString());
        });
        fx.Http.Reply("GET", "/rest/v1/tasks?id=eq.t1", 200, "[" + remote.ToJsonString() + "]");
        await engine.CommitAsync(MutationCapture.ForPatch("tasks", engine.Snapshot.Find("tasks", "t1")!, new JsonObject { ["title"] = "Mine" }));

        var state = await engine.SyncNowAsync();

        Assert.Equal(SyncStatus.Idle, state.Status);
        Assert.Equal(2, attempts);
        var surfaced = Assert.Single(conflicts);
        Assert.Equal(ConflictOutcome.Rebased, surfaced.Outcome);
        var row = engine.Snapshot.Find("tasks", "t1")!;
        Assert.Equal("Mine", row.Str("title"));
        Assert.Equal("Written on another device", row.Str("description"));
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal("Old", fx.Http.Matching("POST", PatchRpc)[1].Json.Obj("_base")!.Str("title"));
    }

    [Fact]
    public async Task ARecordDeletedElsewhereWinsOverAQueuedEdit()
    {
        var (fx, engine, conflicts) = await WithTask();
        await using var _ = fx;
        fx.Http.Reply("POST", PatchRpc, 400, """{"code":"P0002","message":"Task not found"}""");
        fx.Http.Reply("GET", "/rest/v1/tasks?id=eq.t1", 200, "[]");
        fx.Remote["tasks"] = [];
        await engine.CommitAsync(MutationCapture.ForPatch("tasks", engine.Snapshot.Find("tasks", "t1")!, new JsonObject { ["title"] = "Edit of a deleted task" }));

        var state = await engine.SyncNowAsync();

        Assert.Equal(SyncStatus.Idle, state.Status);
        Assert.Equal(ConflictOutcome.DroppedForDeletion, Assert.Single(conflicts).Outcome);
        Assert.Equal(0, engine.PendingCount);
        Assert.Null(engine.Snapshot.Find("tasks", "t1"));
        Assert.Equal(1, fx.Http.Count("POST", PatchRpc)); // never resent, never recreated
    }

    [Fact]
    public async Task ADeleteConflictOnATaskThatIsAlreadyGoneIsSimplyDone()
    {
        var (fx, engine, conflicts) = await WithTask();
        await using var _ = fx;
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_delete_task", 409, """{"code":"PT409","message":"TASKFOLD_CONFLICT: gone"}""");
        fx.Http.Reply("GET", "/rest/v1/tasks?id=eq.t1", 200, "[]");
        fx.Remote["tasks"] = [];
        await engine.CommitAsync(MutationCapture.ForDelete("tasks", engine.Snapshot.Find("tasks", "t1")!));

        var state = await engine.SyncNowAsync();

        Assert.Equal(SyncStatus.Idle, state.Status);
        Assert.Equal(0, engine.PendingCount);
        Assert.Empty(conflicts);
    }

    [Fact]
    public async Task AWriteThatKeepsConflictingIsRetriedFourTimesThenTheSyncedVersionIsKept()
    {
        var (fx, engine, conflicts) = await WithTask("Old");
        await using var _ = fx;
        var theirs = Fx.TaskRow("t1", "Theirs");
        fx.Remote["tasks"] = [theirs];
        fx.Http.Reply("POST", PatchRpc, 409, """{"code":"PT409","message":"TASKFOLD_CONFLICT: always"}""");
        fx.Http.Reply("GET", "/rest/v1/tasks?id=eq.t1", 200, "[" + theirs.ToJsonString() + "]");
        await engine.CommitAsync(MutationCapture.ForPatch("tasks", engine.Snapshot.Find("tasks", "t1")!, new JsonObject { ["title"] = "Mine" }));

        var state = await engine.SyncNowAsync();

        Assert.Equal(SyncStatus.Idle, state.Status);
        Assert.Equal(1 + SyncAutoMerge.AttemptLimit, fx.Http.Count("POST", PatchRpc));
        Assert.Equal([ConflictOutcome.Rebased, ConflictOutcome.Rebased, ConflictOutcome.Rebased, ConflictOutcome.Rebased, ConflictOutcome.KeptSynced], conflicts.Select(c => c.Outcome).ToArray());
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal("Theirs", engine.Snapshot.Find("tasks", "t1")!.Str("title"));
    }

    [Fact]
    public async Task AConflictOnANonTaskTableThatCannotBeResolvedPausesSyncAndKeepsTheWrite()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 200, fx.BoundaryJson());
        fx.Http.Reply("PATCH", "/rest/v1/projects", 409, """{"code":"PT409","message":"TASKFOLD_CONFLICT: x"}""");
        var engine = fx.NewEngine(Fx.Quiet());
        var conflicts = new ConcurrentQueue<SyncConflictInfo>();
        engine.ConflictSurfaced += conflicts.Enqueue;
        await engine.CommitAsync(new Mutation { Table = "projects", RecordId = "p1", Method = Mutation.Patch, Fields = new JsonObject { ["name"] = "x" } });

        var state = await engine.SyncNowAsync();

        Assert.Equal(SyncStatus.Error, state.Status);
        Assert.Equal(ConflictOutcome.Unresolved, Assert.Single(conflicts).Outcome);
        Assert.Equal(1, engine.PendingCount);
    }

    // ------------------------------------------------------------------ fidelity through the whole pipeline

    [Fact]
    public async Task BigIntegersAndUnknownColumnsSurviveReadEditPatchAndPersistence()
    {
        await using var fx = new Fx();
        var remote = Fx.TaskRow("t1", "Original", generation: "gen-1");
        remote["big_counter"] = Rec.Parse("9007199254740993123");
        remote["future_blob"] = Rec.Parse("""{"n":9007199254740993123,"f":2.50}""");
        fx.Remote["tasks"] = [remote];
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.SyncNowAsync();

        var held = engine.Snapshot.Find("tasks", "t1")!;
        var edited = held.Clone(); edited["title"] = "Edited";
        await engine.CommitAsync(MutationCapture.ForSave("tasks", edited, held, held)!);
        fx.Http.ReplyWith("POST", PatchRpc, r =>
        {
            var saved = remote.Clone(); saved["title"] = r.Json.Obj("_changes")!.Str("title");
            fx.Remote["tasks"] = [saved];
            return (200, saved.ToJsonString());
        });
        await engine.SyncNowAsync();

        var patch = fx.Http.Matching("POST", PatchRpc).Single();
        Assert.DoesNotContain("big_counter", patch.Body);
        Assert.DoesNotContain("future_blob", patch.Body);
        Assert.Equal("""{"title":"Edited"}""", patch.Json.Obj("_changes")!.ToJsonString());
        var finalRow = engine.Snapshot.Find("tasks", "t1")!;
        Assert.Equal("Edited", finalRow.Str("title"));
        Assert.Equal("9007199254740993123", finalRow["big_counter"]!.ToJsonString());
        var onDisk = File.ReadAllText(WorkspaceFile(fx));
        Assert.Contains("\"big_counter\":9007199254740993123", onDisk);
        Assert.Contains("\"n\":9007199254740993123", onDisk);
        Assert.Contains("2.50", onDisk);
    }

    // ------------------------------------------------------------------ the safety poll

    [Fact]
    public async Task ThePollWaitsSixtySecondsWhileRealtimeIsDown()
    {
        await using var fx = new Fx();
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.SyncNowAsync();
        fx.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(engine.PollTick());
        fx.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(engine.PollTick());
        await Wait.Until(() => fx.Http.Count("POST", Boundary) >= 4, "the polled sync");
    }

    [Fact]
    public async Task ThePollWaitsTenMinutesWhileRealtimeIsJoinedAndFifteenWhileSuspended()
    {
        await using var fx = new Fx();
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        await engine.SyncNowAsync();
        engine.RealtimeConnected = true;
        fx.Time.Advance(TimeSpan.FromSeconds(599));
        Assert.False(engine.PollTick());
        engine.Suspended = true;
        fx.Time.Advance(TimeSpan.FromSeconds(200));  // 799 s: past ten minutes, short of fifteen
        Assert.False(engine.PollTick());
        fx.Time.Advance(TimeSpan.FromSeconds(101));
        Assert.True(engine.PollTick());
        await engine.WaitForIdleAsync();
    }

    [Fact]
    public async Task ThePollLoopChecksEveryThirtySecondsAndSyncsWhenTheIntervalHasPassed()
    {
        await using var fx = new Fx();
        fx.ServeReads();
        var engine = fx.NewEngine(Fx.Quiet());
        engine.StartPolling();
        await Wait.Until(() => fx.Time.PendingTimers == 1, "the first poll slice");
        Assert.Equal([TimeSpan.FromSeconds(30)], fx.Time.PendingDelays);
        fx.Time.Advance(TimeSpan.FromSeconds(30));
        await Wait.Until(() => fx.Time.PendingTimers == 1, "the second slice");
        Assert.Equal(0, fx.Http.Count("POST", Boundary)); // 30 s < 60 s: not yet
        fx.Time.Advance(TimeSpan.FromSeconds(30));
        await Wait.Until(() => fx.Http.Count("POST", Boundary) >= 2, "the polled sync");
        await engine.StopPollingAsync();
    }

    [Fact]
    public async Task DisposingStopsEveryTimer()
    {
        await using var fx = new Fx();
        fx.Http.Fail("POST", Boundary, new HttpRequestException("offline"));
        var engine = fx.NewEngine(Fx.Quiet());
        engine.StartPolling();
        await engine.SyncNowAsync();
        await Wait.Until(() => fx.Time.PendingTimers >= 1, "timers");
        await engine.DisposeAsync();
        Assert.Equal(0, fx.Time.PendingTimers);
        var requests = fx.Http.Requests.Count;
        engine.RequestSync();
        await Wait.Settle();
        Assert.Equal(requests, fx.Http.Requests.Count);
    }
}
