using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using FluentIcons.Common;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings ▸ Appearance: System / Light / Dark, density, day ring and the accent (eight presets, a custom colour and recent colours).</summary>
public static class AppearancePane
{
    public static Control Build(Action? rebuild = null)
    {
        var settings = AppHost.Current.Settings;
        void Apply() => AppTheme.Apply(settings);

        var accent = settings.String(AppSettings.Accent, "rose");
        var swatches = new WrapPanel { Orientation = Orientation.Horizontal };
        var recent = new WrapPanel { Orientation = Orientation.Horizontal };
        var recentSection = new StackPanel { Spacing = 6 };
        var nameText = Ui.Text(AccentName(accent), "secondary", wrap: false);

        void Select(string value)
        {
            settings.Set(AppSettings.Accent, value); Apply();
            nameText.Text = AccentName(value);
            Paint();
        }

        Control Swatch(string value, string title, BrandRgb colour, Action<Button>? menu = null)
        {
            var dot = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(CheckRing.ToColor(colour)) };
            dot.Res(Border.BorderBrushProperty, "Separator"); dot.BorderThickness = new Thickness(1);
            var ring = new Border { CornerRadius = new CornerRadius(16), Padding = new Thickness(3), Child = dot, BorderThickness = new Thickness(2), BorderBrush = Brushes.Transparent, Tag = value };
            var button = new Button { Content = ring, Padding = new Thickness(1), Background = Brushes.Transparent, BorderThickness = new Thickness(0), Margin = new Thickness(0, 0, 6, 6), Tag = value };
            ToolTip.SetTip(button, title);
            button.Click += (_, _) => Select(value);
            menu?.Invoke(button);
            return button;
        }

        void Paint()
        {
            var current = settings.String(AppSettings.Accent, "rose");
            foreach (var panel in new[] { swatches, recent })
                foreach (var child in panel.Children.OfType<Button>())
                    if (child.Content is Border ring)
                    {
                        if (Equals(child.Tag, current)) ring.Res(Border.BorderBrushProperty, "TextPrimary"); else ring.BorderBrush = Brushes.Transparent;
                    }
        }

        void BuildRecent()
        {
            recent.Children.Clear();
            var saved = SavedAccents.Parse(settings.String(AppSettings.SavedAccents));
            foreach (var colour in saved)
            {
                var value = SavedAccents.AccentFor(colour);
                recent.Children.Add(Swatch(value, colour, Brand.AccentValue(value), b =>
                {
                    var menu = new ContextMenu();
                    menu.Items.Add(new MenuItem { Header = "Remove saved colour", Command = new Relay(() => { settings.Set(AppSettings.SavedAccents, SavedAccents.Removing(settings.String(AppSettings.SavedAccents), colour)); BuildRecent(); }) });
                    b.ContextMenu = menu;
                }));
            }
            recentSection.IsVisible = saved.Count > 0;
            Paint();
        }

        foreach (var (id, title, colour) in Brand.Accents) swatches.Children.Add(Swatch(id, title, colour));

        // A custom colour: type a hex value (RRGGBB) and apply it; it is kept in Recent.
        var hex = new TextBox { PlaceholderText = "#RRGGBB", Width = 110, MaxLength = 7 };
        const string HexHint = "Six hex digits, like #2F7DE1.";
        TextBlock? hexNote = null;
        void ApplyHex()
        {
            if (SavedAccents.Normalize(hex.Text) is not { } colour) { if (hexNote is not null) { hexNote.Text = "Enter a colour like #2F7DE1."; hexNote.Res(TextBlock.ForegroundProperty, "Danger"); } return; }
            if (hexNote is not null) { hexNote.Text = HexHint; hexNote.Res(TextBlock.ForegroundProperty, "TextSecondary"); }
            settings.Set(AppSettings.SavedAccents, SavedAccents.Adding(settings.String(AppSettings.SavedAccents), colour));
            BuildRecent(); Select(SavedAccents.AccentFor(colour));
        }
        hex.KeyDown += (_, e) => { if (e.Key == Key.Enter) { e.Handled = true; ApplyHex(); } };
        var custom = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { hex, Ui.Action("Use colour", ApplyHex) } };
        var preview = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), IsVisible = false }.Res(Border.BorderBrushProperty, "Separator");
        hex.TextChanged += (_, _) =>
        {
            if (SavedAccents.Normalize(hex.Text) is { } c) { preview.Background = new SolidColorBrush(CheckRing.ToColor(Brand.AccentValue(SavedAccents.AccentFor(c)))); preview.IsVisible = true; }
            else preview.IsVisible = false;
        };
        custom.Children.Insert(0, preview);
        var customRow = Ui.Row("Custom colour", HexHint, custom);
        hexNote = (TextBlock)customRow.Children.OfType<StackPanel>().First().Children[1];

        recentSection.Children.Add(Ui.Note("Recent colours"));
        recentSection.Children.Add(recent);
        BuildRecent();

        var look = Ui.Card(
            Ui.Row("Theme", "Follow Windows, or always use light or dark.", Ui.Segmented([("System", "system"), ("Light", "light"), ("Dark", "dark")], settings.String(AppSettings.Appearance, "system"), v => { settings.Set(AppSettings.Appearance, v); Apply(); }), icon: Symbol.WeatherMoon),
            Ui.Row("Density", "How much space lists and rows take.", Ui.Segmented([("Compact", "compact"), ("Comfortable", "roomy")], settings.String(AppSettings.Density, "roomy"), v => settings.Set(AppSettings.Density, v)), icon: Symbol.TextLineSpacing));

        var accents = Ui.Card(
            Ui.Row("Accent colour", null, nameText),
            Ui.Body(new StackPanel { Spacing = 6, Children = { swatches, recentSection } }),
            customRow);
        var today = Ui.Card(Ui.Row("Day ring", "The ring on Today that fills as you plan and finish your day.", Ui.Switch(settings.Bool(AppSettings.ShowDayRing, true), v => settings.Set(AppSettings.ShowDayRing, v))));
        Paint();
        return Ui.TitledPage("Appearance", look, Ui.Heading("Accent"), accents, Ui.Heading("Today"), today);
    }

    static string AccentName(string accent)
        => Brand.Accents.FirstOrDefault(a => a.Id == accent) is { Name: { } n } ? n : accent.StartsWith("custom:", StringComparison.Ordinal) ? "Custom" : accent;
}
