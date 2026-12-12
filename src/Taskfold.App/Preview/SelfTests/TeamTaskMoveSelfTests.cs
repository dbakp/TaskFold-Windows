using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Taskfold.App.Views.Teams;
using Taskfold.Core;
using static Taskfold.App.Preview.TeamTaskMoveRig;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Self tests of the shared task move, assignee picker and labels editor: the real views over fake ports (no network, no window).</summary>
public static class TeamTaskMoveSelfTests
{
    static bool Has(Control root, string text) => Shows(root, text);
    static TextBox Box(Control root) => root.GetLogicalDescendants().OfType<TextBox>().First();

    public static void Run(Action<bool, string> check)
    {
        var saved = TeamFeatureFlags.Current;
        try
        {
            TeamFeatureFlags.Current = new TeamFeatureFlags();
            Move(check);
            Assignee(check);
            Labels(check);
        }
        finally { TeamFeatureFlags.Current = saved; Reset(); TeamTaskAssigneeServices.Override = null; }
    }

    static void Move(Action<bool, string> check)
    {
        // ---- gate off, and no account
        TeamFeatureFlags.Current = new TeamFeatureFlags { TeamsEnabled = false };
        var off = Make();
        check(Has(off.View, "Move unavailable") && Has(off.View, "Return to the original synced workspace to review this move.") && Btn(off.View, "Design sprint") is null, "With team editing off the move screen says it is unavailable and offers no destination");
        TeamFeatureFlags.Current = new TeamFeatureFlags();
        var none = Make(gate: false);
        check(Has(none.View, "Move unavailable") && Btn(none.View, "Cancel") is not null, "Without a signed-in workspace the move screen is unavailable");
        Click(none.View, "Cancel"); check(none.Closed == 1, "Cancel closes the dialog");

        // ---- destinations
        var rig = Make();
        check(Has(rig.View, "Choose a destination") && Has(rig.View, "Plan the launch workshop") && Btn(rig.View, "Design sprint") is not null && Btn(rig.View, "Launch checklist") is not null,
            "The same team's editable projects are offered as destinations");
        check(Btn(rig.View, "Old campaigns") is null && Btn(rig.View, "Website relaunch") is null, "An archived project and the task's own project are not offered");
        check(Has(rig.View, "Your confirmed moves appear here, with reviewed Undo and Redo."), "With no history the screen explains Recent moves");
        var empty = Make(destinations: false);
        check(Has(empty.View, "No destination available"), "A team with no other editable project says so");
        var queued = Make(arrange: r => r.Pending = 1);
        check(Has(queued.View, "No destination available") && Btn(queued.View, "Design sprint") is null, "Unsent edits hide the destinations (online moves never carry unsent work)");

        // ---- review
        rig.ClickAndWait("Design sprint");
        check(rig.Service.Reviews.Count == 1 && rig.Service.Reviews[0].Destination == TeamTaskMoveRig.Design && rig.Service.Reviews[0].ReviewOperation == "review", "Choosing a destination asks the service for a review, not a move");
        check(Has(rig.View, "Team-visible destination") && Has(rig.View, "Website relaunch") && Has(rig.View, "Design sprint") && Has(rig.View, "Discussion comments"), "The review shows from, to, visibility and the discussion count");
        check(Has(rig.View, "Stored files follow the task’s project access") && Has(rig.View, "People with access to the destination can play these recordings") && Has(rig.View, "stay private in their original projects"), "The review explains file, recording and subtask-undo custody");
        check(Has(rig.View, "2 assignments will be cleared. The task will have no section in the destination."), "The review says how many assignments are cleared");
        check(rig.Service.Calls.Count == 0, "Reviewing sends no move");
        Click(rig.View, "Back to destinations");
        check(Btn(rig.View, "Design sprint") is not null, "Back to destinations returns to the list");

        // ---- confirm, then Undo
        rig.ClickAndWait("Design sprint"); rig.ClickAndWait("Move task");
        check(rig.Service.Calls.Count == 1 && rig.Service.Calls[0].Operation == "move" && rig.Service.Calls[0].Body.ContainsKey("audio_custody_ack"), "Confirming sends one move that carries the recordings acknowledgement");
        check(Has(rig.View, "Task moved") && Btn(rig.View, "Done") is not null && rig.Refreshes == 1, "A confirmed move says so, offers Done and refreshes the workspace");
        check(Btn(rig.View, "Review Undo") is not null && Has(rig.View, "Plan the launch workshop"), "The confirmed move appears in Recent moves with a reviewed Undo");
        check(rig.Vault.State(Account, Origin).History.Count == 1 && rig.Vault.Pending(Account, Origin) is null, "The move is kept on this device for Undo and nothing is left pending");
        rig.ClickAndWait("Review Undo");
        check(rig.Service.Reviews.Last().ReviewOperation == "review_undo" && Has(rig.View, "2 original assignments will be restored.") && Has(rig.View, "The previously reviewed placement is restored if the task and discussion have stayed unchanged.") && Btn(rig.View, "Undo move") is not null,
            "Undo is reviewed first and explains what is restored");
        rig.ClickAndWait("Undo move");
        check(Has(rig.View, "Move undone") && rig.Service.Calls.Last().Operation == "undo" && Btn(rig.View, "Review Redo") is not null, "An Undo is confirmed and then offers Redo");

        // ---- a lost reply keeps the saved request; retry uses the same request id
        var lost = Make(settle: r => { r.Service.LoseReply = true; r.ClickAndWait("Design sprint"); r.ClickAndWait("Move task"); });
        check(Has(lost.View, "Waiting for confirmation") && Btn(lost.View, "Retry saved move") is not null && Has(lost.View, TeamTaskMoveModel.NotConfirmed), "A lost reply keeps the request and says it is waiting for confirmation");
        check(lost.Vault.Pending(Account, Origin) is not null && Btn(lost.View, "Close") is not null && Btn(lost.View, "Design sprint") is null, "The saved request survives and blocks a second move");
        lost.ClickAndWait("Retry saved move");
        check(lost.Service.Calls.Count == 2 && lost.Service.Calls[0].Id == lost.Service.Calls[1].Id && Has(lost.View, "Task moved"), "Retry sends exactly the same request and then confirms it");

        // ---- clearing a saved request needs a review and keeps history
        var clear = Make(settle: r => { r.Service.LoseReply = true; r.ClickAndWait("Design sprint"); r.ClickAndWait("Move task"); });
        Click(clear.View, "Review clearing this request");
        check(Has(clear.View, "Clear saved move request?") && Has(clear.View, "does not undo a move the server may already have accepted"), "Clearing is reviewed and explains it does not undo a move");
        Click(clear.View, "Keep request"); check(Btn(clear.View, "Retry saved move") is not null, "Keep request returns to the saved request");
        Click(clear.View, "Review clearing this request"); clear.ClickAndWait("Clear saved request");
        check(clear.Vault.Pending(Account, Origin) is null && Btn(clear.View, "Design sprint") is not null, "Clearing removes only the saved request and shows the destinations again");

        // ---- a review that fails shows the Mac's message
        var failing = Make(arrange: r => r.Service.FailReview = true);
        failing.ClickAndWait("Design sprint");
        check(Has(failing.View, TeamTaskMoveModel.NotPrepared) || Has(failing.View, "no"), "A failed review is reported and nothing is sent");
        check(failing.Service.Calls.Count == 0, "A failed review sends no move");

        Reset();
    }

    static void Assignee(Action<bool, string> check)
    {
        var rig = TeamTaskAssigneeRig.Make(TeamTaskAssigneeRig.Bo);
        check(Shows(rig.View, "Assign task") && Shows(rig.View, "Unassigned") && Shows(rig.View, "You") && Shows(rig.View, "Ada Lindqvist") && Shows(rig.View, "Project manager") && Shows(rig.View, "Project editor"), "The picker lists Unassigned, You and the project's teammates with their role");
        check(Shows(rig.View, "Team member") && Shows(rig.View, TeamTaskAssigneePicker.FooterNames) && Shows(rig.View, TeamTaskAssigneePicker.FooterDefault), "A teammate without a shared name is shown as Team member, and the footer explains who appears");
        check(rig.Service.Reads == 1, "Opening the picker reads the teammates once");

        Box(rig.View).Text = "cle"; TeamTaskMoveRig.Until(() => true);
        check(Shows(rig.View, "Cleo Martin") && !Shows(rig.View, "Ada Lindqvist"), "Searching filters the teammates");
        Box(rig.View).Text = ""; Until(() => Btn(rig.View, "Ada Lindqvist") is not null);

        Click(rig.View, "Ada Lindqvist"); Until(() => !rig.View.Working && rig.Closed == 1);
        check(rig.Chosen.SequenceEqual([TeamTaskAssigneeRig.Ada]) && rig.Service.Reads == 2 && rig.Closed == 1, "Choosing a teammate re-reads the list first, hands the person to the editor and closes");

        var self = TeamTaskAssigneeRig.Make();
        Click(self.View, "You"); Until(() => self.Closed == 1);
        check(self.Chosen.SequenceEqual([TeamTaskMoveRig.Account]) && self.Service.Reads == 1, "Choosing yourself needs no second read");
        var clear = TeamTaskAssigneeRig.Make(TeamTaskAssigneeRig.Ada);
        Click(clear.View, "Unassigned"); Until(() => clear.Closed == 1);
        check(clear.Chosen.Count == 1 && clear.Chosen[0] is null, "Choosing Unassigned clears the assignee");

        // A teammate who lost editing access: the first read lists Bo, the re-read before applying does not.
        var departed = new Preview.FakeRecipientsService { People = [(TeamTaskMoveRig.Account, null, "editor"), (TeamTaskAssigneeRig.Bo, "Bo Nakamura", "editor")] };
        departed.Script = n => Task.FromResult(n == 1 ? departed.Catalog(TeamTaskAssigneeRig.Context) : NoBo(departed));
        TeamTaskAssigneeServices.Override = departed;
        var view = (TeamTaskAssigneePicker)TeamTaskAssigneePicker.Build(TeamTaskAssigneeRig.Context, "", () => true, _ => null, () => { });
        TeamTaskAssigneeServices.Override = null;
        Until(() => !view.Working);
        Click(view, "Bo Nakamura"); Until(() => !view.Working);
        check(Shows(view, TeamTaskRecipientPicker.NoLongerEditing) && !Shows(view, "Bo Nakamura"), "A teammate who lost editing access is refused and removed from the list");

        var error = TeamTaskAssigneeRig.Make(arrange: r => r.Service.Script = _ => throw new BackendException(BackendErrorKind.Rejected, "x"));
        check(Shows(error.View, TeamTaskRecipientPicker.RefreshFailed) && Btn(error.View, "Refresh choices") is not null && !Shows(error.View, "Ada Lindqvist"), "A failed read removes the names and offers Refresh choices");

        var paused = TeamTaskAssigneeRig.Make(available: false);
        check(Shows(paused.View, "Assignment paused") && Shows(paused.View, "Project access changed. Close this picker and reopen the task before assigning it.") && paused.Service.Reads == 0, "When access is lost the picker is paused and reads nothing");

        var refused = TeamTaskAssigneeRig.Make(arrange: r => r.Refuse = "The task changed.");
        Click(refused.View, "You"); Until(() => !refused.View.Working);
        check(Shows(refused.View, "The task changed.") && refused.Closed == 0, "A choice the editor refuses stays open and shows the reason");
        var footer = TeamTaskAssigneeRig.Make(footer: "Applies to every selected task.");
        check(Shows(footer.View, "Applies to every selected task."), "A custom footer replaces the default line");
        TeamTaskAssigneeServices.Override = null;
    }

    static TeamTaskRecipientCatalog NoBo(Preview.FakeRecipientsService source)
    {
        var people = source.People.Where(p => p.Id != TeamTaskAssigneeRig.Bo).ToList();
        var copy = new Preview.FakeRecipientsService { People = people };
        return copy.Catalog(TeamTaskAssigneeRig.Context);
    }

    static void Labels(Action<bool, string> check)
    {
        var rig = TeamTaskPickerPreviews.LabelsRig.Make(new JsonArray("Design", "Workshop"));
        check(Shows(rig.View, "Shared labels") && Shows(rig.View, "Design") && Shows(rig.View, "Workshop") && Shows(rig.View, "Shared labels belong to this task. Your personal label catalog is kept separate."), "The editor lists the task's labels and explains they are not personal labels");
        check(Shows(rig.View, "Used in this project") && Shows(rig.View, "Needs review") && Shows(rig.View, "Launch") && !Shows(rig.View, "Private"), "Names used in this project are suggested, other projects are not");
        Click(rig.View, "Launch");
        check(Shows(rig.View, "Launch") && Btn(rig.View, "Remove") is not null, "Tapping a suggestion adds it");
        var add = Box(rig.View);
        add.Text = "Design";
        Click(rig.View, "Add label");
        check(Shows(rig.View, TeamTaskLabelsDraft.Duplicate), "A duplicate label is refused with the Mac's wording");
        add.Text = "Bad\nname"; Click(rig.View, "Add label");
        check(Shows(rig.View, TeamTaskLabelsDraft.InvalidName), "A name with a line break is refused");
        add.Text = "  Ready to ship  "; Click(rig.View, "Add label");
        check(!Shows(rig.View, TeamTaskLabelsDraft.InvalidName) && Shows(rig.View, "Ready to ship") && string.IsNullOrEmpty(add.Text), "A valid name is trimmed and added");
        Click(rig.View, "Remove");
        add.Text = "Pending text";
        Click(rig.View, "Apply");
        var applied = rig.Applied.Single() as JsonArray;
        check(rig.Closed == 1 && applied is not null && applied.Select(n => n!.GetValue<string>()).SequenceEqual(["Workshop", "Launch", "Ready to ship", "Pending text"]), "Apply adds the unsent text, hands the exact list to the editor and closes");

        var same = TeamTaskPickerPreviews.LabelsRig.Make(new JsonArray("Design"));
        Click(same.View, "Apply");
        check(same.Applied.Count == 1 && Rec.Same(same.Applied[0], new JsonArray("Design")) && same.Closed == 1, "Applying without changes hands back the original value");

        var refuse = TeamTaskPickerPreviews.LabelsRig.Make(new JsonArray("Design")); refuse.Refuse = "The task changed.";
        Click(refuse.View, "Apply");
        check(Shows(refuse.View, "The task changed.") && refuse.Closed == 0, "An apply the editor refuses stays open with the reason");

        var legacy = "ec250000-0000-4000-8000-000000000009";
        var older = TeamTaskPickerPreviews.LabelsRig.Make(new JsonArray("Design", legacy));
        check(Shows(older.View, "Saved label") && Shows(older.View, "Design"), "A saved personal id is never shown as text");
        var unsupported = TeamTaskPickerPreviews.LabelsRig.Make(new JsonObject { ["future"] = true });
        check(Shows(unsupported.View, "These labels use a newer format") && Shows(unsupported.View, "Your saved labels are preserved. Use a newer app version to edit them.") && Btn(unsupported.View, "Apply")?.IsEnabled == false, "Labels in a newer format are preserved and cannot be edited");
        var paused = TeamTaskPickerPreviews.LabelsRig.Make(new JsonArray("Design"), available: false);
        check(Shows(paused.View, "Label editing paused") && Btn(paused.View, "Close") is not null && Btn(paused.View, "Apply")?.IsEnabled == false, "When access is lost the editor is paused and cannot apply");
    }
}
