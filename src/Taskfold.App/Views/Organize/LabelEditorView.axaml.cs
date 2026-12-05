using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>Create or edit a label (name, colour, favourite); delete removes it from every task that carries it.</summary>
public partial class LabelEditorView : UserControl
{
    readonly JsonObject _record;
    readonly bool _isNew;

    public LabelEditorView() : this(OrganizeActions.NewLabel()) { }

    public LabelEditorView(JsonObject record)
    {
        InitializeComponent();
        _record = record.Clone();
        _isNew = AppHost.Current.Find("labels", record.Id()) is null;
        TitleText.Text = _isNew ? "New Label" : "Edit Label";
        NameBox.Text = _record.StrOr("name");
        Swatches.Stored = _record.Str("color");
        Swatches.Picked += hex => _record["color"] = hex;
        FavoriteBox.IsChecked = OrganizeActions.IsFavorite(TaskScope.Label(_record.Id()));
        DeleteButton.IsVisible = !_isNew;
        SaveButton.IsEnabled = NameBox.Text?.Trim().Length > 0;
        NameBox.TextChanged += (_, _) => { SaveButton.IsEnabled = NameBox.Text?.Trim().Length > 0; OrganizeUi.Error(ErrorText, null); };
        AttachedToVisualTree += (_, _) => { NameBox.Focus(); NameBox.CaretIndex = NameBox.Text?.Length ?? 0; };
    }

    void OnKey(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter && SaveButton.IsEnabled) { OnSave(sender, e); e.Handled = true; } }
    void OnCancel(object? sender, RoutedEventArgs e) => Shell.CloseDialog(this);

    async void OnSave(object? sender, RoutedEventArgs e)
    {
        var edited = _record.Clone();
        edited["name"] = NameBox.Text?.Trim() ?? "";
        SaveButton.IsEnabled = false;
        var error = await OrganizeActions.SaveLabelAsync(edited);
        if (error is null)
        {
            var scope = TaskScope.Label(edited.Id());
            if (OrganizeActions.IsFavorite(scope) != (FavoriteBox.IsChecked == true)) await OrganizeActions.ToggleFavoriteAsync(scope);
            Shell.CloseDialog(this);
        }
        else { SaveButton.IsEnabled = true; OrganizeUi.Error(ErrorText, error); }
    }

    async void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (await OrganizeDialogs.ConfirmDeleteLabelAsync(_record)) Shell.CloseDialog(this);
    }
}
