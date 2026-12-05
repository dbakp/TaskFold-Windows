using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Agents;

// The tools, the pairing flow, the bulk prompt, Undo and the stored state, against an in-memory workspace that uses the real mutation path.
public class AgentRuntimeTests
{
    const string User = "11111111-1111-4111-8111-111111111111";
    const string Work = "aaaaaaaa-0000-4000-8000-000000000001";
    const string Writing = "aaaaaaaa-0000-4000-8000-000000000002";
    const string Team = "aaaaaaaa-0000-4000-8000-000000000003";
    const string Code = "7Q4-K2M";

    sealed class Fixture
    {
        public MemoryAgentWorkspace Workspace;
        public AgentRuntime Runtime;
        public MemoryAgentState State = new();
        public MemorySecretVault Vault = new();
        public ScriptedAgentPrompts Prompts = new();
        public string TodayTask = "", WorkTask = "", WritingTask = "", TeamTask = "";

        public Fixture(bool switchOn = true)
        {
            var snapshot = new Snapshot();
            foreach (var (id, name, team) in new[] { (Work, "Work", false), (Writing, "Writing", false), (Team, "Team plan", true) })
            {
                var p = new JsonObject { ["id"] = id, ["name"] = name, ["user_id"] = User, ["is_archived"] = false, ["position"] = 1.0 };
                if (team) p["team_id"] = "bbbbbbbb-0000-4000-8000-000000000001";
                snapshot.Rows("projects").Add(p);
            }
            TodayTask = AddTask(snapshot, "Send invoices", null, "2026-10-26", "Call the accountant first");
            WorkTask = AddTask(snapshot, "Review the Q4 numbers", Work, "2026-10-28", "Budget notes");
            WritingTask = AddTask(snapshot, "Draft the newsletter", Writing, null, null);
            TeamTask = AddTask(snapshot, "Plan the offsite", Team, null, null);
            Workspace = new MemoryAgentWorkspace(snapshot, User);
            Runtime = new AgentRuntime(State, Vault, Prompts) { Workspace = Workspace, Now = () => Workspace.Clock, ApprovalWait = TimeSpan.FromMilliseconds(200), BulkTimeout = TimeSpan.FromMilliseconds(200) };
            Runtime.Load();
            if (switchOn) Runtime.UpdateSettings(s => s with { MainSwitch = true });
        }

        static string AddTask(Snapshot snapshot, string title, string? project, string? due, string? notes)
        {
            var row = MutationCapture.NewTask(User, project);
            row["title"] = title;
            if (due is not null) row["due_date"] = due;
            if (notes is not null) row["description"] = notes;
            snapshot.Rows("tasks").Add(row);
            return row.Id();
        }

        public AgentConnection Connect(IEnumerable<AutomationScope>? scopes = null, AgentProjectLimit? limit = null, bool notes = false, bool shared = false)
        {
            var c = new AgentConnection(Code, "Claude Desktop", AgentKind.ClaudeDesktop, scopes ?? [AutomationScope.Read, AutomationScope.Create, AutomationScope.Update, AutomationScope.Complete],
                limit, notes, shared, Workspace.Clock);
            Runtime.Upsert(c);
            return Runtime.Connection(Code)!;
        }

        public async Task<AgentToolOutcome> Run(AgentConnection c, AgentTool tool, JsonObject? args = null) => await new AgentToolRunner(Runtime, c).RunAsync(tool, args ?? new JsonObject());
        public JsonObject Task(string id) => Workspace.Find("tasks", id)!;
    }

    static JsonObject Json(AgentToolOutcome o) { Assert.True(o.Ok, o.Text); return McpJson.Object(o.Text)!; }
    static JsonObject Args(string key, JsonNode? value) => new() { [key] = value };
    static JsonArray Lines(int count) { var a = new JsonArray(); for (var i = 1; i <= count; i++) a.Add($"Task number {i}"); return a; }

    // ---- Reading ----

    [Fact]
    public async Task ListTasks_DefaultsToToday_AndLogsTheRead()
    {
        var f = new Fixture(); var c = f.Connect();
        var result = Json(await f.Run(c, AgentTool.ListTasks));
        Assert.Equal("Today", (string?)result["view"]);
        Assert.Equal(["Send invoices"], ((JsonArray)result["tasks"]!).Select(t => (string?)t!["title"]));
        Assert.Equal("Read 1 task in Today", f.Runtime.Log.Entries.Last().Summary);
        Assert.Equal(AgentActivityKind.Read, f.Runtime.Log.Entries.Last().Kind);
    }

    [Fact]
    public async Task ListTasks_NotesAreHiddenUnlessAllowed()
    {
        var f = new Fixture();
        var without = Json(await f.Run(f.Connect(), AgentTool.ListTasks));
        Assert.Null(without["tasks"]![0]!["notes"]);
        var with = Json(await f.Run(f.Connect(notes: true), AgentTool.ListTasks));
        Assert.Equal("Call the accountant first", (string?)with["tasks"]![0]!["notes"]);
    }

    [Fact]
    public async Task ListTasks_ProjectLimit_HidesOtherProjectsAndSharedOnes()
    {
        var f = new Fixture(); var c = f.Connect(limit: AgentProjectLimit.Only([Work]));
        var all = Json(await f.Run(c, AgentTool.ListTasks, Args("view", "all")));
        Assert.Equal(["Review the Q4 numbers"], ((JsonArray)all["tasks"]!).Select(t => (string?)t!["title"]));
        var denied = await f.Run(c, AgentTool.ListTasks, Args("project", "Writing"));
        Assert.False(denied.Ok); Assert.Equal(AgentWire.Reason.Denied, denied.Reason);
        var shared = await f.Run(f.Connect(), AgentTool.ListTasks, Args("project", "Team plan"));
        Assert.False(shared.Ok);
        Assert.Equal(AgentWire.Reason.Denied, shared.Reason);
        Assert.True((await f.Run(f.Connect(shared: true), AgentTool.ListTasks, Args("project", "Team plan"))).Ok);
        var unknown = await f.Run(c, AgentTool.ListTasks, Args("project", "Nowhere"));
        Assert.Equal(AgentWire.Reason.Invalid, unknown.Reason);
    }

    [Fact]
    public async Task GetTask_OutsideTheLimit_LooksLikeANonexistentTask()
    {
        var f = new Fixture(); var c = f.Connect(limit: AgentProjectLimit.Only([Work]));
        var hidden = await f.Run(c, AgentTool.GetTask, Args("id", f.WritingTask));
        var missing = await f.Run(c, AgentTool.GetTask, Args("id", Guid.NewGuid().ToString()));
        Assert.Equal(missing.Text, hidden.Text);
        Assert.Equal("No task with that id.", hidden.Text);
        Assert.Equal("Review the Q4 numbers", (string?)Json(await f.Run(c, AgentTool.GetTask, Args("id", f.WorkTask)))["task"]!["title"]);
    }

    [Fact]
    public async Task ListProjects_ShowsInboxAndAllowedProjects()
    {
        var f = new Fixture();
        var all = Json(await f.Run(f.Connect(), AgentTool.ListProjects));
        Assert.Equal(["Inbox", "Work", "Writing"], ((JsonArray)all["projects"]!).Select(p => (string?)p!["name"]));
        var withShared = Json(await f.Run(f.Connect(shared: true), AgentTool.ListProjects));
        Assert.Contains("Team plan", ((JsonArray)withShared["projects"]!).Select(p => (string?)p!["name"]));
        var limited = Json(await f.Run(f.Connect(limit: AgentProjectLimit.Only(["inbox", Work])), AgentTool.ListProjects));
        Assert.Equal(["Inbox", "Work"], ((JsonArray)limited["projects"]!).Select(p => (string?)p!["name"]));
    }

    [Fact]
    public async Task GetDay_ReportsCapacityAndNoCalendar()
    {
        var f = new Fixture(); var c = f.Connect();
        var day = Json(await f.Run(c, AgentTool.GetDay));
        Assert.Equal("2026-10-26", (string?)day["date"]);
        Assert.Empty((JsonArray)day["busy"]!);
        Assert.Contains("No calendar", (string?)day["note"]);
        Assert.Equal(AgentWire.Reason.Invalid, (await f.Run(c, AgentTool.GetDay, Args("date", "tomorrow"))).Reason);
        Assert.True((await f.Run(c, AgentTool.ProposeSchedule)).Ok);
        Assert.False((bool)Json(await f.Run(c, AgentTool.ProposeSchedule))["applied"]!);
    }

    [Fact]
    public async Task GetDay_ReportsCalendarBusyBlocksWithoutTitles()
    {
        var f = new Fixture(); var c = f.Connect();
        var offset = f.Workspace.Zone.GetUtcOffset(new DateTime(2026, 10, 26, 10, 0, 0));
        f.Workspace.CalendarEvents.Add(new PlannerEvent("e1", "cal", "Secret review", "Work", new DateTimeOffset(2026, 10, 26, 10, 0, 0, offset), new DateTimeOffset(2026, 10, 26, 11, 30, 0, offset)));
        f.Workspace.CalendarEvents.Add(new PlannerEvent("e2", "cal", "Offsite", "Work", new DateTimeOffset(2026, 10, 26, 0, 0, 0, offset), new DateTimeOffset(2026, 10, 27, 0, 0, 0, offset), AllDay: true));
        var outcome = await f.Run(c, AgentTool.GetDay);
        var day = Json(outcome);
        var busy = (JsonArray)day["busy"]!;
        Assert.Single(busy);
        Assert.StartsWith("2026-10-26T10:00:00", (string?)busy[0]!["start"]);
        Assert.StartsWith("2026-10-26T11:30:00", (string?)busy[0]!["end"]);
        Assert.Equal(1, (int)day["all_day_events"]!);
        Assert.Null(day["note"]);
        Assert.DoesNotContain("Secret review", day.ToJsonString());
        Assert.DoesNotContain("Offsite", day.ToJsonString());
    }

    // ---- Denials ----

    [Fact]
    public async Task SwitchOff_AndPause_AndScope_AreRefusedWithTheMacWording()
    {
        var f = new Fixture(switchOn: false); var c = f.Connect();
        var off = await f.Run(c, AgentTool.ListTasks);
        Assert.Equal(AgentWire.Reason.SwitchOff, off.Reason);
        Assert.Equal("AI agents are turned off in Taskfold Settings ▸ Agents.", off.Text);
        f.Runtime.UpdateSettings(s => s with { MainSwitch = true });
        var readOnly = f.Connect([AutomationScope.Read]);
        var scope = await f.Run(readOnly, AgentTool.UpdateTask, Args("id", f.WorkTask));
        Assert.Equal("This connection isn’t allowed to change tasks. Change it in Taskfold Settings ▸ Agents.", scope.Text);
        f.Runtime.Pause(Code);
        Assert.Equal(AgentWire.Reason.Paused, (await f.Run(f.Runtime.Connection(Code)!, AgentTool.ListTasks)).Reason);
    }

    // ---- Adding ----

    [Fact]
    public async Task AddTasks_AddsThroughTheNormalMutationPath_AndLogsEach()
    {
        var f = new Fixture(); var c = f.Connect();
        var before = f.Workspace.Rows("tasks").Count;
        var result = Json(await f.Run(c, AgentTool.AddTasks, new JsonObject { ["tasks"] = new JsonArray("Book the venue", "Buy stamps"), ["project"] = "Work" }));
        Assert.Equal(2, ((JsonArray)result["added"]!).Count);
        Assert.Equal(before + 2, f.Workspace.Rows("tasks").Count);
        Assert.Equal(["Add Task (Agent)", "Add Task (Agent)"], f.Workspace.Actions);
        Assert.Equal(2, f.Workspace.Sent.Count);
        Assert.All(f.Workspace.Sent, m => Assert.Equal("tasks", m.Table));
        var id = (string)result["added"]![0]!["id"]!;
        Assert.Equal(Work, f.Task(id).StrOr("project_id"));
        Assert.Equal(2, f.Runtime.Log.Entries.Count(e => e.Kind == AgentActivityKind.Added));
        Assert.NotNull(f.Runtime.AddedBy(id));
        Assert.Equal("Claude", f.Runtime.Attribution(id)!.ShortName);
    }

    [Fact]
    public async Task AddTasks_IgnoresAProjectTypedInTheText()
    {
        var f = new Fixture(); var c = f.Connect(limit: AgentProjectLimit.Only(["inbox"]));
        var result = Json(await f.Run(c, AgentTool.AddTasks, Args("tasks", new JsonArray("Sneak into writing #Writing"))));
        var id = (string)result["added"]![0]!["id"]!;
        Assert.Equal("", f.Task(id).StrOr("project_id"));
    }

    [Fact]
    public async Task AddTasks_LimitsAndValidation()
    {
        var f = new Fixture(); var c = f.Connect();
        Assert.Equal(AgentWire.Reason.Denied, (await f.Run(c, AgentTool.AddTasks, Args("tasks", Lines(26)))).Reason);
        Assert.Equal("Nothing to add.", (await f.Run(c, AgentTool.AddTasks, Args("tasks", new JsonArray("  ")))).Text);
        Assert.Equal(AgentWire.Reason.Invalid, (await f.Run(c, AgentTool.AddTasks, Args("tasks", "one"))).Reason);
        Assert.Equal(AgentWire.Reason.Denied, (await f.Run(f.Connect([AutomationScope.Read]), AgentTool.AddTasks, Args("tasks", new JsonArray("x")))).Reason);
        Assert.Equal(AgentWire.Reason.Invalid, (await f.Run(c, AgentTool.AddTasks, new JsonObject { ["tasks"] = new JsonArray("x"), ["project"] = "Nowhere" })).Reason);
    }

    [Fact]
    public async Task BulkAdd_AsksFirst_AndNothingChangesWhenDeclined()
    {
        var f = new Fixture(); var c = f.Connect(); f.Prompts.Bulk = false;
        var before = f.Workspace.Rows("tasks").Count;
        var declined = await f.Run(c, AgentTool.AddTasks, Args("tasks", Lines(11)));
        Assert.Equal(AgentWire.Reason.Declined, declined.Reason);
        Assert.Equal("The user declined this change in Taskfold. Nothing was added.", declined.Text);
        Assert.Equal(before, f.Workspace.Rows("tasks").Count);
        Assert.Equal(["bulk:Claude:add 11 tasks:11"], f.Prompts.Asked);
        f.Prompts.Bulk = true;
        Assert.Equal(11, ((JsonArray)Json(await f.Run(c, AgentTool.AddTasks, Args("tasks", Lines(11))))["added"]!).Count);
        // At the threshold there is no question.
        f.Prompts.Asked.Clear();
        Assert.True((await f.Run(f.Connect(), AgentTool.AddTasks, Args("tasks", Lines(10)))).Ok);
        Assert.Empty(f.Prompts.Asked);
    }

    [Fact]
    public async Task BulkAdd_NoAnswerInTime_CountsAsNo()
    {
        var f = new Fixture(); var c = f.Connect(); f.Prompts.Hold = true;
        var result = await f.Run(c, AgentTool.AddTasks, Args("tasks", Lines(12)));
        Assert.Equal(AgentWire.Reason.Declined, result.Reason);
    }

    [Fact]
    public async Task WritesAreRateLimited_ToSixtyAMinute()
    {
        var f = new Fixture(); var c = f.Connect();
        Assert.True((await f.Run(c, AgentTool.AddTasks, Args("tasks", Lines(25)))).Ok);
        Assert.True((await f.Run(c, AgentTool.AddTasks, Args("tasks", Lines(25)))).Ok);
        var limited = await f.Run(c, AgentTool.AddTasks, Args("tasks", Lines(25)));
        Assert.Equal(AgentWire.Reason.Limited, limited.Reason);
        f.Workspace.Clock = f.Workspace.Clock.AddMinutes(1);
        Assert.True((await f.Run(c, AgentTool.AddTasks, Args("tasks", Lines(25)))).Ok);
    }

    // ---- Changing ----

    [Fact]
    public async Task UpdateTask_ChangesFields_AndRecordsOnlyTheDifference()
    {
        var f = new Fixture(); var c = f.Connect(notes: true);
        var result = Json(await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.WorkTask, ["title"] = "Review the Q4 numbers with Sam", ["due_date"] = "2026-10-30", ["priority"] = 1, ["notes"] = "New notes" }));
        Assert.True((bool)result["changed"]!);
        var row = f.Task(f.WorkTask);
        Assert.Equal("Review the Q4 numbers with Sam", row.StrOr("title"));
        Assert.Equal("2026-10-30", row.StrOr("due_date"));
        Assert.Equal(1, row.Int("priority", 4));
        Assert.Equal("New notes", row.StrOr("description"));
        Assert.Equal(["Change Task (Agent)"], f.Workspace.Actions);
        var entry = f.Runtime.Log.Entries.Last();
        Assert.Equal(AgentActivityKind.Changed, entry.Kind);
        Assert.Equal(new[] { "due", "notes", "priority", "title" }, entry.After.Keys.OrderBy(k => k));
        // A no-op change writes no entry.
        var count = f.Runtime.Log.Entries.Count;
        Assert.False((bool)Json(await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.WorkTask, ["priority"] = 1 }))["changed"]!);
        Assert.Equal(count, f.Runtime.Log.Entries.Count);
    }

    [Fact]
    public async Task UpdateTask_RefusalsAndValidation()
    {
        var f = new Fixture(); var c = f.Connect();
        Assert.Contains("Include notes is off", (await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.WorkTask, ["notes"] = "x" })).Text);
        Assert.Equal(AgentWire.Reason.Invalid, (await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.WorkTask, ["priority"] = 9 })).Reason);
        Assert.Equal(AgentWire.Reason.Invalid, (await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.WorkTask, ["due_date"] = "next friday" })).Reason);
        Assert.Equal(AgentWire.Reason.Invalid, (await f.Run(c, AgentTool.UpdateTask, Args("id", f.WorkTask))).Reason);
        Assert.Equal(AgentWire.Reason.Invalid, (await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["title"] = "x" })).Reason);
        var shared = await f.Run(f.Connect(shared: true), AgentTool.UpdateTask, new JsonObject { ["id"] = f.TeamTask, ["title"] = "x" });
        Assert.Equal("Changing tasks in shared projects isn’t available to agents yet.", shared.Text);
        // Removing the date clears the planning fields too.
        Assert.True((await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.TodayTask, ["due_date"] = "" })).Ok);
        Assert.Equal("", f.Task(f.TodayTask).StrOr("due_date"));
        // Moving to another project.
        Assert.True((await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.TodayTask, ["project"] = "Writing" })).Ok);
        Assert.Equal(Writing, f.Task(f.TodayTask).StrOr("project_id"));
    }

    [Fact]
    public async Task CompleteAndReopen_AreOneUndoableActionPerCall()
    {
        var f = new Fixture(); var c = f.Connect();
        var done = Json(await f.Run(c, AgentTool.CompleteTask, new JsonObject { ["ids"] = new JsonArray(f.TodayTask, f.WorkTask, f.TodayTask) }));
        Assert.Equal(2, ((JsonArray)done["completed"]!).Count);
        Assert.True(f.Task(f.TodayTask).Bool("completed")); Assert.True(f.Task(f.WorkTask).Bool("completed"));
        Assert.Equal(["Complete Tasks (Agent)"], f.Workspace.Actions);
        var again = Json(await f.Run(c, AgentTool.CompleteTask, Args("id", f.TodayTask)));
        Assert.Equal([f.TodayTask], ((JsonArray)again["already"]!).Select(n => (string?)n));
        var reopened = Json(await f.Run(c, AgentTool.ReopenTask, Args("id", f.TodayTask)));
        Assert.Single((JsonArray)reopened["reopened"]!);
        Assert.False(f.Task(f.TodayTask).Bool("completed"));
        Assert.Equal(AgentWire.Reason.Invalid, (await f.Run(c, AgentTool.CompleteTask, new JsonObject())).Reason);
        var mixed = Json(await f.Run(c, AgentTool.CompleteTask, new JsonObject { ["ids"] = new JsonArray(Guid.NewGuid().ToString()) }));
        Assert.Single((JsonArray)mixed["failed"]!);
    }

    [Fact]
    public async Task FailedWrites_AreReportedAndNothingIsLogged()
    {
        var f = new Fixture(); var c = f.Connect();
        f.Workspace.FailWrites = true;
        var added = Json(await f.Run(c, AgentTool.AddTasks, Args("tasks", new JsonArray("Won't save"))));
        Assert.Single((JsonArray)added["failed"]!);
        Assert.DoesNotContain(f.Runtime.Log.Entries, e => e.Kind == AgentActivityKind.Added);
        Assert.Equal(AgentWire.Reason.Failed, (await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.WorkTask, ["title"] = "x" })).Reason);
    }

    // ---- Undo ----

    [Fact]
    public async Task Undo_AddedDeletesTheTask_ChangedRestoresFields_CompletedReopens()
    {
        var f = new Fixture(); var c = f.Connect();
        var id = (string)Json(await f.Run(c, AgentTool.AddTasks, Args("tasks", new JsonArray("Temporary"))))["added"]![0]!["id"]!;
        var added = f.Runtime.Log.Entries.First(e => e.Kind == AgentActivityKind.Added);
        Assert.True((await f.Runtime.UndoAsync(added.Id)).Undone);
        Assert.Null(f.Workspace.Find("tasks", id));
        Assert.NotNull(added.UndoneAt);
        Assert.Null(f.Runtime.Attribution(id));
        Assert.Equal(AgentUndoState.AlreadyUndone, f.Runtime.UndoPlan(added).State);

        await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.WorkTask, ["title"] = "Renamed", ["due_date"] = "2026-11-02", ["priority"] = 2 });
        var changed = f.Runtime.Log.Entries.Last(e => e.Kind == AgentActivityKind.Changed);
        Assert.True((await f.Runtime.UndoAsync(changed.Id)).Undone);
        var row = f.Task(f.WorkTask);
        Assert.Equal("Review the Q4 numbers", row.StrOr("title")); Assert.Equal("2026-10-28", row.StrOr("due_date")); Assert.Equal(4, row.Int("priority", 4));

        await f.Run(c, AgentTool.CompleteTask, Args("id", f.WorkTask));
        var completed = f.Runtime.Log.Entries.Last(e => e.Kind == AgentActivityKind.Completed);
        Assert.True((await f.Runtime.UndoAsync(completed.Id)).Undone);
        Assert.False(f.Task(f.WorkTask).Bool("completed"));
    }

    [Fact]
    public async Task Undo_IsRefused_WhenTheTaskChangedSince()
    {
        var f = new Fixture(); var c = f.Connect();
        await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.WorkTask, ["title"] = "Agent title" });
        var entry = f.Runtime.Log.Entries.Last(e => e.Kind == AgentActivityKind.Changed);
        await f.Workspace.RunAsync([RowEdit.Patch(f.Task(f.WorkTask), new JsonObject { ["title"] = "Person's title" })], "Edit");
        var result = await f.Runtime.UndoAsync(entry.Id);
        Assert.False(result.Undone); Assert.Equal("Changed since", result.Message);
        Assert.Equal("Person's title", f.Task(f.WorkTask).StrOr("title"));
    }

    [Fact]
    public async Task UndoAll_UnwindsASessionNewestFirst_AndKeepsWhatChangedSince()
    {
        var f = new Fixture(); var c = f.Connect();
        var id = (string)Json(await f.Run(c, AgentTool.AddTasks, Args("tasks", new JsonArray("Keep me"))))["added"]![0]!["id"]!;
        await f.Run(c, AgentTool.UpdateTask, new JsonObject { ["id"] = f.WorkTask, ["priority"] = 1 });
        await f.Run(c, AgentTool.CompleteTask, Args("id", f.TodayTask));
        await f.Workspace.RunAsync([RowEdit.Patch(f.Task(id), new JsonObject { ["title"] = "I edited this" })], "Edit");
        var session = f.Runtime.Log.Sessions().Single();
        var (undone, kept) = await f.Runtime.UndoAllAsync(session.Id);
        Assert.Equal((2, 1), (undone, kept));
        Assert.False(f.Task(f.TodayTask).Bool("completed"));
        Assert.Equal(4, f.Task(f.WorkTask).Int("priority", 4));
        Assert.NotNull(f.Workspace.Find("tasks", id));
    }

    // ---- Pairing ----

    static JsonObject Hello(string? code = Code, string? secret = null, string client = "Claude Desktop") => AgentWire.Hello(code ?? "", secret, client);

    [Fact]
    public async Task Hello_SwitchOff_IsRefusedWithoutAPrompt()
    {
        var f = new Fixture(switchOn: false); f.Connect();
        var reply = await f.Runtime.HandleAsync(new AgentLink(), Hello());
        Assert.Equal(AgentWire.Reason.SwitchOff, (string?)reply["reason"]);
        Assert.Empty(f.Prompts.Asked);
    }

    [Fact]
    public async Task Hello_UnknownOrBadCode_IsRefusedWithoutAPrompt()
    {
        var f = new Fixture();
        Assert.Equal(AgentWire.Reason.UnknownCode, (string?)(await f.Runtime.HandleAsync(new AgentLink(), Hello()))["reason"]);
        Assert.Equal(AgentWire.Reason.BadCode, (string?)(await f.Runtime.HandleAsync(new AgentLink(), Hello("nope")))["reason"]);
        Assert.Empty(f.Prompts.Asked);
    }

    [Fact]
    public async Task FirstHello_AsksThePerson_IssuesASecret_AndLaterHellosNeedIt()
    {
        var f = new Fixture(); f.Connect();
        var link = new AgentLink();
        var first = await f.Runtime.HandleAsync(link, Hello());
        Assert.True((bool)first["ok"]!);
        var secret = (string)first["secret"]!;
        Assert.Equal(Code, link.ConnectionId);
        Assert.Single(f.Prompts.Asked); Assert.Equal("pair:Claude Desktop:7Q4-K2M:False", f.Prompts.Asked[0]);
        Assert.Equal(secret, f.Vault.Get("taskfold.agent." + Code));
        Assert.Contains(Code, f.Runtime.PairedIds);
        // The helper now presents the secret: no question.
        var second = await f.Runtime.HandleAsync(new AgentLink(), Hello(secret: secret));
        Assert.True((bool)second["ok"]!); Assert.Null(second["secret"]);
        Assert.Single(f.Prompts.Asked);
        // A wrong secret is refused.
        var wrong = await f.Runtime.HandleAsync(new AgentLink(), Hello(secret: "not-the-secret"));
        Assert.Equal(AgentWire.Reason.BadSecret, (string?)wrong["reason"]);
    }

    [Fact]
    public async Task Declined_IsRefused_AndNotAskedAgainForAMinute()
    {
        var f = new Fixture(); f.Connect(); f.Prompts.Pairing = false;
        var reply = await f.Runtime.HandleAsync(new AgentLink(), Hello());
        Assert.Equal(AgentWire.Reason.Declined, (string?)reply["reason"]);
        Assert.Null(f.Vault.Get("taskfold.agent." + Code));
        var again = await f.Runtime.HandleAsync(new AgentLink(), Hello());
        Assert.Equal(AgentWire.Reason.Declined, (string?)again["reason"]);
        Assert.Single(f.Prompts.Asked);
        f.Workspace.Clock = f.Workspace.Clock.AddSeconds(61);
        f.Prompts.Pairing = true;
        Assert.True((bool)(await f.Runtime.HandleAsync(new AgentLink(), Hello()))["ok"]!);
        Assert.Equal(2, f.Prompts.Asked.Count);
    }

    [Fact]
    public async Task UnansweredPrompt_TellsTheHelperToWait_AndOnlyOneQuestionIsOpen()
    {
        var f = new Fixture(); f.Prompts.Hold = true; f.Connect();
        var waiting = await f.Runtime.HandleAsync(new AgentLink(), Hello());
        Assert.Equal(AgentWire.Reason.Waiting, (string?)waiting["reason"]);
        // Same connection again: it joins the open question, nothing new is asked.
        Assert.Equal(AgentWire.Reason.Waiting, (string?)(await f.Runtime.HandleAsync(new AgentLink(), Hello()))["reason"]);
        Assert.Single(f.Prompts.Asked);
        // Another connection has to wait its turn.
        var other = new AgentConnection("AAA-BBB", "Cursor", AgentKind.Other, createdAt: f.Workspace.Clock);
        f.Runtime.Upsert(other);
        var busy = await f.Runtime.HandleAsync(new AgentLink(), Hello("AAA-BBB", client: "Cursor"));
        Assert.Equal(AgentWire.Reason.Busy, (string?)busy["reason"]);
    }

    [Fact]
    public async Task ApprovalAfterTheHelperGaveUp_HandsOverTheSecretOnTheNextHello()
    {
        var f = new Fixture(); f.Connect();
        var gate = new TaskCompletionSource<bool>();
        f.Runtime.Use(newPrompts: new GatedPrompts(gate.Task));
        var waiting = await f.Runtime.HandleAsync(new AgentLink(), Hello());
        Assert.Equal(AgentWire.Reason.Waiting, (string?)waiting["reason"]);
        gate.SetResult(true);
        await Task.Delay(50);
        var link = new AgentLink();
        var next = await f.Runtime.HandleAsync(link, Hello());
        Assert.True((bool)next["ok"]!); Assert.NotNull(next["secret"]);
        Assert.Equal(Code, link.ConnectionId);
    }

    sealed class GatedPrompts(Task<bool> answer) : IAgentPrompts
    {
        public Task<bool> AllowPairingAsync(string client, string code, bool isRepair) => answer;
        public Task<bool> AllowBulkAsync(string name, string summary, int count) => answer;
    }

    [Fact]
    public async Task RemovedConnection_AndItsSecret_AreRefused()
    {
        var f = new Fixture(); f.Connect();
        var secret = (string)(await f.Runtime.HandleAsync(new AgentLink(), Hello()))["secret"]!;
        f.Runtime.Remove(Code);
        Assert.Null(f.Vault.Get("taskfold.agent." + Code));
        Assert.Equal(AgentWire.Reason.UnknownCode, (string?)(await f.Runtime.HandleAsync(new AgentLink(), Hello(secret: secret)))["reason"]);
    }

    [Fact]
    public async Task UnusedForThirtyDays_PausesTheConnection()
    {
        var f = new Fixture(); f.Connect();
        var secret = (string)(await f.Runtime.HandleAsync(new AgentLink(), Hello()))["secret"]!;
        f.Workspace.Clock = f.Workspace.Clock.AddDays(31);
        var reply = await f.Runtime.HandleAsync(new AgentLink(), Hello(secret: secret));
        Assert.Equal(AgentWire.Reason.Paused, (string?)reply["reason"]);
        Assert.True(f.Runtime.Connection(Code)!.Paused);
        f.Runtime.Resume(Code);
        Assert.True((bool)(await f.Runtime.HandleAsync(new AgentLink(), Hello(secret: secret)))["ok"]!);
    }

    [Fact]
    public async Task Call_BeforeHello_IsRefused_AndAnUnknownToolIsInvalid()
    {
        var f = new Fixture(); f.Connect();
        var link = new AgentLink();
        Assert.Equal(AgentWire.Reason.NotPaired, (string?)(await f.Runtime.HandleAsync(link, AgentWire.Call("list_tasks", new JsonObject())))["reason"]);
        await f.Runtime.HandleAsync(link, Hello());
        Assert.Equal(AgentWire.Reason.Invalid, (string?)(await f.Runtime.HandleAsync(link, AgentWire.Call("delete_task", new JsonObject())))["reason"]);
        var ok = await f.Runtime.HandleAsync(link, AgentWire.Call("list_tasks", new JsonObject()));
        Assert.True((bool)ok["ok"]!);
        Assert.NotNull(f.Runtime.Connection(Code)!.LastUsedAt);
        Assert.Equal(AgentWire.Reason.Invalid, (string?)(await f.Runtime.HandleAsync(link, new JsonObject { ["op"] = "bogus" }))["reason"]);
    }

    // ---- Stored state ----

    [Fact]
    public void State_RoundTrips_AndTheLogIsPrunedOnLoad()
    {
        var f = new Fixture(); var c = f.Connect(limit: AgentProjectLimit.Only(["inbox", Work]), notes: true);
        f.Runtime.UpdateSettings(s => s with { BulkThreshold = 25, AttributionHours = 72, RetentionDays = 7 });
        f.Runtime.Append(AgentActivityEntry.Read(c, f.Workspace.Clock, 3, ["Work"]));
        f.Runtime.Append(AgentActivityEntry.Read(c, f.Workspace.Clock.AddDays(-20), 1, ["Inbox"]));
        var other = new AgentRuntime(f.State, f.Vault, f.Prompts) { Now = () => f.Workspace.Clock };
        other.Load();
        Assert.Equal(25, other.Settings.BulkThreshold); Assert.Equal(72, other.Settings.AttributionHours); Assert.True(other.Settings.MainSwitch);
        Assert.Equal(c, other.Connection(Code));
        Assert.Single(other.Log.Entries); // the 20-day-old read is past the 7-day retention
    }

    [Fact]
    public void FileState_WritesAtomically_AndSurvivesGarbage()
    {
        var dir = Path.Combine(Path.GetTempPath(), "tf-agents-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new FileAgentState(Path.Combine(dir, "Agents.json"));
            Assert.False(store.Load().Settings.MainSwitch);
            var state = new AgentPersistedState(new AgentSettings { MainSwitch = true, BulkThreshold = 5 }, [new AgentConnection(Code, "Claude", AgentKind.ClaudeCode, createdAt: DateTimeOffset.FromUnixTimeSeconds(1_800_000_000))]);
            store.Save(state);
            var back = store.Load();
            Assert.True(back.Settings.MainSwitch); Assert.Equal(5, back.Settings.BulkThreshold); Assert.Single(back.Connections);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            File.WriteAllText(store.Path, "{ not json");
            Assert.False(store.Load().Settings.MainSwitch);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Settings_OutOfRangeValues_KeepTheirDefaults()
    {
        var s = AgentSettings.FromJson(Rec.ParseObject("""{"mainSwitch":true,"bulkThreshold":-4,"attributionHours":999999,"retentionDays":90}"""));
        Assert.True(s.MainSwitch); Assert.Equal(10, s.BulkThreshold); Assert.Equal(24, s.AttributionHours); Assert.Equal(90, s.RetentionDays);
    }

    [Fact]
    public void PromptWording_MatchesTheMac()
    {
        var pair = AgentPromptContent.Pairing("Claude Desktop", Code, false);
        Assert.Equal("‘Claude Desktop’ wants to use Taskfold", pair.Title);
        Assert.Equal(Code, pair.Code);
        Assert.Contains("set up before", AgentPromptContent.Pairing("Claude Desktop", Code, true).Message);
        Assert.Equal("‘Claude’ wants to add 14 tasks", AgentPromptContent.Bulk("Claude", "add 14 tasks", 14).Title);
    }

    [Fact]
    public void DiscardUnpaired_RemovesAnUnusedConnection_ButNotAPairedOne()
    {
        var f = new Fixture(); f.Connect();
        f.Runtime.DiscardUnpaired(Code);
        Assert.Null(f.Runtime.Connection(Code));
        f.Connect(); f.Vault.Set("taskfold.agent." + Code, "s");
        f.Runtime.Load();
        f.Runtime.DiscardUnpaired(Code);
        Assert.NotNull(f.Runtime.Connection(Code));
    }
}
