using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>
/// An in-memory team project service that answers exactly like the hosted one (the Mac's fixture peer): the same rows, the same branch reviews, the
/// same receipts, and a lost reply on demand (the change is still applied). It never leaves the process.
/// </summary>
public sealed class FakeTeamProjectService : ITeamProjectManagementService
{
    public const string Owner = "ea320000-0000-4000-8000-000000000001", Admin = "ea320000-0000-4000-8000-000000000002", Member = "ea320000-0000-4000-8000-000000000003", Guest = "ea320000-0000-4000-8000-000000000004";
    public const string Team = "ea320000-0000-4000-8000-0000000000a1", Folder = "ea320000-0000-4000-8000-0000000000f1";
    public const string Reading = "ea330000-0000-4000-8000-000000000001", Workshop = "ea330000-0000-4000-8000-000000000002", Shelf = "ea330000-0000-4000-8000-000000000003", Brand = "ea330000-0000-4000-8000-000000000004";
    public const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    public const string PreviewOrigin = "https://example.test";

    sealed class P
    {
        public string Id = "", Name = "", Visibility = "private";
        public string? Folder, Parent;
        public double Revision = 1;
        public bool Archived;
        public readonly Dictionary<string, string> Grants = [];
    }

    readonly Dictionary<string, P> _projects = [];
    public readonly Dictionary<string, TeamProjectCommandReceipt> Applied = [];
    public readonly List<TeamProjectCommand> Calls = [];
    public bool LoseReply, Unavailable, FailRead, SetupPaused, TeamArchived;
    public string Actor { get; }
    public string Account => Actor;
    public string Origin => PreviewOrigin;

    public static string TeamRole(string account) => account switch { Owner => "owner", Admin => "admin", Guest => "guest", _ => "member" };
    public static string Person(string account) => account switch { Owner => "Alex Rivera", Admin => "Priya Nair", Guest => "Jordan Vale", _ => "Sam Chen" };

    public FakeTeamProjectService(string actor = Owner)
    {
        Actor = actor;
        Add(Reading, "Reading room", "private", null, null, false);
        Add(Workshop, "Design workshop", "team", Folder, null, false);
        Add(Shelf, "Reference shelf", "private", null, Reading, true);
        Add(Brand, "Brand guidelines", "team", null, null, false);
        _projects[Reading].Grants[Member] = "viewer";
    }

    void Add(string id, string name, string visibility, string? folder, string? parent, bool archived)
        => _projects[id] = new P { Id = id, Name = name, Visibility = visibility, Folder = folder, Parent = parent, Archived = archived, Grants = { [Owner] = "manager" } };

    public IReadOnlyCollection<string> Names => _projects.Values.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => p.Name).ToList();
    public string? NameOf(string id) => _projects.GetValueOrDefault(id)?.Name;
    public bool IsArchived(string id) => _projects[id].Archived;
    public string? ParentOf(string id) => _projects[id].Parent;
    public string VisibilityOf(string id) => _projects[id].Visibility;
    public string? GrantOf(string id, string user) => _projects[id].Grants.GetValueOrDefault(user);
    public string? IdByName(string name) => _projects.Values.FirstOrDefault(p => p.Name == name)?.Id;

    string? Role(P p)
    {
        var team = TeamRole(Actor);
        if (team is "owner" or "admin") return "manager";
        return p.Grants.GetValueOrDefault(Actor) ?? (team == "member" && p.Visibility == "team" ? "editor" : null);
    }

    bool AncestorArchived(P p)
    {
        for (var parent = p.Parent; parent is not null && _projects.TryGetValue(parent, out var q); parent = q.Parent) if (q.Archived) return true;
        return false;
    }

    JsonObject Context() => new()
    {
        ["protocol"] = 1, ["account"] = Actor, ["team_id"] = Team, ["team_revision"] = 3, ["team_state"] = TeamArchived ? "archived" : "active", ["setup_paused"] = SetupPaused,
    };

    JsonObject Present(P p)
    {
        var role = Role(p)!;
        var unavailable = p.Parent is not null && (!_projects.TryGetValue(p.Parent, out var parent) || Role(parent) is null);
        return new JsonObject
        {
            ["id"] = p.Id, ["team_id"] = Team, ["name"] = p.Name, ["visibility"] = p.Visibility, ["folder_id"] = p.Folder, ["revision"] = p.Revision, ["role"] = role,
            ["can_edit_tasks"] = false, ["can_manage_access"] = role == "manager",
            ["project_hierarchy_protocol"] = 1, ["parent_id"] = unavailable ? null : p.Parent, ["parent_unavailable"] = unavailable,
            ["project_state_protocol"] = 1, ["is_archived"] = p.Archived, ["ancestor_archived"] = AncestorArchived(p),
        };
    }

    List<string> Branch(string root)
    {
        var result = new List<string>(); var queue = new Queue<(string, int)>([(root, 1)]);
        while (queue.Count > 0)
        {
            var (id, depth) = queue.Dequeue();
            if (result.Count >= 1000 || depth > 20 || result.Contains(id) || !_projects.TryGetValue(id, out var p) || Role(p) != "manager") throw TeamProjectCommand.Invalid;
            result.Add(id);
            foreach (var child in _projects.Values.Where(c => c.Parent == id).OrderBy(c => c.Id, StringComparer.Ordinal)) queue.Enqueue((child.Id, depth + 1));
        }
        return result;
    }

    void Gate() { if (Unavailable) throw new TeamWorkspaceUnavailable(); if (FailRead) throw new BackendException(BackendErrorKind.Offline, "offline"); }

    public Task<string> FenceAsync(CancellationToken ct = default) { Gate(); return Task.FromResult(Token); }

    public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default)
    {
        Gate();
        var role = TeamRole(Actor);
        var raw = new JsonObject { ["id"] = Team, ["name"] = "Design studio", ["role"] = role, ["state"] = TeamArchived ? "archived" : "active", ["revision"] = 3 };
        if (role != "guest") raw["folders"] = new JsonArray(new JsonObject { ["id"] = Folder, ["name"] = "Design systems", ["position"] = 0 });
        if (role is "owner" or "admin")
        {
            raw["members"] = new JsonArray(new[] { Owner, Admin, Member, Guest }.Select(a => (JsonNode?)new JsonObject { ["user_id"] = a, ["role"] = TeamRole(a), ["display_name"] = Person(a), ["verified_email"] = Person(a).Split(' ')[0].ToLowerInvariant() + "@example.test" }).ToArray());
            raw["invitations"] = new JsonArray();
        }
        return Task.FromResult(new TeamOrganizationDetail(Rec.ParseObject(raw.ToJsonString()), Team, Actor, Origin));
    }

    public Task<TeamProjectPage> PageAsync(string team, string? after = null, CancellationToken ct = default)
    {
        Gate();
        var rows = _projects.Values.Where(p => Role(p) is not null && (after is null || string.CompareOrdinal(p.Id, after) > 0)).OrderBy(p => p.Id, StringComparer.Ordinal).ToList();
        var raw = Context();
        raw["task_writes_enabled"] = false; raw["projects"] = new JsonArray(rows.Take(50).Select(p => (JsonNode?)Present(p)).ToArray()); raw["next_cursor"] = rows.Count > 50 ? rows[49].Id : null;
        return Task.FromResult(new TeamProjectPage(Rec.ParseObject(raw.ToJsonString()), Actor, Origin, team, after));
    }

    public Task<TeamProjectManagementDetail> DetailAsync(string team, string project, CancellationToken ct = default)
    {
        Gate();
        if (!_projects.TryGetValue(project, out var p) || Role(p) is null) throw new TeamProjectAccessUnavailable();
        var raw = Context();
        foreach (var (k, v) in Present(p)) raw[k] = v?.DeepClone();
        if (Role(p) == "manager")
        {
            raw["grants"] = new JsonArray(p.Grants.OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => (JsonNode?)new JsonObject { ["user_id"] = g.Key, ["role"] = g.Value }).ToArray());
            raw["eligible_members"] = new JsonArray(new[] { Owner, Admin, Member, Guest }.Select(a => (JsonNode?)new JsonObject { ["user_id"] = a, ["role"] = TeamRole(a), ["display_name"] = Person(a) }).ToArray());
        }
        return Task.FromResult(new TeamProjectManagementDetail(Rec.ParseObject(raw.ToJsonString()), Actor, Origin, team, project));
    }

    public Task<TeamProjectStructureReview> StructureReviewAsync(string team, string project, TeamProjectAction action, CancellationToken ct = default)
    {
        Gate();
        var detail = DetailAsync(team, project, ct).GetAwaiter().GetResult();
        if (!action.Structural() || !detail.Access.CanManageAccess || detail.Access.Archive is not { } archive) throw TeamProjectCommand.Invalid;
        var raw = Context();
        raw["id"] = project; raw["operation"] = action.Wire(); raw["revision"] = detail.Access.Revision; raw["project_state_protocol"] = 1; raw["is_archived"] = archive.Own; raw["ancestor_archived"] = archive.Inherited;
        raw["tree_token"] = Token; raw["affected_count"] = Branch(project).Count;
        return Task.FromResult(new TeamProjectStructureReview(Rec.ParseObject(raw.ToJsonString()), Actor, Origin, team, project, action));
    }

    public Task<TeamProjectHierarchyReview> HierarchyReviewAsync(string team, string project, string? parent, TeamProjectAction action, CancellationToken ct = default)
    {
        Gate();
        if (!action.Hierarchical() || TeamRole(Actor) == "guest" || SetupPaused) throw TeamProjectCommand.Invalid;
        _projects.TryGetValue(project, out var row);
        List<string> ids;
        if (action == TeamProjectAction.Move) { ids = Branch(project); if (row?.Parent == parent) throw TeamProjectCommand.Invalid; }
        else { if (row is not null || parent is null) throw TeamProjectCommand.Invalid; ids = [project]; }
        double? parentRevision = null; var inherited = false;
        if (parent is not null)
        {
            if (ids.Contains(parent) || !_projects.TryGetValue(parent, out var target) || Role(target) != "manager") throw TeamProjectCommand.Invalid;
            parentRevision = target.Revision; inherited = target.Archived || AncestorArchived(target);
        }
        var raw = Context();
        raw["project_hierarchy_protocol"] = 1; raw["id"] = project; raw["operation"] = action.Wire(); raw["revision"] = action.Creation() ? null : row!.Revision; raw["parent_id"] = parent;
        raw["parent_revision"] = parentRevision; raw["tree_token"] = Token; raw["affected_count"] = ids.Count; raw["is_archived"] = row?.Archived ?? false; raw["destination_archived"] = inherited;
        return Task.FromResult(new TeamProjectHierarchyReview(Rec.ParseObject(raw.ToJsonString()), Actor, Origin, team, project, action));
    }

    public Task<TeamProjectCommandReceipt> CommandAsync(TeamProjectCommand command, CancellationToken ct = default)
    {
        Calls.Add(command);
        if (Applied.TryGetValue(command.Id, out var again)) return Task.FromResult(command.Confirmed(again.Raw));
        _projects.TryGetValue(command.Project, out var row);
        if (command.Action.Creation() ? TeamRole(Actor) == "guest" || row is not null : row is null || Role(row) != "manager") throw new BackendException(BackendErrorKind.Rejected, "denied", 403, "42501");
        if (!command.Body["team_revision"]!.GetValue<double>().Equals(3d) || (!command.Action.Creation() && command.Body["revision"]!.GetValue<double>() != row!.Revision)) throw new BackendException(BackendErrorKind.Conflict, "changed", 409, "PT409");
        var affected = new List<string> { command.Project };
        switch (command.Action)
        {
            case TeamProjectAction.Move or TeamProjectAction.CreateSubproject:
                var parent = TeamValue.OptionalId(command.Body, "parent_id");
                var reviewed = HierarchyReviewAsync(command.Team, command.Project, parent, command.Action).GetAwaiter().GetResult();
                if (!reviewed.CommandFields().All(f => Rec.Same(command.Body[f.Key], f.Value))) throw new BackendException(BackendErrorKind.Conflict, "changed", 409, "PT409");
                if (command.Action == TeamProjectAction.CreateSubproject)
                {
                    row = new P { Id = command.Project, Name = command.Body.StrOr("name"), Visibility = command.Body.StrOr("visibility"), Folder = command.Body.Str("folder_id") };
                    row.Grants[Actor] = "manager"; _projects[row.Id] = row;
                }
                else affected = Branch(command.Project);
                row!.Parent = parent;
                break;
            case TeamProjectAction.Create:
                row = new P { Id = command.Project, Name = command.Body.StrOr("name"), Visibility = command.Body.StrOr("visibility"), Folder = command.Body.Str("folder_id") };
                row.Grants[Actor] = "manager"; _projects[row.Id] = row;
                break;
            case TeamProjectAction.Settings: row!.Visibility = command.Body.StrOr("visibility"); row.Folder = command.Body.Str("folder_id"); break;
            case TeamProjectAction.Rename: row!.Name = command.Body.StrOr("name"); break;
            case TeamProjectAction.Archive or TeamProjectAction.Unarchive:
                affected = Branch(command.Project); row!.Archived = command.Action == TeamProjectAction.Archive; break;
            case TeamProjectAction.SetAccess: row!.Grants[command.Body.StrOr("user_id")] = command.Body.StrOr("role"); break;
            case TeamProjectAction.ResetAccess: row!.Grants.Remove(command.Body.StrOr("user_id")); break;
        }
        row.Revision = command.Action.Creation() ? 1 : row.Revision + 1;
        foreach (var id in affected.Where(i => i != command.Project)) _projects[id].Revision++;
        var result = new JsonObject
        {
            ["protocol"] = 1, ["account"] = Actor, ["team_id"] = command.Team, ["id"] = command.Project, ["request_id"] = command.Id, ["team_revision"] = 3, ["revision"] = row.Revision,
        };
        if (command.Action.Structural()) { result["project_state_protocol"] = 1; result["is_archived"] = row.Archived; result["ancestor_archived"] = AncestorArchived(row); result["affected_count"] = command.Body["affected_count"]!.DeepClone(); }
        if (command.Action.Hierarchical()) { result["project_hierarchy_protocol"] = 1; result["parent_id"] = row.Parent; result["affected_count"] = command.Body["affected_count"]!.DeepClone(); result["is_archived"] = row.Archived; result["ancestor_archived"] = AncestorArchived(row); }
        var receipt = new TeamProjectCommandReceipt(Rec.ParseObject(result.ToJsonString()));
        Applied[command.Id] = receipt;
        if (LoseReply) { LoseReply = false; throw new BackendException(BackendErrorKind.Offline, "offline"); }
        return Task.FromResult(command.Confirmed(receipt.Raw));
    }
}

/// <summary>One project screen over the fake service and an in-memory vault, plus the helpers previews and self tests share.</summary>
public sealed class TeamProjectRig
{
    public FakeTeamProjectService Service = null!;
    public MemorySecretVault Secrets = new();
    public TeamProjectManagementView View = null!;
    public int Closed, Changed;

    public static TeamProjectRig Make(Action<TeamProjectRig>? arrange = null, Action<TeamProjectRig>? settle = null, string actor = FakeTeamProjectService.Owner)
    {
        var rig = new TeamProjectRig { Service = new FakeTeamProjectService(actor) };
        arrange?.Invoke(rig);
        TeamProjectManagementServices.Override = rig.Service;
        TeamProjectManagementServices.VaultOverride = new TeamCommandVault(rig.Secrets, TeamProjectCommand.StoragePrefix);
        TeamProjectManagementServices.AfterChangeOverride = () => rig.Changed++;
        rig.View = new TeamProjectManagementView(FakeTeamProjectService.Team, () => rig.Closed++);
        Until(() => !rig.View.Working);
        settle?.Invoke(rig);
        return rig;
    }

    public static void Reset() { TeamProjectManagementServices.Override = null; TeamProjectManagementServices.VaultOverride = null; TeamProjectManagementServices.AfterChangeOverride = null; }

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

    /// <summary>Types into the first text box on the page (the project name).</summary>
    public void Type(string text) { var box = View.GetLogicalDescendants().OfType<TextBox>().First(); box.Text = text; Dispatcher.UIThread.RunJobs(); }
}

/// <summary>Preview screens of the team project screens (registered by the coordinator).</summary>
public static class TeamProjectManagementPreviews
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

    static Func<Window> Screen(Action<TeamProjectRig>? arrange = null, Action<TeamProjectRig>? settle = null, string actor = FakeTeamProjectService.Owner, double height = 760)
        => () => { var rig = TeamProjectRig.Make(arrange, settle, actor); return Frame(rig.View, 640, height); };
    // the service seam stays set while the preview window lives; the next screen replaces it

    static void Open(TeamProjectRig r, string name) => r.ClickAndWait(name);

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-projects-list", Screen(height: 620));
        yield return ("team-projects-member", Screen(actor: FakeTeamProjectService.Member, height: 520));
        yield return ("team-projects-unavailable", Screen(arrange: r => r.Service.Unavailable = true, height: 260));
        yield return ("team-projects-error", Screen(arrange: r => r.Service.FailRead = true, height: 260));
        yield return ("team-project-detail", Screen(settle: r => Open(r, "Reading room"), height: 900));
        yield return ("team-project-detail-viewer", Screen(actor: FakeTeamProjectService.Member, settle: r => Open(r, "Design workshop"), height: 460));
        yield return ("team-project-new", Screen(settle: r => { r.ClickAndWait("New project"); r.Type("Field guide"); }, height: 860));
        yield return ("team-project-archive-review", Screen(settle: r => { Open(r, "Design workshop"); r.ClickAndWait("Archive project"); }, height: 420));
        yield return ("team-project-move", Screen(settle: r => { Open(r, "Reference shelf"); r.ClickAndWait("Move project"); }, height: 560));
        yield return ("team-project-access", Screen(settle: r => { Open(r, "Reading room"); r.ClickAndWait("Change access"); }, height: 640));
        yield return ("team-project-saved-request", Screen(settle: r =>
        {
            r.Service.LoseReply = true; r.ClickAndWait("New project"); r.Type("Field guide"); r.ClickAndWait("Create");
        }, height: 760));
    }
}
