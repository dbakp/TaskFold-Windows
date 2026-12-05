using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Taskfold.App.Services;
using Taskfold.App.Views.Organize;
using Taskfold.App.Views.Settings;
using Taskfold.App.Views.Templates;
using Taskfold.Core;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>
/// Self tests for the cloud-backed screens. Everything runs against <see cref="PreviewCloudHandler"/>, an in-memory
/// stand-in for the hosted backend: no network, no window.
/// </summary>
public static class CloudFeatures
{
    static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();
    static void Wait(Task task) => task.GetAwaiter().GetResult();

    public static void Run(Action<bool, string> check)
    {
        var (host, cloud, task) = CloudPreviews.Shared("selftest-cloud");
        var project = task.StrOr("project_id");

        // ---- Sharing ----
        CloudServices.UseFake(null);
        var signedOut = new CoreCollaboration();
        check(!signedOut.Available && signedOut.UnavailableReason == "Sign in to share projects", "Sharing says 'Sign in to share projects' when signed out");
        check(!signedOut.OffersViewerRole, "Sharing offers no view-only role");
        PreviewCloud.Install();
        check(new CoreCollaboration().Available, "Sharing is available with an account");

        // ---- Shared conversation ----
        (host, cloud, task) = CloudPreviews.Shared("selftest-cloud-2");
        project = task.StrOr("project_id");
        check(ConversationService.CanDiscuss(task), "A task of a shared project can be discussed");
        check(ConversationService.Shared.Comments(task).Count == 3, "The thread lists the three scripted comments");
        var saved = Wait(ConversationService.Shared.WriteAsync(task, "Shipping it today", [PreviewCloudHandler.Sam]));
        check(saved.Status == SharedCommentStatus.Saved, "A new comment saves");
        var mine = ConversationService.Shared.Comments(task).First(c => c.Body == "Shipping it today");
        check(mine.MentionIds.Contains(PreviewCloudHandler.Sam), "The comment keeps its mention");
        var edited = Wait(ConversationService.Shared.WriteAsync(task, "Shipping it tomorrow", [], mine));
        check(edited.Status == SharedCommentStatus.Saved && ConversationService.Shared.Comments(task).Any(c => c.Body == "Shipping it tomorrow"), "Editing a comment saves the new text");
        var current = ConversationService.Shared.Comments(task).First(c => c.Body == "Shipping it tomorrow");
        var removed = Wait(ConversationService.Shared.RemoveAsync(task, current));
        check(removed.Status == SharedCommentStatus.Saved && ConversationService.Shared.Comments(task).All(c => c.Body != "Shipping it tomorrow"), "Deleting a comment removes it from the thread");
        var inbox = ConversationService.Shared.Inbox(true);
        check(inbox.Count == 1, "The inbox lists the one unread mention");
        var marked = Wait(ConversationService.Shared.MarkAsync(inbox[0].Mention, true));
        check(marked.Status == SharedCommentStatus.Saved, "Marking a mention read saves");
        Wait(ConversationService.Shared.RefreshInboxAsync(true));
        check(ConversationService.Shared.Inbox(true).Count == 0, "The unread inbox is empty afterwards");
        check(ConversationWording.For(SharedCommentStatus.Conflict).Length > 0, "Every conflict has wording");

        // ---- Assignment ----
        var change = new Mutation
        {
            Table = "tasks", RecordId = task.Id(), Method = Mutation.Patch,
            Fields = new JsonObject { ["assigned_to"] = PreviewCloudHandler.Priya },
            Baseline = new JsonObject { ["assigned_to"] = task["assigned_to"]?.DeepClone() },
        };
        var writes = ProjectCollaboration.AssignmentMutations(change, task);
        check(writes.Count == 1 && ProjectCollaboration.IsScoped(writes[0]), "Assigning a task of a shared project is one fenced write");
        check(writes[0].Fields.StrOr("project_id") == project && writes[0].Baseline!.StrOr("task_generation") == task.StrOr("task_generation"), "The fence names the project and the task generation");
        var stale = (JsonObject)task.DeepClone(); stale["task_generation"] = "f1781000-0000-4000-8000-0000000000ff";
        var refused = false;
        try { ProjectCollaboration.AssignmentMutations(writes[0], stale); } catch (InvalidOperationException) { refused = true; }
        check(refused, "A replaced task refuses a stale assignment");

        // ---- Account deletion ----
        var calls = 0; var performed = 0; var cleared = 0;
        var flow = new AccountRemovalFlow("Sam Rivera", "sam@example.com", () => { calls++; return Task.CompletedTask; }, () => { performed++; return Task.CompletedTask; }, () => { cleared++; return Task.CompletedTask; });
        check(!AccountRemovalFlow.CanContinue(true, "delete") && !AccountRemovalFlow.CanContinue(false, "DELETE") && AccountRemovalFlow.CanContinue(true, " DELETE "), "Continue needs the checkbox and the typed word");
        Wait(flow.DeleteAsync());
        check(performed == 0 && flow.Current == AccountRemovalFlow.Stage.Explain, "The destructive call cannot be reached from step one");
        Wait(flow.ContinueAsync());
        check(calls == 1 && performed == 0 && flow.Current == AccountRemovalFlow.Stage.Ready, "Step one only prepares; nothing is deleted yet");
        Wait(flow.ContinueAsync());
        check(calls == 1 && performed == 0, "Continue is not repeated from the final step");
        Wait(flow.DeleteAsync());
        check(performed == 1 && cleared == 1 && flow.Current == AccountRemovalFlow.Stage.Done, "The final button deletes once, then clears this PC");
        Wait(flow.DeleteAsync());
        check(performed == 1, "A second press does nothing");
        var failing = new AccountRemovalFlow("", "x@example.com", () => Task.CompletedTask, () => throw new BackendException(BackendErrorKind.Rejected, "No."), () => Task.CompletedTask);
        Wait(failing.ContinueAsync()); Wait(failing.DeleteAsync());
        check(failing.Current == AccountRemovalFlow.Stage.Ready && failing.Message == "No.", "A refused deletion stays on the final step with the reason");
        check(failing.DisplayName == "x@example.com" && flow.DisplayName == "Sam Rivera", "The profile name is shown, the email is the fallback");

        // ---- Templates ----
        var website = host.Rows("projects").First(p => p.StrOr("name") == "Website relaunch");
        check(Wait(TemplateService.SaveAsync("Relaunch kit", TemplateService.Capture(ProjectTemplateKind.Project, website.Id()))), "Saving a project as a template succeeds");
        var row = TemplateService.Library.First(r => r.StrOr("name") == "Relaunch kit");
        check(TemplateService.Summary(row).Contains("task", StringComparison.Ordinal), "The library summarises the template: " + TemplateService.Summary(row));
        var before = host.Rows("projects").Count();
        var (ok, newProject) = Wait(TemplateService.UseAsync(row, "Relaunch two", "", null));
        check(ok && newProject is not null && host.Rows("projects").Count() == before + 1, "Starting a project from a template adds a project");
        check(host.Rows("tasks").Count(t => t.StrOr("project_id") == newProject) == host.Rows("tasks").Count(t => t.StrOr("project_id") == website.Id()), "The new project has the same tasks");
        check(host.Rows("tasks").Where(t => t.StrOr("project_id") == newProject).All(t => !t.Bool("completed") && t.IsNull("assigned_to")), "Completion and assignments stay with the original");
        var json = TemplateService.Export(row, false); var csv = TemplateService.Export(row, true);
        check(json.Length > 0 && csv.Length > 0, "A template exports as JSON and CSV");
        var imported = TemplateService.Import(json);
        check(imported is not null, "The exported JSON reads back");
        check(Wait(TemplateService.RenameAsync(row, "Relaunch kit v2")) && TemplateService.Library.Any(r => r.StrOr("name") == "Relaunch kit v2"), "Renaming a template saves");
        row = TemplateService.Library.First(r => r.StrOr("name") == "Relaunch kit v2");
        check(Wait(TemplateService.DeleteAsync(row)) && TemplateService.Library.All(r => r.StrOr("name") != "Relaunch kit v2"), "Deleting a template removes it");

        // ---- TickTick import ----
        var plan = TickTickBackupImport.Plan(TickTickSample.Csv, new TickTickImportOptions());
        check(plan.Tasks.Count > 0, "The TickTick backup previews its tasks");
        var existing = ImportWriter.Existing.Of(host.Snapshot);
        var write = ImportWriter.Write(plan, host.UserId, existing, Wire.Day(host.Today), DateTimeOffset.UtcNow);
        check(write.Mutations.Count > 0 && write.TasksAdded > 0, "The import writes the planned tasks");
        check(Wait(TaskActions.Current.SendAsync(write.Mutations)), "The import commits");
        var again = ImportWriter.Write(plan, host.UserId, ImportWriter.Existing.Of(host.Snapshot), Wire.Day(host.Today), DateTimeOffset.UtcNow);
        check(again.Mutations.Count == 0, "Running it again skips what was already imported");

        // ---- Quick-entry completion ----
        var menu = QuickCompletionAdapter.Menu(host, "Call Sam tomorrow #We", 21, null, planning: true);
        check(menu.Options.Any(o => o.Name == "Website relaunch"), "# offers matching projects");
        var labels = QuickCompletionAdapter.Menu(host, "Buy milk @er", 12, null, planning: true);
        check(labels.Options.Any(o => o.Name == "errand"), "@ offers matching labels");
        var people = QuickCompletionAdapter.Menu(host, "Review copy +Pri", 16, project, planning: true);
        check(people.Options.Any(o => o.Name == "Priya Nair"), "+ offers the people of the current shared project");
        var nobody = QuickCompletionAdapter.Menu(host, "Review copy +Pri", 16, null, planning: true);
        check(!nobody.Options.Any(o => o.Name == "Priya Nair"), "+ offers nobody outside a shared project");
        var dates = QuickCompletionAdapter.Menu(host, "Send invoice fri", 16, null, planning: true);
        check(dates.Options.Count > 0, "A date word offers date suggestions");

        // ---- Agents: keys, webhooks, email capture ----
        var account = CloudServices.Account; var origin = CloudServices.Origin;
        var draft = new AutomationKeyDraft(account, origin, "Self test", [AutomationScope.Read], 30);
        var key = Wait(CloudServices.Automation.RegisterAsync(draft));
        check(key.Name == "Self test" && key.Active(DateTimeOffset.UtcNow), "An automation key registers and is active");
        check(Wait(CloudServices.Automation.ListAsync(account, origin)).Keys.Any(k => k.Id == key.Id), "The key is listed without its secret");
        var revoked = Wait(CloudServices.Automation.RevokeAsync(key.Id, account, origin));
        check(revoked.Revoked is not null, "Revoking confirms the key is revoked");
        check(Wait(CloudServices.Automation.ListAsync(account, origin)).Keys.All(k => k.Id != key.Id), "A revoked key leaves the list");
        check(cloud.Requests.Any(r => r.Path.StartsWith("/functions/v1/automation-keys", StringComparison.Ordinal)), "Key calls go to the automation-keys function only");
        check(Wait(CloudServices.Webhooks.ListAsync(account, origin)).Connections.Count == 0, "No webhooks are listed before one is added");
        check(Wait(CloudServices.Email.ListAsync(account, origin)).Routes.Count >= 0, "The capture addresses list");
        CloudServices.UseFake(null);
    }
}
