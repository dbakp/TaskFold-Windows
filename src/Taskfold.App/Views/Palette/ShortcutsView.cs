using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;

namespace Taskfold.App.Views.Palette;

/// <summary>Keyboard shortcut reference (Help ▸ Keyboard Shortcuts, Ctrl+/): generated from the registered commands plus the task-list keys.</summary>
public sealed class ShortcutsView : UserControl
{
    public ShortcutsView() : this(Shell.Commands.Select(c => (c.Menu, Sentence(c.Title.TrimEnd('…')), GestureText.Of(c.Gesture)))) { }

    static readonly string[] ProperNouns = ["Taskfold", "Todoist", "Google", "Windows", "Microsoft", "Outlook", "Inbox"];

    /// <summary>"Open in a Window" becomes "Open in a window": sentence case, keeping product names.</summary>
    static string Sentence(string title)
    {
        var words = title.Split(' ');
        for (var i = 1; i < words.Length; i++)
            if (words[i].Length > 1 && char.IsUpper(words[i][0]) && words[i].Skip(1).All(char.IsLower) && !ProperNouns.Contains(words[i])) words[i] = char.ToLowerInvariant(words[i][0]) + words[i][1..];
        return string.Join(' ', words);
    }

    public ShortcutsView(IEnumerable<(string Menu, string Title, string Keys)> commands)
    {
        var groups = ShortcutCatalog.Build(commands);
        var left = new StackPanel { Spacing = 14 };
        var right = new StackPanel { Spacing = 14 };
        var weight = 0;
        var total = groups.Sum(g => g.Entries.Count + 2);
        foreach (var group in groups)
        {
            (weight < total / 2 ? left : right).Children.Add(Section(group));
            weight += group.Entries.Count + 2;
        }
        var columns = new Grid { ColumnDefinitions = new ColumnDefinitions("*,28,*"), Margin = new Thickness(28, 8, 28, 20) };
        columns.Children.Add(left); Grid.SetColumn(right, 2); columns.Children.Add(right);
        var title = Ui.Text("Keyboard shortcuts", "inspectorTitle"); title.Margin = new Thickness(28, 24, 28, 4);
        var note = Ui.Text("Press Ctrl+K to search for any command by name.", "note"); note.Margin = new Thickness(28, 0, 28, 8);
        var header = new StackPanel { Children = { title, note } };
        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top);
        dock.Children.Add(header);
        dock.Children.Add(new ScrollViewer { Content = columns, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        Content = dock;
    }

    static Control Section(ShortcutGroup group)
    {
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(Ui.Text(group.Title, "sectionHeader"));
        foreach (var entry in group.Entries)
        {
            var keys = new TextBlock { Text = entry.Keys.Replace(" … Ctrl+", "–"), FontSize = 12, FontFeatures = Avalonia.Media.FontFeatureCollection.Parse("tnum"), VerticalAlignment = VerticalAlignment.Center };
            keys.Res(TextBlock.ForegroundProperty, "TextPrimary"); keys.Opacity = 0.85;
            var chip = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2), Child = keys, VerticalAlignment = VerticalAlignment.Center }.Res(Border.BackgroundProperty, "ChipFill");
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(new TextBlock { Text = entry.Title, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
            Grid.SetColumn(chip, 1); row.Children.Add(chip);
            stack.Children.Add(row);
        }
        return stack;
    }
}
