using System;
using System.Linq;
using Taskfold.App.Platform;
using Taskfold.App.Views;
using Taskfold.App.Views.Daily;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The jump list plan on real data, the tray tooltip and flyout header, and the extra <c>taskfold://</c> routes.</summary>
internal static class PlatformSelfTests
{
    public static void Run()
    {
        Group("platform", JumpListData);
        Group("platform", TrayTexts);
        Group("platform", Routes);
        Group("platform", MaximizedTitleBar);
    }

    static void MaximizedTitleBar()
    {
        // A maximized window's client area is the monitor's work area, so the 48 px title bar and caption buttons start at its top edge.
        var work = new PixelRect(0, 0, 1920, 1032);
        Check(MaximizedFrame.ClientRect(true, false, work) == work, "maximized, the client area is the work area and starts at y 0");
        Check(MaximizedFrame.ClientRect(true, false, new PixelRect(-1920, 0, 0, 1080)) == new PixelRect(-1920, 0, 0, 1080), "a monitor left of the primary one is filled exactly");
        Check(MaximizedFrame.ClientRect(false, false, work) is null, "a normal window keeps the default calculation");
        Check(MaximizedFrame.ClientRect(true, true, work) is null, "a minimized window keeps the default calculation");
        Check(MaximizedFrame.ClientRect(true, false, new PixelRect(0, 0, 0, 0)) is null, "an empty work area is ignored");
        // An auto-hide taskbar leaves one pixel so the pointer can still reveal it.
        var full = new PixelRect(0, 0, 1920, 1080);
        Check(MaximizedFrame.ClientRect(true, false, full, MaximizedFrame.Edges.Bottom) == new PixelRect(0, 0, 1920, 1079), "an auto-hide taskbar at the bottom leaves 1 px");
        Check(MaximizedFrame.ClientRect(true, false, full, MaximizedFrame.Edges.Left | MaximizedFrame.Edges.Top) == new PixelRect(1, 1, 1920, 1080), "auto-hide edges on the left and top each leave 1 px");
        Check(MaximizedFrame.ClientRect(true, false, full, MaximizedFrame.Edges.None) == full, "no auto-hide taskbar fills the monitor");
        Check(MaximizedFrame.ClientRect(false, false, full, MaximizedFrame.Edges.Bottom) is null, "a normal window ignores auto-hide");
    }

    static void JumpListData()
    {
        var host = Filled();
        var plan = JumpList.PlanFor(host);
        Check(plan.Tasks.Select(t => t.Title).SequenceEqual(["New task", "Today", "Inbox", "Upcoming", "Search", "Focus"]), "the jump list offers New task, Today, Inbox, Upcoming, Search and Focus");
        var projects = plan.Groups.SingleOrDefault(g => g.Title == "Projects");
        Check(projects is { Items.Count: > 0 and <= JumpListPlan.MaxProjects }, "the fixture's projects fill the Projects group");
        var names = host.Rows("projects").Select(p => p.StrOr("name")).ToHashSet();
        Check(projects!.Items.All(i => names.Contains(i.Title)), "every entry is a real project name");
        Check(projects.Items.All(i => LaunchRouter.Plan([i.Arguments]).Actions.Single().Kind == LaunchActionKind.OpenProject), "every project entry routes to its project");
        // On Windows a refresh would write the fixture's projects to the real taskbar jump list, so it is only checked elsewhere.
        if (!OperatingSystem.IsWindows()) Check(!JumpList.Refresh(host), "off Windows refreshing writes nothing and does not throw");
    }

    static void TrayTexts()
    {
        var host = Filled(Fixtures.AddDaily);
        var focus = FocusService.Instance;
        focus.EnsureAttached();
        var idle = TrayData.Now(host, DateTimeOffset.Now);
        var tip = TrayTitle.Tooltip(idle, "7 left today", true);
        Check(tip.Length <= TrayTitle.TooltipLimit && tip.StartsWith("Taskfold", StringComparison.Ordinal), "the idle tooltip fits 127 characters");
        Check(TrayTitle.Header(idle) is null || TrayTitle.Header(idle)!.Length > 0, "the idle header is a line or nothing");

        var task = host.Rows("tasks").First(t => t.StrOr("title") == "Review homepage copy");
        Check(Wait(focus.StartAsync(task.Id(), 45, false)), "a focus session starts");
        var running = TrayData.Now(host, DateTimeOffset.Now);
        Check(running.Kind == NowNextItem.ItemKind.Focus, "a running session is what the tray shows");
        var focused = TrayTitle.Tooltip(running, "7 left today", true);
        Check(focused.Contains("Review homepage copy") && focused.Contains("m ·") && focused.Length <= TrayTitle.TooltipLimit, "the tooltip names the focused task and the time left");
        Check(TrayTitle.Header(running)!.StartsWith("Focusing on Review homepage copy", StringComparison.Ordinal), "the flyout header names the focused task");
        Check(!TrayTitle.Tooltip(running, "7 left today", false).Contains("Review"), "with the setting off the tooltip is just the count");

        var flyout = new TrayFlyout(); flyout.Show(); Pump();
        Check(HasText(flyout, "Focusing on Review homepage copy"), "the open flyout shows the focus line under the date");
        Check(ButtonNamed(flyout, "Open focus") is not null && ButtonNamed(flyout, "Done") is not null && ButtonNamed(flyout, "Tomorrow") is not null, "while focusing the flyout offers Done, Open focus and Tomorrow");
        Close(flyout);
        Wait(focus.FinishAsync());

        var idleFlyout = new TrayFlyout(); idleFlyout.Show(); Pump();
        var next = TrayData.Now(host, DateTimeOffset.Now).Next;
        Check(next is not null && ButtonNamed(idleFlyout, "Focus") is not null, "with nothing running the flyout offers Focus for the next task");
        if (next is not null && ButtonNamed(idleFlyout, "Tomorrow") is { } tomorrow)
        {
            Click(tomorrow); Until(() => Planned(host, next.TaskId) != Wire.Day(host.Today));
            Check(Planned(host, next.TaskId) == Wire.Day(host.Today.AddDays(1)), "Tomorrow moves the next task to tomorrow");
        }
        Close(idleFlyout);
    }

    static string Planned(Taskfold.App.Services.AppHost host, string id) => host.Find("tasks", id) is { } t ? CivilDay.PlannedDay(t, host.ZoneId) : "";

    static void Routes()
    {
        string[] links = ["search", "all", "calendar", "focus", "invitations", "label/l1", "view/v1"];
        LaunchActionKind[] kinds = [LaunchActionKind.Search, LaunchActionKind.GoAll, LaunchActionKind.GoCalendar, LaunchActionKind.OpenFocus, LaunchActionKind.OpenInvitations, LaunchActionKind.OpenLabel, LaunchActionKind.OpenView];
        for (var i = 0; i < links.Length; i++)
        {
            var plan = LaunchRouter.Plan(["taskfold://" + links[i]]);
            Check(plan.ShowWindow && plan.Actions.Count == 1 && plan.Actions[0].Kind == kinds[i], $"taskfold://{links[i]} routes to {kinds[i]}");
        }
    }
}
