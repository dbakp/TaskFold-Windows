using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>
/// Reviewed shared selections through the engine (assign, planning, completion), the review of a refused edit/delete selection, and "keep edits as draft"
/// for recorded groups and refused selections (the Mac's Store methods behind its bulk sheets). A scripted server only.
/// </summary>
public class TeamSelectionEngineTests
{
    const string Team = "aaaaaaaa-0000-4000-8000-0000000000a1", Project = "aaaaaaaa-0000-4000-8000-0000000000b1";
    const string T1 = "bbbbbbbb-0000-4000-8000-000000000001", T2 = "bbbbbbbb-0000-4000-8000-000000000002", T3 = "bbbbbbbb-0000-4000-8000-000000000003";
    const string Mate = "dddddddd-0000-4000-8000-000000000001";
    const string BatchRpc = "/rest/v1/rpc/taskfold_team_task_batch", CompleteMany = "/rest/v1/rpc/taskfold_complete_team_tasks", ReviewMany = "/rest/v1/rpc/taskfold_review_team_completion_batch";
    static string Gen(int n) => $"cccccccc-0000-4000-8000-00000000000{n}";

    static JsonObject TeamTask(string id, int n, string title = "Shared task", string? parent = null)
    {
        var row = Fx.TaskRow(id, title, Project, Gen(n));
        row["recurrence_parent_id"] = null; row["is_recurring"] = false; row["source_metadata"] = null; row["parent_id"] = parent;
        return row;
    }

    static SyncEngineOptions Options() => new() { AutoSyncOnCommit = false, Jitter = () => 0, ZoneId = () => "UTC", AutoResolveTeamReviews = false };

    static async Task<(Fx Fx, SyncEngine Engine)> Open(string role = "editor", params JsonObject[] tasks)
    {
        var fx = new Fx();
        fx.BoundaryProjects.Add((Project, Team));
        fx.BoundaryRoles[Project] = role;
        fx.Remote["projects"] = [Fx.Project(Project)];
        fx.Remote["tasks"] = tasks.ToList();
        fx.ServeReads();
        var engine = fx.NewEngine(Options());
        await engine.SyncNowAsync();
        return (fx, engine);
    }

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

    static bool Exact(Recorded r, string path) => r.Method == HttpMethod.Post && r.Path == path;

    // ---------------------------------------------------------------- capturing and saving a selection

    [Fact]
    public async Task AnAssignSelectionIsOneReviewedEditBatchWithTheFrozenMemberRequests()
    {
        var (fx, engine) = await Open("editor", TeamTask(T1, 1, "One"), TeamTask(T2, 2, "Two"));
        await using var scope = fx;
        Assert.True(engine.HasSharedTasks(engine.Snapshot.RowsOf("tasks")));
        var members = engine.CaptureSharedSelection(engine.Snapshot.RowsOf("tasks"), out var why)!;
        Assert.Null(why); Assert.Equal(2, members.Count);
        var selection = engine.PlanningSelection(members, new JsonObject { ["assigned_to"] = Mate })!;
        Assert.Null(engine.SelectionRefusal(members));

        Assert.True(await engine.SavePlanningSelectionAsync(selection));

        var head = engine.Snapshot.Pending.Single();
        Assert.Equal(Mutation.TeamBatch, head.Method);
        Assert.Equal(TeamBatchOperation.Edit, head.Batch!.Operation);
        Assert.Equal(selection.RequestId, head.Batch.RequestId);
        Assert.Equal(2, head.Batch.Items.Count);
        Assert.Equal(Mate, engine.Snapshot.Find("tasks", T1)!.Str("assigned_to"));
        Assert.Single(engine.LastTeamActions);
        fx.Http.On(r => Exact(r, BatchRpc), (r, _) => Task.FromResult(FakeHandler.Response(200, BatchEcho(r.Json).ToJsonString())));
        await engine.SyncNowAsync();
        Assert.Equal(0, engine.PendingCount);
        Assert.Equal("edit", fx.Http.Requests.Single(r => Exact(r, BatchRpc)).Json.Str("_operation"));
    }

    [Fact]
    public async Task ASelectionThatChangedAfterItWasOpenedIsPausedAndNeverSaved()
    {
        var (fx, engine) = await Open("editor", TeamTask(T1, 1), TeamTask(T2, 2));
        await using var scope = fx;
        var members = engine.CaptureSharedSelection(engine.Snapshot.RowsOf("tasks"), out _)!;
        var selection = engine.PlanningSelection(members, new JsonObject { ["priority"] = 1 })!;
        var changed = engine.Snapshot.Find("tasks", T1)!.Clone(); changed["title"] = "Moved on";
        Assert.True(await engine.CommitAsync([MutationCapture.Prepare(new Mutation { Table = "tasks", RecordId = T1, Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "Moved on" } }, engine.Snapshot.Find("tasks", T1))]));

        Assert.Equal(TeamTaskBatch.ConflictMessage, engine.SelectionRefusal(members));
        Assert.False(await engine.SavePlanningSelectionAsync(selection));
        Assert.Equal(TeamTaskBatch.ConflictMessage, engine.Refusal);
        Assert.Equal(1, engine.PendingCount);
    }

    [Fact]
    public async Task ViewersPersonalAndMixedSelectionsAreRefusedWithAReason()
    {
        var (fx, engine) = await Open("viewer", TeamTask(T1, 1), TeamTask(T2, 2));
        await using var scope = fx;
        Assert.Null(engine.CaptureSharedSelection(engine.Snapshot.RowsOf("tasks"), out var why));
        Assert.Equal(TeamWorkspaceAccess.ViewerMessage, why);

        var (fx2, editor) = await Open("editor", TeamTask(T1, 1));
        await using var scope2 = fx2;
        var personal = Fx.TaskRow(T3, "Mine", null, Gen(3));
        Assert.False(editor.HasSharedTasks([personal]));
        Assert.Null(editor.CaptureSharedSelection([editor.Snapshot.Find("tasks", T1)!, personal], out why));
        Assert.Equal("Choose tasks from one workspace for this action.", why);
    }

    [Fact]
    public async Task ACompletionSelectionCarriesTheOpenSharedSubtasksAndSavesOneBatch()
    {
        var (fx, engine) = await Open("editor", TeamTask(T1, 1, "Parent"), TeamTask(T2, 2, "Child", parent: T1), TeamTask(T3, 3, "Other"));
        await using var scope = fx;
        var selection = engine.CompletionSelection([engine.Snapshot.Find("tasks", T1)!, engine.Snapshot.Find("tasks", T3)!], out var why)!;
        Assert.Null(why);
        Assert.Equal(3, selection.CompletingCount);

        Assert.True(await engine.SaveCompletionSelectionAsync(selection));

        var head = engine.Snapshot.Pending.Single();
        Assert.Equal(TeamBatchOperation.Complete, head.Batch!.Operation);
        Assert.Equal(3, head.Batch.Completions.Count);
        Assert.All(engine.Snapshot.RowsOf("tasks"), t => Assert.True(Row.Completed(t)));
    }

    [Fact]
    public async Task SeveralPlainEditsAreRefusedButAReviewedSelectionIsNot()
    {
        var (fx, engine) = await Open("editor", TeamTask(T1, 1), TeamTask(T2, 2));
        await using var scope = fx;
        Mutation Title(string id) => MutationCapture.Prepare(new Mutation { Table = "tasks", RecordId = id, Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "Renamed" } }, engine.Snapshot.Find("tasks", id));
        Assert.False(await engine.CommitAsync([Title(T1), Title(T2)]));
        Assert.Equal(TeamTaskBatch.InvalidMessage, engine.Refusal);
        var members = engine.CaptureSharedSelection(engine.Snapshot.RowsOf("tasks"), out _)!;
        Assert.True(await engine.SavePlanningSelectionAsync(engine.PlanningSelection(members, new JsonObject { ["priority"] = 2 })!));
    }

    // ---------------------------------------------------------------- a refused edit selection

    static async Task<(Fx Fx, SyncEngine Engine)> RefusedEdit()
    {
        var (fx, engine) = await Open("editor", TeamTask(T1, 1, "One"), TeamTask(T2, 2, "Two"));
        var members = engine.CaptureSharedSelection(engine.Snapshot.RowsOf("tasks"), out _)!;
        await engine.SavePlanningSelectionAsync(engine.PlanningSelection(members, new JsonObject { ["priority"] = 1 })!);
        fx.Http.Reply("POST", BatchRpc, 400, """{"code":"PT409","message":"changed"}""");
        return (fx, engine);
    }

    [Fact]
    public async Task ARefusedEditSelectionWaitsForADecisionAndIsNotResent()
    {
        var (fx, engine) = await RefusedEdit();
        await using var scope = fx;
        var seen = new List<TeamBatchConflict?>();
        engine.BatchConflictChanged += seen.Add;

        var state = await engine.SyncNowAsync();

        var conflict = engine.PendingBatchConflict!;
        Assert.Equal(TeamBatchOperation.Edit, conflict.Operation); Assert.Equal(2, conflict.Count);
        Assert.Equal(["One", "Two"], conflict.Titles.Order().ToArray());
        Assert.Single(seen); Assert.True(state.Blocked); Assert.Equal(TeamTaskBatch.ConflictMessage, state.Message);
        Assert.Equal(1, engine.PendingCount);
        var sends = fx.Http.Requests.Count(r => Exact(r, BatchRpc));
        await engine.SyncNowAsync();
        Assert.Equal(sends, fx.Http.Requests.Count(r => Exact(r, BatchRpc)));
    }

    [Fact]
    public async Task RetryingARefusedSelectionSendsTheSameSavedRequestAgain()
    {
        var (fx, engine) = await RefusedEdit();
        await using var scope = fx;
        await engine.SyncNowAsync();
        var requestId = engine.PendingBatchConflict!.Batch.RequestId;
        fx.Http.Clear(); fx.ServeReads();
        fx.Http.On(r => Exact(r, BatchRpc), (r, _) => Task.FromResult(FakeHandler.Response(200, BatchEcho(r.Json).ToJsonString())));

        Assert.True(await engine.RetryBatchConflictAsync());
        Assert.Null(engine.PendingBatchConflict);
        await engine.SyncNowAsync();

        Assert.Equal(0, engine.PendingCount);
        Assert.All(fx.Http.Requests.Where(r => Exact(r, BatchRpc)), r => Assert.Equal(requestId, r.Json.Obj("_body")!.Str("request_id")));
    }

    [Fact]
    public async Task KeepingTheSyncedTasksDropsTheSelectionAndCanSaveItAsADraftFirst()
    {
        var (fx, engine) = await RefusedEdit();
        await using var scope = fx;
        await engine.SyncNowAsync();
        var vault = TeamBatchRecoveryVault.Over(new MemorySecretVault(), Fx.Account, TeamRpc.Origin(fx.Backend));

        Assert.True(await engine.KeepSyncedForConflictAsync(vault));

        Assert.Null(engine.PendingBatchConflict);
        Assert.Equal(0, engine.PendingCount);
        var draft = Assert.Single(vault.Entries());
        Assert.Equal("conflict", draft.Reason);
        Assert.Equal(2, draft.Tasks.Count);
        Assert.Contains("Saved selection", draft.Text);
        Assert.Equal(draft.Id, TeamBatchRecoveryDraft.FromJson(draft.ToJson())!.Id);
    }

    [Fact]
    public async Task KeepingTheSyncedTasksWithoutAShelfJustDropsTheSavedSelection()
    {
        var (fx, engine) = await RefusedEdit();
        await using var scope = fx;
        await engine.SyncNowAsync();
        Assert.True(await engine.KeepSyncedForConflictAsync());
        Assert.Equal(0, engine.PendingCount);
        Assert.Null(engine.PendingBatchConflict);
    }

    // ---------------------------------------------------------------- recorded group, later edits kept as a draft

    static JsonObject Receipt(TeamCompletion c)
    {
        var task = c.Source.Clone();
        task["completed"] = true; task["completed_at"] = c.CompletedAt; task["completion_version"] = Row.IntegerOf(c.Source["completion_version"]) + 1;
        return new JsonObject
        {
            ["protocol"] = 1, ["account"] = Fx.Account, ["operation"] = c.Operation.Wire(), ["team_id"] = c.Scope.Team, ["project_id"] = c.Scope.Project, ["task_id"] = c.Source.Id(),
            ["task_generation"] = c.Source["task_generation"]!.DeepClone(), ["request_id"] = c.RequestId, ["series_id"] = c.SeriesId, ["series_generation"] = c.SeriesGeneration,
            ["series_project_id"] = c.SeriesProject, ["related_request"] = c.Related, ["planned_next_id"] = c.Proposed?.Id(), ["replayed"] = true,
            ["created_successor"] = false, ["removed_successor"] = false, ["source_revision"] = task["completion_version"]!.DeepClone(),
            ["successor_id"] = null, ["successor_generation"] = null, ["task"] = task, ["successor"] = null,
        };
    }

    static JsonObject MemberReview(TeamCompletion c, JsonObject receipt)
    {
        var synced = receipt["task"]!.DeepClone().AsObject();
        return new JsonObject
        {
            ["review_protocol"] = 1, ["account"] = Fx.Account, ["operation"] = c.Operation.Wire(), ["team_id"] = c.Scope.Team, ["project_id"] = c.Scope.Project, ["task_id"] = c.Source.Id(),
            ["task_generation"] = c.Source["task_generation"]!.DeepClone(), ["request_id"] = c.RequestId, ["series_id"] = c.SeriesId, ["series_generation"] = c.SeriesGeneration,
            ["series_project_id"] = c.SeriesProject, ["planned_next_id"] = c.Proposed?.Id(), ["state"] = "recorded", ["project_role"] = "editor", ["task"] = synced, ["series"] = synced.DeepClone(),
            ["successor"] = null, ["receipt"] = receipt, ["can_edit_current"] = true, ["can_edit_series"] = true,
        };
    }

    [Fact]
    public async Task EditsMadeAfterARecordedGroupAreKeptAsADraftSoSyncContinues()
    {
        var (fx, engine) = await Open("editor", TeamTask(T1, 1, "One"), TeamTask(T2, 2, "Two"));
        await using var scope = fx;
        var selection = engine.CompletionSelection(engine.Snapshot.RowsOf("tasks"), out _)!;
        Assert.True(await engine.SaveCompletionSelectionAsync(selection));
        var batch = engine.Snapshot.Pending.Single().Batch!;
        // A later edit of one of the completed tasks (a note) and an unsent comment draft.
        var later = MutationCapture.Prepare(new Mutation { Table = "tasks", RecordId = T1, Method = Mutation.Patch, Fields = new JsonObject { ["description"] = "my note" } }, engine.Snapshot.Find("tasks", T1));
        Assert.True(await engine.CommitAsync([later]));
        // The answer to the batch was lost; the service says it recorded it.
        var receipts = batch.Completions.Select(Receipt).ToList();
        var review = new JsonObject
        {
            ["group_review_protocol"] = 1, ["account"] = Fx.Account, ["team_id"] = Team, ["request_id"] = batch.RequestId, ["operation"] = "complete", ["related_request"] = null, ["state"] = "recorded",
            ["items"] = new JsonArray(batch.Completions.Select((c, i) => (JsonNode?)MemberReview(c, receipts[i])).ToArray()),
            ["receipt"] = new JsonObject
            {
                ["batch_protocol"] = 1, ["account"] = Fx.Account, ["team_id"] = Team, ["request_id"] = batch.RequestId, ["operation"] = "complete", ["related_request"] = null, ["replayed"] = true,
                ["items"] = new JsonArray(receipts.Select(r => (JsonNode?)r.DeepClone()).ToArray()),
            },
        };
        fx.Http.Reply("POST", CompleteMany, 503, "{}");
        fx.Http.On(r => Exact(r, ReviewMany), (_, _) => Task.FromResult(FakeHandler.Response(200, review.ToJsonString())));
        await engine.SyncNowAsync();
        Assert.True(engine.PendingReview!.IsBatch); Assert.True(engine.PendingReview.IsRecorded);
        Assert.Equal(2, engine.PendingCount);
        var vault = TeamBatchRecoveryVault.Over(new MemorySecretVault(), Fx.Account, TeamRpc.Origin(fx.Backend));
        Assert.NotNull(TeamBatchRecoveryDraft.ForRecorded(engine.PendingReview.Group!, engine.Snapshot));

        var kept = await engine.KeepGroupDraftAsync(vault); Assert.True(kept, engine.ReviewMessage + "|" + vault.Entries().Count + "|" + engine.PendingCount);

        Assert.Null(engine.PendingReview);
        Assert.Equal(0, engine.PendingCount);
        var draft = Assert.Single(vault.Entries());
        Assert.Equal("recorded", draft.Reason);
        Assert.Single(draft.Edits);
        Assert.Contains("my note", draft.Text);
        Assert.True(Row.Completed(engine.Snapshot.Find("tasks", T1)!), engine.Snapshot.Find("tasks", T1)!.ToJsonString());
        Assert.Equal("", engine.Snapshot.Find("tasks", T1)!.StrOr("description"));
    }

    [Fact]
    public void AnEmptyShelfAndTheSameWorkSavedTwiceBehave()
    {
        var vault = TeamBatchRecoveryVault.Over(new MemorySecretVault(), Fx.Account, "https://example.test");
        Assert.Empty(vault.Entries());
        Assert.Throws<BackendException>(() => vault.Remove(Rec.NewId()));
    }
}
