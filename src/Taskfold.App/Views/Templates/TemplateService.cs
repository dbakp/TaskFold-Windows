using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Templates;

/// <summary>
/// Project templates over the Core model: capture a project, section or task, save it privately, rename, delete, export and import files, and start
/// a new project (or insert sections and tasks) from one. Templates are rows of <c>project_templates</c>; every write is an ordinary mutation.
/// </summary>
public static class TemplateService
{
    /// <summary>The repeat rules checked and described by the app's own recurrence logic.</summary>
    public static readonly ProjectTemplateHooks Hooks = new(Recurrence.Valid, Recurrence.Summary);

    static AppHost Host => AppHost.Current;

    /// <summary>The saved templates, by name.</summary>
    public static IReadOnlyList<JsonObject> Library
        => Host.Rows("project_templates").Where(r => r.Obj("document") is not null).OrderBy(r => r.StrOr("name"), StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>The kind of definition a row holds, or null when it cannot be read.</summary>
    public static ProjectTemplate? Read(JsonObject row)
    {
        try { return new ProjectTemplate(row.Obj("document"), Hooks); } catch (FeatureFailure) { return null; }
    }

    /// <summary>Plain wording for a failure.</summary>
    public static string Say(Exception e) => e is FeatureFailure f ? f.Message : e is BackendException b ? b.Message : "That did not work. Try again.";

    /// <summary>Copies the source's structure into a new reusable definition. Nothing is written.</summary>
    public static ProjectTemplate Capture(ProjectTemplateKind kind, string id) => ProjectTemplate.Capture(kind, id, Host.Snapshot, DateTimeOffset.UtcNow, hooks: Hooks);

    /// <summary>Saves a captured (or imported) definition as a new private template.</summary>
    public static Task<bool> SaveAsync(string name, ProjectTemplate template)
        => TaskActions.Current.SendAsync([ProjectTemplateRows.Save(Host.UserId, name, template.Document, hooks: Hooks)]);

    /// <summary>Renames a template; the server merges against the row as last read.</summary>
    public static async Task<bool> RenameAsync(JsonObject row, string name)
    {
        var current = Host.Find(ProjectTemplate.Table, row.Id());
        var edited = ProjectTemplateRows.Edit(row, name, row.Obj("document")!, current, Hooks);
        return ProjectTemplateRows.Patch(row, edited) is { } patch ? await TaskActions.Current.SendAsync([patch]) : true;
    }

    /// <summary>Deletes a template. Projects and tasks created from it stay.</summary>
    public static Task<bool> DeleteAsync(JsonObject row) => TaskActions.Current.SendAsync([ProjectTemplateRows.Delete(row)]);

    /// <summary>The writes that start a run: new project (or sections and tasks in <paramref name="targetProject"/>), dates shifted from <paramref name="start"/>.</summary>
    public static List<Mutation> Instantiate(JsonObject row, string name, string targetProject, DateOnly? start)
        => (Read(row) ?? throw new FeatureFailure("This template needs a newer Taskfold version.")).Instantiate(Host.UserId, name, targetProject, start, Host.Rows("labels"));

    /// <summary>Starts a run. Returns the id of the new project when the template makes one.</summary>
    public static async Task<(bool Ok, string? ProjectId)> UseAsync(JsonObject row, string name, string targetProject, DateOnly? start)
    {
        var writes = Instantiate(row, name, targetProject, start);
        var project = writes.FirstOrDefault(m => m.Table == "projects" && string.IsNullOrEmpty(m.Fields.StrOr("parent_id")))?.RecordId;
        return (await TaskActions.Current.SendAsync(writes), project);
    }

    /// <summary>The review text for a definition (counts, then every item).</summary>
    public static string Review(JsonObject document) => ProjectTemplateEditing.ReviewText(document, Hooks);

    /// <summary>One-line summary of a template.</summary>
    public static string Summary(JsonObject row) => row.Obj("document") is { } d ? ProjectTemplateEditing.Summary(d, Hooks) : "Unsupported template definition";

    /// <summary>The file for a template: JSON (<c>taskfold-template</c>) or CSV.</summary>
    public static byte[] Export(JsonObject row, bool csv)
    {
        var file = new ProjectTemplateFile(row.StrOr("name"), row.Obj("document"), Hooks);
        return csv ? file.EncodedCsv() : file.Encoded();
    }

    /// <summary>Reads a template file and checks it. Nothing is saved.</summary>
    public static ProjectTemplateFile Import(byte[] data) => ProjectTemplateFile.Read(data, Hooks);

    /// <summary>A suggested file name for an export.</summary>
    public static string FileName(string name, bool csv)
    {
        var safe = new string(name.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '-').ToArray()).Trim();
        return (safe.Length == 0 ? "template" : safe) + (csv ? ".csv" : ".taskfold-template.json");
    }
}
