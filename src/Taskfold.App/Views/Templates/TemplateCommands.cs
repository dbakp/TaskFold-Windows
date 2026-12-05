using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Templates;

/// <summary>File-menu and project-context commands for project templates.</summary>
public static class TemplateCommands
{
    static TaskScope? Scope => Shell.Model?.Scope;
    static JsonObject? Project => Scope is { Kind: TaskScopeKind.Project } s ? AppHost.Current.Find("projects", s.Id) : null;

    public static void Register()
    {
        Shell.Add("template.save", "Save Project as Template…", "File", null, () => { if (Project is { } p) _ = SaveAsync(ProjectTemplateKind.Project, p.Id(), p.StrOr("name")); }, () => Project is not null, separator: true);
        Shell.Add("template.new", "New Project from Template…", "File", null, NewFromTemplate);
        Shell.Add("template.library", "Templates…", "File", null, () => _ = LibraryAsync());
    }

    /// <summary>Opens the save dialog for a project, section or task.</summary>
    public static Task SaveAsync(ProjectTemplateKind kind, string id, string suggestedName)
    {
        var window = Dialogs.Make("Save as Template", new Border(), 520);
        window.Content = TemplateViews.BuildSave(kind, id, suggestedName, window.Close, name => Shell.Toast?.Invoke("Saved template “" + name + "”."));
        return Dialogs.ShowAsync(window);
    }

    /// <summary>The library dialog.</summary>
    public static Task LibraryAsync()
    {
        var window = Dialogs.Make("Templates", new Border(), 600);
        window.Content = TemplateViews.BuildLibrary(window.Close);
        return Dialogs.ShowAsync(window);
    }

    static void NewFromTemplate()
    {
        var window = Dialogs.Make("New Project from Template", new Border(), 600);
        window.Content = TemplateViews.BuildLibrary(window.Close, row => { window.Close(); _ = UseAsync(row); });
        _ = Dialogs.ShowAsync(window);
    }

    static async Task UseAsync(JsonObject row)
    {
        var window = Dialogs.Make("New from Template", new Border(), 460);
        window.Content = TemplateViews.BuildUse(row, window.Close, id =>
        {
            Shell.Toast?.Invoke("Created from “" + row.StrOr("name") + "”.");
            if (id is not null) Shell.Go(Taskfold.App.Models.ShellSection.Of(new TaskScope(TaskScopeKind.Project, id)));
        });
        await Dialogs.ShowAsync(window);
    }
}
