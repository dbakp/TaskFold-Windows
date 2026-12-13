using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>Small builders for the code-built detail editor (theme brushes, labels, buttons).</summary>
static class K
{
    public static IBrush Brush(string key, IBrush? fallback = null)
        => Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush b ? b : fallback ?? Brushes.Gray;

    public static TextBlock Text(string text, string? cls = null, string? foreground = null, FontWeight? weight = null, double? size = null, bool wrap = true)
    {
        var block = new TextBlock { Text = text, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis };
        if (cls is not null) foreach (var c in cls.Split(' ')) block.Classes.Add(c);
        if (foreground is not null) block.Foreground = Brush(foreground);
        if (weight is { } w) block.FontWeight = w;
        if (size is { } s) block.FontSize = s;
        return block;
    }

    public static Button Btn(string text, Action click, string cls = "quiet small")
    {
        var button = new Button { Content = text };
        foreach (var c in cls.Split(' ')) button.Classes.Add(c);
        button.Click += (_, _) => click();
        return button;
    }

    public static Button IconBtn(Symbol symbol, string tip, Action click, double size = 14)
    {
        var button = new Button { Content = new SymbolIcon { Symbol = symbol, FontSize = size } };
        button.Classes.Add("ghost");
        button.Padding = new Thickness(6);
        ToolTip.SetTip(button, tip);
        Avalonia.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    public static Border Panel(Control child)
    {
        var border = new Border { Child = child };
        border.Classes.Add("panel");
        return border;
    }

    public static StackPanel Stack(double spacing = 6, params Control[] children)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    public static StackPanel Wrap(double spacing, params Control[] children)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = spacing };
        foreach (var c in children) panel.Children.Add(c);
        return panel;
    }

    /// <summary>A line with content on the left and a trailing control.</summary>
    public static Grid Split(Control left, Control right)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        left.VerticalAlignment = VerticalAlignment.Center;
        right.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(left);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    public static Control Divider() => new Border { Height = 1, Background = Brush("Separator"), Margin = new Thickness(0, 6) };

    public static ComboBox Combo(IEnumerable<string> items, int selected, Action<int> changed, double? width = null)
    {
        var box = new ComboBox { ItemsSource = new List<string>(items), SelectedIndex = selected, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (width is { } w) { box.Width = w; box.HorizontalAlignment = HorizontalAlignment.Left; }
        var ready = false;
        box.SelectionChanged += (_, _) => { if (ready && box.SelectedIndex >= 0) changed(box.SelectedIndex); };
        ready = true;
        return box;
    }

    /// <summary>A length of time in the "1h 30m" style (the same everywhere: Estimate, Spent, chips).</summary>
    public static string Minutes(int minutes) => FeatureSupport.Duration(minutes);

    /// <summary>A date and time for a stamp ("12 Dec, 14:30" or "12 Dec, 2:30 PM"): the clock follows the person's regional short-time pattern.</summary>
    public static string Stamp(DateTimeOffset instant, bool withYear = false)
    {
        var local = instant.ToLocalTime();
        return local.ToString(withYear ? "d MMM yyyy" : "d MMM", CultureInfo.CurrentCulture) + ", " + TimeFormat.Short(local.DateTime);
    }
}
