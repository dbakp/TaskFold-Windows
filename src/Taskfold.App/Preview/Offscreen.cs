using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Taskfold.App.Platform;

namespace Taskfold.App.Preview;

/// <summary>
/// Renders windows without a display, using the real Skia renderer. Nothing on the user's screen is
/// captured: the PNG comes straight from the window's own frame buffer.
/// </summary>
public static class Offscreen
{
    public static int Run(string[] args, string? captureDirectory)
    {
        try
        {
            AppBuilder.Configure<App>()
                .UseSkia()
                .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .WithSystemFace()
                .SetupWithoutStarting();

            // Fixture workspaces are empty or hand-made: the first-run check must not seed a starter project into them.
            Views.Onboarding.OnboardingController.Automatic = false;

            var icon = args.FirstOrDefault(a => a.StartsWith("--make-icon=", StringComparison.Ordinal))?["--make-icon=".Length..];
            if (icon is not null) { IconMaker.Write(icon); return 0; }

            if (args.Contains("--self-test"))
            {
                // A Windows-subsystem program has no console in CI: TASKFOLD_SELFTEST_LOG sends the report to a file instead.
                if (Environment.GetEnvironmentVariable("TASKFOLD_SELFTEST_LOG") is { Length: > 0 } log)
                {
                    var writer = new StreamWriter(log) { AutoFlush = true };
                    Console.SetOut(writer); Console.SetError(writer);
                    try { return SelfTest.Run(); }
                    catch (Exception e) { writer.WriteLine("FAILED with exception: " + e); return 1; }
                }
                return SelfTest.Run();
            }

            var dark = args.Contains("--dark");
            Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;

            Services.AppTheme.Apply(new Services.AppSettings(Path.Combine(Path.GetTempPath(), "taskfold-preview-settings-" + Environment.ProcessId + ".json")));
            Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;

            foreach (var (name, make) in PreviewScreens.All(args))
            {
                var window = make();
                window.Show();
                Settle();
                if (Environment.GetEnvironmentVariable("TF_DBG") is not null) Console.Error.WriteLine($"DBG {name} {window.Bounds} sizeToContent={window.SizeToContent} client={window.ClientSize} content={((Control?)window.Content)?.Bounds}");
                if (captureDirectory is not null)
                {
                    Directory.CreateDirectory(captureDirectory);
                    using var frame = window.CaptureRenderedFrame();
                    frame?.Save(Path.Combine(captureDirectory, name + (dark ? "-dark" : "") + ".png"));
                }
                window.Close();
                Settle();
                if (captureDirectory is null) break; // smoke test: the main window is enough
            }
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static void Settle()
    {
        for (var i = 0; i < 6; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }
}
