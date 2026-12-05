using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Taskfold.App.Services;

namespace Taskfold.App.Views.Settings;

/// <summary>Small modal prompts used by Settings and Data.</summary>
public static class Dialogs
{
    /// <summary>Owner for dialogs: the focused app window, else the main window.</summary>
    public static Window? Owner => Shell.Window;

    /// <summary>Shows a window modally over the owner (or on its own when there is none).</summary>
    public static async Task ShowAsync(Window dialog, Window? owner = null)
    {
        owner ??= Owner;
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape && !e.Handled) { e.Handled = true; dialog.Close(); } };
        if (owner is not null && owner.IsVisible) await dialog.ShowDialog(owner); else dialog.Show();
    }

    /// <summary>A window with the standard dialog chrome around <paramref name="content"/>.</summary>
    public static Window Make(string title, Control content, double width, double? height = null)
    {
        var window = new Window
        {
            Title = title, Content = content, Width = width, CanResize = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = height is null ? SizeToContent.Height : SizeToContent.Manual,
        };
        if (height is { } h) window.Height = h;
        return window;
    }

    /// <summary>Asks a yes/no question. The destructive choice is never the default.</summary>
    public static async Task<bool> ConfirmAsync(string title, string message, string confirm, bool danger = false, string cancel = "Cancel")
    {
        var result = false;
        var window = Make(title, new Border(), 420);
        var yes = Ui.Action(confirm, () => { result = true; window.Close(); }, danger ? "quiet" : "primary");
        if (danger) yes.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "Danger");
        var no = Ui.Action(cancel, () => window.Close(), danger ? "primary" : "quiet");
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } };
        window.Content = new StackPanel { Margin = new Thickness(24), Spacing = 12, Children = { Ui.Text(title, "inspectorTitle"), Ui.Text(message, "secondary"), buttons } };
        await ShowAsync(window);
        return result;
    }

    /// <summary>Shows a message with one OK button.</summary>
    public static Task MessageAsync(string title, string message)
    {
        var window = Make(title, new Border(), 420);
        window.Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 12,
            Children = { Ui.Text(title, "inspectorTitle"), Ui.Text(message, "secondary"), new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Children = { Ui.Action("OK", () => window.Close(), "primary") } } },
        };
        return ShowAsync(window);
    }
}
