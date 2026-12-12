using System;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Self test of the team template library: listing, reading, publishing with a confirmation, a lost reply and its safe retry, and a member's read-only view.</summary>
public static class TeamTemplateLibrarySelfTests
{
    public static void Run(Action<bool, string> check)
    {
        var flags = TeamFeatureFlags.Current;
        try
        {
            TeamFeatureFlags.Current = new TeamFeatureFlags { TeamsEnabled = true };

            var list = TeamTemplateRig.Make();
            check(TeamTemplateRig.Shows(list.View, "Client onboarding") && TeamTemplateRig.Shows(list.View, "Weekly status note"), "team templates: the library lists its templates");
            check(TeamTemplateRig.Btn(list.View, "Publish a template") is not null, "team templates: a manager can publish");

            list.ClickAndWait("Client onboarding");
            check(TeamTemplateRig.Shows(list.View, "What it creates") && TeamTemplateRig.Btn(list.View, "Use in a shared workflow") is not null, "team templates: a template opens with what it creates");

            var publish = TeamTemplateRig.Make(settle: r => { r.ClickAndWait("Publish a template"); r.ClickAndWait("Publish to team"); });
            check(publish.Service.Sent == 0 && TeamTemplateRig.Btn(publish.View, "Confirm") is not null, "team templates: publishing asks first and sends nothing yet");
            publish.ClickAndWait("Confirm");
            check(publish.Service.Sent == 1 && publish.Service.Items.Count == 4, "team templates: a confirmed publish adds the template once");

            var lost = TeamTemplateRig.Make(arrange: r => r.Service.LoseReply = true, settle: r => { r.ClickAndWait("Publish a template"); r.ClickAndWait("Publish to team"); r.ClickAndWait("Confirm"); });
            check(TeamTemplateRig.Shows(lost.View, "A saved request is waiting") && lost.Secrets.Values.Count == 1, "team templates: a lost reply keeps the request saved on the device");
            lost.ClickAndWait("Retry");
            check(lost.Service.Items.Count == 4 && lost.Secrets.Values.Count == 0 && TeamTemplateRig.Btn(lost.View, "Retry") is null, "team templates: the retry applies the change once and clears the saved request");

            var member = TeamTemplateRig.Make(role: "member");
            check(TeamTemplateRig.Shows(member.View, "Client onboarding") && TeamTemplateRig.Btn(member.View, "Publish a template") is null, "team templates: a member can read but not publish");
        }
        catch (Exception e) { check(false, "team templates: self test failed with " + e.GetType().Name + ": " + e.Message); }
        finally { TeamTemplateRig.Reset(); TeamFeatureFlags.Current = flags; }
    }
}
