using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Drag;

/// <summary>
/// What a drop writes. Every pointer handler (list rows, board cards, the sidebar, the day ring, the subtask list) ends in one of these
/// calls, which build the plan with the Core arithmetic (<see cref="TaskDrops"/>, <see cref="RingPlanning"/>) and commit it as one undoable
/// action. The self test calls the same methods, so "task X dropped at position N of group G" is exercised without a pointer.
/// </summary>
public sealed class TaskDropActions
{
    readonly AppHost _host;
    readonly TaskActions _actions;

    public TaskDropActions(AppHost host, TaskActions actions) { _host = host; _actions = actions; }

    /// <summary>The actions of the running app.</summary>
    public static TaskDropActions Current => new(AppHost.Current, TaskActions.Current);

    static void Tell(string? text) { if (!string.IsNullOrEmpty(text)) Shell.Toast?.Invoke(text); }

    /// <summary>Drops tasks into a list at a slot (reorder, move to a day, move to a section, plan for This Evening).</summary>
    public async Task<DropPlan> DropInListAsync(IReadOnlyList<string> ids, DropSlot slot, IReadOnlyDictionary<string, IReadOnlyList<string>> visible)
    {
        var plan = TaskDrops.Plan(new DropRequest
        {
            Ids = ids, Slot = slot, Tasks = _host.Rows("tasks").ToList(), ViewOrders = _host.Rows("view_orders").ToList(), Visible = visible,
            Account = _host.UserId, Today = Wire.Day(_host.Today), Zone = _host.Zone,
        });
        if (plan.Error is not null) Tell(plan.Error);
        if (!plan.IsEmpty) await _actions.RunUndoableAsync(plan.Edits, plan.Label);
        return plan;
    }

    /// <summary>Drops tasks on a sidebar destination (Today, Upcoming, the Inbox, a project).</summary>
    public async Task<DropPlan> DropOnSidebarAsync(IReadOnlyList<string> ids, TaskDrops.SidebarDrop target)
    {
        var plan = TaskDrops.SidebarPlan(target, ids, _host.Rows("tasks").ToList(), _host.Zone);
        if (plan.Error is not null) Tell(plan.Error);
        if (!plan.IsEmpty) await _actions.RunUndoableAsync(plan.Edits, plan.Label);
        return plan;
    }

    /// <summary>The sidebar target a row stands for, or null when it takes no drops.</summary>
    public TaskDrops.SidebarDrop? SidebarTargetOf(TaskScope scope)
    {
        var name = scope.Kind == TaskScopeKind.Project ? _host.Find("projects", scope.Id)?.StrOr("name") ?? "" : "";
        var target = TaskDrops.SidebarTarget(scope, _host.Today, name);
        return target.Action == TaskDrops.SidebarAction.None ? null : target;
    }

    /// <summary>Drops tasks on Today's ring: plans them for today. False when none of them can be planned.</summary>
    public async Task<bool> PlanIntoTodayAsync(IEnumerable<string> ids)
    {
        if (RingPlanning.PlanIntoToday(ids, _host.Rows("tasks").ToList(), _host.Today, _host.Zone) is not { } plan) return false;
        return await _actions.RunUndoableAsync(plan.Edits, plan.Toast);
    }

    /// <summary>"Fix it…": moves what the day cannot hold to tomorrow. False when there is nothing to move.</summary>
    public async Task<bool> FixOverbookedAsync()
    {
        var tasks = _host.Rows("tasks").ToList();
        var ring = Daily.DailyServices.Ring(_host);
        var fix = RingPlanning.Fix(tasks, ring, _host.Today, _host.Zone);
        if (RingPlanning.FixOverbooked(fix, DateTimeOffset.Now, _host.Zone) is not { } plan) return false;
        return await _actions.RunUndoableAsync(plan.Edits, plan.Toast);
    }

    /// <summary>Drags a subtask to the place of a sibling.</summary>
    public async Task<bool> ReorderChildAsync(string id, string anchor)
    {
        var plan = TaskDrops.ReorderChild(_host.Rows("tasks").ToList(), id, anchor);
        if (plan.Error is not null) Tell(plan.Error);
        return !plan.IsEmpty && await _actions.RunUndoableAsync(plan.Edits, plan.Label);
    }

    /// <summary>The sidebar groups that can be reordered by drag.</summary>
    public static readonly string[] SidebarGroups = ["favorites", "projects", "filters"];

    /// <summary>Where a drag of one sidebar row over another would land: the row it goes in front of (null: the end). Invalid when the target is in another group or level.</summary>
    public (bool Valid, string? Before) SidebarDropBefore(string group, string dragged, string hovered, bool upperHalf)
    {
        switch (group)
        {
            case "projects": return new ProjectTree.Ordering(_host.Rows("projects").Where(p => !p.Bool("is_archived")).ToList()).DropBefore(dragged, hovered, upperHalf);
            case "favorites": case "filters":
            {
                var rows = group == "favorites" ? Favorites.Sorted(_host.Rows("favorites")) : OrganizationOrder.Sorted(_host.Rows("saved_views"));
                var ids = rows.Select(r => r.Id()).ToList();
                return ids.Contains(dragged) && ids.Contains(hovered) ? (true, SidebarOrder.DropBefore(ids, dragged, hovered, upperHalf)) : (false, null);
            }
            default: return (false, null);
        }
    }

    /// <summary>Drops a sidebar row of <paramref name="group"/> in front of another (null: at the end of its siblings).</summary>
    public async Task<bool> ReorderSidebarAsync(string group, string id, string? before)
    {
        try
        {
            List<Mutation> mutations;
            switch (group)
            {
                case "projects":
                    mutations = new ProjectTree.Ordering(_host.Rows("projects").Where(p => !p.Bool("is_archived")).ToList()).Move(id, before);
                    break;
                case "favorites":
                {
                    var rows = Favorites.Sorted(_host.Rows("favorites"));
                    mutations = OrganizationOrder.Order("favorites", rows, SidebarOrder.Moved(rows.Select(r => r.Id()).ToList(), id, before));
                    break;
                }
                case "filters":
                {
                    var rows = OrganizationOrder.Sorted(_host.Rows("saved_views"));
                    mutations = OrganizationOrder.Order("saved_views", rows, SidebarOrder.Moved(rows.Select(r => r.Id()).ToList(), id, before));
                    break;
                }
                default: return false;
            }
            return mutations.Count > 0 && await _actions.SendAsync(mutations);
        }
        catch (StaleListException e) { Tell(e.Message); return false; }
    }
}
