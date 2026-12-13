using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's TeamProjectAccessTests and TeamProjectManagementTests: access rows and pages, the nine commands, reviews, the browser and the command model.</summary>
public class TeamProjectManagementTests
{
    const string Account = "ea340000-0000-4000-8000-000000000001", Team = "ea340000-0000-4000-8000-000000000002", Project = "ea340000-0000-4000-8000-000000000003";
    const string Member = "ea340000-0000-4000-8000-000000000004", Guest = "ea340000-0000-4000-8000-000000000005", Other = "ea340000-0000-4000-8000-000000000009";
    const string Origin = "https://backend.example";
    static JsonObject J(string s) => Rec.ParseObject(s);

    // ---- builders

    static JsonObject Row(string role = "viewer") => new()
    {
        ["id"] = Project, ["team_id"] = Team, ["revision"] = 2, ["visibility"] = "private", ["folder_id"] = null, ["role"] = role, ["can_edit_tasks"] = false, ["can_manage_access"] = role == "manager",
    };

    static JsonObject Context() => new() { ["protocol"] = 1, ["account"] = Account, ["team_id"] = Team, ["team_revision"] = 3, ["team_state"] = "active", ["setup_paused"] = false };

    static JsonObject PageRaw(IEnumerable<JsonObject>? rows = null)
    {
        var raw = Context();
        raw["task_writes_enabled"] = false; raw["projects"] = new JsonArray((rows ?? [Row()]).Select(r => (JsonNode?)r.Clone()).ToArray()); raw["next_cursor"] = null;
        return raw;
    }

    static JsonObject Merge(JsonObject a, JsonObject patch)
    {
        var r = a.Clone();
        foreach (var (k, v) in patch) r[k] = v?.DeepClone();
        return r;
    }

    static JsonObject DetailRaw(string role = "manager", string visibility = "team", bool paused = false, string grant = "viewer")
    {
        var raw = Context();
        raw["id"] = Project; raw["revision"] = 2; raw["setup_paused"] = paused; raw["role"] = role; raw["visibility"] = visibility; raw["folder_id"] = null; raw["name"] = "Reading room";
        raw["can_edit_tasks"] = false; raw["can_manage_access"] = role == "manager";
        if (role == "manager")
        {
            raw["eligible_members"] = new JsonArray(new[] { (Account, "owner"), (Member, "member"), (Guest, "guest") }.Select(m => (JsonNode?)new JsonObject { ["user_id"] = m.Item1, ["role"] = m.Item2, ["display_name"] = "Sam Chen" }).ToArray());
            raw["grants"] = new JsonArray(new JsonObject { ["user_id"] = Member, ["role"] = grant }, new JsonObject { ["user_id"] = Guest, ["role"] = "viewer" });
        }
        return raw;
    }

    static TeamProjectManagementDetail Detail(JsonObject? raw = null) => new(raw ?? DetailRaw(), Account, Origin, Team, Project);
    static void Rejects(Action act) => Assert.Throws<BackendException>(act);

    static JsonObject HierarchyRaw(TeamProjectAction action = TeamProjectAction.Move) => new()
    {
        ["protocol"] = 1, ["project_hierarchy_protocol"] = 1, ["account"] = Account, ["team_id"] = Team, ["id"] = Project, ["operation"] = action.Wire(), ["team_revision"] = 3,
        ["revision"] = action.Creation() ? null : 2, ["parent_id"] = Member, ["parent_revision"] = 5, ["tree_token"] = new string('b', 64), ["affected_count"] = action.Creation() ? 1 : 4,
        ["destination_archived"] = true, ["is_archived"] = false,
    };

    static TeamProjectHierarchyReview Hierarchy(TeamProjectAction action = TeamProjectAction.Move, JsonObject? raw = null) => new(raw ?? HierarchyRaw(action), Account, Origin, Team, Project, action);

    static JsonObject ReviewRaw(TeamProjectAction action = TeamProjectAction.Archive) => new()
    {
        ["protocol"] = 1, ["project_state_protocol"] = 1, ["account"] = Account, ["team_id"] = Team, ["id"] = Project, ["operation"] = action.Wire(), ["team_revision"] = 3, ["revision"] = 2,
        ["tree_token"] = new string('a', 64), ["affected_count"] = 4, ["is_archived"] = action == TeamProjectAction.Unarchive, ["ancestor_archived"] = false,
    };

    static TeamProjectStructureReview Review(TeamProjectAction action = TeamProjectAction.Archive, JsonObject? raw = null) => new(raw ?? ReviewRaw(action), Account, Origin, Team, Project, action);

    static TeamProjectCommand Command(TeamProjectAction action = TeamProjectAction.Create, DateTimeOffset? now = null)
        => TeamProjectCommand.Create(Account, Origin, action, Team, Project, 3, action.Creation() ? null : 2,
            name: action.Creation() || action == TeamProjectAction.Rename ? "Reading room" : null,
            visibility: action.Creation() || action == TeamProjectAction.Settings ? TeamProjectVisibility.Private : null,
            user: action is TeamProjectAction.SetAccess or TeamProjectAction.ResetAccess ? Member : null,
            role: action == TeamProjectAction.SetAccess ? TeamProjectRole.Viewer : null,
            review: action.Structural() ? Review(action) : null, hierarchy: action.Hierarchical() ? Hierarchy(action) : null, issuedAt: now);

    static TeamOrganizationDetail Organization() => new(J($$"""{"id":"{{Team}}","name":"Studio","role":"owner","state":"active","revision":3,"folders":[],"members":[{"user_id":"{{Account}}","role":"owner"}],"invitations":[]}"""), Team, Account, Origin);

    static TeamProjectPage Page(JsonObject? row = null)
    {
        var raw = DetailRaw(); raw["projects"] = new JsonArray((row ?? DetailRaw()).Clone()); raw["next_cursor"] = null; raw["task_writes_enabled"] = false;
        return new TeamProjectPage(raw, Account, Origin, Team, null);
    }

    // ---- access rows and pages

    [Fact]
    public void RoleAndContextAreExplicitAndDoNotInferTaskEditing()
    {
        foreach (var role in new[] { "manager", "editor", "viewer" })
        {
            var page = new TeamProjectPage(PageRaw([Row(role)]), Account, Origin, Team, null);
            Assert.Equal(role, page.Projects[0].Role.Wire());
            Assert.False(page.Projects[0].CanEditTasks);
            Assert.Equal(role == "manager", page.Projects[0].CanManageAccess);
            Assert.True(page.Projects[0].Belongs(Account, Origin, Team));
            Assert.False(page.Projects[0].Belongs(Other, Origin, Team));
            Assert.False(page.Projects[0].Belongs(Account, "https://other.example", Team));
        }
    }

    [Fact]
    public void UnknownRolesContradictoryCapabilitiesAndMalformedRevisionsFailClosed()
    {
        foreach (var change in new[] { """{"role":"owner"}""", """{"can_edit_tasks":true}""", """{"can_manage_access":true}""", """{"revision":1.5}""", """{"revision":0}""", """{"folder_id":""}""", """{"visibility":"public"}""", $$"""{"team_id":"{{Other}}"}""" })
            Rejects(() => new TeamProjectPage(PageRaw([Merge(Row(), J(change))]), Account, Origin, Team, null));
        foreach (var key in new[] { "role", "can_edit_tasks", "can_manage_access", "folder_id", "revision" })
        {
            var missing = Row(); missing.Remove(key);
            Rejects(() => new TeamProjectPage(PageRaw([missing]), Account, Origin, Team, null));
        }
    }

    [Fact]
    public void ScopeProtocolAndPaginationCannotMisclassifyAWorkspace()
    {
        foreach (var change in new[] { """{"protocol":2}""", $$"""{"account":"{{Other}}"}""", $$"""{"team_id":"{{Other}}"}""", """{"team_state":"deleted"}""", """{"setup_paused":null}""", """{"task_writes_enabled":true}""", $$"""{"next_cursor":"{{Other}}"}""" })
            Rejects(() => new TeamProjectPage(Merge(PageRaw(), J(change)), Account, Origin, Team, null));
        Rejects(() => new TeamProjectPage(PageRaw([Row(), Row()]), Account, Origin, Team, null));
        Rejects(() => new TeamProjectPage(PageRaw(), Account, Origin, Team, Project));
        var first = PageRaw(); first["next_cursor"] = Project;
        _ = new TeamProjectPage(first, Account, Origin, Team, null, limit: 1);
        Rejects(() => new TeamProjectAccess(DetailRaw("viewer"), Account, Origin, Team, Other));
    }

    [Fact]
    public void ActualPostgreSqlResponseContractDecodes()
    {
        var raw = TeamFixtures.Load("team-project-access-v1");
        var account = raw.Str("account")!; var team = raw.Str("team")!; var project = raw.Str("project")!;
        var page = new TeamProjectPage(raw.Obj("page")!, account, Origin, team, null);
        var selected = new TeamProjectAccess(raw.Obj("detail")!, account, Origin, team, project);
        Assert.Equal([project], page.Projects.Select(p => p.Id)); Assert.Equal(TeamProjectRole.Editor, selected.Role); Assert.False(selected.CanEditTasks);
    }

    [Fact]
    public void ArchiveStatusIsVersionedAndOldServicesRemainUnknown()
    {
        Assert.Null(Detail().Access.Archive);
        foreach (var own in new[] { false, true })
            foreach (var inherited in new[] { false, true })
            {
                var raw = DetailRaw(); raw["project_state_protocol"] = 1; raw["is_archived"] = own; raw["ancestor_archived"] = inherited;
                var state = Detail(raw).Access.Archive!;
                Assert.Equal(own || inherited, state.Effective); Assert.Equal(own, state.Own); Assert.Equal(inherited, state.Inherited);
            }
        foreach (var change in new[] { """{"is_archived":false}""", """{"project_state_protocol":2,"is_archived":false,"ancestor_archived":false}""", """{"project_state_protocol":1,"is_archived":"false","ancestor_archived":false}""" })
            Rejects(() => Detail(Merge(DetailRaw(), J(change))));
        Assert.Equal("Archived · parent also archived", new TeamProjectArchiveState(true, true).Title);
        Assert.Equal("Archived with parent", new TeamProjectArchiveState(false, true).Title);
        Assert.Equal("Active", new TeamProjectArchiveState(false, false).Title);
    }

    [Fact]
    public void HierarchyProjectionIsOptionalButCannotPublishPartialOrHiddenParentIdentity()
    {
        Assert.Null(Detail().Access.Hierarchy);
        var group = J($$"""{"project_hierarchy_protocol":1,"parent_id":"{{Member}}","parent_unavailable":false}""");
        Assert.Equal(Member, Detail(Merge(DetailRaw(), group)).Access.Hierarchy!.Parent);
        Assert.True(Detail(Merge(DetailRaw(), Merge(group, J("""{"parent_id":null,"parent_unavailable":true}""")))).Access.Hierarchy!.ParentUnavailable);
        foreach (var key in new[] { "project_hierarchy_protocol", "parent_id", "parent_unavailable" })
        {
            var patch = group.Clone(); patch.Remove(key);
            Rejects(() => Detail(Merge(DetailRaw(), patch)));
        }
        foreach (var patch in new[] { """{"parent_unavailable":true}""", $$"""{"parent_id":"{{Project}}"}""", """{"project_hierarchy_protocol":2}""" })
            Rejects(() => Detail(Merge(DetailRaw(), Merge(group, J(patch)))));
    }

    // ---- commands

    [Fact]
    public void NineActionsHaveExactStableBodiesAndPrivateRoundTrip()
    {
        Assert.Equal(9, Enum.GetValues<TeamProjectAction>().Length);
        foreach (var action in Enum.GetValues<TeamProjectAction>())
        {
            var command = Command(action);
            var restored = TeamProjectCommand.FromJson(command.ToJson());
            Assert.Equal(command, restored); Assert.Equal(command.Id, restored.Id);
            var wrong = command.Body.Clone(); wrong["display_name"] = "unreviewed";
            Rejects(() => new TeamProjectCommand(Account, Origin, action, wrong));
            wrong = command.Body.Clone(); wrong.Remove("team_revision");
            Rejects(() => new TeamProjectCommand(Account, Origin, action, wrong));
            Assert.Equal("Private project administration request", command.ToString());
            Assert.Equal(action.Wire(), TeamProjectActions.FromWire(action.Wire())!.Value.Wire());
        }
    }

    [Fact]
    public void BodiesAreExactlyWhatTheMacBuilds()
    {
        var at = DateTimeOffset.Parse("2026-10-24T17:04:34.670Z", System.Globalization.CultureInfo.InvariantCulture);
        var id = "f68ef71a-4d2b-4555-9d65-5d7c9021c4f8";
        var create = TeamProjectCommand.Create(Account, Origin, TeamProjectAction.Create, Team, Project, 3, name: "  Reading room ", visibility: TeamProjectVisibility.Team, requestId: id.ToUpperInvariant(), issuedAt: at);
        Assert.Equal($$"""{"team_id":"{{Team}}","project_id":"{{Project}}","team_revision":3,"request_id":"{{id}}","issued_at":"2026-10-24T17:04:34.670Z","name":"Reading room","visibility":"team","folder_id":null}""", create.Body.ToJsonString(Rec.Compact));
        var access = TeamProjectCommand.Create(Account, Origin, TeamProjectAction.SetAccess, Team, Project, 3, 2, user: Member, role: TeamProjectRole.Viewer, requestId: id, issuedAt: at);
        Assert.Equal($$"""{"team_id":"{{Team}}","project_id":"{{Project}}","team_revision":3,"request_id":"{{id}}","issued_at":"2026-10-24T17:04:34.670Z","revision":2,"user_id":"{{Member}}","role":"viewer"}""", access.Body.ToJsonString(Rec.Compact));
        var archive = TeamProjectCommand.Create(Account, Origin, TeamProjectAction.Archive, Team, Project, 3, 2, review: Review(), requestId: id, issuedAt: at);
        Assert.Equal($$"""{"team_id":"{{Team}}","project_id":"{{Project}}","team_revision":3,"request_id":"{{id}}","issued_at":"2026-10-24T17:04:34.670Z","revision":2,"tree_token":"{{new string('a', 64)}}","affected_count":4}""", archive.Body.ToJsonString(Rec.Compact));
        var move = TeamProjectCommand.Create(Account, Origin, TeamProjectAction.Move, Team, Project, 3, 2, hierarchy: Hierarchy(), requestId: id, issuedAt: at);
        Assert.Equal($$"""{"team_id":"{{Team}}","project_id":"{{Project}}","team_revision":3,"request_id":"{{id}}","issued_at":"2026-10-24T17:04:34.670Z","revision":2,"parent_id":"{{Member}}","parent_revision":5,"tree_token":"{{new string('b', 64)}}","affected_count":4,"destination_archived":true,"is_archived":false}""", move.Body.ToJsonString(Rec.Compact));
    }

    [Fact]
    public void MalformedTimeScopeRoleFolderAndRevisionsCannotBecomeCommands()
    {
        var command = Command(TeamProjectAction.SetAccess);
        foreach (var change in new[] { """{"role":"owner"}""", """{"revision":1.5}""", """{"team_revision":0}""", """{"issued_at":"2030-01-01T10:00:00+02:00"}""", """{"project_id":"personal"}""", """{"user_id":null}""" })
            Rejects(() => new TeamProjectCommand(Account, Origin, TeamProjectAction.SetAccess, Merge(command.Body, J(change))));
        Rejects(() => new TeamProjectCommand(Account, "https://other.example/path", command.Action, command.Body));
        Rejects(() => TeamProjectCommand.Create(Account, Origin, TeamProjectAction.Settings, Team, Project, 3, 2, visibility: TeamProjectVisibility.Private, folder: "bad"));
        Rejects(() => TeamProjectCommand.Create(Account, Origin, TeamProjectAction.ResetAccess, Team, Project, 3, 2, folder: Member, user: Member));
        Assert.False(Command(now: DateTimeOffset.FromUnixTimeSeconds(1000)).CanRetry);
        Assert.True(Command().CanRetry);
        Assert.False(Command().Retryable(DateTimeOffset.UtcNow.AddMinutes(16)));
    }

    [Fact]
    public void SqlReceiptsCoverTheFourLegacyActionsAndTheActualManagerDirectory()
    {
        var rows = Rec.ParseArray(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Teams", "Fixtures", "team-project-commands-v1.json")));
        var actions = new HashSet<string>();
        foreach (var node in rows)
        {
            var row = node!.AsObject();
            var action = TeamProjectActions.FromWire(row.Str("action"))!.Value; actions.Add(action.Wire());
            var command = new TeamProjectCommand(row.Str("account")!, Origin, action, row.Obj("body")!);
            Assert.Equal(command.Project, command.Confirmed(row.Obj("result")!).Project);
            var foreign = row.Obj("result")!.Clone(); foreign["account"] = Guest;
            Rejects(() => command.Confirmed(foreign));
        }
        Assert.Equal(new HashSet<string> { "create", "settings", "set_access", "reset_access" }, actions);
        var value = TeamFixtures.Load("team-project-management-v1");
        var directory = new TeamProjectManagementDetail(value.Obj("management")!, value.Str("managerAccount")!, Origin, value.Str("team")!, value.Str("project")!);
        Assert.Equal("team project", directory.Access.Name); Assert.Equal(7, directory.Members.Count); Assert.All(directory.Members, m => Assert.Null(m.VerifiedEmail));
    }

    [Fact]
    public void ActualSqlBranchReviewsAndMetadataReceipts()
    {
        var value = TeamFixtures.Load("team-project-archiving-v1"); var actions = new HashSet<string>();
        foreach (var node in value.Arr("reviews")!)
        {
            var row = node!.AsObject(); var result = row.Obj("result")!;
            var action = TeamProjectActions.FromWire(row.Obj("body")!.Str("operation"))!.Value;
            var reviewed = new TeamProjectStructureReview(result, row.Str("account")!, Origin, result.Str("team_id")!, result.Str("id")!, action);
            Assert.InRange(reviewed.Count, 1, 1000);
        }
        foreach (var node in value.Arr("commands")!)
        {
            var row = node!.AsObject();
            var action = TeamProjectActions.FromWire(row.Str("action"))!.Value; actions.Add(action.Wire());
            var command = new TeamProjectCommand(row.Str("account")!, Origin, action, row.Obj("body")!);
            Assert.Equal(command.Project, command.Confirmed(row.Obj("result")!).Project);
            if (action.Structural())
                foreach (var change in new[] { """{"affected_count":1001}""", """{"project_state_protocol":2}""", $$"""{"is_archived":{{(action != TeamProjectAction.Archive).ToString().ToLowerInvariant()}}}""", """{"ancestor_archived":"false"}""" })
                    Rejects(() => command.Confirmed(Merge(row.Obj("result")!, J(change))));
        }
        Assert.Equal(new HashSet<string> { "rename", "archive", "unarchive" }, actions);
    }

    [Fact]
    public void ActualSqlHierarchyReviewsAndReceipts()
    {
        var value = TeamFixtures.Load("team-project-hierarchy-v1"); var actions = new HashSet<string>();
        foreach (var node in value.Arr("reviews")!)
        {
            var row = node!.AsObject(); var result = row.Obj("result")!;
            var action = TeamProjectActions.FromWire(row.Obj("body")!.Str("operation"))!.Value;
            var reviewed = new TeamProjectHierarchyReview(result, row.Str("account")!, Origin, result.Str("team_id")!, result.Str("id")!, action);
            Assert.Equal(TeamValue.OptionalId(row.Obj("body")!, "parent_id"), reviewed.Parent);
        }
        foreach (var node in value.Arr("commands")!)
        {
            var row = node!.AsObject();
            var action = TeamProjectActions.FromWire(row.Str("action"))!.Value; actions.Add(action.Wire());
            var command = new TeamProjectCommand(row.Str("account")!, Origin, action, row.Obj("body")!);
            Assert.Equal(command.Project, command.Confirmed(row.Obj("result")!).Project);
            foreach (var patch in new[] { """{"project_hierarchy_protocol":2}""", $$"""{"parent_id":"{{command.Project}}"}""", """{"affected_count":1001}""", """{"is_archived":"false"}""", """{"ancestor_archived":"true"}""" })
                Rejects(() => command.Confirmed(Merge(row.Obj("result")!, J(patch))));
        }
        Assert.Equal(new HashSet<string> { "move", "create_subproject" }, actions);
    }

    [Fact]
    public void BranchReviewRejectsWrongScopeOperationBoundsAndProjection()
    {
        foreach (var change in new[] { $$"""{"account":"{{Guest}}"}""", $$"""{"team_id":"{{Member}}"}""", $$"""{"id":"{{Member}}"}""", """{"operation":"unarchive"}""", """{"revision":0}""", """{"team_revision":1.5}""",
            $$"""{"tree_token":"A{{new string('a', 63)}}"}""", """{"affected_count":1001}""", """{"affected_count":1.1}""", """{"affected_count":"4"}""", """{"is_archived":true}""", """{"project_state_protocol":null}""" })
            Rejects(() => Review(raw: Merge(ReviewRaw(), J(change))));
        var inherited = ReviewRaw(TeamProjectAction.Unarchive); inherited["ancestor_archived"] = true;
        Rejects(() => Review(TeamProjectAction.Unarchive, inherited));
        Rejects(() => Review(TeamProjectAction.Rename));
    }

    [Fact]
    public void ReviewedBranchCannotBeReusedForAnotherProjectAccountOrRevision()
    {
        var reviewed = Review();
        foreach (var (account, project, revision, action) in new[] { (Guest, Project, 2.0, TeamProjectAction.Archive), (Account, Member, 2.0, TeamProjectAction.Archive), (Account, Project, 3.0, TeamProjectAction.Archive), (Account, Project, 2.0, TeamProjectAction.Unarchive) })
            Rejects(() => TeamProjectCommand.Create(account, Origin, action, Team, project, 3, revision, review: reviewed));
        Rejects(() => TeamProjectCommand.Create(Account, Origin, TeamProjectAction.Rename, Team, Project, 3, 2, name: "New", review: reviewed));
    }

    [Fact]
    public void HierarchyReviewRejectsPartialMalformedOrCrossScopeValues()
    {
        foreach (var action in new[] { TeamProjectAction.Move, TeamProjectAction.CreateSubproject })
        {
            var original = HierarchyRaw(action);
            foreach (var key in original.Select(p => p.Key).ToList()) { var value = original.Clone(); value.Remove(key); Rejects(() => Hierarchy(action, value)); }
            foreach (var patch in new[] { """{"project_hierarchy_protocol":2}""", $$"""{"account":"{{Guest}}"}""", $$"""{"team_id":"{{Guest}}"}""", $$"""{"id":"{{Guest}}"}""", """{"operation":"rename"}""", $$"""{"parent_id":"{{Project}}"}""",
                """{"parent_revision":0}""", """{"tree_token":"unreviewed"}""", """{"affected_count":1001}""", """{"affected_count":1.5}""", """{"destination_archived":"true"}""", """{"is_archived":0}""" })
                Rejects(() => Hierarchy(action, Merge(original, J(patch))));
        }
        foreach (var patch in new[] { """{"revision":1}""", """{"affected_count":2}""", """{"is_archived":true}""", """{"parent_id":null,"parent_revision":null,"destination_archived":false}""" })
            Rejects(() => Hierarchy(TeamProjectAction.CreateSubproject, Merge(HierarchyRaw(TeamProjectAction.CreateSubproject), J(patch))));
        Assert.Null(Hierarchy(raw: Merge(HierarchyRaw(), J("""{"parent_id":null,"parent_revision":null,"destination_archived":false}"""))).Parent);
        foreach (var patch in new[] { """{"parent_id":null}""", """{"parent_id":null,"parent_revision":null}""" })
            Rejects(() => Hierarchy(raw: Merge(HierarchyRaw(), J(patch))));
    }

    [Fact]
    public void HierarchyReviewCannotBeReusedAcrossAccountProjectActionOrRevision()
    {
        var reviewed = Hierarchy();
        foreach (var (account, origin, team, project, revision, action) in new[]
        {
            (Guest, Origin, Team, Project, 2.0, TeamProjectAction.Move), (Account, "https://other.example", Team, Project, 2.0, TeamProjectAction.Move), (Account, Origin, Guest, Project, 2.0, TeamProjectAction.Move),
            (Account, Origin, Team, Guest, 2.0, TeamProjectAction.Move), (Account, Origin, Team, Project, 3.0, TeamProjectAction.Move), (Account, Origin, Team, Project, 2.0, TeamProjectAction.Archive),
        })
            Rejects(() => TeamProjectCommand.Create(account, origin, action, team, project, 3, revision, hierarchy: reviewed));
        Rejects(() => TeamProjectCommand.Create(Account, Origin, TeamProjectAction.Move, Team, Project, 4, 2, hierarchy: reviewed));
        foreach (var action in new[] { TeamProjectAction.Move, TeamProjectAction.CreateSubproject })
        {
            var original = Command(action);
            foreach (var patch in new[] { $$"""{"parent_id":"{{Project}}"}""", """{"affected_count":0}""", """{"parent_revision":null}""", """{"is_archived":"false"}""", """{"destination_archived":null}""", $$"""{"tree_token":"{{new string('B', 64)}}"}""" })
                Rejects(() => new TeamProjectCommand(Account, Origin, action, Merge(original.Body, J(patch))));
        }
    }

    // ---- member directory and rules

    [Fact]
    public void ResetNeverMistakesTeamDefaultForRevocation()
    {
        var normal = Detail(); var member = normal.Members[1]; var guest = normal.Members[2];
        Assert.Equal(TeamProjectRole.Viewer, normal.Effective(member)); Assert.True(normal.CanReset(member)); Assert.True(normal.CanReset(guest));
        Assert.Contains("Editor", normal.ResetDescription(member)); Assert.Contains("lose access", normal.ResetDescription(guest));
        var paused = Detail(DetailRaw(paused: true)); Assert.False(paused.CanReset(paused.Members[1])); Assert.True(paused.CanReset(paused.Members[2]));
        var pausedManager = Detail(DetailRaw(paused: true, grant: "manager")); Assert.True(pausedManager.CanReset(pausedManager.Members[1]));
        var privatePaused = Detail(DetailRaw(visibility: "private", paused: true)); Assert.True(privatePaused.CanReset(privatePaused.Members[1]));
        Assert.False(normal.CanReset(normal.Members[0])); Assert.Empty(normal.Roles(normal.Members[0]));
        Assert.Equal([TeamProjectRole.Editor, TeamProjectRole.Viewer], normal.Roles(guest)); Assert.Empty(paused.Roles(paused.Members[1]));
        Assert.Equal(TeamProjectRole.Manager, normal.Effective(normal.Members[0]));
    }

    [Fact]
    public void ManagerDirectoryCannotLeakThroughLowerRolesOrAcceptDuplicates()
    {
        foreach (var role in new[] { "editor", "viewer" })
        {
            var value = DetailRaw(role); value["eligible_members"] = new JsonArray(); Rejects(() => Detail(value));
            value = DetailRaw(role); value["grants"] = new JsonArray(); Rejects(() => Detail(value));
        }
        var dup = DetailRaw(); dup["eligible_members"] = new JsonArray(dup["eligible_members"]!.AsArray().Concat(dup["eligible_members"]!.AsArray()).Select(n => n!.DeepClone()).ToArray()); Rejects(() => Detail(dup));
        var empty = DetailRaw(); empty["eligible_members"] = new JsonArray(); Rejects(() => Detail(empty));
        var email = DetailRaw(); email["eligible_members"] = new JsonArray(new JsonObject { ["user_id"] = Account, ["role"] = "owner", ["verified_email"] = "private@example.invalid" }); Rejects(() => Detail(email));
    }

    static TeamProjectAccess Access(string id, string? parent, string role = "manager", JsonObject? patch = null, string origin = Origin)
    {
        var row = Merge(DetailRaw(role), J($$"""{"id":"{{id}}","project_hierarchy_protocol":1,"parent_id":{{(parent is null ? "null" : "\"" + parent + "\"")}},"parent_unavailable":false}"""));
        if (patch is not null) row = Merge(row, patch);
        return new TeamProjectAccess(row, Account, origin, Team, id);
    }

    [Fact]
    public void MoveDestinationsExcludeSourceDescendantsCurrentParentAndLowerRoles()
    {
        var source = Access(Project, Member); var parent = Access(Member, null); var child = Access(Guest, Project);
        const string other = "ea340000-0000-4000-8000-000000000006", lower = "ea340000-0000-4000-8000-000000000007", paused = "ea340000-0000-4000-8000-000000000008";
        var destination = Access(other, null, patch: J("""{"project_state_protocol":1,"is_archived":true,"ancestor_archived":false}"""));
        var choices = TeamProjectMoveOptions.Destinations(source, [source, parent, child, destination, Access(lower, null, "viewer"), Access(paused, null, patch: J("""{"setup_paused":true}"""))]);
        Assert.Equal([other], choices.Select(c => c.Id)); Assert.True(choices[0].Archive!.Own);
        Assert.Empty(TeamProjectMoveOptions.Destinations(Access(Project, Member, "viewer"), [destination]));
    }

    [Fact]
    public void MoveDestinationsRejectKnownCyclesAndCrossScopeCatalogRows()
    {
        const string one = "ea340000-0000-4000-8000-000000000006", two = "ea340000-0000-4000-8000-000000000007";
        var source = Access(Project, null);
        Assert.Empty(TeamProjectMoveOptions.Destinations(source, [Access(one, two), Access(two, one)]));
        Assert.Empty(TeamProjectMoveOptions.Destinations(source, [Access(one, null, origin: "https://other.example")]));
        Assert.Empty(TeamProjectMoveOptions.Destinations(Detail().Access, [Access(one, null)]));
    }

    [Fact]
    public void MoveDestinationsAreSortedByNameThenId()
    {
        var source = Access(Project, Member);
        var named = (string id, string name) => Access(id, null, patch: J($$"""{"name":"{{name}}"}"""));
        var list = TeamProjectMoveOptions.Destinations(source, [source, named("ea340000-0000-4000-8000-000000000012", "Project 10"), named("ea340000-0000-4000-8000-000000000011", "project 2"), named("ea340000-0000-4000-8000-000000000010", "Archive")]);
        Assert.Equal(["Archive", "project 2", "Project 10"], list.Select(p => p.Name!));
    }

    // ---- command model

    sealed class FlakyVault : ISecretVault
    {
        public readonly Dictionary<string, string> Values = [];
        public bool FailWrite, FailRemove;
        public string? Get(string key) => Values.GetValueOrDefault(key);
        public void Set(string key, string value) { if (FailWrite) throw new IOException("write"); Values[key] = value; }
        public bool Remove(string key) { if (FailRemove) throw new IOException("remove"); return Values.Remove(key); }
    }

    sealed class Peer(string account = Account) : ITeamProjectManagementService
    {
        public string Account { get; } = account;
        public string Origin => TeamProjectManagementTests.Origin;
        public readonly List<TeamProjectCommand> Calls = [];
        public readonly Dictionary<string, TeamProjectCommandReceipt> Applied = [];
        public bool LoseReply, Foreign;
        public TaskCompletionSource? Hold;
        public Func<Task<string>>? Fence;
        public Func<string, Task<TeamProjectManagementDetail>>? DetailRead;

        public async Task<TeamProjectCommandReceipt> CommandAsync(TeamProjectCommand command, CancellationToken ct = default)
        {
            Calls.Add(command);
            if (Hold is { } hold) await hold.Task;
            var raw = new JsonObject
            {
                ["protocol"] = 1, ["account"] = Foreign ? Guest : command.Account, ["team_id"] = command.Team, ["id"] = command.Project, ["request_id"] = command.Id, ["team_revision"] = command.Body["team_revision"]!.DeepClone(),
                ["revision"] = command.Action.Creation() ? 1 : command.Body["revision"]!.GetValue<double>() + 1,
            };
            if (command.Action.Structural()) { raw["project_state_protocol"] = 1; raw["is_archived"] = command.Action == TeamProjectAction.Archive; raw["ancestor_archived"] = false; raw["affected_count"] = command.Body["affected_count"]!.DeepClone(); }
            if (command.Action.Hierarchical()) { raw["project_hierarchy_protocol"] = 1; raw["parent_id"] = command.Body["parent_id"]?.DeepClone(); raw["affected_count"] = command.Body["affected_count"]!.DeepClone(); raw["is_archived"] = command.Body["is_archived"]!.DeepClone(); raw["ancestor_archived"] = command.Body["destination_archived"]!.DeepClone(); }
            if (!Applied.TryGetValue(command.Id, out var result)) Applied[command.Id] = result = new TeamProjectCommandReceipt(raw);
            if (LoseReply) { LoseReply = false; throw new BackendException(BackendErrorKind.Offline, "offline"); }
            return result;
        }

        public Task<string> FenceAsync(CancellationToken ct = default) => Fence!();
        public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => Task.FromResult(Organization());
        public Task<TeamProjectPage> PageAsync(string team, string? after = null, CancellationToken ct = default) => Task.FromResult(Page());
        public Task<TeamProjectManagementDetail> DetailAsync(string team, string project, CancellationToken ct = default) => DetailRead!(project);
        public Task<TeamProjectStructureReview> StructureReviewAsync(string team, string project, TeamProjectAction action, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<TeamProjectHierarchyReview> HierarchyReviewAsync(string team, string project, string? parent, TeamProjectAction action, CancellationToken ct = default) => throw new NotSupportedException();
    }

    static TeamCommandVault Vault(ISecretVault secrets) => new(secrets, TeamProjectCommand.StoragePrefix);

    [Fact]
    public async Task ALostReplySurvivesRelaunchAndReusesTheSameProjectRequest()
    {
        var secrets = new FlakyVault(); var vault = Vault(secrets); var peer = new Peer { LoseReply = true };
        var model = new TeamProjectCommandModel(peer, vault);
        var command = Command(); await model.SendAsync(command);
        Assert.Equal(command, model.Pending); Assert.Single(peer.Applied);
        Assert.Single(secrets.Values); Assert.StartsWith(TeamProjectCommand.StoragePrefix + Account + ".", secrets.Values.Keys.Single());
        model.Close();
        model = new TeamProjectCommandModel(peer, vault); await model.LoadAsync(); await model.RetryAsync();
        Assert.Null(model.Pending); Assert.Equal([command, command], peer.Calls, TeamProjectCommandEquality.Instance); Assert.Single(peer.Applied); Assert.NotNull(model.Receipt);
        Assert.Equal("Project created", model.Success); Assert.Empty(secrets.Values);
    }

    sealed class TeamProjectCommandEquality : IEqualityComparer<TeamProjectCommand>
    {
        public static readonly TeamProjectCommandEquality Instance = new();
        public bool Equals(TeamProjectCommand? a, TeamProjectCommand? b) => a is not null && a.Equals(b);
        public int GetHashCode(TeamProjectCommand c) => c.GetHashCode();
    }

    [Fact]
    public async Task APrivateWriteFailurePreventsSendAndAClearFailureRetainsTheIntent()
    {
        var secrets = new FlakyVault(); var peer = new Peer();
        var model = new TeamProjectCommandModel(peer, Vault(secrets));
        secrets.FailWrite = true; await model.SendAsync(Command());
        Assert.Empty(peer.Calls); Assert.Equal("The project request couldn’t be opened or prepared. Try again.", model.Message);
        secrets.FailWrite = false; secrets.FailRemove = true;
        var command = Command(); await model.SendAsync(command);
        Assert.Equal(command, model.Pending);
        secrets.FailRemove = false; await model.RetryAsync();
        Assert.Null(model.Pending); Assert.Single(peer.Applied);
    }

    [Fact]
    public async Task LateForeignAndAccountChangedRepliesCannotClearTheJournal()
    {
        var secrets = new FlakyVault(); var vault = Vault(secrets); var peer = new Peer { Hold = new TaskCompletionSource() };
        var current = true;
        var model = new TeamProjectCommandModel(peer, vault, () => current);
        var command = Command();
        var task = model.SendAsync(command);
        await Wait.Until(() => peer.Calls.Count == 1, "the held call");
        current = false; model.Close(); peer.Hold.SetResult(); await task;
        Assert.Equal(command, TeamProjectCommand.FromJson(vault.Pending(Account, Origin)!)); Assert.Null(model.Receipt);
        peer.Hold = null; peer.Foreign = true; peer.Applied.Clear();
        var retry = new TeamProjectCommandModel(peer, vault); await retry.LoadAsync(); await retry.RetryAsync();
        Assert.Equal(command, retry.Pending); Assert.Null(retry.Receipt);
        Assert.Equal("This request couldn’t be confirmed. Check the latest project details before trying again; the request won’t be replaced automatically.", retry.Message);
    }

    [Fact]
    public async Task ProjectAndTeamJournalsCannotReplaceOrClearOneAnother()
    {
        var secrets = new FlakyVault();
        var team = new TeamCommandVault(secrets, "team-organization-command-v1."); var project = Vault(secrets);
        var org = TeamOrganizationCommand.Create(Account, Origin, TeamOrganizationAction.Create, name: "Studio");
        team.Begin(Account, Origin, org.ToJson()); project.Begin(Account, Origin, Command().ToJson());
        Assert.Equal(2, secrets.Values.Count); project.RemoveAccount(Account, Origin);
        Assert.Equal(org.ToJson(), team.Pending(Account, Origin)); Assert.Null(project.Pending(Account, Origin));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task AnExpiredOrReplacedRequestIsRefusedAndAnOtherRequestCannotBeSavedOverIt()
    {
        var secrets = new FlakyVault(); var peer = new Peer { LoseReply = true };
        var model = new TeamProjectCommandModel(peer, Vault(secrets));
        var first = Command(); await model.SendAsync(first);
        await model.SendAsync(Command(TeamProjectAction.Rename));
        Assert.Equal(first, model.Pending); Assert.StartsWith("This request couldn’t be confirmed.", model.Message);
        await model.RetryAsync(DateTimeOffset.UtcNow.AddMinutes(30));
        Assert.Contains("expired", model.Message!, StringComparison.OrdinalIgnoreCase);
        await model.ClearReviewedRequestAsync(first);
        Assert.Null(model.Pending); Assert.Empty(secrets.Values);
    }

    [Theory]
    [InlineData(TeamProjectAction.Archive)]
    [InlineData(TeamProjectAction.Move)]
    [InlineData(TeamProjectAction.CreateSubproject)]
    public async Task LostReviewedRepliesKeepTheExactBranchAcrossRelaunch(TeamProjectAction action)
    {
        var secrets = new FlakyVault(); var vault = Vault(secrets); var peer = new Peer { LoseReply = true };
        var command = Command(action);
        var model = new TeamProjectCommandModel(peer, vault);
        await model.SendAsync(command); Assert.Equal(command, model.Pending); Assert.Null(model.Receipt);
        model.Close(); model = new TeamProjectCommandModel(peer, vault);
        await model.LoadAsync(); await model.RetryAsync();
        Assert.Equal(2, peer.Calls.Count); Assert.Single(peer.Applied); Assert.Null(model.Pending); Assert.Equal(action.Success(), model.Success);
    }

    // ---- browser

    [Fact]
    public async Task AnAccessFenceChangeAndALateAccountReadNeverPublishProjectNames()
    {
        var calls = 0; var current = true;
        var browser = new TeamProjectBrowser(Account, Origin, Team, () => current, () => Task.FromResult(new string(++calls == 1 ? 'a' : 'b', 64)), () => Task.FromResult(Organization()), _ => Task.FromResult(Page()), _ => Task.FromResult(Detail()));
        await browser.RefreshAsync();
        Assert.Empty(browser.Projects); Assert.NotNull(browser.Message); Assert.Null(browser.Team);

        var held = new TaskCompletionSource<TeamProjectManagementDetail>();
        var late = new TeamProjectBrowser(Account, Origin, Team, () => current, () => Task.FromResult(new string('a', 64)), () => Task.FromResult(Organization()), _ => Task.FromResult(Page()), _ => held.Task);
        var refresh = late.RefreshAsync(Project);
        current = false; late.Invalidate(); held.SetResult(Detail()); await refresh;
        Assert.Null(late.Detail); Assert.Null(late.Team); Assert.Empty(late.Projects);
    }

    [Fact]
    public async Task ABrowserPublishesAPageOnlyWhenEverythingAgrees()
    {
        var browser = TeamProjectBrowser.For(new Peer { Fence = () => Task.FromResult(new string('c', 64)), DetailRead = _ => Task.FromResult(Detail()) }, Team);
        await browser.RefreshAsync();
        Assert.Equal("Studio", browser.Team!.Team.Name); Assert.Single(browser.Projects); Assert.False(browser.SetupPaused); Assert.Null(browser.Message);
        await browser.RefreshAsync(Project);
        Assert.Equal(Project, browser.Detail!.Access.Id); Assert.Empty(browser.Projects);
        var wrong = TeamProjectBrowser.For(new Peer { Fence = () => Task.FromResult("short"), DetailRead = _ => Task.FromResult(Detail()) }, Team);
        await wrong.RefreshAsync(); Assert.Null(wrong.Team); Assert.Equal(TeamProjectBrowser.RefreshMessage, wrong.Message);
    }

    [Fact]
    public async Task TheBrowserShowsTheMacMessagesAndTheGateOffNotice()
    {
        static TeamProjectBrowser With(Exception error) => TeamProjectBrowser.For(new Peer { Fence = () => throw error }, Team);
        var gate = With(new TeamWorkspaceUnavailable()); await gate.RefreshAsync();
        Assert.True(gate.Unavailable); Assert.Equal(TeamMessages.Unavailable, gate.Message);
        var auth = With(new BackendException(BackendErrorKind.AuthRequired, "x")); await auth.RefreshAsync();
        Assert.Equal("Sign in again to view this team’s projects.", auth.Message); Assert.False(auth.Unavailable);
        var gone = With(new TeamProjectAccessUnavailable()); await gone.RefreshAsync();
        Assert.Equal("This project is no longer available to your account.", gone.Message);
        var other = With(new BackendException(BackendErrorKind.Offline, "net")); await other.RefreshAsync();
        Assert.Equal("Project details couldn’t be refreshed. Try again when you’re connected.", other.Message);
    }

    // ---- the hosted client (scripted transport, never the network)

    static JsonObject FxPage(string account, string team, string project)
    {
        var row = new JsonObject { ["id"] = project, ["team_id"] = team, ["revision"] = 1, ["visibility"] = "team", ["folder_id"] = null, ["role"] = "editor", ["can_edit_tasks"] = false, ["can_manage_access"] = false };
        return new JsonObject { ["protocol"] = 1, ["account"] = account, ["team_id"] = team, ["team_revision"] = 3, ["team_state"] = "active", ["setup_paused"] = false, ["task_writes_enabled"] = false, ["projects"] = new JsonArray(row), ["next_cursor"] = null };
    }

    [Fact]
    public async Task TheClientSendsTheActionEnvelopeBoundedUncachedAndAccountScoped()
    {
        await using var fx = new Fx();
        var client = new TeamProjectManagementClient(fx.Backend);
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_projects", _ => (200, FxPage(Fx.Account, Team, Project).ToJsonString()));
        var page = await client.PageAsync(Team);
        Assert.Equal(Project, page.Projects.Single().Id);
        await Assert.ThrowsAsync<BackendException>(() => client.PageAsync(Team, "not-an-id"));
        var request = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_projects").Single();
        Assert.Equal("""{"_action":"list","_body":{"team_id":"ea340000-0000-4000-8000-000000000002","limit":50}}""", request.Body);
        Assert.Equal("no-store", request.Header("Cache-Control"));
    }

    [Fact]
    public async Task TheClientMapsSignInRevocationAndMissingFunctionAsTheMacDoes()
    {
        await using var fx = new Fx();
        var client = new TeamProjectManagementClient(fx.Backend);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_projects", 404, """{"code":"PT404"}""", once: true);
        await Assert.ThrowsAsync<TeamProjectAccessUnavailable>(() => client.PageAsync(Team));
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_projects", 404, """{"code":"PGRST202","message":"private server details"}""", once: true);
        await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => client.PageAsync(Team));
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_projects", 403, """{"code":"28000","message":"private server details"}""", once: true);
        var auth = await Assert.ThrowsAsync<BackendException>(() => client.PageAsync(Team));
        Assert.Equal(BackendErrorKind.AuthRequired, auth.Kind); Assert.DoesNotContain("private", auth.Message);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_projects", 400, """{"code":"P0001","message":"private server details"}""", once: true);
        var invalid = await Assert.ThrowsAsync<BackendException>(() => client.PageAsync(Team));
        Assert.Equal(TeamValue.InvalidMessage, invalid.Message);
    }

    [Fact]
    public async Task TheClientRefusesAnOversizedAnswerAndChecksReviewsAgainstTheRequestedDestination()
    {
        await using var fx = new Fx();
        var client = new TeamProjectManagementClient(fx.Backend);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_projects", 200, new string(' ', 1_000_001), once: true);
        await Assert.ThrowsAsync<BackendException>(() => client.PageAsync(Team));

        var raw = HierarchyRaw(); raw["account"] = Fx.Account; raw["parent_id"] = Member;
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_projects", _ => (200, raw.ToJsonString()));
        var reviewed = await client.HierarchyReviewAsync(Team, Project, Member, TeamProjectAction.Move);
        Assert.Equal(Member, reviewed.Parent);
        await Assert.ThrowsAsync<BackendException>(() => client.HierarchyReviewAsync(Team, Project, null, TeamProjectAction.Move));
        var sent = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_projects").Last().Json;
        Assert.Equal("review_hierarchy", sent.Str("_action"));
        Assert.Equal($$"""{"team_id":"{{Team}}","project_id":"{{Project}}","parent_id":null,"operation":"move"}""", sent["_body"]!.ToJsonString(Rec.Compact));
    }

    [Fact]
    public async Task TheClientSendsACommandUnderItsActionNameAndConfirmsTheReceipt()
    {
        await using var fx = new Fx();
        var client = new TeamProjectManagementClient(fx.Backend);
        var command = TeamProjectCommand.Create(Fx.Account, Fx.Host, TeamProjectAction.Rename, Team, Project, 3, 2, name: "Reading room");
        var reply = new JsonObject { ["protocol"] = 1, ["account"] = Fx.Account, ["team_id"] = Team, ["id"] = Project, ["request_id"] = command.Id, ["team_revision"] = 3, ["revision"] = 3 };
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_projects", _ => (200, reply.ToJsonString()));
        var receipt = await client.CommandAsync(command);
        Assert.Equal(Project, receipt.Project);
        var sent = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_projects").Single().Json;
        Assert.Equal("rename", sent.Str("_action")); Assert.True(Rec.Same(command.Body, sent["_body"]));
        var foreign = TeamProjectCommand.Create(Other, Fx.Host, TeamProjectAction.Rename, Team, Project, 3, 2, name: "Reading room");
        await Assert.ThrowsAsync<OperationCanceledException>(() => client.CommandAsync(foreign));
        var otherServer = TeamProjectCommand.Create(Fx.Account, "https://other.example", TeamProjectAction.Rename, Team, Project, 3, 2, name: "Reading room");
        await Assert.ThrowsAsync<OperationCanceledException>(() => client.CommandAsync(otherServer));
        Assert.Single(fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_projects"));
    }
}
