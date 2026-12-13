using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>Ported from the Mac's TeamWorkflowRunTests and TeamWorkflowRunCommandTests: planning, the saved request, recovery, destinations and the hosted client.</summary>
public class TeamWorkflowRunTests
{
    const string Account = Fx.Account;
    const string Origin = Fx.Host;
    const string TeamId = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa";
    const string ProjectA = "bbbbbbbb-1111-4111-8111-bbbbbbbbbbbb";
    const string Folder = "cccccccc-1111-4111-8111-cccccccccccc";
    const string Run = "dddddddd-1111-4111-8111-dddddddddddd";
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    static JsonObject J(string s) => Rec.ParseObject(s);
    static readonly TeamOrganization Team = new(TeamId, "Studio", TeamOrganizationRole.Admin, false, 4);

    static Snapshot Fixture()
    {
        var root = new JsonObject { ["id"] = "root", ["user_id"] = Account, ["name"] = "Launch", ["parent_id"] = null, ["is_archived"] = false };
        var section = J("""{"id":"section","name":"Prepare","project_id":"root","order_index":0}""");
        var label = J("""{"id":"label","name":"Studio","color":"#123456"}""");
        var task = MultiLineCapture.NewTask(Account, "root", Now);
        task["id"] = "source"; task["title"] = "Design review"; task["section_id"] = "section"; task["due_date"] = "2026-10-20";
        task["labels"] = new JsonArray("label");
        var sub = MultiLineCapture.NewTask(Account, "", Now); sub["title"] = "Prepare outline";
        task["subtasks"] = new JsonArray(sub);
        var loose = MultiLineCapture.NewTask(Account, "root", Now); loose["id"] = "loose"; loose["title"] = "Follow up";
        return new Snapshot { Tables = new() { ["projects"] = [root], ["sections"] = [section], ["tasks"] = [task, loose], ["labels"] = [label] } };
    }

    static TeamWorkflowSource ProjectSource()
    {
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", Fixture(), Now).Document;
        return TeamWorkflowSource.FromPersonal(new JsonObject { ["id"] = "eeeeeeee-1111-4111-8111-eeeeeeeeeeee", ["user_id"] = Account, ["name"] = "Launch kit", ["document"] = doc });
    }

    static TeamWorkflowSource TaskSource(string title = "One task")
    {
        var task = MultiLineCapture.NewTask(Account, "root", Now); task["id"] = "one"; task["title"] = title;
        var snapshot = new Snapshot { Tables = new() { ["projects"] = [new JsonObject { ["id"] = "root", ["user_id"] = Account, ["name"] = "R" }], ["tasks"] = [task] } };
        var doc = ProjectTemplate.Capture(ProjectTemplateKind.Task, "one", snapshot, Now).Document;
        return TeamWorkflowSource.FromPersonal(new JsonObject { ["id"] = "eeeeeeee-2222-4222-8222-eeeeeeeeeeee", ["user_id"] = Account, ["name"] = "Single", ["document"] = doc });
    }

    static TeamWorkflowProject Access(string id = ProjectA, TeamProjectRole role = TeamProjectRole.Editor, bool? archived = false, bool? parentUnavailable = false, bool active = true, bool paused = false, string? name = "Plan", double teamRevision = 4)
        => new(id, TeamId, Account, Origin, 2, teamRevision, active, paused, role, TeamWorkflowVisibility.Team, null, name, archived, parentUnavailable, null);

    static TeamWorkflowRunPlan NewProjectPlan(TeamWorkflowDestination? destination = null, bool headings = false, TeamWorkflowSource? source = null, TeamOrganization? team = null)
        => new(source ?? ProjectSource(), Account, Origin, team ?? Team, destination ?? TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team, Folder), "  Spring launch  ", new DateOnly(2026, 11, 2), Run, Now, headings);

    static Dictionary<string, List<string>> Bases(TeamWorkflowRunPlan plan) => plan.Orders.ToDictionary(o => o.Key, _ => new List<string> { "ffffffff-0000-4000-8000-000000000001" });

    static void Rejects(Action act) => Assert.Throws<BackendException>(act);

    // ---- planning

    [Fact]
    public void ProjectTemplatePlansANewSharedProjectWithInlineLabelNamesAndTeamRows()
    {
        var plan = NewProjectPlan();
        Assert.Equal("1 project · 1 section · 2 tasks · 1 checklist item", plan.ContentsSummary);
        Assert.Equal("Spring launch", plan.Projects[0].Str("name"));
        Assert.Equal(TeamId, plan.Projects[0].Str("team_id")); Assert.Equal("team", plan.Projects[0].Str("visibility"));
        var task = plan.Tasks.Single(t => t.Str("title") == "Design review");
        Assert.Equal(["Studio"], task.Arr("labels")!.Select(l => l!.GetValue<string>()));
        Assert.Equal("2026-10-01T12:00:00Z", task.Str("created_at"));
        Assert.Equal("2026-11-02", task.Str("due_date"));
        var child = task.Arr("subtasks")!.Single()!.AsObject();
        Assert.True(child.Select(p => p.Key).All(k => new[] { "is_heading", "id", "title", "description", "completed", "completed_at", "priority", "due_date", "due_time", "deadline_date", "duration_minutes", "time_zone", "labels", "subtasks" }.Contains(k)));
        var ids = plan.Projects.Concat(plan.Sections).Concat(plan.Tasks).Select(r => r.Id()).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal(2, plan.Orders.Sum(o => o.Tasks.Count));
        Assert.DoesNotContain("Design review", plan.ToString());
    }

    [Fact]
    public void RunsAreDeterministicSoARetryRepeatsTheSameIds()
    {
        var source = ProjectSource();
        var a = NewProjectPlan(source: source); var b = NewProjectPlan(source: source);
        Assert.True(Rec.Same(a.RequestBody(Bases(a)), b.RequestBody(Bases(b))));
        var other = new TeamWorkflowRunPlan(source, Account, Origin, Team, TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team), "x", null, "dddddddd-2222-4222-8222-dddddddddddd", Now);
        Assert.NotEqual(a.Tasks[0].Id(), other.Tasks[0].Id());
    }

    [Fact]
    public void TaskTemplatesGoIntoAnExistingProjectWithAnExplicitOrder()
    {
        var plan = new TeamWorkflowRunPlan(TaskSource(), Account, Origin, Team, TeamWorkflowDestination.Existing(Access()), "", null, Run, Now);
        Assert.Empty(plan.Projects); Assert.Equal("1 task", plan.ContentsSummary);
        var order = Assert.Single(plan.Orders);
        Assert.Equal(ProjectA, order.Project); Assert.Null(order.Section); Assert.Equal([plan.Tasks[0].Id()], order.Tasks);
        var command = TeamWorkflowRunCommand.From(plan, Bases(plan));
        Assert.Equal("project", command.Body.Obj("destination")!.Str("mode"));
        Assert.Equal(2, (int)command.Body.Obj("destination")!["revision"]!.GetValue<double>());
    }

    [Fact]
    public void DestinationsMustBeEligibleAndMatchTheTemplateKind()
    {
        var task = TaskSource();
        foreach (var bad in new[]
        {
            Access(role: TeamProjectRole.Viewer), Access(archived: true), Access(archived: null), Access(parentUnavailable: true), Access(parentUnavailable: null),
            Access(active: false), Access(paused: true), Access(teamRevision: 3),
        })
            Rejects(() => new TeamWorkflowRunPlan(task, Account, Origin, Team, TeamWorkflowDestination.Existing(bad), "", null, Run, Now));
        Rejects(() => new TeamWorkflowRunPlan(ProjectSource(), Account, Origin, Team, TeamWorkflowDestination.Existing(Access()), "x", null, Run, Now));
        Rejects(() => new TeamWorkflowRunPlan(task, Account, Origin, Team, TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team), "x", null, Run, Now));
        Rejects(() => NewProjectPlan(team: Team with { Role = TeamOrganizationRole.Guest }));
        Rejects(() => NewProjectPlan(team: Team with { Archived = true }));
        Rejects(() => new TeamWorkflowRunPlan(ProjectSource(), Account, Origin, Team, TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team), "   ", null, Run, Now));
        Rejects(() => new TeamWorkflowRunPlan(ProjectSource(), Account, Origin, Team, TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team, "not-an-id"), "x", null, Run, Now));
    }

    [Fact]
    public void ANewProjectParentMustBeAnActiveManagerProject()
    {
        var parent = Access(role: TeamProjectRole.Manager);
        var plan = NewProjectPlan(TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Private, Folder, parent));
        var body = plan.RequestBody(Bases(plan));
        Assert.Equal(ProjectA, body.Obj("destination")!.Str("parent_id")); Assert.Equal("private", body.Obj("destination")!.Str("visibility"));
        Assert.Equal("private", plan.Projects[0].Str("visibility"));
        Rejects(() => NewProjectPlan(TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team, null, Access(role: TeamProjectRole.Editor))));
        Rejects(() => NewProjectPlan(TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team, null, Access(role: TeamProjectRole.Manager, archived: true))));
    }

    [Fact]
    public void SourcesAreCheckedForTheAccountAndTeamTemplatesCarryTheirRevision()
    {
        var foreign = new JsonObject { ["id"] = "eeeeeeee-1111-4111-8111-eeeeeeeeeeee", ["user_id"] = "someone-else", ["name"] = "x", ["document"] = ProjectSource().Document.DeepClone() };
        Rejects(() => NewProjectPlan(source: TeamWorkflowSource.FromPersonal(foreign)));
        var source = ProjectSource();
        var plan = NewProjectPlan(source: source);
        plan.Verify(source, Team, TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team, Folder));
        Rejects(() => plan.Verify(source, Team with { Revision = 5 }, TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team, Folder)));
        Rejects(() => plan.Verify(source, Team, TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Private, Folder)));
        Rejects(() => plan.Verify(ProjectSource(), Team, TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team, Folder)));
    }

    [Fact]
    public void RepeatingChecklistItemsAreRefusedAndHeadingsNeedClientSupport()
    {
        var doc = TaskSource().Document.Clone();
        var task = (JsonObject)((JsonArray)doc["tasks"]!)[0]!;
        var child = new JsonObject { ["id"] = "child", ["title"] = "Repeating", ["is_recurring"] = true, ["recurrence_pattern"] = new JsonObject { ["type"] = "daily", ["interval"] = 1 }, ["repeat_start_offset"] = 0 };
        task["subtasks"] = new JsonArray(child);
        var source = TeamWorkflowSource.FromPersonal(new JsonObject { ["id"] = "eeeeeeee-3333-4333-8333-eeeeeeeeeeee", ["user_id"] = Account, ["name"] = "R", ["document"] = doc });
        try { _ = new TeamWorkflowRunPlan(source, Account, Origin, Team, TeamWorkflowDestination.Existing(Access()), "", null, Run, Now); Assert.Fail("expected refusal"); }
        catch (BackendException) { }
        catch (FeatureFailure) { }

        var headingDoc = TaskSource().Document.Clone(); headingDoc["version"] = 2; headingDoc["capabilities"] = new JsonArray("task_headings");
        ((JsonObject)((JsonArray)headingDoc["tasks"]!)[0]!)["is_heading"] = false;
        var heading = TeamWorkflowSource.FromPersonal(new JsonObject { ["id"] = "eeeeeeee-4444-4444-8444-eeeeeeeeeeee", ["user_id"] = Account, ["name"] = "H", ["document"] = headingDoc });
        Rejects(() => new TeamWorkflowRunPlan(heading, Account, Origin, Team, TeamWorkflowDestination.Existing(Access()), "", null, Run, Now, supportsHeadings: false));
        var plan = new TeamWorkflowRunPlan(heading, Account, Origin, Team, TeamWorkflowDestination.Existing(Access()), "", null, Run, Now, supportsHeadings: true);
        Assert.True(plan.SupportsHeadings);
        Assert.Equal(1, plan.RequestBody(Bases(plan))["workflow_types_protocol"]!.GetValue<int>());
        Assert.False(NewProjectPlan().SupportsHeadings);
        Assert.False(NewProjectPlan().RequestBody(Bases(NewProjectPlan())).ContainsKey("workflow_types_protocol"));
    }

    [Fact]
    public void BaseOrdersMustMatchTheGroupsAndNeverContainNewTasks()
    {
        var plan = NewProjectPlan();
        var bases = Bases(plan);
        _ = plan.RequestBody(bases);
        Rejects(() => plan.RequestBody(new Dictionary<string, List<string>>()));
        var extra = new Dictionary<string, List<string>>(bases) { ["group:x:none"] = [] };
        Rejects(() => plan.RequestBody(extra));
        var overlapping = bases.ToDictionary(p => p.Key, _ => new List<string> { plan.Tasks[0].Id() });
        Rejects(() => plan.RequestBody(overlapping));
        var duplicated = bases.ToDictionary(p => p.Key, _ => new List<string> { "ffffffff-0000-4000-8000-000000000001", "ffffffff-0000-4000-8000-000000000001" });
        Rejects(() => plan.RequestBody(duplicated));
    }

    // ---- the saved request

    static TeamWorkflowRunCommand Command(TeamWorkflowRunPlan? plan = null)
    {
        plan ??= NewProjectPlan();
        return TeamWorkflowRunCommand.From(plan, Bases(plan));
    }

    static JsonObject Receipt(TeamWorkflowRunCommand c, bool replayed = false)
    {
        var tasks = new JsonArray(c.Body.Arr("tasks")!.Select(t => (JsonNode?)new JsonObject { ["id"] = t!["id"]!.DeepClone(), ["generation"] = t["task_generation"]!.DeepClone(), ["project_id"] = t["project_id"]!.DeepClone() }).ToArray());
        return new JsonObject
        {
            ["run_protocol"] = 1, ["account"] = Account, ["team_id"] = c.Team, ["request_id"] = c.Id,
            ["projects"] = new JsonArray(c.Body.Arr("projects")!.Select(r => (JsonNode?)r!["id"]!.DeepClone()).ToArray()),
            ["sections"] = new JsonArray(c.Body.Arr("sections")!.Select(r => (JsonNode?)r!["id"]!.DeepClone()).ToArray()),
            ["tasks"] = tasks, ["replayed"] = replayed,
        };
    }

    [Fact]
    public void ACommandRoundTripsAndEveryTamperedBodyIsRejected()
    {
        var command = Command();
        Assert.Equal(command, TeamWorkflowRunCommand.FromJson(command.ToJson()));
        Assert.DoesNotContain("Design review", command.ToString());
        Assert.Equal("team-workflow-run-command-v1.", TeamWorkflowRunCommand.StoragePrefix);

        void Tamper(string what, Action<JsonObject> change)
        {
            var body = command.Body.Clone(); change(body);
            Assert.True(Throws(() => new TeamWorkflowRunCommand(Account, Origin, body)), what);
        }
        Tamper("extra key", b => b["extra"] = 1);
        Tamper("missing key", b => b.Remove("orders"));
        Tamper("task completed", b => b.Arr("tasks")![0]!["completed"] = true);
        Tamper("foreign task project", b => b.Arr("tasks")![0]!["project_id"] = "99999999-9999-4999-8999-999999999999");
        Tamper("task owner", b => b.Arr("tasks")![0]!["user_id"] = "someone");
        Tamper("project not team", b => b.Arr("projects")![0]!["team_id"] = "99999999-9999-4999-8999-999999999999");
        Tamper("project archived", b => b.Arr("projects")![0]!["is_archived"] = true);
        Tamper("visibility mismatch", b => b.Arr("projects")![0]!["visibility"] = "private");
        Tamper("dropped task", b => b.Arr("tasks")!.RemoveAt(0));
        Tamper("dropped order", b => b.Arr("orders")!.RemoveAt(0));
        Tamper("order overlaps base", b => b.Arr("orders")![0]!["base_ids"] = new JsonArray(b.Arr("orders")![0]!["task_ids"]!.AsArray()[0]!.DeepClone()));
        Tamper("child completed", b => b.Arr("tasks")!.OfType<JsonObject>().First(t => t.Arr("subtasks")!.Count > 0).Arr("subtasks")![0]!["completed"] = true);
        Tamper("label empty", b => b.Arr("tasks")![0]!["labels"] = new JsonArray(""));
        Tamper("source kind", b => b.Obj("source")!["kind"] = "other");
        Tamper("destination mode", b => b.Obj("destination")!["mode"] = "project");
        Tamper("team revision", b => b["team_revision"] = 0);
        Tamper("blank title", b => b.Arr("tasks")![0]!["title"] = "  ");
    }

    static bool Throws(Action act) { try { act(); return false; } catch (BackendException) { return true; } }

    [Fact]
    public void ReceiptsMustMatchEveryCreatedRow()
    {
        var command = Command();
        _ = command.Confirmed(Receipt(command));
        Assert.True(command.Confirmed(Receipt(command, replayed: true)).Replayed);
        void Bad(Action<JsonObject> change) { var r = Receipt(command); change(r); Assert.True(Throws(() => command.Confirmed(r))); }
        Bad(r => r["request_id"] = "99999999-9999-4999-8999-999999999999");
        Bad(r => r["extra"] = 1);
        Bad(r => r.Remove("replayed"));
        Bad(r => r.Arr("tasks")!.RemoveAt(0));
        Bad(r => r.Arr("tasks")![0]!["generation"] = "99999999-9999-4999-8999-999999999999");
        Bad(r => r.Arr("projects")!.Clear());
        Bad(r => r["run_protocol"] = 2);
    }

    // ---- the model

    sealed class FakeService : ITeamWorkflowRunService
    {
        public string Account => Fx.Account;
        public string Origin => Fx.Host;
        public Func<TeamWorkflowRunCommand, TeamWorkflowRunReceipt> OnRun = _ => throw new BackendException(BackendErrorKind.Offline, "offline");
        public int Sent;
        public Func<TeamOrganizationOverview>? OnOverview;
        public Func<TeamOrganizationDetail>? OnTeam;
        public Func<string?, TeamWorkflowProjectPage>? OnPage;
        public Queue<string> Fences = new();
        public Task<string> FenceAsync(CancellationToken ct = default) => Task.FromResult(Fences.Count > 0 ? Fences.Dequeue() : Fx.Token);
        public Task<TeamOrganizationOverview> OverviewAsync(CancellationToken ct = default) => Task.FromResult(OnOverview!());
        public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => Task.FromResult(OnTeam!());
        public Task<TeamWorkflowProjectPage> ProjectPageAsync(string team, string? after = null, CancellationToken ct = default) => Task.FromResult(OnPage!(after));
        public Task<JsonObject> PersonalSourceAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Dictionary<string, List<string>>> BaseOrdersAsync(TeamWorkflowRunPlan plan, CancellationToken ct = default) => Task.FromResult(Bases(plan));
        public Task<TeamWorkflowRunReceipt> RunAsync(TeamWorkflowRunCommand command, CancellationToken ct = default) { Sent++; return Task.FromResult(OnRun(command)); }
        public Task<bool> SupportsHeadingsAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    static (TeamWorkflowRunModel Model, FakeService Service, MemorySecretVault Vault) Model()
    {
        var service = new FakeService(); var vault = new MemorySecretVault();
        return (new TeamWorkflowRunModel(service, new TeamCommandVault(vault, TeamWorkflowRunCommand.StoragePrefix, TeamWorkflowRunCommand.MaximumStoredBytes)), service, vault);
    }

    [Fact]
    public async Task SendSavesFirstThenConfirmsAndClears()
    {
        var (model, service, vault) = Model();
        var command = Command();
        service.OnRun = c => { Assert.Single(vault.Values); return c.Confirmed(Receipt(c)); };
        await model.SendAsync(command, () => true);
        Assert.Null(model.Message); Assert.Equal("Workflow created", model.Success);
        Assert.Null(model.Pending); Assert.Empty(vault.Values);
    }

    [Fact]
    public async Task ALostReplyKeepsTheRequestAndARecoveredModelRetriesItUnchanged()
    {
        var (model, service, vault) = Model();
        var command = Command();
        await model.SendAsync(command, () => true);
        Assert.Equal(command, model.Pending); Assert.Contains("Review the saved workflow before retrying", model.Message);

        var seen = new List<TeamWorkflowRunCommand>();
        service.OnRun = c => { seen.Add(c); return c.Confirmed(Receipt(c, replayed: true)); };
        var recovered = new TeamWorkflowRunModel(service, new TeamCommandVault(vault, TeamWorkflowRunCommand.StoragePrefix, TeamWorkflowRunCommand.MaximumStoredBytes));
        await recovered.LoadAsync();
        Assert.Equal(command, recovered.Pending);
        await recovered.RetryAsync(recovered.Pending!);
        Assert.Equal("Original workflow confirmed. Its tasks may have changed since then.", recovered.Success);
        Assert.Equal(command, Assert.Single(seen)); Assert.Empty(vault.Values);
    }

    [Fact]
    public async Task OnlyOneRequestIsSavedAndStopRetryingClearsIt()
    {
        var (model, service, vault) = Model();
        var first = Command();
        await model.SendAsync(first, () => true);
        var other = new TeamWorkflowRunPlan(ProjectSource(), Account, Origin, Team, TeamWorkflowDestination.NewProject(TeamWorkflowVisibility.Team), "Second", null, "dddddddd-2222-4222-8222-dddddddddddd", Now);
        await model.SendAsync(TeamWorkflowRunCommand.From(other, Bases(other)), () => true);
        Assert.Equal(first, model.Pending); Assert.Equal(1, service.Sent);
        await model.StopRetryingAsync(first);
        Assert.Null(model.Pending); Assert.Empty(vault.Values);
    }

    [Fact]
    public async Task LostAuthorityAndAuthFailuresUseTheMacMessages()
    {
        var (model, service, vault) = Model();
        await model.SendAsync(Command(), () => false);
        Assert.Empty(vault.Values); Assert.Contains("couldn’t be opened or prepared", model.Message);
        service.OnRun = _ => throw new BackendException(BackendErrorKind.AuthRequired, "auth");
        await model.SendAsync(Command(), () => true);
        Assert.Equal("Sign in again before retrying your saved workflow request.", model.Message);
        service.OnRun = c => new TeamWorkflowRunReceipt(Receipt(c));
        await model.RetryAsync(model.Pending!);
        Assert.Equal("Workflow created", model.Success);
    }

    // ---- destinations

    static JsonObject ProjectRow(string id, string role = "editor", bool visibleName = true)
        => new() { ["id"] = id, ["team_id"] = TeamId, ["role"] = role, ["visibility"] = "team", ["can_edit_tasks"] = false, ["can_manage_access"] = role == "manager", ["revision"] = 2, ["folder_id"] = null, ["name"] = visibleName ? "Plan " + id[..4] : null, ["project_state_protocol"] = 1, ["is_archived"] = false, ["ancestor_archived"] = false, ["project_hierarchy_protocol"] = 1, ["parent_id"] = null, ["parent_unavailable"] = false };

    static JsonObject ProjectsRoot(IEnumerable<JsonObject> rows, string? next = null, double revision = 4, bool paused = false, string state = "active")
        => J(new JsonObject { ["protocol"] = 1, ["account"] = Account, ["team_id"] = TeamId, ["team_state"] = state, ["setup_paused"] = paused, ["team_revision"] = revision, ["task_writes_enabled"] = false, ["projects"] = new JsonArray(rows.Select(r => (JsonNode?)r).ToArray()), ["next_cursor"] = next }.ToJsonString());

    [Fact]
    public void ProjectPagesAreParsedStrictly()
    {
        var page = new TeamWorkflowProjectPage(ProjectsRoot([ProjectRow(ProjectA), ProjectRow("bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb", "manager")]), Account, Origin, TeamId);
        Assert.Equal(2, page.Projects.Count); Assert.Equal(TeamProjectRole.Manager, page.Projects[1].Role); Assert.Equal(false, page.Projects[0].Archived);
        Assert.True(TeamWorkflowDestinations.Editable(page.Projects[0]));

        Rejects(() => new TeamWorkflowProjectPage(ProjectsRoot([ProjectRow("bbbbbbbb-2222-4222-8222-bbbbbbbbbbbb"), ProjectRow(ProjectA)]), Account, Origin, TeamId));
        var canEdit = ProjectRow(ProjectA); canEdit["can_edit_tasks"] = true;
        Rejects(() => new TeamWorkflowProjectPage(ProjectsRoot([canEdit]), Account, Origin, TeamId));
        var wrongManage = ProjectRow(ProjectA); wrongManage["can_manage_access"] = true;
        Rejects(() => new TeamWorkflowProjectPage(ProjectsRoot([wrongManage]), Account, Origin, TeamId));
        Rejects(() => new TeamWorkflowProjectPage(ProjectsRoot([ProjectRow(ProjectA)], next: ProjectA), Account, Origin, TeamId));
        Rejects(() => new TeamWorkflowProjectPage(ProjectsRoot([ProjectRow(ProjectA)]), Account, Origin, "99999999-9999-4999-8999-999999999999"));
        var writes = ProjectsRoot([]); writes["task_writes_enabled"] = true;
        Rejects(() => new TeamWorkflowProjectPage(writes, Account, Origin, TeamId));
        var unnamed = new TeamWorkflowProjectPage(ProjectsRoot([ProjectRow(ProjectA, visibleName: false)]), Account, Origin, TeamId);
        Assert.False(TeamWorkflowDestinations.Editable(unnamed.Projects[0]));
        var oldService = ProjectRow(ProjectA); foreach (var k in new[] { "project_state_protocol", "is_archived", "ancestor_archived", "project_hierarchy_protocol", "parent_id", "parent_unavailable" }) oldService.Remove(k);
        var legacy = new TeamWorkflowProjectPage(ProjectsRoot([oldService]), Account, Origin, TeamId).Projects[0];
        Assert.Null(legacy.Archived); Assert.False(TeamWorkflowDestinations.Editable(legacy));
    }

    static TeamOrganizationOverview OverviewOf(bool enabled = true, string state = "active")
    {
        var list = J(new JsonObject { ["teams"] = new JsonArray(new JsonObject { ["id"] = TeamId, ["name"] = "Studio", ["role"] = "admin", ["state"] = state, ["revision"] = 4 }), ["enabled"] = enabled }.ToJsonString());
        return new TeamOrganizationOverview(list, J($"{{\"enabled\":{enabled.ToString().ToLowerInvariant()},\"invitations\":[]}}"), Account, Origin);
    }

    static TeamOrganizationDetail DetailOf()
    {
        var raw = new JsonObject
        {
            ["id"] = TeamId, ["name"] = "Studio", ["role"] = "admin", ["state"] = "active", ["revision"] = 4, ["folders"] = new JsonArray(),
            ["members"] = new JsonArray(new JsonObject { ["user_id"] = Account, ["role"] = "admin" }, new JsonObject { ["user_id"] = "ffffffff-0000-4000-8000-ffffffffffff", ["role"] = "owner" }),
            ["invitations"] = new JsonArray(),
        };
        return new TeamOrganizationDetail(J(raw.ToJsonString()), TeamId, Account, Origin);
    }

    [Fact]
    public async Task DestinationsAreStagedAcrossPagesBehindTheFence()
    {
        var service = new FakeService { OnOverview = () => OverviewOf(), OnTeam = DetailOf };
        var rows = Enumerable.Range(1, 60).Select(i => ProjectRow($"bbbbbbbb-{i:D4}-4{i:D3}-8{i:D3}-bbbbbbbbbbbb")).ToList();
        service.OnPage = after => after is null
            ? new TeamWorkflowProjectPage(ProjectsRoot(rows.Take(50), next: rows[49].Str("id")), Account, Origin, TeamId)
            : new TeamWorkflowProjectPage(ProjectsRoot(rows.Skip(50)), Account, Origin, TeamId, after);
        var catalog = new TeamWorkflowDestinations(service);
        await catalog.LoadAsync(TeamId);
        Assert.Null(catalog.Message); Assert.Equal(60, catalog.Projects.Count); Assert.Equal(TeamId, catalog.Organization!.Team.Id);

        service.Fences = new Queue<string>([Fx.Token, new string('a', 64)]);
        await catalog.LoadAsync(TeamId);
        Assert.Empty(catalog.Projects); Assert.Equal("Destinations couldn’t be verified. Refresh to try again.", catalog.Message);

        service.OnOverview = () => OverviewOf(enabled: false);
        await catalog.LoadAsync(TeamId);
        Assert.NotNull(catalog.Message);
        service.OnOverview = () => OverviewOf(state: "archived");
        await catalog.LoadAsync(TeamId);
        Assert.NotNull(catalog.Message);
        service.OnOverview = () => throw new BackendException(BackendErrorKind.AuthRequired, "auth");
        await catalog.LoadAsync(TeamId);
        Assert.Equal("Sign in again to choose a shared destination.", catalog.Message);
    }

    // ---- the hosted client (scripted transport)

    [Fact]
    public async Task ClientSendsTheBodyEnvelopeAndConfirmsTheReceipt()
    {
        await using var fx = new Fx();
        var client = new TeamWorkflowRunClient(fx.Backend);
        var command = Command();
        fx.Http.ReplyWith("POST", "/rest/v1/rpc/taskfold_team_workflow_run", _ => (200, Receipt(command).ToJsonString()));
        var receipt = await client.RunAsync(command);
        Assert.False(receipt.Replayed);
        var sent = fx.Http.Matching("POST", "/rest/v1/rpc/taskfold_team_workflow_run").Single();
        Assert.True(Rec.Same(command.Body, sent.Json["_body"])); Assert.Equal(["_body"], sent.Json.Select(p => p.Key).ToArray());
        Assert.Equal("no-store", sent.Header("Cache-Control"));
    }

    [Fact]
    public async Task ClientMapsFailuresWithoutServerText()
    {
        await using var fx = new Fx();
        var client = new TeamWorkflowRunClient(fx.Backend);
        var command = Command();
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_workflow_run", 400, """{"code":"P0001","message":"secret server text"}""", once: true);
        var invalid = await Assert.ThrowsAsync<BackendException>(() => client.RunAsync(command));
        Assert.Equal(TeamWorkflowValue.InvalidMessage, invalid.Message);
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_workflow_run", 404, """{"code":"PGRST202","message":"missing"}""", once: true);
        await Assert.ThrowsAsync<TeamWorkspaceUnavailable>(() => client.RunAsync(command));
        fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_workflow_run", 200, new string('x', 1_000_100));
        await Assert.ThrowsAsync<BackendException>(() => client.RunAsync(command));
        var other = Receipt(command); other["request_id"] = "99999999-9999-4999-8999-999999999999";
        fx.Http.Clear(); fx.Http.Reply("POST", "/rest/v1/rpc/taskfold_team_workflow_run", 200, other.ToJsonString());
        await Assert.ThrowsAsync<BackendException>(() => client.RunAsync(command));
    }

    [Fact]
    public async Task ClientReadsAPersonalTemplateAndTheCurrentGroupOrders()
    {
        await using var fx = new Fx();
        var client = new TeamWorkflowRunClient(fx.Backend);
        var source = ProjectSource(); var id = source.Id;
        var row = new JsonObject { ["id"] = id, ["user_id"] = Account, ["name"] = "Launch kit", ["document"] = source.Document.DeepClone() };
        fx.Http.Reply("GET", "/rest/v1/project_templates", 200, new JsonArray(row).ToJsonString());
        var read = await client.PersonalSourceAsync(id);
        Assert.Equal(id, read.Str("id"));
        var request = fx.Http.Matching("GET", "/rest/v1/project_templates").Single();
        Assert.Contains("select=id,user_id,name,document", request.Path); Assert.Contains("id=eq." + id, request.Path); Assert.Contains("user_id=eq." + Account, request.Path); Assert.Contains("limit=1", request.Path);

        var wrong = row.Clone(); wrong["user_id"] = "someone";
        fx.Http.Clear(); fx.Http.Reply("GET", "/rest/v1/project_templates", 200, new JsonArray(wrong).ToJsonString());
        await Assert.ThrowsAsync<BackendException>(() => client.PersonalSourceAsync(id));
        fx.Http.Clear(); fx.Http.Reply("GET", "/rest/v1/project_templates", 200, "[]");
        await Assert.ThrowsAsync<BackendException>(() => client.PersonalSourceAsync(id));

        var plan = NewProjectPlan();
        var key = plan.Orders[0].Key;
        var existing = new JsonArray(new JsonObject { ["user_id"] = Account, ["id"] = key, ["ids"] = new JsonArray("ffffffff-0000-4000-8000-000000000009") });
        fx.Http.Clear(); fx.Http.Reply("GET", "/rest/v1/view_orders", 200, existing.ToJsonString());
        var bases = await client.BaseOrdersAsync(plan);
        Assert.Equal(["ffffffff-0000-4000-8000-000000000009"], bases[key]);
        Assert.Equal(plan.Orders.Count, bases.Count);
        var orderRequest = fx.Http.Matching("GET", "/rest/v1/view_orders").Single();
        Assert.Contains("select=user_id,id,ids", orderRequest.Path); Assert.Contains("limit=50", orderRequest.Path);

        var stray = new JsonArray(new JsonObject { ["user_id"] = Account, ["id"] = "group:other:none", ["ids"] = new JsonArray() });
        fx.Http.Clear(); fx.Http.Reply("GET", "/rest/v1/view_orders", 200, stray.ToJsonString());
        await Assert.ThrowsAsync<BackendException>(() => client.BaseOrdersAsync(plan));
    }
}
