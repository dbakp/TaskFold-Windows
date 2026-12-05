using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Controls;
using Taskfold.Core;

namespace Taskfold.App.Views.Organize;

/// <summary>The eight project identity hues as round swatches; the stored colour of the record is the chosen hue's hex.</summary>
public sealed class ColourSwatches : UserControl
{
    string? _stored;

    /// <summary>The stored colour (hex or a Todoist name). Setting it selects the nearest hue.</summary>
    public string? Stored { get => _stored; set { _stored = value; Rebuild(); } }

    /// <summary>Raised with the hex the user picked.</summary>
    public event Action<string>? Picked;

    public ColourSwatches() => ActualThemeVariantChanged += (_, _) => Rebuild();

    string? SelectedId => ProjectPalette.Rgb(_stored) is { } rgb ? ProjectPalette.Nearest(rgb).Id : null;

    void Rebuild()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var panel = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var hue in ProjectPalette.Hues)
        {
            var selected = hue.Id == SelectedId;
            var fill = new SolidColorBrush(CheckRing.ToColor(hue.Pair.Value(dark)));
            var button = new Button
            {
                Width = 28, Height = 28, Padding = new Thickness(0), Margin = new Thickness(0, 0, 8, 6), CornerRadius = new CornerRadius(14),
                Background = fill, BorderThickness = new Thickness(selected ? 2 : 0),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                Content = selected ? new SymbolIcon { Symbol = Symbol.Checkmark, FontSize = 14, Foreground = Brushes.White } : null,
            };
            if (selected) button.BorderBrush = OrganizeUi.Brush("TextPrimary") ?? Brushes.Black;
            ToolTip.SetTip(button, hue.Name);
            Avalonia.Automation.AutomationProperties.SetName(button, hue.Name);
            var color = hue.Pair.Light.Hex.ToLowerInvariant();
            button.Click += (_, _) => { _stored = color; Rebuild(); Picked?.Invoke(color); };
            panel.Children.Add(button);
        }
        Content = panel;
    }
}
