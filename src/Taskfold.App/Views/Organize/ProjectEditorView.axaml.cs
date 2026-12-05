using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>Create or edit a project: name, colour, description, parent, favourite, archive; delete with a confirmation.</summary>
public partial class ProjectEditorView : UserControl
{
    readonly JsonObject _record;
    readonly bool _isNew;
    readonly bool _owner;
    List<ProjectItem> _choices = [];

    public ProjectEditorView() : this(OrganizeActions.NewProject()) { }

    public ProjectEditorView(JsonObject record)
    {
        InitializeComponent();
        _record = record.Clone();
        var existing = AppHost.Current.Find("projects", record.Id());
        _isNew = existing is null;
        _owner = OrganizeActions.IsOwner(_record);
        TitleText.Text = _isNew ? "New Project" : "Edit Project";
        NameBox.Text = _record.StrOr("name");
        DescriptionBox.Text = _record.StrOr("description");
        Swatches.Stored = _record.Str("color");
        Swatches.Picked += hex => _record["color"] = hex;
        FavoriteBox.IsChecked = OrganizeActions.IsFavorite(TaskScope.Project(_record.Id()));
        DeleteButton.IsVisible = !_isNew && _owner;
        ArchivePanel.IsVisible = !_isNew && _owner;
        ArchivedBox.IsChecked = _record.Bool("is_archived");
        BuildParents();
        ParentBox.SelectionChanged += (_, _) => ParentNote.IsVisible = ParentBox.SelectedIndex > 0;
        ParentNote.IsVisible = ParentBox.SelectedIndex > 0;
        SaveButton.IsEnabled = NameBox.Text?.Trim().Length > 0;
        NameBox.TextChanged += (_, _) => { SaveButton.IsEnabled = NameBox.Text?.Trim().Length > 0; OrganizeUi.Error(ErrorText, null); };
        AttachedToVisualTree += (_, _) => { NameBox.Focus(); NameBox.CaretIndex = NameBox.Text?.Length ?? 0; };
    }

    void BuildParents()
    {
        var all = OrganizeActions.Projects;
        var probe = _record.Clone(); if (probe.StrOr("name").Trim().Length == 0) probe["name"] = "New project";
        _choices = ProjectTree.ParentChoices(probe, OrganizeActions.UserId, all);
        var items = new List<string> { "Top level" };
        items.AddRange(_choices.Select(c => OrganizeUi.Indented(c.Project.StrOr("name"), c.Depth)));
        var current = _record.StrOr("parent_id");
        var index = current.Length == 0 ? 0 : _choices.FindIndex(c => c.Id == current) + 1;
        if (current.Length > 0 && index == 0)
        {
            items.Add(all.FirstOrDefault(p => p.Id() == current)?.StrOr("name") is { Length: > 0 } name ? name : "Unavailable parent");
            index = items.Count - 1;
        }
        ParentBox.ItemsSource = items;
        ParentBox.SelectedIndex = index;
        ParentBox.IsEnabled = _owner;
    }

    string ChosenParent()
    {
        var i = ParentBox.SelectedIndex;
        if (i <= 0) return "";
        return i - 1 < _choices.Count ? _choices[i - 1].Id : _record.StrOr("parent_id");
    }

    void OnKey(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter && SaveButton.IsEnabled) { OnSave(sender, e); e.Handled = true; } }
    void OnCancel(object? sender, RoutedEventArgs e) => Shell.CloseDialog(this);

    async void OnSave(object? sender, RoutedEventArgs e)
    {
        var edited = _record.Clone();
        edited["name"] = NameBox.Text?.Trim() ?? "";
        var description = DescriptionBox.Text?.Trim() ?? "";
        if (description != _record.StrOr("description")) edited["description"] = description;
        var parent = ChosenParent();
        if (parent != _record.StrOr("parent_id")) edited["parent_id"] = parent.Length == 0 ? null : parent;
        if (ArchivePanel.IsVisible) edited["is_archived"] = ArchivedBox.IsChecked == true;
        SaveButton.IsEnabled = false;
        var error = await OrganizeActions.SaveProjectAsync(edited, FavoriteBox.IsChecked == true);
        if (error is null) Shell.CloseDialog(this);
        else { SaveButton.IsEnabled = true; OrganizeUi.Error(ErrorText, error); }
    }

    async void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (await OrganizeDialogs.ConfirmDeleteProjectAsync(_record)) Shell.CloseDialog(this);
    }
}
