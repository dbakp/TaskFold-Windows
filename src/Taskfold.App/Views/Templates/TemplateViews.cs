using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Templates;

/// <summary>The template dialogs: save, use, and the library. Each builder takes a <c>close</c> action so previews can host them directly.</summary>
public static class TemplateViews
{
    static Control Buttons(params Control[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var i in items) row.Children.Add(i);
        return row;
    }

    static TextBlock Problem(string text) { var t = Ui.Note(text); t.Res(TextBlock.ForegroundProperty, "Danger"); return t; }

    static string KindWord(ProjectTemplateKind kind) => kind switch { ProjectTemplateKind.Project => "project", ProjectTemplateKind.Section => "section", _ => "task" };

    // ---- Save as Template ----

    /// <summary>"Save as Template…": name, a review of what will be copied, Save. No tasks are created.</summary>
    public static Control BuildSave(ProjectTemplateKind kind, string sourceId, string suggestedName, Action close, Action<string>? saved = null)
    {
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        stack.Children.Add(Ui.Text("Save as Template", "inspectorTitle"));
        ProjectTemplate? capture = null; string? failure = null;
        try { capture = TemplateService.Capture(kind, sourceId); } catch (Exception e) { failure = TemplateService.Say(e); }
        if (capture is null)
        {
            stack.Children.Add(Problem(failure ?? "This " + KindWord(kind) + " cannot be saved as a template."));
            stack.Children.Add(Buttons(Ui.Action("Close", close, "primary")));
            return stack;
        }
        var name = new TextBox { Text = suggestedName.Length > 160 ? suggestedName[..160] : suggestedName, PlaceholderText = "Template name", MaxLength = 160 };
        var message = Problem(""); message.IsVisible = false;
        var save = Ui.Action("Save", () => { }, "primary");
        save.Click += async (_, _) =>
        {
            var text = (name.Text ?? "").Trim();
            if (text.Length == 0) { message.Text = "Give the template a name."; message.IsVisible = true; return; }
            save.IsEnabled = false;
            try
            {
                if (await TemplateService.SaveAsync(text, capture)) { saved?.Invoke(text); close(); return; }
                message.Text = "Could not save the template. Nothing was changed.";
            }
            catch (Exception e) { message.Text = TemplateService.Say(e); }
            message.IsVisible = true; save.IsEnabled = true;
        };
        stack.Children.Add(Ui.Text("Saves a private, reusable copy of this " + KindWord(kind) + ". No tasks are created, and later changes to the original do not update the template.", "secondary"));
        stack.Children.Add(name);
        stack.Children.Add(Ui.Text("What the template keeps", "sectionHeader"));
        stack.Children.Add(Ui.Note(ProjectTemplateEditing.Summary(capture.Document, TemplateService.Hooks)));
        stack.Children.Add(Ui.Card(new ScrollViewer { MaxHeight = 220, Content = new TextBlock { Text = TemplateService.Review(capture.Document), TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(14, 10), FontSize = 12 } }));
        stack.Children.Add(Ui.Note("Completion, discussion, files and assignments stay with the original."));
        stack.Children.Add(message);
        stack.Children.Add(Buttons(Ui.Action("Cancel", close), save));
        return stack;
    }

    // ---- Use ----

    /// <summary>"New Project from Template…" for one template: name (projects) or destination (sections and tasks), start date, Create.</summary>
    public static Control BuildUse(JsonObject row, Action close, Action<string?>? created = null)
    {
        var template = TemplateService.Read(row);
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        stack.Children.Add(Ui.Text("New from “" + row.StrOr("name") + "”", "inspectorTitle"));
        if (template is null)
        {
            stack.Children.Add(Problem("This template needs a newer version of Taskfold. Its content is preserved."));
            stack.Children.Add(Buttons(Ui.Action("Close", close, "primary")));
            return stack;
        }
        stack.Children.Add(Ui.Note(TemplateService.Summary(row)));
        var name = new TextBox { Text = row.StrOr("name"), PlaceholderText = "Project name", MaxLength = 160 };
        var projects = AppHost.Current.Rows("projects").Where(p => !p.Bool("is_archived")).OrderBy(p => p.StrOr("name"), StringComparer.CurrentCultureIgnoreCase).ToList();
        var destination = new ComboBox { ItemsSource = (template.Kind == ProjectTemplateKind.Task ? new[] { "Inbox" } : []).Concat(projects.Select(p => p.StrOr("name"))).ToList(), MinWidth = 240 };
        destination.SelectedIndex = 0;
        if (template.Kind == ProjectTemplateKind.Project) stack.Children.Add(name);
        else stack.Children.Add(Ui.Row("Destination", null, destination));
        var date = new CalendarDatePicker { SelectedDate = DateTime.Today };
        stack.Children.Add(Ui.Row("Start date", "Dates in the template shift to begin on this day.", date));
        var message = Problem(""); message.IsVisible = false;
        var create = Ui.Action(template.Kind == ProjectTemplateKind.Project ? "Create Project" : "Add to " + (template.Kind == ProjectTemplateKind.Section ? "Project" : "List"), () => { }, "primary");
        create.Click += async (_, _) =>
        {
            create.IsEnabled = false; message.IsVisible = false;
            try
            {
                var target = "";
                if (template.Kind != ProjectTemplateKind.Project)
                {
                    var index = destination.SelectedIndex - (template.Kind == ProjectTemplateKind.Task ? 1 : 0);
                    target = index >= 0 && index < projects.Count ? projects[index].Id() : "";
                }
                var start = date.SelectedDate is { } d ? DateOnly.FromDateTime(d) : (DateOnly?)null;
                var (ok, projectId) = await TemplateService.UseAsync(row, (name.Text ?? "").Trim(), target, start);
                if (ok) { created?.Invoke(projectId); close(); return; }
                message.Text = "Could not create it. Nothing was changed.";
            }
            catch (Exception e) { message.Text = TemplateService.Say(e); }
            message.IsVisible = true; create.IsEnabled = true;
        };
        stack.Children.Add(message);
        stack.Children.Add(Buttons(Ui.Action("Cancel", close), create));
        return stack;
    }

    // ---- Library ----

    /// <summary>The library: every template with Use, Rename, Export and Delete, and Import from a file.</summary>
    public static Control BuildLibrary(Action close, Action<JsonObject>? use = null)
    {
        var list = new StackPanel();
        var status = Ui.Note(""); status.IsVisible = false;
        var host = new ContentControl();
        void Say(string text, bool error = false)
        {
            status.Text = text; status.IsVisible = text.Length > 0;
            status.Res(TextBlock.ForegroundProperty, error ? "Danger" : "TextSecondary");
        }
        void Reload()
        {
            list.Children.Clear();
            var rows = TemplateService.Library;
            if (rows.Count == 0) list.Children.Add(Ui.Body(Ui.Note("No saved templates yet. Use Save as Template on a project, or import a template file.")));
            foreach (var row in rows) list.Children.Add(Item(row));
        }
        Control Item(JsonObject row)
        {
            var useBtn = Ui.Action("Use…", () => (use ?? DefaultUse)(row), "primary", TemplateService.Read(row) is not null);
            var rename = Ui.Action("Rename…", async () => await RenameAsync(row, Say, Reload));
            var json = Ui.Action("Export…", async () => await ExportAsync(host, row, false, Say));
            var csv = Ui.Action("CSV…", async () => await ExportAsync(host, row, true, Say));
            var delete = Ui.Action("Delete", async () =>
            {
                if (!await Dialogs.ConfirmAsync("Delete “" + row.StrOr("name") + "”?", "Projects and tasks created from it stay saved.", "Delete", danger: true)) return;
                try { Say(await TemplateService.DeleteAsync(row) ? "Template deleted." : "Could not delete the template.", false); } catch (Exception e) { Say(TemplateService.Say(e), true); }
                Reload();
            });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var b in new[] { useBtn, rename, json, csv, delete }) buttons.Children.Add(b);
            var stack = new StackPanel { Spacing = 2 };
            stack.Children.Add(Ui.Row(row.StrOr("name"), TemplateService.Summary(row)));
            stack.Children.Add(Ui.Body(buttons, new Thickness(14, 0, 14, 10)));
            return stack;
        }
        var import = Ui.Action("Import Template File…", async () => await ImportAsync(host, Say, Reload), "primary");
        var panel = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        panel.Children.Add(Ui.Text("Templates", "inspectorTitle"));
        panel.Children.Add(Ui.Note("Save a project once, then start fresh each time. New projects keep structure, notes, labels and relative dates; completion, discussion, files and assignments stay with the originals."));
        panel.Children.Add(new ScrollViewer { MaxHeight = 380, Content = Ui.Card(list) });
        panel.Children.Add(status);
        panel.Children.Add(Ui.Note("Importing a file only saves a template. It does not create any tasks."));
        panel.Children.Add(Buttons(import, Ui.Action("Done", close)));
        host.Content = panel;
        Reload();
        return host;
    }

    static void DefaultUse(JsonObject row)
    {
        var window = Dialogs.Make("New from Template", new Border(), 460);
        window.Content = BuildUse(row, window.Close, id => { if (id is not null) Shell.Toast?.Invoke("Created."); });
        _ = Dialogs.ShowAsync(window);
    }

    static async Task RenameAsync(JsonObject row, Action<string, bool> say, Action reload)
    {
        var box = new TextBox { Text = row.StrOr("name"), MaxLength = 160, MinWidth = 300 };
        var window = Dialogs.Make("Rename Template", new Border(), 420);
        var ok = false;
        var save = Ui.Action("Rename", () => { ok = true; window.Close(); }, "primary");
        window.Content = new StackPanel { Margin = new Thickness(24), Spacing = 12, Children = { Ui.Text("Rename Template", "inspectorTitle"), box, Buttons(Ui.Action("Cancel", window.Close), save) } };
        await Dialogs.ShowAsync(window);
        if (!ok) return;
        try { say(await TemplateService.RenameAsync(row, box.Text ?? "") ? "Template renamed." : "Could not rename the template.", false); }
        catch (Exception e) { say(TemplateService.Say(e), true); }
        reload();
    }

    static async Task ExportAsync(Visual anchor, JsonObject row, bool csv, Action<string, bool> say)
    {
        try
        {
            var data = TemplateService.Export(row, csv);
            if (TopLevel.GetTopLevel(anchor) is not { } top) return;
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export template", SuggestedFileName = TemplateService.FileName(row.StrOr("name"), csv), DefaultExtension = csv ? "csv" : "json",
                FileTypeChoices = [csv ? new FilePickerFileType("CSV") { Patterns = ["*.csv"] } : new FilePickerFileType("Taskfold template") { Patterns = ["*.json"] }],
            });
            if (file is null) return;
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(data);
            say("Exported. The file holds notes, label names and relative dates; check it before sharing.", false);
        }
        catch (Exception e) { say(e is FeatureFailure or BackendException ? TemplateService.Say(e) : "Could not write the file.", true); }
    }

    static async Task ImportAsync(Visual anchor, Action<string, bool> say, Action reload)
    {
        try
        {
            if (TopLevel.GetTopLevel(anchor) is not { } top) return;
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a template file", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Template (JSON or CSV)") { Patterns = ["*.json", "*.csv"] }],
            });
            if (files.Count == 0) return;
            await using var stream = await files[0].OpenReadAsync();
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            var file = TemplateService.Import(memory.ToArray());
            say(await TemplateService.SaveAsync(file.Name, file.Template) ? "Imported “" + file.Name + "”." : "Could not save the template.", false);
        }
        catch (Exception e) { say(TemplateService.Say(e), true); }
        reload();
    }
}
