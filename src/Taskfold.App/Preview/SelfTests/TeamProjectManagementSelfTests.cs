using System;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Self test of team project management: the list and a project, creating, renaming, archiving with a review, moving, member access, a lost reply and its safe retry, and a member's read-only view.</summary>
public static class TeamProjectManagementSelfTests
{
    public static void Run(Action<bool, string> check)
    {
        var flags = TeamFeatureFlags.Current;
        try
        {
            TeamFeatureFlags.Current = new TeamFeatureFlags { TeamsEnabled = true };
            const string P = "team projects: ";

            var list = TeamProjectRig.Make();
            check(TeamProjectRig.Shows(list.View, "Reading room") && TeamProjectRig.Shows(list.View, "Design workshop") && TeamProjectRig.Btn(list.View, "New project") is not null, P + "the list shows the projects and a manager can start one");

            var detail = TeamProjectRig.Make(settle: r => r.ClickAndWait("Reading room"));
            check(TeamProjectRig.Shows(detail.View, "Your access: Manager") && TeamProjectRig.Shows(detail.View, "Organize project") && TeamProjectRig.Shows(detail.View, "Project access"), P + "a project opens with its access and organize section");
            check(TeamProjectRig.Shows(detail.View, "Task editing isn’t available in this preview."), P + "task editing is stated as unavailable");

            var create = TeamProjectRig.Make(settle: r => { r.ClickAndWait("New project"); r.Type("Field guide"); });
            check(create.Service.Calls.Count == 0 && TeamProjectRig.Btn(create.View, "Create") is not null, P + "a new project asks first and sends nothing yet");
            create.ClickAndWait("Create");
            check(create.Service.Calls.Count == 1 && create.Service.IdByName("Field guide") is not null && create.Changed == 1 && create.Secrets.Values.Count == 0, P + "a confirmed project is created once and the request is cleared");

            var rename = TeamProjectRig.Make(settle: r => { r.ClickAndWait("Reading room"); r.ClickAndWait("Rename project"); r.Type("Quiet room"); r.ClickAndWait("Confirm"); });
            check(rename.Service.IdByName("Quiet room") is not null && rename.Service.IdByName("Reading room") is null, P + "renaming changes the project name");

            var archive = TeamProjectRig.Make(settle: r => { r.ClickAndWait("Design workshop"); r.ClickAndWait("Archive project"); });
            check(TeamProjectRig.Shows(archive.View, "Review project branch") && archive.Service.Calls.Count == 0, P + "archiving shows the branch review first");
            archive.ClickAndWait("Confirm");
            check(archive.Service.IsArchived(FakeTeamProjectService.Workshop), P + "a confirmed archive archives the project");

            var move = TeamProjectRig.Make(settle: r => { r.ClickAndWait("Reference shelf"); r.ClickAndWait("Move project"); });
            check(TeamProjectRig.Shows(move.View, "Team level") && TeamProjectRig.Shows(move.View, "Projects you manage"), P + "the move picker offers destinations");
            move.ClickAndWait("Team level");
            check(TeamProjectRig.Shows(move.View, "Review project branch") && move.Service.Calls.Count == 0, P + "choosing a destination reviews the branch before moving");
            move.ClickAndWait("Confirm");
            check(move.Service.ParentOf(FakeTeamProjectService.Shelf) is null, P + "a confirmed move changes the parent");

            var access = TeamProjectRig.Make(settle: r => { r.ClickAndWait("Reading room"); r.ClickAndWait("Change access"); });
            check(TeamProjectRig.Shows(access.View, FakeTeamProjectService.Person(FakeTeamProjectService.Member)) && TeamProjectRig.Btn(access.View, "Confirm") is null, P + "changing access names the member and waits for a different role");
            access.ClickAndWait("Editor");
            check(TeamProjectRig.Btn(access.View, "Confirm") is not null && access.Service.Calls.Count == 0, P + "choosing a role enables confirm and sends nothing yet");
            access.ClickAndWait("Confirm");
            check(access.Service.GrantOf(FakeTeamProjectService.Reading, FakeTeamProjectService.Member) == "editor", P + "a confirmed change sets the member's project role");

            var lost = TeamProjectRig.Make(arrange: r => r.Service.LoseReply = true, settle: r => { r.ClickAndWait("New project"); r.Type("Field guide"); r.ClickAndWait("Create"); });
            check(TeamProjectRig.Shows(lost.View, "Saved project request") && lost.Secrets.Values.Count == 1, P + "a lost reply keeps the request saved on the device");
            lost.ClickAndWait("Retry saved request");
            check(lost.Service.Names.Count == 5 && lost.Secrets.Values.Count == 0 && TeamProjectRig.Btn(lost.View, "Retry saved request") is null, P + "the retry applies the change once and clears the saved request");

            var member = TeamProjectRig.Make(actor: FakeTeamProjectService.Member);
            check(TeamProjectRig.Shows(member.View, "Design workshop") && TeamProjectRig.Btn(member.View, "New project") is not null, P + "a member sees the projects they can access");
            member.ClickAndWait("Design workshop");
            check(TeamProjectRig.Btn(member.View, "Rename project") is null && !TeamProjectRig.Shows(member.View, "Project access"), P + "a member cannot manage the project");

            var off = TeamProjectRig.Make(arrange: r => r.Service.Unavailable = true);
            check(TeamProjectRig.Shows(off.View, TeamMessages.Unavailable), P + "an unavailable workspace shows the gate-off message");
        }
        catch (Exception e) { check(false, "team projects: self test failed with " + e.GetType().Name + ": " + e.Message); }
        finally { TeamProjectRig.Reset(); TeamFeatureFlags.Current = flags; }
    }
}
