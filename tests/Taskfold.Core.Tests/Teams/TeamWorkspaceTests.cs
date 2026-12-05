using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's TeamTaskLifecycleTests (create, delete and restore receipts from the real SQL fixture).</summary>
public class TeamTaskLifecycleTests
{
    const string Origin = "https://backend.example";

    static (Mutation Change, TeamTaskEditScope Scope, JsonObject Reply, JsonObject Body) Fixture(string action)
    {
        var all = TeamFixtures.Load("team-task-lifecycle-v1");
        var part = all.Obj(action)!; var body = part.Obj("body")!;
        var scope = new TeamTaskEditScope(all.Str("account")!, Origin, body.Str("team_id")!, body.Str("project_id")!) { RestoreRequest = body.Str("restore_from"), ParentGeneration = body.Str("parent_generation") };
        var record = body.Obj("record")!;
        var change = new Mutation
        {
            Id = body.Str("request_id")!, Table = "tasks", RecordId = body.Str("task_id")!, Method = action == "delete" ? Mutation.Delete : Mutation.Post,
            Fields = action == "delete" ? new JsonObject() : record.Clone(), Baseline = action == "delete" ? record.Clone() : null, InsertOnly = action != "delete",
        };
        scope.Attach(change);
        Assert.True(Rec.Same(body, scope.LifecycleBody(change)), "the body must equal what the real SQL fixture expects");
        return (change, scope, part.Obj("reply")!, body);
    }

    [Theory]
    [InlineData("create")]
    [InlineData("delete")]
    [InlineData("restore")]
    public void ActualSqlCreateDeleteRestoreContracts(string action)
    {
        var (change, scope, reply, _) = Fixture(action);
        var saved = scope.LifecycleSaved(reply, change);
        Assert.Equal(action == "delete", saved is null);
        Assert.Equal(action, scope.LifecycleAction(change));
        Assert.Equal(scope, TeamTaskEditScope.Of(Mutation.FromJson(change.ToJson())));
    }

    [Fact]
    public void CreatorContextGenerationAndCreateOnlyRemainExplicit()
    {
        var (original, scope, _, _) = Fixture("create");
        var m = original.Copy(); m.InsertOnly = false; Assert.ThrowsAny<BackendException>(() => scope.LifecycleBody(m));
        m = original.Copy(); m.Fields["user_id"] = TeamFixtures.NewId(); Assert.ThrowsAny<BackendException>(() => scope.LifecycleBody(m));
        foreach (var field in new[] { "id", "project_id", "task_generation" })
        {
            m = original.Copy(); m.Fields[field] = field == "task_generation" ? null : TeamFixtures.NewId();
            Assert.ThrowsAny<BackendException>(() => scope.LifecycleBody(m));
        }
    }

    [Theory]
    [InlineData("create")]
    [InlineData("delete")]
    [InlineData("restore")]
    public void ReceiptCannotConfirmWrongNonceWorkspaceOrOperation(string action)
    {
        var (change, scope, reply, _) = Fixture(action);
        foreach (var field in new[] { "account", "team_id", "project_id", "task_id", "request_id", "task_generation", "operation" })
        { var wrong = reply.Clone(); wrong[field] = TeamFixtures.NewId(); Assert.ThrowsAny<BackendException>(() => scope.LifecycleSaved(wrong, change)); }
        var missing = reply.Clone(); missing.Remove("unavailable");
        Assert.ThrowsAny<BackendException>(() => scope.LifecycleSaved(missing, change));
    }

    [Fact]
    public void UnavailableCreateRetryAcknowledgesWithoutRecreatingTask()
    {
        var (change, scope, reply, _) = Fixture("create");
        var unavailable = reply.Clone(); unavailable["task"] = null; unavailable["unavailable"] = true;
        Assert.ThrowsAny<BackendException>(() => scope.LifecycleSaved(unavailable, change));
        unavailable["replayed"] = true;
        Assert.Null(scope.LifecycleSaved(unavailable, change));
    }

    [Fact]
    public void HeadingCreationNeedsBothCapabilities()
    {
        var (original, scope, _, _) = Fixture("create");
        var heading = original.Copy(); heading.Fields["is_heading"] = true;
        Assert.ThrowsAny<BackendException>(() => scope.LifecycleBody(heading));
        Assert.ThrowsAny<BackendException>(() => (scope with { TaskTypeLifecycleProtocol = 1 }).LifecycleBody(heading));
        var both = (scope with { TaskTypeLifecycleProtocol = 1, TaskTypesProtocol = 1 }).LifecycleBody(heading);
        Assert.Equal(1, both.Long("task_type_lifecycle_protocol"));
        Assert.Equal(true, both.Obj("record")!["is_heading"]!.GetValue<bool>());
    }

    [Fact]
    public async Task SenderUsesTheLifecycleEndpointAndNeverTheLegacyFallback()
    {
        await using var fx = new Fx();
        foreach (var action in new[] { "create", "delete" })
        {
            var (change, scope0, reply, _) = Fixture(action);
            var scope = scope0 with { Account = Fx.Account, Origin = Fx.Host };
            change = scope.Attach(change.Copy());
            reply["account"] = Fx.Account;
            if (action == "create") reply.Obj("task")!["user_id"] = change.Fields.Str("user_id");
            var creator = change.Fields.Str("user_id");
            if (creator is not null && creator != Fx.Account) { change.Fields["user_id"] = Fx.Account; reply.Obj("task")!["user_id"] = Fx.Account; }
            fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_task_lifecycle", 200, reply.ToJsonString(), once: true);
            var saved = await fx.Backend.SendAsync(change);
            Assert.Equal(action == "delete", saved is null);
            var request = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_task_lifecycle").Last();
            Assert.Equal(action, request.Json.Str("_action"));
            Assert.Equal(change.Id.ToLowerInvariant(), request.Json.Obj("_body")!.Str("request_id"));
        }
        Assert.Empty(fx.Http.Matching("POST", "/rest/v1/tasks"));
        Assert.Empty(fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_delete_task"));
    }
}

/// <summary>Ported from the Mac's TeamWorkspaceTests: the boundary, roles, what may be sent, and what a person may edit.</summary>
public class TeamWorkspaceTests
{
    const string Origin = "https://backend.example";
    static readonly JsonObject Raw = TeamFixtures.Load("team-workspace-boundary-v1");
    static string Account => Raw.Str("account")!;
    static string Project => Raw.Str("project")!;
    static string Personal => Raw.Str("personal")!;
    static WorkspaceBoundary Boundary(string state = "active") => WorkspaceBoundary.Parse(Raw.Obj(state)!.Clone(), Account);
    static TeamWorkspaceAccess Access(string state = "active", IEnumerable<Mutation>? pending = null) => new(Boundary(state), Origin, pending);

    static JsonObject Task(string id, string? project, string? user = null)
        => new() { ["id"] = id, ["user_id"] = user ?? Account, ["project_id"] = project, ["title"] = "T", ["completed"] = false, ["completion_version"] = 0, ["task_generation"] = TeamFixtures.NewId() };

    [Fact]
    public void ActualSqlBoundariesKeepPersonalSharingSeparateFromTeamRoles()
    {
        Assert.Equal(TeamProjectRole.Editor, Access().RoleOf(Project));
        Assert.Equal(TeamProjectRole.Viewer, Access("viewer").RoleOf(Project));
        Assert.False(Boundary("viewer").Projects[Project].CanSendTasks);
        Assert.False(Boundary("left").Projects.ContainsKey(Project));
        Assert.True(Boundary("left").Projects.ContainsKey(Personal));
        Assert.Null(Access().RoleOf(Personal));
        Assert.NotEqual(Raw.Obj("active")!.Str("token"), Raw.Obj("viewer")!.Str("token"));
    }

    [Fact]
    public void BoundaryRejectsWrongAccountMalformedTokensAndForgedRoleCapabilities()
    {
        var raw = Raw.Obj("active")!;
        Assert.Throws<FormatException>(() => WorkspaceBoundary.Parse(raw.Clone(), TeamFixtures.NewId()));
        foreach (var token in new[] { "", new string('z', 64), new string('a', 65) })
        { var bad = raw.Clone(); bad["token"] = token; Assert.Throws<FormatException>(() => WorkspaceBoundary.Parse(bad, Account)); }
        // A viewer can never send tasks.
        var forged = Raw.Obj("viewer")!.Clone();
        foreach (var p in forged.Arr("projects")!.OfType<JsonObject>().Where(p => p["team_id"] is not null)) p["can_send_tasks"] = true;
        Assert.Throws<FormatException>(() => WorkspaceBoundary.Parse(forged, Account));
        var duplicated = raw.Clone(); duplicated["projects"] = new JsonArray(raw.Arr("projects")!.Concat(raw.Arr("projects")!).Select(n => n!.DeepClone()).ToArray());
        Assert.Throws<FormatException>(() => WorkspaceBoundary.Parse(duplicated, Account));
        var noTeams = raw.Clone(); noTeams["teams"] = new JsonArray();
        Assert.Throws<FormatException>(() => WorkspaceBoundary.Parse(noTeams, Account));
    }

    [Fact]
    public void PausedSetupKeepsReadOnlyContentAndProtectsQueuedChanges()
    {
        var access = Access("paused");
        Assert.False(access.CanEditTasks(Project));
        Assert.NotNull(access.ReadOnlyReason(Project));
        Assert.True(access.IsTeamProject(Project));
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("archived")]
    [InlineData("paused")]
    public void NoTaskEditsInReadOnlyArchivedOrPausedTeams(string state)
    {
        var access = Access(state);
        if (!access.Boundary.Projects.ContainsKey(Project)) return;
        Assert.False(access.CanEditTasks(Project));
        var existing = Task(TeamFixtures.NewId(), Project);
        var change = new Mutation { Table = "tasks", RecordId = existing.Id(), Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "x" } };
        Assert.Null(access.Scope(change, existing, Account, out var why));
        Assert.False(string.IsNullOrEmpty(why));
    }

    [Fact]
    public void ViewerSeesTheServerVersionWhileTheirUnsentEditsStayQueued()
    {
        var viewer = Access("viewer");
        var task = Task(TeamFixtures.NewId(), Project);
        var scope = new TeamTaskEditScope(Account, Origin, Boundary().Projects[Project].TeamId!, Project);
        var queued = scope.Attach(new Mutation { Table = "tasks", RecordId = task.Id(), Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "unsent" } });
        var snapshot = new Snapshot { Tables = new() { ["tasks"] = [task] }, Pending = [queued] };
        Assert.False(viewer.CanSend(queued, snapshot));
        Assert.True(Access().CanSend(queued, snapshot));
    }

    [Fact]
    public void AnUnscopedWriteNeverTouchesATeamProject()
    {
        var access = Access();
        var task = Task(TeamFixtures.NewId(), Project);
        var snapshot = new Snapshot { Tables = new() { ["tasks"] = [task], ["projects"] = [new JsonObject { ["id"] = Project }] } };
        Assert.False(access.CanSend(new Mutation { Table = "tasks", RecordId = task.Id(), Method = Mutation.Patch, Fields = new JsonObject { ["title"] = "x" } }, snapshot));
        Assert.False(access.CanSend(new Mutation { Table = "projects", RecordId = Project, Method = Mutation.Patch, Fields = new JsonObject { ["name"] = "x" } }, snapshot));
        Assert.True(access.CanSend(new Mutation { Table = "tasks", RecordId = TeamFixtures.NewId(), Method = Mutation.Post, Fields = new JsonObject { ["project_id"] = Personal } }, snapshot));
        Assert.True(access.CanSend(new Mutation { Table = "focus_sessions", RecordId = "current", Method = Mutation.Post }, snapshot));
    }

    [Fact]
    public void AScopedWriteNeedsTheSameAccountServerTeamAndProject()
    {
        var access = Access();
        var team = Boundary().Projects[Project].TeamId!;
        Mutation Scoped(TeamTaskEditScope s) => s.Attach(new Mutation { Table = "tasks", RecordId = TeamFixtures.NewId(), Method = Mutation.Patch });
        var snapshot = new Snapshot();
        Assert.True(access.CanSend(Scoped(new(Account, Origin, team, Project)), snapshot));
        Assert.False(access.CanSend(Scoped(new(TeamFixtures.NewId(), Origin, team, Project)), snapshot));
        Assert.False(access.CanSend(Scoped(new(Account, "https://other.example", team, Project)), snapshot));
        Assert.False(access.CanSend(Scoped(new(Account, Origin, TeamFixtures.NewId(), Project)), snapshot));
        Assert.False(access.CanSend(Scoped(new(Account, Origin, team, Personal)), snapshot));
    }

    [Fact]
    public void ATeamStaysATeamProjectWhileItsEditsAreQueuedEvenAfterAccessIsLost()
    {
        var team = Boundary().Projects[Project].TeamId!;
        var queued = new TeamTaskEditScope(Account, Origin, team, Project).Attach(new Mutation { Table = "tasks", RecordId = TeamFixtures.NewId(), Method = Mutation.Patch });
        var left = Access("left", [queued]);
        Assert.True(left.IsTeamProject(Project));
        Assert.False(Access("left").IsTeamProject(Project));
    }

    [Fact]
    public void RoleDecidesEditingNotTheCreator()
    {
        Assert.True(Access().CanEditTasks(Project));
        Assert.False(Access("viewer").CanEditTasks(Project));
        Assert.False(Access().CanEditTasks(Personal));
        var origin = TeamFeatureFlags.Current;
        try
        {
            TeamFeatureFlags.Current = origin with { TeamsEnabled = false };
            Assert.False(Access().CanEditTasks(Project));
        }
        finally { TeamFeatureFlags.Current = origin; }
    }

    [Fact]
    public void ScopingOnlyChangesTeamWritesAndRefusesWhatNeedsItsOwnTeamAction()
    {
        var access = Access();
        var existing = Task(TeamFixtures.NewId(), Project);
        Mutation Patch(JsonObject fields) => new() { Table = "tasks", RecordId = existing.Id(), Method = Mutation.Patch, Fields = fields };
        var personal = Patch(new JsonObject { ["title"] = "x" });
        Assert.Same(personal, access.Scope(personal, Task(TeamFixtures.NewId(), Personal), Account, out _));
        var scoped = access.Scope(Patch(new JsonObject { ["title"] = "x" }), existing, Account, out var none);
        Assert.NotNull(scoped); Assert.Null(none);
        Assert.Equal(Project, TeamTaskEditScope.Of(scoped!)!.Project);
        Assert.Null(access.Scope(Patch(new JsonObject { ["completed"] = true }), existing, Account, out var completion));
        Assert.Equal(TeamWorkspaceAccess.CompletionMessage, completion);
        Assert.Null(access.Scope(Patch(new JsonObject { ["project_id"] = Personal }), existing, Account, out var move));
        Assert.Contains("Move shared task", move);
        Assert.Null(access.Scope(Patch(new JsonObject { ["attachments"] = new JsonArray() }), existing, Account, out var own));
        Assert.Equal(TeamWorkspaceAccess.NeedsOwnActionMessage, own);
        var create = new Mutation { Table = "tasks", RecordId = TeamFixtures.NewId(), Method = Mutation.Post, InsertOnly = true, Fields = new JsonObject { ["project_id"] = Project } };
        Assert.NotNull(access.Scope(create, null, Account, out _));
    }

    [Fact]
    public void FilteringKeepsTeamProjectsAndTheirTasksButNothingOutsideTheBoundary()
    {
        var b = Boundary("left");
        var outsider = TeamFixtures.NewId();
        var tables = new Dictionary<string, List<JsonObject>>
        {
            ["projects"] = [new() { ["id"] = Project }, new() { ["id"] = Personal }, new() { ["id"] = outsider }],
            ["tasks"] = [Task("a", Project), Task("b", Personal), Task("c", outsider), Task("d", null), Task("e", null, user: "someone-else")],
        };
        var active = Boundary().Filter(tables);
        Assert.Equal(new[] { Project, Personal }.Order(), active["projects"].Select(r => r.Id()).Order());
        Assert.Equal(["a", "b", "d"], active["tasks"].Select(r => r.Id()));
        var gone = b.Filter(tables);
        Assert.Equal(["b", "d"], gone["tasks"].Select(r => r.Id()));
        Assert.Equal(["a", "b", "d"], Boundary().Filter(tables)["tasks"].Select(r => r.Id()));
    }
}
