using System.Linq;
using Taskfold.App.Services;
using Taskfold.App.Views.Daily;
using Taskfold.App.Views.Drag;
using Taskfold.Core;

namespace Taskfold.App.Features;

/// <summary>
/// The commands that stand in for dragging: Plan Into the Ring (Ctrl+P on Today, where it takes the key from Print), Fix Overbooked Day,
/// and moving a favorite up or down in the sidebar.
/// </summary>
public static class DragPlanFeature
{
    static TaskScope? Scope => Shell.Model?.Scope;
    static bool OnToday => Scope is { Kind: TaskScopeKind.Today };

    public static void Register()
    {
        // Ctrl+P opens the tray and, with it open, closes it again; "Done Planning" is the menu's way of the second.
        Shell.Add("plan.ring", "Plan Into the Ring", "Plan", "Ctrl+P", () => TodayHeaderView.SetTray(), () => OnToday);
        Shell.Add("plan.ring.done", "Done Planning", "Plan", null, () => TodayHeaderView.SetTray(false), () => OnToday && TodayHeaderView.TrayShown);
        Shell.Add("plan.fix", "Fix Overbooked Day", "Plan", null, () => _ = TaskDropActions.Current.FixOverbookedAsync(), () => OnToday && TodayHeaderView.Current?.FixTasks().Count > 0);
        // Ctrl+P is Print everywhere else: Plan Into the Ring comes first so it wins on Today (it is disabled elsewhere, which hands the key to Print).
        if (Shell.Commands.Find(c => c.Id == "plan.ring") is { } command) { Shell.Commands.Remove(command); Shell.Commands.Insert(0, command); }

        Shell.Add("favorite.moveup", "Move Favorite Up", "View", null, () => _ = MoveFavorite(-1), () => CanMove(-1));
        Shell.Add("favorite.movedown", "Move Favorite Down", "View", null, () => _ = MoveFavorite(1), () => CanMove(1));
    }

    static (string[] Ids, int Index) Position()
    {
        if (Scope is not { } scope) return ([], -1);
        var ids = Favorites.Sorted(AppHost.Current.Rows("favorites")).Select(f => f.Id()).ToArray();
        return (ids, System.Array.IndexOf(ids, scope.PreferenceKey));
    }

    static bool CanMove(int distance)
    {
        var (ids, index) = Position();
        return index >= 0 && index + distance >= 0 && index + distance < ids.Length;
    }

    static System.Threading.Tasks.Task MoveFavorite(int distance)
    {
        var (ids, index) = Position();
        if (!CanMove(distance)) return System.Threading.Tasks.Task.CompletedTask;
        var before = distance < 0 ? ids[index - 1] : ids.ElementAtOrDefault(index + 2);
        return TaskDropActions.Current.ReorderSidebarAsync("favorites", ids[index], before);
    }
}
