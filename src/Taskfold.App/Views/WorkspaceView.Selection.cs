using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>What the Task menu's commands act on: the rows selected in the list, else the task open in a card (a Board card, a Calendar chip).</summary>
public partial class WorkspaceView
{
    /// <summary>The tasks the Task-menu commands apply to now.</summary>
    internal IReadOnlyList<JsonObject> CommandTargets()
    {
        if (SectionHost.Content is Board.BoardView board && board.SelectedTasks.Count > 0) return board.SelectedTasks;
        if (Selected.Count > 0 && TaskList.IsEffectivelyVisible) return Selected.Select(r => r.Record).ToList();
        return _openTask is { } id && _host.Find("tasks", id) is { } open ? [open] : [];
    }

    /// <summary>Runs a change on <see cref="CommandTargets"/>, keeping the list selection through the rebuild (as the list's own keys do).</summary>
    internal Task RunOnTargets(Func<IReadOnlyList<JsonObject>, Task> run)
        => Taskfold.App.Platform.UiGuard.Run(() =>
        {
            var targets = CommandTargets();
            if (targets.Count == 0) return Task.CompletedTask;
            Remember();
            return run(targets);
        }, "TaskCommand");

    /// <summary>"Move to project…": a menu of Inbox and the projects for the selected tasks, under the selected row (or in the middle of the window).</summary>
    internal void OpenMoveMenu()
    {
        var targets = CommandTargets();
        if (targets.Count == 0) return;
        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        MenuItem Dest(string name, string? id)
            => new() { Header = name, Command = new Relay(async () => await RunOnTargets(t => _actions.MoveAsync(t, id))) };
        menu.Items.Add(Dest("Inbox", null));
        foreach (var p in OrganizationOrder.Sorted(_host.Rows("projects").Where(p => !p.Bool("is_archived")))) menu.Items.Add(Dest(p.StrOr("name"), p.Id()));
        Control anchor = Selected.FirstOrDefault() is { } row && TaskList.ContainerFromItem(row) is Control container ? container : this;
        menu.Open(anchor);
    }
}
