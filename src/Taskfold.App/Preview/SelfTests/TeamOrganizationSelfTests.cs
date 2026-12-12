using System;
using Taskfold.App.Preview;
using Taskfold.Core;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Self tests of "Your teams": the real view over the in-memory organization service.</summary>
public static class TeamOrganizationSelfTests
{
    public static void Run(Action<bool, string> check)
    {
        try
        {
            var gate = TeamOrganizationRig.Make(a => a.Unavailable = true);
            check(TeamOrganizationRig.Shows(gate.View, TeamMessages.Unavailable) && TeamOrganizationRig.Btn(gate.View, "New team") is null, "Teams: gate off shows the Mac's message, not an error");

            var list = TeamOrganizationRig.Make(a => a.WithInvitation = true);
            check(TeamOrganizationRig.Shows(list.View, "Design studio") && TeamOrganizationRig.Shows(list.View, "Field research") && TeamOrganizationRig.Btn(list.View, "Join team") is not null, "Teams: list shows teams and an invitation to join");

            var paused = TeamOrganizationRig.Make(a => a.SetupPaused = true);
            check(TeamOrganizationRig.Shows(paused.View, "Team setup is paused") && TeamOrganizationRig.Btn(paused.View, "New team") is null, "Teams: setup paused hides New team");

            var detail = TeamOrganizationRig.Make(settle: r => r.ClickAndWait("Design studio"));
            check(TeamOrganizationRig.Shows(detail.View, "Your role: Owner") && TeamOrganizationRig.Shows(detail.View, "Priya Nair") && TeamOrganizationRig.Btn(detail.View, "Delete team") is not null, "Teams: owner sees members and management");

            var member = TeamOrganizationRig.Make(settle: r => r.ClickAndWait("Design studio"), role: "member");
            check(TeamOrganizationRig.Shows(member.View, "member directory is visible") && TeamOrganizationRig.Btn(member.View, "Rename team") is null && TeamOrganizationRig.Btn(member.View, "Leave team") is not null, "Teams: a member sees no directory and can leave");

            var folder = TeamOrganizationRig.Make(settle: r => { r.ClickAndWait("Design studio"); r.ClickAndWait("New folder"); r.Type("Research"); r.ClickAndWait("Save"); });
            check(TeamOrganizationRig.Shows(folder.View, "Research") && folder.Service.Calls.Count == 1 && folder.Service.Calls[0].Action == TeamOrganizationAction.FolderCreate, "Teams: a new folder is sent once and listed");

            var lost = TeamOrganizationRig.Make(a => a.LoseReply = true, r => { r.ClickAndWait("Design studio"); r.ClickAndWait("New folder"); r.Type("Research"); r.ClickAndWait("Save"); });
            check(TeamOrganizationRig.Shows(lost.View, "Saved team request") && TeamOrganizationRig.Btn(lost.View, "Retry saved request") is not null, "Teams: a lost reply keeps a saved request");
            TeamOrganizationRig.Click(lost.View, "Retry saved request");
            TeamOrganizationRig.Until(() => !lost.View.Working && lost.Service.Calls.Count == 1);
            check(lost.Service.Calls.Count == 1 && !TeamOrganizationRig.Shows(lost.View, "Saved team request"), "Teams: retry reuses the same request id and clears it");
        }
        finally { TeamOrganizationRig.Reset(); }
    }
}
