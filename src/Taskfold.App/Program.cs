using Avalonia;
using System;
using System.Linq;

namespace Taskfold.App;

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // Off-screen modes used by CI and by development on machines without Windows:
        //   --smoke-test         build the main window off-screen and exit 0
        //   --capture=<dir>      render the preview screens to PNG files in <dir>
        var capture = args.FirstOrDefault(a => a.StartsWith("--capture=", StringComparison.Ordinal))?["--capture=".Length..];
        if (capture is not null || args.Contains("--smoke-test") || args.Any(a => a.StartsWith("--make-icon=", StringComparison.Ordinal)))
            return Preview.Offscreen.Run(args, capture);

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
