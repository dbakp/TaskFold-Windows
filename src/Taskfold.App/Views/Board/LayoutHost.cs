using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Calendar;
using Taskfold.Core;

namespace Taskfold.App.Views.Board;

/// <summary>Chooses the board or calendar layout of a list scope (the <c>Shell.Layout</c> seam); null means the plain list.</summary>
public static class LayoutHost
{
    public static Control? Build(ShellModel model)
    {
        if (model.Section.Kind != SectionKind.Scope || model.Section.Scope is not { } scope) return null;
        var host = model.Host;
        // The model's own View can lag one step behind while navigating, so read the stored setting.
        var settings = ViewPreferences.Read(scope, host.Rows("saved_views").ToList(), host.Rows("view_preferences").ToList());
        ViewOptions.ViewOptionCommands.Sync();
        return settings.Layout switch
        {
            TaskLayout.Board => new BoardView(model, scope, settings),
            TaskLayout.Calendar => CalendarLayout(model, scope, settings),
            _ => null,
        };
    }

    static Control CalendarLayout(ShellModel model, TaskScope scope, ViewPreferences.Settings settings)
    {
        var defaults = scope.Kind == TaskScopeKind.Project ? new JsonObject { ["project_id"] = scope.Id } : null;
        return new CalendarSection(model.Host, () => ScopeTasks.For(model, scope, settings, includeChildren: true), ScopeTasks.Title(model, scope), defaults);
    }
}

/// <summary>The tasks a list scope holds, read the way the list does but flattened (the board and the calendar do their own grouping).</summary>
internal static class ScopeTasks
{
    public static List<ListSection> Sections(ShellModel model, TaskScope scope, ViewPreferences.Settings settings)
    {
        var source = model.Source();
        var query = model.Query(scope);
        query.IncludeCompleted = settings.IncludeCompleted || scope.Kind == TaskScopeKind.Completed;
        query.Priority = settings.PriorityFilter;
        query.Sort = settings.SortBy;
        var today = model.Host.Today;
        try
        {
            return scope.Kind switch
            {
                TaskScopeKind.Today => TaskLists.Today(source, query, new List<string>()),
                TaskScopeKind.Upcoming => TaskLists.Upcoming(source, query, today),
                TaskScopeKind.Project => TaskLists.Project(source, query, scope.Id),
                TaskScopeKind.Label => TaskLists.Label(source, query, scope.Id),
                TaskScopeKind.Saved => TaskLists.SavedFilter(source, query, scope.Id, settings.Grouping),
                TaskScopeKind.Inbox => [new ListSection("inbox", "", TaskLists.Inbox(source, query))],
                _ => TaskLists.Flat(source, query),
            };
        }
        catch (Exception) { return []; }
    }

    public static List<JsonObject> For(ShellModel model, TaskScope scope, ViewPreferences.Settings settings, bool includeChildren = false)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = Sections(model, scope, settings).SelectMany(s => s.Tasks).Where(t => seen.Add(t.Id())).ToList();
        if (includeChildren) return all;
        var ids = all.Select(t => t.Id()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all.Where(t => t.Str("parent_id") is not { Length: > 0 } p || !ids.Contains(p)).ToList();
    }

    public static string Title(ShellModel model, TaskScope scope)
    {
        var host = model.Host;
        return scope.Kind switch
        {
            TaskScopeKind.Project => host.Find("projects", scope.Id)?.StrOr("name") ?? "Project",
            TaskScopeKind.Label => "#" + (host.Find("labels", scope.Id)?.StrOr("name") ?? "label"),
            TaskScopeKind.Saved => host.Find("saved_views", scope.Id)?.StrOr("name") ?? "Filter",
            _ => scope.Title,
        };
    }
}
