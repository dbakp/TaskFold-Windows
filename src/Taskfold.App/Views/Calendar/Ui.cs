using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Calendar;

/// <summary>Small helpers shared by the calendar, board and view-option screens (code-built UI, theme-aware brushes).</summary>
internal static class Ui
{
    public static IBrush B(string key)
    {
        var app = Application.Current!;
        return app.TryGetResource(key, app.ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Transparent;
    }

    public static IBrush Tint(IBrush brush, double opacity)
        => brush is ISolidColorBrush s ? new SolidColorBrush(s.Color, Math.Clamp(opacity * s.Opacity, 0, 1)) : brush;

    public static TextBlock Text(string text, double size = 12.5, string brush = "TextPrimary", FontWeight? weight = null, bool trim = true)
        => new()
        {
            Text = text, FontSize = size, Foreground = B(brush), FontWeight = weight ?? FontWeight.Normal,
            TextTrimming = trim ? TextTrimming.CharacterEllipsis : TextTrimming.None, VerticalAlignment = VerticalAlignment.Center,
        };

    public static JsonObject? ProjectOf(JsonObject task, AppHost host)
        => task.Str("project_id") is { Length: > 0 } id ? host.Find("projects", id) : null;

    public static IBrush ProjectBrush(JsonObject task, AppHost host) => ShellModel.ProjectBrush(ProjectOf(task, host));

    public static int PriorityOf(JsonObject task) => TaskRow.Priority(task);

    /// <summary>A task's planned clock time in the regional short-time pattern ("9:30 AM", "09:30"), or empty.</summary>
    public static string Clock(JsonObject task)
        => Wire.ParseTime(task.Str("due_time")) is { } t ? TimeFormat.Short(t) : "";

    public static string Estimate(JsonObject task) => Row.DurationMinutes(task) is { } m and > 0 ? ShellModel.FormatMinutes(m) : "";

    public static Ellipse Dot(IBrush fill, double size = 7) => new() { Width = size, Height = size, Fill = fill, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>Round "pill" button used for the toolbar controls (mode switcher, navigation).</summary>
    public static Button Pill(string text, bool selected, Action click, double minWidth = 0)
    {
        var button = new Button
        {
            Content = Text(text, 12.5, selected ? "TextPrimary" : "TextSecondary", selected ? FontWeight.SemiBold : FontWeight.Normal, false),
            Background = selected ? B("SelectionFill") : Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(11, 5), MinWidth = minWidth, CornerRadius = new CornerRadius(8), HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        button.Click += (_, _) => click();
        return button;
    }

    /// <summary>Patch the task fields back to what they were (the undo of a PatchAsync-like edit).</summary>
    public static List<RowEdit> InverseOf(IEnumerable<RowEdit> edits)
    {
        var inverse = new List<RowEdit>();
        foreach (var edit in edits.Reverse())
        {
            if (edit.Method == Mutation.Patch && edit.Before is { } before)
            {
                var fields = new JsonObject();
                foreach (var (key, _) in edit.Fields) fields[key] = before[key]?.DeepClone();
                var back = RowEdit.Patch(edit.After ?? before, fields);
                back.Table = edit.Table;
                inverse.Add(back);
            }
        }
        return inverse;
    }

    public static string DayTitle(DateOnly day, DateOnly today)
    {
        var delta = day.DayNumber - today.DayNumber;
        return delta switch { 0 => "Today", 1 => "Tomorrow", -1 => "Yesterday", _ => DayNames.Weekdays[(int)day.DayOfWeek] };
    }

    public static string LongDay(DateOnly day) => $"{DayNames.Weekdays[(int)day.DayOfWeek]}, {day.Day} {DayNames.Months[day.Month - 1]}";

    public static string CountText(int count) => count == 0 ? "Nothing planned" : count == 1 ? "1 task" : $"{count} tasks";

    /// <summary>The weekday calendars start on: the Settings choice (General), else the system culture.</summary>
    public static DayOfWeek FirstWeekday => Settings.WeekStart.Get(AppHost.Current.Settings);
}
