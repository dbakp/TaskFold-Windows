using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>The selected day's tasks beside the calendar, with a field to add one (the Mac's day panel).</summary>
public sealed class DayPanel : Border
{
    public TextBox AddBox { get; } = new();

    public DayPanel(DateOnly day, IReadOnlyList<JsonObject> tasks, AppHost host, JsonObject? defaults, Action<JsonObject> open)
    {
        var zoneId = host.ZoneId;
        var key = Wire.Day(day);
        var list = tasks.Where(t => CivilDay.PlannedDay(t, zoneId) == key && !t.Bool("is_heading"))
            .OrderBy(t => t.Bool("completed")).ThenBy(t => t.StrOr("due_time").Length == 0 ? "99" : t.StrOr("due_time"), StringComparer.Ordinal).ThenBy(Ui.PriorityOf).ToList();
        var openCount = list.Count(t => !t.Bool("completed"));
        Background = Ui.B("Ground"); BorderBrush = Ui.B("Separator"); BorderThickness = new Thickness(1, 0, 0, 0);
        var rows = new StackPanel { Spacing = 0 };
        foreach (var task in list) rows.Children.Add(Row(task, host, open));
        if (list.Count == 0) rows.Children.Add(Ui.Text("Nothing planned", 12.5, "TextTertiary", null, false).WithMargin(0, 18, 0, 0));

        // The field names the day it adds to, since it sits away from the calendar.
        AddBox.Watermark = "Add to " + Models.ShellModel.ShortDay(day, host.Today); AddBox.FontSize = 14;
        Avalonia.Automation.AutomationProperties.SetName(AddBox, AddBox.Watermark);
        AddBox.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            var text = AddBox.Text ?? "";
            if (text.Trim().Length == 0) return;
            AddBox.Text = "";
            var fields = defaults?.Clone() ?? new JsonObject();
            fields["due_date"] = key;
            await TaskActions.Current.AddAsync(text, fields);
        };

        var header = new StackPanel { Spacing = 1, Margin = new Thickness(18, 16, 18, 8) };
        header.Children.Add(Ui.Text(Ui.DayTitle(day, host.Today), 20, "TextPrimary", FontWeight.SemiBold));
        header.Children.Add(Ui.Text($"{day.Day} {DayNames.Months[day.Month - 1]} {day.Year} · {Ui.CountText(openCount)}", 12, "TextSecondary"));
        var dock = new DockPanel();
        var footer = new Border { Margin = new Thickness(14, 6, 14, 14), Child = AddBox };
        DockPanel.SetDock(footer, Dock.Bottom); dock.Children.Add(footer);
        DockPanel.SetDock(header, Dock.Top); dock.Children.Add(header);
        dock.Children.Add(new ScrollViewer { Content = new Border { Padding = new Thickness(18, 0, 14, 0), Child = rows }, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        Child = dock;
    }

    static Control Row(JsonObject task, AppHost host, Action<JsonObject> open)
    {
        var ring = new CheckRing { Priority = Ui.PriorityOf(task), IsChecked = task.Bool("completed"), Diameter = 18, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 7, 0, 0) };
        ring.Toggled += async (_, _) => await TaskActions.Current.ToggleAsync(task);
        var meta = string.Join("  ", new[] { Ui.Clock(task), Ui.Estimate(task) }.Where(s => s.Length > 0));
        var text = new StackPanel { Spacing = 0, Margin = new Thickness(0, 6, 0, 8) };
        var done = task.Bool("completed");
        text.Children.Add(new TextBlock { Text = task.StrOr("title"), FontSize = 14, TextWrapping = TextWrapping.Wrap, Foreground = Ui.B(done ? "TextTertiary" : "TextPrimary"), TextDecorations = done ? TextDecorations.Strikethrough : null });
        if (meta.Length > 0) text.Children.Add(Ui.Text(meta, 12, "TextSecondary"));
        var project = Ui.ProjectOf(task, host);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*,Auto"), Background = Brushes.Transparent };
        grid.Children.Add(ring);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        if (project is not null) { var dot = Ui.Dot(Ui.ProjectBrush(task, host)); dot.Margin = new Thickness(8, 0, 0, 0); Grid.SetColumn(dot, 2); grid.Children.Add(dot); }
        grid.PointerPressed += (_, e) => { if (e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed && e.Source is not CheckRing) open(task); };
        var wrap = new Border { BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(0, 0, 0, 1), Child = grid, Cursor = new Cursor(StandardCursorType.Hand) };
        return wrap;
    }
}

internal static class UiExtensions
{
    public static T WithMargin<T>(this T control, double l, double t, double r, double b) where T : Control { control.Margin = new Thickness(l, t, r, b); return control; }
}
