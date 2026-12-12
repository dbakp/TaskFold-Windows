using System;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Widgets;

/// <summary>
/// Draws a widget card the way the Windows widgets board lays out <see cref="WidgetTemplates.Template"/>, from the very same data
/// (<see cref="WidgetTemplates.Data"/>). Used by the off-screen preview; the real widget is drawn by Windows from the Adaptive Card.
/// </summary>
public static class WidgetCardView
{
    /// <summary>Pixel size of a widget on the board (small 2x2, medium 4x2, large 4x4 cells).</summary>
    public static Size SizeOf(WidgetSize size) => size switch { WidgetSize.Small => new Size(192, 192), WidgetSize.Medium => new Size(392, 192), _ => new Size(392, 392) };

    static string S(JsonNode? node, string key) => node?[key]?.GetValue<string>() ?? "";
    static bool B(JsonNode? node, string key) => node?[key]?.GetValue<bool>() ?? false;

    static IBrush Tone(string tone) => tone switch
    {
        "Good" => new SolidColorBrush(Color.FromRgb(0x29, 0x94, 0x38)),
        "Warning" => new SolidColorBrush(Color.FromRgb(0xC7, 0x7B, 0x12)),
        "Attention" => new SolidColorBrush(Color.FromRgb(0xC8, 0x10, 0x2E)),
        "Accent" => new SolidColorBrush(Color.FromRgb(0x2F, 0x5B, 0xD3)),
        _ => new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80)),
    };

    public static Control Build(WidgetCard card, WidgetSize size)
    {
        var data = WidgetTemplates.Data(card, size);
        var body = new StackPanel { Spacing = 2 };

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var titles = new StackPanel();
        titles.Children.Add(Ui.Text(S(data, "title"), null, false).Res(TextBlock.ForegroundProperty, "TextPrimary").With(t => { t.FontWeight = FontWeight.SemiBold; t.FontSize = 14; t.TextTrimming = TextTrimming.CharacterEllipsis; }));
        if (B(data, "hasSubtitle")) titles.Children.Add(Ui.Text(S(data, "subtitle"), null, false).Res(TextBlock.ForegroundProperty, "TextSecondary").With(t => { t.FontSize = 12; t.TextTrimming = TextTrimming.CharacterEllipsis; }));
        header.Children.Add(titles);
        if (B(data, "hasHeadline"))
        {
            var figure = new StackPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0, 0, 0) };
            figure.Children.Add(new TextBlock { Text = S(data, "headline"), FontSize = 24, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, Foreground = Tone("Accent") });
            if (B(data, "hasCaption")) figure.Children.Add(Ui.Text(S(data, "caption"), null, false).Res(TextBlock.ForegroundProperty, "TextSecondary").With(t => { t.FontSize = 12; t.HorizontalAlignment = HorizontalAlignment.Right; }));
            Grid.SetColumn(figure, 1);
            header.Children.Add(figure);
        }
        body.Children.Add(header);

        if (B(data, "hasMessage")) body.Children.Add(Ui.Text(S(data, "message")).Res(TextBlock.ForegroundProperty, "TextPrimary").With(t => { t.FontWeight = FontWeight.SemiBold; t.FontSize = 14; t.Margin = new Thickness(0, 8, 0, 0); t.MaxLines = 6; t.TextTrimming = TextTrimming.CharacterEllipsis; }));
        if (B(data, "hasHint")) body.Children.Add(Ui.Text(S(data, "hint")).Res(TextBlock.ForegroundProperty, "TextSecondary").With(t => { t.FontSize = 12; t.MaxLines = 3; t.TextTrimming = TextTrimming.CharacterEllipsis; }));

        foreach (var item in data["items"]!.AsArray())
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), Margin = new Thickness(0, 6, 0, 0) };
            row.Children.Add(new Border { Width = 3, Height = 24, CornerRadius = new CornerRadius(2), Margin = new Thickness(0, 0, 8, 0), Background = Tone(S(item, "tone")) });
            var text = new StackPanel();
            text.Children.Add(Ui.Text(S(item, "title"), null, false).Res(TextBlock.ForegroundProperty, "TextPrimary").With(t => { t.FontSize = 13; t.FontWeight = FontWeight.SemiBold; t.TextTrimming = TextTrimming.CharacterEllipsis; }));
            if (B(item, "hasDetail")) text.Children.Add(Ui.Text(S(item, "detail"), null, false).Res(TextBlock.ForegroundProperty, "TextSecondary").With(t => { t.FontSize = 12; t.TextTrimming = TextTrimming.CharacterEllipsis; }));
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            if (B(item, "hasTrailing"))
            {
                var trailing = Ui.Text(S(item, "trailing"), null, false).Res(TextBlock.ForegroundProperty, "TextSecondary").With(t => { t.FontSize = 12; t.Margin = new Thickness(8, 0, 0, 0); t.VerticalAlignment = VerticalAlignment.Center; });
                Grid.SetColumn(trailing, 2);
                row.Children.Add(trailing);
            }
            body.Children.Add(row);
        }
        if (B(data, "hasMore")) body.Children.Add(Ui.Text("+" + data["more"]!.GetValue<int>() + " more", null, false).Res(TextBlock.ForegroundProperty, "TextSecondary").With(t => { t.FontSize = 12; t.Margin = new Thickness(0, 4, 0, 0); }));

        if (B(data, "hasBars"))
        {
            var bars = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            var n = 0;
            foreach (var bar in data["bars"]!.AsArray())
            {
                bars.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
                var cell = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                cell.Children.Add(new TextBlock { Text = S(bar, "count"), FontSize = 12, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center }.Res(TextBlock.ForegroundProperty, "TextPrimary"));
                cell.Children.Add(new TextBlock { Text = S(bar, "glyph"), FontSize = 24, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Tone("Accent") });
                cell.Children.Add(new TextBlock { Text = S(bar, "label"), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center }.Res(TextBlock.ForegroundProperty, "TextSecondary"));
                Grid.SetColumn(cell, n++);
                bars.Children.Add(cell);
            }
            body.Children.Add(bars);
        }
        if (B(data, "hasMetrics"))
        {
            var metrics = new Grid { Margin = new Thickness(0, 10, 0, 0) };
            var n = 0;
            foreach (var metric in data["metrics"]!.AsArray())
            {
                metrics.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
                var cell = new StackPanel();
                cell.Children.Add(new TextBlock { Text = S(metric, "label"), FontSize = 12 }.Res(TextBlock.ForegroundProperty, "TextSecondary"));
                cell.Children.Add(new TextBlock { Text = S(metric, "value"), FontSize = 14, FontWeight = FontWeight.SemiBold }.Res(TextBlock.ForegroundProperty, "TextPrimary"));
                Grid.SetColumn(cell, n++);
                metrics.Children.Add(cell);
            }
            body.Children.Add(metrics);
        }
        if (B(data, "hasFooter")) body.Children.Add(Ui.Text(S(data, "footer")).Res(TextBlock.ForegroundProperty, "TextSecondary").With(t => { t.FontSize = 12; t.Margin = new Thickness(0, 8, 0, 0); }));

        var buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var action in data["actions"]!.AsArray().Concat(data["choices"]!.AsArray()))
        {
            var button = new Button { Content = S(action, "title"), Margin = new Thickness(0, 0, 6, 6), FontSize = 12 };
            button.Classes.Add("quiet");
            buttons.Children.Add(button);
        }
        if (buttons.Children.Count > 0) body.Children.Add(buttons);

        var dimension = SizeOf(size);
        return new Border { Width = dimension.Width, Height = dimension.Height, CornerRadius = new CornerRadius(8), Padding = new Thickness(14), ClipToBounds = true, BorderThickness = new Thickness(1), Child = body }
            .Res(Border.BackgroundProperty, "Surface").Res(Border.BorderBrushProperty, "Separator");
    }

    static T With<T>(this T value, Action<T> set) { set(value); return value; }
}
