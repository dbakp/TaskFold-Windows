using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Shared builders for the completion tests, from the Mac's real SQL-output fixtures.</summary>
static class CompletionFixtures
{
    public const string Origin = "https://backend.example";

    public static TeamCompletion Command(JsonObject root, JsonObject body, bool undo, string? origin = null)
    {
        var scope = new TeamTaskEditScope(root.Str("account")!, origin ?? Origin, body.Str("team_id")!, body.Str("project_id")!);
        var related = body.Str(undo ? "undoes" : "redo_of");
        var source = body.Obj("record")!.Clone();
        var id = body.Str("request_id")!;
        var forecast = TeamCompletion.Complete(source, [source], scope, Wire.ParseInstant(body.Str("completed_at"))!.Value, body.Str("input_zone")!, undo ? related : id);
        var proposed = forecast.Proposed; if (proposed is not null) proposed["task_generation"] = body.Str("next_generation");
        return new TeamCompletion(id, scope, undo ? TeamCompletionOperation.Undo : TeamCompletionOperation.Complete, source, body.Str("completed_at")!, body.Str("input_zone")!,
            body.Str("series_id")!, body.Str("series_generation")!, body.Str("series_project_id")!, body.Str("next_generation")!, proposed, related);
    }

    public static (TeamCompletion Command, JsonObject Body, JsonObject Reply) Load(string mode = "complete")
    {
        var root = TeamFixtures.Load("team-completion-v1"); var prefix = mode == "complete" ? "" : mode + "_";
        var body = root.Obj(prefix + "body")!; var reply = root.Obj(prefix + "reply")!;
        return (Command(root, body, mode is "undo" or "kept"), body, reply);
    }

    public static (TeamCompletion Command, JsonObject Body, JsonObject Reply) Review(string file, string bodyKey, string replyKey)
    {
        var root = TeamFixtures.Load(file); var body = root.Obj(bodyKey)!;
        return (Command(root, body, bodyKey.StartsWith("undo")), body, root.Obj(replyKey)!);
    }

    public static Snapshot Local(TeamCompletion c)
    {
        var s = new Snapshot();
        s.Tables["tasks"] = [c.Source.Clone()];
        s.Tables["projects"] = [new JsonObject { ["id"] = c.Scope.Project }];
        return s;
    }
}

/// <summary>Ported from the Mac's TeamCompletionTests: body and receipt against actual SQL output, projection, review, cancellation and transport.</summary>
public class TeamCompletionTests
{
    [Fact]
    public void ForecastAndEnvelopeMatchActualSqlCompletion()
    {
        var (command, body, reply) = CompletionFixtures.Load();
        Assert.True(Rec.Same(body, command.Body()));
        Assert.True(Rec.Same(new JsonObject { ["_action"] = "complete", ["_body"] = body.Clone() }, command.Envelope()));
        var receipt = command.Receipt(reply);
        Assert.True(receipt.Created); Assert.True(Row.Completed(receipt.Task!));
        Assert.True(TeamCompletion.SameLocal(receipt.Successor!, command.Proposed!));
        Assert.True(Rec.Same(command.Source["attachments"], receipt.Successor!["attachments"]));
    }

    [Fact]
    public void UndoRedoAndKeptEnvelopesMatchActualSql()
    {
        var (undo, undoBody, undoReply) = CompletionFixtures.Load("undo");
        Assert.True(Rec.Same(undoBody, undo.Body()));
        var receipt = undo.Receipt(undoReply);
        Assert.True(receipt.Removed); Assert.False(Row.Completed(receipt.Task!)); Assert.Null(receipt.Successor);
        var (redo, redoBody, redoReply) = CompletionFixtures.Load("redo");
        Assert.True(Rec.Same(redoBody, redo.Body())); redo.Receipt(redoReply);
        Assert.Equal(redoBody.Str("redo_of"), redo.Related);
        var (kept, keptBody, keptReply) = CompletionFixtures.Load("kept");
        Assert.True(Rec.Same(keptBody, kept.Body())); kept.Receipt(keptReply);
    }

    [Fact]
    public void PersistedCommandKeepsClockGenerationAndNonce()
    {
        var (command, _, _) = CompletionFixtures.Load();
        var round = TeamCompletion.FromJson(Rec.ParseObject(Rec.Text(command.ToJson())))!;
        Assert.True(command.SameAs(round)); Assert.Equal(command.RequestId, round.RequestId);
        Assert.True(Rec.Same(command.Body(), round.Body()));
        Assert.Null(TeamCompletion.FromJson(new JsonObject()));
    }

    [Fact]
    public void LocalCompletionAppliesSourceAndSuccessorTogether()
    {
        var (command, _, _) = CompletionFixtures.Load(); var local = CompletionFixtures.Local(command);
        Assert.True(command.Apply(local));
        Assert.Equal(2, local.Rows("tasks").Count);
        Assert.True(Row.Completed(local.Find("tasks", command.Source.Id())!));
        var stale = CompletionFixtures.Local(command); stale.Rows("tasks")[0]["task_generation"] = Rec.NewId();
        var before = Rec.Text(stale.ToJson());
        Assert.False(command.Apply(stale)); Assert.Equal(before, Rec.Text(stale.ToJson()));
        var noProject = CompletionFixtures.Local(command); noProject.Tables["projects"] = [];
        Assert.False(command.Apply(noProject));
    }

    [Fact]
    public void ExistingOccurrenceIsNotLocallyDuplicated()
    {
        var (command, _, _) = CompletionFixtures.Load(); var local = CompletionFixtures.Local(command);
        var existing = command.Proposed!.Clone(); existing["task_generation"] = Rec.NewId(); existing["id"] = Rec.NewId(); local.Rows("tasks").Add(existing);
        Assert.True(command.Apply(local)); Assert.Equal(2, local.Rows("tasks").Count);
        Assert.Equal(existing.Id(), local.Rows("tasks").Last().Id());
    }

    [Fact]
    public void UndoProjectionRemovesOnlyTheUntouchedSuccessor()
    {
        var (command, _, _) = CompletionFixtures.Load(); var local = CompletionFixtures.Local(command);
        Assert.True(command.Apply(local));
        var undo = command.Inverse();
        Assert.True(undo.Apply(local));
        Assert.Single(local.Rows("tasks")); Assert.False(Row.Completed(local.Rows("tasks")[0]));
        Assert.Equal(2, Row.IntegerOf(local.Rows("tasks")[0]["completion_version"]));
        var edited = CompletionFixtures.Local(command); command.Apply(edited);
        var successor = edited.Rows("tasks").First(r => r.Id() == command.Proposed!.Id()); successor["title"] = "Edited by hand";
        Assert.True(undo.Apply(edited)); Assert.Equal(2, edited.Rows("tasks").Count);
    }

    [Fact]
    public void HistoryReferencesSentActionAndRedoUsesFreshGeneration()
    {
        var (command, _, _) = CompletionFixtures.Load(); var local = CompletionFixtures.Local(command);
        var undo = command.Inverse();
        Assert.Equal(command.RequestId, undo.Related);
        command.Apply(local);
        var actualUndo = undo.HistoryAction(local.Rows("tasks"));
        Assert.NotEqual(undo.RequestId, actualUndo.RequestId);
        undo.Apply(local);
        var redo = actualUndo.Inverse().HistoryAction(local.Rows("tasks"));
        Assert.Equal(TeamCompletionOperation.Complete, redo.Operation);
        Assert.NotEqual(command.RequestId, redo.RequestId); Assert.NotEqual(command.NextGeneration, redo.NextGeneration);
        Assert.Equal(2, Row.IntegerOf(redo.Source["completion_version"]));
        redo.Body();
    }

    [Fact]
    public void NonrecurringCompletionNeedsNoSuccessorOrParentLookup()
    {
        var (command, _, _) = CompletionFixtures.Load();
        var task = command.Source.Clone(); task["is_recurring"] = false; task["recurrence_pattern"] = null; task["recurrence_parent_id"] = null;
        var one = TeamCompletion.Complete(task, [], command.Scope, DateTimeOffset.Parse("2026-10-24T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture), "Europe/Copenhagen");
        Assert.Null(one.Proposed); Assert.Equal(task.Id(), one.SeriesId);
        Assert.Null(one.Body()["planned_next_id"]);
        var many = task.Clone(); many["is_recurring"] = true; many["recurrence_pattern"] = new JsonObject { ["type"] = "daily", ["interval"] = 1 }; many["recurrence_parent_id"] = Rec.NewId();
        Assert.ThrowsAny<BackendException>(() => TeamCompletion.Complete(many, [], command.Scope, DateTimeOffset.Parse("2026-10-24T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture), "Europe/Copenhagen"));
    }

    [Fact]
    public void MalformedCommandsAreRefused()
    {
        var (command, _, _) = CompletionFixtures.Load();
        var done = command.Source.Clone(); done["completed"] = true;
        Assert.ThrowsAny<BackendException>(() => TeamCompletion.Complete(done, [], command.Scope, DateTimeOffset.UtcNow, "Europe/Copenhagen"));
        Assert.ThrowsAny<BackendException>(() => TeamCompletion.Complete(command.Source, [], command.Scope, DateTimeOffset.UtcNow, "Not/AZone"));
        TeamCompletion With(Func<TeamCompletion, TeamCompletion> change) => change(command);
        Assert.ThrowsAny<BackendException>(() => With(c => new TeamCompletion(c.RequestId, c.Scope, TeamCompletionOperation.Undo, c.Source, c.CompletedAt, c.InputZone, c.SeriesId, c.SeriesGeneration, c.SeriesProject, c.NextGeneration, c.Proposed, null)).Body());
        Assert.ThrowsAny<BackendException>(() => With(c => new TeamCompletion("not-an-id", c.Scope, c.Operation, c.Source, c.CompletedAt, c.InputZone, c.SeriesId, c.SeriesGeneration, c.SeriesProject, c.NextGeneration, c.Proposed, c.Related)).Body());
        Assert.ThrowsAny<BackendException>(() => With(c => new TeamCompletion(c.RequestId, c.Scope with { RestoreRequest = Rec.NewId() }, c.Operation, c.Source, c.CompletedAt, c.InputZone, c.SeriesId, c.SeriesGeneration, c.SeriesProject, c.NextGeneration, c.Proposed, c.Related)).Body());
        Assert.ThrowsAny<BackendException>(() => With(c => new TeamCompletion(c.RequestId, c.Scope, c.Operation, c.Source, "yesterday", c.InputZone, c.SeriesId, c.SeriesGeneration, c.SeriesProject, c.NextGeneration, c.Proposed, c.Related)).Body());
        var other = command.Proposed!.Clone(); other["user_id"] = Rec.NewId();
        Assert.ThrowsAny<BackendException>(() => With(c => new TeamCompletion(c.RequestId, c.Scope, c.Operation, c.Source, c.CompletedAt, c.InputZone, c.SeriesId, c.SeriesGeneration, c.SeriesProject, c.NextGeneration, other, c.Related)).Body());
        var wrongOwner = command.Proposed!.Clone(); wrongOwner["source_metadata"] = new JsonObject { ["taskfold_recurrence_v1"] = new JsonObject { ["action_id"] = Rec.NewId() } };
        Assert.ThrowsAny<BackendException>(() => With(c => new TeamCompletion(c.RequestId, c.Scope, c.Operation, c.Source, c.CompletedAt, c.InputZone, c.SeriesId, c.SeriesGeneration, c.SeriesProject, c.NextGeneration, wrongOwner, c.Related)).Body());
    }

    [Fact]
    public void WrongAuthorityIdentityAndMalformedRepliesCannotAcknowledge()
    {
        var (command, _, reply) = CompletionFixtures.Load();
        foreach (var key in new[] { "team_id", "project_id", "task_id", "task_generation", "request_id", "series_id", "series_generation", "series_project_id" })
        { var bad = reply.Clone(); bad[key] = Rec.NewId(); Assert.ThrowsAny<BackendException>(() => command.Receipt(bad)); }
        foreach (var key in new[] { "protocol", "account", "operation", "replayed", "created_successor", "removed_successor", "source_revision", "related_request", "planned_next_id", "task", "successor" })
        { var bad = reply.Clone(); bad.Remove(key); Assert.ThrowsAny<BackendException>(() => command.Receipt(bad)); }
        var removed = reply.Clone(); removed["removed_successor"] = true; Assert.ThrowsAny<BackendException>(() => command.Receipt(removed));
        var foreign = reply.Clone(); foreign.Obj("task")!["project_id"] = Rec.NewId(); Assert.ThrowsAny<BackendException>(() => command.Receipt(foreign));
        var zero = reply.Clone(); zero["source_revision"] = 0; Assert.ThrowsAny<BackendException>(() => command.Receipt(zero));
        var generation = reply.Clone(); generation["successor_generation"] = Rec.NewId(); Assert.ThrowsAny<BackendException>(() => command.Receipt(generation));
    }

    [Fact]
    public void ReceiptInstallsTwoCurrentRowsAndProvisionalIsReplacedOnlyIfUntouched()
    {
        var (command, _, reply) = CompletionFixtures.Load(); var local = CompletionFixtures.Local(command); command.Apply(local);
        var rows = command.Acknowledged(local.Rows("tasks"), reply)!;
        Assert.Equal(2, rows.Count);
        Assert.True(Rec.Same(reply["task"], rows.First(r => r.Id() == command.Source.Id())));
        Assert.DoesNotContain(rows, r => r.ContainsKey("team_completion_reply"));
        var newer = local.Rows("tasks").Select(r => r.Clone()).ToList(); newer.First(r => r.Id() == command.Source.Id())["task_generation"] = Rec.NewId();
        Assert.Null(command.Acknowledged(newer, reply));
        Assert.Null(command.Acknowledged(local.Rows("tasks"), new JsonObject()));
    }

    // ---------------------------------------------------------------- review and cancellation

    [Fact]
    public void ActualSqlReviewAndNativeEnvelopeAgree()
    {
        var (command, body, reply) = CompletionFixtures.Review("team-completion-review-v1", "body", "recorded");
        var review = new TeamCompletion.ReviewResult(reply, command);
        Assert.True(Rec.Same(body, command.Body()));
        Assert.True(review.IsRecorded); Assert.True(Row.Completed(review.Task!)); Assert.Equal(TeamProjectRole.Editor, review.Role);
        Assert.Equal(command.Proposed!.Id(), review.Successor!.Id());
        var unrecorded = new TeamCompletion.ReviewResult(CompletionFixtures.Review("team-completion-review-v1", "body", "unrecorded").Reply, command);
        Assert.False(unrecorded.IsRecorded); Assert.False(unrecorded.IsCancelled);
        var (undo, _, undoReply) = CompletionFixtures.Review("team-completion-review-v1", "undo_body", "undo_review");
        Assert.NotNull(new TeamCompletion.ReviewResult(undoReply, undo).Task);
    }

    [Fact]
    public void ReviewMustMatchExactFrozenAuthorityAndRequest()
    {
        var (command, _, reply) = CompletionFixtures.Review("team-completion-review-v1", "body", "recorded");
        foreach (var key in new[] { "team_id", "project_id", "task_id", "task_generation", "request_id", "series_id", "series_generation", "series_project_id", "account", "operation" })
        { var bad = reply.Clone(); bad[key] = Rec.NewId(); Assert.ThrowsAny<BackendException>(() => new TeamCompletion.ReviewResult(bad, command)); }
        var protocol = reply.Clone(); protocol["review_protocol"] = 2; Assert.ThrowsAny<BackendException>(() => new TeamCompletion.ReviewResult(protocol, command));
        var role = reply.Clone(); role["project_role"] = "owner"; Assert.ThrowsAny<BackendException>(() => new TeamCompletion.ReviewResult(role, command));
        var state = reply.Clone(); state["state"] = "pending"; Assert.ThrowsAny<BackendException>(() => new TeamCompletion.ReviewResult(state, command));
        var replacement = reply.Clone(); replacement.Obj("task")!["task_generation"] = Rec.NewId(); Assert.ThrowsAny<BackendException>(() => new TeamCompletion.ReviewResult(replacement, command));
        var notReplayed = reply.Clone(); notReplayed.Obj("receipt")!["replayed"] = false; Assert.ThrowsAny<BackendException>(() => new TeamCompletion.ReviewResult(notReplayed, command));
        var flag = reply.Clone(); flag["can_edit_current"] = "yes"; Assert.ThrowsAny<BackendException>(() => new TeamCompletion.ReviewResult(flag, command));
    }

    [Fact]
    public void ActualSqlCancellationRestoresSyncedRowsAndUnrecordedReadDoesNot()
    {
        var (command, body, reply) = CompletionFixtures.Review("team-completion-cancellation-v1", "body", "cancelled");
        Assert.True(Rec.Same(body, command.Body()));
        var review = new TeamCompletion.ReviewResult(reply, command);
        var local = CompletionFixtures.Local(command); command.Apply(local);
        var result = review.Cancelling(local.Rows("tasks"))!;
        Assert.True(review.IsCancelled); Assert.False(review.IsRecorded);
        Assert.Single(result); Assert.True(Rec.Same(review.Task, result[0]));
        var unrecordedReply = reply.Clone(); unrecordedReply["state"] = "unrecorded";
        var unrecorded = new TeamCompletion.ReviewResult(unrecordedReply, command);
        Assert.True(unrecorded.CanRequestCancellation(local.Rows("tasks"))); Assert.Null(unrecorded.Cancelling(local.Rows("tasks")));
        var edited = local.Rows("tasks").Select(r => r.Clone()).ToList(); edited.First(r => r.Id() == command.Proposed!.Id())["title"] = "Mine";
        Assert.Null(review.Cancelling(edited));
        var (recCommand, _, recReply) = CompletionFixtures.Review("team-completion-cancellation-v1", "recorded_body", "recorded");
        var recorded = new TeamCompletion.ReviewResult(recReply, recCommand);
        Assert.True(recorded.IsRecorded); Assert.Null(recorded.Cancelling(CompletionFixtures.Local(recCommand).Rows("tasks")));
        var (undo, _, undoReply) = CompletionFixtures.Review("team-completion-cancellation-v1", "undo_body", "undo_cancelled");
        Assert.True(new TeamCompletion.ReviewResult(undoReply, undo).IsCancelled);
    }

    [Fact]
    public void CancelledCompletionOffersAFreshActionOnlyForAnEditor()
    {
        var (command, _, reply) = CompletionFixtures.Review("team-completion-cancellation-v1", "body", "cancelled");
        var open = reply.Clone(); open["can_edit_current"] = true; open["can_edit_series"] = true;
        var rebase = new TeamCompletion.ReviewResult(open, command).RebaseAction()!;
        Assert.NotNull(rebase.Completion); Assert.NotEqual(command.RequestId, rebase.Completion!.RequestId); rebase.Completion.Body();
        var viewer = open.Clone(); viewer["project_role"] = "viewer";
        Assert.Null(new TeamCompletion.ReviewResult(viewer, command).RebaseAction());
        var noEdit = open.Clone(); noEdit["can_edit_current"] = false;
        Assert.Null(new TeamCompletion.ReviewResult(noEdit, command).RebaseAction());
        var recordedReply = CompletionFixtures.Review("team-completion-review-v1", "body", "recorded");
        Assert.Null(new TeamCompletion.ReviewResult(recordedReply.Reply, recordedReply.Command).RebaseAction());
    }

    // ---------------------------------------------------------------- transport

    static Fx Signed(TeamCompletion c, out TeamCompletion bound)
    {
        var fx = new Fx();
        var proposed = c.Proposed?.Clone(); if (proposed is not null) proposed["user_id"] = Fx.Account;
        bound = new TeamCompletion(c.RequestId, c.Scope with { Account = Fx.Account, Origin = Fx.Host }, c.Operation, c.Source, c.CompletedAt, c.InputZone, c.SeriesId, c.SeriesGeneration, c.SeriesProject, c.NextGeneration, proposed, c.Related);
        return fx;
    }

    static JsonObject Accounted(JsonObject reply) { var r = reply.Clone(); r["account"] = Fx.Account; return r; }

    [Fact]
    public async Task SenderUsesOneRpcWithTheFrozenEnvelopeAndNoCache()
    {
        var (command, _, reply) = CompletionFixtures.Load();
        await using var fx = Signed(command, out var bound);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_complete_team_task", 200, Accounted(reply).ToJsonString());
        var receipt = await new TeamCompletionClient(fx.Backend).SendAsync(bound);
        Assert.True(receipt.Created);
        var request = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_complete_team_task").Single();
        Assert.True(Rec.Same(bound.Envelope(), request.Json));
        Assert.Equal("no-store", request.Header("Cache-Control"));
        Assert.Empty(fx.Http.Matching("PATCH", "/rest/v1/tasks"));
    }

    [Fact]
    public async Task SenderMapsFailuresTheWayTheMacDoes()
    {
        var (command, _, reply) = CompletionFixtures.Load();
        await using var fx = Signed(command, out var bound);
        var client = new TeamCompletionClient(fx.Backend);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_complete_team_task", 400, """{"code":"PT409","message":"x"}""", once: true);
        Assert.Equal(TeamCompletion.ConflictMessage, (await Assert.ThrowsAsync<BackendException>(() => client.SendAsync(bound))).Message);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_complete_team_task", 400, """{"message":"anything"}""", once: true);
        Assert.Equal(BackendErrorKind.Conflict, (await Assert.ThrowsAsync<BackendException>(() => client.SendAsync(bound))).Kind);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_complete_team_task", 503, "{}", once: true);
        var unconfirmed = await Assert.ThrowsAsync<BackendException>(() => client.SendAsync(bound));
        Assert.Equal(BackendErrorKind.Unconfirmed, unconfirmed.Kind); Assert.Equal(TeamCompletion.UnconfirmedMessage, unconfirmed.Message);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_complete_team_task", 200, "[]", once: true);
        await Assert.ThrowsAsync<BackendException>(() => client.SendAsync(bound));
        var wrong = Accounted(reply); wrong["request_id"] = Rec.NewId();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_complete_team_task", 200, wrong.ToJsonString(), once: true);
        Assert.Equal(TeamCompletion.InvalidMessage, (await Assert.ThrowsAsync<BackendException>(() => client.SendAsync(bound))).Message);
    }

    [Fact]
    public async Task MissingFunctionIsUnavailableAndAnOtherAccountOrServerIsCancelled()
    {
        var (command, _, _) = CompletionFixtures.Load();
        await using var fx = Signed(command, out var bound);
        var client = new TeamCompletionClient(fx.Backend);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_review_team_completion", 404, """{"code":"PGRST202","message":"none"}""");
        await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => client.ReviewAsync(bound));
        var foreign = new TeamCompletion(bound.RequestId, bound.Scope with { Account = Rec.NewId() }, bound.Operation, bound.Source, bound.CompletedAt, bound.InputZone, bound.SeriesId, bound.SeriesGeneration, bound.SeriesProject, bound.NextGeneration, bound.Proposed, bound.Related);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ReviewAsync(foreign));
        var elsewhere = new TeamCompletion(bound.RequestId, bound.Scope with { Origin = "https://other.example" }, bound.Operation, bound.Source, bound.CompletedAt, bound.InputZone, bound.SeriesId, bound.SeriesGeneration, bound.SeriesProject, bound.NextGeneration, bound.Proposed, bound.Related);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.CancelAsync(elsewhere));
        using (TeamFeatureFlags.Override(TeamFeatureFlags.Current with { TeamsEnabled = false }))
            await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => client.SendAsync(bound));
    }

    [Fact]
    public async Task ReviewAndCancelUseTheirOwnFunctionsAndErrorMapping()
    {
        var (command, _, reply) = CompletionFixtures.Review("team-completion-cancellation-v1", "body", "cancelled");
        await using var fx = Signed(command, out var bound);
        var client = new TeamCompletionClient(fx.Backend);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_cancel_team_completion", 200, Accounted(reply).ToJsonString(), once: true);
        var cancelled = await client.CancelAsync(bound);
        Assert.True(cancelled.IsCancelled);
        Assert.True(Rec.Same(bound.Envelope(), fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_cancel_team_completion").Single().Json));
        var unrecorded = Accounted(reply); unrecorded["state"] = "unrecorded";
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_cancel_team_completion", 200, unrecorded.ToJsonString(), once: true);
        await Assert.ThrowsAsync<BackendException>(() => client.CancelAsync(bound));
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_review_team_completion", 400, """{"code":"PT409"}""", once: true);
        Assert.Equal(TeamTaskEditScope.ConflictMessage, (await Assert.ThrowsAsync<BackendException>(() => client.ReviewAsync(bound))).Message);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_review_team_completion", 403, """{"code":"42501"}""", once: true);
        Assert.Equal(TeamCompletion.AccessMessage, (await Assert.ThrowsAsync<BackendException>(() => client.ReviewAsync(bound))).Message);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_review_team_completion", 400, """{"code":"XX000"}""", once: true);
        Assert.Equal(TeamTaskEditScope.InvalidMessage, (await Assert.ThrowsAsync<BackendException>(() => client.ReviewAsync(bound))).Message);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_review_team_completion", 400, """{"code":"28000"}""", once: true);
        Assert.Equal(BackendErrorKind.AuthRequired, (await Assert.ThrowsAsync<BackendException>(() => client.ReviewAsync(bound))).Kind);
    }
}
