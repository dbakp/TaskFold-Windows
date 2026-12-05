using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Taskfold.App.Preview;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>Preview screens (fixture data only) for the organize dialogs.</summary>
public static class OrganizePreviews
{
    static AppHost Host() => Fixtures.OrganizeHost(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-organize-" + Environment.ProcessId));
    static JsonObject Project(AppHost host, string name) => host.Rows("projects").First(p => p.StrOr("name") == name);
    static Window Frame(Control content, double width, double height) => new() { Width = width, Height = height, Content = content, CanResize = false };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("project-editor", () => { var h = Host(); return Frame(new ProjectEditorView(Project(h, "Website relaunch")), 480, 620); });
        yield return ("project-editor-new", () => { Host(); return Frame(new ProjectEditorView(OrganizeActions.NewProject()), 480, 620); });
        yield return ("project-editor-sub", () => { var h = Host(); return Frame(new ProjectEditorView(Project(h, "Copywriting")), 480, 620); });
        yield return ("filter-editor", () =>
        {
            var h = Host();
            var view = SavedView.FromRow(h.Rows("saved_views").First(v => v.StrOr("name") == "Errands this week"));
            return Frame(new FilterEditorView(view), 600, 780);
        });
        yield return ("filter-editor-error", () =>
        {
            Host();
            var editor = new FilterEditorView(OrganizeActions.NewFilter());
            editor.FindControl<TextBox>("NameBox")!.Text = "Waiting on others";
            var query = editor.FindControl<TextBox>("QueryBox")!;
            query.Text = "label:\"waitng\" AND p1";
            editor.Recompute();
            return Frame(editor, 600, 780);
        });
        yield return ("filter-editor-typing", () =>
        {
            Host();
            var editor = new FilterEditorView(OrganizeActions.NewFilter());
            var query = editor.FindControl<TextBox>("QueryBox")!;
            query.Text = "open AND #web"; query.CaretIndex = query.Text.Length;
            editor.Recompute();
            return Frame(editor, 600, 780);
        });
        yield return ("label-editor", () => { var h = Host(); return Frame(new LabelEditorView(h.Rows("labels").First(l => l.StrOr("name") == "errand")), 440, 400); });
        yield return ("manage-sections", () => { var h = Host(); return Frame(new ManageSectionsView(Project(h, "Website relaunch")), 440, 560); });
        yield return ("archived-projects", () => { Host(); return Frame(new ArchivedProjectsView(), 520, 560); });
        yield return ("share", () => { var h = Host(); return Frame(new ShareView(Project(h, "Website relaunch"), new PreviewCollaboration()), 500, 600); });
        yield return ("share-unavailable", () => { var h = Host(); return Frame(new ShareView(Project(h, "Website relaunch"), new UnavailableCollaboration()), 500, 600); });
        yield return ("invitations", () => { Host(); return Frame(new InvitationsView(new PreviewCollaboration()), 480, 460); });
        yield return ("confirm-delete-project", () =>
        {
            var h = Host(); var p = Project(h, "Website relaunch");
            var plan = ProjectDeletion.Plan(p, h.Rows("tasks"), h.Rows("sections"), h.Rows("projects"), h.Rows("favorites"));
            return Frame(new ConfirmDialog("Delete “Website relaunch”?", plan.Describe(), "Delete Project"), 440, 230);
        });
        yield return ("confirm-delete-label", () =>
        {
            var h = Host(); var l = h.Rows("labels").First(x => x.StrOr("name") == "errand");
            var plan = LabelDeletion.Plan(l, h.Rows("tasks"), h.Rows("labels").ToList(), h.Rows("favorites"));
            return Frame(new ConfirmDialog("Delete the label “errand”?", plan.Describe(), "Delete Label"), 440, 200);
        });
    }

    /// <summary>In-memory members for the preview only.</summary>
    sealed class PreviewCollaboration : ICollaboration
    {
        public bool Available => true;
        public string UnavailableReason => "";
        public Task<IReadOnlyList<ShareMember>> MembersAsync(string projectId, CancellationToken cancel = default) => Task.FromResult<IReadOnlyList<ShareMember>>(
        [
            new("o", "Avery Lindqvist", "avery@example.com", ShareRole.Owner, ShareStatus.Accepted, IsYou: true),
            new("m1", "Noor Haddad", "noor@example.com", ShareRole.Editor, ShareStatus.Accepted),
            new("m2", "Tomas Reyes", "tomas@example.com", ShareRole.Viewer, ShareStatus.Accepted),
            new("m3", "", "sam@example.com", ShareRole.Editor, ShareStatus.Pending),
        ]);
        public Task<IReadOnlyList<ProjectInvitation>> InvitationsAsync(CancellationToken cancel = default) => Task.FromResult<IReadOnlyList<ProjectInvitation>>(
            [new("i1", "p1", "Kitchen renovation", "Noor Haddad"), new("i2", "p2", "Band rehearsals", "Tomas Reyes")]);
        public Task<ShareResult> InviteAsync(string projectId, string email, ShareRole role, CancellationToken cancel = default) => Task.FromResult(ShareResult.Success);
        public Task<ShareResult> ChangeRoleAsync(string projectId, string memberId, ShareRole role, CancellationToken cancel = default) => Task.FromResult(ShareResult.Success);
        public Task<ShareResult> RemoveAsync(string projectId, string memberId, CancellationToken cancel = default) => Task.FromResult(ShareResult.Success);
        public Task<ShareResult> LeaveAsync(string projectId, CancellationToken cancel = default) => Task.FromResult(ShareResult.Success);
        public Task<ShareResult> RespondAsync(string invitationId, bool accept, CancellationToken cancel = default) => Task.FromResult(ShareResult.Success);
    }
}
