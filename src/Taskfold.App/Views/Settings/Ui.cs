using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;

namespace Taskfold.App.Views.Settings;

/// <summary>Small builders for the form-like screens of this area (Settings, Data, onboarding) so they look alike.</summary>
public static class Ui
{
    /// <summary>Binds a brush property to a theme resource (follows light/dark and accent changes).</summary>
    public static T Res<T>(this T control, AvaloniaProperty property, string key) where T : Control
    {
        control.Bind(property, control.GetResourceObservable(key));
        return control;
    }

    public static TextBlock Text(string text, string? classes = null, bool wrap = true)
    {
        var block = new TextBlock { Text = text, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap };
        if (classes is not null) foreach (var c in classes.Split(' ')) block.Classes.Add(c);
        return block;
    }

    public static TextBlock Note(string text) => Text(text, "note");

    public static TextBlock Heading(string text) => new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, Margin = new Thickness(4, 14, 0, 2) }.Res(TextBlock.ForegroundProperty, "TextSecondary");

    /// <summary>A rounded card with its rows separated by hairlines.</summary>
    public static Border Card(params Control?[] rows)
    {
        var stack = new StackPanel();
        var first = true;
        foreach (var row in rows.OfType<Control>())
        {
            if (!first) stack.Children.Add(new Border { Height = 1, Margin = new Thickness(14, 0, 0, 0) }.Res(Border.BackgroundProperty, "Separator"));
            stack.Children.Add(row);
            first = false;
        }
        var card = new Border { CornerRadius = new CornerRadius(10), Child = stack, ClipToBounds = true }.Res(Border.BackgroundProperty, "Surface");
        card.BorderThickness = new Thickness(1);
        card.Res(Border.BorderBrushProperty, "Separator");
        return card;
    }

    /// <summary>A card row: title and optional note on the left, a control on the right.</summary>
    public static Grid Row(string title, string? note = null, Control? trailing = null, bool disabled = false)
    {
        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(Text(title));
        if (note is not null) left.Children.Add(Note(note));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(14, 10), MinHeight = 24 };
        grid.Children.Add(left);
        if (trailing is not null)
        {
            trailing.VerticalAlignment = VerticalAlignment.Center; trailing.Margin = new Thickness(16, 0, 0, 0);
            Grid.SetColumn(trailing, 1);
            grid.Children.Add(trailing);
        }
        if (disabled) grid.Opacity = 0.5;
        return grid;
    }

    /// <summary>A card row made of a full-width custom body.</summary>
    public static Control Body(Control content, Thickness? margin = null)
    {
        content.Margin = margin ?? new Thickness(14, 10);
        return content;
    }

    /// <summary>The current accent fill/on-accent brush (read when the control is built).</summary>
    public static IBrush? Brush(string key) => Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) ? value as IBrush : null;

    /// <summary>Makes a toggle or toggle button use the app accent when checked instead of the Fluent blue.</summary>
    public static T Accented<T>(this T control) where T : Control
    {
        if (Brush("AccentFill") is { } fill && Brush("OnAccent") is { } on)
            foreach (var key in new[] { "ToggleSwitchFillOn", "ToggleSwitchFillOnPointerOver", "ToggleSwitchFillOnPressed", "ToggleSwitchFillOnDisabled",
                "ToggleButtonBackgroundChecked", "ToggleButtonBackgroundCheckedPointerOver", "ToggleButtonBackgroundCheckedPressed", "ToggleButtonBackgroundCheckedDisabled",
                "ToggleButtonBorderBrushChecked", "ToggleButtonBorderBrushCheckedPointerOver", "ToggleButtonBorderBrushCheckedPressed" })
                control.Resources[key] = fill;
        if (Brush("OnAccent") is { } onBrush)
            foreach (var key in new[] { "ToggleButtonForegroundChecked", "ToggleButtonForegroundCheckedPointerOver", "ToggleButtonForegroundCheckedPressed" })
                control.Resources[key] = onBrush;
        return control;
    }

    public static ToggleSwitch Switch(bool on, Action<bool>? changed = null, bool enabled = true)
    {
        var toggle = new ToggleSwitch { IsChecked = on, OnContent = null, OffContent = null, IsEnabled = enabled, MinWidth = 0 }.Accented();
        if (changed is not null) toggle.IsCheckedChanged += (_, _) => changed(toggle.IsChecked == true);
        return toggle;
    }

    public static ComboBox Combo(IEnumerable<(string Label, string Value)> items, string selected, Action<string> changed, double width = 200, bool enabled = true)
    {
        var list = items.ToList();
        var box = new ComboBox { ItemsSource = list.Select(i => i.Label).ToList(), SelectedIndex = Math.Max(0, list.FindIndex(i => i.Value == selected)), MinWidth = width, IsEnabled = enabled };
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0 && box.SelectedIndex < list.Count) changed(list[box.SelectedIndex].Value); };
        return box;
    }

    public static Button Action(string label, Action click, string? classes = "quiet", bool enabled = true, Symbol? icon = null)
    {
        var button = new Button { IsEnabled = enabled };
        if (icon is { } symbol)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new SymbolIcon { Symbol = symbol, FontSize = 16 });
            row.Children.Add(new TextBlock { Text = label });
            button.Content = row;
        }
        else button.Content = label;
        if (classes is not null) foreach (var c in classes.Split(' ')) button.Classes.Add(c);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>A full-width button row inside a card (like a Mac form button).</summary>
    public static Control ActionRow(string label, Action click, Symbol? icon = null, bool enabled = true, bool danger = false)
    {
        var button = Action(label, click, "ghost", enabled, icon);
        button.HorizontalAlignment = HorizontalAlignment.Stretch; button.HorizontalContentAlignment = HorizontalAlignment.Left;
        button.Padding = new Thickness(14, 10); button.CornerRadius = new CornerRadius(0);
        if (danger) button.Res(TemplatedControl.ForegroundProperty, "Danger");
        else button.Res(TemplatedControl.ForegroundProperty, "TextPrimary");
        return button;
    }

    /// <summary>Segmented choice: one option is selected; <paramref name="changed"/> runs on a click.</summary>
    public static Control Segmented(IReadOnlyList<(string Label, string Value)> options, string selected, Action<string> changed, double minWidth = 70)
    {
        var host = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(2) }.Res(Border.BackgroundProperty, "ChipFill");
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        var buttons = new List<(Button Button, string Value)>();
        void Paint(string value)
        {
            foreach (var (button, v) in buttons)
            {
                var on = v == value;
                if (on) button.Res(TemplatedControl.BackgroundProperty, "Surface"); else button.Background = Brushes.Transparent;
                button.FontWeight = on ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }
        foreach (var (label, value) in options)
        {
            var button = new Button { Content = label, MinWidth = minWidth, Padding = new Thickness(12, 5), HorizontalContentAlignment = HorizontalAlignment.Center, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(0) };
            button.Res(TemplatedControl.ForegroundProperty, "TextPrimary");
            button.Click += (_, _) => { Paint(value); changed(value); };
            buttons.Add((button, value));
            panel.Children.Add(button);
        }
        Paint(selected);
        host.Child = panel;
        return host;
    }

    /// <summary>A scrolling page of cards with the standard side margins.</summary>
    public static ScrollViewer Page(params Control?[] content)
    {
        var stack = new StackPanel { Spacing = 8, Margin = new Thickness(24, 12, 24, 24), MaxWidth = 640 };
        foreach (var c in content.OfType<Control>()) stack.Children.Add(c);
        return new ScrollViewer { Content = stack, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    public static Control Pill(string text, string background = "ChipFill")
    {
        var label = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeight.SemiBold };
        label.Res(TextBlock.ForegroundProperty, "TextSecondary");
        return new Border { CornerRadius = new CornerRadius(20), Padding = new Thickness(8, 2), Child = label, HorizontalAlignment = HorizontalAlignment.Left }.Res(Border.BackgroundProperty, background);
    }
}
