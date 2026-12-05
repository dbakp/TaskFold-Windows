using Avalonia.Controls;

namespace Taskfold.App.Views;

/// <summary>A calm placeholder shown until the account has been restored.</summary>
public partial class LoadingView : UserControl
{
    public LoadingView() => InitializeComponent();

    /// <summary>Replaces the line under the title (for example after a slow start).</summary>
    public string Text { get => Message.Text ?? ""; set => Message.Text = value; }
}
