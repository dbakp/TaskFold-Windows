using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Shared loader for the Mac's real SQL-output fixtures (copied from the Mac test bundle).</summary>
static class TeamFixtures
{
    public static JsonObject Load(string name) => Rec.ParseObject(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Teams", "Fixtures", name + ".json")));
    public static string NewId() => Guid.NewGuid().ToString("D");
}

/// <summary>Ported from the Mac's TeamTaskEditTests (the cases that do not need the Mac's Store or history types).</summary>
public class TeamTaskEditTests
{
    const string Origin = "https://backend.example";

    static (Mutation Change, TeamTaskEditScope Scope, JsonObject Reply) Fixture()
    {
        var raw = TeamFixtures.Load("team-task-edit-v1");
        var body = raw.Obj("body")!; var reply = raw.Obj("reply")!;
        var scope = new TeamTaskEditScope(raw.Str("account")!, Origin, body.Str("team_id")!, body.Str("project_id")!);
        var change = new Mutation
        {
            Id = body.Str("request_id")!, Table = "tasks", RecordId = body.Str("task_id")!, Method = Mutation.Patch,
            Fields = body.Obj("changes")!.Clone(), Baseline = body.Obj("base")!.Clone(),
        };
        scope.Attach(change);
        return (change, scope, reply);
    }

    [Fact]
    public void ActualSqlReplyConfirmsFrozenIntentAndRetainsCreator()
    {
        var (change, scope, reply) = Fixture();
        var saved = scope.Saved(reply, change);
        Assert.Equal("Edited", saved.Str("title"));
        Assert.NotEqual(scope.Account, saved.Str("user_id"));
        Assert.Equal(change.Id.ToLowerInvariant(), scope.Body(change).Str("request_id"));
        var later = reply.Clone(); later.Obj("task")!["title"] = "A newer edit"; later["replayed"] = true;
        Assert.Equal("A newer edit", scope.Saved(later, change).Str("title"));
    }

    [Fact]
    public void QueuedScopeSurvivesPersistenceAndOldQueuesStayUnscoped()
    {
        var (change, scope, _) = Fixture();
        var round = Mutation.FromJson(change.ToJson());
        Assert.Equal(scope, TeamTaskEditScope.Of(round));
        var legacy = change.ToJson(); legacy.Remove("teamTaskScope");
        Assert.Null(Mutation.FromJson(legacy).TeamScope);
        Assert.Null(TeamTaskEditScope.Of(Mutation.FromJson(legacy)));
    }

    [Fact]
    public void WrongMutationShapeCannotReachTeamAdapter()
    {
        var (original, scope, _) = Fixture();
        foreach (var method in new[] { Mutation.Post, Mutation.Delete, Mutation.Order })
        { var m = original.Copy(); m.Method = method; Assert.ThrowsAny<BackendException>(() => scope.Body(m)); }
        foreach (var key in new[] { "project_id", "attachments", "comments", "source_metadata", "task_generation" })
        {
            var m = original.Copy(); m.Fields = new JsonObject { [key] = null }; m.Baseline![key] = null;
            Assert.ThrowsAny<BackendException>(() => scope.Body(m));
        }
        var noProject = original.Copy(); noProject.Baseline!.Remove("project_id");
        Assert.ThrowsAny<BackendException>(() => scope.Body(noProject));
        var noGeneration = original.Copy(); noGeneration.Baseline!["task_generation"] = null;
        Assert.ThrowsAny<BackendException>(() => scope.Body(noGeneration));
        var completion = original.Copy(); completion.Fields = new JsonObject { ["completed"] = true }; completion.Baseline!["completed"] = false;
        foreach (var version in new JsonNode?[] { null, -1, 0.5, "x" })
        { completion.Baseline["completion_version"] = version; Assert.ThrowsAny<BackendException>(() => scope.Body(completion)); }
        completion.Baseline["completion_version"] = 0;
        scope.Body(completion);
        var big = original.Copy(); big.Fields = new JsonObject { ["title"] = new string('x', 129_000) };
        Assert.ThrowsAny<BackendException>(() => scope.Body(big));
    }

    [Fact]
    public void ReplyCannotAcknowledgeAnotherAccountProjectGenerationOrNonce()
    {
        var (change, scope, reply) = Fixture();
        foreach (var key in new[] { "account", "team_id", "project_id", "request_id", "task_generation" })
        { var wrong = reply.Clone(); wrong[key] = TeamFixtures.NewId(); Assert.ThrowsAny<BackendException>(() => scope.Saved(wrong, change)); }
        foreach (var key in new[] { "protocol", "replayed", "task" })
        { var missing = reply.Clone(); missing.Remove(key); Assert.ThrowsAny<BackendException>(() => scope.Saved(missing, change)); }
        foreach (var key in new[] { "id", "project_id", "task_generation", "user_id", "completion_version", "completed" })
        { var wrong = reply.Clone(); wrong.Obj("task")![key] = null; Assert.ThrowsAny<BackendException>(() => scope.Saved(wrong, change)); }
    }

    [Fact]
    public void HistoryRecapturesOnlyOriginalProjectAndTaskIncarnation()
    {
        var (change, scope, reply) = Fixture();
        var current = scope.Saved(reply, change);
        var rebased = change.Copy(); rebased.Baseline = null;
        rebased = MutationCapture.Prepare(rebased, current);
        scope.Capturing(rebased, current);
        var foreign = current.Clone(); foreign["project_id"] = TeamFixtures.NewId();
        Assert.ThrowsAny<BackendException>(() => scope.Capturing(rebased, foreign));
        foreign = current.Clone(); foreign["task_generation"] = TeamFixtures.NewId();
        Assert.ThrowsAny<BackendException>(() => scope.Capturing(rebased, foreign));
    }

    [Fact]
    public void ConflictIsSurfacedAsTheMacsTaskfoldConflict()
        => Assert.Equal(BackendErrorKind.Conflict, TeamTaskEditScope.Conflict.Kind);

    [Fact]
    public async Task SyncUsesTheDedicatedEndpointAndTheSameNonceForARetry()
    {
        await using var fx = new Fx();
        var (change, scope0, reply) = Fixture();
        var scope = scope0 with { Account = Fx.Account, Origin = Fx.Host };
        change = scope.Attach(change.Copy());
        reply["account"] = Fx.Account;
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_edit_team_task", 200, reply.ToJsonString());
        await fx.Backend.SendAsync(change); await fx.Backend.SendAsync(change);
        var sent = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_edit_team_task");
        Assert.Equal(2, sent.Count);
        foreach (var request in sent)
        {
            var body = request.Json.Obj("_body")!;
            Assert.Equal(change.Id.ToLowerInvariant(), body.Str("request_id"));
            Assert.Equal(scope.Project, body.Str("project_id"));
        }
        Assert.Empty(fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_patch_task"));
    }

    [Fact]
    public async Task ATeamWriteIsNeverSentForAnotherAccountOrServer()
    {
        await using var fx = new Fx();
        var (change, scope, _) = Fixture();   // the fixture's account is not the session's
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fx.Backend.SendAsync(change));
        var otherServer = (scope with { Account = Fx.Account, Origin = "https://other.example" }).Attach(change.Copy());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fx.Backend.SendAsync(otherServer));
        Assert.Empty(fx.Http.Requests);
    }
}
