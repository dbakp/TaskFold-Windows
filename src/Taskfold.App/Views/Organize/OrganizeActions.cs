using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>Reads and writes of the organize screens. Every write goes through <see cref="TaskActions"/>.</summary>
static class OrganizeActions
{
    static AppHost Host => AppHost.Current;
    static TaskActions Actions => TaskActions.Current;

    public static string UserId => Host.UserId;
    public static bool IsOwner(JsonObject project) => project.StrOr("user_id") == UserId || project.StrOr("user_id").Length == 0;

    public static List<JsonObject> Projects => Host.Rows("projects").ToList();
    public static List<JsonObject> Sections(string projectId) => OrganizationOrder.Sorted(Host.Rows("sections").Where(s => s.StrOr("project_id") == projectId));
    public static IReadOnlyList<JsonObject> FavoriteRows => Host.Rows("favorites");

    public static bool IsFavorite(TaskScope scope) => Taskfold.Core.Favorites.IsFavorite(scope, FavoriteRows);

    // ---- New rows ----

    public static JsonObject NewProject(string? parent = null)
    {
        var all = Projects;
        var row = new JsonObject
        {
            ["id"] = Rec.NewId(), ["user_id"] = UserId, ["name"] = "", ["color"] = "#e31e4b",
            ["order_index"] = all.Select(p => p.Int("order_index")).DefaultIfEmpty(-1).Max() + 1,
        };
        if (parent is not null) row["parent_id"] = parent;
        return row;
    }

    public static JsonObject NewLabel() => new() { ["id"] = Rec.NewId(), ["user_id"] = UserId, ["name"] = "", ["color"] = "#8b5cf6" };

    public static SavedView NewFilter() => SavedView.Create(UserId, Host.Rows("saved_views"));

    // ---- Writes ----

    /// <summary>Saves a project (and its favorite state). Returns the reason it could not be saved, or null.</summary>
    public static async Task<string?> SaveProjectAsync(JsonObject edited, bool favorite)
    {
        edited["name"] = edited.StrOr("name").Trim();
        var existing = Host.Find("projects", edited.Id());
        if (ProjectTree.Validate(edited, existing, UserId, Projects) is { } error) return error;
        var isNew = existing is null;
        if (!await Actions.SaveRowAsync("projects", edited)) return "That change could not be saved.";
        var scope = TaskScope.Project(edited.Id());
        if (IsFavorite(scope) != favorite) await Actions.SendAsync([Taskfold.Core.Favorites.Toggle(scope, UserId, FavoriteRows)]);
        Shell.Toast?.Invoke(isNew ? "Added project" : "Saved project");
        if (isNew) Shell.Go(ShellSection.Of(scope));
        return null;
    }

    public static async Task<string?> SaveLabelAsync(JsonObject edited)
    {
        edited["name"] = edited.StrOr("name").Trim();
        if (edited.StrOr("name").Length == 0) return "Give the label a name.";
        var duplicate = Host.Rows("labels").FirstOrDefault(l => l.Id() != edited.Id() && string.Equals(l.StrOr("name"), edited.StrOr("name"), StringComparison.CurrentCultureIgnoreCase));
        if (duplicate is not null) return "A label with this name already exists.";
        var isNew = Host.Find("labels", edited.Id()) is null;
        if (!await Actions.SaveRowAsync("labels", edited)) return "That change could not be saved.";
        Shell.Toast?.Invoke(isNew ? "Added label" : "Saved label");
        if (isNew) Shell.Go(ShellSection.Of(TaskScope.Label(edited.Id())));
        return null;
    }

    public static async Task<string?> SaveFilterAsync(SavedView view, bool favorite)
    {
        if (!view.CanSave) return view.NameFailure ?? "Give the filter a name.";
        view.Name = view.TrimmedName;
        var held = Host.Rows("saved_views");
        var isNew = !held.Any(r => r.Id() == view.Id);
        if (view.Save(held) is { } mutation && !await Actions.SendAsync([mutation])) return "That change could not be saved.";
        var scope = TaskScope.Saved(view.Id);
        if (IsFavorite(scope) != favorite) await Actions.SendAsync([Taskfold.Core.Favorites.Toggle(scope, UserId, FavoriteRows)]);
        Shell.Toast?.Invoke(isNew ? "Added filter" : "Saved filter");
        if (isNew) Shell.Go(ShellSection.Of(scope));
        return null;
    }

    public static async Task DeleteFilterAsync(string id)
    {
        if (await Actions.SendAsync(SavedView.Delete(id, FavoriteRows))) Shell.Toast?.Invoke("Deleted filter");
        LeaveIf(TaskScope.Saved(id));
    }

    public static async Task DeleteProjectAsync(JsonObject project, ProjectDeletion plan)
    {
        if (await Actions.RunAsync(plan.Edits, "Deleted project", OrganizeEdits.Inverse(plan.Edits))) LeaveIf(TaskScope.Project(project.Id()));
    }

    public static async Task DeleteLabelAsync(JsonObject label, LabelDeletion plan)
    {
        if (await Actions.RunAsync(plan.Edits, "Deleted label", OrganizeEdits.Inverse(plan.Edits))) LeaveIf(TaskScope.Label(label.Id()));
    }

    public static async Task SetArchivedAsync(JsonObject project, bool archived)
    {
        if (ProjectArchive.Set(project, archived) is not { } edit) return;
        var next = project.Clone(); next["is_archived"] = archived;
        if (ProjectTree.Validate(next, project, UserId, Projects) is { } error) { Shell.Toast?.Invoke(error); return; }
        if (await Actions.RunAsync([edit], archived ? "Archived project" : "Restored project", OrganizeEdits.Inverse([edit])) && archived) LeaveIf(TaskScope.Project(project.Id()));
    }

    public static async Task ToggleFavoriteAsync(TaskScope scope)
    {
        var was = IsFavorite(scope);
        if (await Actions.SendAsync([Taskfold.Core.Favorites.Toggle(scope, UserId, FavoriteRows)])) Shell.Toast?.Invoke(was ? "Removed from Favorites" : "Added to Favorites");
    }

    /// <summary>Moves a project one place among its siblings (-1 up, 1 down).</summary>
    public static async Task ShiftProjectAsync(string id, int distance)
    {
        try
        {
            var mutations = new ProjectTree.Ordering(Projects).Shift(id, distance);
            if (mutations.Count > 0) await Actions.SendAsync(mutations);
        }
        catch (StaleListException e) { Shell.Toast?.Invoke(e.Message); }
    }

    /// <summary>Moves a saved filter one place in the sidebar.</summary>
    public static async Task ShiftFilterAsync(string id, int distance)
    {
        var rows = OrganizationOrder.Sorted(Host.Rows("saved_views"));
        var ids = rows.Select(r => r.Id()).ToList();
        var index = ids.IndexOf(id); var next = index + distance;
        if (index < 0 || next < 0 || next >= ids.Count) return;
        (ids[index], ids[next]) = (ids[next], ids[index]);
        try { var mutations = OrganizationOrder.Order("saved_views", rows, ids); if (mutations.Count > 0) await Actions.SendAsync(mutations); }
        catch (StaleListException e) { Shell.Toast?.Invoke(e.Message); }
    }

    public static async Task AddSectionAsync(string projectId, string name)
    {
        var row = SectionPlans.Create(UserId, projectId, name, Host.Rows("sections"));
        await Actions.SaveRowAsync("sections", row);
    }

    public static Task<bool> RenameSectionAsync(JsonObject section, string name)
    {
        var edited = section.Clone(); edited["name"] = name.Trim();
        return Actions.SaveRowAsync("sections", edited);
    }

    public static Task<bool> MoveSectionAsync(string projectId, string id, int distance)
    {
        var rows = Sections(projectId);
        var ids = SectionPlans.Moved(rows, projectId, id, distance);
        try { var mutations = OrganizationOrder.Order("sections", rows, ids, projectId); return mutations.Count == 0 ? Task.FromResult(true) : Actions.SendAsync(mutations); }
        catch (StaleListException e) { Shell.Toast?.Invoke(e.Message); return Task.FromResult(false); }
    }

    public static async Task DeleteSectionAsync(JsonObject section)
    {
        var edits = SectionPlans.Delete(section, Host.Rows("tasks"));
        await Actions.RunAsync(edits, "Deleted section", OrganizeEdits.Inverse(edits));
    }

    // ---- Reads for the editors ----

    public static ListSource Source() => new()
    {
        Tasks = Host.Rows("tasks").ToList(), Projects = Projects, Sections = Host.Rows("sections").ToList(), Labels = Host.Rows("labels").ToList(),
        SavedViews = Host.Rows("saved_views").ToList(), ViewOrders = Host.Rows("view_orders").ToList(), UserId = UserId,
    };

    public static FilterContext FilterContext() => new()
    {
        Projects = Projects, Sections = Host.Rows("sections").ToList(), Labels = Host.Rows("labels").ToList(), UserId = UserId, Collaborators = [],
    };

    public static int OpenTaskCount(string projectId) => Host.Rows("tasks").Count(t => t.StrOr("project_id") == projectId && !t.Bool("completed") && !t.Bool("is_heading"));

    /// <summary>After an item was removed or archived, leave its list if it is the one on screen.</summary>
    static void LeaveIf(TaskScope scope)
    {
        if (Shell.Model?.Scope == scope) Shell.Go(ShellSection.Of(TaskScope.Today));
    }
}
