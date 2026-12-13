using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Tag = "footer" };
        foreach (var i in items) row.Children.Add(i);
        return row;
    }

    /// <summary>The dialog body: Ground background (one base for every dialog) with the 24px margin as padding.</summary>
    static Control Root(StackPanel content)
    {
        // A title first and a button row last become the shared dialog frame (title, scrolling body, footer under a rule).
        if (content.Children.Count > 2 && content.Children[0] is TextBlock title && title.Classes.Contains("inspectorTitle") && content.Children[^1] is StackPanel { Tag: "footer" } footer)
        {
            content.Children.Remove(title); content.Children.Remove(footer);
            content.Margin = new Thickness(0);
            return new DialogParts.DialogFrame { Title = title.Text, Content = content, Footer = footer };
        }
        var margin = content.Margin; content.Margin = new Thickness(0);
        var root = new Border { Padding = margin, Child = content };
        root.Res(Border.BackgroundProperty, "Ground");
        return root;
    }

    /// <summary>A readable outline of a definition: sections as semibold rows, their tasks indented beneath, between two hairlines (no inner card).</summary>
    static Control Outline(JsonObject document, double maxHeight)
    {
        var body = new StackPanel { Spacing = 2, Margin = new Thickness(0, 8) };
        ProjectTemplate? definition = null;
        try { definition = new ProjectTemplate(document, TemplateService.Hooks); } catch (FeatureFailure) { }
        if (definition is null) body.Children.Add(Ui.Note("This definition needs a newer Taskfold version. Its content is preserved."));
        else
        {
            var items = ProjectTemplateEditing.Tasks(definition.Document);
            var sections = ProjectTemplate.Sorted(definition.Sections);
            void Header(string text, bool first)
            {
                var h = new TextBlock { Text = text, FontWeight = Avalonia.Media.FontWeight.SemiBold, Margin = new Thickness(0, first ? 0 : 10, 0, 2), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
                h.Res(TextBlock.ForegroundProperty, "TextPrimary");
                body.Children.Add(h);
            }
            void Task(ProjectTemplateEditing.TaskItem item)
            {
                var title = item.Record.StrOr("title");
                var meta = ProjectTemplateEditing.TaskSummary(item.Record, TemplateService.Hooks);
                const string none = "No priority";
                meta = meta == none ? "" : meta.StartsWith(none + " · ", StringComparison.Ordinal) ? meta[(none.Length + 3)..] : meta;
                var line = new StackPanel { Margin = new Thickness(12 + 16 * Math.Max(0, item.Path.Count), 0, 0, 0) };
                line.Children.Add(new TextBlock { Text = title, TextWrapping = Avalonia.Media.TextWrapping.Wrap });
                if (meta.Length > 0) line.Children.Add(Ui.Note(meta));
                body.Children.Add(line);
            }
            var shown = new HashSet<int>();
            var first = true;
            foreach (var section in sections)
            {
                var id = section.StrOr("id");
                Header(section.StrOr("name"), first); first = false;
                foreach (var root in items.Where(i => i.Path.Count == 0 && i.Record.StrOr("section_id") == id))
                {
                    shown.Add(root.Root);
                    foreach (var item in items.Where(i => i.Root == root.Root)) Task(item);
                }
            }
            var rest = items.Where(i => !shown.Contains(i.Root)).ToList();
            if (rest.Count > 0 && sections.Count > 0) Header("Other tasks", first);
            foreach (var item in rest) Task(item);
        }
        var scroll = new ScrollViewer { MaxHeight = maxHeight, Content = body, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        var line1 = new Border { Height = 1 }.Res(Border.BackgroundProperty, "Separator");
        var line2 = new Border { Height = 1 }.Res(Border.BackgroundProperty, "Separator");
        return new StackPanel { Children = { line1, scroll, line2 } };
    }

    static TextBlock Problem(string text) { var t = Ui.Note(text); t.Res(TextBlock.ForegroundProperty, "Danger"); return t; }

    static string KindWord(ProjectTemplateKind kind) => kind switch { ProjectTemplateKind.Project => "project", ProjectTemplateKind.Section => "section", _ => "task" };

    // ---- Save as template ----

    /// <summary>"Save as template…": name, a review of what will be copied, Save. No tasks are created.</summary>
    public static Control BuildSave(ProjectTemplateKind kind, string sourceId, string suggestedName, Action close, Action<string>? saved = null)
    {
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        stack.Children.Add(Ui.Text("Save as template", "inspectorTitle"));
        ProjectTemplate? capture = null; string? failure = null;
        try { capture = TemplateService.Capture(kind, sourceId); } catch (Exception e) { failure = TemplateService.Say(e); }
        if (capture is null)
        {
            stack.Children.Add(Problem(failure ?? "This " + KindWord(kind) + " cannot be saved as a template."));
            stack.Children.Add(Buttons(Ui.Action("Close", close, "primary")));
            return Root(stack);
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
        stack.Children.Add(name);
        stack.Children.Add(Ui.Text("What the template keeps", "sectionHeader"));
        stack.Children.Add(Ui.Note(ProjectTemplateEditing.Summary(capture.Document, TemplateService.Hooks)));
        stack.Children.Add(Outline(capture.Document, 220));
        stack.Children.Add(Ui.Note("A private copy. Completion, discussion, files and assignments stay with the original, and later changes to it do not update the template."));
        stack.Children.Add(message);
        stack.Children.Add(Buttons(Ui.Action("Cancel", close), save));
        return Root(stack);
    }

    // ---- Use ----

    /// <summary>Replaces the gate of "Use in shared workspace…" (previews and self tests have no signed-in account).</summary>
    public static Func<bool>? SharedWorkflowOffered { get; set; }

    /// <summary>"New project from template…" for one template: name (projects) or destination (sections and tasks), start date, Create.</summary>
    public static Control BuildUse(JsonObject row, Action close, Action<string?>? created = null)
    {
        var template = TemplateService.Read(row);
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        stack.Children.Add(Ui.Text("New from “" + row.StrOr("name") + "”", "inspectorTitle"));
        if (template is null)
        {
            stack.Children.Add(Problem("This template needs a newer version of Taskfold. Its content is preserved."));
            stack.Children.Add(Buttons(Ui.Action("Close", close, "primary")));
            return Root(stack);
        }
        stack.Children.Add(Ui.Note(TemplateService.Summary(row)));
        // The Mac's "Use in shared workspace…": starts the same template inside a team (needs team editing on and a signed-in cloud account).
        if (SharedWorkflowOffered?.Invoke() ?? (TeamFeatureFlags.Current.TeamsEnabled && AppHost.Current is { Mode: AccountMode.Cloud }))
        {
            var shared = Ui.Action("Use in shared workspace…", () =>
            {
                Control? view = null;
                view = Taskfold.App.Views.Teams.TeamWorkflowRunView.Build(row.Id(), () => { if (view is not null) Shell.CloseDialog(view); });
                _ = Shell.ShowDialogAsync(view, "Use shared workflow", 720, 720);
            }, "quiet", true, FluentIcons.Common.Symbol.People);
            shared.HorizontalAlignment = HorizontalAlignment.Left;
            stack.Children.Add(shared);
        }
        var name = new TextBox { Text = row.StrOr("name"), PlaceholderText = "Project name", MaxLength = 160 };
        var projects = AppHost.Current.Rows("projects").Where(p => !p.Bool("is_archived")).OrderBy(p => p.StrOr("name"), StringComparer.CurrentCultureIgnoreCase).ToList();
        var destination = new ComboBox { ItemsSource = (template.Kind == ProjectTemplateKind.Task ? new[] { "Inbox" } : []).Concat(projects.Select(p => p.StrOr("name"))).ToList(), MinWidth = 240 };
        destination.SelectedIndex = 0;
        if (template.Kind == ProjectTemplateKind.Project) stack.Children.Add(name);
        else stack.Children.Add(Ui.Row("Destination", null, destination));
        var date = new CalendarDatePicker { SelectedDate = DateTime.Today };
        stack.Children.Add(Ui.Row("Start date", "Dates in the template shift to begin on this day.", date));
        var message = Problem(""); message.IsVisible = false;
        var create = Ui.Action(template.Kind == ProjectTemplateKind.Project ? "Create project" : "Add to " + (template.Kind == ProjectTemplateKind.Section ? "project" : "list"), () => { }, "primary");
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
        return Root(stack);
    }

    // ---- Library ----

    /// <summary>The library: every template with Use and a More menu (rename, export, delete), starters, and Import from a file.</summary>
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
        var search = new TextBox { PlaceholderText = "Find a template", MaxLength = 160 };
        var starters = new StackPanel();
        var startersNote = Ui.Note("Preview a starter, then save an editable copy.");
        var startersHeading = Ui.Text("Ready-to-use workflows", "sectionHeader");
        var yours = Ui.Text("Your templates", "sectionHeader");
        Control Hairline() => new Border { Height = 1 }.Res(Border.BackgroundProperty, "Separator");
        void Reload()
        {
            list.Children.Clear(); starters.Children.Clear();
            var query = (search.Text ?? "").Trim();
            var rows = TemplateService.Library.Where(r => query.Length == 0 || r.StrOr("name").Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
            var matching = WorkflowStarter.Matching(query);
            // As on the Mac: a search that only matches starters hides the "Your templates" section.
            var showYours = query.Length == 0 || rows.Count > 0 || matching.Count == 0;
            yours.IsVisible = list.IsVisible = showYours;
            if (rows.Count == 0 && query.Length == 0) list.Children.Add(Ui.Note("No saved templates yet. Choose a starter below or save a project as a template."));
            else if (rows.Count == 0 && matching.Count == 0) list.Children.Add(Ui.Note("No results for “" + query + "”."));
            for (var i = 0; i < rows.Count; i++) { if (i > 0) list.Children.Add(Hairline()); list.Children.Add(Item(rows[i])); }
            startersHeading.IsVisible = startersNote.IsVisible = starters.IsVisible = matching.Count > 0;
            for (var i = 0; i < matching.Count; i++) { if (i > 0) starters.Children.Add(Hairline()); starters.Children.Add(StarterRow(matching[i])); }
        }
        Control StarterRow(WorkflowStarter starter)
        {
            var button = new Button { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(0, 10), Background = Avalonia.Media.Brushes.Transparent, CornerRadius = new CornerRadius(6), Tag = "workflowStarter-" + starter.Id };
            button.Classes.Add("quiet");
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = starter.Name, FontWeight = Avalonia.Media.FontWeight.SemiBold });
            text.Children.Add(Ui.Note(starter.Summary));
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
            line.Children.Add(new FluentIcons.Avalonia.SymbolIcon { Symbol = StarterSymbol(starter), FontSize = 20, VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(text);
            button.Content = line;
            button.Click += (_, _) => OpenStarter(starter, Reload);
            return button;
        }
        search.TextChanged += (_, _) => Reload();
        Control Item(JsonObject row)
        {
            var useBtn = Ui.Action("Use…", () => (use ?? DefaultUse)(row), "quiet", TemplateService.Read(row) is not null);
            Avalonia.Automation.AutomationProperties.SetName(useBtn, "Use " + row.StrOr("name"));
            MenuItem Entry(string header, Action click) { var m = new MenuItem { Header = header }; m.Click += (_, _) => click(); return m; }
            var delete = Entry("Delete", async () =>
            {
                if (!await Dialogs.ConfirmAsync("Delete “" + row.StrOr("name") + "”?", "Projects and tasks created from it stay saved.", "Delete", danger: true)) return;
                try { Say(await TemplateService.DeleteAsync(row) ? "Template deleted." : "Could not delete the template.", false); } catch (Exception e) { Say(TemplateService.Say(e), true); }
                Reload();
            });
            delete.Res(TemplatedControl.ForegroundProperty, "Danger");
            var menu = new MenuFlyout();
            menu.Items.Add(Entry("Rename…", async () => await RenameAsync(row, Say, Reload)));
            menu.Items.Add(Entry("Export…", async () => await ExportAsync(host, row, false, Say)));
            menu.Items.Add(Entry("Export CSV…", async () => await ExportAsync(host, row, true, Say)));
            menu.Items.Add(new Separator());
            menu.Items.Add(delete);
            var more = new Button { Content = new FluentIcons.Avalonia.SymbolIcon { Symbol = FluentIcons.Common.Symbol.MoreHorizontal, FontSize = 16 }, Flyout = menu, MinWidth = 36, MinHeight = 36, Padding = new Thickness(8) };
            more.Classes.Add("ghost");
            ToolTip.SetTip(more, "More");
            Avalonia.Automation.AutomationProperties.SetName(more, "More actions for " + row.StrOr("name"));
            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock { Text = row.StrOr("name"), TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis });
            left.Children.Add(Ui.Note(TemplateService.Summary(row)));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { useBtn, more } };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 8), ColumnSpacing = 12 };
            grid.Children.Add(left);
            Grid.SetColumn(actions, 1); grid.Children.Add(actions);
            return grid;
        }
        var import = Ui.Action("Import template file…", async () => await ImportAsync(host, Say, Reload), "primary");
        ToolTip.SetTip(import, "Importing a file only saves a template. It does not create any tasks.");
        var panel = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        panel.Children.Add(Ui.Text("Templates", "inspectorTitle"));
        panel.Children.Add(search);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(yours); body.Children.Add(list);
        body.Children.Add(new Border { Height = 8 });
        body.Children.Add(startersHeading); body.Children.Add(startersNote); body.Children.Add(starters);
        panel.Children.Add(new ScrollViewer { MaxHeight = 560, Content = body, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        panel.Children.Add(status);
        panel.Children.Add(Buttons(Ui.Action("Done", close), import));
        host.Content = Root(panel);
        Reload();
        return host;
    }

    /// <summary>The Fluent icon standing in for the Mac's SF Symbol of a starter.</summary>
    public static FluentIcons.Common.Symbol StarterSymbol(WorkflowStarter starter) => starter.Id switch
    {
        "weeklyReset" => FluentIcons.Common.Symbol.ArrowSync,
        "projectKickoff" => FluentIcons.Common.Symbol.Flag,
        "meetingFollowUp" => FluentIcons.Common.Symbol.ChatMultiple,
        _ => FluentIcons.Common.Symbol.Luggage,
    };

    static void OpenStarter(WorkflowStarter starter, Action saved)
    {
        var window = Dialogs.Make("Review template", new Border(), 560);
        window.Content = BuildStarterReview(starter, window.Close, saved);
        _ = Dialogs.ShowAsync(window);
    }

    /// <summary>"Review template": the starter's name and a preview of every section and task. "Add to templates" saves a private, editable copy; no tasks are created.</summary>
    public static Control BuildStarterReview(WorkflowStarter starter, Action close, Action? saved = null)
    {
        var stack = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        stack.Children.Add(Ui.Text("Review template", "inspectorTitle"));
        ProjectTemplateFile file;
        try { file = starter.File(TemplateService.Hooks); }
        catch (Exception e) { stack.Children.Add(Problem(TemplateService.Say(e))); stack.Children.Add(Buttons(Ui.Action("Close", close, "primary"))); return Root(stack); }
        var name = new TextBox { Text = file.Name, PlaceholderText = "Template name", MaxLength = 160 };
        var message = Problem(""); message.IsVisible = false;
        var add = Ui.Action("Add to templates", () => { }, "primary");
        add.Click += async (_, _) =>
        {
            var text = (name.Text ?? "").Trim();
            if (text.Length == 0) { message.Text = "Give the template a name."; message.IsVisible = true; return; }
            add.IsEnabled = false; message.IsVisible = false;
            try
            {
                var renamed = new ProjectTemplateFile(text, file.Template.Document, TemplateService.Hooks);
                if (await TemplateService.SaveAsync(renamed.Name, renamed.Template)) { saved?.Invoke(); close(); return; }
                message.Text = "Could not save the template. Nothing was changed.";
            }
            catch (Exception e) { message.Text = TemplateService.Say(e); }
            message.IsVisible = true; add.IsEnabled = true;
        };
        stack.Children.Add(name);
        stack.Children.Add(Ui.Text("Workflow preview", "sectionHeader"));
        stack.Children.Add(Ui.Note(ProjectTemplateEditing.Summary(file.Template.Document, TemplateService.Hooks)));
        stack.Children.Add(Outline(file.Template.Document, 320));
        stack.Children.Add(Ui.Note("Adds only this reusable definition. Choose a destination and dates when you start a run."));
        stack.Children.Add(message);
        stack.Children.Add(Buttons(Ui.Action("Cancel", close), add));
        return Root(stack);
    }

    static void DefaultUse(JsonObject row)
    {
        var window = Dialogs.Make("New from template", new Border(), 460);
        window.Content = BuildUse(row, window.Close, id => { if (id is not null) Shell.Toast?.Invoke("Created."); });
        _ = Dialogs.ShowAsync(window);
    }

    static async Task RenameAsync(JsonObject row, Action<string, bool> say, Action reload)
    {
        var box = new TextBox { Text = row.StrOr("name"), MaxLength = 160, MinWidth = 300 };
        var window = Dialogs.Make("Rename template", new Border(), 420);
        var ok = false;
        var save = Ui.Action("Rename", () => { ok = true; window.Close(); }, "primary");
        window.Content = Root(new StackPanel { Margin = new Thickness(24), Spacing = 12, Children = { Ui.Text("Rename template", "inspectorTitle"), box, Buttons(Ui.Action("Cancel", window.Close), save) } });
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
