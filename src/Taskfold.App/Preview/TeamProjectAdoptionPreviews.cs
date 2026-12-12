using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>What the invented service reports for the chosen projects.</summary>
public sealed class TeamProjectAdoptionScenario
{
    public bool Connections { get; init; }
    public bool Recordings { get; init; }
    public bool ProviderFiles { get; init; }
    /// <summary>The service reports stored files but no enabled file preparation.</summary>
    public bool FilesUnsupported { get; init; }
}

/// <summary>A transfer service that never leaves the process: inspects, reviews and confirms from the request itself, or loses the reply on demand.</summary>
public sealed class FakeTeamProjectAdoptionService(string account, string origin, TeamProjectAdoptionScenario scenario) : ITeamProjectAdoptionService
{
    public string Account { get; } = account;
    public string Origin { get; } = origin;
    public readonly List<TeamProjectAdoptionScope> Inspections = [];
    public readonly List<TeamProjectAdoptionReview> Reviews = [];
    public readonly List<TeamProjectAdoptionCommand> Calls = [];
    public bool LoseReply, FailInspect, GateOff, TeamsFail;
    public Action<TeamProjectAdoptionCommand>? Applied;
    readonly HashSet<string> _applied = [];

    public Task<TeamOrganizationOverview> TeamsAsync(CancellationToken ct = default)
    {
        if (GateOff) throw new TeamWorkspaceUnavailable();
        if (TeamsFail) throw new BackendException(BackendErrorKind.Offline, "offline");
        return Task.FromResult(TeamProjectAdoptionRig.Overview());
    }

    public Task<TeamOrganizationDetail> TeamAsync(string team, CancellationToken ct = default) => Task.FromResult(TeamProjectAdoptionRig.Detail(team));

    public Task<TeamProjectAdoptionInspection> InspectAsync(TeamProjectAdoptionScope scope, CancellationToken ct = default)
    {
        Inspections.Add(scope);
        if (FailInspect) throw new BackendException(BackendErrorKind.Rejected, "no");
        return Task.FromResult(new TeamProjectAdoptionInspection(TeamProjectAdoptionRig.InspectJson(scope, scenario), scope));
    }

    public Task<TeamProjectAdoptionReview> ReviewAsync(TeamProjectAdoptionInspection inspection, IReadOnlyList<TeamProjectAdoptionDecision> decisions, TeamProjectConnectionPolicy? connection = null, TeamProjectRecordingPolicy? recording = null, ProjectFileConsent? files = null, CancellationToken ct = default)
    {
        inspection.ReviewBody(decisions, connection, recording, files);
        var review = new TeamProjectAdoptionReview(TeamProjectAdoptionRig.ReviewJson(inspection.Scope, scenario, decisions, connection, recording, files), inspection, decisions, connection, recording, files);
        Reviews.Add(review);
        return Task.FromResult(review);
    }

    public Task<TeamProjectAdoptionReceipt> AdoptAsync(TeamProjectAdoptionCommand command, CancellationToken ct = default)
    {
        Calls.Add(command);
        var replayed = !_applied.Add(command.Id);
        Applied?.Invoke(command);
        if (LoseReply) { LoseReply = false; throw new BackendException(BackendErrorKind.Offline, "offline"); }
        return Task.FromResult(command.Confirmed(TeamProjectAdoptionRig.ReplyJson(command, replayed)));
    }
}

/// <summary>A file preparation service that never leaves the process: two invented files, prepared one copy at a time, or held on demand.</summary>
public sealed class FakeProjectFilesService : IProjectFilePreparationService
{
    static readonly string[] Ids = ["e2a10000-0000-4000-8000-000000000a01", "e2a10000-0000-4000-8000-000000000a02"];
    static readonly string[] Labels = ["Brand guidelines.pdf", "Site map.png"];
    static readonly string[] Types = ["application/pdf", "image/png"];
    static readonly int[] Sizes = [412_000, 96_000];
    readonly string _plan = "e2a10000-0000-4000-8000-000000000a00";
    readonly string _expires = DateTimeOffset.UtcNow.AddDays(1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    readonly HashSet<string> _copied = [];
    ProjectFilePreparationRequest? _stored;
    bool _cancelled, _committed;
    public readonly List<string> Calls = [];
    /// <summary>When set, copies stop after this many files are prepared (the rest fail as if the network dropped).</summary>
    public int? FailAfter;

    /// <summary>The service applied the transfer that used these copies.</summary>
    public void Commit() => _committed = true;

    public Task<ProjectFilePreparationPage?> SendAsync(ProjectFilePreparationRequest request, ProjectFilePreparationAction action, CancellationToken ct = default)
    {
        Calls.Add(action.Name);
        if (action.Name == "resolve" && _stored is null) return Task.FromResult<ProjectFilePreparationPage?>(null);
        _stored ??= request;
        if (action.IsCopy)
        {
            if (FailAfter is { } n && _copied.Count >= n) throw new BackendException(BackendErrorKind.Offline, "offline");
            _copied.Add(action.Operation!);
        }
        if (action.Name == "cancel_request") _cancelled = true;
        var state = _cancelled ? "cancelled" : _committed ? "committed" : _copied.Count == Ids.Length ? "ready" : "preparing";

        var items = new JsonArray(_cancelled ? [] : Ids.Select((id, k) => (JsonNode?)new JsonObject { ["operation_id"] = id, ["label"] = Labels[k], ["byte_count"] = Sizes[k], ["type"] = Types[k], ["state"] = _copied.Contains(id) ? "ready" : "waiting" }).ToArray());
        var raw = new JsonObject
        {
            ["protocol"] = 1, ["plan_id"] = _plan, ["request_id"] = request.Body["request_id"]!.DeepClone(), ["scope"] = request.Scope.Body, ["state"] = state,
            ["total"] = _cancelled ? 0 : Ids.Length, ["prepared"] = _cancelled ? 0 : _copied.Count, ["expires_at"] = _expires, ["items"] = items, ["next"] = null, ["project_transferred"] = _committed,
        };
        return Task.FromResult<ProjectFilePreparationPage?>(new ProjectFilePreparationPage(raw, request));
    }
}

/// <summary>One transfer screen over fake ports with invented data, used by the previews and the self tests.</summary>
public sealed class TeamProjectAdoptionRig
{
    public const string Account = "e2a10000-0000-4000-8000-000000000001", Origin = "https://preview.invalid", Team = "e2a10000-0000-4000-8000-000000000002", Operations = "e2a10000-0000-4000-8000-000000000003";
    public const string Relaunch = "e2a10000-0000-4000-8000-000000000010", Research = "e2a10000-0000-4000-8000-000000000011", Archive = "e2a10000-0000-4000-8000-000000000012";
    public const string Ada = "e2a10000-0000-4000-8000-000000000031", Ben = "e2a10000-0000-4000-8000-000000000032", ClientWork = "e2a10000-0000-4000-8000-000000000040";
    public const string FolderClients = "e2a10000-0000-4000-8000-000000000050", FolderInternal = "e2a10000-0000-4000-8000-000000000051";

    static string ChildOf(string root) => root[..^2] + "9" + root[^1];
    static readonly Dictionary<string, string> Names = new()
    {
        [Relaunch] = "Website relaunch", [Research] = "Research notes", [Archive] = "Archive 2024",
        [ChildOf(Relaunch)] = "Launch checklist", [ChildOf(Research)] = "Interview notes", [ChildOf(Archive)] = "Old drafts",
    };

    public TeamProjectAdoptionView View = null!;
    public FakeTeamProjectAdoptionService Service = null!;
    public FakeProjectFilesService Files = null!;
    public TeamCommandVault Vault = null!;
    public MemorySecretVault Io = null!;
    public string Stamp = "stamp-1";
    public bool Dirty;
    public int Refreshes, Closed;
    public readonly List<string> Opened = [];

    static JsonObject J(string text) => Rec.ParseObject(text);
    static string Token(char c) => new(c, 64);
    static string Id(int n) => $"e2a10000-0000-4000-8000-{n:D12}";
    static string Instant(int minutes) => DateTimeOffset.UtcNow.AddMinutes(minutes).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static TeamOrganizationOverview Overview()
    {
        var teams = new JsonArray(new JsonObject { ["id"] = Team, ["name"] = "Design studio", ["role"] = "admin", ["state"] = "active", ["revision"] = 4 },
            new JsonObject { ["id"] = Operations, ["name"] = "Operations", ["role"] = "member", ["state"] = "active", ["revision"] = 2 });
        return new TeamOrganizationOverview(J(new JsonObject { ["teams"] = teams, ["enabled"] = true }.ToJsonString()), J("{\"enabled\":true,\"invitations\":[]}"), Account, Origin);
    }

    public static TeamOrganizationDetail Detail(string team)
    {
        var admin = team == Team;
        var raw = new JsonObject
        {
            ["id"] = team, ["name"] = admin ? "Design studio" : "Operations", ["role"] = admin ? "admin" : "member", ["state"] = "active", ["revision"] = admin ? 4 : 2,
            ["folders"] = new JsonArray(new JsonObject { ["id"] = FolderClients, ["name"] = "Client work", ["position"] = 1 }, new JsonObject { ["id"] = FolderInternal, ["name"] = "Internal", ["position"] = 2 }),
        };
        if (admin)
        {
            raw["members"] = new JsonArray(new JsonObject { ["user_id"] = Account, ["role"] = "admin" }, new JsonObject { ["user_id"] = "ffffffff-0000-4000-8000-ffffffffffff", ["role"] = "owner" });
            raw["invitations"] = new JsonArray();
        }
        return new TeamOrganizationDetail(J(raw.ToJsonString()), team, Account, Origin);
    }

    static List<(string Id, string Project, string? User, string? Email, string Status, bool Eligible)> Collaborators(TeamProjectAdoptionScope scope)
    {
        var list = new List<(string, string, string?, string?, string, bool)>();
        var n = 100;
        foreach (var root in scope.Roots)
        {
            list.Add((Id(n++), root, Ada, "ada@example.test", "accepted", true));
            if (root == Relaunch)
            {
                list.Add((Id(n++), root, Ben, "ben@example.test", "accepted", false));
                list.Add((Id(n++), root, null, "cleo@example.test", "pending", false));
            }
        }
        return list;
    }

    public static JsonObject InspectJson(TeamProjectAdoptionScope scope, TeamProjectAdoptionScenario s)
    {
        var projects = new JsonArray();
        foreach (var root in scope.Roots)
        {
            var archived = root == Archive;
            projects.Add(new JsonObject { ["id"] = root, ["root_id"] = root, ["parent_id"] = scope.Parent, ["depth"] = 1, ["name"] = Names[root], ["is_archived"] = archived, ["source_ancestor_archived"] = false });
            projects.Add(new JsonObject { ["id"] = ChildOf(root), ["root_id"] = root, ["parent_id"] = root, ["depth"] = 2, ["name"] = Names[ChildOf(root)], ["is_archived"] = archived, ["source_ancestor_archived"] = archived });
        }
        var collaborators = new JsonArray(Collaborators(scope).Select(c => (JsonNode?)new JsonObject { ["id"] = c.Id, ["project_id"] = c.Project, ["user_id"] = c.User, ["email"] = c.Email, ["status"] = c.Status, ["eligible"] = c.Eligible }).ToArray());
        var commit = !(s.Connections || s.ProviderFiles);
        var contents = new JsonObject
        {
            ["counts"] = new JsonObject
            {
                ["tasks"] = 7 * projects.Count, ["projects"] = projects.Count, ["sections"] = 0, ["task_activity"] = 18, ["task_comments"] = 3, ["task_mentions"] = 0,
                ["project_collaborators"] = collaborators.Count, ["task_assignment_provenance"] = 2,
            },
            ["content_bytes"] = 12_400, ["attachments"] = 3, ["inline_files"] = 1, ["external_files"] = 0, ["provider_files"] = s.ProviderFiles ? 2 : 0,
            ["email_routes"] = s.Connections ? 1 : 0, ["webhooks"] = s.Connections ? 3 : 0, ["project_webhooks"] = s.Connections ? 2 : 0, ["pending_project_webhooks"] = s.Connections ? 1 : 0,
            ["global_webhooks"] = s.Connections ? 1 : 0, ["queued_webhook_events"] = s.Connections ? 2 : 0, ["inflight_webhook_events"] = 0,
        };
        if (s.ProviderFiles) { contents["file_custody"] = new JsonObject { ["protocol"] = 1, ["stored"] = 2, ["legacy"] = 0, ["unavailable"] = 0 }; }
        if (s.Recordings)
        {
            contents["recording_custody"] = new JsonObject { ["protocol"] = 1, ["published"] = 2, ["pending"] = 0, ["retained"] = 0, ["unavailable"] = 0 };
            contents["recording_transfer"] = new JsonObject { ["protocol"] = 1, ["supported"] = true };
        }
        var raw = new JsonObject
        {
            ["project_adoption_protocol"] = 1, ["account"] = scope.Account, ["inspection_token"] = Token('a'), ["team_name"] = scope.Team == Operations ? "Operations" : "Design studio", ["team_member_count"] = 4,
            ["creates_memberships"] = false, ["sends_invitations"] = false, ["automatic_undo"] = false, ["commit_supported"] = commit, ["destination_archived"] = false,
            ["connection_pause_protocol"] = 1, ["connection_pause_supported"] = true,
            ["projects"] = projects, ["collaborators"] = collaborators, ["contents"] = contents,
        };
        if (s.ProviderFiles && !s.FilesUnsupported) raw["file_preparation"] = new JsonObject { ["protocol"] = 1, ["enabled"] = true };
        foreach (var (k, v) in scope.Body) raw[k] = v?.DeepClone();
        return raw;
    }

    public static JsonObject ReviewJson(TeamProjectAdoptionScope scope, TeamProjectAdoptionScenario s, IReadOnlyList<TeamProjectAdoptionDecision> decisions, TeamProjectConnectionPolicy? connection, TeamProjectRecordingPolicy? recording, ProjectFileConsent? files = null)
    {
        var raw = InspectJson(scope, s);
        raw["review_token"] = Token('b'); raw["expires_at"] = Instant(14);
        raw["requires_provider_custody"] = s.ProviderFiles && files is null; raw["requires_integration_pause"] = connection is null && s.Connections;
        raw["assignments_cleared"] = 2; raw["invitations_closed"] = Collaborators(scope).Count;
        raw["decisions"] = new JsonArray(decisions.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d =>
        {
            var o = d.Body;
            o["effective_role"] = d.Choice == TeamProjectAdoptionChoice.Retire ? (scope.Visibility == TeamProjectAdoptionVisibility.Team ? "editor" : null) : d.Choice.Wire();
            return (JsonNode?)o;
        }).ToArray());
        raw["connection_policy"] = connection is null ? null : "pause";
        raw["connection_effects"] = connection is null ? null : new JsonObject { ["email_routes_paused"] = 1, ["project_webhooks_paused"] = 1, ["pending_webhooks_cancelled"] = 1, ["global_webhooks_excluded"] = 1, ["queued_updates_discarded"] = 2 };
        raw["recording_policy"] = recording?.Wire();
        raw["recording_count"] = recording is null ? null : 2;
        if (files is not null) { raw["file_policy"] = files.Policy; var transfer = files.Receipt; transfer["inventory_token"] = Token('c'); raw["file_transfer"] = transfer; }
        return raw;
    }

    public static JsonObject ReplyJson(TeamProjectAdoptionCommand c, bool replayed)
    {
        var o = new JsonObject
        {
            ["project_adoption_protocol"] = 1, ["account"] = c.Account, ["request_id"] = c.Id, ["applied"] = true, ["automatic_undo"] = false, ["replayed"] = replayed,
            ["project_ids"] = Rec.ArrayOf(c.Projects), ["assignments_cleared"] = c.AssignmentsCleared, ["invitations_closed"] = c.InvitationsClosed,
            ["connection_policy"] = c.Body["connection_policy"]?.DeepClone(), ["connection_effects"] = c.ConnectionEffects?.Body, ["recording_policy"] = c.Body["recording_policy"]?.DeepClone(),
            ["recording_count"] = c.RecordingCount, ["unfinished_recording_count"] = c.UnfinishedRecordingCount, ["retained_recording_count"] = c.RetainedRecordingCount, ["file_transfer"] = c.FileConsent?.Receipt,
        };
        foreach (var (k, v) in c.Scope.Body) o[k] = v?.DeepClone();
        return o;
    }

    /// <summary>Builds the screen. <paramref name="arrange"/> runs before it opens; <paramref name="settle"/> after it has loaded (clicks, a lost reply).</summary>
    public static TeamProjectAdoptionRig Make(TeamProjectAdoptionScenario? scenario = null, string? preselect = Relaunch, bool gate = true, Action<TeamProjectAdoptionRig>? arrange = null, Action<TeamProjectAdoptionRig>? settle = null)
    {
        var rig = new TeamProjectAdoptionRig { Io = new MemorySecretVault() };
        rig.Service = new FakeTeamProjectAdoptionService(Account, Origin, scenario ?? new TeamProjectAdoptionScenario());
        rig.Vault = new TeamCommandVault(rig.Io, TeamProjectAdoptionCommand.StoragePrefix, TeamProjectAdoptionCommand.MaximumStoredBytes);
        rig.Files = new FakeProjectFilesService(); rig.Service.Applied = c => { if (c.FileConsent is not null) rig.Files.Commit(); };
        arrange?.Invoke(rig);
        var context = new TeamProjectAdoptionContext
        {
            Account = Account, Origin = Origin,
            PersonalProjects = () => [new(Relaunch, Names[Relaunch], false), new(Research, Names[Research], false), new(Archive, Names[Archive], true)],
            ParentProjects = team => team == Team ? [new(ClientWork, "Client work")] : [],
            AuthorStamp = (_, _) => rig.Dirty ? null : rig.Stamp,
            RefreshAfter = _ => { rig.Refreshes++; return Task.FromResult(true); },
        };
        TeamProjectAdoptionServices.Override = rig.Service; TeamProjectAdoptionServices.VaultOverride = rig.Vault;
        TeamProjectAdoptionServices.FilesOverride = rig.Files; TeamProjectAdoptionServices.FilesVaultOverride = new TeamCommandVault(rig.Io, ProjectFilePreparationRequest.StoragePrefix, ProjectFilePreparationRequest.MaximumStoredBytes);
        TeamProjectAdoptionServices.ContextOverride = () => gate ? context : null;
        rig.View = new TeamProjectAdoptionView(preselect, () => rig.Closed++, id => rig.Opened.Add(id), gate ? context : null);
        Until(() => !rig.View.Working);
        settle?.Invoke(rig);
        return rig;
    }

    public static void Reset() { TeamProjectAdoptionServices.FilesOverride = null; TeamProjectAdoptionServices.FilesVaultOverride = null; TeamProjectAdoptionServices.Override = null; TeamProjectAdoptionServices.VaultOverride = null; TeamProjectAdoptionServices.ContextOverride = null; }

    public static string KeyFor(string account, string origin) => TeamProjectAdoptionCommand.StoragePrefix + account + "." + CloudText.Sha256Hex(origin);

    public static Button? Btn(Control root, string text) => TeamTaskMoveRig.Btn(root, text);
    public static bool Shows(Control root, string text) => TeamTaskMoveRig.Shows(root, text);
    public static void Click(Control root, string text) => TeamTaskMoveRig.Click(root, text);
    public static bool Until(Func<bool> condition, int ms = 4000) => TeamTaskMoveRig.Until(condition, ms);

    /// <summary>Clicks a button and waits for the work it starts.</summary>
    public void ClickAndWait(string text) { Click(View, text); Until(() => !View.Working); }

    /// <summary>Gives every collaborator a decision (the first real option), then every switch its consent.</summary>
    public void ChooseAll(bool consents = true)
    {
        for (var guard = 0; guard < 20; guard++)
        {
            var box = View.GetLogicalDescendants().OfType<ComboBox>().FirstOrDefault(c => c.SelectedIndex == 0 && c.ItemsSource is IEnumerable<string> items && items.FirstOrDefault() == "Choose access…");
            if (box is null) break;
            box.SelectedIndex = 1; Dispatcher.UIThread.RunJobs();
        }
        if (!consents) return;
        for (var guard = 0; guard < 20; guard++)
        {
            var toggle = View.GetLogicalDescendants().OfType<ToggleSwitch>().FirstOrDefault(t => t.IsChecked != true);
            if (toggle is null) break;
            toggle.IsChecked = true; Dispatcher.UIThread.RunJobs();
        }
    }
}

/// <summary>Preview screens of the project transfer (registered by the coordinator).</summary>
public static class TeamProjectAdoptionPreviews
{
    static readonly TeamProjectAdoptionScenario Full = new() { Connections = true, Recordings = true };
    static readonly TeamProjectAdoptionScenario Files = new() { ProviderFiles = true };

    static Func<Window> Screen(Func<TeamProjectAdoptionRig> make, double height = 720)
        => () => { var rig = make(); TeamProjectAdoptionRig.Reset(); return TeamTaskMovePreviews.Frame(rig.View, 620, height); };

    static TeamProjectAdoptionRig ToReview(TeamProjectAdoptionScenario scenario, bool review)
    {
        var rig = TeamProjectAdoptionRig.Make(scenario);
        rig.ClickAndWait("Review contents and access"); rig.ChooseAll();
        if (review) rig.ClickAndWait("Review the transfer");
        return rig;
    }

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-transfer-choose", Screen(() => TeamProjectAdoptionRig.Make(), 860));
        yield return ("team-transfer-decisions", Screen(() => { var r = TeamProjectAdoptionRig.Make(Full); r.ClickAndWait("Review contents and access"); return r; }, 1500));
        yield return ("team-transfer-review", Screen(() => ToReview(Full, true), 1700));
        yield return ("team-transfer-files", Screen(() => { var r = TeamProjectAdoptionRig.Make(Files); r.ClickAndWait("Review contents and access"); r.ChooseAll(); return r; }, 1100));
        yield return ("team-transfer-files-ready", Screen(() => { var r = TeamProjectAdoptionRig.Make(Files); r.ClickAndWait("Review contents and access"); r.ClickAndWait("Prepare private file copies"); r.ChooseAll(); return r; }, 1700));
        yield return ("team-transfer-files-review", Screen(() => { var r = TeamProjectAdoptionRig.Make(Files); r.ClickAndWait("Review contents and access"); r.ClickAndWait("Prepare private file copies"); r.ChooseAll(); r.ClickAndWait("Review the transfer"); return r; }, 1700));
        yield return ("team-transfer-files-stopped", Screen(() =>
        {
            var r = TeamProjectAdoptionRig.Make(Files); r.ClickAndWait("Review contents and access"); r.Files.FailAfter = 1; r.ClickAndWait("Prepare private file copies"); r.ChooseAll(); return r;
        }, 1700));
        yield return ("team-transfer-files-unavailable", Screen(() => { var r = TeamProjectAdoptionRig.Make(new TeamProjectAdoptionScenario { ProviderFiles = true, FilesUnsupported = true }); r.ClickAndWait("Review contents and access"); r.ChooseAll(); return r; }, 1100));
        yield return ("team-transfer-files-done", Screen(() =>
        {
            var r = TeamProjectAdoptionRig.Make(Files); r.ClickAndWait("Review contents and access"); r.ClickAndWait("Prepare private file copies"); r.ChooseAll(); r.ClickAndWait("Review the transfer"); r.ClickAndWait("Transfer to team");
            return r;
        }, 460));
        yield return ("team-transfer-saved", Screen(() =>
        {
            var r = TeamProjectAdoptionRig.Make(Full);
            r.ClickAndWait("Review contents and access"); r.ChooseAll(); r.ClickAndWait("Review the transfer");
            r.Service.LoseReply = true; r.ClickAndWait("Transfer to team");
            return r;
        }, 1000));
        yield return ("team-transfer-done", Screen(() =>
        {
            var r = TeamProjectAdoptionRig.Make(Full);
            r.ClickAndWait("Review contents and access"); r.ChooseAll(); r.ClickAndWait("Review the transfer"); r.ClickAndWait("Transfer to team");
            return r;
        }, 460));
        yield return ("team-transfer-unreadable", Screen(() => TeamProjectAdoptionRig.Make(arrange: r => r.Io.Set(TeamProjectAdoptionRig.KeyFor(TeamProjectAdoptionRig.Account, TeamProjectAdoptionRig.Origin), "broken private recovery")), 360));
        yield return ("team-transfer-unavailable", Screen(() => TeamProjectAdoptionRig.Make(gate: false), 300));
        yield return ("team-transfer-gate-off", () =>
        {
            var saved = TeamFeatureFlags.Current; TeamFeatureFlags.Current = new TeamFeatureFlags { TeamsEnabled = false };
            try { var rig = TeamProjectAdoptionRig.Make(); TeamProjectAdoptionRig.Reset(); return TeamTaskMovePreviews.Frame(rig.View, 620, 260); }
            finally { TeamFeatureFlags.Current = saved; }
        });
    }
}
