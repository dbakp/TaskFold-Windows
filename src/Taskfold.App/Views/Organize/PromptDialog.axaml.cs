using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Taskfold.App.Services;

namespace Taskfold.App.Views.Organize;

/// <summary>Asks for one line of text (a new section name).</summary>
public partial class PromptDialog : UserControl
{
    public string? Result { get; private set; }

    public PromptDialog() => InitializeComponent();

    public PromptDialog(string title, string watermark, string initial, string ok) : this()
    {
        TitleText.Text = title;
        Input.PlaceholderText = watermark;
        Input.Text = initial;
        OkButton.Content = ok;
        AttachedToVisualTree += (_, _) => { Input.Focus(); Input.SelectAll(); };
    }

    void OnKey(object? sender, KeyEventArgs e) { if (e.Key == Key.Enter) { OnOk(sender, e); e.Handled = true; } }
    void OnCancel(object? sender, RoutedEventArgs e) { Result = null; Shell.CloseDialog(this); }

    void OnOk(object? sender, RoutedEventArgs e)
    {
        var text = Input.Text?.Trim() ?? "";
        if (text.Length == 0) { ErrorText.Text = "Enter a name."; ErrorText.IsVisible = true; return; }
        Result = text;
        Shell.CloseDialog(this);
    }

    /// <summary>Shows the prompt and returns the trimmed text, or null when cancelled.</summary>
    public static async Task<string?> AskAsync(string title, string watermark, string ok, string initial = "")
    {
        var view = new PromptDialog(title, watermark, initial, ok);
        await Shell.ShowDialogAsync(view, title, 420, 190);
        return view.Result;
    }
}
