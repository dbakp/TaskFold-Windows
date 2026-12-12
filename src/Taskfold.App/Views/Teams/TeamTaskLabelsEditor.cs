using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Teams;

/// <summary>
/// "Shared labels" for a shared task: labels are portable text that belongs to the task; the personal label catalog is kept separate.
/// Mirrors the Mac's <c>TeamTaskLabelsEditor</c> (draft, add, remove, names already used in the project, Apply). Pure UI: nothing is sent from here,
/// <c>apply</c> hands the new <c>labels</c> value to the task editor, which saves it as an ordinary scoped team edit.
/// </summary>
public sealed class TeamTaskLabelsEditor : UserControl
{
    /// <summary>The entry point.</summary>
    /// <param name="task">The task row (its <c>labels</c> are the draft's source).</param>
    /// <param name="projectTasks">Visible tasks of the project, for "Used in this project" suggestions (any other project is ignored).</param>
    /// <param name="available">True while the person may still edit the task; false shows "Label editing paused".</param>
    /// <param name="apply">Receives the labels to save (the original value when nothing changed); returns a reason when it refuses, else null.</param>
    /// <param name="close">Closes the dialog.</param>
    public static Control Build(JsonObject task, IEnumerable<JsonObject> projectTasks, Func<bool> available, Func<JsonNode?, string?> apply, Action close)
        => new TeamTaskLabelsEditor(task, projectTasks.ToList(), available, apply, close);

    readonly JsonObject _task;
    readonly List<JsonObject> _projectTasks;
    readonly Func<bool> _available;
    readonly Func<JsonNode?, string?> _apply;
    readonly Action _close;
    readonly TeamTaskLabelsDraft _draft;
    readonly TextBox _adding = new() { Watermark = "Label name" };
    readonly StackPanel _entries = new() { Spacing = 0 };
    readonly StackPanel _suggestions = new() { Spacing = 8 };
    readonly TextBlock _message = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, IsVisible = false };
    readonly Button _addButton;
    readonly Button _applyButton;
    readonly Control _body;

    public string? Message => _message.IsVisible ? _message.Text : null;
    public TeamTaskLabelsDraft Draft => _draft;
    public bool Finished { get; private set; }

    TeamTaskLabelsEditor(JsonObject task, List<JsonObject> projectTasks, Func<bool> available, Func<JsonNode?, string?> apply, Action close)
    {
        _task = task; _projectTasks = projectTasks; _available = available; _apply = apply; _close = close;
        _draft = new TeamTaskLabelsDraft(task["labels"]);
        _message.Classes.Add("secondary");
        _addButton = Settings.Ui.Action("Add label", Add, "quiet", false, Symbol.Add);
        _applyButton = Settings.Ui.Action("Apply", Apply, "primary", _available() && _draft.Supported);
        _adding.TextChanged += (_, _) => { _addButton.IsEnabled = !string.IsNullOrWhiteSpace(_adding.Text); FillSuggestions(); };
        _adding.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { Add(); e.Handled = true; } };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        header.Children.Add(Settings.Ui.Text("Shared labels", "inspectorTitle"));
        var cancel = Settings.Ui.Action(_available() ? "Cancel" : "Close", () => { Finished = true; _close(); }, "quiet");
        Grid.SetColumn(cancel, 1); Grid.SetColumn(_applyButton, 2);
        _applyButton.Margin = new Thickness(8, 0, 0, 0);
        header.Children.Add(cancel); header.Children.Add(_applyButton);

        var root = new StackPanel { Spacing = 12, Margin = new Thickness(24) };
        root.Children.Add(header);
        _body = Body();
        root.Children.Add(_body);
        Content = new ScrollViewer { Content = root, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        FillEntries(); FillSuggestions();
    }

    Control Body()
    {
        var s = new StackPanel { Spacing = 8 };
        if (!_available())
        {
            s.Children.Add(Settings.Ui.Text("Label editing paused", "sectionHeader"));
            s.Children.Add(Settings.Ui.Text("Project access changed. Reopen the task’s current details before editing again.", "secondary"));
            return s;
        }
        if (!_draft.Supported)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new SymbolIcon { Symbol = Symbol.TagDismiss, FontSize = 16 }.Res(TemplatedControl.ForegroundProperty, "TextSecondary"));
            row.Children.Add(Settings.Ui.Text("These labels use a newer format", "sectionHeader"));
            s.Children.Add(row);
            s.Children.Add(Settings.Ui.Text("Your saved labels are preserved. Use a newer app version to edit them.", "secondary"));
            return s;
        }
        s.Children.Add(Settings.Ui.Heading("On this task"));
        s.Children.Add(Settings.Ui.Card(_entries));
        s.Children.Add(Settings.Ui.Note("Shared labels belong to this task. Your personal label catalog is kept separate."));
        s.Children.Add(Settings.Ui.Heading("Add a label"));
        var add = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        add.Children.Add(_adding);
        Grid.SetColumn(_addButton, 1);
        add.Children.Add(_addButton);
        s.Children.Add(add);
        s.Children.Add(_message);
        s.Children.Add(_suggestions);
        return s;
    }

    void FillEntries()
    {
        _entries.Children.Clear();
        if (!_draft.Supported || !_available()) return;
        if (_draft.Entries.Count == 0) _entries.Children.Add(Settings.Ui.Body(Settings.Ui.Text("No shared labels yet", "secondary")));
        foreach (var entry in _draft.Entries)
        {
            var id = entry.Id; var name = entry.Name ?? "Saved label";
            var remove = Settings.Ui.Action("Remove", () => { _draft.Remove(id); FillEntries(); FillSuggestions(); }, "quiet", true, Symbol.SubtractCircle);
            Avalonia.Automation.AutomationProperties.SetName(remove, "Remove " + name);
            _entries.Children.Add(Settings.Ui.Row(name, null, remove, icon: Symbol.Tag));
        }
    }

    void FillSuggestions()
    {
        _suggestions.Children.Clear();
        if (!_draft.Supported || !_available()) return;
        var term = (_adding.Text ?? "").Trim();
        var names = TeamTaskLabelsDraft.Suggestions(_task.StrOr("project_id"), _projectTasks)
            .Where(n => _draft.Entries.All(e => e.Value != n) && (term.Length == 0 || n.Contains(term, StringComparison.CurrentCultureIgnoreCase))).ToList();
        if (names.Count == 0) return;
        _suggestions.Children.Add(Settings.Ui.Heading("Used in this project"));
        _suggestions.Children.Add(Settings.Ui.Card(names.Select(n => Settings.Ui.LinkRow(n, () => { _adding.Text = n; Add(); }, icon: Symbol.AddCircle)).ToArray()));
    }

    void Say(string? text) { _message.Text = text; _message.IsVisible = !string.IsNullOrEmpty(text); }

    void Add()
    {
        if (!_available()) return;
        try { _draft.Add(_adding.Text ?? ""); _adding.Text = ""; Say(null); FillEntries(); FillSuggestions(); }
        catch (BackendException e) { Say(e.Message); }
    }

    void Apply()
    {
        if (!_available() || !_draft.Supported) return;
        if (!string.IsNullOrWhiteSpace(_adding.Text))
        {
            try { _draft.Add(_adding.Text); _adding.Text = ""; Say(null); }
            catch (BackendException e) { Say(e.Message); return; }
        }
        if (_apply(_draft.Changed ? _draft.Value : _draft.Original) is { } failure) { Say(failure); return; }
        Finished = true; _close();
    }
}
