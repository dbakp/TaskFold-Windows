using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>An in-memory service for shared workflow runs: it lists destinations, reads templates and applies runs, and can lose the reply to a run (the run is still applied).</summary>
public sealed class FakeTeamWorkflowRunService : ITeamWorkflowRunService
{
    public string Account => TeamPreviewData.Account;
    public string Origin => TeamPreviewData.Origin;
    public bool LoseReply;
    public bool Headings = true;
    public readonly Dictionary<string, JsonObject> Personal = [];
    public readonly List<JsonObject> ProjectRows = [];
    public readonly Dictionary<string, TeamWorkflowRunReceipt> Applied = [];
    public readonly List<TeamWorkflowRunCommand> Sent = [];

    public static JsonObject Project(string id, string name, string role = "editor", string visibility = "team")
        => new() { ["id"] = id, ["team_id"] = TeamPreviewData.Team, ["role"] = role, ["visibility"] = visibility, ["can_edit_tasks"] = false, ["can_manage_access"] = role == "manager", ["revision"] = 2, ["folder_id"] = null, ["name"] = name,
            ["project_state_protocol"] = 1, ["is_archived"] = false, ["ancestor_archived"] = false, ["project_hierarchy_protocol"] = 1, ["parent_id"] = null, ["parent_unavailable"] = false };

    public Task<string> FenceAsync(CancellationToken ct = default) => Task.FromResult(TeamPreviewData.Token);
    public Task<TeamOrganizationOverview> OverviewAsync(CancellationToken ct = default) => Task.FromResult(TeamPreviewData.Overview());
    public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => Task.FromResult(TeamPreviewData.Organization("admin"));
    public Task<bool> SupportsHeadingsAsync(CancellationToken ct = default) => Task.FromResult(Headings);

    public Task<TeamWorkflowProjectPage> ProjectPageAsync(string team, string? after = null, CancellationToken ct = default)
    {
        var rows = ProjectRows.Where(r => after is null || string.CompareOrdinal(r.Str("id"), after) > 0).OrderBy(r => r.Str("id"), StringComparer.Ordinal).Take(50).Select(r => (JsonNode?)r.Clone()).ToArray();
        var raw = new JsonObject { ["protocol"] = 1, ["account"] = Account, ["team_id"] = team, ["team_state"] = "active", ["setup_paused"] = false, ["team_revision"] = 4, ["task_writes_enabled"] = false, ["projects"] = new JsonArray(rows), ["next_cursor"] = null };
        return Task.FromResult(new TeamWorkflowProjectPage(TeamPreviewData.J(raw.ToJsonString()), Account, Origin, team, after));
    }

    public Task<JsonObject> PersonalSourceAsync(string id, CancellationToken ct = default)
        => Personal.TryGetValue(id, out var row) ? Task.FromResult(row.Clone()) : throw new BackendException(BackendErrorKind.InvalidRequest, TeamWorkflowValue.InvalidMessage);

    public Task<Dictionary<string, List<string>>> BaseOrdersAsync(TeamWorkflowRunPlan plan, CancellationToken ct = default)
        => Task.FromResult(plan.Orders.ToDictionary(o => o.Key, _ => new List<string> { "ffffffff-0000-4000-8000-000000000001" }));

    public Task<TeamWorkflowRunReceipt> RunAsync(TeamWorkflowRunCommand command, CancellationToken ct = default)
    {
        Sent.Add(command);
        var tasks = new JsonArray(command.Body.Arr("tasks")!.Select(t => (JsonNode?)new JsonObject { ["id"] = t!["id"]!.DeepClone(), ["generation"] = t["task_generation"]!.DeepClone(), ["project_id"] = t["project_id"]!.DeepClone() }).ToArray());
        JsonArray Ids(string key) => new(command.Body.Arr(key)!.Select(r => (JsonNode?)r!["id"]!.DeepClone()).ToArray());
        var first = !Applied.ContainsKey(command.Id);
        var raw = new JsonObject { ["run_protocol"] = 1, ["account"] = Account, ["team_id"] = command.Team, ["request_id"] = command.Id, ["projects"] = Ids("projects"), ["sections"] = Ids("sections"), ["tasks"] = tasks, ["replayed"] = !first };
        if (command.Body.ContainsKey("workflow_types_protocol")) raw["workflow_types_protocol"] = 1;
        var receipt = new TeamWorkflowRunReceipt(TeamPreviewData.J(raw.ToJsonString()));
        Applied[command.Id] = receipt;
        if (first && LoseReply) { LoseReply = false; throw new BackendException(BackendErrorKind.Offline, "offline"); }
        return Task.FromResult(receipt);
    }
}

/// <summary>A screen, its fake service and its vault for the shared workflow run.</summary>
public sealed class TeamWorkflowRunRig
{
    public FakeTeamWorkflowRunService Service = new();
    public MemorySecretVault Secrets = new();
    public TeamWorkflowRunView View = null!;
    public int Closed;
    public string TemplateId = "";

    public static readonly string ProjectOne = TeamPreviewData.Id("bbbbbbbb", 1);
    public static readonly string ProjectTwo = TeamPreviewData.Id("bbbbbbbb", 2);

    /// <summary>A rig whose personal template is a project template (<paramref name="project"/>) or a single task.</summary>
    public static TeamWorkflowRunRig Make(bool project = true, Action<TeamWorkflowRunRig>? arrange = null, Action<TeamWorkflowRunRig>? settle = null, bool openSaved = false)
    {
        var rig = new TeamWorkflowRunRig();
        rig.TemplateId = TeamPreviewData.Id("eeeeeeee", 5);
        rig.Service.Personal[rig.TemplateId] = TeamPreviewData.PrivateRow(project ? "Launch checklist" : "Weekly status note", project ? TeamPreviewData.ProjectDocument() : TeamPreviewData.TaskDocument(), rig.TemplateId);
        rig.Service.ProjectRows.Add(FakeTeamWorkflowRunService.Project(ProjectOne, "Website relaunch", "manager"));
        rig.Service.ProjectRows.Add(FakeTeamWorkflowRunService.Project(ProjectTwo, "Brand refresh"));
        arrange?.Invoke(rig);
        TeamWorkflowRunServices.Override = rig.Service;
        TeamWorkflowRunServices.VaultOverride = new TeamCommandVault(rig.Secrets, TeamWorkflowRunCommand.StoragePrefix, TeamWorkflowRunCommand.MaximumStoredBytes);
        TeamTemplateServices.Override = new FakeTeamTemplateService();
        rig.View = openSaved ? new TeamWorkflowRunView(null, null, null, () => rig.Closed++, null) : new TeamWorkflowRunView(rig.TemplateId, null, null, () => rig.Closed++, null);
        Until(() => !rig.View.Working);
        settle?.Invoke(rig);
        return rig;
    }

    public static void Reset() { TeamWorkflowRunServices.Override = null; TeamWorkflowRunServices.VaultOverride = null; TeamTemplateServices.Override = null; }

    public static bool Until(Func<bool> condition, int ms = 5000) => TeamTemplateRig.Until(condition, ms);
    public static Button? Btn(Control root, string text) => TeamTemplateRig.Btn(root, text);
    public static bool Shows(Control root, string text) => TeamTemplateRig.Shows(root, text);
    public void ClickAndWait(string text) { TeamTemplateRig.Click(View, text); Until(() => !View.Working); }

    /// <summary>Picks the team in the first dropdown (index 0) and waits for the destinations to load.</summary>
    public void ChooseTeam()
    {
        var combo = View.GetLogicalDescendants().OfType<ComboBox>().First();
        combo.SelectedIndex = 1; Dispatcher.UIThread.RunJobs();
        Until(() => !View.Working);
    }
}

/// <summary>Preview screens of the shared workflow run (registered by the coordinator).</summary>
public static class TeamWorkflowRunPreviews
{
    static Window Frame(Control content, double width = 640, double height = 760)
    {
        var border = new Border { Child = content };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Ground"));
        var window = new Window { Width = width, Height = height, Content = border, CanResize = false };
        window.Show();
        for (var i = 0; i < 12; i++) { Thread.Sleep(15); Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        return window;
    }

    static Func<Window> Screen(bool project = true, Action<TeamWorkflowRunRig>? arrange = null, Action<TeamWorkflowRunRig>? settle = null, bool openSaved = false, double height = 760)
        => () => { var rig = TeamWorkflowRunRig.Make(project, arrange, settle, openSaved); TeamWorkflowRunRig.Reset(); return Frame(rig.View, 640, height); };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-workflow-run-team", Screen(height: 720));
        yield return ("team-workflow-run-setup", Screen(settle: r => r.ChooseTeam(), height: 900));
        yield return ("team-workflow-run-project", Screen(project: false, settle: r => r.ChooseTeam(), height: 700));
        yield return ("team-workflow-run-review", Screen(settle: r => { r.ChooseTeam(); r.ClickAndWait("Review workflow"); }, height: 900));
        yield return ("team-workflow-run-saved", Screen(arrange: r => r.Service.LoseReply = true, settle: r =>
        {
            r.ChooseTeam(); r.ClickAndWait("Review workflow");
            var box = r.View.GetLogicalDescendants().OfType<CheckBox>().First(); box.IsChecked = true; Dispatcher.UIThread.RunJobs();
            r.ClickAndWait("Create workflow");
        }, height: 520));
        yield return ("team-workflow-run-none", Screen(openSaved: true, height: 300));
    }
}
