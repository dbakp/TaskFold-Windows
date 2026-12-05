using System.Linq;
using System.Text.Json.Nodes;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Organize;
using Taskfold.Core;

namespace Taskfold.App.Features;

/// <summary>
/// Registers the Organize commands with the shell: projects (new, edit, delete, archive, share, reorder), sections, labels,
/// saved filters and favorites. Commands that act on "the current list" read <see cref="Shell.Model"/>'s scope.
/// </summary>
public static class OrganizeFeature
{
    static TaskScope? Scope => Shell.Model?.Scope;
    static AppHost Host => AppHost.Current;

    static JsonObject? Project => Scope is { Kind: TaskScopeKind.Project } s ? Host.Find("projects", s.Id) : null;
    static JsonObject? Label => Scope is { Kind: TaskScopeKind.Label } s ? Host.Find("labels", s.Id) : null;
    static JsonObject? Filter => Scope is { Kind: TaskScopeKind.Saved } s ? Host.Find("saved_views", s.Id) : null;

    static bool CanShift(int distance) => Project is { } p && new ProjectTree.Ordering(OrganizeActions.Projects).CanShift(p.Id(), distance);

    public static void Register()
    {
        // Projects
        Shell.Add("project.new", "New Project…", "File", "Ctrl+Shift+N", () => _ = OrganizeDialogs.ProjectEditorAsync(OrganizeActions.NewProject()));
        Shell.Add("project.newsub", "New Subproject…", "View", null, () => { if (Project is { } p) _ = OrganizeDialogs.ProjectEditorAsync(OrganizeActions.NewProject(p.Id())); }, () => Project is not null);
        Shell.Add("project.edit", "Edit Project…", "View", null, () => { if (Project is { } p) _ = OrganizeDialogs.ProjectEditorAsync(p); }, () => Project is not null, true);
        Shell.Add("project.delete", "Delete Project…", "View", null, () => { if (Project is { } p) _ = OrganizeDialogs.ConfirmDeleteProjectAsync(p); }, () => Project is { } p && OrganizeActions.IsOwner(p));
        Shell.Add("project.archive", "Archive Project", "View", null, () => { if (Project is { } p) _ = OrganizeActions.SetArchivedAsync(p, true); }, () => Project is { } p && OrganizeActions.IsOwner(p));
        Shell.Add("project.archived", "Archived Projects…", "File", null, () => _ = OrganizeDialogs.ArchivedProjectsAsync());
        Shell.Add("project.unarchive", "Restore Archived Project…", "", null, () => _ = OrganizeDialogs.ArchivedProjectsAsync());
        Shell.Add("project.share", "Share Project…", "View", null, ShareProject, () => Project is not null);
        Shell.Add("project.invitations", "Project Invitations…", "File", null, () => _ = OrganizeDialogs.InvitationsAsync());
        Shell.Add("project.moveup", "Move Project Up", "View", null, () => { if (Project is { } p) _ = OrganizeActions.ShiftProjectAsync(p.Id(), -1); }, () => CanShift(-1));
        Shell.Add("project.movedown", "Move Project Down", "View", null, () => { if (Project is { } p) _ = OrganizeActions.ShiftProjectAsync(p.Id(), 1); }, () => CanShift(1));

        // Sections (of the current project)
        Shell.Add("section.new", "New Section…", "File", "Ctrl+Alt+N", NewSection, () => Project is not null);
        Shell.Add("section.manage", "Manage Sections…", "View", null, ManageSections, () => Project is not null);
        Shell.Add("section.edit", "Edit Sections…", "", null, ManageSections, () => Project is not null);
        Shell.Add("section.delete", "Delete Sections…", "", null, ManageSections, () => Project is not null);
        Shell.Add("section.reorder", "Reorder Sections…", "", null, ManageSections, () => Project is not null);

        // Labels
        Shell.Add("label.new", "New Label…", "File", null, () => _ = OrganizeDialogs.LabelEditorAsync(OrganizeActions.NewLabel()));
        Shell.Add("label.edit", "Edit Label…", "View", null, () => { if (Label is { } l) _ = OrganizeDialogs.LabelEditorAsync(l); }, () => Label is not null);
        Shell.Add("label.delete", "Delete Label…", "View", null, () => { if (Label is { } l) _ = OrganizeDialogs.ConfirmDeleteLabelAsync(l); }, () => Label is not null);

        // Saved filters
        Shell.Add("filter.new", "New Filter…", "File", null, () => _ = OrganizeDialogs.FilterEditorAsync(OrganizeActions.NewFilter()));
        Shell.Add("filter.edit", "Edit Filter…", "View", null, () => { if (Filter is { } f) _ = OrganizeDialogs.FilterEditorAsync(SavedView.FromRow(f)); }, () => Filter is not null);
        Shell.Add("filter.delete", "Delete Filter…", "View", null, () => { if (Filter is { } f) _ = OrganizeDialogs.ConfirmDeleteFilterAsync(f.Id(), f.StrOr("name")); }, () => Filter is not null);
        Shell.Add("filter.moveup", "Move Filter Up", "View", null, () => { if (Filter is { } f) _ = OrganizeActions.ShiftFilterAsync(f.Id(), -1); }, () => Filter is not null);
        Shell.Add("filter.movedown", "Move Filter Down", "View", null, () => { if (Filter is { } f) _ = OrganizeActions.ShiftFilterAsync(f.Id(), 1); }, () => Filter is not null);

        // Favorites (any list)
        Shell.Add("favorite.toggle", "Add or Remove Favorite", "View", null, () => { if (Scope is { } s) _ = OrganizeActions.ToggleFavoriteAsync(s); }, () => Scope is not null);
    }

    static void ShareProject()
    {
        if (Project is not { } project) return;
        if (Host.Mode == AccountMode.Local) { Shell.Toast?.Invoke("Sign in to share projects."); return; }
        _ = OrganizeDialogs.ShareAsync(project);
    }

    static async void NewSection()
    {
        if (Project is not { } project) return;
        if (await PromptDialog.AskAsync("New Section", "Section name", "Add Section") is { } name) await OrganizeActions.AddSectionAsync(project.Id(), name);
    }

    static void ManageSections()
    {
        if (Project is { } project) _ = OrganizeDialogs.ManageSectionsAsync(project);
    }
}
