using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Taskfold.App.Services;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Self tests of the shared selection commands and of the review sheets' binding to a live sync engine. The engine here is the real SyncEngine over an
/// in-process scripted backend and a fake batch service: nothing reaches the network.
/// </summary>
public static class TeamSelectionSelfTests
{
    /// <summary>A batch service that answers from memory, so the engine can read, cancel and acknowledge a saved selection.</summary>
    sealed class FakeBatchService(TeamTaskBatch.ReviewResult review) : ITeamTaskBatchService
    {
        public readonly List<string> Calls = [];
        public Task<IReadOnlyList<TeamCompletionReceipt>> SendAsync(TeamTaskBatch batch, CancellationToken ct = default) { Calls.Add("send"); throw new BackendException(BackendErrorKind.Transient, "offline"); }
        public Task<TeamTaskBatch.ReviewResult> ReviewAsync(TeamTaskBatch batch, CancellationToken ct = default) { Calls.Add("review"); return Task.FromResult(review); }
        public Task<TeamTaskBatch.ReviewResult> CancelAsync(TeamTaskBatch batch, CancellationToken ct = default) { Calls.Add("cancel"); return Task.FromResult(review); }
    }

    sealed class FakeConflictHost : ITeamBatchConflictHost
    {
        public TeamBatchConflict? Current { get; set; }
        public readonly List<string> Calls = [];
        public event Action? Changed;
        public Task<bool> RetryAsync() { Calls.Add("retry"); return Task.FromResult(true); }
        public Task<bool> KeepSyncedAsync(bool saveDraft) { Calls.Add(saveDraft ? "keep-synced-draft" : "keep-synced"); return Task.FromResult(true); }
        public string? TakeFailure(string fallback) => fallback;
        public void Raise() => Changed?.Invoke();
    }

    /// <summary>A completion group the service recorded (every member has its receipt), over the preview fixtures.</summary>
    public static TeamCompletionReviewPresentation RecordedGroup()
    {
        var open = TeamReviewData.Group("unrecorded");
        var batch = open.Group!.Batch;
        var items = new JsonArray(); var receipts = new JsonArray();
        foreach (var command in batch.Completions)
        {
            var member = TeamReviewData.Reply(command, "recorded", serverNextDiffers: false);
            items.Add(member);
            receipts.Add(member["receipt"]!.DeepClone());
        }
        var body = batch.Body();
        var reply = new JsonObject
        {
            ["group_review_protocol"] = 1, ["account"] = TeamReviewData.Account, ["team_id"] = TeamReviewData.Team, ["request_id"] = body["request_id"]!.DeepClone(), ["operation"] = "complete",
            ["related_request"] = null, ["state"] = "recorded", ["items"] = items,
            ["receipt"] = new JsonObject
            {
                ["batch_protocol"] = 1, ["account"] = TeamReviewData.Account, ["team_id"] = TeamReviewData.Team, ["request_id"] = body["request_id"]!.DeepClone(), ["operation"] = "complete",
                ["related_request"] = null, ["replayed"] = true, ["items"] = receipts,
            },
        };
        return new TeamCompletionReviewPresentation(null, new TeamTaskBatch.ReviewResult(reply, batch), open.Local);
    }

    public static (TeamTaskBatch Batch, Snapshot Local) EditedGroup(out TeamTaskBatch.ReviewResult recorded)
    {
        var presentation = RecordedGroup();
        var batch = presentation.Group!.Batch;
        var local = presentation.Local.ShallowCopy();
        batch.Apply(local);
        local.Pending.Add(TeamQueue.Header(batch));
        var first = local.RowsOf("tasks").First(r => batch.Completions.Any(c => c.Source.Id() == r.Id()));
        var fields = new JsonObject { ["description"] = "Bring the printed agendas" };
        var later = new Mutation { Id = Rec.NewId(), Table = "tasks", RecordId = first.Id(), Method = Mutation.Patch, Fields = fields.Clone(), Baseline = CompletionRevision.EditBaseline(fields, first) };
        TeamReviewData.Scope.Attach(later);
        local.Pending.Add(later);
        recorded = presentation.Group;
        return (batch, local);
    }

    public static void Run(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "taskfold-selection-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var host = Qa.Empty();
            var actions = TaskActions.Current;

            // --- the commands exist and stay out of the way for personal work
            string[] ids = ["bulk.assign", "bulk.complete", "bulk.delete", "bulk.deadlines", "bulk.estimates", "team.review"];
            check(ids.All(id => Shell.Commands.Any(c => c.Id == id)), "Assign, complete, delete, deadlines, estimates and review commands are registered");
            check(Shell.Commands.First(c => c.Id == "bulk.assign").Title == "Assign shared tasks…" && Shell.Commands.First(c => c.Id == "bulk.assign").Menu == "Task", "Assign shared tasks… is in the Task menu");
            var personal = new JsonObject { ["id"] = Rec.NewId(), ["title"] = "Mine" };
            check(!actions.HasShared([personal]) && !actions.AssignShared([personal]) && !actions.ReviewSharedCompletion([personal]) && !actions.ReviewSharedPatch([personal], new JsonObject { ["priority"] = 1 }, "t", "l"),
                "A personal selection never opens a shared review");
            var added = actions.AddAsync("Water plants").GetAwaiter().GetResult();
            check(added is not null && actions.DeleteOrReviewAsync([host.Find("tasks", added.Id())!]).GetAwaiter().GetResult() && host.Find("tasks", added.Id()) is null, "The inspector's delete takes the list's path and deletes a personal task as usual");

            // --- group sheet offers "Keep edits as draft" only for a recorded group with later edits
            var (batch, local) = EditedGroup(out var recordedReview);
            var withEdits = new FakeTeamCompletionReviewHost { Presentation = new TeamCompletionReviewPresentation(null, recordedReview, local) };
            var sheet = new TeamCompletionReviewView(withEdits, () => { });
            check(TeamReviewUi.Btn(sheet, "Keep edits as draft") is not null && TeamReviewUi.Btn(sheet, "Continue sync") is not null, "A recorded group with later edits offers Keep edits as draft");
            TeamReviewUi.Click(sheet, "Keep edits as draft");
            TeamReviewUi.Until(() => withEdits.Calls.Count == 1);
            check(withEdits.Calls.SequenceEqual(["keep-draft"]), "Keep edits as draft asks the engine to set the later edits aside");
            var plain = new FakeTeamCompletionReviewHost { Presentation = RecordedGroup() };
            check(TeamReviewUi.Btn(new TeamCompletionReviewView(plain, () => { }), "Keep edits as draft") is null, "A recorded group with no later edits has nothing to keep");

            // --- the batch conflict sheet
            var conflict = new TeamBatchConflict(TeamQueue.Header(new TeamTaskBatch(Rec.NewId(), TeamReviewData.Account, TeamReviewData.Origin, TeamReviewData.Team, TeamBatchOperation.Edit, null,
                items: TeamReviewData.Members(2).Select(m => { var edit = new Mutation { Id = Rec.NewId(), Table = "tasks", RecordId = m.Source.Id(), Method = Mutation.Patch, Fields = new JsonObject { ["priority"] = 1 }, Baseline = m.Source.Clone() }; TeamReviewData.Scope.Attach(edit); return edit; }).ToList())), TeamTaskBatch.ConflictMessage);
            var fake = new FakeConflictHost { Current = conflict };
            var conflictView = new TeamBatchConflictReviewView(fake, () => { });
            check(TeamReviewUi.Shows(conflictView, "Your work is saved") && TeamReviewUi.Shows(conflictView, "editing 2 shared tasks") && TeamReviewUi.Btn(conflictView, "Retry saved selection") is not null && TeamReviewUi.Btn(conflictView, "Keep synced tasks") is not null,
                "A refused edit selection is reviewed with retry and keep synced tasks");
            TeamReviewUi.Click(conflictView, "Keep synced tasks");
            TeamReviewUi.Until(() => fake.Calls.Count == 1);
            check(fake.Calls.SequenceEqual(["keep-synced-draft"]), "Keeping synced tasks saves the selection as a draft first");

            // --- the binding: the sheet is bound to the live engine
            Directory.CreateDirectory(dir);
            PreviewCloud.Install();
            var snapshot = local.ShallowCopy();
            snapshot.Pending.RemoveAll(m => !m.IsTeamHeader);
            var saved = snapshot.ToJson(); saved["account"] = TeamReviewData.Account.ToLowerInvariant();
            File.WriteAllText(Path.Combine(dir, "workspace-" + TeamReviewData.Account.ToLowerInvariant() + ".json"), saved.ToJsonString(Rec.Compact));
            var engine = new SyncEngine(CloudServices.Backend!, TeamReviewData.Account, dir, null, new SyncEngineOptions { AutoSyncOnCommit = false, Jitter = () => 0 });
            engine.InitializeAsync().GetAwaiter().GetResult();
            var service = new FakeBatchService(recordedReview);
            engine.BatchService = service;
            var opened = new List<string>();
            var binding = TeamReviewBinding.Attach(engine, () => null, () => null, () => TeamBatchRecoveryVault.Over(new MemorySecretVault(), TeamReviewData.Account, TeamReviewData.Origin), _ => opened.Add("review"), _ => opened.Add("conflict"));
            check(ReferenceEquals(TeamCompletionReviewServices.Current, binding.Review) && TeamCompletionReviewServices.Bound is not null, "The review services are bound to the live engine");
            check(TeamCompletionReviewServices.Current!.Current is null && !binding.HasPending, "No sheet is offered while the engine holds no review");
            var found = engine.DiscoverReviewAsync().GetAwaiter().GetResult();
            var live = TeamCompletionReviewServices.Current.Current;
            check(found && engine.PendingReview is not null && live is { IsGroup: true, IsRecorded: true } && live.RequestId == engine.PendingReview.Header.Id, "The engine's pending review reaches the sheet through the bound host");
            binding.Evaluate(); binding.Evaluate();
            check(opened.SequenceEqual(["review"]), "The review opens once for a saved selection, not on every sync");
            check(binding.Reopen() && opened.Count == 2, "Review saved team changes opens it again");
            var boundView = new TeamCompletionReviewView(TeamCompletionReviewServices.Current, () => { });
            check(TeamReviewUi.Shows(boundView, "Saved selection") && TeamReviewUi.Btn(boundView, "Continue sync") is not null, "The sheet over the bound host shows the engine's saved selection");
            binding.Dispose();
            check(TeamCompletionReviewServices.Bound is null && TeamReviewBinding.Current is null, "Closing the engine unbinds the sheet");
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            check(false, "Team selection self test crashed: " + e.GetType().Name + ": " + e.Message + " " + e.StackTrace?.Split('\n').FirstOrDefault());
        }
        finally { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }
    }
}
