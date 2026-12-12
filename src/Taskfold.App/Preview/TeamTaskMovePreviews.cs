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

/// <summary>A move service that never leaves the process: reviews and confirms from the request itself, or loses the reply on demand.</summary>
public sealed class FakeTeamMoveService(string account, string origin) : ITeamTaskMoveService
{
    public string Account { get; } = account;
    public string Origin { get; } = origin;
    public readonly List<TeamTaskMoveCommand> Calls = [];
    public readonly List<TeamTaskMoveScope> Reviews = [];
    public bool LoseReply, FailReview;

    public Task<TeamTaskMoveReview> ReviewAsync(TeamTaskMoveScope scope, CancellationToken ct = default)
    {
        Reviews.Add(scope);
        if (FailReview) throw new BackendException(BackendErrorKind.Rejected, "no");
        return Task.FromResult(new TeamTaskMoveReview(TeamTaskMoveRig.ReviewJson(scope), scope));
    }

    public Task<TeamTaskMoveReceipt> MoveAsync(TeamTaskMoveCommand command, CancellationToken ct = default)
    {
        Calls.Add(command);
        if (LoseReply) { LoseReply = false; throw new BackendException(BackendErrorKind.Offline, "offline"); }
        return Task.FromResult(command.Confirmed(TeamTaskMoveRig.ReplyJson(command)));
    }
}

/// <summary>One move screen over fake ports with invented data, used by the previews and the self tests.</summary>
public sealed class TeamTaskMoveRig
{
    public const string Account = "e1a10000-0000-4000-8000-000000000001", Origin = "https://preview.invalid", Team = "e1a10000-0000-4000-8000-000000000002";
    public const string Source = "e1a10000-0000-4000-8000-000000000010", Design = "e1a10000-0000-4000-8000-000000000011", Launch = "e1a10000-0000-4000-8000-000000000012", Archived = "e1a10000-0000-4000-8000-000000000013";
    public const string TaskId = "e1a10000-0000-4000-8000-000000000020", Generation = "e1a10000-0000-4000-8000-000000000021", Creator = "e1a10000-0000-4000-8000-000000000099";
    public static readonly Dictionary<string, string> Names = new() { [Source] = "Website relaunch", [Design] = "Design sprint", [Launch] = "Launch checklist", [Archived] = "Old campaigns" };

    public TeamTaskMoveView View = null!;
    public FakeTeamMoveService Service = null!;
    public TeamTaskMoveVault Vault = null!;
    public JsonObject Task = null!;
    public int Pending, Refreshes, Closed;

    static string Stamp(int minutes = 20) => Wire.Instant(DateTimeOffset.UtcNow.AddMinutes(minutes));

    public static JsonObject TaskRow(string project = Source) => new()
    {
        ["id"] = TaskId, ["title"] = "Plan the launch workshop", ["user_id"] = Creator, ["task_generation"] = Generation, ["project_id"] = project, ["description"] = "Agenda and invitations",
    };

    public static JsonObject ReviewJson(TeamTaskMoveScope s)
    {
        var task = TaskRow(s.Source);
        var o = new JsonObject
        {
            ["move_review_protocol"] = 1, ["account"] = s.Account, ["related_request"] = s.Undoes, ["review_token"] = new string('a', 64), ["expires_at"] = Stamp(),
            ["task"] = task, ["destination_visibility"] = "team", ["source_name"] = Names[s.Source], ["destination_name"] = Names[s.Destination],
            ["cleared_assignments"] = s.Undoes is null ? 2 : 0, ["restored_assignments"] = s.Undoes is null ? 0 : 2, ["discussion_count"] = 3, ["child_row_count"] = 2,
            ["file_custody_policy"] = "task_bound_v1", ["file_custody_count"] = 2, ["audio_custody_policy"] = "published_same_generation_v1", ["audio_custody_count"] = 1,
            ["subtask_undo_policy"] = "kept_private", ["subtask_undo_count"] = 1,
        };
        foreach (var (k, v) in s.Echo) o[k] = v!.DeepClone();
        return o;
    }

    public static JsonObject ReplyJson(TeamTaskMoveCommand c)
    {
        var o = new JsonObject
        {
            ["protocol"] = 1, ["account"] = c.Account, ["request_id"] = c.Id, ["operation"] = c.Operation, ["replayed"] = false,
            ["related_request"] = c.Scope.Undoes, ["task"] = TaskRow(c.Scope.Destination),
        };
        foreach (var (k, v) in c.Scope.Echo) o[k] = v!.DeepClone();
        return o;
    }

    static WorkspaceBoundary Boundary(bool destinations)
    {
        var rows = new List<(string Id, string Role, bool Archived, bool Send)> { (Source, "editor", false, true) };
        if (destinations) rows.AddRange([(Design, "editor", false, true), (Launch, "manager", false, true), (Archived, "editor", true, false)]);
        var raw = new JsonObject
        {
            ["workspace_boundary_protocol"] = 1, ["account"] = Account, ["native_team_reads_enabled"] = true, ["setup_paused"] = false, ["token"] = new string('b', 64),
            ["teams"] = new JsonArray(new JsonObject { ["id"] = Team, ["state"] = "active", ["revision"] = 1, ["access_revision"] = 1 }),
            ["projects"] = new JsonArray(rows.OrderBy(r => r.Id, StringComparer.Ordinal).Select(r => (JsonNode?)new JsonObject { ["id"] = r.Id, ["team_id"] = Team, ["role"] = r.Role, ["archived"] = r.Archived, ["can_send_tasks"] = r.Send }).ToArray()),
        };
        return WorkspaceBoundary.Parse(raw, Account);
    }

    /// <summary>Builds the screen. <paramref name="settle"/> runs after it has loaded (clicks, a lost reply).</summary>
    public static TeamTaskMoveRig Make(bool destinations = true, bool gate = true, Action<TeamTaskMoveRig>? arrange = null, Action<TeamTaskMoveRig>? settle = null, bool recent = false)
    {
        var rig = new TeamTaskMoveRig { Service = new FakeTeamMoveService(Account, Origin), Vault = new TeamTaskMoveVault(new MemorySecretVault()), Task = TaskRow() };
        arrange?.Invoke(rig);
        var access = new TeamWorkspaceAccess(Boundary(destinations), Origin);
        var context = new TeamTaskMoveContext
        {
            Account = Account, Origin = Origin, Task = () => rig.Task, Access = () => access, PendingWrites = () => rig.Pending, ProjectName = id => Names.GetValueOrDefault(id, "Shared project"),
            TaskTitle = (id, _) => id == TaskId ? rig.Task.Str("title") : null, RefreshAfterMove = _ => { rig.Refreshes++; return Task_(true); },
        };
        TeamTaskMoveServices.Override = rig.Service; TeamTaskMoveServices.VaultOverride = rig.Vault;
        TeamTaskMoveServices.ContextOverride = _ => gate ? context : null;
        rig.View = new TeamTaskMoveView(recent ? "" : TaskId, () => rig.Closed++, gate ? context : null, recent);
        Until(() => !rig.View.Working);
        settle?.Invoke(rig);
        return rig;
    }

    static Task<bool> Task_(bool value) => System.Threading.Tasks.Task.FromResult(value);

    public static void Reset() { TeamTaskMoveServices.Override = null; TeamTaskMoveServices.VaultOverride = null; TeamTaskMoveServices.ContextOverride = null; }

    public static Button? Btn(Control root, string text) => root.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == text || (b.Content is StackPanel p && p.Children.OfType<TextBlock>().Any(t => t.Text == text))
        || (b.Content is Grid g && g.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == text)));
    public static bool Shows(Control root, string text) => root.GetLogicalDescendants().OfType<TextBlock>().Any(t => (t.Text ?? "").Contains(text));
    public static void Click(Control root, string text) { Btn(root, text)?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs(); }

    public static bool Until(Func<bool> condition, int ms = 4000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        Dispatcher.UIThread.RunJobs();
        while (!condition()) { if (DateTime.UtcNow > end) return false; Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Dispatcher.UIThread.RunJobs();
        return true;
    }

    /// <summary>Clicks a button and waits for the work it starts.</summary>
    public void ClickAndWait(string text) { Click(View, text); Until(() => !View.Working); }
}

/// <summary>Preview screens of the shared task move, assignee and labels screens (registered by the coordinator).</summary>
public static class TeamTaskMovePreviews
{
    static void Pump(Window window)
    {
        window.Show();
        for (var i = 0; i < 12; i++) { Thread.Sleep(15); Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
    }

    internal static Window Frame(Control content, double width = 540, double height = 640)
    {
        var border = new Border { Child = content };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Ground"));
        var w = new Window { Width = width, Height = height, Content = border, CanResize = false };
        Pump(w);
        return w;
    }

    static Func<Window> Move(bool destinations = true, bool gate = true, Action<TeamTaskMoveRig>? arrange = null, Action<TeamTaskMoveRig>? settle = null, double height = 640)
        => () => { var rig = TeamTaskMoveRig.Make(destinations, gate, arrange, settle); TeamTaskMoveRig.Reset(); return Frame(rig.View, 540, height); };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-move-destinations", Move(height: 560));
        yield return ("team-move-review", Move(settle: r => r.ClickAndWait("Design sprint"), height: 900));
        yield return ("team-move-saved", Move(settle: r => { r.Service.LoseReply = true; r.ClickAndWait("Design sprint"); r.ClickAndWait("Move task"); }, height: 460));
        yield return ("team-move-done", Move(settle: r => { r.ClickAndWait("Design sprint"); r.ClickAndWait("Move task"); }, height: 460));
        yield return ("team-move-none", Move(destinations: false, height: 400));
        yield return ("team-move-unavailable", Move(gate: false, height: 300));
        foreach (var s in TeamTaskPickerPreviews.Screens()) yield return s;
    }
}
