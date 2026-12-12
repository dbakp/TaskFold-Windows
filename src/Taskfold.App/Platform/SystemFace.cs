using System;
using System.IO;
using Avalonia;
using Avalonia.Media;

namespace Taskfold.App.Platform;

/// <summary>
/// Makes the Windows UI face the default for everything that is not styled with BodyFace: canvases (the time grid, charts) and
/// Fluent controls. Without it Avalonia's default is Inter, so those parts drew in a second face next to Segoe UI. Segoe UI
/// Variable ships with Windows 11; Windows 10 and Windows Server (CI) have Segoe UI. Inter stays registered as the last
/// fallback, and stays the default on machines without Windows fonts (off-screen renders on a Mac).
/// </summary>
public static class SystemFace
{
    public static AppBuilder WithSystemFace(this AppBuilder builder)
    {
        builder = builder.WithInterFont();
        if (DefaultFamily() is not { } family) return builder;
        return builder.With(new FontManagerOptions
        {
            DefaultFamilyName = family,
            FontFallbacks = [new FontFallback { FontFamily = new FontFamily("Segoe UI") }, new FontFallback { FontFamily = new FontFamily("fonts:Inter#Inter") }],
        });
    }

    static string? DefaultFamily()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var fonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        if (File.Exists(Path.Combine(fonts, "SegUIVar.ttf"))) return "Segoe UI Variable Text";
        if (File.Exists(Path.Combine(fonts, "segoeui.ttf"))) return "Segoe UI";
        return null;
    }
}
