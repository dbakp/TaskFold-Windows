using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Taskfold.App.Controls;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>Small helpers for building the Daily screens in code with theme-aware colours.</summary>
static class Ui
{
    public static bool Dark => Application.Current?.ActualThemeVariant == ThemeVariant.Dark;

    /// <summary>Binds a brush property to a theme resource so it follows light/dark.</summary>
    public static T Res<T>(this T control, AvaloniaProperty property, string key) where T : Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }

    public static TextBlock Text(string text, string? cls = null, double size = 0, FontWeight? weight = null, string? brush = null, bool wrap = false)
    {
        var t = new TextBlock { Text = text, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (cls is not null) t.Classes.Add(cls);
        if (size > 0) t.FontSize = size;
        if (weight is { } w) t.FontWeight = w;
        if (brush is not null) t.Res(TextBlock.ForegroundProperty, brush);
        return t;
    }

    public static Button Button(string text, Action click, string? cls = null, object? icon = null)
    {
        var b = new Button { Content = text };
        if (icon is not null) b.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { (Control)icon, new TextBlock { Text = text } } };
        if (cls is not null) b.Classes.Add(cls);
        b.Click += (_, _) => click();
        return b;
    }

    public static Border Card(Control child, double padding = 14, string fill = "Surface", bool border = true)
        => new Border { Padding = new Thickness(padding), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(border ? 1 : 0), Child = child }
            .Res(Border.BackgroundProperty, fill).Res(Border.BorderBrushProperty, "Separator");

    /// <summary>A theme brush by resource key, resolved for the control's theme variant (for custom drawing).</summary>
    public static IBrush Brush(Control c, string key, double opacity = 1)
    {
        IBrush brush = Brushes.Gray;
        if (c.TryFindResource(key, c.ActualThemeVariant, out var v) && v is IBrush b) brush = b;
        return opacity >= 1 ? brush : brush is ISolidColorBrush solid ? new SolidColorBrush(solid.Color, opacity * solid.Opacity) : brush;
    }

    public static IBrush Brand(BrandPair pair) => new SolidColorBrush(CheckRing.ToColor(pair.Value(Dark)));
    public static IBrush Brand(BrandPair pair, double opacity) => new SolidColorBrush(CheckRing.ToColor(pair.Value(Dark)), opacity);
}
