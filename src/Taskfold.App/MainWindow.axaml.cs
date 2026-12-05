using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.App.Views;

namespace Taskfold.App;

/// <summary>Shows the sign-in screen or the workspace, following the account mode.</summary>
public partial class MainWindow : Window
{
    AccountMode? _shown;

    public MainWindow()
    {
        InitializeComponent();
        Shell.Window = this;
        var host = AppHost.Current;
        host.AccountChanged += Show;
        Show();
    }

    void Show()
    {
        var host = AppHost.Current;
        var signedIn = host.Mode != AccountMode.SignedOut;
        if (_shown is { } was && (was != AccountMode.SignedOut) == signedIn && Root.Content is not null) { _shown = host.Mode; return; }
        _shown = host.Mode;
        Root.Content = signedIn ? new WorkspaceView(host) : new AuthView();
    }
}
