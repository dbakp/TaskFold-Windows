using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Taskfold.App.Views.Teams;
using Taskfold.Core;
using static Taskfold.App.Preview.TeamProjectAdoptionRig;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Self tests of the project transfer screen: the real view over fake ports (no network, no window).</summary>
public static class TeamProjectAdoptionSelfTests
{
    static bool Has(Control root, string text) => Shows(root, text);
    static bool Enabled(Control root, string text) => Btn(root, text)?.IsEnabled == true;

    public static void Run(Action<bool, string> check)
    {
        var saved = TeamFeatureFlags.Current;
        try
        {
            TeamFeatureFlags.Current = new TeamFeatureFlags();
            Gate(check);
            Choose(check);
            Flow(check);
            Recovery(check);
            Connections(check);
            Files(check);
        }
        finally { TeamFeatureFlags.Current = saved; Reset(); }
    }

    static void Gate(Action<bool, string> check)
    {
        TeamFeatureFlags.Current = new TeamFeatureFlags { TeamsEnabled = false };
        var off = Make();
        check(Has(off.View, TeamMessages.Unavailable) && Btn(off.View, "Review contents and access") is null, "With teams off the transfer screen shows the gate message and offers nothing");
        TeamFeatureFlags.Current = new TeamFeatureFlags();
        var none = Make(gate: false);
        check(Has(none.View, "Transfer unavailable") && Has(none.View, "Return to the original synced account to continue.") && Btn(none.View, "Cancel") is not null, "Without a signed-in account the transfer screen is unavailable");
        Click(none.View, "Cancel"); check(none.Closed == 1, "Cancel closes the dialog");
        var server = Make(arrange: r => r.Service.GateOff = true);
        check(Has(server.View, TeamMessages.Unavailable) && Btn(server.View, "Review contents and access") is null, "When the service says teams are not available the screen shows the Mac message, not an error");
        var offline = Make(arrange: r => r.Service.TeamsFail = true);
        check(Has(offline.View, TeamMessages.RefreshFailed), "A failed team read says it could not be refreshed");
    }

    static void Choose(Action<bool, string> check)
    {
        var rig = Make();
        check(Has(rig.View, "Make room for shared work") && Has(rig.View, "Bring a personal project branch into Design studio") && Has(rig.View, "Review first. Transfer together."), "The screen explains the transfer and names the team");
        check(Btn(rig.View, "Website relaunch") is not null && Btn(rig.View, "Research notes") is not null && Btn(rig.View, "Archive 2024") is not null && Has(rig.View, "Archived"), "The person's own personal projects are offered, archived ones marked");
        check(Has(rig.View, "Only project grants and team administrators provide access.") && Has(rig.View, "Team location"), "Private visibility is the default and is explained");
        check(Enabled(rig.View, "Review contents and access"), "A preselected project enables the review");
        var empty = Make(preselect: null);
        check(!Enabled(empty.View, "Review contents and access"), "With no project chosen the review is disabled");
        empty.ClickAndWait("Research notes");
        check(Enabled(empty.View, "Review contents and access"), "Choosing a project enables the review");
        empty.ClickAndWait("Research notes");
        check(!Enabled(empty.View, "Review contents and access"), "Choosing it again clears the choice");
        var busy = Make(arrange: r => r.Dirty = true);
        busy.ClickAndWait("Review contents and access");
        check(busy.Service.Inspections.Count == 0 && Has(busy.View, "The contents couldn’t be reviewed."), "Unsent work blocks the inspection before any request");
    }

    static void Flow(Action<bool, string> check)
    {
        var rig = Make();
        rig.ClickAndWait("Review contents and access");
        check(rig.Service.Inspections.Count == 1 && rig.Service.Inspections[0].Roots.SequenceEqual([Relaunch]) && rig.Service.Inspections[0].Visibility == TeamProjectAdoptionVisibility.Private
            && rig.Service.Inspections[0].Team == Team && rig.Service.Calls.Count == 0, "Review contents asks the service to inspect the chosen branch and sends no transfer");
        check(Has(rig.View, "What comes with you") && Has(rig.View, "Tasks, including completed") && Has(rig.View, "Launch checklist") && Has(rig.View, "Subproject"), "The inspection lists the counts and every project that comes along");
        check(Has(rig.View, "ada@example.test") && Has(rig.View, "ben@example.test") && Has(rig.View, "Not currently an eligible member of this team. This transfer will not invite them."), "Each accepted collaborator needs a decision and an outsider is marked");
        check(Has(rig.View, "All 3 personal invitation records will close"), "The screen says every invitation record closes");
        check(!Enabled(rig.View, "Review the transfer"), "The transfer cannot be reviewed before every collaborator has a decision");
        rig.ChooseAll();
        check(Enabled(rig.View, "Review the transfer"), "With every decision made the review is allowed");
        rig.ClickAndWait("Review the transfer");
        check(rig.Service.Reviews.Count == 1 && rig.Service.Reviews[0].Decisions.Count == 2, "The review sends one decision per accepted collaborator");
        check(Has(rig.View, "Reviewed destination") && Has(rig.View, "Access after transfer") && Has(rig.View, "Keep as editor") && Has(rig.View, "Retire personal access") && Has(rig.View, "Assignments cleared")
            && Has(rig.View, "there is no automatic Undo"), "The final review shows the destination, the access after the transfer and that there is no Undo");
        check(Enabled(rig.View, "Transfer to team"), "A reviewable transfer can be confirmed");
        Click(rig.View, "Back to access choices");
        check(Btn(rig.View, "Transfer to team") is null && Enabled(rig.View, "Review the transfer"), "Back to access choices returns to the decisions");
        rig.ClickAndWait("Review the transfer");
        rig.Stamp = "stamp-2";
        TeamTaskMoveRig.Until(() => true); rig.View.Content = rig.View.Content;
        Click(rig.View, "Back to access choices");
        check(Has(rig.View, "Refresh this review") && Btn(rig.View, "Choose projects again") is not null, "A change to the workspace after the review asks for a fresh review");
        Click(rig.View, "Choose projects again");
        check(Btn(rig.View, "Review contents and access") is not null, "Choose projects again returns to the project list");

        var ok = Make();
        ok.ClickAndWait("Review contents and access"); ok.ChooseAll(); ok.ClickAndWait("Review the transfer"); ok.ClickAndWait("Transfer to team");
        check(ok.Service.Calls.Count == 1 && ok.Service.Calls[0].Scope.Roots.SequenceEqual([Relaunch]) && ok.Service.Calls[0].InvitationsClosed == 3, "Confirming sends one transfer");
        check(Has(ok.View, "Projects transferred") && Has(ok.View, "All 2 projects have transferred.") && Btn(ok.View, "Done") is not null && ok.Refreshes == 1, "A confirmed transfer says so, offers Done and refreshes the workspace");
        check(ok.Vault.Pending(Account, Origin) is null, "Nothing is left saved after a confirmed transfer");
        Click(ok.View, "Done"); check(ok.Closed == 1, "Done closes the dialog");
    }

    static void Recovery(Action<bool, string> check)
    {
        var rig = Make(arrange: r => r.Service.LoseReply = true);
        rig.ClickAndWait("Review contents and access"); rig.ChooseAll(); rig.ClickAndWait("Review the transfer"); rig.ClickAndWait("Transfer to team");
        check(rig.Service.Calls.Count == 1 && rig.Vault.Pending(Account, Origin) is not null, "A lost reply keeps the exact request saved on this device");
        check(Has(rig.View, "Saved transfer") && Has(rig.View, "The result needs confirmation") && Has(rig.View, TeamProjectAdoptionModel.NotConfirmed) && Btn(rig.View, "Retry saved transfer") is not null
            && Btn(rig.View, "Check latest projects") is not null && Btn(rig.View, "Close") is not null, "The screen offers to retry the saved transfer or check the latest projects");
        Click(rig.View, "Check latest projects"); check(rig.Opened.SequenceEqual([Team]), "Check latest projects opens the team's projects");
        rig.ClickAndWait("Retry saved transfer");
        check(rig.Service.Calls.Count == 2 && rig.Service.Calls[0].Equals(rig.Service.Calls[1]) && Has(rig.View, "Projects transferred") && rig.Vault.Pending(Account, Origin) is null, "Retry sends exactly the same request and clears it once confirmed");

        var clear = Make(arrange: r => r.Service.LoseReply = true);
        clear.ClickAndWait("Review contents and access"); clear.ChooseAll(); clear.ClickAndWait("Review the transfer"); clear.ClickAndWait("Transfer to team");
        clear.ClickAndWait("Review clearing this request");
        check(Has(clear.View, "Clear this saved transfer?") && Has(clear.View, "it does not undo a transfer that may already have succeeded."), "Clearing says it does not undo a transfer");
        clear.ClickAndWait("Keep request");
        check(clear.Vault.Pending(Account, Origin) is not null, "Keep request leaves the saved request alone");
        clear.ClickAndWait("Review clearing this request"); clear.ClickAndWait("Clear saved request");
        Until(() => Btn(clear.View, "Review contents and access") is not null);
        check(clear.Vault.Pending(Account, Origin) is null && clear.Service.Calls.Count == 1 && Btn(clear.View, "Review contents and access") is not null, "Clearing is local: it sends nothing and the project list comes back");

        var broken = Make(arrange: r => r.Io.Set(KeyFor(Account, Origin), "broken private recovery"));
        check(Has(broken.View, "Check saved transfers first") && Btn(broken.View, "Check saved transfer") is not null && Btn(broken.View, "Review contents and access") is null, "An unreadable saved request blocks a new transfer");
        check(broken.Io.Get(KeyFor(Account, Origin)) == "broken private recovery", "An unreadable saved request is left untouched");
    }

    static void Connections(Action<bool, string> check)
    {
        var rig = Make(new TeamProjectAdoptionScenario { Connections = true, Recordings = true });
        rig.ClickAndWait("Review contents and access");
        check(Has(rig.View, "Personal connections") && Has(rig.View, "Pause connections for these projects") && Has(rig.View, "Recording access") && Has(rig.View, "Move 2 published recordings with these projects"), "Connections and recordings each ask for their own choice");
        rig.ChooseAll(consents: false);
        check(!Enabled(rig.View, "Review the transfer"), "Without pausing connections and consenting to recordings the review is not allowed");
        rig.ChooseAll();
        check(Enabled(rig.View, "Review the transfer"), "With both choices made the review is allowed");
        rig.ClickAndWait("Review the transfer");
        check(Has(rig.View, "Connections after transfer") && Has(rig.View, "Queued updates discarded") && Has(rig.View, "Published recordings moving") && Enabled(rig.View, "Transfer to team"), "The final review shows the connection actions and the recordings that move");
        rig.ClickAndWait("Transfer to team");
        check(rig.Service.Calls.Count == 1 && rig.Service.Calls[0].ConnectionPolicy == TeamProjectConnectionPolicy.Pause && rig.Service.Calls[0].RecordingCount == 2 && Has(rig.View, "Recordings transferred"), "The transfer carries the pause and the recording count");
    }

    static readonly TeamProjectAdoptionScenario StoredFiles = new() { ProviderFiles = true };

    static void Files(Action<bool, string> check)
    {
        var rig = Make(StoredFiles);
        rig.ClickAndWait("Review contents and access"); rig.ChooseAll();
        check(Has(rig.View, "File access") && Btn(rig.View, "Prepare private file copies") is not null && !Enabled(rig.View, "Review the transfer"), "Stored files offer to prepare private copies first and block the review until they are shared");
        check(rig.Files.Calls.Count == 0 && rig.Service.Calls.Count == 0, "Opening the review prepares nothing and transfers nothing");
        rig.ClickAndWait("Prepare private file copies");
        check(rig.Files.Calls.Contains("prepare") && rig.Files.Calls.Count(c => c == "copy") == 2 && Has(rig.View, "Private copies are ready for your review") && Has(rig.View, "Share 2 prepared files with these projects"), "Preparing copies saves the request, copies every file and then asks for consent");
        check(rig.Io.Get(ProjectFilePreparationRequest.StoragePrefix + Account + "." + CloudText.Sha256Hex(Origin)) is not null, "The prepared request is kept on this device until the transfer completes");
        check(!Enabled(rig.View, "Review the transfer"), "Prepared copies alone do not allow the review: the person's own consent does");
        rig.ChooseAll();
        check(Enabled(rig.View, "Review the transfer"), "With the file switch on the review is allowed");
        rig.ClickAndWait("Review the transfer");
        check(rig.Service.Reviews.Count == 1 && rig.Service.Reviews[0].FileConsent is { Count: 2 } && Has(rig.View, "Private copies shared") && Has(rig.View, "previously downloaded copies cannot be recalled") && Enabled(rig.View, "Transfer to team"), "The review carries the file policy and shows that copies are shared and originals stay private");
        rig.ClickAndWait("Transfer to team");
        check(rig.Service.Calls.Count == 1 && rig.Service.Calls[0].FileConsent is { Count: 2 } && Has(rig.View, "File copies transferred") && Has(rig.View, "Original files remain in your private storage."), "The transfer carries the file consent and the result says copies were transferred");
        check(rig.Io.Get(ProjectFilePreparationRequest.StoragePrefix + Account + "." + CloudText.Sha256Hex(Origin)) is null && rig.Vault.Pending(Account, Origin) is null, "The saved preparation is forgotten after the confirmed transfer");

        var stop = Make(StoredFiles);
        stop.ClickAndWait("Review contents and access"); stop.Files.FailAfter = 1; stop.ClickAndWait("Prepare private file copies"); stop.ChooseAll(consents: false);
        check(Btn(stop.View, "Continue preparing files") is not null && Btn(stop.View, "Cancel file preparation") is not null && !Enabled(stop.View, "Review the transfer"), "A preparation that stopped part way offers Continue and Cancel and cannot be reviewed");
        stop.Files.FailAfter = null; stop.ClickAndWait("Continue preparing files");
        check(Has(stop.View, "Private copies are ready for your review") && stop.Files.Calls.Count(c => c == "copy") == 3, "Continue prepares the remaining file");
        stop.ClickAndWait("Cancel file preparation");
        check(stop.Io.Get(ProjectFilePreparationRequest.StoragePrefix + Account + "." + CloudText.Sha256Hex(Origin)) is null && Btn(stop.View, "Prepare private file copies") is not null, "Cancelling forgets the saved preparation and offers to prepare again");

        var off = Make(new TeamProjectAdoptionScenario { ProviderFiles = true, FilesUnsupported = true });
        off.ClickAndWait("Review contents and access"); off.ChooseAll();
        check(Has(off.View, TeamProjectAdoptionView.FilesNeedService) && Btn(off.View, "Prepare private file copies") is null && !Enabled(off.View, "Review the transfer") && off.Files.Calls.Count == 0, "Without a supported, enabled file service nothing is prepared and no review is offered");
    }
}
