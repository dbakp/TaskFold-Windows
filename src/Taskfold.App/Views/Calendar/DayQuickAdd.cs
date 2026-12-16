using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Controls;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>
/// The calendar's inline quick-add field for one day (a month cell, a day column, the day panel). Natural language works as in the
/// main composer (the commit goes through <c>TaskActions.AddAsync</c>, which parses it). Enter adds the task and keeps the field open
/// for the next one, an empty Enter adds nothing, Esc closes it, clicking away adds what was typed and closes it.
/// </summary>
public sealed class DayQuickAdd : Border
{
    public TextBox Box { get; }

    /// <summary>The words the person kept as text (Esc on a suggestion, a click on a marked word); the add leaves those groups alone.</summary>
    public QuickComposer Declines { get; } = new();

    /// <param name="commit">Adds the typed text; the second argument is the parser groups the person kept as text.</param>
    /// <param name="declined">Groups kept as text in the draft being carried over a rebuild.</param>
    public DayQuickAdd(DateOnly day, DateOnly today, string watermark, Func<string, ISet<string>, Task> commit, Action close, string? projectId = null, string? draft = null, int caret = 0, IEnumerable<string>? declined = null)
    {
        Day = day;
        Box = new TextBox
        {
            Watermark = watermark, FontSize = 12.5, Padding = new Thickness(8, 5), MinHeight = 0, MinWidth = 0,
            Background = Ui.B("Surface"), BorderBrush = Ui.B("Crimson"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Tag = "quickadd",
        };
        var tip = $"Adds to {Models.ShellModel.ShortDay(day, today)} · Enter to add, Esc to close";
        ToolTip.SetTip(Box, tip);
        Avalonia.Automation.AutomationProperties.SetName(Box, "Add task to " + Models.ShellModel.ShortDay(day, today));
        if (!string.IsNullOrEmpty(draft) && declined is not null) Declines.Decline(declined);
        QuickCompletionPopup.Attach(Box, () => projectId, declines: Declines);
        QuickHighlight.Mark(Box, () => projectId, declines: Declines);
        Box.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                var text = Box.Text ?? "";
                if (text.Trim().Length == 0) return;
                var kept = Declines.Disabled();
                Box.Text = "";
                await commit(text, kept);
            }
            else if (e.Key == Key.Escape) { e.Handled = true; Box.Text = ""; close(); }
        };
        Box.LostFocus += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            // A rebuild of the calendar replaces the field (and focuses the new one); only a real click-away closes it.
            if (TopLevel.GetTopLevel(Box) is null || Box.IsKeyboardFocusWithin) return;
            // Click-away commits what was typed (like Enter); an empty field just closes.
            var text = Box.Text ?? "";
            if (text.Trim().Length > 0) { var kept = Declines.Disabled(); Box.Text = ""; _ = commit(text, kept); }
            close();
        }, DispatcherPriority.Input);
        // A draft carried over a rebuild of the calendar: the text and the caret are put back before the field takes focus.
        if (!string.IsNullOrEmpty(draft)) { Box.Text = draft; Box.CaretIndex = Math.Clamp(caret, 0, draft.Length); }
        Child = Box;
        AttachedToVisualTree += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            Box.Focus();
            if (!string.IsNullOrEmpty(draft)) { Box.CaretIndex = Math.Clamp(caret, 0, draft.Length); Box.ClearSelection(); }
        }, DispatcherPriority.Input);
        Margin = new Thickness(0, 0, 0, 4);
    }

    public DateOnly Day { get; }

    /// <summary>The "+ Add task" ghost row (Windows list style): quiet until hovered.</summary>
    public static Control GhostRow(string text, string tip, Action click)
    {
        var icon = new SymbolIcon { Symbol = Symbol.Add, FontSize = 14, Foreground = Ui.B("Crimson"), VerticalAlignment = VerticalAlignment.Center };
        var label = Ui.Text(text, 13, "TextSecondary");
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(icon); row.Children.Add(label);
        var button = new Button
        {
            Content = row, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(8, 0), MinHeight = 32, CornerRadius = new CornerRadius(6),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Tag = "addrow",
        };
        button.PointerEntered += (_, _) => { button.Background = Ui.B("HoverFill"); label.Foreground = Ui.B("TextPrimary"); };
        button.PointerExited += (_, _) => { button.Background = Brushes.Transparent; label.Foreground = Ui.B("TextSecondary"); };
        ToolTip.SetTip(button, tip);
        Avalonia.Automation.AutomationProperties.SetName(button, text);
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>The hover "+" of a month cell: small, accent, top-right.</summary>
    public static Button CellPlus(string tip, Action click)
    {
        var button = new Button
        {
            Content = new SymbolIcon { Symbol = Symbol.Add, FontSize = 12, Foreground = Ui.B("Crimson") },
            Width = 24, Height = 24, Padding = new Thickness(0), CornerRadius = new CornerRadius(6), IsVisible = false, Tag = "cellplus",
            Background = Ui.Tint(Ui.B("Crimson"), 0.1), BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 5, 0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, tip);
        Avalonia.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, e) => { e.Handled = true; click(); };
        return button;
    }
}
