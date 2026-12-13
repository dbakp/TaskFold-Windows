using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Taskfold.App.Controls;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>Applies Settings ▸ Appearance: System / Light / Dark and the accent, plus the Windows contrast theme and the animation setting.</summary>
public static class AppTheme
{
    public static void Apply(AppSettings settings)
    {
        var app = Application.Current;
        if (app is null) return;
        app.RequestedThemeVariant = settings.String(AppSettings.Appearance, "system") switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
        _settings = settings;
        Refresh(app);
        app.ActualThemeVariantChanged -= OnVariantChanged;
        app.ActualThemeVariantChanged += OnVariantChanged;
        if (app.PlatformSettings is { } platform)
        {
            platform.ColorValuesChanged -= OnColorValuesChanged;
            platform.ColorValuesChanged += OnColorValuesChanged;
        }
    }

    /// <summary>True while a Windows contrast theme is on (or TASKFOLD_FORCE_HC=1 for previews): tokens map to the system colours.</summary>
    public static bool HighContrast { get; private set; }

    /// <summary>True when Windows "Animation effects" is off: MotionFast and MotionNormal are 0.</summary>
    public static bool ReducedMotion { get; private set; }

    /// <summary>The ring and highlight colours views that draw custom visuals (CheckRing, DayRing) should use instead of the brand colours when <see cref="HighContrast"/> is on.</summary>
    public static Color? ContrastInk => HighContrast ? WindowsAppearance.Current().WindowText : null;

    static AppSettings? _settings;
    static void OnVariantChanged(object? sender, System.EventArgs e)
    {
        if (Application.Current is { } app) Refresh(app);
    }

    static void OnColorValuesChanged(object? sender, Avalonia.Platform.PlatformColorValues e)
    {
        if (Application.Current is { } app) Avalonia.Threading.Dispatcher.UIThread.Post(() => Refresh(app));
    }

    static void Refresh(Application app)
    {
        if (_settings is not { } s) return;
        ApplyAccent(app, s.String(AppSettings.Accent, "rose"));
        ApplyMotion(app);
        ApplyContrast(app);
    }

    static void SetSystemAccent(Application app, Color c)
    {
        Color Mix(Color with, double t) => Color.FromRgb((byte)(c.R + (with.R - c.R) * t), (byte)(c.G + (with.G - c.G) * t), (byte)(c.B + (with.B - c.B) * t));
        app.Resources["SystemAccentColor"] = c;
        app.Resources["SystemAccentColorDark1"] = Mix(Colors.Black, 0.12);
        app.Resources["SystemAccentColorDark2"] = Mix(Colors.Black, 0.24);
        app.Resources["SystemAccentColorDark3"] = Mix(Colors.Black, 0.36);
        app.Resources["SystemAccentColorLight1"] = Mix(Colors.White, 0.14);
        app.Resources["SystemAccentColorLight2"] = Mix(Colors.White, 0.30);
        app.Resources["SystemAccentColorLight3"] = Mix(Colors.White, 0.46);
    }

    static void ApplyMotion(Application app)
    {
        ReducedMotion = !WindowsAppearance.AnimationsEnabled();
        app.Resources["MotionFast"] = ReducedMotion ? 0.0 : 120.0;
        app.Resources["MotionNormal"] = ReducedMotion ? 0.0 : 200.0;
    }

    static readonly string[] ContrastKeys =
    [
        "TextPrimary", "TextSecondary", "TextTertiary", "Ground", "Surface", "Cell", "Sidebar", "SurfaceSunken", "Separator", "SelectionFill", "HoverFill", "PressedFill",
        "ChipFill", "Tray", "DisabledFill", "DisabledText", "DisabledBorder", "WindowInactiveText", "Crimson", "CrimsonOnTint", "CrimsonTint", "CrimsonFill", "OnCrimsonFill",
        "Danger", "Negative", "Success", "Positive", "Warning", "Caution", "Info", "Priority1", "Priority2", "Priority3", "Priority4",
        "DateOverdue", "DateToday", "DateTomorrow", "DateThisWeek", "DateLater",
        "ListBoxItemBackgroundPointerOver", "ListBoxItemBackgroundPressed", "ListBoxItemBackgroundSelected", "ListBoxItemBackgroundSelectedPointerOver", "ListBoxItemBackgroundSelectedPressed",
        "MenuFlyoutItemBackgroundPointerOver", "MenuFlyoutItemBackgroundPressed", "TextControlElevationBorderBrush", "TextControlBorderBrush", "TextControlBorderBrushPointerOver", "TextControlPlaceholderForeground", "TextControlPlaceholderForegroundPointerOver", "TextControlPlaceholderForegroundFocused",
    ];

    /// <summary>Windows contrast themes: every token maps to a system colour (Window, WindowText, Highlight, HighlightText, GrayText, Hotlight); accent fills and tints are dropped.</summary>
    static void ApplyContrast(Application app)
    {
        var forced = Environment.GetEnvironmentVariable("TASKFOLD_FORCE_HC") == "1";
        HighContrast = forced || app.PlatformSettings?.GetColorValues().ContrastPreference == Avalonia.Platform.ColorContrastPreference.High;
        if (!HighContrast)
        {
            foreach (var key in ContrastKeys) app.Resources.Remove(key);
            return;
        }
        var p = WindowsAppearance.Current();
        SolidColorBrush B(Color c, double opacity = 1) => new(c, opacity);
        var text = B(p.WindowText);
        var window = B(p.Window);
        var map = new Dictionary<string, IBrush>
        {
            ["TextPrimary"] = text, ["TextSecondary"] = text, ["TextTertiary"] = text,
            ["Ground"] = window, ["Surface"] = window, ["Cell"] = window, ["Sidebar"] = window, ["SurfaceSunken"] = B(p.GrayText, 0.25), ["Separator"] = B(p.WindowText),
            ["SelectionFill"] = B(p.GrayText, 0.5), ["HoverFill"] = B(p.GrayText, 0.25), ["PressedFill"] = B(p.GrayText, 0.4), ["ChipFill"] = B(p.GrayText, 0.25), ["Tray"] = B(p.GrayText, 0.15),
            ["DisabledFill"] = B(p.Window), ["DisabledText"] = B(p.GrayText), ["DisabledBorder"] = B(p.GrayText), ["WindowInactiveText"] = B(p.GrayText),
            ["Crimson"] = B(p.Hotlight), ["CrimsonOnTint"] = B(p.Hotlight), ["CrimsonTint"] = B(p.GrayText, 0.25), ["CrimsonFill"] = B(p.Highlight), ["OnCrimsonFill"] = B(p.HighlightText),
            ["Danger"] = text, ["Negative"] = text, ["Success"] = text, ["Positive"] = text, ["Warning"] = text, ["Caution"] = text, ["Info"] = text,
            ["Priority1"] = text, ["Priority2"] = text, ["Priority3"] = text, ["Priority4"] = text,
            ["DateOverdue"] = B(p.Hotlight), ["DateToday"] = text, ["DateTomorrow"] = text, ["DateThisWeek"] = text, ["DateLater"] = text,
            ["ListBoxItemBackgroundPointerOver"] = B(p.GrayText, 0.25), ["ListBoxItemBackgroundPressed"] = B(p.GrayText, 0.4), ["ListBoxItemBackgroundSelected"] = B(p.GrayText, 0.5),
            ["ListBoxItemBackgroundSelectedPointerOver"] = B(p.GrayText, 0.55), ["ListBoxItemBackgroundSelectedPressed"] = B(p.GrayText, 0.6),
            ["MenuFlyoutItemBackgroundPointerOver"] = B(p.GrayText, 0.25), ["MenuFlyoutItemBackgroundPressed"] = B(p.GrayText, 0.4),
            ["TextControlElevationBorderBrush"] = B(p.WindowText), ["TextControlBorderBrush"] = B(p.WindowText), ["TextControlBorderBrushPointerOver"] = B(p.WindowText), ["TextControlPlaceholderForeground"] = B(p.GrayText), ["TextControlPlaceholderForegroundPointerOver"] = B(p.GrayText), ["TextControlPlaceholderForegroundFocused"] = B(p.GrayText),
        };
        foreach (var (key, brush) in map) app.Resources[key] = brush;
        app.Resources["Accent"] = B(p.Hotlight);
        app.Resources["AccentFill"] = B(p.Highlight);
        app.Resources["OnAccent"] = B(p.HighlightText);
        app.Resources["AccentTint"] = B(p.GrayText, 0.25);
        app.Resources["AccentTintSubtle"] = B(p.GrayText, 0.25);
        app.Resources["FocusRing"] = B(p.Hotlight);
        SetSystemAccent(app, p.Highlight);
    }

    static void ApplyAccent(Application app, string accent)
    {
        var dark = app.ActualThemeVariant == ThemeVariant.Dark;
        // The brand accent uses the crimson pair; any other accent is adapted to 4.5:1 for text use.
        BrandRgb text, fill;
        if (accent == "rose") { text = Brand.Crimson.Value(dark); fill = Brand.CrimsonFill.Value(dark); }
        else { text = Brand.AdaptiveAccent(accent, dark); fill = Brand.AccentValue(accent); }
        app.Resources["Accent"] = new SolidColorBrush(CheckRing.ToColor(text));
        app.Resources["AccentFill"] = new SolidColorBrush(CheckRing.ToColor(fill));
        app.Resources["OnAccent"] = new SolidColorBrush(CheckRing.ToColor(Brand.TextOn(fill)));
        // Standard controls (switches, selected buttons, focus rings) follow the same accent.
        SetSystemAccent(app, CheckRing.ToColor(fill));
        // Selected text: the accent at about a third of its strength (Windows 11 style), never a solid block.
        var tint = CheckRing.ToColor(text);
        app.Resources["TextControlSelectionHighlightColor"] = Color.FromArgb((byte)(dark ? 0x66 : 0x52), tint.R, tint.G, tint.B);
        app.Resources["AccentTint"] = new SolidColorBrush(CheckRing.ToColor(text), dark ? 0.16 : 0.12);
        // The selected list row: a quieter wash than AccentTint so a whole row of it never reads as a pink block (hover is neutral, so the two stay distinct).
        app.Resources["AccentTintSubtle"] = new SolidColorBrush(CheckRing.ToColor(text), dark ? 0.10 : 0.07);
        // Keyboard focus ring: the accent in its text form, which clears 4.5:1 (so well over the 3:1 a focus indicator needs).
        app.Resources["FocusRing"] = new SolidColorBrush(CheckRing.ToColor(text));
    }
}
