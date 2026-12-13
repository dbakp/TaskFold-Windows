using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Taskfold.App.Services;

namespace Taskfold.App.Views.Organize;

/// <summary>A small confirmation: a title, a sentence saying what happens (and whether Ctrl+Z can take it back), Cancel and a confirm button (filled danger when destructive).</summary>
public partial class ConfirmDialog : UserControl
{
    public bool Confirmed { get; private set; }

    public ConfirmDialog() => InitializeComponent();

    public ConfirmDialog(string title, string message, string confirm, bool destructive = true, bool? undoable = null) : this()
    {
        Frame.Title = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirm;
        if (undoable is { } can) { NoteText.Text = can ? "You can undo this with Ctrl+Z." : "This can't be undone."; NoteText.IsVisible = true; }
        if (destructive) Views.DialogParts.DialogFrame.MakeDestructive(ConfirmButton);
        // Delete is never the Enter button: Cancel takes it. A non-destructive confirm keeps Enter.
        CancelButton.IsDefault = destructive;
        ConfirmButton.IsDefault = !destructive;
    }

    void OnCancel(object? sender, RoutedEventArgs e) { Confirmed = false; Shell.CloseDialog(this); }
    void OnConfirm(object? sender, RoutedEventArgs e) { Confirmed = true; Shell.CloseDialog(this); }

    /// <summary>Shows the confirmation as a dialog over the main window and returns whether the user confirmed.</summary>
    public static async Task<bool> AskAsync(string title, string message, string confirm, bool destructive = true, bool? undoable = null)
    {
        var view = new ConfirmDialog(title, message, confirm, destructive, undoable);
        await Shell.ShowDialogAsync(view, title, 440, 480);
        return view.Confirmed;
    }
}
