using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Taskfold.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Controls.CalendarWheel.Install();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Only the real app has a desktop lifetime. The off-screen modes (--capture, --smoke-test) build this class headless,
        // so none of the startup work (instance guard, account restore, tray, shortcut, network) runs there.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            Platform.AppLifecycle.Begin(desktop, desktop.Args ?? System.Array.Empty<string>());

        base.OnFrameworkInitializationCompleted();
    }
}