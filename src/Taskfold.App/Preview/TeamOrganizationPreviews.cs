using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>
/// An in-memory organization service that answers like the hosted <c>taskfold_teams</c> (the Mac's fixture peer): invented teams, the
/// same receipts, an idempotent request id, a gate-off answer and a lost reply on demand. It never leaves the process.
/// </summary>
public sealed class FakeTeamOrganizationService : ITeamOrganizationService
{
    public const string Me = "ea300000-0000-4000-8000-000000000001", Team = "ea300000-0000-4000-8000-000000000002", Other = "ea300000-0000-4000-8000-000000000009";
    public const string FolderA = "ea300000-0000-4000-8000-000000000003", FolderB = "ea300000-0000-4000-8000-000000000004";
    public const string InvitedTeam = "ea300000-0000-4000-8000-0000000000b1", Offer = "ea300000-0000-4000-8000-0000000000b2";

    sealed class T { public string Id = "", Name = "", Role = "owner", State = "active"; public double Revision = 1; public List<(string Id, string Name)> Folders = []; }

    readonly Dictionary<string, T> _teams = [];
    readonly Dictionary<string, TeamOrganizationCommandReceipt> _applied = [];
    public bool Unavailable, SetupPaused, LoseReply, WithInvitation, FailRead, LongNames;
    public string MyRole { get => _teams[Team].Role; set => _teams[Team].Role = value; }
    public readonly List<TeamOrganizationCommand> Calls = [];
    public string Account => Me;
    public string Origin => "https://example.test";

    public FakeTeamOrganizationService(string role = "owner")
    {
        _teams[Team] = new T { Id = Team, Name = "Design studio", Role = role, Revision = 3, Folders = [(FolderA, "Product design"), (FolderB, "Launch planning")] };
    }

    JsonObject Row(T t) => new() { ["id"] = t.Id, ["name"] = t.Name, ["role"] = t.Role, ["state"] = t.State, ["revision"] = t.Revision };

    public Task<TeamOrganizationOverview> OverviewAsync(CancellationToken ct = default)
    {
        if (Unavailable) throw new TeamWorkspaceUnavailable();
        if (FailRead) throw new BackendException(BackendErrorKind.Offline, "offline");
        var enabled = !SetupPaused;
        var list = new JsonObject { ["enabled"] = enabled, ["teams"] = new JsonArray(_teams.Values.OrderBy(t => t.Name).Select(t => (JsonNode)Row(t)).ToArray()) };
        var invites = new JsonArray();
        if (WithInvitation) invites.Add(new JsonObject { ["id"] = Offer, ["team_id"] = InvitedTeam, ["team_name"] = "Field research", ["role"] = "member", ["expires_at"] = DateTimeOffset.UtcNow.AddDays(5).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture), ["team_revision"] = 2.0 });
        return Task.FromResult(new TeamOrganizationOverview(list, new JsonObject { ["enabled"] = enabled, ["invitations"] = invites }, Account, Origin));
    }

    public Task<TeamOrganizationDetail> DetailAsync(string team, CancellationToken ct = default)
    {
        if (Unavailable) throw new TeamWorkspaceUnavailable();
        if (!_teams.TryGetValue(team, out var t)) throw new BackendException(BackendErrorKind.Rejected, "missing", code: "PT404");
        var raw = Row(t);
        if (t.Role != "guest") raw["folders"] = new JsonArray(t.Folders.Select((f, i) => (JsonNode)new JsonObject { ["id"] = f.Id, ["name"] = f.Name, ["position"] = i }).ToArray());
        if (t.Role is "owner" or "admin")
        {
            raw["members"] = new JsonArray(
                new JsonObject { ["user_id"] = Me, ["role"] = t.Role == "owner" ? "owner" : "admin", ["display_name"] = "Alex Rivera" },
                new JsonObject { ["user_id"] = Other, ["role"] = t.Role == "owner" ? "member" : "owner", ["display_name"] = "Priya Nair", ["verified_email"] = "priya@example.test" });
            var invitations = new JsonArray(new JsonObject { ["id"] = "ea300000-0000-4000-8000-0000000000c1", ["email"] = "sam@example.test", ["role"] = "member", ["expires_at"] = DateTimeOffset.UtcNow.AddDays(6).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) });
            if (LongNames)
            {
                raw["members"]!.AsArray().Add(new JsonObject { ["user_id"] = "ea300000-0000-4000-8000-0000000000d1", ["role"] = "admin", ["display_name"] = "Maximilian Alexander Featherstonehaugh-Ravenscroft", ["verified_email"] = "maximilian.featherstonehaugh-ravenscroft@a-very-long-company-name.example.test" });
                raw["members"]!.AsArray().Add(new JsonObject { ["user_id"] = "ea300000-0000-4000-8000-0000000000d2", ["role"] = "guest", ["verified_email"] = "contractor.with.a.really.long.address@subdomain.another-long-company-name.example.test" });
                invitations.Add(new JsonObject { ["id"] = "ea300000-0000-4000-8000-0000000000c2", ["email"] = "invitee.with.a.really.long.address@subdomain.another-long-company-name.example.test", ["role"] = "member", ["expires_at"] = DateTimeOffset.UtcNow.AddDays(6).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) });
            }
            raw["invitations"] = invitations;
        }
        return Task.FromResult(new TeamOrganizationDetail(raw, team, Account, Origin));
    }

    public Task<TeamOrganizationCommandReceipt> CommandAsync(TeamOrganizationCommand command, CancellationToken ct = default)
    {
        if (Unavailable) throw new TeamOrganizationCommandFailure("PGRST202");
        if (_applied.TryGetValue(command.Id, out var old)) return Task.FromResult(old);
        Calls.Add(command);
        T t;
        if (command.Action == TeamOrganizationAction.Create) { t = new T { Id = command.Team, Name = command.Name!, Revision = 0 }; _teams[t.Id] = t; }
        else t = _teams.TryGetValue(command.Team, out var found) ? found : throw new TeamOrganizationCommandFailure("PT404");
        if (command.Action != TeamOrganizationAction.Create && t.Revision != TeamValue.Revision(command.Body["revision"])) throw new TeamOrganizationCommandFailure("PT409");
        t.Revision++;
        string? folder = null, invitation = null, transfer = null;
        switch (command.Action)
        {
            case TeamOrganizationAction.Rename: t.Name = command.Name!; break;
            case TeamOrganizationAction.Archive: t.State = "archived"; break;
            case TeamOrganizationAction.Unarchive: t.State = "active"; break;
            case TeamOrganizationAction.FolderCreate: folder = Rec.NewId(); t.Folders.Add((folder, command.Name!)); break;
            case TeamOrganizationAction.FolderRename: t.Folders[t.Folders.FindIndex(f => f.Id == command.Body.Str("folder_id"))] = (command.Body.StrOr("folder_id"), command.Name!); break;
            case TeamOrganizationAction.FolderRemove: t.Folders.RemoveAll(f => f.Id == command.Body.Str("folder_id")); break;
            case TeamOrganizationAction.Invite: invitation = Rec.NewId(); break;
            case TeamOrganizationAction.TransferOffer: transfer = Rec.NewId(); break;
            case TeamOrganizationAction.Delete: _teams.Remove(t.Id); break;
        }
        var receipt = command.Confirmed(new JsonObject { ["id"] = command.Team, ["revision"] = t.Revision, ["state"] = command.ResultState,
            ["folder_id"] = folder, ["invitation_id"] = invitation, ["transfer_id"] = transfer });
        _applied[command.Id] = receipt;
        if (LoseReply) { LoseReply = false; throw new BackendException(BackendErrorKind.Offline, "The connection was lost."); }
        return Task.FromResult(receipt);
    }
}

/// <summary>Builds the real organization view over the fake service, for previews and self tests.</summary>
public sealed class TeamOrganizationRig
{
    public FakeTeamOrganizationService Service = null!;
    public MemorySecretVault Secrets = new();
    public TeamOrganizationView View = null!;
    public int Closed;

    public static TeamOrganizationRig Make(Action<FakeTeamOrganizationService>? arrange = null, Action<TeamOrganizationRig>? settle = null, string role = "owner")
    {
        var rig = new TeamOrganizationRig { Service = new FakeTeamOrganizationService(role) };
        arrange?.Invoke(rig.Service);
        TeamOrganizationServices.Override = rig.Service;
        TeamOrganizationServices.VaultOverride = new TeamCommandVault(rig.Secrets, "team-command-v1.");
        rig.View = new TeamOrganizationView(null, () => rig.Closed++);
        Until(() => !rig.View.Working);
        settle?.Invoke(rig);
        return rig;
    }

    public static void Reset() { TeamOrganizationServices.Override = null; TeamOrganizationServices.VaultOverride = null; }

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
    public void Type(string text) { var box = View.GetLogicalDescendants().OfType<TextBox>().FirstOrDefault() ?? throw new InvalidOperationException("No text box; page shows: " + string.Join(" | ", View.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text))); box.Text = text; Dispatcher.UIThread.RunJobs(); }
}

/// <summary>Preview screens for "Your teams": the gate-off message, the list, a team, a review sheet, a saved request.</summary>
public static class TeamOrganizationPreviews
{
    static Window Frame(Control content, double width, double height)
    {
        var border = new Border { Child = content };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Surface"));
        return new Window { Width = width, Height = height, Content = border, CanResize = false };
    }

    static Func<Window> Screen(Action<FakeTeamOrganizationService>? arrange = null, Action<TeamOrganizationRig>? settle = null, string role = "owner", double height = 760, double width = 640)
        => () => { var rig = TeamOrganizationRig.Make(arrange, settle, role); return Frame(rig.View, width, height); };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-org-unavailable", Screen(a => a.Unavailable = true, height: 300));
        yield return ("team-org-list", Screen(a => a.WithInvitation = true, height: 620));
        yield return ("team-org-paused", Screen(a => a.SetupPaused = true, height: 420));
        yield return ("team-org-detail", Screen(settle: r => r.ClickAndWait("Design studio"), height: 900));
        yield return ("team-org-detail-long", Screen(a => a.LongNames = true, r => r.ClickAndWait("Design studio"), height: 1100));
        yield return ("team-org-detail-narrow", Screen(a => a.LongNames = true, r => r.ClickAndWait("Design studio"), height: 1300, width: 440));
        yield return ("team-org-detail-member", Screen(settle: r => r.ClickAndWait("Design studio"), role: "member", height: 520));
        yield return ("team-org-invite", Screen(settle: r => { r.ClickAndWait("Design studio"); r.ClickAndWait("Invite to team"); r.Type("sam@example.test"); }, height: 560));
        yield return ("team-org-saved-request", Screen(a => a.LoseReply = true, r => { r.ClickAndWait("Design studio"); r.ClickAndWait("New folder"); r.Type("Research"); r.ClickAndWait("Save"); }, height: 900));
    }
}
