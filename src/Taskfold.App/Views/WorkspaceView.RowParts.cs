using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;

namespace Taskfold.App.Views;

/// <summary>The parts of a list row and of a list header: the date popover, the hover actions, "Reschedule" and "Add section".</summary>
public partial class WorkspaceView
{
    /// <summary>The date (or the time) of a row: opens the date popover under it.</summary>
    void OnRowDate(object? sender, RoutedEventArgs e)
    {
        if (sender is Control control && control.DataContext is TaskLine row) ShowRowDate(control, row);
        e.Handled = true;
    }

    /// <summary>The Schedule button of the hover actions.</summary>
    void OnRowSchedule(object? sender, RoutedEventArgs e)
    {
        if (sender is Control control && control.DataContext is TaskLine row) ShowRowDate(control, row);
        e.Handled = true;
    }

    /// <summary>The "…" button of the hover actions: the shared task menu for the row (its selection first, as a right click does).</summary>
    void OnRowMore(object? sender, RoutedEventArgs e)
    {
        if (sender is Control control && control.DataContext is TaskLine row && !MenuToggle.Swallow(control)) ShowRowMenu(control, row);
        e.Handled = true;
    }

    internal Flyout ShowRowDate(Control anchor, TaskLine row) => RowDatePopover.Show(anchor, _host, _actions, row.Record, Remember);

    internal ContextMenu ShowRowMenu(Control anchor, TaskLine row)
    {
        if (!Selected.Contains(row)) { TaskList.SelectedItems?.Clear(); TaskList.SelectedItems?.Add(row); }
        var menu = BuildTaskMenu(row);
        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        MenuToggle.Open(anchor, menu);
        return menu;
    }

    /// <summary>The first button of a row's hover actions ("Schedule") or the second ("More actions"); null while the row is not on screen.</summary>
    internal Button? RowAction(TaskLine row, int index)
        => TaskList.ContainerFromItem(row)?.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("rowAction")).ElementAtOrDefault(index);

    /// <summary>"Change date…" (the Task menu): the date popover for the one selected task, under its Schedule button.</summary>
    internal bool OpenDateForSelection()
    {
        if (Selected is not [{ } row] || row.IsHeading) return false;
        var anchor = (Control?)RowAction(row, 0) ?? TaskList.ContainerFromItem(row) ?? TaskList;
        ShowRowDate(anchor, row);
        return true;
    }

    /// <summary>Overdue's "Reschedule": Smart reschedule, which spreads the overdue tasks over the next working days.</summary>
    void OnHeaderReschedule(object? sender, RoutedEventArgs e)
    {
        Shell.Run("plan.reschedule");
        e.Handled = true;
    }

    /// <summary>A project section header's "Add section".</summary>
    void OnHeaderAddSection(object? sender, RoutedEventArgs e)
    {
        Shell.Run("section.new");
        e.Handled = true;
    }
}
