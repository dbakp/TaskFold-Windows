using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>Opens the organize dialogs and the confirmations that guard deletes.</summary>
static class OrganizeDialogs
{
    static AppHost Host => AppHost.Current;

    public static Task ProjectEditorAsync(JsonObject project) => Shell.ShowDialogAsync(new ProjectEditorView(project), project.Str("name") is { Length: > 0 } ? "Edit Project" : "New Project", 480, 620);
    public static Task LabelEditorAsync(JsonObject label) => Shell.ShowDialogAsync(new LabelEditorView(label), Host.Find("labels", label.Id()) is null ? "New Label" : "Edit Label", 440, 400);
    public static Task FilterEditorAsync(SavedView view) => Shell.ShowDialogAsync(new FilterEditorView(view), Host.Find("saved_views", view.Id) is null ? "New Filter" : "Edit Filter", 600, 780);
    public static Task ManageSectionsAsync(JsonObject project) => Shell.ShowDialogAsync(new ManageSectionsView(project), "Sections", 440, 560);
    public static Task ArchivedProjectsAsync() => Shell.ShowDialogAsync(new ArchivedProjectsView(), "Archived Projects", 520, 560);
    public static Task ShareAsync(JsonObject project) => Shell.ShowDialogAsync(new ShareView(project, CollaborationServices.Current), "Share Project", 500, 600);
    public static Task InvitationsAsync() => Shell.ShowDialogAsync(new InvitationsView(CollaborationServices.Current), "Project Invitations", 480, 460);

    /// <summary>Asks to delete a project, saying how many tasks move to the Inbox; deletes it when confirmed.</summary>
    public static async Task<bool> ConfirmDeleteProjectAsync(JsonObject project)
    {
        var plan = ProjectDeletion.Plan(project, Host.Rows("tasks"), Host.Rows("sections"), Host.Rows("projects"), Host.Rows("favorites"));
        var name = project.StrOr("name", "this project");
        if (!await ConfirmDialog.AskAsync($"Delete “{name}”?", plan.Describe(), "Delete Project")) return false;
        await OrganizeActions.DeleteProjectAsync(project, plan);
        return true;
    }

    public static async Task<bool> ConfirmDeleteLabelAsync(JsonObject label)
    {
        var plan = LabelDeletion.Plan(label, Host.Rows("tasks"), Host.Rows("labels").ToList(), Host.Rows("favorites"));
        if (!await ConfirmDialog.AskAsync($"Delete the label “{label.StrOr("name")}”?", plan.Describe(), "Delete Label")) return false;
        await OrganizeActions.DeleteLabelAsync(label, plan);
        return true;
    }

    public static async Task<bool> ConfirmDeleteFilterAsync(string id, string name)
    {
        if (!await ConfirmDialog.AskAsync($"Delete the filter “{name}”?", "Your tasks stay in place.", "Delete Filter")) return false;
        await OrganizeActions.DeleteFilterAsync(id);
        return true;
    }
}
