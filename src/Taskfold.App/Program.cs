using Avalonia;
using Avalonia.Threading;
using System;
using System.Linq;
using Taskfold.App.Platform;
using Taskfold.Core;

namespace Taskfold.App;

static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        // The agent helper (Taskfold.exe --mcp --connection CODE): MCP over stdio, forwarded to the running app. No window, no identity, no single instance.
        if (AgentHelperArgs.IsHelper(args)) return AgentServer.RunHelper(args);

        // Off-screen modes used by CI and by development on machines without Windows:
        //   --smoke-test         build the main window off-screen and exit 0
        //   --capture=<dir>      render the preview screens to PNG files in <dir>
        // They never start the real app: no single instance, tray, shortcut, account restore or network.
        var capture = args.FirstOrDefault(a => a.StartsWith("--capture=", StringComparison.Ordinal))?["--capture=".Length..];
        if (capture is not null || args.Contains("--smoke-test") || args.Any(a => a.StartsWith("--make-icon=", StringComparison.Ordinal)))
            return Preview.Offscreen.Run(args, capture);

        // 1. App identity (Windows toasts and the taskbar group by it), 2. where the files live.
        PlatformServices.InitializeIdentity();
        try { AppPaths.Current.EnsureCreated(); } catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { /* AppHost.Create reports it later */ }

        // 2b. Crash safety: anything uncaught is logged locally (never uploaded) and the app carries on where it can.
        CrashHandler.Install(AppPaths.Current);

        // 3. One instance per user: a second launch hands its arguments (a link, --quick-add) to the first and exits.
        var instance = PlatformServices.CreateSingleInstance(a => Dispatcher.UIThread.Post(a));
        if (!instance.TryAcquire(args)) { instance.Dispose(); return 0; }
        if (args.Any(a => a.Equals(LaunchRouter.QuitFlag, StringComparison.OrdinalIgnoreCase))) { instance.Dispose(); return 0; } // nothing was running
        AppLifecycle.UseInstance(instance);

        // 4. taskfold:// links (Google sign-in comes back this way). Per user, idempotent.
        PlatformServices.RegisterProtocolIfNeeded();

        // 5. Link page titles come over the network in the real app only (the off-screen modes above never fetch).
        Taskfold.App.Services.LinkService.UseNetwork(AppPaths.Current);
        try { BuildAvaloniaApp().StartWithClassicDesktopLifetime(args); }
        finally { instance.Dispose(); }
        return 0;
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithSystemFace()
            .LogToTrace();
}
