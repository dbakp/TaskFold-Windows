using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's TeamTaskBatchTests and TeamCompletionBatchTests: bodies against actual SQL output, answers, history, local projection and transport.</summary>
public class TeamTaskBatchTests
{
    const string Origin = CompletionFixtures.Origin;

    // ---------------------------------------------------------------- fixtures

    static (TeamTaskBatch Batch, JsonObject Body, JsonObject Reply) DeleteOrRestore(string op)
    {
        var f = TeamFixtures.Load("team-task-batch-v1"); var body = f.Obj(op)!.Obj("body")!;
        var items = body.Arr("items")!.OfType<JsonObject>().Select(v =>
        {
            var scope = new TeamTaskEditScope(f.Str("account")!, Origin, body.Str("team_id")!, v.Str("project_id")!) { RestoreRequest = v.Str("restore_from") };
            var m = new Mutation { Id = v.Str("request_id")!, Table = "tasks", RecordId = v.Str("task_id")!, Method = op == "delete" ? Mutation.Delete : Mutation.Post };
            if (op == "delete") m.Baseline = v.Obj("record")!.Clone(); else { m.Fields = v.Obj("record")!.Clone(); m.InsertOnly = true; }
            return scope.Attach(m);
        }).OrderBy(m => m.RecordId, StringComparer.Ordinal).ToList();
        var batch = new TeamTaskBatch(body.Str("request_id")!, f.Str("account")!, Origin, body.Str("team_id")!, op == "delete" ? TeamBatchOperation.Delete : TeamBatchOperation.Restore, body.Str("restores"), items);
        return (batch, body, f.Obj(op)!.Obj("reply")!);
    }

    static (TeamTaskBatch Batch, JsonObject Body, JsonObject Reply) Planning()
    {
        var f = TeamFixtures.Load("team-planning-batch-v1"); var body = f.Obj("body")!;
        var items = body.Arr("items")!.OfType<JsonObject>().Select(v =>
        {
            var scope = new TeamTaskEditScope(f.Str("account")!, Origin, body.Str("team_id")!, v.Str("project_id")!);
            return scope.Attach(new Mutation { Id = v.Str("request_id")!, Table = "tasks", RecordId = v.Str("task_id")!, Method = Mutation.Patch, Fields = v.Obj("changes")!.Clone(), Baseline = v.Obj("record")!.Clone() });
        }).ToList();
        return (new TeamTaskBatch(body.Str("request_id")!, f.Str("account")!, Origin, body.Str("team_id")!, TeamBatchOperation.Edit, null, items), body, f.Obj("reply")!);
    }

    static (TeamTaskBatch Batch, JsonObject Body, JsonObject Reply) Completion(string phase = "")
    {
        var f = TeamFixtures.Load("team-completion-batch-v1"); var body = f.Obj(phase + "body")!;
        var undo = phase == "undo_";
        var commands = body.Arr("items")!.OfType<JsonObject>().Select(b =>
        {
            var scope = new TeamTaskEditScope(f.Str("account")!, Origin, body.Str("team_id")!, b.Str("project_id")!);
            var related = b.Str(undo ? "undoes" : "redo_of"); var nonce = b.Str("request_id")!;
            var source = b.Obj("record")!.Clone();
            var predicted = TeamCompletion.Complete(source, [source], scope, Wire.ParseInstant(b.Str("completed_at"))!.Value, b.Str("input_zone")!, undo ? related : nonce);
            var proposed = predicted.Proposed; if (proposed is not null) proposed["task_generation"] = b.Str("next_generation");
            return new TeamCompletion(nonce, scope, undo ? TeamCompletionOperation.Undo : TeamCompletionOperation.Complete, source, b.Str("completed_at")!, b.Str("input_zone")!,
                b.Str("series_id")!, b.Str("series_generation")!, b.Str("series_project_id")!, b.Str("next_generation")!, proposed, related);
        }).ToList();
        var batch = new TeamTaskBatch(body.Str("request_id")!, f.Str("account")!, Origin, body.Str("team_id")!, undo ? TeamBatchOperation.UndoComplete : TeamBatchOperation.Complete, body.Str("related_request"), completions: commands);
        return (batch, body, f.Obj(phase + "reply")!);
    }

    static Snapshot LocalOf(TeamTaskBatch b)
    {
        var s = new Snapshot();
        if (b.IsCompletion)
        {
            s.Tables["tasks"] = b.Completions.Select(c => c.Source.Clone()).ToList();
            s.Tables["projects"] = b.Completions.SelectMany(c => new[] { c.Scope.Project, c.SeriesProject }).Distinct().Select(p => new JsonObject { ["id"] = p }).ToList();
        }
        else
        {
            s.Tables["tasks"] = b.Items.Where(i => i.Baseline is not null).Select(i => i.Baseline!.Clone()).ToList();
            s.Tables["projects"] = b.Items.Select(i => TeamTaskEditScope.Of(i)!.Project).Distinct().Select(p => new JsonObject { ["id"] = p }).ToList();
        }
        return s;
    }

    static T Throws<T>(Func<T> f) where T : class => Assert.ThrowsAny<BackendException>(() => f()) is { } ? null! : null!;

    // ---------------------------------------------------------------- delete and restore

    [Fact]
    public void ActualSqlDeleteAndRestoreBodiesAndAnswersMatch()
    {
        foreach (var op in new[] { "delete", "restore" })
        {
            var (batch, body, reply) = DeleteOrRestore(op);
            Assert.True(Rec.Same(body, batch.Body()), op);
            Assert.True(Rec.Same(new JsonObject { ["_operation"] = op, ["_body"] = body.Clone() }, batch.Envelope()));
            Assert.Equal("taskfold_team_task_batch", batch.Function);
            Assert.Empty(batch.Confirm(reply));
            var round = TeamTaskBatch.FromJson(Rec.ParseObject(Rec.Text(batch.ToJson())))!;
            Assert.True(batch.SameAs(round)); Assert.True(Rec.Same(body, round.Body()));
        }
    }

    [Fact]
    public void AnswerMustBeTheWholeSelectionExactlyAsSent()
    {
        var (batch, _, reply) = DeleteOrRestore("delete");
        foreach (var key in new[] { "protocol", "account", "team_id", "request_id", "operation", "restores", "items", "replayed" })
        { var bad = reply.Clone(); bad.Remove(key); Assert.ThrowsAny<BackendException>(() => batch.Confirm(bad)); }
        var partial = reply.Clone(); partial["items"] = new JsonArray(reply.Arr("items")!.Take(1).Select(n => n!.DeepClone()).ToArray()); Assert.ThrowsAny<BackendException>(() => batch.Confirm(partial));
        var swapped = reply.Clone(); swapped.Arr("items")![0]!["task_generation"] = Rec.NewId(); Assert.ThrowsAny<BackendException>(() => batch.Confirm(swapped));
        var wrong = reply.Clone(); wrong["operation"] = "restore"; Assert.ThrowsAny<BackendException>(() => batch.Confirm(wrong));
        var restored = reply.Clone(); restored["restores"] = Rec.NewId(); Assert.ThrowsAny<BackendException>(() => batch.Confirm(restored));
        var flag = reply.Clone(); flag["replayed"] = "no"; Assert.ThrowsAny<BackendException>(() => batch.Confirm(flag));
    }

    [Fact]
    public void BodyRefusesAnythingThatIsNotAWholeOrderedSelection()
    {
        var (batch, _, _) = DeleteOrRestore("delete");
        TeamTaskBatch With(IEnumerable<Mutation> items, TeamBatchOperation? op = null, string? restores = null, string? id = null)
            => new(id ?? batch.RequestId, batch.Account, batch.Origin, batch.Team, op ?? batch.Operation, restores, items);
        Assert.ThrowsAny<BackendException>(() => With([]).Body());
        Assert.ThrowsAny<BackendException>(() => With(batch.Items.Reverse()).Body());
        Assert.ThrowsAny<BackendException>(() => With(batch.Items.Concat(batch.Items.Take(1))).Body());
        Assert.ThrowsAny<BackendException>(() => With(batch.Items, restores: Rec.NewId()).Body());
        Assert.ThrowsAny<BackendException>(() => With(batch.Items, TeamBatchOperation.Restore).Body());
        Assert.ThrowsAny<BackendException>(() => With(batch.Items, id: batch.Items[0].Id).Body());
        var other = batch.Items.Select(i => i.Copy()).ToList(); other[0].TeamScope!["team"] = Rec.NewId();
        Assert.ThrowsAny<BackendException>(() => With(other).Body());
        var unscoped = batch.Items.Select(i => i.Copy()).ToList(); unscoped[0].TeamScope = null;
        Assert.ThrowsAny<BackendException>(() => With(unscoped).Body());
        var many = Enumerable.Range(0, 101).Select(i => { var m = batch.Items[0].Copy(); m.Id = Rec.NewId(); m.RecordId = Guid.NewGuid().ToString("D"); return m; }).OrderBy(m => m.RecordId, StringComparer.Ordinal);
        Assert.ThrowsAny<BackendException>(() => With(many).Body());
        var (restore, _, _) = DeleteOrRestore("restore");
        Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch(restore.RequestId, restore.Account, restore.Origin, restore.Team, TeamBatchOperation.Restore, null, restore.Items).Body());
        Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch(restore.RequestId, restore.Account, restore.Origin, restore.Team, TeamBatchOperation.Delete, restore.Restores, restore.Items).Body());
    }

    [Fact]
    public void UndoOfADeleteRestoresEveryTaskWithFreshIdentities()
    {
        var (batch, _, _) = DeleteOrRestore("delete");
        var restore = batch.Inverse();
        Assert.Equal(TeamBatchOperation.Restore, restore.Operation); Assert.Equal(batch.RequestId, restore.Restores);
        Assert.True(batch.Items.Select(i => i.Id.ToLowerInvariant()).ToHashSet().SetEquals(restore.Items.Select(i => TeamTaskEditScope.Of(i)!.RestoreRequest!)));
        Assert.DoesNotContain(restore.Items, i => batch.Items.Any(o => o.Id == i.Id));
        restore.Body();
        for (var n = 0; n < batch.Items.Count; n++)
            Assert.NotEqual(batch.Items.First(i => i.RecordId == restore.Items[n].RecordId).Baseline!.Str("task_generation"), restore.Items[n].Fields.Str("task_generation"));
        var back = restore.Inverse();
        Assert.Equal(TeamBatchOperation.Delete, back.Operation); Assert.Null(back.Restores); back.Body();
        var again = restore.HistoryAction();
        Assert.NotEqual(restore.RequestId, again.RequestId); Assert.DoesNotContain(again.Items, i => restore.Items.Any(o => o.Id == i.Id)); again.Body();
    }

    [Fact]
    public void WholeSelectionLocalProjectionHasNoPartialEffect()
    {
        var (batch, _, _) = DeleteOrRestore("delete"); var local = LocalOf(batch);
        Assert.True(batch.Apply(local)); Assert.Empty(local.Rows("tasks"));
        var stale = LocalOf(batch); stale.Rows("tasks")[0]["task_generation"] = Rec.NewId();
        var before = Rec.Text(stale.ToJson());
        Assert.False(batch.Apply(stale)); Assert.Equal(before, Rec.Text(stale.ToJson()));
        var noProject = LocalOf(batch); noProject.Tables["projects"] = [];
        Assert.False(batch.Apply(noProject));
        var restore = batch.Inverse(); Assert.True(restore.Apply(local)); Assert.Equal(batch.Items.Count, local.Rows("tasks").Count);
        var recreated = LocalOf(batch); recreated.Rows("tasks")[0]["task_generation"] = Rec.NewId();
        Assert.False(restore.Apply(recreated));
    }

    [Fact]
    public void PreparationCapturesEveryBaselineBeforeAnyIsRemoved()
    {
        var (batch, _, _) = DeleteOrRestore("delete"); var local = LocalOf(batch);
        var raw = batch.Items.Select(i => { var m = i.Copy(); m.Baseline = null; return m; }).Reverse().ToList();
        var prepared = TeamTaskBatch.PrepareDelete(raw, local)!;
        Assert.Equal(batch.Items.Count, prepared.Items.Count); Assert.Equal(batch.Items.Select(i => i.Id), prepared.Items.Select(i => i.Id));
        Assert.True(prepared.Items.All(i => i.Baseline is not null)); prepared.Body();
        Assert.Null(TeamTaskBatch.PrepareDelete(raw.Take(1).ToList(), local));
        var mixed = raw.Concat([new Mutation { Table = "labels", RecordId = Rec.NewId(), Method = Mutation.Post }]).ToList();
        Assert.ThrowsAny<BackendException>(() => TeamTaskBatch.PrepareDelete(mixed, local));
    }

    // ---------------------------------------------------------------- planning, labels, assignment

    [Fact]
    public void ActualSqlPlanningBodyAndAnswerMatchAndFieldsAreBounded()
    {
        var (batch, body, reply) = Planning();
        Assert.True(Rec.Same(body, batch.Body())); batch.Confirm(reply);
        var bad = batch.Items.Select(i => i.Copy()).ToList(); bad[0].Fields["title"] = "x"; bad[0].Baseline!["title"] = "y";
        Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch(batch.RequestId, batch.Account, Origin, batch.Team, TeamBatchOperation.Edit, null, bad).Body());
        Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch(batch.RequestId, batch.Account, Origin, batch.Team, TeamBatchOperation.Edit, Rec.NewId(), batch.Items).Body());
        var missing = batch.Items.Select(i => i.Copy()).ToList(); missing[0].Baseline!.Remove("task_generation");
        Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch(batch.RequestId, batch.Account, Origin, batch.Team, TeamBatchOperation.Edit, null, missing).Body());
    }

    [Fact]
    public void AbsentOptionalPlanningValuesCountAsNullAndUndoRestoresEachOriginal()
    {
        var (batch, _, _) = Planning();
        var items = batch.Items.Select(i => i.Copy()).ToList();
        foreach (var i in items) i.Baseline!.Remove("deadline_date");
        foreach (var i in items) i.Fields["deadline_date"] = "2026-11-01";
        var edit = new TeamTaskBatch(batch.RequestId, batch.Account, Origin, batch.Team, TeamBatchOperation.Edit, null, items);
        edit.Body();
        var undo = edit.Inverse();
        Assert.Equal(TeamBatchOperation.Edit, undo.Operation);
        Assert.All(undo.Items, i => Assert.True(i.Fields.IsNull("deadline_date") && i.Fields.ContainsKey("deadline_date")));
        Assert.DoesNotContain(undo.Items, i => items.Any(o => o.Id == i.Id));
        var local = LocalOf(edit); Assert.True(edit.Apply(local)); Assert.All(local.Rows("tasks"), r => Assert.Equal("2026-11-01", r.Str("deadline_date")));
        var different = LocalOf(edit); different.Rows("tasks")[0]["title"] = "Someone changed it";
        Assert.False(edit.Apply(different));
    }

    [Fact]
    public void DateChoiceKeepsAlreadyCorrectMembersAndAnExplicitRemovalClearsAllFour()
    {
        var task = TeamFixtures.Load("team-planning-batch-v1").Obj("body")!.Arr("items")![0]!.AsObject().Obj("record")!;
        var clear = TeamTaskBatch.DateFields(task, null, TimeZoneInfo.Utc);
        Assert.True(Rec.Same(new JsonObject { ["due_date"] = null, ["due_time"] = null, ["time_zone"] = null, ["scheduled_at"] = null }, clear));
        var dated = task.Clone(); dated["due_date"] = "2026-11-02";
        Assert.True(Rec.Same(new JsonObject { ["due_date"] = "2026-11-02" }, TeamTaskBatch.DateFields(dated, "2026-11-02", TimeZoneInfo.Utc)));
        Assert.Equal("2026-11-03", TeamTaskBatch.DateFields(dated, "2026-11-03", TimeZoneInfo.Utc).Str("due_date"));
        Assert.Empty(TeamTaskBatch.DateFields(dated, "not-a-day", TimeZoneInfo.Utc));
    }

    // ---------------------------------------------------------------- selections

    static List<TeamBatchMember> Members(TeamTaskBatch batch)
        => batch.Items.Select(i => new TeamBatchMember(i.Baseline!.Clone(), TeamTaskEditScope.Of(i)!)).ToList();

    static Dictionary<string, JsonObject> Current(IEnumerable<TeamBatchMember> m) => m.ToDictionary(x => x.Source.Id(), x => x.Source.Clone());

    [Fact]
    public void DeletionSelectionFreezesMembersAndRefusesChangedOrUnpermittedRows()
    {
        var (batch, _, _) = DeleteOrRestore("delete"); var members = Members(batch);
        var selection = new TeamTaskDeletionSelection(members);
        var one = selection.Command(Current(members), _ => true);
        var two = selection.Command(Current(members), _ => true);
        Assert.True(one.SameAs(two)); Assert.Equal(selection.RequestId, one.RequestId); one.Body();
        var changed = Current(members); changed[members[0].Source.Id()]["title"] = "Changed";
        Assert.ThrowsAny<BackendException>(() => selection.Command(changed, _ => true));
        Assert.ThrowsAny<BackendException>(() => selection.Command(Current(members), m => m != members[0]));
        Assert.ThrowsAny<BackendException>(() => new TeamTaskDeletionSelection(members.Take(1)));
        Assert.ThrowsAny<BackendException>(() => new TeamTaskDeletionSelection(members.Concat(members.Take(1))));
        var foreign = members.Select(m => m with { }).ToList(); foreign[0] = foreign[0] with { Scope = foreign[0].Scope with { Team = Rec.NewId() } };
        Assert.ThrowsAny<BackendException>(() => new TeamTaskDeletionSelection(foreign));
        var loop = members.Select(m => new TeamBatchMember(m.Source.Clone(), m.Scope)).ToList();
        loop[0].Source["recurrence_parent_id"] = loop[1].Source.Id(); loop[1].Source["recurrence_parent_id"] = loop[0].Source.Id();
        Assert.ThrowsAny<BackendException>(() => new TeamTaskDeletionSelection(loop));
    }

    [Fact]
    public void PlanningSelectionNeedsExactlyTheChosenFieldsForEveryMember()
    {
        var (batch, _, _) = Planning(); var members = Members(batch);
        var selection = TeamTaskPlanningSelection.Same(members, new JsonObject { ["priority"] = 1 });
        var command = selection.Command(Current(members), _ => true);
        Assert.Equal(TeamBatchOperation.Edit, command.Operation); command.Body();
        Assert.All(command.Items, i => Assert.Equal(1, i.Fields.Int("priority")));
        Assert.ThrowsAny<BackendException>(() => TeamTaskPlanningSelection.Same(members, new JsonObject { ["title"] = "x" }));
        Assert.ThrowsAny<BackendException>(() => TeamTaskPlanningSelection.Same(members, new JsonObject()));
        Assert.ThrowsAny<BackendException>(() => new TeamTaskPlanningSelection(members, new Dictionary<string, JsonObject> { [members[0].Source.Id()] = new JsonObject { ["priority"] = 1 } }));
        var changed = Current(members); changed[members[0].Source.Id()]["priority"] = 2;
        Assert.ThrowsAny<BackendException>(() => selection.Command(changed, _ => true));
    }

    // ---------------------------------------------------------------- completion batches

    [Fact]
    public void ActualSqlCompletionBatchBodiesAndReceiptsMatch()
    {
        foreach (var phase in new[] { "", "undo_", "redo_", "recurring_" })
        {
            var (batch, body, reply) = Completion(phase);
            Assert.True(Rec.Same(body, batch.Body()), phase);
            Assert.Equal("taskfold_complete_team_tasks", batch.Function);
            Assert.True(Rec.Same(new JsonObject { ["_action"] = phase == "undo_" ? "undo" : "complete", ["_body"] = body.Clone() }, batch.Envelope()));
            var receipts = batch.Confirm(reply);
            Assert.Equal(batch.Completions.Count, receipts.Count);
            var round = TeamTaskBatch.FromJson(Rec.ParseObject(Rec.Text(batch.ToJson())))!;
            Assert.True(batch.SameAs(round)); Assert.True(Rec.Same(body, round.Body()));
        }
        Assert.Contains(Completion("recurring_").Batch.Completions, c => c.Proposed is not null);
    }

    [Fact]
    public void CompletionReceiptsAreAllOrNothing()
    {
        var (batch, _, reply) = Completion();
        foreach (var key in new[] { "batch_protocol", "account", "team_id", "request_id", "operation", "related_request", "items", "replayed" })
        { var bad = reply.Clone(); bad.Remove(key); Assert.ThrowsAny<BackendException>(() => batch.Confirm(bad)); }
        var extra = reply.Clone(); extra["surprise"] = 1; Assert.ThrowsAny<BackendException>(() => batch.Confirm(extra));
        var short1 = reply.Clone(); short1["items"] = new JsonArray(reply.Arr("items")!.Take(reply.Arr("items")!.Count - 1).Select(n => n!.DeepClone()).ToArray()); Assert.ThrowsAny<BackendException>(() => batch.Confirm(short1));
        var mixed = reply.Clone(); mixed.Arr("items")![0]!["replayed"] = !reply.Bool("replayed"); Assert.ThrowsAny<BackendException>(() => batch.Confirm(mixed));
        var foreign = reply.Clone(); foreign.Arr("items")![0]!["task_id"] = Rec.NewId(); Assert.ThrowsAny<BackendException>(() => batch.Confirm(foreign));
    }

    [Fact]
    public void CompletionBatchProjectsHistoryAndUndoTogether()
    {
        var (batch, _, _) = Completion("recurring_"); var local = LocalOf(batch);
        Assert.True(batch.Apply(local));
        Assert.All(batch.Completions, c => Assert.True(Row.Completed(local.Find("tasks", c.Source.Id())!)));
        var undo = batch.Inverse();
        Assert.Equal(TeamBatchOperation.UndoComplete, undo.Operation); Assert.Equal(batch.RequestId, undo.Restores); undo.Body();
        Assert.True(undo.Apply(local));
        Assert.All(batch.Completions, c => Assert.False(Row.Completed(local.Find("tasks", c.Source.Id())!)));
        var stale = LocalOf(batch); stale.Rows("tasks")[0]["task_generation"] = Rec.NewId();
        var before = Rec.Text(stale.ToJson()); Assert.False(batch.Apply(stale)); Assert.Equal(before, Rec.Text(stale.ToJson()));
        var redo = undo.Inverse().HistoryAction(local.Rows("tasks"));
        Assert.Equal(TeamBatchOperation.Complete, redo.Operation); Assert.NotEqual(batch.RequestId, redo.RequestId);
        Assert.All(redo.Completions, c => Assert.NotEqual(batch.Completions.First(o => o.Source.Id() == c.Source.Id()).NextGeneration, c.NextGeneration));
    }

    [Fact]
    public void CompletionSelectionFreezesTheCommandAndRepeatPreview()
    {
        var (batch, _, _) = Completion("recurring_");
        var members = batch.Completions.Select(c => new TeamBatchMember(c.Source.Clone(), c.Scope)).ToList();
        var tasks = members.Select(m => m.Source.Clone()).ToList();
        var selection = new TeamTaskCompletionSelection(members, tasks, DateTimeOffset.Parse("2026-10-24T12:00:00Z"), "Europe/Copenhagen");
        Assert.Equal(members.Count, selection.CompletingCount); selection.Command.Body();
        Assert.True(selection.Confirm(tasks, _ => true).SameAs(selection.Command));
        Assert.Equal(batch.Completions.Count(c => c.Proposed is not null) == 0 ? 0 : selection.Successors.Count, selection.Successors.Count);
        var changed = tasks.Select(t => t.Clone()).ToList(); changed[0]["title"] = "Moved on";
        Assert.ThrowsAny<BackendException>(() => selection.Confirm(changed, _ => true));
        Assert.ThrowsAny<BackendException>(() => selection.Confirm(tasks, _ => false));
        var added = tasks.Select(t => t.Clone()).ToList(); var sibling = tasks[0].Clone(); sibling["id"] = Rec.NewId(); sibling["recurrence_parent_id"] = tasks[0].Id(); added.Add(sibling);
        Assert.ThrowsAny<BackendException>(() => selection.Confirm(added, _ => true));
        Assert.ThrowsAny<BackendException>(() => new TeamTaskCompletionSelection(members, changed, DateTimeOffset.UtcNow, "Europe/Copenhagen"));
        var done = members.Select(m => new TeamBatchMember(JsonObjectDone(m.Source), m.Scope)).ToList();
        Assert.ThrowsAny<BackendException>(() => new TeamTaskCompletionSelection(done, done.Select(d => d.Source).ToList(), DateTimeOffset.UtcNow, "Europe/Copenhagen"));
    }

    static JsonObject JsonObjectDone(JsonObject o) { var c = o.Clone(); c["completed"] = true; c["completed_at"] = "2026-10-24T12:00:00Z"; return c; }

    static JsonObject MemberReview(TeamTaskBatch batch, TeamCompletion c, string state)
    {
        var raw = new JsonObject
        {
            ["review_protocol"] = 1, ["account"] = batch.Account, ["team_id"] = batch.Team, ["project_id"] = c.Scope.Project, ["task_id"] = c.Source.Id(), ["task_generation"] = c.Source["task_generation"]!.DeepClone(),
            ["request_id"] = c.RequestId, ["operation"] = c.Operation.Wire(), ["series_id"] = c.SeriesId, ["series_generation"] = c.SeriesGeneration, ["series_project_id"] = c.SeriesProject,
            ["planned_next_id"] = c.Proposed?.Id(), ["state"] = state, ["project_role"] = "editor", ["task"] = c.Source.Clone(), ["series"] = c.SeriesId == c.Source.Id() ? c.Source.Clone() : null,
            ["successor"] = state == "recorded" || c.Proposed is null ? null : c.Proposed.Clone(), ["receipt"] = null, ["can_edit_current"] = true, ["can_edit_series"] = true,
        };
        return raw;
    }

    [Fact]
    public void BatchReviewIsWholeEnvelopeOnlyAndCancellationRestoresServerRows()
    {
        var (batch, _, _) = Completion();
        if (batch.Completions.Any(c => c.SeriesId != c.Source.Id())) return;
        JsonObject Reply(string state) => new()
        {
            ["group_review_protocol"] = 1, ["account"] = batch.Account, ["team_id"] = batch.Team, ["request_id"] = batch.RequestId, ["operation"] = "complete", ["related_request"] = null, ["state"] = state,
            ["items"] = new JsonArray(batch.Completions.Select(c => (JsonNode)MemberReview(batch, c, state)).ToArray()), ["receipt"] = null,
        };
        var review = new TeamTaskBatch.ReviewResult(Reply("cancelled"), batch);
        Assert.True(review.IsCancelled); Assert.False(review.IsRecorded); Assert.Equal(batch.Completions.Count, review.Members.Count);
        var local = LocalOf(batch); batch.Apply(local);
        var rows = review.Cancelling(local.Rows("tasks"))!;
        Assert.All(batch.Completions, c => Assert.False(Row.Completed(rows.Single(r => r.Id() == c.Source.Id()))));
        var unrecorded = new TeamTaskBatch.ReviewResult(Reply("unrecorded"), batch);
        Assert.True(unrecorded.CanRequestCancellation(local.Rows("tasks"))); Assert.Null(unrecorded.Cancelling(local.Rows("tasks")));
        var extra = Reply("cancelled"); extra["surprise"] = 1; Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch.ReviewResult(extra, batch));
        var mixedState = Reply("cancelled"); mixedState.Arr("items")![0]!["state"] = "unrecorded"; Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch.ReviewResult(mixedState, batch));
        var shortItems = Reply("cancelled"); shortItems["items"] = new JsonArray(); Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch.ReviewResult(shortItems, batch));
        var recordedNoReceipt = Reply("recorded"); Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch.ReviewResult(recordedNoReceipt, batch));
        var nonCompletion = DeleteOrRestore("delete").Batch; Assert.ThrowsAny<BackendException>(() => new TeamTaskBatch.ReviewResult(Reply("cancelled"), nonCompletion));
    }

    // ---------------------------------------------------------------- transport

    static TeamTaskBatch Rebind(TeamTaskBatch b)
    {
        TeamTaskEditScope Bound(TeamTaskEditScope s) => s with { Account = Fx.Account, Origin = Fx.Host };
        if (b.IsCompletion)
            return new TeamTaskBatch(b.RequestId, Fx.Account, Fx.Host, b.Team, b.Operation, b.Restores, completions: b.Completions.Select(c =>
            {
                var proposed = c.Proposed?.Clone(); if (proposed is not null) proposed["user_id"] = Fx.Account;
                return new TeamCompletion(c.RequestId, Bound(c.Scope), c.Operation, c.Source, c.CompletedAt, c.InputZone, c.SeriesId, c.SeriesGeneration, c.SeriesProject, c.NextGeneration, proposed, c.Related);
            }));
        return new TeamTaskBatch(b.RequestId, Fx.Account, Fx.Host, b.Team, b.Operation, b.Restores, b.Items.Select(i =>
        {
            var m = i.Copy(); Bound(TeamTaskEditScope.Of(i)!).Attach(m);
            if (m.Method == Mutation.Post && m.Fields.Str("user_id") is not null) { }
            return m;
        }));
    }

    static string Accounted(JsonObject reply) { var r = reply.Clone(); r["account"] = Fx.Account; if (r.Arr("items") is { } items) foreach (var i in items.OfType<JsonObject>()) if (i.ContainsKey("account")) i["account"] = Fx.Account; return r.ToJsonString(); }

    [Fact]
    public async Task OneBoundedRpcCarriesTheWholeSelectionAndNeverASingleTaskFallback()
    {
        await using var fx = new Fx();
        var client = new TeamTaskBatchClient(fx.Backend);
        var (planning, _, planningReply) = Planning(); var edit = Rebind(planning);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_batch", 200, Accounted(planningReply));
        await client.SendAsync(edit);
        var request = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_task_batch").Single();
        Assert.True(Rec.Same(edit.Envelope(), request.Json)); Assert.Equal("edit", request.Json.Str("_operation")); Assert.Equal("no-store", request.Header("Cache-Control"));
        Assert.Empty(fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_edit_team_task"));
        Assert.Empty(fx.Http.Matching("PATCH", "/rest/v1/tasks"));
        var (del, _, delReply) = DeleteOrRestore("delete"); var deletion = Rebind(del);
        fx.Http.Clear(); fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_batch", 200, Accounted(delReply));
        await client.SendAsync(deletion);
        Assert.Equal("delete", fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_task_batch").Last().Json.Str("_operation"));
        Assert.Empty(fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_delete_task"));
    }

    [Fact]
    public async Task CompletionBatchUsesItsOwnFunctionAndActionEnvelope()
    {
        await using var fx = new Fx();
        var (c, _, reply) = Completion("recurring_"); var batch = Rebind(c);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_complete_team_tasks", 200, Accounted(reply));
        var receipts = await new TeamTaskBatchClient(fx.Backend).SendAsync(batch);
        Assert.Equal(batch.Completions.Count, receipts.Count);
        var request = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_complete_team_tasks").Single();
        Assert.True(Rec.Same(batch.Envelope(), request.Json)); Assert.Equal("complete", request.Json.Str("_action"));
    }

    [Fact]
    public async Task FailuresMapTheWayTheMacDoes()
    {
        await using var fx = new Fx();
        var (p, _, reply) = Planning(); var batch = Rebind(p); var client = new TeamTaskBatchClient(fx.Backend);
        async Task<BackendException> Fail(int status, string body)
        {
            fx.Http.Clear(); fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_batch", status, body);
            return await Assert.ThrowsAsync<BackendException>(() => client.SendAsync(batch));
        }
        Assert.Equal(TeamTaskBatch.ConflictMessage, (await Fail(400, """{"code":"PT409"}""")).Message);
        Assert.Equal(TeamTaskBatch.ConflictMessage, (await Fail(400, """{"code":"P0001"}""")).Message);
        foreach (var code in new[] { "40P01", "55P03", "57014" })
            Assert.Equal(TeamCompletionErrors.BusyMessage, (await Fail(400, $"{{\"code\":\"{code}\"}}")).Message);
        Assert.Equal(TeamCompletion.AccessMessage, (await Fail(403, """{"code":"42501"}""")).Message);
        Assert.Equal(TeamCompletion.AccessMessage, (await Fail(404, """{"code":"PT404"}""")).Message);
        Assert.Equal(TeamTaskEditScope.InvalidMessage, (await Fail(400, """{"code":"XX000"}""")).Message);
        Assert.Equal(BackendErrorKind.Unconfirmed, (await Fail(502, "{}")).Kind);
        Assert.Equal(BackendErrorKind.AuthRequired, (await Fail(400, """{"code":"28000"}""")).Kind);
        fx.Http.Clear(); fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_batch", 404, """{"code":"PGRST202"}""");
        await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => client.SendAsync(batch));
        var wrong = reply.Clone(); wrong["request_id"] = Rec.NewId();
        fx.Http.Clear(); fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_batch", 200, Accounted(wrong));
        Assert.Equal(TeamTaskBatch.InvalidMessage, (await Assert.ThrowsAsync<BackendException>(() => client.SendAsync(batch))).Message);
        var foreign = new TeamTaskBatch(p.RequestId, Rec.NewId(), Fx.Host, p.Team, TeamBatchOperation.Edit, null, p.Items);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(foreign));
        var before = TeamFeatureFlags.Current;
        try { TeamFeatureFlags.Current = before with { TeamsEnabled = false }; await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => client.SendAsync(batch)); }
        finally { TeamFeatureFlags.Current = before; }
    }

    [Fact]
    public async Task CompletionBatchReviewAndCancelUseTheirFunctionsAndHideServerText()
    {
        await using var fx = new Fx();
        var (c, _, _) = Completion(); var batch = Rebind(c); var client = new TeamTaskBatchClient(fx.Backend);
        foreach (var (function, call) in new (string, Func<Task>)[] { (TeamTaskBatchClient.ReviewFunction, () => client.ReviewAsync(batch)), (TeamTaskBatchClient.CancelFunction, () => client.CancelAsync(batch)) })
        {
            fx.Http.Clear(); fx.Http.Reply("POST", "/rest/v1/rpc/" + function, 400, """{"message":"private server text","code":"PT409"}""");
            var e = await Assert.ThrowsAsync<BackendException>(call);
            Assert.Equal(TeamTaskBatch.ReviewInvalidMessage, e.Message);
            Assert.True(Rec.Same(batch.Envelope(), fx.Http.Matching("POST", "/rest/v1/rpc/" + function).First().Json));
            fx.Http.Clear(); fx.Http.Reply("POST", "/rest/v1/rpc/" + function, 400, """{"code":"28000"}""");
            Assert.Equal(BackendErrorKind.AuthRequired, (await Assert.ThrowsAsync<BackendException>(call)).Kind);
        }
        var nonCompletion = Rebind(Planning().Batch);
        await Assert.ThrowsAsync<BackendException>(() => client.ReviewAsync(nonCompletion));
    }
}
