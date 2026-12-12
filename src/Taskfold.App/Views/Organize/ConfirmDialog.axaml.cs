using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Taskfold.App.Services;

namespace Taskfold.App.Views.Organize;

/// <summary>A small confirmation: a title, a sentence saying what happens, Cancel and a confirm button (crimson when destructive).</summary>
public partial class ConfirmDialog : UserControl
{
    public bool Confirmed { get; private set; }

    public ConfirmDialog() => InitializeComponent();

    public ConfirmDialog(string title, string message, string confirm, bool destructive = true) : this()
    {
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirm;
        ConfirmButton.Classes.Remove("primary");
        ConfirmButton.Classes.Add(destructive ? "danger" : "primary");
        // Delete is never the Enter button: Cancel takes it. A non-destructive confirm keeps Enter.
        CancelButton.IsDefault = destructive;
        ConfirmButton.IsDefault = !destructive;
    }

    void OnCancel(object? sender, RoutedEventArgs e) { Confirmed = false; Shell.CloseDialog(this); }
    void OnConfirm(object? sender, RoutedEventArgs e) { Confirmed = true; Shell.CloseDialog(this); }

    /// <summary>Shows the confirmation as a dialog over the main window and returns whether the user confirmed.</summary>
    public static async Task<bool> AskAsync(string title, string message, string confirm, bool destructive = true)
    {
        var view = new ConfirmDialog(title, message, confirm, destructive);
        var lines = (int)Math.Ceiling(message.Length / 54.0);
        await Shell.ShowDialogAsync(view, title, 440, 128 + 20 * lines);
        return view.Confirmed;
    }
}
