using System;
using System.Linq;
using Avalonia;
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
/// First-run welcome, one card as on the Mac: the app mark, a line about the starter project, how far along it is with a peek at its
/// first three tasks, "Show me" (opens the project) and "I know my way around" (also Escape).
/// </summary>
public sealed class WelcomeView : UserControl
{
    public const int PeekCount = 3;

    public WelcomeView(bool localMode, Action show, Action skip, Starter.Progress? progress = null)
    {
        progress ??= new Starter.Progress(new System.Collections.Generic.HashSet<Starter.Key>());
        var stack = new StackPanel { Spacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(32, 28, 32, 22) };

        try
        {
            stack.Children.Add(new Image { Source = new Bitmap(AssetLoader.Open(new Uri("avares://Taskfold/Assets/Icon/taskfold-256.png"))), Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Center });
        }
        catch { /* no icon in this build */ }
        var title = Ui.Text("Welcome to Taskfold", "contentTitle");
        title.HorizontalAlignment = HorizontalAlignment.Center; title.TextAlignment = TextAlignment.Center; title.Margin = new Thickness(0, 16, 0, 0);
        var lead = Ui.Text("Your starter project will show you around. It takes about two minutes.", "secondary");
        lead.TextAlignment = TextAlignment.Center; lead.HorizontalAlignment = HorizontalAlignment.Center; lead.MaxWidth = 340; lead.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(title); stack.Children.Add(lead);

        var peek = new StackPanel { Spacing = 10, Margin = new Thickness(16) };
        peek.Children.Add(StarterProgressBar.Line(progress.Count, progress.Total));
        foreach (var key in Starter.Keys.Take(PeekCount))
        {
            var done = progress.Done.Contains(key);
            var icon = new SymbolIcon { Symbol = done ? Symbol.CheckmarkCircle : Symbol.Circle, FontSize = 18, VerticalAlignment = VerticalAlignment.Center }.Res(SymbolIcon.ForegroundProperty, done ? "Accent" : "TextSecondary");
            var line = new TextBlock { Text = Starter.CopyFor(key, localMode).Title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, TextDecorations = done ? TextDecorations.Strikethrough : null };
            if (done) line.Res(TextBlock.ForegroundProperty, "TextSecondary");
            peek.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { icon, line } });
        }
        var card = Ui.Card(peek);
        card.Margin = new Thickness(0, 22, 0, 0);
        stack.Children.Add(card);

        var showMe = Ui.Action("Show me", show, "primary");
        showMe.IsDefault = true; showMe.HorizontalAlignment = HorizontalAlignment.Stretch; showMe.HorizontalContentAlignment = HorizontalAlignment.Center; showMe.Margin = new Thickness(0, 22, 0, 0);
        var know = Ui.Action("I know my way around", skip, "ghost");
        know.HorizontalAlignment = HorizontalAlignment.Center; know.Margin = new Thickness(0, 10, 0, 0);
        var note = Ui.Note("Bring it back any time from Help > Show starter project");
        note.HorizontalAlignment = HorizontalAlignment.Center; note.TextAlignment = TextAlignment.Center; note.Margin = new Thickness(0, 8, 0, 0);
        stack.Children.Add(showMe); stack.Children.Add(know); stack.Children.Add(note);
        Content = stack;
    }
}
