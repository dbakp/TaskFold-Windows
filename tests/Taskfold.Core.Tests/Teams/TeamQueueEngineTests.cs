using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>
/// Shared completions and batches through the sync engine (the Mac's TeamCompletionTests / TeamCompletionBatchTests / TeamTaskBatchTests send paths):
/// routing of the ordinary writes, optimistic projection, one RPC each, acknowledgement, the review state after a lost answer, and Undo. A scripted server only.
/// </summary>
public class TeamQueueEngineTests
{
    const string Team = "aaaaaaaa-0000-4000-8000-0000000000a1", Project = "aaaaaaaa-0000-4000-8000-0000000000b1";
    const string T1 = "bbbbbbbb-0000-4000-8000-000000000001", T2 = "bbbbbbbb-0000-4000-8000-000000000002", T3 = "bbbbbbbb-0000-4000-8000-000000000003";
    static string Gen(int n) => $"cccccccc-0000-4000-8000-00000000000{n}";

    const string CompleteOne = "/rest/v1/rpc/taskfold_complete_team_task", CompleteMany = "/rest/v1/rpc/taskfold_complete_team_tasks",
        ReviewOne = "/rest/v1/rpc/taskfold_review_team_completion", CancelOne = "/rest/v1/rpc/taskfold_cancel_team_completion",
        ReviewMany = "/rest/v1/rpc/taskfold_review_team_completion_batch", CancelMany = "/rest/v1/rpc/taskfold_cancel_team_completion_batch",
        BatchRpc = "/rest/v1/rpc/taskfold_team_task_batch", EditRpc = "/rest/v1/rpc/taskfold_edit_team_task";

    static JsonObject TeamTask(string id, int n, string title = "Shared task", bool recurring = false)
    {
        var row = Fx.TaskRow(id, title, Project, Gen(n));
        row["recurrence_parent_id"] = null; row["is_recurring"] = recurring; row["source_metadata"] = null;
        if (recurring) { row["recurrence_pattern"] = new JsonObject { ["type"] = "daily", ["interval"] = 1 }; row["due_date"] = "2026-10-24"; }
        return row;
    }

    static SyncEngineOptions Options(bool auto = false) => new() { AutoSyncOnCommit = false, Jitter = () => 0, ZoneId = () => "UTC", AutoResolveTeamReviews = auto };

    static async Task<(Fx Fx, SyncEngine Engine)> Open(Func<Fx, SyncEngineOptions>? options = null, string role = "editor", params JsonObject[] tasks)
    {
        var fx = new Fx();
        fx.BoundaryProjects.Add((Project, Team));
        fx.BoundaryRoles[Project] = role;
        fx.Remote["projects"] = [Fx.Project(Project)];
        fx.Remote["tasks"] = tasks.ToList();
        fx.ServeReads();
        var engine = fx.NewEngine(options?.Invoke(fx) ?? Options());
        await engine.SyncNowAsync();
        return (fx, engine);
    }

    static List<Mutation> ToggleChanges(SyncEngine engine, string id)
    {
        var tasks = engine.Snapshot.RowsOf("tasks").ToList();
        var task = tasks.First(t => t.Id() == id);
        var edits = TaskCompletion.Toggle(task, tasks, DateTimeOffset.Parse("2026-10-24T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture), TimeZoneInfo.Utc, Fx.Account);
        return edits.Select(e => MutationCapture.Prepare(e.ToMutation(), task)).ToList();
    }

    static bool Exact(Recorded r, string path) => r.Method == HttpMethod.Post && r.Path == path;

    // ---------------------------------------------------------------- a scripted service

    static JsonObject Receipt(TeamCompletion c, bool replayed = false)
    {
        var undo = c.Operation == TeamCompletionOperation.Undo;
        var task = c.Source.Clone();
        task["completed"] = !undo; task["completed_at"] = undo ? null : c.CompletedAt; task["completion_version"] = Row.IntegerOf(c.Source["completion_version"]) + (undo ? 2 : 1);
        var created = !undo && c.Proposed is not null;
        return new JsonObject
        {
            ["protocol"] = 1, ["account"] = Fx.Account, ["operation"] = c.Operation.Wire(), ["team_id"] = c.Scope.Team, ["project_id"] = c.Scope.Project, ["task_id"] = c.Source.Id(),
            ["task_generation"] = c.Source["task_generation"]!.DeepClone(), ["request_id"] = c.RequestId, ["series_id"] = c.SeriesId, ["series_generation"] = c.SeriesGeneration,
            ["series_project_id"] = c.SeriesProject, ["related_request"] = c.Related, ["planned_next_id"] = c.Proposed?.Id(), ["replayed"] = replayed,
            ["created_successor"] = created, ["removed_successor"] = false, ["source_revision"] = task["completion_version"]!.DeepClone(),
            ["successor_id"] = created ? c.Proposed!.Id() : null, ["successor_generation"] = created ? c.NextGeneration : null, ["task"] = task, ["successor"] = created ? c.Proposed!.Clone() : null,
        };
    }

    static JsonObject ReviewOf(TeamCompletion c, string state, string role = "editor", bool canEdit = true)
    {
        var synced = c.Source.Clone();
        return new JsonObject
        {
            ["review_protocol"] = 1, ["account"] = Fx.Account, ["operation"] = c.Operation.Wire(), ["team_id"] = c.Scope.Team, ["project_id"] = c.Scope.Project, ["task_id"] = c.Source.Id(),
            ["task_generation"] = c.Source["task_generation"]!.DeepClone(), ["request_id"] = c.RequestId, ["series_id"] = c.SeriesId, ["series_generation"] = c.SeriesGeneration,
            ["series_project_id"] = c.SeriesProject, ["planned_next_id"] = c.Proposed?.Id(), ["state"] = state, ["project_role"] = role, ["task"] = synced, ["series"] = synced.Clone(),
            ["successor"] = null, ["receipt"] = null, ["can_edit_current"] = canEdit, ["can_edit_series"] = canEdit,
        };
    }

    static JsonObject BatchReceipt(TeamTaskBatch b)
        => new()
        {
            ["batch_protocol"] = 1, ["account"] = Fx.Account, ["team_id"] = b.Team, ["request_id"] = b.RequestId, ["operation"] = b.CompletionOperation!.Value.Wire(),
            ["related_request"] = b.Restores, ["replayed"] = false, ["items"] = new JsonArray(b.Completions.Select(c => (JsonNode?)Receipt(c)).ToArray()),
        };

    static JsonObject BatchReviewOf(TeamTaskBatch b, string state)
        => new()
        {
            ["group_review_protocol"] = 1, ["account"] = Fx.Account, ["team_id"] = b.Team, ["request_id"] = b.RequestId, ["operation"] = b.CompletionOperation!.Value.Wire(),
            ["related_request"] = b.Restores, ["state"] = state, ["items"] = new JsonArray(b.Completions.Select(c => (JsonNode?)ReviewOf(c, state)).ToArray()), ["receipt"] = null,
        };

    /// <summary>The reply of the batch function for a non-completion batch: every member echoed back.</summary>
    static JsonObject BatchEcho(JsonObject envelope)
    {
        var body = envelope.Obj("_body")!;
        var items = new JsonArray();
        foreach (var item in body.Arr("items")!.OfType<JsonObject>())
            items.Add(new JsonObject { ["task_id"] = item["task_id"]!.DeepClone(), ["project_id"] = item["project_id"]!.DeepClone(), ["task_generation"] = item["task_generation"]!.DeepClone(), ["request_id"] = item["request_id"]!.DeepClone() });
        return new JsonObject
        {
            ["protocol"] = 1, ["account"] = Fx.Account, ["team_id"] = body["team_id"]!.DeepClone(), ["request_id"] = body["request_id"]!.DeepClone(), ["operation"] = envelope["_operation"]!.DeepClone(),
            ["restores"] = body.ContainsKey("restores") ? body["restores"]!.DeepClone() : null, ["items"] = items, ["replayed"] = false,
        };
    }

    static void Store(Fx fx, params JsonObject?[] rows)
    {
        lock (fx.Remote)
            foreach (var row in rows)
            {
                if (row is null) continue;
                fx.Remote["tasks"].RemoveAll(t => t.Id() == row.Id());
                fx.Remote["tasks"].Add(row.Clone());
            }
    }

    // ---------------------------------------------------------------- single completion

    [Fact]
    public async Task CheckingASharedTaskQueuesOneCompletionCommandAndNeverARowPatch()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1));
        await using var _ = fx;
        Assert.True(await engine.CommitAsync(ToggleChanges(engine, T1)));
        var head = engine.Snapshot.Pending.Single();
        Assert.Equal(Mutation.TeamComplete, head.Method);
        Assert.NotNull(head.Completion);
        Assert.Equal(T1, head.RecordId);
        Assert.True(Row.Completed(engine.Snapshot.Find("tasks", T1)!));
        Assert.Single(engine.LastTeamActions);
        // It survives a restart as the same frozen command.
        var round = Snapshot.FromJson(Rec.ParseObject(File.ReadAllText(Path.Combine(fx.Dir, "workspace-" + Fx.Account + ".json")))).Pending.Single();
        Assert.True(head.Completion!.SameAs(round.Completion!));
        Assert.Equal(head.Id, round.Id);
    }

    [Fact]
    public async Task ACompletionIsSentOnceThroughItsFunctionAndAcknowledged()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        var command = engine.Snapshot.Pending.Single().Completion!;
        fx.Http.On(r => Exact(r, CompleteOne), (r, _) => { var reply = Receipt(command); Store(fx, reply.Obj("task")); return Task.FromResult(FakeHandler.Response(200, reply.ToJsonString())); });

        var state = await engine.SyncNowAsync();

        Assert.Equal(0, engine.PendingCount); Assert.False(state.Blocked);
        var sent = fx.Http.Requests.Where(r => Exact(r, CompleteOne)).Single();
        Assert.True(Rec.Same(command.Envelope(), sent.Json));
        Assert.Equal("complete", sent.Json.Str("_action"));
        Assert.DoesNotContain(fx.Http.Requests, r => r.Method == HttpMethod.Patch || r.Path.StartsWith(EditRpc));
        Assert.Equal(2, Row.IntegerOf(engine.Snapshot.Find("tasks", T1)!["completion_version"]) + 1);
        Assert.True(Row.Completed(engine.Snapshot.Find("tasks", T1)!));
    }

    [Fact]
    public async Task ARepeatingTaskCompletesWithItsSuccessorInOneCommandAndTheToggleSuccessorIsDropped()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1, recurring: true));
        await using var _ = fx;
        var changes = ToggleChanges(engine, T1);
        Assert.Equal(2, changes.Count);   // the personal toggle plans the task patch and a successor insert
        await engine.CommitAsync(changes);
        var head = engine.Snapshot.Pending.Single();
        Assert.NotNull(head.Completion!.Proposed);
        Assert.Equal(2, engine.Snapshot.RowsOf("tasks").Count);       // source and the provisional successor, together
        fx.Http.On(r => Exact(r, CompleteOne), (r, _) => { var reply = Receipt(head.Completion); Store(fx, reply.Obj("task"), reply.Obj("successor")); return Task.FromResult(FakeHandler.Response(200, reply.ToJsonString())); });

        await engine.SyncNowAsync();

        Assert.Equal(0, engine.PendingCount);
        Assert.Equal(2, engine.Snapshot.RowsOf("tasks").Count);
        Assert.DoesNotContain(fx.Http.Requests, r => r.Path.StartsWith("/rest/v1/rpc/taskfold_team_task_lifecycle"));
    }

    [Fact]
    public async Task AViewerCannotCompleteASharedTaskAndNothingIsQueued()
    {
        var (fx, engine) = await Open(null, "viewer", TeamTask(T1, 1));
        await using var _ = fx;
        Assert.False(await engine.CommitAsync(ToggleChanges(engine, T1)));
        Assert.Equal(TeamWorkspaceAccess.ViewerMessage, engine.Refusal);
        Assert.Equal(0, engine.PendingCount);
        Assert.False(Row.Completed(engine.Snapshot.Find("tasks", T1)!));
    }

    [Fact]
    public async Task ReopeningASharedTaskIsAScopedEditNotACompletionCommand()
    {
        var done = TeamTask(T1, 1); done["completed"] = true; done["completed_at"] = "2026-10-24T12:00:00Z"; done["completion_version"] = 1;
        var (fx, engine) = await Open(null, "editor", done);
        await using var _ = fx;
        Assert.True(await engine.CommitAsync(ToggleChanges(engine, T1)));
        var head = engine.Snapshot.Pending.Single();
        Assert.Equal(Mutation.Patch, head.Method);
        Assert.NotNull(TeamTaskEditScope.Of(head));
        Assert.False(Row.Completed(engine.Snapshot.Find("tasks", T1)!));
    }

    [Fact]
    public async Task UndoSendsAFreshRequestThatNamesTheCompletionItReverses()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        var actions = engine.LastTeamActions.ToList();
        var complete = actions.Single().Completion!;
        fx.Http.On(r => Exact(r, CompleteOne), (r, _) =>
        {
            var body = r.Json;
            var command = body.Str("_action") == "complete" ? complete : engine.Snapshot.Pending.Select(p => p.Completion).First(c => c is { Operation: TeamCompletionOperation.Undo })!;
            var reply = Receipt(command); Store(fx, reply.Obj("task"));
            return Task.FromResult(FakeHandler.Response(200, reply.ToJsonString()));
        });
        await engine.SyncNowAsync();
        Assert.Equal(0, engine.PendingCount);

        Assert.True(await engine.UndoTeamActionsAsync(actions));
        var undo = engine.Snapshot.Pending.Single().Completion!;
        Assert.Equal(TeamCompletionOperation.Undo, undo.Operation);
        Assert.Equal(complete.RequestId, undo.Related);
        Assert.NotEqual(complete.RequestId, undo.RequestId);
        Assert.False(Row.Completed(engine.Snapshot.Find("tasks", T1)!));

        await engine.SyncNowAsync();
        Assert.Equal(0, engine.PendingCount);
        var second = fx.Http.Requests.Where(r => Exact(r, CompleteOne)).Last().Json;
        Assert.Equal("undo", second.Str("_action"));
        Assert.Equal(complete.RequestId, second.Obj("_body")!.Str("undoes"));
        Assert.False(Row.Completed(engine.Snapshot.Find("tasks", T1)!));
    }

    // ---------------------------------------------------------------- acknowledgement against later edits (pure)

    [Fact]
    public async Task ALaterEditToTheSameTaskIsReplayedOverTheConfirmedRow()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        var header = engine.Snapshot.Pending.Single();
        var edit = new Mutation { Table = "tasks", RecordId = T1, Method = Mutation.Patch, Fields = new JsonObject { ["priority"] = 1 } };
        Assert.True(await engine.CommitAsync(MutationCapture.Prepare(edit, engine.Snapshot.Find("tasks", T1))));
        var snapshot = engine.Snapshot.ShallowCopy();

        Assert.True(TeamQueue.Acknowledge(snapshot, header, new JsonObject { ["team_completion_reply"] = Receipt(header.Completion!) }));

        Assert.Single(snapshot.Pending);
        Assert.Equal(1, snapshot.Find("tasks", T1)!.Long("priority"));
        Assert.True(Row.Completed(snapshot.Find("tasks", T1)!));
    }

    [Fact]
    public async Task AReceiptThatWouldDisplaceARowTheyChangedIsRefusedAndTheCommandStaysSaved()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1, recurring: true));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        var header = engine.Snapshot.Pending.Single();
        var command = header.Completion!;
        var snapshot = engine.Snapshot.ShallowCopy();
        // The person edited the provisional successor, and the server adopted a different one.
        var rows = snapshot.RowsOf("tasks").Select(r => r.Clone()).ToList();
        rows.First(r => r.Id() == command.Proposed!.Id())["title"] = "Mine";
        snapshot.Tables["tasks"] = rows;
        var reply = Receipt(command);
        reply["successor"]!["task_generation"] = Gen(9); reply["successor_generation"] = Gen(9); reply["successor_id"] = command.Proposed!.Id();
        Assert.False(TeamQueue.Acknowledge(snapshot, header, new JsonObject { ["team_completion_reply"] = reply }));
        Assert.Single(snapshot.Pending);
    }

    // ---------------------------------------------------------------- a lost answer: review

    [Fact]
    public async Task AConflictReadsTheServiceAndHoldsTheSavedCompletionForReview()
    {
        var (fx, engine) = await Open(_ => Options(auto: false), "editor", TeamTask(T1, 1));
        await using var _ = fx;
        var seen = new List<TeamCompletionReview?>();
        engine.ReviewChanged += seen.Add;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        var command = engine.Snapshot.Pending.Single().Completion!;
        fx.Http.Reply("POST", CompleteOne, 400, """{"code":"PT409","message":"changed"}""");
        fx.Http.On(r => Exact(r, ReviewOne), (_, _) => Task.FromResult(FakeHandler.Response(200, ReviewOf(command, "unrecorded").ToJsonString())));

        var state = await engine.SyncNowAsync();

        var review = engine.PendingReview!;
        Assert.NotNull(review.Single); Assert.False(review.IsBatch); Assert.False(review.IsRecorded); Assert.True(review.CanEdit);
        Assert.Equal(command.RequestId, review.Header.Id);
        Assert.Single(seen);
        Assert.True(state.Blocked);
        Assert.Equal(TeamCompletion.ConflictMessage, state.Message);
        Assert.Equal(1, engine.PendingCount);                              // never dropped
        // A later sync does not resend it while the review is open.
        var sends = fx.Http.Requests.Count(r => Exact(r, CompleteOne));
        await engine.SyncNowAsync();
        Assert.Equal(sends, fx.Http.Requests.Count(r => Exact(r, CompleteOne)));
    }

    [Fact]
    public async Task CancellingTheReviewKeepsTheSyncedTaskAndDropsTheSavedAction()
    {
        var (fx, engine) = await Open(_ => Options(auto: false), "editor", TeamTask(T1, 1));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        var command = engine.Snapshot.Pending.Single().Completion!;
        fx.Http.Reply("POST", CompleteOne, 400, """{"code":"PT409","message":"changed"}""");
        fx.Http.On(r => Exact(r, ReviewOne), (_, _) => Task.FromResult(FakeHandler.Response(200, ReviewOf(command, "unrecorded").ToJsonString())));
        fx.Http.On(r => Exact(r, CancelOne), (_, _) => Task.FromResult(FakeHandler.Response(200, ReviewOf(command, "cancelled").ToJsonString())));
        await engine.SyncNowAsync();

        Assert.True(await engine.CancelReviewAsync());

        Assert.Null(engine.PendingReview);
        Assert.Equal(0, engine.PendingCount);
        Assert.False(Row.Completed(engine.Snapshot.Find("tasks", T1)!));
        Assert.Equal(1, fx.Http.Requests.Count(r => Exact(r, CancelOne)));
    }

    [Fact]
    public async Task ARecordedActionIsAcknowledgedFromItsReviewAndNeverResent()
    {
        var (fx, engine) = await Open(_ => Options(auto: false), "editor", TeamTask(T1, 1));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        var command = engine.Snapshot.Pending.Single().Completion!;
        fx.Http.Reply("POST", CompleteOne, 503, "{}");           // the answer was lost
        var recorded = ReviewOf(command, "recorded"); recorded["receipt"] = Receipt(command, replayed: true);
        recorded["task"] = recorded.Obj("receipt")!["task"]!.DeepClone(); recorded["series"] = recorded["task"]!.DeepClone();
        fx.Http.On(r => Exact(r, ReviewOne), (_, _) => Task.FromResult(FakeHandler.Response(200, recorded.ToJsonString())));
        await engine.SyncNowAsync();
        Assert.True(engine.PendingReview!.IsRecorded);

        Assert.True(await engine.ContinueReviewAsync());

        Assert.Equal(0, engine.PendingCount); Assert.Null(engine.PendingReview);
        Assert.True(Row.Completed(engine.Snapshot.Find("tasks", T1)!));
        Assert.Equal(1, fx.Http.Requests.Count(r => Exact(r, CompleteOne)));
    }

    [Fact]
    public async Task WithAutomaticSettlementAnUnrecordedActionIsRebasedOntoTheCurrentTask()
    {
        var (fx, engine) = await Open(_ => Options(auto: true), "editor", TeamTask(T1, 1));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        var first = engine.Snapshot.Pending.Single().Completion!;
        var calls = 0;
        fx.Http.On(r => Exact(r, CompleteOne), (r, _) =>
        {
            if (calls++ == 0) return Task.FromResult(FakeHandler.Response(400, """{"code":"PT409","message":"changed"}"""));
            var body = r.Json.Obj("_body")!;
            var fresh = engine.Snapshot.Pending.Select(p => p.Completion).First(c => c is not null && c.RequestId == body.Str("request_id"))!;
            var reply = Receipt(fresh); Store(fx, reply.Obj("task"));
            return Task.FromResult(FakeHandler.Response(200, reply.ToJsonString()));
        });
        fx.Http.On(r => Exact(r, ReviewOne), (_, _) => Task.FromResult(FakeHandler.Response(200, ReviewOf(first, "unrecorded").ToJsonString())));
        fx.Http.On(r => Exact(r, CancelOne), (_, _) => Task.FromResult(FakeHandler.Response(200, ReviewOf(first, "cancelled").ToJsonString())));

        await engine.SyncNowAsync();

        Assert.Equal(0, engine.PendingCount);
        Assert.Null(engine.PendingReview);
        var requests = fx.Http.Requests.Where(r => Exact(r, CompleteOne)).Select(r => r.Json.Obj("_body")!.Str("request_id")).ToList();
        Assert.Equal(2, requests.Count);
        Assert.NotEqual(requests[0], requests[1]);                 // a fresh action, never a retry under the cancelled nonce
        Assert.True(Row.Completed(engine.Snapshot.Find("tasks", T1)!));
    }

    [Fact]
    public async Task ASharedCompletionWaitsForReviewWhenTheRoleWasLostButARecordedAnswerStillShows()
    {
        var (fx, engine) = await Open(_ => Options(auto: false), "editor", TeamTask(T1, 1));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        var command = engine.Snapshot.Pending.Single().Completion!;
        fx.BoundaryRoles[Project] = "viewer";                    // access lost before it was sent
        var recorded = ReviewOf(command, "recorded", role: "viewer", canEdit: false); recorded["receipt"] = Receipt(command, replayed: true);
        recorded["task"] = recorded.Obj("receipt")!["task"]!.DeepClone(); recorded["series"] = recorded["task"]!.DeepClone();
        fx.Http.On(r => Exact(r, ReviewOne), (_, _) => Task.FromResult(FakeHandler.Response(200, recorded.ToJsonString())));

        var state = await engine.SyncNowAsync();

        Assert.Empty(fx.Http.Requests.Where(r => Exact(r, CompleteOne)));   // read only: nothing was sent
        Assert.True(engine.PendingReview!.IsRecorded);
        Assert.Equal(1, engine.PendingCount);
        Assert.NotNull(state);
    }

    // ---------------------------------------------------------------- batches

    [Fact]
    public async Task CheckingSeveralSharedTasksIsOneBatchCommandSentInOneRequest()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1), TeamTask(T2, 2), TeamTask(T3, 3));
        await using var _ = fx;
        var changes = ToggleChanges(engine, T1).Concat(ToggleChanges(engine, T2)).ToList();
        Assert.True(await engine.CommitAsync(changes));
        var head = engine.Snapshot.Pending.Single();
        Assert.Equal(Mutation.TeamBatch, head.Method);
        var batch = head.Batch!;
        Assert.True(batch.IsCompletion); Assert.Equal(2, batch.Completions.Count);
        Assert.True(Row.Completed(engine.Snapshot.Find("tasks", T1)!)); Assert.True(Row.Completed(engine.Snapshot.Find("tasks", T2)!)); Assert.False(Row.Completed(engine.Snapshot.Find("tasks", T3)!));
        fx.Http.On(r => Exact(r, CompleteMany), (_, _) =>
        {
            var reply = BatchReceipt(batch);
            Store(fx, reply.Arr("items")!.OfType<JsonObject>().Select(i => i.Obj("task")).ToArray());
            return Task.FromResult(FakeHandler.Response(200, reply.ToJsonString()));
        });

        await engine.SyncNowAsync();

        Assert.Equal(0, engine.PendingCount);
        var sent = fx.Http.Requests.Where(r => Exact(r, CompleteMany)).Single();
        Assert.True(Rec.Same(batch.Envelope(), sent.Json));
        Assert.DoesNotContain(fx.Http.Requests, r => Exact(r, CompleteOne));
        Assert.True(Row.Completed(engine.Snapshot.Find("tasks", T2)!));
    }

    [Fact]
    public async Task ABatchWhoseAnswerWasLostIsReviewedAsAWholeAndCancelledAsAWhole()
    {
        var (fx, engine) = await Open(_ => Options(auto: false), "editor", TeamTask(T1, 1), TeamTask(T2, 2));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1).Concat(ToggleChanges(engine, T2)).ToList());
        var batch = engine.Snapshot.Pending.Single().Batch!;
        fx.Http.Reply("POST", CompleteMany, 400, """{"code":"PT409","message":"changed"}""");
        fx.Http.On(r => Exact(r, ReviewMany), (_, _) => Task.FromResult(FakeHandler.Response(200, BatchReviewOf(batch, "unrecorded").ToJsonString())));
        fx.Http.On(r => Exact(r, CancelMany), (_, _) => Task.FromResult(FakeHandler.Response(200, BatchReviewOf(batch, "cancelled").ToJsonString())));
        await engine.SyncNowAsync();

        var review = engine.PendingReview!;
        Assert.True(review.IsBatch); Assert.Equal(2, review.Count); Assert.Equal(TeamTaskBatch.ConflictMessage, engine.State.Message);
        Assert.True(await engine.CancelReviewAsync());

        Assert.Equal(0, engine.PendingCount);
        Assert.False(Row.Completed(engine.Snapshot.Find("tasks", T1)!)); Assert.False(Row.Completed(engine.Snapshot.Find("tasks", T2)!));
    }

    [Fact]
    public async Task DeletingSeveralSharedTasksIsOneBatchAndItsUndoIsOneRestoreBatch()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1), TeamTask(T2, 2), TeamTask(T3, 3));
        await using var _ = fx;
        var deletes = new[] { T1, T2 }.Select(id => MutationCapture.ForDelete("tasks", engine.Snapshot.Find("tasks", id)!)).ToList();
        Assert.True(await engine.CommitAsync(deletes));
        var delete = engine.Snapshot.Pending.Single();
        Assert.Equal(TeamBatchOperation.Delete, delete.Batch!.Operation);
        Assert.Null(engine.Snapshot.Find("tasks", T1)); Assert.NotNull(engine.Snapshot.Find("tasks", T3));
        var actions = engine.LastTeamActions.ToList();
        fx.Http.On(r => Exact(r, BatchRpc), (r, _) =>
        {
            var reply = BatchEcho(r.Json);
            lock (fx.Remote)
            {
                if (reply.Str("operation") == "delete") fx.Remote["tasks"].RemoveAll(t => t.Id() is T1 or T2);
                else foreach (var item in r.Json.Obj("_body")!.Arr("items")!.OfType<JsonObject>()) fx.Remote["tasks"].Add(item.Obj("record")!.Clone());
            }
            return Task.FromResult(FakeHandler.Response(200, reply.ToJsonString()));
        });

        await engine.SyncNowAsync();
        Assert.Equal(0, engine.PendingCount);
        var sent = fx.Http.Requests.Where(r => Exact(r, BatchRpc)).Single().Json;
        Assert.Equal("delete", sent.Str("_operation"));
        Assert.Equal(2, sent.Obj("_body")!.Arr("items")!.Count);

        Assert.True(await engine.UndoTeamActionsAsync(actions));
        var restore = engine.Snapshot.Pending.Single().Batch!;
        Assert.Equal(TeamBatchOperation.Restore, restore.Operation);
        Assert.Equal(delete.Batch.RequestId, restore.Restores);
        Assert.NotNull(engine.Snapshot.Find("tasks", T1));
        await engine.SyncNowAsync();
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal("restore", fx.Http.Requests.Where(r => Exact(r, BatchRpc)).Last().Json.Str("_operation"));
        Assert.Equal(3, engine.Snapshot.RowsOf("tasks").Count);
    }

    [Fact]
    public async Task ADeletionOfOneSharedTaskStaysALifecycleWrite()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1), TeamTask(T2, 2));
        await using var _ = fx;
        Assert.True(await engine.CommitAsync(MutationCapture.ForDelete("tasks", engine.Snapshot.Find("tasks", T1)!)));
        var head = engine.Snapshot.Pending.Single();
        Assert.Null(head.Batch); Assert.Equal(Mutation.Delete, head.Method); Assert.NotNull(TeamTaskEditScope.Of(head));
    }

    [Fact]
    public async Task ChangingTheSameFieldsOfSeveralSharedTasksIsOneEditBatch()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1), TeamTask(T2, 2));
        await using var _ = fx;
        Mutation Priority(string id) => MutationCapture.Prepare(new Mutation { Table = "tasks", RecordId = id, Method = Mutation.Patch, Fields = new JsonObject { ["priority"] = 1 } }, engine.Snapshot.Find("tasks", id));
        Assert.True(await engine.CommitAsync([Priority(T1), Priority(T2)]));
        var head = engine.Snapshot.Pending.Single();
        Assert.Equal(TeamBatchOperation.Edit, head.Batch!.Operation); Assert.Equal(2, head.Batch.Count);
        Assert.Equal(1, engine.Snapshot.Find("tasks", T1)!.Long("priority")); Assert.Equal(1, engine.Snapshot.Find("tasks", T2)!.Long("priority"));
        fx.Http.On(r => Exact(r, BatchRpc), (r, _) =>
        {
            lock (fx.Remote) foreach (var row in fx.Remote["tasks"]) row["priority"] = 1;
            return Task.FromResult(FakeHandler.Response(200, BatchEcho(r.Json).ToJsonString()));
        });

        await engine.SyncNowAsync();

        Assert.Equal(0, engine.PendingCount);
        Assert.Equal("edit", fx.Http.Requests.Single(r => Exact(r, BatchRpc)).Json.Str("_operation"));
        Assert.DoesNotContain(fx.Http.Requests, r => r.Path.StartsWith(EditRpc));
    }

    [Fact]
    public async Task SeveralPlainEditsOfSharedTasksAreRefusedWholeLikeTheMacsMultiPatchRule()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1), TeamTask(T2, 2));
        await using var _ = fx;
        Mutation Title(string id) => MutationCapture.Prepare(new Mutation { Table = "tasks", RecordId = id, Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "Renamed" } }, engine.Snapshot.Find("tasks", id));
        Assert.False(await engine.CommitAsync([Title(T1), Title(T2)]));
        Assert.Equal(TeamTaskBatch.InvalidMessage, engine.Refusal);
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal("Shared task", engine.Snapshot.Find("tasks", T1)!.StrOr("title"));
        // One plain edit is an ordinary scoped edit, as before.
        Assert.True(await engine.CommitAsync([Title(T1)]));
        Assert.NotNull(TeamTaskEditScope.Of(engine.Snapshot.Pending.Single()));
    }

    [Fact]
    public async Task AViewersBulkEditAndDeleteAreRefusedBeforeAnythingIsQueued()
    {
        var (fx, engine) = await Open(null, "viewer", TeamTask(T1, 1), TeamTask(T2, 2));
        await using var _ = fx;
        Assert.False(await engine.CommitAsync(new[] { T1, T2 }.Select(id => MutationCapture.ForDelete("tasks", engine.Snapshot.Find("tasks", id)!)).ToList()));
        Assert.Equal(TeamWorkspaceAccess.ViewerMessage, engine.Refusal);
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal(2, engine.Snapshot.RowsOf("tasks").Count);
    }

    // ---------------------------------------------------------------- the engine never sends a header as a row write

    [Fact]
    public async Task ATeamHeaderIsNeverSentThroughTheGenericWriter()
    {
        var (fx, engine) = await Open(null, "editor", TeamTask(T1, 1));
        await using var _ = fx;
        await engine.CommitAsync(ToggleChanges(engine, T1));
        await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(engine.Snapshot.Pending.Single()));
    }
}
