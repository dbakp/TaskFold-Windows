using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using Taskfold.App.Controls;
using Taskfold.Core;

namespace Taskfold.App.Services;

/// <summary>Applies Settings ▸ Appearance: System / Light / Dark and the accent.</summary>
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
        ApplyAccent(app, settings.String(AppSettings.Accent, "rose"));
        app.ActualThemeVariantChanged -= OnVariantChanged;
        app.ActualThemeVariantChanged += OnVariantChanged;
        _settings = settings;
    }

    static AppSettings? _settings;
    static void OnVariantChanged(object? sender, System.EventArgs e)
    {
        if (Application.Current is { } app && _settings is { } s) ApplyAccent(app, s.String(AppSettings.Accent, "rose"));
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
        app.Resources["AccentTint"] = new SolidColorBrush(CheckRing.ToColor(text), dark ? 0.16 : 0.12);
    }
}
