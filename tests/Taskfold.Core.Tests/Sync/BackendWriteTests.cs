using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Taskfold.Core.Tests;

public class BackendWriteTests
{
    const string InsertOnly = "handling=strict,resolution=ignore-duplicates,missing=default,return=representation";
    const string Upsert = "resolution=merge-duplicates,return=representation";

    static Mutation NewTaskMutation(string title = "Buy milk", string? project = "p1")
    {
        var row = MutationCapture.NewTask(Fx.Account, project);
        row["title"] = title;
        return MutationCapture.ForSave("tasks", row, null)!;
    }

    // ------------------------------------------------------------------ tasks

    [Fact]
    public async Task ANewTaskIsAnInsertOnlyPostWithTheExactHeadersAndBody()
    {
        await using var fx = new Fx();
        var m = NewTaskMutation();
        fx.Http.On(r => r.Is("POST", "/rest/v1/tasks"), (r, _) => Task.FromResult(FakeHandler.Response(200, "[" + r.Body + "]")));

        var saved = await fx.Backend.SendAsync(m);

        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("POST", r.Method.Method);
        Assert.Equal("https://example.test/rest/v1/tasks?on_conflict=id", r.Url);
        Assert.Equal(InsertOnly, r.Header("Prefer"));
        Assert.Equal("anon-key", r.Header("apikey"));
        Assert.Equal("Bearer access-1", r.Header("Authorization"));
        Assert.Equal("application/json", r.Header("Content-Type"));
        var body = r.Json;
        Assert.Equal(m.RecordId, body.Id());
        Assert.Equal(m.Id.ToLowerInvariant(), body.Str("task_generation"));
        Assert.Equal(0, body.Long("completion_version"));
        Assert.Equal("Buy milk", body.Str("title"));
        Assert.Equal(Fx.Account, body.Str("user_id"));
        Assert.False(body.ContainsKey("subtasks"));
        Assert.Equal(m.RecordId, saved!.Id());
    }

    [Fact]
    public async Task AnInsertThatIgnoredADuplicateIsVerifiedWithAReadOfTheSameOwner()
    {
        await using var fx = new Fx();
        var m = NewTaskMutation();
        var existing = m.Fields.Clone();
        fx.Http.Reply("POST", "/rest/v1/tasks?on_conflict=id", 201, "[]");
        fx.Http.Reply("GET", "/rest/v1/tasks?id=eq.", 200, "[" + existing.ToJsonString() + "]");

        var saved = await fx.Backend.SendAsync(m);

        Assert.Equal(m.RecordId, saved!.Id());
        var check = fx.Http.Matching("GET", "/rest/v1/tasks").Single();
        Assert.Equal($"/rest/v1/tasks?id=eq.{Backend.Escape(m.RecordId)}&user_id=eq.{Backend.Escape(Fx.Account)}&select=*", check.Path);
    }

    [Fact]
    public async Task AnInsertThatCannotBeConfirmedStaysUnconfirmed()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/rest/v1/tasks", 201, "[]");
        fx.Http.Reply("GET", "/rest/v1/tasks", 200, "[]");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(NewTaskMutation()));
        Assert.Equal(BackendErrorKind.Unconfirmed, e.Kind);
        Assert.True(e.IsTransient);
    }

    [Fact]
    public async Task ADuplicateOwnedBySomeoneElseIsNotConfirmed()
    {
        await using var fx = new Fx();
        var m = NewTaskMutation();
        var foreign = m.Fields.Clone(); foreign["user_id"] = "someone-else";
        fx.Http.Reply("POST", "/rest/v1/tasks", 201, "[]");
        fx.Http.Reply("GET", "/rest/v1/tasks", 200, "[" + foreign.ToJsonString() + "]");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(m));
        Assert.Equal(BackendErrorKind.Unconfirmed, e.Kind);
    }

    [Fact]
    public async Task ALegacySubtasksColumnIsNeverSent()
    {
        await using var fx = new Fx();
        var m = NewTaskMutation();
        m.Fields["subtasks"] = new JsonArray(new JsonObject { ["id"] = "s1" });
        fx.Http.On(r => r.Is("POST", "/rest/v1/tasks"), (r, _) => Task.FromResult(FakeHandler.Response(200, "[" + r.Body + "]")));
        await fx.Backend.SendAsync(m);
        Assert.DoesNotContain("subtasks", fx.Http.Requests[0].Body);
    }

    [Fact]
    public async Task ATaskEditGoesOnlyThroughThePatchRpcWithItsBaseline()
    {
        await using var fx = new Fx();
        var held = Fx.TaskRow("task-1", "Old", generation: "gen-9");
        var change = MutationCapture.ForPatch("tasks", held, new JsonObject { ["title"] = "New" });
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_patch_task", 200, Fx.TaskRow("task-1", "New", generation: "gen-9").ToJsonString());

        var saved = await fx.Backend.SendAsync(change);

        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("https://example.test/rest/v1/rpc/taskfold_patch_task", r.Url);
        Assert.Null(r.Header("Prefer"));
        Assert.Equal("Bearer access-1", r.Header("Authorization"));
        var body = r.Json;
        Assert.Equal("task-1", body.Str("_id"));
        Assert.Equal("""{"title":"New"}""", body.Obj("_changes")!.ToJsonString());
        Assert.Equal("""{"title":"Old","task_generation":"gen-9"}""", body.Obj("_base")!.ToJsonString());
        Assert.Equal("New", saved!.Str("title"));
    }

    [Fact]
    public async Task ACompletionPatchCarriesTheCompletionVersionInItsBaseline()
    {
        await using var fx = new Fx();
        var held = Fx.TaskRow("task-1", generation: "gen-9"); held["completion_version"] = 4;
        var change = MutationCapture.ForPatch("tasks", held, new JsonObject { ["completed"] = true, ["completed_at"] = "2026-06-01T10:00:00Z" });
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_patch_task", 200, held.ToJsonString());

        await fx.Backend.SendAsync(change);

        var b = fx.Http.Requests[0].Json.Obj("_base")!;
        Assert.Equal(4, b.Long("completion_version"));
        Assert.Equal("gen-9", b.Str("task_generation"));
        Assert.False(b.Bool("completed"));
        var changes = fx.Http.Requests[0].Json.Obj("_changes")!;
        Assert.False(changes.ContainsKey("completion_version")); // server-owned: never an edit
    }

    [Fact]
    public async Task APatchWithoutABaselineIsRefusedLocally()
    {
        await using var fx = new Fx();
        var blind = new Mutation { Table = "tasks", RecordId = "task-1", Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "x" } };
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(blind));
        Assert.True(e.IsConflict);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task APatchWhoseBaselineMissesAChangedKeyIsRefusedLocally()
    {
        await using var fx = new Fx();
        var m = new Mutation { Table = "tasks", RecordId = "task-1", Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "x", ["priority"] = 1 }, Baseline = new JsonObject { ["title"] = "y" } };
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(m));
        Assert.True(e.IsConflict);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ACompletionPatchWithoutACompletionVersionIsRefusedLocally()
    {
        await using var fx = new Fx();
        var m = new Mutation { Table = "tasks", RecordId = "task-1", Method = Mutation.Patch, Fields = new JsonObject { ["completed"] = true }, Baseline = new JsonObject { ["completed"] = false, ["task_generation"] = "g" } };
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(m));
        Assert.True(e.IsConflict);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task APatchRpcAnswerForAnotherRowIsNotConfirmation()
    {
        await using var fx = new Fx();
        var change = MutationCapture.ForPatch("tasks", Fx.TaskRow("task-1"), new JsonObject { ["title"] = "x" });
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_patch_task", 200, Fx.TaskRow("other").ToJsonString());
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(change));
        Assert.Equal(BackendErrorKind.Unconfirmed, e.Kind);
    }

    [Fact]
    public async Task AServerConflictOnAPatchIsClassifiedAsAConflict()
    {
        await using var fx = new Fx();
        var change = MutationCapture.ForPatch("tasks", Fx.TaskRow("task-1"), new JsonObject { ["title"] = "x" });
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_patch_task", 409, """{"code":"PT409","message":"TASKFOLD_CONFLICT: Task changed","details":null,"hint":null}""");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(change));
        Assert.True(e.IsConflict);
        Assert.Equal("PT409", e.Code);
    }

    [Fact]
    public async Task ATaskDeleteSendsTheFullLastReadRowAsItsBaseline()
    {
        await using var fx = new Fx();
        var held = Fx.TaskRow("task-1", "Gone", generation: "gen-3");
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_delete_task", 200, "true");

        var result = await fx.Backend.SendAsync(MutationCapture.ForDelete("tasks", held));

        Assert.Null(result);
        var body = Assert.Single(fx.Http.Requests).Json;
        Assert.Equal("task-1", body.Str("_id"));
        Assert.True(JsonNode.DeepEquals(held, body.Obj("_base")));
        Assert.Equal("https://example.test/rest/v1/rpc/taskfold_delete_task", fx.Http.Requests[0].Url);
    }

    [Fact]
    public async Task ADeleteTheServerDoesNotConfirmStaysQueued()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_delete_task", 200, "false");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(MutationCapture.ForDelete("tasks", Fx.TaskRow("task-1"))));
        Assert.Equal(BackendErrorKind.Unconfirmed, e.Kind);
    }

    [Fact]
    public async Task AnOldDeleteWithoutABaselineIsCheckedAgainstTheServerFirst()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/tasks?id=eq.task%2D1&select=id", 200, "[]");
        var old = new Mutation { Table = "tasks", RecordId = "task-1", Method = Mutation.Delete };
        Assert.Null(await fx.Backend.SendAsync(old));
        Assert.Equal(0, fx.Http.Count("POST", "/rest/v1/rpc"));
    }

    [Fact]
    public async Task AnOldDeleteOfATaskThatStillExistsNeedsReview()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/tasks?id=eq.", 200, """[{"id":"task-1"}]""");
        var old = new Mutation { Table = "tasks", RecordId = "task-1", Method = Mutation.Delete };
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(old));
        Assert.True(e.IsConflict);
    }

    // ------------------------------------------------------------------ ordering, focus, goals, templates, reminders

    [Fact]
    public async Task AnOrderingGoesThroughTheOrderRpcAndReturnsTheServerRows()
    {
        await using var fx = new Fx();
        var m = MutationCapture.Order("projects", ["p2", "p1"]);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_order_organization", 200, """[{"id":"p2","order_index":0},{"id":"p1","order_index":1}]""");

        var saved = await fx.Backend.SendAsync(m);

        var body = Assert.Single(fx.Http.Requests).Json;
        Assert.Equal("projects", body.Str("_table"));
        Assert.Equal(["p2", "p1"], body.Arr("_ids")!.Select(n => n!.GetValue<string>()).ToArray());
        Assert.Null(body["_project"]);
        Assert.Equal(m.Id.ToLowerInvariant(), body.Str("_action"));
        Assert.Equal(2, saved!.Arr("organization_order_rows")!.Count);
    }

    [Fact]
    public async Task ASectionOrderingNamesItsProject()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_order_organization", 200, "[]");
        await fx.Backend.SendAsync(MutationCapture.Order("sections", ["s1", "s2"], "p1"));
        Assert.Equal("p1", fx.Http.Requests[0].Json.Str("_project"));
    }

    [Fact]
    public async Task AMalformedOrderingIsRefusedLocally()
    {
        await using var fx = new Fx();
        var bad = new Mutation { Table = "projects", RecordId = "p1", Method = Mutation.Order, OrderIds = ["p1", "p1"] };
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(bad));
        Assert.Equal(BackendErrorKind.InvalidRequest, e.Kind);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task AFocusSessionGoesThroughTheFocusRpcAndMustBeEchoed()
    {
        await using var fx = new Fx();
        var m = MutationCapture.FocusSession(Fx.Account, new JsonObject { ["task_id"] = "t1", ["minutes"] = 25 }, null);
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_set_focus_session", r => (200, new JsonObject { ["id"] = "current", ["user_id"] = Fx.Account, ["revision"] = 1, ["action_id"] = r.Json.Str("_action"), ["state"] = r.Json["_state"]!.DeepClone() }.ToJsonString()));

        var saved = await fx.Backend.SendAsync(m);

        var body = fx.Http.Requests[0].Json;
        Assert.Equal("""{"revision":0,"action_id":null}""", body.Obj("_base")!.ToJsonString());
        Assert.Equal(m.Fields.Str("action_id"), body.Str("_action"));
        Assert.Equal("""{"task_id":"t1","minutes":25}""", body.Obj("_state")!.ToJsonString());
        Assert.Equal(1, saved!.Long("revision"));
    }

    [Fact]
    public async Task AFocusAnswerThatDiffersFromTheRequestIsUnconfirmed()
    {
        await using var fx = new Fx();
        var m = MutationCapture.FocusSession(Fx.Account, new JsonObject { ["x"] = 1 }, null);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_set_focus_session", 200, new JsonObject { ["id"] = "current", ["user_id"] = Fx.Account, ["revision"] = 9, ["action_id"] = "other", ["state"] = null }.ToJsonString());
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(m));
        Assert.Equal(BackendErrorKind.Unconfirmed, e.Kind);
    }

    [Fact]
    public async Task AFocusWriteForAnotherAccountIsAConflictLocally()
    {
        await using var fx = new Fx();
        var m = MutationCapture.FocusSession("99999999-0000-4000-8000-000000000000", null, null);
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(m));
        Assert.True(e.IsConflict);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ProductivityGoalsGoThroughTheirRpc()
    {
        await using var fx = new Fx();
        var goals = new JsonObject { ["daily"] = 5, ["weekly"] = 20 };
        var m = MutationCapture.ProductivityGoals(Fx.Account, goals, null);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_set_productivity_goals", 200, new JsonObject { ["id"] = "insights", ["user_id"] = Fx.Account, ["productivity_goals"] = goals.DeepClone() }.ToJsonString());

        var saved = await fx.Backend.SendAsync(m);

        var body = fx.Http.Requests[0].Json;
        Assert.Null(body["_base"]);
        Assert.Equal("""{"daily":5,"weekly":20}""", body.Obj("_goals")!.ToJsonString());
        Assert.Equal("insights", saved!.Id());
    }

    [Fact]
    public async Task ATemplateEditGoesThroughTheTemplateRpcWithItsBaseline()
    {
        await using var fx = new Fx();
        var baseline = new JsonObject { ["id"] = "tpl-1", ["name"] = "Old", ["document"] = new JsonObject { ["v"] = 1 } };
        var m = new Mutation { Table = "project_templates", RecordId = "tpl-1", Method = Mutation.Patch, Fields = new JsonObject { ["name"] = "New" }, Baseline = baseline };
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_edit_template", 200, new JsonObject { ["id"] = "tpl-1", ["name"] = "New", ["document"] = new JsonObject { ["v"] = 1 } }.ToJsonString());

        await fx.Backend.SendAsync(m);

        var body = fx.Http.Requests[0].Json;
        Assert.Equal("tpl-1", body.Str("_id"));
        Assert.False(body.Bool("_delete"));
        Assert.Equal("""{"name":"New"}""", body.Obj("_changes")!.ToJsonString());
        Assert.True(JsonNode.DeepEquals(baseline, body.Obj("_base")));
    }

    [Fact]
    public async Task ATemplateDeleteSetsTheDeleteFlag()
    {
        await using var fx = new Fx();
        var baseline = new JsonObject { ["id"] = "tpl-1", ["name"] = "Old", ["document"] = new JsonObject() };
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_edit_template", 200, "null");
        var result = await fx.Backend.SendAsync(new Mutation { Table = "project_templates", RecordId = "tpl-1", Method = Mutation.Delete, Baseline = baseline });
        Assert.Null(result);
        Assert.True(fx.Http.Requests[0].Json.Bool("_delete"));
    }

    [Fact]
    public async Task ATemplateEditWithoutABaselineNeedsReview()
    {
        await using var fx = new Fx();
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(new Mutation { Table = "project_templates", RecordId = "t", Method = Mutation.Patch, Fields = new JsonObject { ["name"] = "x" } }));
        Assert.True(e.IsConflict);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task ASnoozeChoiceUsesTheSnoozeRpc()
    {
        await using var fx = new Fx();
        var m = MutationCapture.ReminderSnooze(Fx.Account, 30, null);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_set_reminder_snooze", 200, """{"id":"current","settings":{"version":1,"snooze_minutes":30}}""");
        await fx.Backend.SendAsync(m);
        Assert.Equal("""{"_minutes":30}""", fx.Http.Requests[0].Body);
    }

    [Fact]
    public async Task AnAutomaticOffsetUsesTheAutomaticReminderRpc()
    {
        await using var fx = new Fx();
        var m = MutationCapture.ReminderAutomatic(Fx.Account, 15, null);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_set_automatic_reminder", 200, """{"id":"current","settings":{"automatic_before_minutes":15}}""");
        await fx.Backend.SendAsync(m);
        Assert.Equal("""{"_minutes":15}""", fx.Http.Requests[0].Body);
        Assert.True(Backend.IsAutomaticReminder(m));
        Assert.False(Backend.IsAutomaticReminder(MutationCapture.ReminderSnooze(Fx.Account, 30, null)));
    }

    [Fact]
    public async Task ASnoozeOutOfRangeIsRefusedLocally()
    {
        await using var fx = new Fx();
        var m = MutationCapture.ReminderSnooze(Fx.Account, 30, null);
        m.Fields.Obj("settings")!["snooze_minutes"] = 5000;
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(m));
        Assert.Equal(BackendErrorKind.InvalidRequest, e.Kind);
        Assert.Empty(fx.Http.Requests);
    }

    // ------------------------------------------------------------------ generic tables

    [Fact]
    public async Task AnUpsertUsesMergeDuplicatesOnTheIdColumn()
    {
        await using var fx = new Fx();
        var row = new JsonObject { ["id"] = "p1", ["user_id"] = Fx.Account, ["name"] = "Home" };
        fx.Http.Reply("POST", "/rest/v1/projects", 201, "[" + row.ToJsonString() + "]");

        var saved = await fx.Backend.SendAsync(new Mutation { Table = "projects", RecordId = "p1", Method = Mutation.Post, Fields = row });

        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("https://example.test/rest/v1/projects?on_conflict=id", r.Url);
        Assert.Equal(Upsert, r.Header("Prefer"));
        Assert.Equal("""{"id":"p1","user_id":"11111111-2222-4333-8444-555555555555","name":"Home"}""", r.Body);
        Assert.Equal("p1", saved!.Id());
    }

    [Fact]
    public async Task TablesKeyedByUserAndIdUseTheCompositeConflictTarget()
    {
        await using var fx = new Fx();
        var row = new JsonObject { ["id"] = "fav-1", ["user_id"] = Fx.Account, ["kind"] = "project" };
        fx.Http.Reply("POST", "/rest/v1/favorites", 201, "[" + row.ToJsonString() + "]");
        await fx.Backend.SendAsync(new Mutation { Table = "favorites", RecordId = "fav-1", Method = Mutation.Post, Fields = row });
        Assert.Equal("https://example.test/rest/v1/favorites?on_conflict=user_id,id", fx.Http.Requests[0].Url);
    }

    [Fact]
    public async Task AnUpsertThatReturnsNoRowIsRejected()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/rest/v1/projects", 201, "[]");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(new Mutation { Table = "projects", RecordId = "p1", Method = Mutation.Post, Fields = new JsonObject { ["id"] = "p1", ["user_id"] = Fx.Account } }));
        Assert.Equal(BackendErrorKind.Rejected, e.Kind);
    }

    [Fact]
    public async Task AGenericPatchTargetsTheEncodedIdAndKeepsNulls()
    {
        await using var fx = new Fx();
        var id = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
        fx.Http.Reply("PATCH", "/rest/v1/projects", 200, new JsonArray(new JsonObject { ["id"] = id, ["name"] = "Renamed", ["color"] = null }).ToJsonString());

        await fx.Backend.SendAsync(new Mutation { Table = "projects", RecordId = id, Method = Mutation.Patch, Fields = new JsonObject { ["name"] = "Renamed", ["color"] = null } });

        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("PATCH", r.Method.Method);
        Assert.Equal("https://example.test/rest/v1/projects?id=eq.aaaaaaaa%2Dbbbb%2D4ccc%2D8ddd%2Deeeeeeeeeeee", r.Url);
        Assert.Equal("return=representation", r.Header("Prefer"));
        Assert.Equal("""{"name":"Renamed","color":null}""", r.Body);
    }

    [Fact]
    public async Task AGenericDeleteHasNoBody()
    {
        await using var fx = new Fx();
        fx.Http.Reply("DELETE", "/rest/v1/labels", 200, "[]");
        var result = await fx.Backend.SendAsync(new Mutation { Table = "labels", RecordId = "l-1", Method = Mutation.Delete });
        Assert.Null(result);
        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("https://example.test/rest/v1/labels?id=eq.l%2D1", r.Url);
        Assert.Equal("", r.Body);
        Assert.Equal("return=representation", r.Header("Prefer"));
    }

    [Fact]
    public async Task ATemplateCreationIsGuardedLikeAnInsertOnlyWrite()
    {
        await using var fx = new Fx();
        var row = new JsonObject { ["id"] = "tpl-1", ["user_id"] = Fx.Account, ["name"] = "Mine", ["document"] = new JsonObject { ["v"] = 1 } };
        fx.Http.Reply("POST", "/rest/v1/project_templates", 201, "[]");
        fx.Http.Reply("GET", "/rest/v1/project_templates?id=eq.", 200, "[" + row.ToJsonString() + "]");
        await fx.Backend.SendAsync(new Mutation { Table = "project_templates", RecordId = "tpl-1", Method = Mutation.Post, Fields = row });
        Assert.Equal(InsertOnly, fx.Http.Requests[0].Header("Prefer"));
    }

    [Fact]
    public async Task ATemplateThatExistsWithDifferentContentsIsAConflict()
    {
        await using var fx = new Fx();
        var row = new JsonObject { ["id"] = "tpl-1", ["user_id"] = Fx.Account, ["name"] = "Mine", ["document"] = new JsonObject { ["v"] = 1 } };
        var other = row.Clone(); other["name"] = "Someone changed me";
        fx.Http.Reply("POST", "/rest/v1/project_templates", 201, "[]");
        fx.Http.Reply("GET", "/rest/v1/project_templates?id=eq.", 200, "[" + other.ToJsonString() + "]");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(new Mutation { Table = "project_templates", RecordId = "tpl-1", Method = Mutation.Post, Fields = row }));
        Assert.True(e.IsConflict);
    }

    [Theory]
    [InlineData("task_comments")]
    [InlineData("task_mentions")]
    [InlineData("task_activity")]
    [InlineData("task_assignment_provenance")]
    public async Task ReadOnlyTablesAreNeverWritten(string table)
    {
        await using var fx = new Fx();
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(new Mutation { Table = table, RecordId = "x", Method = Mutation.Post, Fields = new JsonObject { ["id"] = "x" } }));
        Assert.Equal(BackendErrorKind.InvalidRequest, e.Kind);
        Assert.Empty(fx.Http.Requests);
    }

    [Fact]
    public async Task AWriteWithoutASessionNeedsSignIn()
    {
        await using var fx = new Fx(signedIn: false);
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.SendAsync(MutationCapture.Order("projects", ["p1"])));
        Assert.Equal(BackendErrorKind.AuthRequired, e.Kind);
    }

    [Fact]
    public async Task AnExpiredTokenOnAWriteIsRefreshedAndTheSameWriteIsRetriedOnce()
    {
        await using var fx = new Fx();
        var change = MutationCapture.ForPatch("tasks", Fx.TaskRow("task-1"), new JsonObject { ["title"] = "x" });
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_patch_task", r => r.Header("Authorization") == "Bearer access-1" ? (401, "{}") : (200, Fx.TaskRow("task-1", "x").ToJsonString()));
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=refresh_token", 200, fx.TokenResponse("access-2", "refresh-2"));

        await fx.Backend.SendAsync(change);

        var patches = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_patch_task");
        Assert.Equal(2, patches.Count);
        Assert.Equal(patches[0].Body, patches[1].Body);
        Assert.Equal("Bearer access-2", patches[1].Header("Authorization"));
    }

    // ------------------------------------------------------------------ comments, avatar, profile

    [Fact]
    public async Task ACommentIsWrittenThroughItsRpcNeverTheTable()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_write_comment", 200, """{"id":"c1","revision":4}""");
        var saved = await fx.Backend.WriteCommentAsync(new CommentWrite("op-1", "c1", "t1", "gen-1", "p1", 3, "hello", ["u2"], false));
        var body = fx.Http.Requests[0].Json;
        Assert.Equal("op-1", body.Str("_operation_id"));
        Assert.Equal("c1", body.Str("_comment_id"));
        Assert.Equal("t1", body.Str("_task_id"));
        Assert.Equal("gen-1", body.Str("_task_generation"));
        Assert.Equal("p1", body.Str("_project_id"));
        Assert.Equal(3, body.Long("_expected_revision"));
        Assert.Equal("hello", body.Str("_body"));
        Assert.Equal(["u2"], body.Arr("_mentions")!.Select(n => n!.GetValue<string>()).ToArray());
        Assert.False(body.Bool("_delete"));
        Assert.Equal(4, saved!.Long("revision"));
        Assert.Equal(0, fx.Http.Count("POST", "/rest/v1/task_comments"));
    }

    [Fact]
    public async Task OwnProfileIsReadByUserIdWithAnEncodedFilter()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/profiles", 200, """[{"user_id":"x","display_name":"Ada"}]""");
        var profile = await fx.Backend.GetOwnProfileAsync();
        Assert.Equal("Ada", profile!.Str("display_name"));
        Assert.Equal("/rest/v1/profiles?user_id=eq.11111111%2D2222%2D4333%2D8444%2D555555555555&select=*&limit=1", fx.Http.Requests[0].Path);
    }

    [Fact]
    public async Task AnAvatarIsUploadedToTheUsersFolderAndItsPublicUrlReturned()
    {
        await using var fx = new Fx();
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
        fx.Http.Reply("POST", "/storage/v1/object/avatars/", 200, """{"Key":"avatars/x"}""");

        var url = await fx.Backend.UploadAvatarAsync(jpeg);

        var r = Assert.Single(fx.Http.Requests);
        Assert.Matches($"^/storage/v1/object/avatars/{Fx.Account}/[0-9A-F]{{8}}-[0-9A-F]{{4}}-[0-9A-F]{{4}}-[0-9A-F]{{4}}-[0-9A-F]{{12}}\\.jpg$", r.Path);
        Assert.Equal("image/jpeg", r.Header("Content-Type"));
        Assert.Equal("Bearer access-1", r.Header("Authorization"));
        Assert.Equal(jpeg, r.BodyBytes);
        Assert.Equal("https://example.test/storage/v1/object/public/avatars/" + r.Path["/storage/v1/object/avatars/".Length..], url);
    }

    [Fact]
    public async Task AFailedAvatarUploadReadsInPlainWords()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/storage/v1/object/avatars/", 400, """{"message":"Bucket not found"}""");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.UploadAvatarAsync([1, 2, 3]));
        Assert.Contains("photo could not be uploaded", e.Message);
    }

    [Fact]
    public void FoundationAlphanumericEscapingEncodesHyphensAndColons()
    {
        Assert.Equal("a%2Db%3Ac", Backend.Escape("a-b:c"));
        Assert.Equal("abc123", Backend.Escape("abc123"));
        Assert.Equal("%C3%A9", Backend.Escape("é"));
        Assert.Equal("a%2Cb%20c", Backend.Escape("a,b c"));
    }

    [Fact]
    public void ANewTaskMutationIsInsertOnlyWithAGenerationId()
    {
        var m = NewTaskMutation();
        Assert.True(m.InsertOnly);
        Assert.Equal(Mutation.Post, m.Method);
        Assert.Matches(new Regex("^[0-9a-f-]{36}$"), m.Fields.Str("task_generation")!);
    }
}
