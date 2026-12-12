using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using Starter = Taskfold.Core.Onboarding;

namespace Taskfold.App.Views.Onboarding;

/// <summary>First-run welcome: offers the starter project, or gets out of the way.</summary>
public sealed class WelcomeView : UserControl
{
    public WelcomeView(bool localMode, Action show, Action skip, Starter.Progress? progress = null)
    {
        var stack = new StackPanel { Spacing = 14, Margin = new Thickness(32, 28, 32, 24) };
        var title = Ui.Text("Try Taskfold with a starter project", "contentTitle");
        var lead = Ui.Text($"{Starter.Keys.Count} tasks that check themselves off as you try them.", "secondary");
        stack.Children.Add(title); stack.Children.Add(lead);

        var rows = Starter.Keys.Select(key =>
        {
            var copy = Starter.CopyFor(key, localMode);
            var done = progress?.Done.Contains(key) == true;
            var icon = new SymbolIcon { Symbol = done ? Symbol.CheckmarkCircle : Symbol.Circle, FontSize = 18, VerticalAlignment = VerticalAlignment.Center }.Res(SymbolIcon.ForegroundProperty, done ? "Accent" : "TextSecondary");
            var line = new TextBlock { Text = copy.Title, VerticalAlignment = VerticalAlignment.Center, TextDecorations = done ? TextDecorations.Strikethrough : null, TextTrimming = TextTrimming.CharacterEllipsis };
            if (done) line.Res(TextBlock.ForegroundProperty, "TextSecondary");
            return (Control?)new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(14, 7), Children = { icon, line } };
        }).ToArray();
        var heading = Ui.Heading(progress is null ? "Your starter project" : $"{progress.Count} of {progress.Total} done");
        heading.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(heading);
        stack.Children.Add(Ui.Card(rows));
        stack.Children.Add(Ui.Note("Delete the project any time."));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        buttons.Children.Add(Ui.Action("I know my way around", skip));
        buttons.Children.Add(Ui.Action("Show me", show, "primary"));
        stack.Children.Add(buttons);
        Content = stack;
    }
}
