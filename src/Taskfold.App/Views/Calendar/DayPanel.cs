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
using Taskfold.App.Models;
using Taskfold.App.Views.Rows;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>The selected day's tasks beside the calendar, with a field to add one (the Mac's day panel).</summary>
public sealed class DayPanel : Border
{
    /// <summary>The add row (the "+ Add task" ghost row, or the open quick-add field).</summary>
    public Control AddRow { get; }

    public DayPanel(DateOnly day, IReadOnlyList<JsonObject> tasks, AppHost host, JsonObject? defaults, Action<JsonObject> open, Control addRow)
    {
        var zoneId = host.ZoneId;
        var key = Wire.Day(day);
        var list = tasks.Where(t => CivilDay.PlannedDay(t, zoneId) == key && !t.Bool("is_heading"))
            .OrderBy(t => t.Bool("completed")).ThenBy(t => t.StrOr("due_time").Length == 0 ? "99" : t.StrOr("due_time"), StringComparer.Ordinal).ThenBy(Ui.PriorityOf).ToList();
        var openCount = list.Count(t => !t.Bool("completed"));
        Background = Ui.B("Ground"); BorderBrush = Ui.B("Separator"); BorderThickness = new Thickness(1, 0, 0, 0);
        var rows = new StackPanel { Spacing = 0 };
        var deps = TaskIndicators.Index(host);
        foreach (var task in list) rows.Children.Add(Row(task, host, open, deps));
        if (list.Count == 0) rows.Children.Add(Ui.Text("Nothing planned", 12.5, "TextTertiary", null, false).WithMargin(0, 18, 0, 0));

        AddRow = addRow;

        var header = new StackPanel { Spacing = 1, Margin = new Thickness(18, 16, 18, 8) };
        header.Children.Add(Ui.Text(Ui.DayTitle(day, host.Today), 20, "TextPrimary", FontWeight.SemiBold));
        header.Children.Add(Ui.Text($"{day.Day} {DayNames.Months[day.Month - 1]} {day.Year} · {Ui.CountText(openCount)}", 12, "TextSecondary"));
        var dock = new DockPanel();
        DockPanel.SetDock(header, Dock.Top); dock.Children.Add(header);
        // "+ Add task" sits right under the header so it is always in reach, whatever the list's length.
        var add = new Border { Margin = new Thickness(12, 0, 10, 6), Child = addRow };
        DockPanel.SetDock(add, Dock.Top); dock.Children.Add(add);
        dock.Children.Add(new ScrollViewer { Content = new Border { Padding = new Thickness(18, 0, 14, 0), Child = rows }, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        Child = dock;
    }

    static Control Row(JsonObject task, AppHost host, Action<JsonObject> open, TaskDependencies.DependencyIndex deps)
    {
        var ring = TaskCardParts.Ring(task, host, 18, new Thickness(0, 7, 0, 0));
        var text = new StackPanel { Spacing = 0, Margin = new Thickness(0, 6, 0, 8) };
        text.Children.Add(TaskCardParts.Title(task, 14));
        // The time opens the date popover; the estimate and the indicators follow.
        var meta = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 2 };
        if (TaskCardParts.DateButton(task, host, showDate: false) is { } time) meta.Children.Add(time);
        if (Ui.Estimate(task) is { Length: > 0 } estimate) meta.Children.Add(Ui.Text(estimate, 12, "TextSecondary"));
        foreach (var item in TaskCardParts.IndicatorItems(TaskIndicators.Of(task, deps))) meta.Children.Add(item);
        if (meta.Children.Count > 0) text.Children.Add(meta);
        var project = Ui.ProjectOf(task, host);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*,Auto,Auto") };
        grid.Classes.Add("hoverRow");
        grid.Children.Add(ring);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        if (project is not null) { var dot = Ui.Dot(Ui.ProjectBrush(task, host)); dot.Margin = new Thickness(8, 0, 4, 0); Grid.SetColumn(dot, 2); grid.Children.Add(dot); }
        var wrap = new Border { BorderBrush = Ui.B("Separator"), BorderThickness = new Thickness(0, 0, 0, 1), Child = grid, Cursor = new Cursor(StandardCursorType.Hand) };
        TaskMenu.Attach(wrap, host, task, () => new TaskMenuOptions { Open = _ => open(task) });
        var actions = TaskCardParts.MoreOnly(() => TaskCardParts.MenuOf(host, task, wrap, new TaskMenuOptions { Open = _ => open(task) }));
        actions.VerticalAlignment = VerticalAlignment.Top; actions.Margin = new Thickness(0, 6, 0, 0);
        Grid.SetColumn(actions, 3); grid.Children.Add(actions);
        // A click opens the task; dragged onto the Day grid it gets the time it is dropped on.
        GridDrag.Attach(grid, () => host.Find("tasks", task.Id()) ?? task, () => open(task));
        return wrap;
    }
}

internal static class UiExtensions
{
    public static T WithMargin<T>(this T control, double l, double t, double r, double b) where T : Control { control.Margin = new Thickness(l, t, r, b); return control; }
}
