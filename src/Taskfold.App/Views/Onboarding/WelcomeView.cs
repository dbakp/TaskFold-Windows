using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Views.Settings;
using Starter = Taskfold.Core.Onboarding;

namespace Taskfold.App.Views.Onboarding;

/// <summary>
/// First-run welcome: the app mark, a short promise, a peek at the starter project (how far along it is and its first steps),
/// "Get started" (opens the project, the one accent button, right-most) and "Skip" (also Escape), then a quiet line saying where to find it again.
/// Everything is left-aligned on one 32 px edge.
/// </summary>
public sealed class WelcomeView : UserControl
{
    public const int PeekCount = 3;

    public WelcomeView(bool localMode, Action show, Action skip, Starter.Progress? progress = null)
    {
        progress ??= new Starter.Progress(new System.Collections.Generic.HashSet<Starter.Key>());
        var stack = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(32, 28, 32, 24) };

        try
        {
            stack.Children.Add(new Image { Source = new Bitmap(AssetLoader.Open(new Uri("avares://Taskfold/Assets/Icon/taskfold-256.png"))), Width = 48, Height = 48, HorizontalAlignment = HorizontalAlignment.Left });
        }
        catch { /* no icon in this build */ }
        var title = Ui.Text("Welcome to Taskfold", "contentTitle");
        title.Margin = new Thickness(0, 16, 0, 0);
        var lead = Ui.Text("A short starter project shows you the essentials. It takes about two minutes.", "secondary");
        lead.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(title); stack.Children.Add(lead);

        // The starter project: one heading, the progress, then its first steps as a plain list (numbers for what is left, a check for what is done).
        var heading = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 26, 0, 10) };
        heading.Children.Add(Ui.Text("Your starter project", "sectionHeader"));
        var count = StarterProgressBar.CountText(progress.Count, progress.Total);
        Grid.SetColumn(count, 1); heading.Children.Add(count);
        stack.Children.Add(heading);
        stack.Children.Add(new StarterProgressBar(progress.Count, progress.Total));

        var steps = new StackPanel { Spacing = 10, Margin = new Thickness(0, 16, 0, 0) };
        var number = 0;
        foreach (var key in Starter.Keys.Take(PeekCount))
        {
            number++;
            var done = progress.Done.Contains(key);
            Control marker = done
                ? new SymbolIcon { Symbol = Symbol.CheckmarkCircle, FontSize = 20, VerticalAlignment = VerticalAlignment.Center }.Res(SymbolIcon.ForegroundProperty, "Accent")
                : new Border
                {
                    Width = 20, Height = 20, CornerRadius = new CornerRadius(10), VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock { Text = number.ToString(), FontSize = 12, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }.Res(TextBlock.ForegroundProperty, "TextPrimary"),
                }.Res(Border.BackgroundProperty, "ChipFill");
            var line = new TextBlock { Text = Starter.CopyFor(key, localMode).Title, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextDecorations = done ? TextDecorations.Strikethrough : null };
            if (done) line.Res(TextBlock.ForegroundProperty, "TextSecondary");
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12, Children = { marker, line } };
            Grid.SetColumn(line, 1);
            steps.Children.Add(row);
        }
        if (progress.Total > PeekCount)
            steps.Children.Add(new TextBlock { Text = $"and {progress.Total - PeekCount} more", Margin = new Thickness(32, 0, 0, 0) }.Res(TextBlock.ForegroundProperty, "TextSecondary"));
        stack.Children.Add(steps);

        var skipButton = Ui.Action("Skip", skip, "quiet");
        skipButton.IsCancel = true;
        var start = Ui.Action("Get started", show, "primary");
        start.IsDefault = true;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 28, 0, 0), Children = { skipButton, start } };
        var note = Ui.Text("Bring it back any time from Help > Show starter project.", "tertiary meta");
        note.Margin = new Thickness(0, 12, 0, 0);
        stack.Children.Add(buttons); stack.Children.Add(note);
        Content = stack;
    }
}
