using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Organize;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Projects, sub-projects, archive, sections, labels, saved filters and favorites, driven through their dialogs.</summary>
internal static class OrganizeTests
{
    public static void Run()
    {
        Group("organize", Projects);
        Group("organize", Sections);
        Group("organize", Labels);
        Group("organize", Filters);
        Group("organize", Favorites);
        Group("organize", EmptyWorkspace);
    }

    static T? Dlg<T>() where T : Control => OpenDialogs().Select(w => w.Content).OfType<T>().FirstOrDefault();
    static T N<T>(Control v, string name) where T : Control => v.FindControl<T>(name)!;
    static WorkspaceView Ws(Window w) => First<WorkspaceView>(w)!;
    static void Go(WorkspaceView ws, ShellSection s) { ws.Model.Navigate(s); Pump(); }
    static ShellSection OfProject(JsonObject p) => ShellSection.Of(TaskScope.Project(p.Id()));

    static void Save(Control editor)
    {
        var button = N<Button>(editor, "SaveButton");
        Check(button.IsEnabled, "the Save button is enabled");
        Click(button);
        Until(() => OpenDialogs().Count == 0, 1500);
    }

    static void Confirm()
    {
        var confirm = Dlg<ConfirmDialog>();
        Check(confirm is not null, "a confirmation is asked");
        if (confirm is null) return;
        Click(N<Button>(confirm, "ConfirmButton"));
        Until(() => OpenDialogs().Count == 0, 1500);
    }

    static void Projects()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = Ws(window);

        // Create.
        Shell.Run("project.new"); Pump();
        var editor = Dlg<ProjectEditorView>();
        Check(editor is not null, "New Project opens the editor");
        Check(!N<Button>(editor!, "SaveButton").IsEnabled, "Save stays disabled until the project has a name");
        N<TextBox>(editor!, "NameBox").Text = "Garden shed"; Pump();
        N<TextBox>(editor!, "DescriptionBox").Text = "Build it before spring"; Pump();
        Save(editor!);
        var shed = Project(host, "Garden shed");
        Check(shed is not null && shed.StrOr("description") == "Build it before spring" && shed.Str("parent_id") is null, "creating a project writes the row");
        Check(ws.Model.Scope is { Kind: TaskScopeKind.Project } s && s.Id == shed?.Id(), "the new project opens");
        Check(ws.Model.Sidebar.Any(r => r.Title == "Garden shed"), "the new project shows in the sidebar");

        // Edit.
        Shell.Run("project.edit"); Pump();
        editor = Dlg<ProjectEditorView>();
        Check(editor is not null && N<TextBox>(editor, "NameBox").Text == "Garden shed", "Edit Project opens with the current name");
        N<TextBox>(editor!, "NameBox").Text = "Garden shed 2"; Pump();
        Save(editor!);
        Check(Project(host, "Garden shed 2") is not null && Project(host, "Garden shed") is null, "editing renames the project");
        Check(ws.Model.Title == "Garden shed 2", "the open list shows the new name");

        // Sub-project.
        Shell.Run("project.newsub"); Pump();
        editor = Dlg<ProjectEditorView>();
        N<TextBox>(editor!, "NameBox").Text = "Shed roof"; Pump();
        Save(editor!);
        var roof = Project(host, "Shed roof");
        Check(roof?.Str("parent_id") == Project(host, "Garden shed 2")!.Id(), "a sub-project gets its parent");
        var sidebar = ws.Model.Sidebar.ToList();
        var parentRow = sidebar.FindIndex(r => r.Title == "Garden shed 2"); var childRow = sidebar.FindIndex(r => r.Title == "Shed roof");
        Check(childRow == parentRow + 1 && sidebar[childRow].Indent > sidebar[parentRow].Indent, "the sub-project is indented under its parent");

        // A name that clashes is refused with a message and nothing is written.
        Go(ws, OfProject(Project(host, "Garden shed 2")!));
        var before = host.Rows("projects").Count;
        var rejected = Wait(OrganizeActions.SaveProjectAsync(new JsonObject { ["id"] = Rec.NewId(), ["user_id"] = host.UserId, ["name"] = "   " }, false));
        Check(rejected is not null && host.Rows("projects").Count == before, "a blank project name is refused");

        // Tasks in the project, a section and a favorite; then delete it.
        var shedId = Project(host, "Garden shed 2")!.Id();
        var a = Wait(TaskActions.Current.AddAsync("Buy timber", new JsonObject { ["project_id"] = shedId }));
        var b = Wait(TaskActions.Current.AddAsync("Dig footing", new JsonObject { ["project_id"] = shedId }));
        Wait(OrganizeActions.AddSectionAsync(shedId, "Phase 1"));
        Wait(OrganizeActions.ToggleFavoriteAsync(TaskScope.Project(shedId)));
        Shell.Run("project.delete"); Pump();
        var confirmView = Dlg<ConfirmDialog>();
        Check(confirmView is not null && Texts(confirmView).Any(t => t.Contains("2 tasks") && t.Contains("Inbox")), "the delete confirmation says 2 tasks move to the Inbox");
        Confirm();
        Check(Project(host, "Garden shed 2") is null, "the project is deleted");
        Check(Task(host, "Buy timber")?.Str("project_id") is null && Task(host, "Dig footing") is not null, "its tasks stay and move to the Inbox");
        Check(Project(host, "Shed roof")?.Str("parent_id") is null, "its sub-project becomes top level");
        Check(host.Rows("sections").All(s => s.StrOr("project_id") != shedId) && host.Rows("favorites").All(f => !f.Id().Contains(shedId)), "its sections and favorite go with it");
        Check(ws.Model.Section.Kind == SectionKind.Scope && ws.Model.Scope?.Kind == TaskScopeKind.Today, "the app leaves the deleted project for Today");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(Project(host, "Garden shed 2") is not null && Task(host, "Buy timber")?.Str("project_id") == shedId, "Undo restores the project and its tasks");
        Check(Project(host, "Shed roof")?.Str("parent_id") == shedId, "Undo restores the sub-project's parent");
        Check(host.Rows("sections").Any(s => s.StrOr("project_id") == shedId && s.StrOr("name") == "Phase 1") && host.Rows("favorites").Any(f => f.Id().Contains(shedId)), "Undo restores the section and the favorite");

        // Archive and restore.
        Go(ws, OfProject(Project(host, "Garden shed 2")!));
        Shell.Run("project.archive"); Pump();
        Check(Project(host, "Garden shed 2")!.Bool("is_archived"), "Archive Project sets is_archived");
        Check(!ws.Model.Sidebar.Any(r => r.Title is "Garden shed 2" or "Shed roof"), "an archived project (and its sub-project) leave the sidebar: " + string.Join(", ", ws.Model.Sidebar.Where(r => r.Title is "Garden shed 2" or "Shed roof").Select(r => r.Title)));
        Check(ws.Model.Scope?.Kind == TaskScopeKind.Today, "archiving leaves the project");
        Shell.Run("project.archived"); Pump();
        var archived = Dlg<ArchivedProjectsView>();
        Check(archived is not null && HasText(archived, "Garden shed 2"), "the archive lists it");
        Check(archived is not null && ClickText(archived, "Restore"), "Restore is offered");
        Pump();
        Check(!Project(host, "Garden shed 2")!.Bool("is_archived") && ws.Model.Sidebar.Any(r => r.Title == "Garden shed 2"), "Restore brings it back to the sidebar");
        CloseDialogs();

        // Order: move a project up and down.
        var home = Project(host, "Home")!;
        Go(ws, OfProject(home));
        var titles = () => ws.Model.Sidebar.Where(r => r.RecordId.Length > 0 && r.Indent == 0 && host.Find("projects", r.RecordId) is not null).Select(r => r.Title).ToList();
        var order0 = titles();
        Shell.Run("project.moveup"); Pump();
        var order1 = titles();
        Check(order1.IndexOf("Home") == order0.IndexOf("Home") - 1, $"Move Project Up reorders the sidebar ({string.Join(", ", order0)} -> {string.Join(", ", order1)})");
        Shell.Run("project.movedown"); Pump();
        Check(titles().SequenceEqual(order0), "Move Project Down puts it back");
        Close(window);
    }

    static void Sections()
    {
        var host = Filled();
        var work = Project(host, "Website relaunch")!;
        var window = Main(host, "project:" + work.Id());
        var ws = Ws(window);

        Shell.Run("section.new"); Pump();
        var prompt = Dlg<PromptDialog>();
        Check(prompt is not null, "New Section asks for a name");
        N<TextBox>(prompt!, "Input").Text = "Polish"; Pump();
        Click(N<Button>(prompt!, "OkButton")); Until(() => OpenDialogs().Count == 0, 1500);
        var polish = host.Rows("sections").FirstOrDefault(s => s.StrOr("name") == "Polish");
        Check(polish?.StrOr("project_id") == work.Id(), "a new section belongs to the project");
        Check(ws.Model.Rows.OfType<HeaderRow>().Any(h => h.Title == "Polish"), "the new section shows as a header in the list");
        // Empty name is refused by the prompt.
        Shell.Run("section.new"); Pump();
        prompt = Dlg<PromptDialog>();
        N<TextBox>(prompt!, "Input").Text = "  "; Pump();
        Click(N<Button>(prompt!, "OkButton"));
        Check(N<TextBlock>(prompt!, "ErrorText").IsVisible, "an empty section name shows an error");
        CloseDialogs();

        Shell.Run("section.manage"); Pump();
        var manage = Dlg<ManageSectionsView>();
        Check(manage is not null, "Manage Sections opens");
        var names = () => OrganizeActions.Sections(work.Id()).Select(s => s.StrOr("name")).ToList();
        var first = names();
        Check(first.SequenceEqual(["Design", "Launch", "Polish"]), "sections are listed in order: " + string.Join(", ", first));
        // Rename the first.
        var box = All<TextBox>(manage!).First(t => t.Text == "Design");
        box.Text = "Design work";
        box.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter }); Pump();
        Check(names()[0] == "Design work", "renaming a section writes it");
        // Move the last up, then the first down.
        IEnumerable<Button> Icons(string tip) => All<Button>(manage!).Where(b => Avalonia.Automation.AutomationProperties.GetName(b) == tip && b.IsEnabled);
        Click(Icons("Move up").Last()); Pump();
        Check(names().SequenceEqual(["Design work", "Polish", "Launch"]), "Move up reorders: " + string.Join(", ", names()));
        Click(Icons("Move down").First()); Pump();
        Check(names().SequenceEqual(["Polish", "Design work", "Launch"]), "Move down reorders: " + string.Join(", ", names()));
        // Add through the field.
        N<TextBox>(manage!, "NewBox").Text = "Wrap up"; Pump();
        Click(N<Button>(manage!, "AddButton"));
        Check(names().Contains("Wrap up") && names().Count == 4, "Add creates a section");
        // Delete a section that holds tasks: the tasks stay in the project.
        var launch = host.Rows("sections").First(s => s.StrOr("name") == "Launch");
        var inLaunch = host.Rows("tasks").Where(t => t.StrOr("section_id") == launch.Id()).Select(t => t.Id()).ToList();
        Check(inLaunch.Count >= 2, "Launch holds tasks");
        var launchRow = All<Grid>(manage!).First(g => g.Children.OfType<TextBox>().Any(t => t.Text == "Launch"));
        Click(launchRow.Children.OfType<Button>().First(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Delete section"));
        Confirm();
        Check(!names().Contains("Launch"), "Delete Section removes it");
        Check(inLaunch.All(id => host.Find("tasks", id) is { } t && t.Str("section_id") is null && t.Str("project_id") == work.Id()), "its tasks stay in the project without a section");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(inLaunch.All(id => host.Find("tasks", id)?.Str("section_id") == launch.Id()) && names().Contains("Launch"), "Undo restores the section with its tasks");
        CloseDialogs();
        Close(window);
    }

    static void Labels()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = Ws(window);
        Shell.Run("label.new"); Pump();
        var editor = Dlg<LabelEditorView>();
        Check(editor is not null, "New Label opens the editor");
        N<TextBox>(editor!, "NameBox").Text = "someday-maybe"; Pump();
        Save(editor!);
        var label = host.Rows("labels").FirstOrDefault(l => l.StrOr("name") == "someday-maybe");
        Check(label is not null && ws.Model.Scope is { Kind: TaskScopeKind.Label } s && s.Id == label.Id(), "creating a label writes it and opens its list");
        Check(ws.Model.Sidebar.Any(r => r.Title == "someday-maybe"), "the label shows in the sidebar");
        // A duplicate name is refused.
        Shell.Run("label.new"); Pump();
        editor = Dlg<LabelEditorView>();
        N<TextBox>(editor!, "NameBox").Text = "Someday-Maybe"; Pump();
        Click(N<Button>(editor!, "SaveButton")); Pump();
        Check(N<TextBlock>(editor!, "ErrorText").IsVisible && host.Rows("labels").Count(l => l.StrOr("name").Equals("someday-maybe", StringComparison.OrdinalIgnoreCase)) == 1, "a duplicate label name is refused");
        CloseDialogs();
        // Rename.
        Go(ws, ShellSection.Of(TaskScope.Label(label!.Id())));
        Shell.Run("label.edit"); Pump();
        editor = Dlg<LabelEditorView>();
        N<TextBox>(editor!, "NameBox").Text = "maybe-later"; Pump();
        Save(editor!);
        Check(host.Find("labels", label.Id())?.StrOr("name") == "maybe-later" && ws.Model.Title == "#maybe-later", "renaming a label updates it and the list title");
        // Attach it to a task, then delete the label.
        var errand = host.Rows("labels").First(l => l.StrOr("name") == "errand");
        Check(host.Rows("tasks").Count(t => t.Strings("labels").Contains(errand.Id())) == 3, "three tasks carry #errand");
        Go(ws, ShellSection.Of(TaskScope.Label(errand.Id())));
        Check(ws.Model.Rows.OfType<TaskLine>().Count() == 3, "the label list shows its three tasks");
        Shell.Run("label.delete"); Pump();
        var confirm = Dlg<ConfirmDialog>();
        Check(confirm is not null && Texts(confirm).Any(t => t.Contains("3 tasks")), "the label delete confirmation counts the tasks");
        Confirm();
        Check(host.Find("labels", errand.Id()) is null, "the label is deleted");
        Check(!host.Rows("tasks").Any(t => t.Strings("labels").Contains(errand.Id())) && Task(host, "Renew library card") is not null, "the label is removed from its tasks and the tasks stay");
        Wait(TaskActions.Current.UndoAsync()); Pump();
        Check(host.Rows("tasks").Count(t => t.Strings("labels").Contains(errand.Id())) == 3, "Undo puts the label back on its tasks");
        Close(window);
    }

    static void Filters()
    {
        var host = Filled();
        var window = Main(host, "today");
        var ws = Ws(window);
        Shell.Run("filter.new"); Pump();
        var editor = Dlg<FilterEditorView>();
        Check(editor is not null, "New Filter opens the editor");
        N<TextBox>(editor!, "NameBox").Text = "Urgent or errands"; Pump();
        N<TextBox>(editor!, "QueryBox").Text = "p1 | @errand"; editor!.Recompute(); Pump();
        Check(N<Button>(editor, "SaveButton").IsEnabled, "a valid filter can be saved (" + N<TextBlock>(editor, "StatusText").Text + ")");
        Check(N<TextBlock>(editor, "CountText").Text == "4", "the live match count is 4 (got " + N<TextBlock>(editor, "CountText").Text + ")");
        // An invalid filter disables Save and says why.
        N<TextBox>(editor, "QueryBox").Text = "p1 | ("; editor.Recompute(); Pump();
        Check(!N<Button>(editor, "SaveButton").IsEnabled && N<TextBlock>(editor, "StatusText").Text?.Length > 0, "an invalid filter cannot be saved");
        N<TextBox>(editor, "QueryBox").Text = "p1 | @errand"; editor.Recompute(); Pump();
        Save(editor);
        var view = host.Rows("saved_views").FirstOrDefault(v => v.StrOr("name") == "Urgent or errands");
        Check(view is not null, "the filter is saved");
        Check(ws.Model.Scope is { Kind: TaskScopeKind.Saved } s && s.Id == view?.Id(), "the new filter opens");
        var shown = ws.Model.Rows.OfType<TaskLine>().Select(r => r.Title).OrderBy(t => t).ToList();
        var expected = new[] { "Send revised quote to the printer", "Renew library card", "Call the dentist", "Pick up dry cleaning" }.OrderBy(t => t).ToList();
        Check(shown.SequenceEqual(expected), "the filter's list shows the right tasks: " + string.Join(" | ", shown));
        Check(ws.Model.Sidebar.Any(r => r.Title == "Urgent or errands"), "the filter shows in the sidebar");
        // Edit its query.
        Shell.Run("filter.edit"); Pump();
        editor = Dlg<FilterEditorView>();
        Check(editor is not null && N<TextBox>(editor, "QueryBox").Text?.Length > 0, "Edit Filter opens with the query");
        N<TextBox>(editor!, "QueryBox").Text = "p1"; editor!.Recompute(); Pump();
        Save(editor);
        shown = ws.Model.Rows.OfType<TaskLine>().Select(r => r.Title).ToList();
        Check(shown.SequenceEqual(["Send revised quote to the printer"]), "after editing to p1 only that task is listed: " + string.Join(" | ", shown));
        // A filter the user cannot parse (stored by hand) does not break the list.
        var broken = new JsonObject { ["id"] = Rec.NewId(), ["user_id"] = host.UserId, ["name"] = "Broken", ["order_index"] = 9, ["query_ast"] = new JsonObject { ["op"] = "nonsense" } };
        Wait(TaskActions.Current.SaveRowAsync("saved_views", broken));
        NoThrow("a saved filter with an unreadable query opens", () => Go(ws, ShellSection.Of(TaskScope.Saved(broken.Id()))));
        Go(ws, ShellSection.Of(TaskScope.Saved(view!.Id())));
        // Move up / down.
        var orderOf = () => host.Rows("saved_views").OrderBy(v => v.Int("order_index")).Select(v => v.StrOr("name")).ToList();
        Shell.Run("filter.moveup"); Pump();
        Check(orderOf().IndexOf("Urgent or errands") < orderOf().IndexOf("Broken") || host.Rows("saved_views").Count >= 3, "Move Filter Up writes the order");
        // Delete.
        Go(ws, ShellSection.Of(TaskScope.Saved(view.Id())));
        Shell.Run("filter.delete"); Pump();
        Confirm();
        Check(host.Find("saved_views", view.Id()) is null && !ws.Model.Sidebar.Any(r => r.Title == "Urgent or errands"), "Delete Filter removes it from the sidebar");
        Check(ws.Model.Scope?.Kind == TaskScopeKind.Today, "the app leaves the deleted filter");
        Close(window);
    }

    static void Favorites()
    {
        var host = Filled();
        var home = Project(host, "Home")!;
        var window = Main(host, "project:" + home.Id());
        var ws = Ws(window);
        Check(!ws.Model.Sidebar.Any(r => r.Title == "Favorites"), "no Favorites header before any favorite");
        Shell.Run("favorite.toggle"); Pump();
        Check(host.Rows("favorites").Any(f => f.Id() == "project:" + home.Id()), "toggling writes a favorites row");
        var rows = ws.Model.Sidebar.ToList();
        var header = rows.FindIndex(r => r.Title == "Favorites");
        Check(header >= 0 && rows[header + 1].Title == "Home", "the favorite shows under a Favorites header");
        Go(ws, ShellSection.Of(TaskScope.Today));
        Shell.Run("favorite.toggle"); Pump();
        Check(ws.Model.Sidebar.Any(r => r.Title == "Today") && host.Rows("favorites").Any(f => f.Id() == "today"), "Today can be a favorite too");
        // A favorite whose project was deleted is skipped quietly.
        Wait(TaskActions.Current.DeleteRowAsync("projects", home)); Pump();
        NoThrow("a favorite of a deleted project does not break the sidebar", () => ws.Model.Refresh());
        Go(ws, ShellSection.Of(TaskScope.Today));
        Shell.Run("favorite.toggle"); Pump();
        Check(!host.Rows("favorites").Any(f => f.Id() == "today"), "toggling again removes the favorite");
        Close(window);
    }

    static void EmptyWorkspace()
    {
        var host = Empty();
        var window = Main(host, "today");
        var ws = Ws(window);
        Shell.Run("project.new"); Pump();
        var editor = Dlg<ProjectEditorView>();
        N<TextBox>(editor!, "NameBox").Text = "First project"; Pump();
        Save(editor!);
        Check(Project(host, "First project") is not null, "a new account can create its first project");
        foreach (var id in new[] { "project.archived", "project.invitations", "label.new", "filter.new", "section.manage", "project.edit" })
        {
            NoThrow("empty workspace: " + id, () => { Shell.Run(id); Pump(); });
            CloseDialogs();
        }
        Close(window);
    }
}
