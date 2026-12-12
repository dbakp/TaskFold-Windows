using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.BulkEdit;

/// <summary>
/// "Add multiple tasks" (Mac: MultiLineCaptureView): write or paste one task per line, choose where they go, review every task, then
/// add them all as one undoable step. Reuses <see cref="MultiLineCapture"/> for the lines and Quick Add for the dates, priorities and labels.
/// </summary>
public sealed class AddMultipleTasksView : UserControl
{
    readonly JsonObject _defaults;
    readonly TextBox _text = new() { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 160, PlaceholderText = "One task per line" };
    string _project = "", _section = "";
    bool _recognize = true;
    List<MultiLineCaptureLine> _lines = new();
    readonly HashSet<int> _excluded = new();
    readonly ContentControl _page = new();
    readonly TextBlock _message = Ui.Text("", "note");
    Button? _review, _add;
    bool _busy;

    /// <summary>Creates the dialog. <paramref name="defaults"/> are what the list on screen implies (a project, today, a label).</summary>
    public AddMultipleTasksView(JsonObject? defaults = null)
    {
        _defaults = defaults?.Clone().AsObject() ?? new JsonObject();
        _project = _defaults.StrOr("project_id");
        if (_project.Length > 0 && AppHost.Current.Find("projects", _project) is null) _project = "";
        _message.Res(TextBlock.ForegroundProperty, "Crimson");
        _text.TextChanged += (_, _) => { if (_review is not null) _review.IsEnabled = _text.Text?.Trim().Length > 0; };
        Content = new Border { Padding = new Thickness(24, 22, 24, 18), Child = _page };
        ShowInput();
    }

    static AppHost Host => AppHost.Current;
    IEnumerable<JsonObject> Chosen => _lines.Where(l => !_excluded.Contains(l.Number)).Select(l => l.Task);

    // ---- Step 1: the text ----

    void ShowInput()
    {
        var projects = OrganizationOrder.Sorted(Host.Rows("projects").Where(p => !p.Bool("is_archived")));
        var destination = Ui.Combo(new[] { ("Inbox", "") }.Concat(projects.Select(p => (p.StrOr("name"), p.Id()))), _project, v => { _project = v; _section = ""; ShowInput(); }, 260);
        var form = new StackPanel { Spacing = 10 };
        form.Children.Add(Ui.Text("Add multiple tasks", "inspectorTitle"));
        form.Children.Add(Ui.Text("One task per line", "sectionHeader"));
        form.Children.Add(Free(_text));
        form.Children.Add(Ui.Note("Paste a checklist or write a few lines. You’ll review every task before adding it."));
        form.Children.Add(Labeled("Destination", destination));
        if (_project.Length > 0)
        {
            var sections = Host.Rows("sections").Where(s => s.StrOr("project_id") == _project && !s.Bool("is_archived")).OrderBy(s => s.Int("order_index")).ToList();
            if (sections.Count > 0)
                form.Children.Add(Labeled("Section", Ui.Combo(new[] { ("No section", "") }.Concat(sections.Select(s => (s.StrOr("name"), s.Id()))), _section, v => _section = v, 260)));
        }
        form.Children.Add(Labeled("Recognize dates, priorities and labels", Ui.Switch(_recognize, on => _recognize = on)));
        form.Children.Add(Free(_message));

        _review = Ui.Action("Review tasks", () => Review(), "primary", _text.Text?.Trim().Length > 0);
        _review.IsDefault = false;
        var cancel = Ui.Action("Cancel", () => Shell.CloseDialog(this), "quiet"); cancel.IsCancel = true;
        _page.Content = Layout(form, cancel, _review);
        _text.Focus();
    }

    /// <summary>A control that moves between the two steps leaves the step it was in first.</summary>
    static T Free<T>(T control) where T : Control { (control.Parent as Panel)?.Children.Remove(control); return control; }

    static Control Labeled(string label, Control control)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinHeight = 32 };
        var text = Ui.Text(label); text.VerticalAlignment = VerticalAlignment.Center;
        control.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(control, 1);
        grid.Children.Add(text); grid.Children.Add(control);
        return grid;
    }

    static Control Layout(Control body, params Control[] buttons)
    {
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        foreach (var b in buttons) bar.Children.Add(b);
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto") };
        var scroll = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        grid.Children.Add(scroll); Grid.SetRow(bar, 1); grid.Children.Add(bar);
        return grid;
    }

    /// <summary>Quick Add's reading of one line (dates, priority, labels, #project), with its warnings.</summary>
    MultiLineParse Parse(string title, JsonObject draft)
    {
        var entry = TaskActions.Current.Parse(title, draft.Str("project_id"));
        var row = entry.Applying(draft);
        if (row.StrOr("title").Trim().Length == 0) row["title"] = title;
        if (TaskPlanning.Fields(row, null, Host.Zone) is { } planned) foreach (var (key, value) in planned) row[key] = value?.DeepClone();
        return new MultiLineParse(row, entry.Warnings.ToList());
    }

    /// <summary>Builds the review from the text. Returns false (with a message) when there is nothing to review.</summary>
    internal bool Review()
    {
        _message.Text = ""; _message.IsVisible = false;
        try
        {
            var inherited = _defaults.ToDictionary(kv => kv.Key, kv => kv.Value);
            if (_defaults.StrOr("project_id") != _project) inherited["assigned_to"] = null;
            inherited["project_id"] = _project.Length == 0 ? null : JsonValue.Create(_project);
            inherited["section_id"] = _section.Length == 0 ? null : JsonValue.Create(_section);
            _lines = MultiLineCapture.Preview(_text.Text ?? "", Host.UserId, _project, _recognize, inherited, DateTimeOffset.Now, Parse);
        }
        catch (MultiLineCaptureFailure e) { Fail(e.Message); return false; }
        if (_lines.Count == 0) { Fail("Add at least one task line."); return false; }
        _excluded.Clear();
        ShowReview();
        return true;
    }

    void Fail(string text) { _message.Text = text; _message.IsVisible = true; }

    // ---- Step 2: the review ----

    string DetailsOf(JsonObject task) => MultiTaskReview.Details(task,
        id => Host.Find("projects", id)?.StrOr("name"), id => Host.Find("sections", id)?.StrOr("name"), id => Host.Find("labels", id)?.StrOr("name"),
        id => string.Equals(id, Host.UserId, StringComparison.OrdinalIgnoreCase) ? "You" : MemberDirectory.Members(_project, Host).FirstOrDefault(m => m.Id() == id)?.StrOr("display_name") is { Length: > 0 } name ? name : id);

    void ShowReview()
    {
        var body = new StackPanel { Spacing = 10 };
        var heading = Ui.Text(MultiTaskReview.Heading(_lines.Count), "inspectorTitle");
        body.Children.Add(heading);
        body.Children.Add(Ui.Note("Edit titles or exclude a line. Dates, priorities and destinations below are the values that will be saved."));
        foreach (var line in _lines)
        {
            var number = line.Number;
            var include = new CheckBox { IsChecked = true, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 0, 0) };
            Avalonia.Automation.AutomationProperties.SetName(include, "Include task on line " + number);
            var title = new TextBox { Text = line.Task.StrOr("title"), Watermark = "Task title" };
            Avalonia.Automation.AutomationProperties.SetName(title, "Task on line " + number);
            title.TextChanged += (_, _) => { line.Task["title"] = title.Text ?? ""; UpdateAdd(); };
            include.IsCheckedChanged += (_, _) =>
            {
                if (include.IsChecked == true) _excluded.Remove(number); else _excluded.Add(number);
                title.IsEnabled = include.IsChecked == true;
                UpdateAdd();
            };
            var stack = new StackPanel { Spacing = 3, Children = { title, Ui.Text(DetailsOf(line.Task), "note") } };
            foreach (var warning in line.Warnings) stack.Children.Add(Ui.Text(warning, "note"));
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
            row.Children.Add(include); Grid.SetColumn(stack, 1); row.Children.Add(stack);
            body.Children.Add(row);
        }
        body.Children.Add(Free(_message));
        var edit = Ui.Action("Edit original text", () => { _lines = new(); _excluded.Clear(); ShowInput(); }, "quiet");
        var cancel = Ui.Action("Cancel", () => Shell.CloseDialog(this), "quiet"); cancel.IsCancel = true;
        _add = Ui.Action(MultiTaskReview.AddButton(_lines.Count), () => _ = AddAsync(), "primary"); _add.IsDefault = false;
        _page.Content = Layout(body, edit, cancel, _add);
        UpdateAdd();
    }

    void UpdateAdd()
    {
        if (_add is null) return;
        var chosen = Chosen.ToList();
        _add.Content = MultiTaskReview.AddButton(chosen.Count);
        _add.IsEnabled = !_busy && MultiTaskReview.CanAdd(chosen);
    }

    /// <summary>Adds the chosen lines as one undoable step; true when saved.</summary>
    internal async Task<bool> AddAsync()
    {
        if (_busy) return false;
        var rows = MultiTaskReview.Rows(Chosen, DateTimeOffset.Now);
        if (rows.Count == 0) return false;
        // A project or section may have been removed since the review began.
        if (rows.Any(r => r.StrOr("project_id") is { Length: > 0 } p && Host.Find("projects", p) is null || r.StrOr("section_id") is { Length: > 0 } s && Host.Find("sections", s) is null))
        { Fail("A project or section changed. Review the original text again before saving."); return false; }
        _busy = true; UpdateAdd();
        var ok = await TaskActions.Current.RunUndoableAsync(rows.Select(r => RowEdit.Insert(r)), MultiTaskReview.Label(rows.Count));
        _busy = false;
        if (ok) Shell.CloseDialog(this); else { Fail("The tasks could not be saved. Try again."); UpdateAdd(); }
        return ok;
    }

    // Test and preview access.
    internal TextBox Input => _text;
    internal IReadOnlyList<MultiLineCaptureLine> Lines => _lines;
}
