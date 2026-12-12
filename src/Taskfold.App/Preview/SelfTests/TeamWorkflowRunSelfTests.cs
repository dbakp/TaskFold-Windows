using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>Self test of the shared workflow run: choosing a destination, reviewing what is created, the acknowledgement, creating once, and a lost reply with its safe retry.</summary>
public static class TeamWorkflowRunSelfTests
{
    static void Accept(TeamWorkflowRunRig rig)
    {
        var box = rig.View.GetLogicalDescendants().OfType<CheckBox>().FirstOrDefault();
        if (box is not null) { box.IsChecked = true; Dispatcher.UIThread.RunJobs(); }
    }

    public static void Run(Action<bool, string> check)
    {
        var flags = TeamFeatureFlags.Current;
        try
        {
            TeamFeatureFlags.Current = new TeamFeatureFlags { TeamsEnabled = true };

            var rig = TeamWorkflowRunRig.Make(settle: r => r.ChooseTeam());
            check(TeamWorkflowRunRig.Btn(rig.View, "Review workflow") is not null, "shared workflow: the destination can be reviewed once a team is chosen");
            rig.ClickAndWait("Review workflow");
            check(TeamWorkflowRunRig.Shows(rig.View, "What will be created") && rig.Service.Sent.Count == 0, "shared workflow: the review shows the contents and sends nothing");
            check(TeamWorkflowRunRig.Btn(rig.View, "Create workflow") is null, "shared workflow: creating needs the acknowledgement");
            Accept(rig);
            rig.ClickAndWait("Create workflow");
            check(rig.Service.Sent.Count == 1 && TeamWorkflowRunRig.Shows(rig.View, "Workflow created"), "shared workflow: a confirmed run is sent once and reported");
            check(rig.Secrets.Values.Count == 0, "shared workflow: nothing stays saved after a confirmed run");

            var lost = TeamWorkflowRunRig.Make(arrange: r => r.Service.LoseReply = true, settle: r => { r.ChooseTeam(); r.ClickAndWait("Review workflow"); Accept(r); r.ClickAndWait("Create workflow"); });
            check(TeamWorkflowRunRig.Shows(lost.View, "Saved workflow") && lost.Secrets.Values.Count == 1, "shared workflow: a lost reply keeps the original request saved");
            lost.ClickAndWait("Retry original request");
            lost.ClickAndWait("Confirm original request");
            check(lost.Service.Sent.Count == 2 && lost.Service.Sent[0].Id == lost.Service.Sent[1].Id && lost.Service.Applied.Count == 1 && lost.Secrets.Values.Count == 0, "shared workflow: the retry resends the same request and clears it");

            var task = TeamWorkflowRunRig.Make(project: false, settle: r => r.ChooseTeam());
            check(TeamWorkflowRunRig.Shows(task.View, "Project") && TeamWorkflowRunRig.Btn(task.View, "Review workflow") is null, "shared workflow: a task template needs a destination project first");
        }
        catch (Exception e) { check(false, "shared workflow: self test failed with " + e.GetType().Name + ": " + e.Message); }
        finally { TeamWorkflowRunRig.Reset(); TeamFeatureFlags.Current = flags; }
    }
}
