using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Rows;

/// <summary>
/// The parts of a task row that cards share (board, Upcoming, the calendar's blocks, chips and day panel): the hover actions (Schedule and "…"),
/// the clickable date in its nearness colour, the indicators, the ring with the project colour, the done look while a completion lingers,
/// the fold, and the flash of a new task. The list row uses the same data (<see cref="TaskIndicators"/>, <see cref="RowDates"/>), the same
/// styles (Theme/RowStyles.axaml: rowAction, rowDate, rowDateButton, hoverRow) and the same popover and menu.
/// </summary>
internal static class TaskCardParts
{
    // ---- Look ----

    /// <summary>True while the task is checked, or was a moment ago and is still being shown (the linger).</summary>
    public static bool DrawnDone(JsonObject task) => task.Bool("completed") || CompletionLinger.IsLingering(task.Id());

    static IBrush Res(string key) => Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush b ? b : Brushes.Gray;

    /// <summary>The check ring of a card: priority strength, filled in the task's project colour when done.</summary>
    public static CheckRing Ring(JsonObject task, AppHost host, double diameter, Thickness margin)
    {
        var project = task.Str("project_id") is { Length: > 0 } id ? host.Find("projects", id) : null;
        var ring = new CheckRing
        {
            Priority = TaskRow.Priority(task), IsChecked = DrawnDone(task), Diameter = diameter, VerticalAlignment = VerticalAlignment.Top, Margin = margin,
            DoneFill = ShellModel.ProjectBrush(project),
        };
        // Checking again while the completion lingers takes it back (TaskActions.ToggleAsync).
        ring.Toggled += async (_, _) => await TaskActions.Current.ToggleAsync(task);
        return ring;
    }

    /// <summary>A title the way a row writes it: struck through and dimmed once done (or lingering), "Untitled task" muted when empty.</summary>
    public static TextBlock Title(JsonObject task, double size, int maxLines = 0)
    {
        var done = DrawnDone(task);
        var raw = task.StrOr("title");
        var untitled = raw.Trim().Length == 0;
        var block = new TextBlock
        {
            Text = untitled ? "Untitled task" : raw, FontSize = size, TextWrapping = TextWrapping.Wrap,
            Foreground = Res(done ? "TextTertiary" : "TextPrimary"), TextDecorations = done ? TextDecorations.Strikethrough : null, Opacity = untitled && !done ? 0.6 : 1,
        };
        if (maxLines > 0) { block.MaxLines = maxLines; block.TextTrimming = TextTrimming.CharacterEllipsis; }
        return block;
    }

    // ---- Dates ----

    /// <summary>
    /// The date (and time) of a card as one button that opens the date popover. The date takes its colour from <see cref="RowDates.Role"/>
    /// (the row's five roles); <paramref name="showDate"/> false keeps only the time (a day column already says the day). Null when there is nothing to show.
    /// </summary>
    public static Button? DateButton(JsonObject task, AppHost host, bool showDate, Action? before = null)
    {
        var done = DrawnDone(task);
        var due = Wire.ParseDay(task.Str("due_date"));
        var time = Wire.ParseTime(task.Str("due_time")) is { } t ? TimeFormat.Short(t) : "";
        var text = showDate && !done && due is { } d ? ShellModel.DueWording(d, host.Today) : "";
        if (text.Length == 0 && time.Length == 0) return null;
        var role = due is { } day ? RowDates.Role(day, host.Today) : DueRole.Later;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        if (time.Length > 0) row.Children.Add(new TextBlock { Text = time, FontSize = 12, FontFeatures = FontFeatureCollection.Parse("+tnum"), Foreground = Res("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
        if (text.Length > 0)
        {
            var overdue = role == DueRole.Overdue;
            var inner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            if (overdue) inner.Children.Add(new SymbolIcon { Symbol = Symbol.CalendarError, FontSize = 12, Foreground = Res("DateOverdue"), VerticalAlignment = VerticalAlignment.Center });
            var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
            label.Classes.Add("rowDate");
            label.Classes.Set(RoleClass(role), true);
            inner.Children.Add(label);
            row.Children.Add(inner);
        }
        var button = new Button { Content = row, Tag = "date", VerticalAlignment = VerticalAlignment.Center };
        button.Classes.Add("rowDateButton");
        ToolTip.SetTip(button, "Change date");
        AutomationProperties.SetName(button, "Change date, " + (role == DueRole.Overdue && text.Length > 0 ? "Overdue, " : "") + text + (text.Length > 0 && time.Length > 0 ? ", " : "") + time);
        button.Click += (_, e) => { e.Handled = true; ShowDate(button, host, task, before); };
        return button;
    }

    /// <summary>The style class of a date role ("overdue", "today", "tomorrow", "week"; later is the base look).</summary>
    public static string RoleClass(DueRole role) => role switch { DueRole.Overdue => "overdue", DueRole.Today => "today", DueRole.Tomorrow => "tomorrow", DueRole.ThisWeek => "week", _ => "later" };

    /// <summary>The date popover under <paramref name="anchor"/> (the same choices and calendar as a list row's).</summary>
    public static Flyout ShowDate(Control anchor, AppHost host, JsonObject task, Action? before = null)
        => LastFlyout = RowDatePopover.Show(anchor, host, TaskActions.Current, host.Find("tasks", task.Id()) ?? task, before);

    /// <summary>The date popover and the task menu opened last, and how often a card was flashed (for the self test, which cannot see a popup window).</summary>
    internal static Flyout? LastFlyout;
    internal static ContextMenu? LastMenu;
    internal static int FlashCount;

    // ---- Hover actions ----

    /// <summary>
    /// The Schedule and "…" buttons. They show on hover, on keyboard focus and when picked (see the hoverRow styles); the space is always
    /// kept so nothing moves. <paramref name="menu"/> builds the shared task menu for the task.
    /// </summary>
    public static Border Actions(JsonObject task, AppHost host, Func<ContextMenu?> menu, Action? before = null)
    {
        var schedule = new Button { Content = new SymbolIcon { Symbol = Symbol.Calendar, FontSize = 16 }, Tag = "schedule" };
        schedule.Classes.Add("rowAction");
        ToolTip.SetTip(schedule, "Schedule"); AutomationProperties.SetName(schedule, "Schedule");
        schedule.Click += (_, e) => { e.Handled = true; ShowDate(schedule, host, task, before); };
        var more = new Button { Content = new SymbolIcon { Symbol = Symbol.MoreHorizontal, FontSize = 16 }, Tag = "more-actions" };
        more.Classes.Add("rowAction");
        ToolTip.SetTip(more, "More actions"); AutomationProperties.SetName(more, "More actions");
        more.Click += (_, e) => { e.Handled = true; if (MenuToggle.Swallow(more)) return; before?.Invoke(); if (menu() is { } m) OpenMenu(m, more); };
        var strip = new Border { Child = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, Children = { schedule, more } }, VerticalAlignment = VerticalAlignment.Top };
        strip.Classes.Add("rowActions");
        return strip;
    }

    /// <summary>Only the "…" button, for chips too small for both.</summary>
    public static Border MoreOnly(Func<ContextMenu?> menu)
    {
        var more = new Button { Content = new SymbolIcon { Symbol = Symbol.MoreHorizontal, FontSize = 14 }, Tag = "more-actions" };
        more.Classes.Add("rowAction");
        more.Width = 22; more.Height = 22;
        ToolTip.SetTip(more, "More actions"); AutomationProperties.SetName(more, "More actions");
        more.Click += (_, e) => { e.Handled = true; if (MenuToggle.Swallow(more)) return; if (menu() is { } m) OpenMenu(m, more); };
        var strip = new Border { Child = more, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        strip.Classes.Add("rowActions");
        return strip;
    }

    /// <summary>The shared task menu of a task, built fresh for a "..." button (an attached right-click menu only opens on its own control).</summary>
    public static ContextMenu MenuOf(AppHost host, JsonObject task, Visual anchor, TaskMenuOptions? options = null)
    {
        var current = host.Find("tasks", task.Id()) ?? task;
        return TaskMenu.Build(host, [current], current, anchor, options);
    }

    /// <summary>Opens a task menu under its "…" button, right edges aligned (a right click opens it at the pointer instead).</summary>
    public static void OpenMenu(ContextMenu menu, Control anchor)
    {
        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        TaskMenu.Refresh(menu);
        MenuToggle.Open(anchor, menu);
        LastMenu = menu;
    }

    // ---- Indicators ----

    /// <summary>The indicator glyphs of a task as separate items (repeat, reminder, blocked, comments, attachments), for a card's wrapping line.</summary>
    public static IEnumerable<Control> IndicatorItems(TaskIndicators ind)
    {
        SymbolIcon Icon(Symbol symbol, string tip)
        {
            var icon = new SymbolIcon { Symbol = symbol, FontSize = 12, Foreground = Res("TextSecondary"), VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(icon, tip); AutomationProperties.SetName(icon, tip);
            return icon;
        }
        Control Counted(Symbol symbol, int count, string tip)
        {
            var pair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
            pair.Children.Add(new SymbolIcon { Symbol = symbol, FontSize = 12, Foreground = Res("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
            pair.Children.Add(new TextBlock { Text = count.ToString(), FontSize = 12, FontFeatures = FontFeatureCollection.Parse("+tnum"), Foreground = Res("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
            ToolTip.SetTip(pair, tip); AutomationProperties.SetName(pair, tip);
            return pair;
        }
        if (ind.IsRecurring) yield return Icon(Symbol.ArrowRepeatAll, "Repeats");
        if (ind.HasReminder) yield return Icon(Symbol.Alert, "Has a reminder");
        if (ind.HasBlocked) yield return Icon(ind.BlockedSymbol, ind.BlockedTip);
        if (ind.HasComments) yield return Counted(Symbol.Comment, ind.CommentCount, ind.CommentsTip);
        if (ind.HasAttachments) yield return Icon(Symbol.Attach, ind.AttachmentsTip);
    }

    // ---- Motion ----

    /// <summary>The completed card fades and collapses once its linger is over (the list's fold); nothing animates with reduced motion.</summary>
    public static void Fold(Control card)
    {
        if (Motion.Reduced || card.Bounds.Height <= 0) return;
        card.ClipToBounds = true;
        card.Height = card.Bounds.Height;
        card.Transitions = Motion.FoldTransitions();
        Dispatcher.UIThread.Post(() => { card.Opacity = 0; card.MinHeight = 0; card.Height = 0; card.Margin = default; }, DispatcherPriority.Render);
    }

    /// <summary>A soft accent wash on a new card that fades out over a moment (the list's flash); nothing moves with reduced motion.</summary>
    public static void Flash(Border face)
    {
        FlashCount++;
        if (Motion.Reduced) return;
        var tint = Res("Accent") is ISolidColorBrush accent ? accent.Color : Colors.Gray;
        var from = Color.FromArgb(70, tint.R, tint.G, tint.B);
        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(1100), FillMode = FillMode.None,
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Avalonia.Styling.Setter(Border.BackgroundProperty, new SolidColorBrush(from)) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Avalonia.Styling.Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0, from.R, from.G, from.B))) } },
            },
        };
        _ = animation.RunAsync(face);
    }

    // ---- A task just added in a column ----

    static string? s_flashId;
    static DateTime s_flashUntil;

    /// <summary>The task added last, waiting to be scrolled to and flashed by whichever board is showing it (the board rebuilds after the add).</summary>
    public static string? PendingFlash => s_flashId is not null && DateTime.UtcNow <= s_flashUntil ? s_flashId : null;

    /// <summary>Raised when a card is waiting to be flashed, so a board whose look-up timer had stopped starts it again.</summary>
    public static event Action? FlashRequested;

    public static void RequestFlash(string id) { s_flashId = id; s_flashUntil = DateTime.UtcNow.AddSeconds(3); FlashRequested?.Invoke(); }
    public static void FlashDone() => s_flashId = null;
}
