using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.LogicalTree;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Fictional documents and names shared by the team template and shared workflow previews. Nothing here reaches the hosted service.</summary>
public static class TeamPreviewData
{
    public const string Account = "11111111-2222-4333-8444-555555555555";
    public const string Origin = "https://example.test";
    public const string Team = "aaaaaaaa-1111-4111-8111-aaaaaaaaaaaa";
    public const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    public static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-10-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    public static JsonObject J(string json) => Rec.ParseObject(json);

    /// <summary>A launch checklist with a section, labels and a checklist item (a project template).</summary>
    public static JsonObject ProjectDocument(string name = "Launch checklist")
    {
        var root = new JsonObject { ["id"] = "root", ["user_id"] = Account, ["name"] = name, ["parent_id"] = null, ["is_archived"] = false };
        var section = J("""{"id":"section","name":"Prepare","project_id":"root","order_index":0}""");
        var label = J("""{"id":"label","name":"Studio","color":"#123456"}""");
        var brief = MultiLineCapture.NewTask(Account, "root", Now);
        brief["id"] = "brief"; brief["title"] = "Write the brief"; brief["section_id"] = "section"; brief["due_date"] = "2026-10-20"; brief["labels"] = new JsonArray("label");
        var outline = MultiLineCapture.NewTask(Account, "", Now); outline["title"] = "Outline the audience"; brief["subtasks"] = new JsonArray(outline);
        var review = MultiLineCapture.NewTask(Account, "root", Now); review["id"] = "review"; review["title"] = "Review with the team"; review["due_date"] = "2026-10-22";
        var snapshot = new Snapshot { Tables = new() { ["projects"] = [root], ["sections"] = [section], ["tasks"] = [brief, review], ["labels"] = [label] } };
        return ProjectTemplate.Capture(ProjectTemplateKind.Project, "root", snapshot, Now, hooks: TeamTemplateServices.Hooks).Document;
    }

    /// <summary>A single task template.</summary>
    public static JsonObject TaskDocument(string title = "Weekly status note")
    {
        var task = MultiLineCapture.NewTask(Account, "root", Now); task["id"] = "one"; task["title"] = title;
        var snapshot = new Snapshot { Tables = new() { ["projects"] = [new JsonObject { ["id"] = "root", ["user_id"] = Account, ["name"] = "Root" }], ["tasks"] = [task] } };
        return ProjectTemplate.Capture(ProjectTemplateKind.Task, "one", snapshot, Now, hooks: TeamTemplateServices.Hooks).Document;
    }

    public static JsonObject PrivateRow(string name, JsonObject document, string id)
        => new() { ["id"] = id, ["user_id"] = Account, ["name"] = name, ["document"] = document.DeepClone() };

    public static string Pad(int n) => $"{n:D4}";
    public static string Id(string prefix, int n) => $"{prefix}-{Pad(n)}-4{n:D3}-8{n:D3}-{new string(prefix[0], 12)}";

    /// <summary>The team as the organization service returns it: you are an admin (or a plain member).</summary>
    public static TeamOrganizationDetail Organization(string role = "admin", string state = "active", double revision = 4)
    {
        var raw = new JsonObject { ["id"] = Team, ["name"] = "Design studio", ["role"] = role, ["state"] = state, ["revision"] = revision, ["folders"] = new JsonArray(
            new JsonObject { ["id"] = Id("cccccccc", 1), ["name"] = "Client work", ["position"] = 1 }, new JsonObject { ["id"] = Id("cccccccc", 2), ["name"] = "Internal", ["position"] = 2 }) };
        if (role is "owner" or "admin")
        {
            raw["members"] = new JsonArray(new JsonObject { ["user_id"] = Account, ["role"] = role }, new JsonObject { ["user_id"] = "ffffffff-0000-4000-8000-ffffffffffff", ["role"] = role == "owner" ? "member" : "owner" });
            raw["invitations"] = new JsonArray();
        }
        return new TeamOrganizationDetail(J(raw.ToJsonString()), Team, Account, Origin);
    }

    public static TeamOrganizationOverview Overview(bool enabled = true)
    {
        var teams = new JsonArray(new JsonObject { ["id"] = Team, ["name"] = "Design studio", ["role"] = "admin", ["state"] = "active", ["revision"] = 4 });
        return new TeamOrganizationOverview(J(new JsonObject { ["teams"] = teams, ["enabled"] = enabled }.ToJsonString()), J($"{{\"enabled\":{enabled.ToString().ToLowerInvariant()},\"invitations\":[]}}"), Account, Origin);
    }
}

/// <summary>An in-memory team library that answers exactly like the hosted one and can lose the reply to a change (the change is still applied).</summary>
public sealed class FakeTeamTemplateService : ITeamTemplateService
{
    public string Account => TeamPreviewData.Account;
    public string Origin => TeamPreviewData.Origin;
    public string Role = "admin";
    public string State = "active";
    public bool Unavailable;
    public bool LoseReply;
    public double Revision = 3;
    public readonly List<(TeamTemplateMetadata Meta, JsonObject Document)> Items = [];
    public readonly Dictionary<string, TeamTemplateReceipt> Applied = [];
    public int Sent;

    public FakeTeamTemplateService Add(string id, string name, JsonObject document, double revision = 1)
    {
        Items.Add((new TeamTemplateMetadata(id, name, revision, TeamPreviewData.Now.AddDays(-9), TeamPreviewData.Now.AddDays(-2)), document));
        Items.Sort((a, b) => string.CompareOrdinal(a.Meta.Id, b.Meta.Id));
        return this;
    }

    JsonObject Scope()
    {
        var manage = State == "active" && Role is "owner" or "admin";
        return new JsonObject { ["library_protocol"] = 1, ["account"] = Account, ["team_id"] = TeamPreviewData.Team, ["team_state"] = State, ["role"] = Role, ["can_manage"] = manage };
    }

    static JsonObject Meta(TeamTemplateMetadata m) => new() { ["id"] = m.Id, ["name"] = m.Name, ["revision"] = m.Revision, ["created_at"] = m.Created.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), ["updated_at"] = m.Updated.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) };

    public Task<string> FenceAsync(CancellationToken ct = default)
        => Unavailable ? throw new TeamWorkspaceUnavailable() : Task.FromResult(TeamPreviewData.Token);

    public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => Task.FromResult(TeamPreviewData.Organization(Role, State));

    public Task<TeamTemplatePage> PageAsync(string team, string? after = null, double? revision = null, CancellationToken ct = default)
    {
        var rows = Items.Where(i => after is null || string.CompareOrdinal(i.Meta.Id, after) > 0).Take(TeamTemplatePage.PageSize).ToList();
        var raw = Scope();
        raw["library_revision"] = Items.Count == 0 ? 0 : Revision; raw["items"] = new JsonArray(rows.Select(r => (JsonNode?)Meta(r.Meta)).ToArray());
        raw["next_cursor"] = rows.Count == TeamTemplatePage.PageSize && Items.Count > rows.Count + (after is null ? 0 : Items.Count(i => string.CompareOrdinal(i.Meta.Id, after) <= 0)) ? rows[^1].Meta.Id : null;
        return Task.FromResult(new TeamTemplatePage(TeamPreviewData.J(raw.ToJsonString()), Account, Origin, team, after, revision));
    }

    public Task<TeamTemplateDetail> DetailAsync(string team, string template, CancellationToken ct = default)
    {
        var item = Items.FirstOrDefault(i => i.Meta.Id == template);
        if (item.Meta is null) throw new BackendException(BackendErrorKind.InvalidRequest, TeamTemplateValue.InvalidMessage);
        var raw = Scope(); var row = Meta(item.Meta); row["document"] = item.Document.DeepClone(); raw["item"] = row;
        return Task.FromResult(new TeamTemplateDetail(TeamPreviewData.J(raw.ToJsonString()), Account, Origin, team, template, TeamTemplateServices.Hooks));
    }

    public Task<TeamTemplateReceipt> CommandAsync(TeamTemplateCommand command, CancellationToken ct = default)
    {
        Sent++;
        if (!Applied.TryGetValue(command.Id, out var receipt))
        {
            var revision = command.Action switch { TeamTemplateAction.Publish => 1d, TeamTemplateAction.Replace => command.Body["revision"]!.GetValue<double>() + 1, _ => command.Body["revision"]!.GetValue<double>() };
            Items.RemoveAll(i => i.Meta.Id == command.Template);
            if (command.Action != TeamTemplateAction.Delete) Add(command.Template, command.Body.StrOr("name"), (JsonObject)command.Body["document"]!.DeepClone(), revision);
            Revision++;
            var raw = new JsonObject
            {
                ["library_protocol"] = 1, ["account"] = Account, ["team_id"] = command.Team, ["request_id"] = command.Id, ["operation"] = command.Action.Wire(), ["template_id"] = command.Template,
                ["revision"] = revision, ["deleted"] = command.Action == TeamTemplateAction.Delete, ["replayed"] = false,
            };
            if (command.Body.ContainsKey("workflow_types_protocol")) raw["workflow_types_protocol"] = 1;
            receipt = new TeamTemplateReceipt(TeamPreviewData.J(raw.ToJsonString()));
            Applied[command.Id] = receipt;
            if (LoseReply) { LoseReply = false; throw new BackendException(BackendErrorKind.Offline, "offline"); }
            return Task.FromResult(command.Confirmed(receipt.Raw));
        }
        var again = (JsonObject)receipt.Raw.DeepClone(); again["replayed"] = true;
        return Task.FromResult(command.Confirmed(again));
    }
}

/// <summary>A screen, its fake library and its vault, plus the little helpers previews and self tests share.</summary>
public sealed class TeamTemplateRig
{
    public FakeTeamTemplateService Service = new();
    public MemorySecretVault Secrets = new();
    public List<JsonObject> Privates = [];
    public List<string> SavedPrivate = [];
    public TeamTemplateLibraryView View = null!;
    public int Closed;

    public static readonly string[] TemplateIds = [TeamPreviewData.Id("bbbbbbbb", 1), TeamPreviewData.Id("bbbbbbbb", 2), TeamPreviewData.Id("bbbbbbbb", 3)];

    /// <summary>Three fictional templates: two projects and a task.</summary>
    public static FakeTeamTemplateService Library(string role = "admin")
        => new FakeTeamTemplateService { Role = role }
            .Add(TemplateIds[0], "Client onboarding", TeamPreviewData.ProjectDocument("Client onboarding"), 2)
            .Add(TemplateIds[1], "Launch checklist", TeamPreviewData.ProjectDocument(), 1)
            .Add(TemplateIds[2], "Weekly status note", TeamPreviewData.TaskDocument(), 3);

    public static TeamTemplateRig Make(Action<TeamTemplateRig>? arrange = null, Action<TeamTemplateRig>? settle = null, string role = "admin", bool empty = false)
    {
        var rig = new TeamTemplateRig { Service = empty ? new FakeTeamTemplateService { Role = role } : Library(role) };
        rig.Privates.Add(TeamPreviewData.PrivateRow("Retro agenda", TeamPreviewData.TaskDocument("Run the retro"), TeamPreviewData.Id("eeeeeeee", 1)));
        rig.Privates.Add(TeamPreviewData.PrivateRow("Website relaunch", TeamPreviewData.ProjectDocument("Website relaunch"), TeamPreviewData.Id("eeeeeeee", 2)));
        arrange?.Invoke(rig);
        TeamTemplateServices.Override = rig.Service;
        TeamTemplateServices.VaultOverride = new TeamCommandVault(rig.Secrets, TeamTemplateCommand.StoragePrefix, TeamTemplateCommand.MaximumStoredBytes);
        TeamTemplateServices.PrivateTemplatesOverride = () => rig.Privates;
        TeamTemplateServices.SavePrivateOverride = (name, _) => { rig.SavedPrivate.Add(name); return Task.FromResult(true); };
        rig.View = new TeamTemplateLibraryView(TeamPreviewData.Team, () => rig.Closed++, null);
        Until(() => !rig.View.Working);
        settle?.Invoke(rig);
        return rig;
    }

    public static void Reset()
    {
        TeamTemplateServices.Override = null; TeamTemplateServices.VaultOverride = null; TeamTemplateServices.PrivateTemplatesOverride = null; TeamTemplateServices.SavePrivateOverride = null;
    }

    public static Button? Btn(Control root, string text) => root.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => b.IsEnabled && (b.Content as string == text
        || (b.Content is StackPanel p && p.Children.OfType<TextBlock>().Any(t => t.Text == text)) || (b.Content is Grid g && g.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == text))));
    public static bool Shows(Control root, string text) => root.GetLogicalDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains(text));
    public static void Click(Control root, string text) { Btn(root, text)?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }

    public static bool Until(Func<bool> condition, int ms = 5000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        Dispatcher.UIThread.RunJobs();
        while (!condition()) { if (DateTime.UtcNow > end) return false; Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Dispatcher.UIThread.RunJobs();
        return true;
    }

    public void ClickAndWait(string text) { Click(View, text); Until(() => !View.Working); }
}

/// <summary>Preview screens of the team template library (registered by the coordinator).</summary>
public static class TeamTemplateLibraryPreviews
{
    static Window Frame(Control content, double width = 620, double height = 700)
    {
        var border = new Border { Child = content };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Ground"));
        var window = new Window { Width = width, Height = height, Content = border, CanResize = false };
        window.Show();
        for (var i = 0; i < 12; i++) { Thread.Sleep(15); Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        return window;
    }

    static Func<Window> Screen(Action<TeamTemplateRig>? arrange = null, Action<TeamTemplateRig>? settle = null, string role = "admin", bool empty = false, double height = 700)
        => () => { var rig = TeamTemplateRig.Make(arrange, settle, role, empty); TeamTemplateRig.Reset(); return Frame(rig.View, 620, height); };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-templates-list", Screen(height: 560));
        yield return ("team-templates-member", Screen(role: "member", height: 500));
        yield return ("team-templates-empty", Screen(empty: true, height: 380));
        yield return ("team-templates-unavailable", Screen(arrange: r => r.Service.Unavailable = true, height: 300));
        yield return ("team-template-detail", Screen(settle: r => r.ClickAndWait("Client onboarding"), height: 780));
        yield return ("team-template-publish", Screen(settle: r => r.ClickAndWait("Publish a template"), height: 420));
        yield return ("team-template-saved-request", Screen(settle: r =>
        {
            r.Service.LoseReply = true; r.ClickAndWait("Publish a template");
            r.ClickAndWait("Publish to team"); r.ClickAndWait("Confirm");
        }, height: 520));
    }
}
