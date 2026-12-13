using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Controls;

namespace Taskfold.App.Preview;

/// <summary>A gallery of the shared tokens and global control styles (docs/THEME_TOKENS.md): type ramp, button states, focus ring, switches, priority rings, status colours.</summary>
public static class ThemePreviews
{
    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("theme-gallery", Gallery);
    }

    static TextBlock T(string text, string? classes = null)
    {
        var t = new TextBlock { Text = text };
        if (classes is not null) foreach (var c in classes.Split(' ')) t.Classes.Add(c);
        return t;
    }

    static Button B(string text, string? classes = null)
    {
        var b = new Button { Content = text };
        if (classes is not null) foreach (var c in classes.Split(' ')) b.Classes.Add(c);
        return b;
    }

    static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        row.Children.AddRange(children);
        return row;
    }

    static Border Swatch(string key)
    {
        var s = new Border { Width = 64, Height = 28, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1) };
        s.Bind(Border.BackgroundProperty, s.GetResourceObservable(key));
        s.Bind(Border.BorderBrushProperty, s.GetResourceObservable("Separator"));
        ToolTip.SetTip(s, key);
        return s;
    }

    static Window Gallery()
    {
        var focused = B("Keyboard focus");
        var disabled = B("Disabled", "quiet"); disabled.IsEnabled = false;
        var panel = new StackPanel { Spacing = 14, Margin = new Thickness(24) };
        panel.Children.Add(T("Title 28 (screen title)", "screenTitle"));
        panel.Children.Add(T("Dialog title 20 semibold", "dialogTitle"));
        panel.Children.Add(T("Subtitle 20", "subtitle"));
        panel.Children.Add(T("Body strong 14 semibold", "bodyStrong"));
        panel.Children.Add(T("Body 14: the quick brown fox jumps over the lazy dog"));
        panel.Children.Add(T("Caption 12 secondary. Times 09:30 10:45 11:15 (numeric)", "caption secondary numeric"));
        panel.Children.Add(Row(B("Primary", "primary"), B("Default"), B("Quiet", "quiet"), B("Ghost", "ghost"), B("Link", "link"), B("Delete", "danger"), disabled, focused));
        panel.Children.Add(Row(new ToggleSwitch { IsChecked = true }, new ToggleSwitch { IsChecked = false }, new CheckBox { Content = "Check box", IsChecked = true }, new TextBox { Width = 180, PlaceholderText = "Text box" }));
        var rings = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var p in new[] { 1, 2, 3, 4 }) { rings.Children.Add(new CheckRing { Priority = p, Diameter = 22 }); rings.Children.Add(new CheckRing { Priority = p, Diameter = 22, IsChecked = true }); }
        panel.Children.Add(Row(rings));
        var status = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var key in new[] { "Accent", "Positive", "Warning", "Caution", "Negative", "Info", "Priority2", "Priority3", "HoverFill", "PressedFill", "SelectionFill", "DisabledFill", "FocusRing" }) status.Children.Add(Swatch(key));
        panel.Children.Add(status);
        var list = new ListBox { Width = 320, Height = 96, ItemsSource = new[] { "List item", "Hover or selected item", "Third item" }, SelectedIndex = 1 };
        panel.Children.Add(list);

        var border = new Border { Child = panel };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("Ground"));
        var window = new Window { Width = 900, Height = 640, Content = border };
        window.Opened += (_, _) => focused.Focus(NavigationMethod.Tab);
        return window;
    }
}
