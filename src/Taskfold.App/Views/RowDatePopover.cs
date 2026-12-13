using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views;

/// <summary>
/// The small date popover of a list row (Mac <c>TaskDatePopover</c>): quick choices (Today, Tomorrow, This weekend, Next week, Someday, No date)
/// above a calendar. Choosing a day applies it at once, through the same undoable action as every other date change.
/// </summary>
public static class RowDatePopover
{
    /// <summary>The quick choices in order, with the day each one means (null: no date / Someday).</summary>
    public static IReadOnlyList<(string Name, DateOnly? Day)> Choices(DateOnly today) =>
    [
        ("Today", today), ("Tomorrow", today.AddDays(1)), ("This weekend", DateWord("this weekend", today, DayOfWeek.Saturday)), ("Next week", DateWord("next week", today, DayOfWeek.Monday)),
    ];

    /// <summary>The day a date word means under the saved Date words settings; the plain coming weekday when none can be read.</summary>
    internal static DateOnly DateWord(string phrase, DateOnly today, DayOfWeek fallback)
    {
        try { if (TaskActions.Current?.DateWordDay(phrase) is { } day) return day; }
        catch (InvalidOperationException) { }
        return TaskMenu.Coming(today, fallback);
    }

    /// <summary>Opens the popover under <paramref name="anchor"/>; <paramref name="before"/> runs before a change (the list remembers its selection).</summary>
    public static Flyout Show(Control anchor, AppHost host, TaskActions actions, JsonObject task, Action? before = null)
    {
        var flyout = new Flyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        flyout.Content = Build(host, actions, task, flyout.Hide, before);
        flyout.ShowAt(anchor);
        return flyout;
    }

    /// <summary>The popover's content. <paramref name="close"/> is called after a choice (the flyout hides itself).</summary>
    public static Control Build(AppHost host, TaskActions actions, JsonObject task, Action close, Action? before = null)
    {
        var today = host.Today;
        var due = Wire.ParseDay(task.Str("due_date"));
        var someday = TaskLists.SomedayListed(host.Rows("view_orders"), host.UserId).Contains(task.Id());
        var panel = new StackPanel { Spacing = 8, Width = 340, Tag = "rowDate" };
        panel.Children.Add(new TextBlock { Text = "Schedule task", FontWeight = FontWeight.SemiBold, FontSize = 14 });

        Button Choice(string name, Symbol icon, string trailing, Func<Task> run, bool enabled = true)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*,Auto") };
            grid.Children.Add(new SymbolIcon { Symbol = icon, FontSize = 14, Foreground = Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center });
            var label = new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis }; Grid.SetColumn(label, 1); grid.Children.Add(label);
            var rest = new TextBlock { Text = trailing, FontSize = 12, Foreground = Brush("TextSecondary"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            Grid.SetColumn(rest, 2); grid.Children.Add(rest);
            var button = new Button { Content = grid, IsEnabled = enabled, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Tag = name };
            button.Classes.Add("ghost");
            button.Click += async (_, _) => await Taskfold.App.Platform.UiGuard.Run(() => { before?.Invoke(); close(); return run(); }, "RowDate");
            return button;
        }
        string Weekday(DateOnly d) => d.ToString("ddd", CultureInfo.CurrentCulture);

        var choices = Choices(today);
        var grid2 = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), ColumnSpacing = 4, RowSpacing = 2 };
        void Put(Button b, int index) { Grid.SetColumn(b, index % 2); Grid.SetRow(b, index / 2); grid2.Children.Add(b); }
        var symbols = new[] { Symbol.CalendarToday, Symbol.WeatherSunny, Symbol.HomeEmpty, Symbol.ArrowRedo };
        for (var i = 0; i < choices.Count; i++)
        {
            var (name, day) = choices[i];
            Put(Choice(name, symbols[i], Weekday(day!.Value), () => actions.ScheduleAsync([task], day)), i);
        }
        Put(Choice(someday ? "Back from Someday" : "Someday", Symbol.Clock, "", () => actions.SomedayAsync([task], !someday)), 4);
        Put(Choice("No date", Symbol.CalendarCancel, "", () => actions.ScheduleAsync([task], null), due is not null), 5);
        panel.Children.Add(grid2);
        panel.Children.Add(new Border { Height = 1, Background = Brush("Separator"), Margin = new Thickness(0, 2) });

        var calendar = new Avalonia.Controls.Calendar { HorizontalAlignment = HorizontalAlignment.Center, Tag = "rowDateCalendar" };
        if (due is { } selected) { calendar.SelectedDate = selected.ToDateTime(TimeOnly.MinValue); calendar.DisplayDate = calendar.SelectedDate.Value; }
        calendar.SelectedDatesChanged += async (_, _) => await Taskfold.App.Platform.UiGuard.Run(async () =>
        {
            if (calendar.SelectedDate is not { } picked) return;
            var day = DateOnly.FromDateTime(picked);
            if (day == due) return;
            before?.Invoke(); close();
            await actions.ScheduleAsync([task], day);
        }, "DatePick");
        panel.Children.Add(new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Child = calendar });
        return panel;
    }

    static IBrush Brush(string key) => Application.Current is { } app && app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush b ? b : Brushes.Gray;
}
