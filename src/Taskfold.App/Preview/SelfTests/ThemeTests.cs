using System;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Theme tokens (docs/THEME_TOKENS.md): every published token resolves in both themes, the type ramp has no size under 12, priority rings clear 3:1.</summary>
internal static class ThemeTests
{
    public static void Run() => Group("theme", Tokens);

    static readonly string[] Brushes =
    [
        "TextPrimary", "TextSecondary", "TextTertiary", "Ground", "Surface", "Cell", "Sidebar", "Separator", "HoverFill", "PressedFill", "SelectionFill", "DisabledFill", "DisabledText",
        "WindowInactiveText", "Positive", "Negative", "Warning", "Caution", "Info", "Danger", "Success", "Priority1", "Priority2", "Priority3", "Priority4",
    ];

    static void Tokens()
    {
        var app = Application.Current!;
        foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            var missing = 0;
            foreach (var key in Brushes) if (!app.TryGetResource(key, variant, out var v) || v is not IBrush) { missing++; Console.WriteLine($"     missing {key} in {variant}"); }
            Check(missing == 0, $"every colour token resolves in {variant}");
        }
        Check(app.TryGetResource("FocusRing", null, out var ring) && ring is IBrush, "FocusRing resolves");
        Check(app.TryGetResource("MotionFast", null, out var fast) && fast is double f && f >= 0 && app.TryGetResource("MotionNormal", null, out var normal) && normal is double n && n >= f, "MotionFast and MotionNormal resolve (0 when animations are off)");
        foreach (var key in new[] { "FontCaption", "FontBody", "FontBodyStrong", "FontSubtitle", "FontTitle", "FontDisplay", "FontSubheadline", "FontFootnote", "FontCaption2", "FontDialogTitle" })
            Check(app.TryGetResource(key, null, out var size) && size is double d && d >= 12, $"{key} is at least 12");

        // Non-text contrast: P2 and P3 ring colours against the card in each theme.
        BrandRgb Rgb(string key, ThemeVariant v) { app.TryGetResource(key, v, out var b); var c = ((ISolidColorBrush)b!).Color; return new BrandRgb(c.R / 255.0, c.G / 255.0, c.B / 255.0); }
        foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            foreach (var p in new[] { "Priority2", "Priority3" })
                Check(Rgb(p, variant).Contrast(Rgb("Cell", variant)) >= 3.0, $"{p} ring is at least 3:1 on the card in {variant}");
    }
}
