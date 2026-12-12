using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>Twelve mini months with a load dot (or two, or three) under each busy day. Click a day or a month name to open that month.</summary>
public sealed class YearView : UserControl
{
    readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    Control? _focus;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_focus is { } card && change.Property == BoundsProperty && card.Bounds.Height > 0 && _scroll.Viewport.Height > 0 && _scroll.Extent.Height > _scroll.Viewport.Height)
        {
            _focus = null; // once
            _scroll.Offset = new Vector(0, Math.Max(0, card.Bounds.Y - 40));
        }
    }

    public YearView(int year, IReadOnlyList<JsonObject> tasks, DateOnly today, DayOfWeek first, string zoneId, Action<DateOnly> openMonth)
    {
        Content = _scroll;
        var open = new Dictionary<string, int>();
        foreach (var task in tasks)
        {
            if (task.Bool("completed") || task.Bool("is_heading")) continue;
            var day = CivilDay.PlannedDay(task, zoneId);
            if (day.Length > 0) open[day] = open.GetValueOrDefault(day) + 1;
        }
        var wrap = new WrapPanel { Margin = new Thickness(24, 16, 24, 28), ItemSpacing = 22, LineSpacing = 22, HorizontalAlignment = HorizontalAlignment.Center };
        for (var m = 1; m <= 12; m++) wrap.Children.Add(Month(new DateOnly(year, m, 1), open, today, first, openMonth));
        _scroll.Content = wrap;
        if (year == today.Year)
        {
            // Bring the current month into view.
            var card = wrap.Children[today.Month - 1];
            _focus = card;
            _scroll.LayoutUpdated += (_, _) => { if (_focus is { } c && c.Bounds.Height > 0 && _scroll.Viewport.Height > 0 && _scroll.Extent.Height > _scroll.Viewport.Height) { _focus = null; _scroll.Offset = new Vector(0, Math.Max(0, c.Bounds.Y - 40)); } };
        }
    }

    static Control Month(DateOnly month, Dictionary<string, int> open, DateOnly today, DayOfWeek first, Action<DateOnly> openMonth)
    {
        var current = month.Year == today.Year && month.Month == today.Month;
        var title = Ui.Text(DayNames.Months[month.Month - 1], 14, current ? "Crimson" : "TextPrimary", FontWeight.SemiBold);
        title.Cursor = new Cursor(StandardCursorType.Hand); title.Background = Brushes.Transparent;
        title.PointerPressed += (_, _) => openMonth(month);
        var grid = new Grid { Width = 196 };
        for (var c = 0; c < 7; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        var weeks = 0;
        var days = CalendarPeriods.MonthDays(month, first);
        var needed = ((((int)new DateOnly(month.Year, month.Month, 1).DayOfWeek - (int)first + 7) % 7) + DateTime.DaysInMonth(month.Year, month.Month) + 6) / 7;
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        var initials = CalendarPeriods.WeekdayInitials(first);
        for (var c = 0; c < 7; c++) { var t = Ui.Text(initials[c], 12, "TextSecondary", FontWeight.Medium); t.HorizontalAlignment = HorizontalAlignment.Center; t.Margin = new Thickness(0, 0, 0, 3); Grid.SetColumn(t, c); grid.Children.Add(t); }
        for (var r = 0; r < 6; r++) grid.RowDefinitions.Add(new RowDefinition(30, GridUnitType.Pixel)); // six rows always, so every month card is the same height
        for (var i = 0; i < needed * 7; i++)
        {
            var day = days[i];
            if (day.Month != month.Month) continue;
            var key = Wire.Day(day);
            var count = open.GetValueOrDefault(key);
            var level = TimeGridGeometry.LoadLevel(count);
            var isToday = day == today;
            var number = Ui.Text(day.Day.ToString(), 12, isToday ? "OnCrimsonFill" : "TextPrimary", isToday ? FontWeight.SemiBold : FontWeight.Normal, false);
            number.HorizontalAlignment = HorizontalAlignment.Center;
            var chip = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), HorizontalAlignment = HorizontalAlignment.Center, Background = isToday ? Ui.B("CrimsonFill") : Brushes.Transparent, Child = number };
            var dots = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center, Height = 5, Margin = new Thickness(0, 1, 0, 2) };
            for (var d = 0; d < Math.Min(level, 3); d++) dots.Children.Add(new Avalonia.Controls.Shapes.Ellipse { Width = 5, Height = 5, Fill = level >= 4 ? Ui.B("Crimson") : Ui.Tint(Ui.B("Crimson"), 0.45 + 0.15 * level) });
            var cell = new StackPanel { Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.Hand) };
            cell.Children.Add(chip); cell.Children.Add(dots);
            ToolTip.SetTip(cell, count == 0 ? Ui.LongDay(day) : $"{Ui.LongDay(day)}\n{Ui.CountText(count)}");
            cell.PointerPressed += (_, _) => openMonth(day);
            Grid.SetRow(cell, 1 + i / 7); Grid.SetColumn(cell, i % 7); grid.Children.Add(cell);
            weeks = Math.Max(weeks, i / 7);
        }
        var card = new StackPanel { Spacing = 6 };
        card.Children.Add(title); card.Children.Add(grid);
        return new Border { Child = card, Padding = new Thickness(13, 11), Background = Ui.B("Surface"), CornerRadius = new CornerRadius(12), BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(1), Width = 224 };
    }
}
