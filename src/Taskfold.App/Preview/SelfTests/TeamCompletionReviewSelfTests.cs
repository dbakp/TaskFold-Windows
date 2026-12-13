using System;
using System.Linq;
using System.Text.Json.Nodes;
using Taskfold.App.Views.Teams;
using Taskfold.Core;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Self tests of the completion review sheet, the planning and completion reviews and saved team drafts, over fake ports only.</summary>
public static class TeamCompletionReviewSelfTests
{
    static TeamCompletionReviewView Open(FakeTeamCompletionReviewHost host, Action? close = null) => new(host, close ?? (() => { }));

    public static void Run(Action<bool, string> check)
    {
        try
        {
            // --- single completion review
            var unrecorded = new FakeTeamCompletionReviewHost { Presentation = TeamReviewData.Single("unrecorded") };
            var closed = 0;
            var view = Open(unrecorded, () => closed++);
            check(TeamReviewUi.Shows(view, "Your work is saved") && TeamReviewUi.Shows(view, "Your saved action") && TeamReviewUi.Shows(view, "Current synced task"), "Completion review states the saved action beside the synced task");
            check(TeamReviewUi.Btn(view, "Retry saved action") is not null && TeamReviewUi.Btn(view, "Use synced task") is not null && TeamReviewUi.Btn(view, "Continue sync") is null, "An unrecorded action offers retry and the synced task, not continue");
            TeamReviewUi.Click(view, "Retry saved action");
            TeamReviewUi.Until(() => unrecorded.Calls.Count == 1 && closed == 1);
            check(unrecorded.Calls.SequenceEqual(["continue"]) && closed == 1, "Retry hands the same saved action back to the engine and closes");
            var later = Open(unrecorded, () => closed++);
            TeamReviewUi.Click(later, "Later");
            check(closed == 2 && unrecorded.Calls.Count == 1, "Later closes without touching the saved action");

            var failing = new FakeTeamCompletionReviewHost { Presentation = TeamReviewData.Single("unrecorded"), Fails = true };
            var failView = Open(failing);
            TeamReviewUi.Click(failView, "Retry saved action");
            TeamReviewUi.Until(() => !failView.Working && failing.Calls.Count == 1);
            check(TeamReviewUi.Shows(failView, "Review could not finish") && TeamReviewUi.Shows(failView, "could not be reached"), "A failed retry keeps the sheet open and says why");

            var recorded = new FakeTeamCompletionReviewHost { Presentation = TeamReviewData.Single("recorded") };
            var recView = Open(recorded);
            check(TeamReviewUi.Btn(recView, "Continue sync") is not null && TeamReviewUi.Btn(recView, "Use synced task") is null && TeamReviewUi.Shows(recView, "recorded"), "A recorded action offers continue sync only");

            var draft = new FakeTeamCompletionReviewHost { Presentation = TeamReviewData.Single("draft") };
            var draftView = Open(draft);
            check(TeamReviewUi.Shows(draftView, "Keep your edited next task") && TeamReviewUi.Btn(draftView, "Keep edits as draft") is not null && TeamReviewUi.Btn(draftView, "Continue sync") is null, "Edits on a replaced next occurrence are kept as a draft before sync continues");
            TeamReviewUi.Click(draftView, "Keep edits as draft");
            TeamReviewUi.Until(() => draft.Calls.Count == 1);
            check(draft.Calls.SequenceEqual(["keep-draft"]), "Keep edits as draft asks the engine to park them");

            var cancelled = new FakeTeamCompletionReviewHost { Presentation = TeamReviewData.Single("cancelled") };
            var cancelledView = Open(cancelled);
            check(TeamReviewUi.Btn(cancelledView, "Complete current task") is not null && TeamReviewUi.Shows(cancelledView, "Apply to the current version") && TeamReviewUi.Shows(cancelledView, "Existing shared occurrences are kept."), "A cancelled completion offers to apply it to the current task");
            TeamReviewUi.Click(cancelledView, "Complete current task");
            TeamReviewUi.Until(() => cancelled.Calls.Count == 1);
            check(cancelled.Calls.SequenceEqual(["rebase"]), "Complete current task asks the engine to rebase");

            var viewer = new FakeTeamCompletionReviewHost { Presentation = TeamReviewData.Single("unrecorded", "viewer") };
            var viewerView = Open(viewer);
            check(TeamReviewUi.Shows(viewerView, "view access") && TeamReviewUi.Btn(viewerView, "Retry saved action")?.IsEnabled == false, "A viewer cannot retry the saved action");

            var stale = new FakeTeamCompletionReviewHost { Presentation = TeamReviewData.Single("unrecorded") };
            var staleView = Open(stale);
            stale.Presentation = null;
            TeamReviewUi.Click(staleView, "Retry saved action");
            check(stale.Calls.Count == 0, "A review the engine no longer holds is never acted on");

            // --- group review
            var group = new FakeTeamCompletionReviewHost { Presentation = TeamReviewData.Group("unrecorded") };
            var groupView = Open(group);
            check(TeamReviewUi.Shows(groupView, "Saved selection") && TeamReviewUi.Shows(groupView, "Send the agenda") && TeamReviewUi.Shows(groupView, "Order lunch for the team"), "Group review lists every task of the selection");
            check(TeamReviewUi.Btn(groupView, "Retry saved selection") is not null && TeamReviewUi.Btn(groupView, "Keep synced tasks") is not null, "Group review offers retry and keep synced tasks");
            TeamReviewUi.Click(groupView, "Keep synced tasks");
            TeamReviewUi.Until(() => group.Calls.Count == 1);
            check(group.Calls.SequenceEqual(["use-synced"]), "Keep synced tasks asks the engine to cancel the whole selection");

            // --- planning review
            var members = TeamReviewData.Members(3);
            var changes = members.ToDictionary(m => m.Source.Id(), _ => new JsonObject { ["priority"] = 1, ["due_date"] = "2026-12-18" });
            var saved = 0; var planClosed = 0; string? refusal = null;
            var ctx = new TeamTaskReviewContext { Refusal = () => refusal, Save = () => { saved++; return true; }, ProjectName = _ => "Event planning" };
            var plan = new TeamTaskPlanningReviewView(new TeamTaskPlanningSelection(members, changes), "Review changes", ctx, () => planClosed++);
            check(TeamReviewUi.Shows(plan, "Review 3 shared tasks") && TeamReviewUi.Shows(plan, "18 Dec 2026") && TeamReviewUi.Shows(plan, "Undo stays available on this device"), "Planning review names the tasks, the changes and Undo");
            check(!TeamReviewUi.Shows(plan, "Review required"), "Planning review shows whole-number fields as values");
            TeamReviewUi.Click(plan, "Cancel");
            check(planClosed == 1 && saved == 0, "Cancel saves nothing");
            TeamReviewUi.Click(plan, "Save changes together");
            check(saved == 1 && plan.Completed && planClosed == 2, "Save changes together hands the whole selection over once");
            TeamReviewUi.Click(plan, "Save changes together");
            check(saved == 1, "A saved selection cannot be saved twice");
            refusal = "A selected task changed.";
            var paused = new TeamTaskPlanningReviewView(new TeamTaskPlanningSelection(members, changes), "Review changes", ctx, () => { });
            check(TeamReviewUi.Shows(paused, "Planning paused") && TeamReviewUi.Btn(paused, "Save changes together")?.IsEnabled == false, "A changed task pauses the whole planning review");
            refusal = null;

            // --- completion selection review
            var rows = new[] { TeamReviewData.Task(21, "Send the agenda"), TeamReviewData.Task(22, "Prepare the workshop kit", recurring: true), TeamReviewData.Task(23, "Order lunch for the team", completed: true) };
            var selection = new TeamTaskCompletionSelection(rows.Select(r => new TeamBatchMember(r, TeamReviewData.Scope)).ToList(), rows, DateTimeOffset.Parse("2026-12-12T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture), "Europe/Copenhagen");
            var complete = new TeamTaskCompletionReviewView(selection, ctx, () => { });
            check(TeamReviewUi.Shows(complete, "Complete shared tasks") is false && TeamReviewUi.Shows(complete, "Already completed · unchanged") && TeamReviewUi.Shows(complete, "Next repeat occurrences") && TeamReviewUi.Btn(complete, "Complete 2 tasks") is not null, "Completion review separates completed tasks and previews repeats");
            TeamReviewUi.Click(complete, "Complete 2 tasks");
            check(saved == 2 && complete.Completed, "Complete 2 tasks saves the selection together");

            // --- saved team drafts
            var empty = SavedTeamDraftsRig.Make(false);
            check(TeamReviewUi.Shows(empty.View, "No saved team drafts."), "An empty shelf says so");
            var rig = SavedTeamDraftsRig.Make();
            check(TeamReviewUi.Shows(rig.View, "Saved team drafts") && TeamReviewUi.Shows(rig.View, "1 saved change · 1 comment draft"), "The shelf lists the saved draft with its counts");
            TeamReviewUi.Click(rig.View, "Prepare the workshop kit (my version)");
            check(TeamReviewUi.Shows(rig.View, "Saved text preview") && TeamReviewUi.Shows(rig.View, "Remember to ask about the projector") && TeamReviewUi.Btn(rig.View, "Review task copy") is not null, "A draft opens to its saved text and offers a task copy");
            TeamReviewUi.Click(rig.View, "Review task copy");
            TeamReviewUi.Click(rig.View, "Review copy");
            TeamReviewUi.Until(() => TeamReviewUi.Btn(rig.View, "Create task copy") is not null);
            check(rig.Service.Calls.SequenceEqual(["preview"]) && TeamReviewUi.Shows(rig.View, "New task preview"), "Review copy only reads a preview");
            TeamReviewUi.Click(rig.View, "Create task copy");
            TeamReviewUi.Until(() => TeamReviewUi.Shows(rig.View, "Copy saved. Your draft is kept."));
            check(rig.Service.Calls.SequenceEqual(["preview", "commit"]) && rig.Vault.Load(rig.Draft.Id).CopyAttempt is not null, "Create task copy commits once and keeps the frozen request on the draft");
            var withError = SavedTeamDraftsRig.Make();
            withError.Service.Fail = new BackendException(BackendErrorKind.Rejected, TeamCompletionDraft.CopyUnconfirmedMessage);
            TeamReviewUi.Click(withError.View, "Prepare the workshop kit (my version)");
            TeamReviewUi.Click(withError.View, "Review task copy");
            TeamReviewUi.Click(withError.View, "Review copy");
            TeamReviewUi.Until(() => !withError.View.Working && withError.Service.Calls.Count == 1);
            check(TeamReviewUi.Shows(withError.View, "could not be confirmed") && withError.Vault.Entries().Count == 1, "A failed preview keeps the draft and says so");
            var doomed = SavedTeamDraftsRig.Make();
            TeamReviewUi.Click(doomed.View, "Prepare the workshop kit (my version)");
            TeamReviewUi.Click(doomed.View, "Delete saved draft");
            check(TeamReviewUi.Shows(doomed.View, "Shared tasks stay unchanged.") && doomed.Vault.Entries().Count == 1, "Delete asks first and keeps the draft until confirmed");
            TeamReviewUi.Click(doomed.View, "Delete saved draft");
            check(doomed.Vault.Entries().Count == 0, "Confirming removes only the saved draft");
        }
        catch (Exception e)
        {
            check(false, "Team completion review self test crashed: " + e.GetType().Name + ": " + e.Message);
        }
    }
}
