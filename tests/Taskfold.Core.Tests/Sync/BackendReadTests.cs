using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

public class BackendReadTests
{
    const string Boundary = "/rest/v1/rpc/taskfold_workspace_boundary";

    static string Rows(int count, int from = 0)
        => new JsonArray(Enumerable.Range(from, count).Select(i => (JsonNode?)new JsonObject { ["id"] = "row-" + i, ["title"] = "T" + i }).ToArray()).ToJsonString();

    [Fact]
    public async Task ASmallTableIsOnePageWithTheExactQuery()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/projects", 200, Rows(3));
        var rows = await fx.Backend.ReadTableAsync("projects");
        Assert.Equal(3, rows.Count);
        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("https://example.test/rest/v1/projects?select=*&order=id&offset=0&limit=500", r.Url);
        Assert.Equal("Bearer access-1", r.Header("Authorization"));
        Assert.Equal("anon-key", r.Header("apikey"));
    }

    [Fact]
    public async Task ATableIsPagedByFiveHundredUntilAShortPage()
    {
        await using var fx = new Fx();
        fx.Http.ReplyWith("GET", "/rest/v1/tasks", r => r.Path.Contains("offset=0&") ? (200, Rows(500, 0)) : r.Path.Contains("offset=500&") ? (200, Rows(500, 500)) : (200, Rows(7, 1000)));
        var rows = await fx.Backend.ReadTableAsync("tasks");
        Assert.Equal(1007, rows.Count);
        Assert.Equal(["offset=0&limit=500", "offset=500&limit=500", "offset=1000&limit=500"], fx.Http.Requests.Select(r => r.Path[(r.Path.IndexOf("offset", StringComparison.Ordinal))..]).ToArray());
    }

    [Fact]
    public async Task AFullLastPageIsFollowedByAnEmptyOne()
    {
        await using var fx = new Fx();
        fx.Http.ReplyWith("GET", "/rest/v1/tasks", r => r.Path.Contains("offset=0&") ? (200, Rows(500)) : (200, "[]"));
        Assert.Equal(500, (await fx.Backend.ReadTableAsync("tasks")).Count);
        Assert.Equal(2, fx.Http.Requests.Count);
    }

    [Fact]
    public async Task ProfilesAreOrderedByUserId()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/profiles", 200, "[]");
        await fx.Backend.ReadTableAsync("profiles");
        Assert.Equal("/rest/v1/profiles?select=*&order=user_id&offset=0&limit=500", fx.Http.Requests[0].Path);
    }

    [Fact]
    public async Task ATableOverTheRowCapIsRefused()
    {
        await using var fx = new Fx();
        fx.Http.ReplyWith("GET", "/rest/v1/tasks", _ => (200, Rows(500)));
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.ReadTableAsync("tasks", maximumRows: 600));
        Assert.Equal(BackendErrorKind.Rejected, e.Kind);
    }

    [Theory]
    [InlineData("""{"not":"an array"}""")]
    [InlineData("""[1,2,3]""")]
    [InlineData("garbage")]
    public async Task AnUnreadableTableAnswerIsRejected(string body)
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/projects", 200, body);
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.ReadTableAsync("projects"));
        Assert.Equal(BackendErrorKind.Rejected, e.Kind);
    }

    [Fact]
    public async Task GetRowEncodesTheIdLikeFoundationAlphanumerics()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/tasks", 200, """[{"id":"aa-bb","title":"x"}]""");
        var row = await fx.Backend.GetRowAsync("tasks", "aa-bb");
        Assert.Equal("x", row!.Str("title"));
        Assert.Equal("/rest/v1/tasks?id=eq.aa%2Dbb&select=*", fx.Http.Requests[0].Path);
    }

    [Fact]
    public async Task GetRowReturnsNullWhenNothingMatches()
    {
        await using var fx = new Fx();
        fx.Http.Reply("GET", "/rest/v1/tasks", 200, "[]");
        Assert.Null(await fx.Backend.GetRowAsync("tasks", "missing"));
    }

    // ------------------------------------------------------------------ boundary

    [Fact]
    public async Task TheBoundaryIsAnEmptyObjectPostWithNoStore()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add(("p1", null));
        fx.Http.On(r => r.Is("POST", Boundary), (_, _) => Task.FromResult(FakeHandler.Response(200, fx.BoundaryJson())));
        var boundary = await fx.Backend.GetBoundaryAsync();
        var r = Assert.Single(fx.Http.Requests);
        Assert.Equal("{}", r.Body);
        Assert.Equal("no-store", r.Header("Cache-Control"));
        Assert.Equal("Bearer access-1", r.Header("Authorization"));
        Assert.Equal(Fx.Token, boundary.Token);
        Assert.Equal(["p1"], boundary.PersonalProjects.Select(p => p.Id).ToArray());
    }

    [Fact]
    public async Task AServerWithoutTheBoundaryOrTheTeamServiceIsLegacy()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 404, """{"code":"PGRST202","message":"Could not find the function"}""");
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_teams", 404, """{"code":"PGRST202","message":"Could not find the function"}""");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.GetBoundaryAsync());
        Assert.Equal(BackendErrorKind.WorkspaceUnavailable, e.Kind);
        var probe = fx.Http.Requests[1];
        Assert.Equal("""{"_action":"list","_body":{}}""", probe.Body);
    }

    [Fact]
    public async Task AHalfInstalledTeamServiceIsNeverTreatedAsLegacy()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 404, """{"code":"PGRST202","message":"Could not find the function"}""");
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_teams", 200, "[]");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.GetBoundaryAsync());
        Assert.Equal(BackendErrorKind.WorkspaceServiceIncomplete, e.Kind);
    }

    [Theory]
    [InlineData("""{"workspace_boundary_protocol":2,"account":"11111111-2222-4333-8444-555555555555","token":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","projects":[]}""")]
    [InlineData("""{"workspace_boundary_protocol":1,"account":"someone-else","token":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef","projects":[]}""")]
    [InlineData("""{"workspace_boundary_protocol":1,"account":"11111111-2222-4333-8444-555555555555","token":"short","projects":[]}""")]
    [InlineData("""{"workspace_boundary_protocol":1,"account":"11111111-2222-4333-8444-555555555555","token":"0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef","projects":[]}""")]
    [InlineData("""{"workspace_boundary_protocol":1,"account":"11111111-2222-4333-8444-555555555555","token":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}""")]
    [InlineData("not json")]
    public async Task ABoundaryThatIsNotProtocolOneIsRejected(string body)
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 200, body);
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.GetBoundaryAsync());
        Assert.Equal(BackendErrorKind.Rejected, e.Kind);
    }

    // ------------------------------------------------------------------ whole-workspace reads

    [Fact]
    public async Task AWorkspaceReadBracketsTheTablesWithTheBoundary()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add(("p1", null));
        fx.Remote["projects"] = [Fx.Project("p1")];
        fx.Remote["tasks"] = [Fx.TaskRow("t1", project: "p1")];
        fx.ServeReads();

        var read = await fx.Backend.ReadWorkspaceAsync();

        var calls = fx.Http.Requests.Select(r => r.Method.Method + " " + r.Path.Split('?')[0]).ToList();
        Assert.Equal("POST " + Boundary, calls[0]);
        Assert.Equal("POST " + Boundary, calls[^1]);
        var tables = calls.Skip(1).Take(calls.Count - 2).Select(c => c["GET /rest/v1/".Length..]).ToList();
        Assert.Equal(Backend.WorkspaceTables.Concat(Backend.OptionalWorkspaceTables).ToList(), tables);
        Assert.Single(read.Tables["tasks"]);
        Assert.NotNull(read.Boundary);
    }

    [Fact]
    public async Task APartialReadIsDiscardedAndRestartedWhenTheBoundaryTokenChanges()
    {
        await using var fx = new Fx();
        // Tokens must be 64 lowercase hex characters.
        var tokens = new Queue<string>([new string('a', 64), new string('b', 64), new string('b', 64)]);
        fx.Http.On(r => r.Is("POST", Boundary), (_, _) =>
        {
            fx.BoundaryToken = tokens.Dequeue();
            return Task.FromResult(FakeHandler.Response(200, fx.BoundaryJson()));
        });
        fx.Http.On(r => r.Method == HttpMethod.Get && r.Path.Contains("?select=*&order="), (_, _) => Task.FromResult(FakeHandler.Response(200, "[]")));

        var read = await fx.Backend.ReadWorkspaceAsync();

        Assert.Equal(3, fx.Http.Count("POST", Boundary));
        Assert.Equal(2 * (Backend.WorkspaceTables.Count + Backend.OptionalWorkspaceTables.Count), fx.Http.Requests.Count(r => r.Method == HttpMethod.Get));
        Assert.Equal(new string('b', 64), read.Boundary!.Token);
    }

    [Fact]
    public async Task AReadThatKeepsChangingUnderneathStopsAfterThreeAttempts()
    {
        await using var fx = new Fx();
        var n = 0;
        fx.Http.On(r => r.Is("POST", Boundary), (_, _) =>
        {
            fx.BoundaryToken = new string("0123456789abcdef"[n++ % 16], 64);
            return Task.FromResult(FakeHandler.Response(200, fx.BoundaryJson()));
        });
        fx.Http.On(r => r.Method == HttpMethod.Get, (_, _) => Task.FromResult(FakeHandler.Response(200, "[]")));

        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.ReadWorkspaceAsync());

        Assert.Equal(BackendErrorKind.WorkspaceChanged, e.Kind);
        Assert.Equal(Backend.MaximumBoundaryAttempts, 3);
        Assert.Equal(4, fx.Http.Count("POST", Boundary)); // first read, then one re-read per attempt
        var tablesPerAttempt = Backend.WorkspaceTables.Count + Backend.OptionalWorkspaceTables.Count;
        Assert.Equal(3 * tablesPerAttempt, fx.Http.Requests.Count(r => r.Method == HttpMethod.Get));
    }

    [Fact]
    public async Task ALegacyServerIsReadUnfilteredWithoutASecondBoundaryCall()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 404, """{"code":"PGRST202","message":"missing"}""");
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_teams", 404, """{"code":"PGRST202","message":"missing"}""");
        fx.Remote["tasks"] = [Fx.TaskRow("t1", project: "any-project")];
        fx.Http.On(r => r.Method == HttpMethod.Get && r.Path.Contains("?select=*&order="), (r, _) =>
        {
            var table = r.Path["/rest/v1/".Length..r.Path.IndexOf('?')];
            var rows = new JsonArray(); foreach (var row in fx.Remote.GetValueOrDefault(table) ?? []) rows.Add(row.DeepClone());
            return Task.FromResult(FakeHandler.Response(200, rows.ToJsonString()));
        });

        var read = await fx.Backend.ReadWorkspaceAsync(allowLegacy: true);

        Assert.Null(read.Boundary);
        Assert.Single(read.Tables["tasks"]);
        Assert.Equal(1, fx.Http.Count("POST", Boundary));
    }

    [Fact]
    public async Task ALegacyServerIsRefusedWhenLegacyIsNotAllowed()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", Boundary, 404, """{"code":"PGRST202","message":"missing"}""");
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_teams", 404, """{"code":"PGRST202","message":"missing"}""");
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.ReadWorkspaceAsync(allowLegacy: false));
        Assert.Equal(BackendErrorKind.WorkspaceUnavailable, e.Kind);
        Assert.Equal(0, fx.Http.Requests.Count(r => r.Method == HttpMethod.Get));
    }

    [Fact]
    public async Task TeamProjectsAndTheirContentAreVisibleWhenTheBoundaryListsThemAndNothingIsDeleted()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add(("p1", null));
        fx.BoundaryProjects.Add(("team-p", "team-1"));
        fx.Remote["projects"] = [Fx.Project("p1"), Fx.Project("team-p")];
        fx.Remote["tasks"] =
        [
            Fx.TaskRow("mine", project: "p1"),
            Fx.TaskRow("team-task", project: "team-p"),
            Fx.TaskRow("inbox"),
            new JsonObject { ["id"] = "foreign-inbox", ["user_id"] = "someone-else", ["title"] = "x", ["project_id"] = null },
        ];
        fx.Remote["sections"] = [new JsonObject { ["id"] = "s1", ["project_id"] = "p1" }, new JsonObject { ["id"] = "s2", ["project_id"] = "team-p" }];
        fx.ServeReads();

        var read = await fx.Backend.ReadWorkspaceAsync();

        // The boundary lists the team project, so it and its content are shown (the Mac's filtering); another person's inbox never is.
        Assert.Equal(["p1", "team-p"], read.Tables["projects"].Select(r => r.Id()).ToArray());
        Assert.Equal(["mine", "team-task", "inbox"], read.Tables["tasks"].Select(r => r.Id()).ToArray());
        Assert.Equal(["s1", "s2"], read.Tables["sections"].Select(r => r.Id()).ToArray());
        Assert.Equal(2, read.Raw["projects"].Count);
        Assert.Equal(4, read.Raw["tasks"].Count);
        Assert.DoesNotContain(fx.Http.Requests, r => r.Method == HttpMethod.Delete);
        Assert.DoesNotContain(fx.Http.Requests, r => r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task AFailingOptionalTableKeepsTheRestOfTheRead()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add(("p1", null));
        fx.Remote["tasks"] = [Fx.TaskRow("t1", project: "p1")];
        fx.Http.Reply("GET", "/rest/v1/task_dependencies", 404, """{"code":"42P01","message":"relation does not exist"}""");
        fx.ServeReads();
        var read = await fx.Backend.ReadWorkspaceAsync();
        Assert.Single(read.Tables["tasks"]);
        Assert.False(read.Tables.ContainsKey("task_dependencies"));
    }

    [Fact]
    public async Task AnOptionalTableFailureForAuthStillFailsTheRead()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add(("p1", null));
        fx.Http.Reply("GET", "/rest/v1/task_dependencies", 401, "{}");
        fx.Http.Reply("POST", "/auth/v1/token?grant_type=refresh_token", 200, fx.TokenResponse("access-2", "refresh-2"));
        fx.ServeReads();
        // The 401 is retried once after a refresh and is still refused: the read cannot be trusted.
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.ReadWorkspaceAsync());
        Assert.Equal(BackendErrorKind.AuthRequired, e.Kind);
    }

    [Fact]
    public async Task ATableReadFailureStopsTheWholeRead()
    {
        await using var fx = new Fx();
        fx.BoundaryProjects.Add(("p1", null));
        fx.Http.Reply("GET", "/rest/v1/labels", 500, "{}");
        fx.ServeReads();
        var e = await Assert.ThrowsAsync<BackendException>(() => fx.Backend.ReadWorkspaceAsync());
        Assert.Equal(BackendErrorKind.Transient, e.Kind);
        Assert.Equal(1, fx.Http.Count("POST", Boundary)); // never reached the closing boundary
    }

    // ------------------------------------------------------------------ fidelity: big numbers and unknown columns

    const string BigNumber = "9007199254740993123";

    static JsonObject RowWithFutureColumns()
    {
        var row = Fx.TaskRow("task-1", "Original", generation: "gen-1");
        row["big_counter"] = Rec.Parse(BigNumber);
        row["future_blob"] = Rec.Parse("""{"a":[1,2.50,3],"n":9007199254740993123,"s":"x"}""");
        return row;
    }

    [Fact]
    public async Task BigIntegersAndUnknownColumnsSurviveReadEditAndPatchUntouched()
    {
        await using var fx = new Fx();
        // The server returns the row exactly as written, with its unknown columns.
        var served = RowWithFutureColumns().ToJsonString();
        Assert.Contains(BigNumber, served);
        fx.Http.Reply("GET", "/rest/v1/tasks", 200, "[" + served + "]");
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_patch_task", 200, served.Replace("Original", "Edited"));

        var held = (await fx.Backend.ReadTableAsync("tasks")).Single();
        Assert.Contains(BigNumber, held.ToJsonString());                 // nothing was rounded on the way in

        var edited = held.Clone(); edited["title"] = "Edited";
        var change = MutationCapture.ForSave("tasks", edited, held, baseline: held)!;
        Assert.Equal(["title"], change.Fields.Select(f => f.Key).ToArray()); // unknown columns are not edits

        var saved = await fx.Backend.SendAsync(change);

        var patch = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_patch_task").Single();
        Assert.DoesNotContain("big_counter", patch.Body);
        Assert.DoesNotContain("future_blob", patch.Body);
        Assert.DoesNotContain(BigNumber, patch.Body);
        Assert.Equal("""{"title":"Edited"}""", patch.Json.Obj("_changes")!.ToJsonString());
        Assert.Contains(BigNumber, saved!.ToJsonString());               // and back out: the saved row still has them verbatim
        Assert.Equal("""{"a":[1,2.50,3],"n":9007199254740993123,"s":"x"}""", saved["future_blob"]!.ToJsonString());
    }

    [Fact]
    public async Task ADeleteBaselineCarriesTheWholeRowVerbatimIncludingUnknownColumns()
    {
        await using var fx = new Fx();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_delete_task", 200, "true");
        var held = RowWithFutureColumns();
        await fx.Backend.SendAsync(MutationCapture.ForDelete("tasks", held));
        var body = fx.Http.Requests[0].Body;
        Assert.Contains("\"big_counter\":" + BigNumber, body);
        Assert.Contains("\"n\":" + BigNumber, body);
        Assert.Contains("\"future_blob\"", body);
    }

    [Fact]
    public void UnknownColumnsAreKeptWhenALocalEditIsAppliedToTheSnapshot()
    {
        var held = RowWithFutureColumns();
        var snapshot = new Snapshot();
        snapshot.Tables["tasks"] = [held];
        var change = MutationCapture.ForSave("tasks", Edit(held, "title", "Edited"), held, baseline: held)!;
        snapshot.Apply(change);
        var row = snapshot.Find("tasks", "task-1")!;
        Assert.Equal("Edited", row.Str("title"));
        Assert.Equal(BigNumber, row["big_counter"]!.ToJsonString());
        Assert.Equal("Original", held.Str("title")); // the held row object was never mutated
    }

    static JsonObject Edit(JsonObject row, string key, string value) { var c = row.Clone(); c[key] = value; return c; }
}
