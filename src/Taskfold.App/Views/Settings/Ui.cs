using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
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

    // ---- The settings grid. One set of numbers, used by every form-like screen, so rows line up across pages.
    // Card: 8 radius, 1px hairline border. Row: 16 side inset, 12 vertical, title 14 primary, description 13 secondary,
    // controls right-aligned on the same 16 inset. Groups: 14 semibold heading, 28 above and 8 below.

    /// <summary>Side and vertical inset of a card row; custom bodies use it too so their content lines up with row titles.</summary>
    public static readonly Thickness RowInset = new(16, 12);

    /// <summary>A group heading: 14 semibold primary ink, more room above than below.</summary>
    public static TextBlock Heading(string text) => new TextBlock { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 14, Margin = new Thickness(2, 16, 0, 0) }.Res(TextBlock.ForegroundProperty, "TextPrimary");

    /// <summary>A rounded card with its rows separated by hairlines inset to the text edge.</summary>
    public static Border Card(params Control?[] rows)
    {
        var stack = new StackPanel();
        var first = true;
        foreach (var row in rows.OfType<Control>())
        {
            if (!first) stack.Children.Add(new Border { Height = 1, Margin = new Thickness(RowInset.Left, 0, 0, 0) }.Res(Border.BackgroundProperty, "Separator"));
            stack.Children.Add(row);
            first = false;
        }
        var card = new Border { CornerRadius = new CornerRadius(8), Child = stack, ClipToBounds = true }.Res(Border.BackgroundProperty, "Surface");
        card.BorderThickness = new Thickness(1);
        card.Res(Border.BorderBrushProperty, "Separator");
        return card;
    }

    /// <summary>A card row: optional icon, title and optional description on the left, a control right-aligned on the row inset.</summary>
    public static Grid Row(string title, string? note = null, Control? trailing = null, bool disabled = false, Symbol? icon = null)
    {
        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock { Text = title, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        if (note is not null) left.Children.Add(Note(note));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = RowInset, MinHeight = note is null ? 28 : 36 };
        if (icon is { } symbol)
        {
            var glyph = new SymbolIcon { Symbol = symbol, FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            glyph.Res(TemplatedControl.ForegroundProperty, "TextSecondary");
            grid.Children.Add(glyph);
        }
        Grid.SetColumn(left, 1);
        grid.Children.Add(left);
        if (trailing is not null)
        {
            trailing.VerticalAlignment = VerticalAlignment.Center; trailing.HorizontalAlignment = HorizontalAlignment.Right; trailing.Margin = new Thickness(24, 0, 0, 0);
            Grid.SetColumn(trailing, 2);
            grid.Children.Add(trailing);
        }
        if (disabled) grid.Opacity = 0.5;
        return grid;
    }

    /// <summary>A compact comparison row for counts: title left, number right in primary ink, about 40px tall.</summary>
    public static Grid CountRow(string title, string value)
    {
        var number = new TextBlock { Text = value, FontSize = 14, TextAlignment = TextAlignment.Right };
        number.Res(TextBlock.ForegroundProperty, "TextPrimary");
        var row = Row(title, null, number);
        row.Margin = new Thickness(RowInset.Left, 8); row.MinHeight = 24;
        return row;
    }

    /// <summary>
    /// A row that opens something (a dialog, another page): the whole row is the button, with a chevron at the right,
    /// as in Windows Settings. The chevron already says "opens something", so titles carry no ellipsis.
    /// </summary>
    public static Control LinkRow(string title, Action click, string? note = null, Symbol? icon = null, bool enabled = true, bool danger = false)
    {
        var chevron = new SymbolIcon { Symbol = Symbol.ChevronRight, FontSize = 14 };
        chevron.Res(TemplatedControl.ForegroundProperty, "TextSecondary");
        var row = Row(title, note, chevron, icon: icon);
        row.Margin = new Thickness(0);
        var button = new Button
        {
            Content = row, IsEnabled = enabled, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = RowInset, CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(0), Background = Brushes.Transparent,
        };
        button.Classes.Add("ghost");
        button.Res(TemplatedControl.ForegroundProperty, danger ? "Danger" : "TextPrimary");
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>A card row made of a full-width custom body, on the row inset.</summary>
    public static Control Body(Control content, Thickness? margin = null)
    {
        content.Margin = margin ?? RowInset;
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
        // The Fluent template reserves a 154px column for on/off text, which pushed every switch ~110px in from the card edge.
        toggle.Resources["ToggleSwitchThemeMinWidth"] = 0.0;
        toggle.Resources["ToggleSwitchPreContentMargin"] = new GridLength(0);
        toggle.Resources["ToggleSwitchPostContentMargin"] = new GridLength(0);
        if (changed is not null) toggle.IsCheckedChanged += (_, _) => changed(toggle.IsChecked == true);
        return toggle;
    }

    /// <summary>One width for every settings dropdown so control edges line up between rows and pages.</summary>
    public const double ControlWidth = 180;

    public static ComboBox Combo(IEnumerable<(string Label, string Value)> items, string selected, Action<string> changed, double width = ControlWidth, bool enabled = true)
    {
        width = ControlWidth;
        var list = items.ToList();
        var box = new ComboBox { ItemsSource = list.Select(i => i.Label).ToList(), SelectedIndex = Math.Max(0, list.FindIndex(i => i.Value == selected)), MinWidth = width, Width = width, IsEnabled = enabled };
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

    /// <summary>A full-width button row inside a card. Same look as <see cref="LinkRow"/>, kept for existing callers.</summary>
    public static Control ActionRow(string label, Action click, Symbol? icon = null, bool enabled = true, bool danger = false)
        => LinkRow(label.TrimEnd('…').TrimEnd('.'), click, icon: icon, enabled: enabled, danger: danger);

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

    /// <summary>A scrolling page of cards with the standard side margins. Settings pages pass their title; other screens leave it out.</summary>
    public static ScrollViewer Page(params Control?[] content) => TitledPage(null, content);

    /// <summary>A scrolling page under a page title (28 title face: the one large thing on a settings page).</summary>
    public static ScrollViewer TitledPage(string? title, params Control?[] content)
    {
        var stack = new StackPanel { Spacing = 8 };
        if (title is not null) stack.Children.Add(new TextBlock { Text = title, Classes = { "contentTitle" }, Margin = new Thickness(2, 0, 0, 12) });
        var firstContent = true;
        foreach (var c in content.OfType<Control>())
        {
            // A leading group heading would stack its top margin on the title gap; the page title already provides the rest.
            if (firstContent && c is TextBlock lead && lead.FontWeight == FontWeight.SemiBold) lead.Margin = new Thickness(2, 0, 0, 0);
            firstContent = false;
            stack.Children.Add(c);
        }
        // Left-aligned column that fills the window up to 720: a capped star column beside an empty one.
        // (A left-aligned panel with MaxWidth would shrink to its content; a stretched one would centre.)
        var column = new Grid { Margin = new Thickness(32, title is null ? 16 : 28, 32, 32) };
        column.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star) { MaxWidth = 720 });
        column.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        column.Children.Add(stack);
        return new ScrollViewer { Content = column, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    public static Control Pill(string text, string background = "ChipFill")
    {
        var label = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeight.SemiBold };
        label.Res(TextBlock.ForegroundProperty, "TextSecondary");
        return new Border { CornerRadius = new CornerRadius(20), Padding = new Thickness(8, 3), Child = label, HorizontalAlignment = HorizontalAlignment.Left }.Res(Border.BackgroundProperty, background);
    }
}
