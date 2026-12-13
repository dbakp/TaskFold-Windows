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

/// <summary>A review host that never leaves the process: it records what the sheet asked and answers on demand.</summary>
public sealed class FakeTeamCompletionReviewHost : ITeamCompletionReviewHost
{
    public TeamCompletionReviewPresentation? Presentation;
    public bool Continuable = true, Cancellable = true, Fails;
    public readonly List<string> Calls = [];
    public string? Failure;

    public TeamCompletionReviewPresentation? Current => Presentation;
    public event Action? Changed;
    public bool IsCurrent(TeamCompletionReviewPresentation review) => Presentation is { } p && p.RequestId == review.RequestId;
    public bool CanContinue(TeamCompletionReviewPresentation review) => Continuable;
    public bool CanUseSynced(TeamCompletionReviewPresentation review) => Cancellable;
    Task<bool> Do(string name) { Calls.Add(name); if (Fails) { Failure = "The service could not be reached."; return Task.FromResult(false); } return Task.FromResult(true); }
    public Task<bool> ContinueAsync(TeamCompletionReviewPresentation review) => Do("continue");
    public Task<bool> RebaseAsync(TeamCompletionReviewPresentation review) => Do("rebase");
    public Task<bool> UseSyncedAsync(TeamCompletionReviewPresentation review) => Do("use-synced");
    public Task<bool> CheckAgainAsync(TeamCompletionReviewPresentation review) => Do("check-again");
    public Task<bool> KeepDraftAsync(TeamCompletionReviewPresentation review) => Do("keep-draft");
    public string? TakeFailure(string fallback) { var f = Failure; Failure = null; return f ?? fallback; }
    public void Raise() => Changed?.Invoke();
}

/// <summary>A conflict host with no engine behind it, for previews.</summary>
public sealed class FakeTeamBatchConflictHost(TeamBatchConflict conflict) : ITeamBatchConflictHost
{
    public TeamBatchConflict? Current => conflict;
    public event Action? Changed { add { } remove { } }
    public Task<bool> RetryAsync() => Task.FromResult(true);
    public Task<bool> KeepSyncedAsync(bool saveDraft) => Task.FromResult(true);
    public string? TakeFailure(string fallback) => fallback;
}

/// <summary>A draft service that answers copy requests from the draft itself, so the sheet can be exercised without the hosted backend.</summary>
public sealed class FakeTeamDraftService : ITeamCompletionDraftService
{
    public readonly List<string> Calls = [];
    public BackendException? Fail;
    public bool Recorded;

    public Task<TeamCompletionDraft.CopyReview> CopyAsync(TeamCompletionDraft draft, TeamCompletionDraft.CopyCommand command, bool commit, bool cancel = false, CancellationToken ct = default)
    {
        Calls.Add(cancel ? "cancel" : commit ? "commit" : "preview");
        if (Fail is { } e) return Task.FromException<TeamCompletionDraft.CopyReview>(e);
        if (commit) Recorded = true;
        var scope = draft.Scope;
        var reply = new JsonObject
        {
            ["draft_copy_protocol"] = 1, ["account"] = scope.Account, ["team_id"] = scope.Team, ["project_id"] = scope.Project, ["original_request_id"] = draft.Original.RequestId,
            ["request_id"] = command.RequestId, ["task_id"] = command.TaskId, ["task_generation"] = command.Generation, ["copy_assignments"] = command.Assignments, ["copy_reminders"] = command.Reminders,
            ["recorded"] = Recorded && !cancel, ["replayed"] = false, ["cancelled"] = cancel && !Recorded, ["unavailable"] = cancel && !Recorded,
        };
        if (cancel && !Recorded) reply["task"] = null;
        else
        {
            var task = draft.Record.Clone();
            task["id"] = command.TaskId; task["task_generation"] = command.Generation; task["user_id"] = scope.Account; task["completion_version"] = 0;
            task["recurrence_parent_id"] = null; task["notification_sent_at"] = null; task["comments"] = new JsonArray();
            var metadata = Row.ObjectOf(draft.Record["source_metadata"]); metadata.Remove("taskfold_recurrence_v1");
            metadata["taskfold_draft_copy_v1"] = new JsonObject
            {
                ["original_request"] = draft.Original.RequestId, ["provisional_id"] = draft.Record.Id(), ["provisional_generation"] = draft.Record["task_generation"]?.DeepClone(), ["request_id"] = command.RequestId,
            };
            task["source_metadata"] = metadata;
            if (!command.Assignments) task["assigned_to"] = null;
            if (!command.Reminders) { task["reminder_specs"] = new JsonArray(ReminderSpec.Relative(0, ReminderSpec.PlannedId, false).Raw.Clone()); task["reminders"] = null; }
            reply["task"] = task;
        }
        try { return Task.FromResult(new TeamCompletionDraft.CopyReview(reply, draft, command)); }
        catch (Exception ex) { return Task.FromException<TeamCompletionDraft.CopyReview>(ex); }
    }

    public Task<TeamCompletionDraft.Retirement> RetireAsync(TeamCompletion command, CancellationToken ct = default) => throw new BackendException(BackendErrorKind.Rejected, TeamCompletionDraft.InvalidMessage);
}

/// <summary>Invented tasks, commands and service answers for the completion review, planning review and saved drafts (fake data only).</summary>
public static class TeamReviewData
{
    public const string Account = "c0de0000-0000-4000-8000-000000000001", Origin = "https://preview.invalid", Team = "c0de0000-0000-4000-8000-000000000002", Project = "c0de0000-0000-4000-8000-000000000003";
    public static readonly TeamTaskEditScope Scope = new(Account, Origin, Team, Project);

    static string Id(int n) => $"c0de0000-0000-4000-8000-0000000{n:00000}";

    public static JsonObject Task(int n, string title, bool recurring = false, bool completed = false) => new()
    {
        ["id"] = Id(100 + n), ["title"] = title, ["labels"] = new JsonArray(), ["user_id"] = Account, ["comments"] = new JsonArray(), ["due_date"] = "2026-12-14", ["due_time"] = "09:00:00",
        ["priority"] = 2, ["completed"] = completed, ["reminders"] = new JsonArray(), ["time_zone"] = "Europe/Copenhagen", ["created_at"] = "2026-12-01T00:00:00+00:00", ["project_id"] = Project,
        ["section_id"] = null, ["assigned_to"] = null, ["attachments"] = new JsonArray(), ["description"] = "Shared instructions for the whole team", ["completed_at"] = completed ? "2026-12-12T12:00:00+00:00" : null,
        ["is_recurring"] = recurring, ["scheduled_at"] = "2026-12-14T08:00:00+00:00", ["deadline_date"] = null, ["reminder_specs"] = new JsonArray(), ["source_metadata"] = new JsonObject(),
        ["task_generation"] = Id(200 + n), ["duration_minutes"] = null, ["completion_version"] = completed ? 1 : 0,
        ["recurrence_pattern"] = recurring ? new JsonObject { ["type"] = "daily", ["count"] = 3, ["interval"] = 1 } : null, ["recurrence_end_date"] = null, ["notification_sent_at"] = null, ["recurrence_parent_id"] = null,
    };

    public static TeamCompletion Complete(JsonObject source, string? id = null)
        => TeamCompletion.Complete(source, [source], Scope, DateTimeOffset.Parse("2026-12-12T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture), "Europe/Copenhagen", id ?? Rec.NewId());

    static JsonObject Completed(JsonObject row)
    {
        var done = row.Clone(); done["completed"] = true; done["completed_at"] = "2026-12-12T12:00:00+00:00"; done["completion_version"] = 1;
        return done;
    }

    /// <summary>The service's review of one command: unrecorded, cancelled, or recorded (its own next occurrence differs from the saved one).</summary>
    public static JsonObject Reply(TeamCompletion command, string state, string role = "editor", bool serverNextDiffers = true)
    {
        var body = command.Body();
        var reply = new JsonObject { ["review_protocol"] = 1, ["account"] = Account, ["operation"] = command.Operation.Wire(), ["state"] = state, ["project_role"] = role };
        foreach (var key in new[] { "team_id", "project_id", "task_id", "task_generation", "request_id", "series_id", "series_generation", "series_project_id", "planned_next_id" }) reply[key] = body[key]?.DeepClone();
        var source = command.Source;
        var done = state == "recorded" || state == "cancelled" && false;
        var task = done ? Completed(source) : source.Clone();
        JsonObject? successor = null;
        if (state == "recorded" && command.Proposed is { } proposed)
        {
            successor = proposed.Clone();
            if (serverNextDiffers) successor["task_generation"] = Id(900);
        }
        reply["task"] = task.Clone(); reply["series"] = task.Clone();
        reply["can_edit_current"] = role != "viewer"; reply["can_edit_series"] = role != "viewer";
        if (state == "recorded")
        {
            reply["successor"] = successor?.Clone();
            reply["receipt"] = new JsonObject
            {
                ["protocol"] = 1, ["account"] = Account, ["operation"] = command.Operation.Wire(), ["related_request"] = null, ["planned_next_id"] = body["planned_next_id"]?.DeepClone(), ["replayed"] = true,
                ["created_successor"] = !serverNextDiffers && successor is not null, ["removed_successor"] = false, ["source_revision"] = 1,
                ["team_id"] = body["team_id"]?.DeepClone(), ["project_id"] = body["project_id"]?.DeepClone(), ["task_id"] = body["task_id"]?.DeepClone(), ["task_generation"] = body["task_generation"]?.DeepClone(),
                ["request_id"] = body["request_id"]?.DeepClone(), ["series_id"] = body["series_id"]?.DeepClone(), ["series_generation"] = body["series_generation"]?.DeepClone(), ["series_project_id"] = body["series_project_id"]?.DeepClone(),
                ["successor_id"] = successor?.Id(), ["successor_generation"] = successor?["task_generation"]?.DeepClone(), ["task"] = task.Clone(), ["successor"] = successor?.Clone(),
            };
        }
        else
        {
            reply["successor"] = command.Proposed?.Clone();
            reply["receipt"] = null;
        }
        return reply;
    }

    public static Snapshot LocalOf(params JsonObject[] tasks)
    {
        var s = new Snapshot();
        s.Tables["tasks"] = tasks.Select(t => t.Clone()).ToList();
        s.Tables["projects"] = [new JsonObject { ["id"] = Project, ["name"] = "Event planning" }];
        return s;
    }

    /// <summary>Completes the command locally, then edits its provisional next occurrence and drafts a comment on it (the Mac's recovery fixture).</summary>
    public static Snapshot Edited(TeamCompletion command, Snapshot local)
    {
        command.Apply(local);
        var next = command.Proposed!;
        var fields = new JsonObject { ["title"] = "Prepare the workshop kit (my version)", ["description"] = "Bring the printed agendas and the spare cables" };
        var change = new Mutation { Id = Rec.NewId(), Table = "tasks", RecordId = next.Id(), Method = Mutation.Patch, Fields = fields.Clone(), Baseline = CompletionRevision.EditBaseline(fields, next) };
        Scope.Attach(change);
        change = Scope.Capturing(change, next);
        local.Apply(change); local.Pending.Add(change);
        var comment = SharedCommentChange.Create(Account, next.Id(), next.Str("task_generation")!, Project, body: "Remember to ask about the projector");
        ConversationOutbox.Enqueue(comment.Record, local, DateTimeOffset.UtcNow);
        return local;
    }

    public static TeamCompletionReviewPresentation Single(string kind, string role = "editor")
    {
        var source = Task(1, "Prepare the workshop kit", recurring: true);
        var command = Complete(source);
        var local = LocalOf(source);
        TeamCompletion.ReviewResult review;
        switch (kind)
        {
            case "recorded":
                review = new TeamCompletion.ReviewResult(Reply(command, "recorded", role), command);
                local = LocalOf(source);
                break;
            case "draft":
                review = new TeamCompletion.ReviewResult(Reply(command, "recorded", role), command);
                local = Edited(command, local);
                break;
            case "cancelled":
                review = new TeamCompletion.ReviewResult(Reply(command, "cancelled", role), command);
                break;
            default:
                review = new TeamCompletion.ReviewResult(Reply(command, "unrecorded", role), command);
                break;
        }
        return new TeamCompletionReviewPresentation(review, null, local);
    }

    public static TeamCompletionReviewPresentation Group(string kind)
    {
        var rows = new[] { Task(11, "Send the agenda"), Task(12, "Prepare the workshop kit", recurring: true), Task(13, "Order lunch for the team") };
        var commands = rows.Select(r => Complete(r)).ToList();
        var batch = new TeamTaskBatch(Rec.NewId(), Account, Origin, Team, TeamBatchOperation.Complete, null, completions: commands);
        var items = new JsonArray();
        foreach (var c in commands)
        {
            var member = Reply(c, kind);
            member.Remove("review_protocol"); member["review_protocol"] = 1;
            items.Add(member);
        }
        var reply = new JsonObject
        {
            ["group_review_protocol"] = 1, ["account"] = Account, ["team_id"] = Team, ["request_id"] = batch.Body()["request_id"]?.DeepClone(), ["operation"] = "complete",
            ["related_request"] = null, ["state"] = kind, ["items"] = items, ["receipt"] = null,
        };
        return new TeamCompletionReviewPresentation(null, new TeamTaskBatch.ReviewResult(reply, batch), LocalOf(rows));
    }

    public static IReadOnlyList<TeamBatchMember> Members(int count, string[]? titles = null)
    {
        titles ??= ["Book the workshop room", "Send the agenda", "Order lunch for the team", "Confirm the speaker"];
        return Enumerable.Range(0, count).Select(n => new TeamBatchMember(Task(30 + n, titles[n % titles.Length]), Scope)).ToList();
    }

    /// <summary>A saved draft made by the real parking path, put on a fresh in-memory shelf.</summary>
    public static (TeamCompletionDraftVault Vault, TeamCompletionDraft Draft) Shelf()
    {
        var presentation = Single("draft");
        var candidate = TeamCompletionDraft.Candidate.TryCreate(presentation.Single!, presentation.Local) ?? throw new InvalidOperationException("The preview draft could not be made.");
        var vault = TeamCompletionDraftVault.Over(new MemorySecretVault(), Account, Origin);
        return (vault, vault.Save(candidate.Draft));
    }
}

/// <summary>One saved-drafts screen over a fake service and an in-memory shelf, used by the previews and the self test.</summary>
public sealed class SavedTeamDraftsRig
{
    public SavedTeamDraftsView View = null!;
    public TeamCompletionDraftVault Vault = null!;
    public TeamCompletionDraft Draft = null!;
    public FakeTeamDraftService Service = new();
    public int Closed;

    public static SavedTeamDraftsRig Make(bool withDraft = true)
    {
        var rig = new SavedTeamDraftsRig();
        if (withDraft) (rig.Vault, rig.Draft) = TeamReviewData.Shelf();
        else rig.Vault = TeamCompletionDraftVault.Over(new MemorySecretVault(), TeamReviewData.Account, TeamReviewData.Origin);
        var host = new SavedTeamDraftsHost(rig.Vault, rig.Service) { Projects = _ => "Event planning", Assignees = _ => "Unassigned" };
        rig.View = new SavedTeamDraftsView(host, () => rig.Closed++);
        return rig;
    }
}

/// <summary>Shared control-finding helpers for the sheets' previews and self tests.</summary>
public static class TeamReviewUi
{
    public static Button? Btn(Control root, string text) => root.GetLogicalDescendants().OfType<Button>().FirstOrDefault(b => b.Content as string == text || (b.Content is StackPanel p && p.Children.OfType<TextBlock>().Any(t => t.Text == text)) || (b.Content is Grid g && g.GetLogicalDescendants().OfType<TextBlock>().Any(t => t.Text == text)));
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

/// <summary>Preview screens of the team completion review, the planning and completion reviews, and saved team drafts (registered by the coordinator).</summary>
public static class TeamCompletionReviewPreviews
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

    static Func<Window> Review(string kind, bool group, double height, string role = "editor")
        => () =>
        {
            var host = new FakeTeamCompletionReviewHost { Presentation = group ? TeamReviewData.Group(kind) : TeamReviewData.Single(kind, role) };
            return Frame(new TeamCompletionReviewView(host, () => { }), 620, height);
        };

    static TeamTaskReviewContext Context(Func<string?>? refusal = null) => new()
    {
        Refusal = refusal ?? (() => null), Save = () => true, ProjectName = _ => "Event planning", AssignmentName = "Maria Larsen", Back = () => { },
    };

    static Func<Window> Planning(bool paused = false, bool labels = false)
        => () =>
        {
            var members = TeamReviewData.Members(3);
            var changes = labels
                ? members.ToDictionary(m => m.Source.Id(), _ => new JsonObject { ["labels"] = new JsonArray("preparation", "venue") })
                : members.ToDictionary(m => m.Source.Id(), _ => new JsonObject { ["priority"] = 1, ["due_date"] = "2026-12-18", ["due_time"] = "10:30:00", ["duration_minutes"] = 45 });
            var selection = new TeamTaskPlanningSelection(members, changes);
            return Frame(new TeamTaskPlanningReviewView(selection, labels ? "Review shared labels" : "Review changes", Context(paused ? () => "A selected task changed. Open the review again." : null), () => { }), 620, paused ? 340 : 600);
        };

    static Func<Window> CompletionSelection(bool paused = false)
        => () =>
        {
            var rows = new[] { TeamReviewData.Task(21, "Send the agenda"), TeamReviewData.Task(22, "Prepare the workshop kit", recurring: true), TeamReviewData.Task(23, "Order lunch for the team", completed: true) };
            var members = rows.Select(r => new TeamBatchMember(r, TeamReviewData.Scope)).ToList();
            var selection = new TeamTaskCompletionSelection(members, rows, DateTimeOffset.Parse("2026-12-12T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture), "Europe/Copenhagen");
            return Frame(new TeamTaskCompletionReviewView(selection, Context(paused ? () => "A selected task changed. Open the review again." : null), () => { }), 620, paused ? 340 : 620);
        };

    static Func<Window> Drafts(string page)
        => () =>
        {
            var rig = SavedTeamDraftsRig.Make(page != "empty");
            if (page is "detail" or "copy" or "copy-preview" or "delete") TeamReviewUi.Click(rig.View, "Prepare the workshop kit (my version)");
            if (page is "copy" or "copy-preview") TeamReviewUi.Click(rig.View, "Review task copy");
            if (page == "copy-preview") { TeamReviewUi.Click(rig.View, "Review copy"); TeamReviewUi.Until(() => TeamReviewUi.Btn(rig.View, "Create task copy") is not null); }
            if (page == "delete") TeamReviewUi.Click(rig.View, "Delete saved draft");
            return Frame(rig.View, 620, page == "detail" || page == "copy-preview" ? 820 : 560);
        };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("team-completion-review", Review("unrecorded", false, 760));
        yield return ("team-completion-review-recorded", Review("recorded", false, 700));
        yield return ("team-completion-review-draft", Review("draft", false, 760));
        yield return ("team-completion-review-cancelled", Review("cancelled", false, 760));
        yield return ("team-completion-review-group", Review("unrecorded", true, 640));
        yield return ("team-completion-review-group-recorded", () =>
        {
            var (_, local) = Taskfold.App.Preview.SelfTests.TeamSelectionSelfTests.EditedGroup(out var recorded);
            var host = new FakeTeamCompletionReviewHost { Presentation = new TeamCompletionReviewPresentation(null, recorded, local) };
            return Frame(new TeamCompletionReviewView(host, () => { }), 620, 700);
        });
        yield return ("team-batch-conflict", () =>
        {
            var members = TeamReviewData.Members(3);
            var items = members.Select(m =>
            {
                var edit = new Mutation { Id = Rec.NewId(), Table = "tasks", RecordId = m.Source.Id(), Method = Mutation.Patch, Fields = new JsonObject { ["priority"] = 1 }, Baseline = m.Source.Clone() };
                TeamReviewData.Scope.Attach(edit);
                return edit;
            }).ToList();
            var batch = new TeamTaskBatch(Rec.NewId(), TeamReviewData.Account, TeamReviewData.Origin, TeamReviewData.Team, TeamBatchOperation.Edit, null, items: items);
            return Frame(new TeamBatchConflictReviewView(new FakeTeamBatchConflictHost(new TeamBatchConflict(TeamQueue.Header(batch), TeamTaskBatch.ConflictMessage)), () => { }), 560, 520);
        });
        yield return ("team-planning-review", Planning());
        yield return ("team-planning-review-labels", Planning(labels: true));
        yield return ("team-planning-review-paused", Planning(paused: true));
        yield return ("team-completion-selection", CompletionSelection());
        yield return ("team-completion-selection-paused", CompletionSelection(paused: true));
        yield return ("team-saved-drafts", Drafts("list"));
        yield return ("team-saved-drafts-empty", Drafts("empty"));
        yield return ("team-saved-draft-detail", Drafts("detail"));
        yield return ("team-saved-draft-copy", Drafts("copy"));
        yield return ("team-saved-draft-copy-preview", Drafts("copy-preview"));
        yield return ("team-saved-draft-delete", Drafts("delete"));
    }
}
