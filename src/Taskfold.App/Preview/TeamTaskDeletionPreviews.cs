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

/// <summary>A batch service that never leaves the process: records what it was asked to send, or fails on demand.</summary>
public sealed class FakeTeamBatchService : ITeamTaskBatchService
{
    public readonly List<TeamTaskBatch> Sent = [];
    public BackendException? Fail;

    public Task<IReadOnlyList<TeamCompletionReceipt>> SendAsync(TeamTaskBatch batch, CancellationToken ct = default)
    {
        Sent.Add(batch);
        if (Fail is { } e) return Task.FromException<IReadOnlyList<TeamCompletionReceipt>>(e);
        return Task.FromResult<IReadOnlyList<TeamCompletionReceipt>>([]);
    }

    public Task<TeamTaskBatch.ReviewResult> ReviewAsync(TeamTaskBatch batch, CancellationToken ct = default) => throw new BackendException(BackendErrorKind.Rejected, TeamTaskBatch.ReviewInvalidMessage);
    public Task<TeamTaskBatch.ReviewResult> CancelAsync(TeamTaskBatch batch, CancellationToken ct = default) => throw new BackendException(BackendErrorKind.Rejected, TeamTaskBatch.ReviewInvalidMessage);
}

/// <summary>One deletion review over fake ports with invented tasks, used by the previews and the self test.</summary>
public sealed class TeamTaskDeletionRig
{
    public const string Account = "d1a10000-0000-4000-8000-000000000001", Origin = "https://preview.invalid", Team = "d1a10000-0000-4000-8000-000000000002", Project = "d1a10000-0000-4000-8000-000000000003";
    public static readonly string[] Titles = ["Book the workshop room", "Send the agenda", "Order lunch for the team", "Confirm the speaker"];

    public TeamTaskDeletionReviewView View = null!;
    public FakeTeamBatchService Service = new();
    public Dictionary<string, JsonObject> Rows = [];
    public List<TeamTaskBatch> Deleted = [];
    public int Closed;
    public bool Allowed = true;

    static JsonObject Row(int n) => new()
    {
        ["id"] = $"d1a10000-0000-4000-8000-0000000001{n:00}", ["title"] = Titles[n % Titles.Length], ["user_id"] = Account, ["task_generation"] = $"d1a10000-0000-4000-8000-0000000002{n:00}",
        ["project_id"] = Project, ["completed"] = false, ["description"] = "", ["priority"] = 4,
    };

    public static TeamTaskDeletionRig Make(int count = 3, Action<TeamTaskDeletionRig>? arrange = null)
    {
        var rig = new TeamTaskDeletionRig();
        var scope = new TeamTaskEditScope(Account, Origin, Team, Project);
        var rows = Enumerable.Range(0, count).Select(Row).ToList();
        rig.Rows = rows.ToDictionary(r => r.Id(), r => r);
        arrange?.Invoke(rig);
        var members = rows.Select(r => new TeamBatchMember(r.Clone(), scope)).ToList();
        var selection = new TeamTaskDeletionSelection(members);
        TeamCompletionServices.BatchOverride = rig.Service;
        rig.View = new TeamTaskDeletionReviewView(new TeamTaskDeletionContext
        {
            Selection = selection, Current = () => rig.Rows, Permits = _ => rig.Allowed,
            Deleted = b => { rig.Deleted.Add(b); foreach (var m in b.Items) rig.Rows.Remove(m.RecordId); return Task.CompletedTask; },
        }, () => rig.Closed++);
        return rig;
    }

    public static void Reset() => TeamCompletionServices.BatchOverride = null;

    public static Button? Btn(Control root, string text) => root.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == text || (b.Content is StackPanel p && p.Children.OfType<TextBlock>().Any(t => t.Text == text)));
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
}

/// <summary>Preview screens of the shared task deletion review (registered by the coordinator).</summary>
public static class TeamTaskDeletionPreviews
{
    static Window Frame(Control content, double width, double height)
    {
        var border = new Border { Child = content };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Ground"));
        var w = new Window { Width = width, Height = height, Content = border, CanResize = false };
        w.Show();
        for (var i = 0; i < 12; i++) { Thread.Sleep(15); Dispatcher.UIThread.RunJobs(); Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        return w;
    }

    static Func<Window> Screen(int count, Action<TeamTaskDeletionRig>? arrange = null, Action<TeamTaskDeletionRig>? settle = null, double height = 460)
        => () => { var rig = TeamTaskDeletionRig.Make(count, arrange); settle?.Invoke(rig); TeamTaskDeletionRig.Reset(); return Frame(rig.View, 520, height); };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-delete-review", Screen(3));
        yield return ("team-delete-many", Screen(12, height: 560));
        yield return ("team-delete-paused", Screen(3, arrange: r => r.Allowed = false, height: 300));
    }
}
