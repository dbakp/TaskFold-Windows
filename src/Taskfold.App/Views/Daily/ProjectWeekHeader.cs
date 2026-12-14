using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// A project's list header: a small ring of its estimated work due this week beside "1h 30m of 5h 45m this week" (the Mac's
/// <c>projectWeek</c> block under the title). The whole circle is the project's planned time, in task colours, with the done part lit.
/// Hidden when nothing in the project is estimated for the week and while searching; the board and calendar layouts do not show it.
/// </summary>
public sealed class ProjectWeekHeader : ContentControl
{
    readonly Func<ProjectWeekRing?> _read;
    AppHost? _host;

    ProjectWeekHeader(Func<ProjectWeekRing?> read)
    {
        _read = read;
        AttachedToVisualTree += (_, _) => { _host = AppHost.Current; _host.DataChanged += Rebuild; Rebuild(); };
        DetachedFromVisualTree += (_, _) => { if (_host is not null) _host.DataChanged -= Rebuild; };
    }

    /// <summary>The week ring of one project (null when nothing is estimated this week).</summary>
    public static ProjectWeekRing? Read(AppHost host, string projectId)
        => projectId.Length == 0 ? null : DayPlan.ProjectWeekRing(host.Rows("tasks").ToList(), projectId, host.Today, host.Zone, DailyServices.Goals(host).WeekStart);

    /// <summary>The header for a section, or null when it is not a project with planned work this week.</summary>
    public static Control? For(ShellSection section)
    {
        if (section.Kind != SectionKind.Scope || section.Scope is not { Kind: TaskScopeKind.Project } scope) return null;
        if (Shell.Model is { SearchText: { Length: > 0 } text } && text.Trim().Length > 0) return null;
        var host = AppHost.Current;
        if (Read(host, scope.Id) is null) return null;
        return new ProjectWeekHeader(() => Read(AppHost.Current, scope.Id));
    }

    /// <summary>Puts this header under another section header (the starter card): both show when both apply.</summary>
    public static Func<ShellSection, Control?> Compose(Func<ShellSection, Control?> other) => section =>
    {
        var first = For(section);
        var second = other(section);
        if (first is null || second is null) return first ?? second;
        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(first); stack.Children.Add(second);
        return stack;
    };

    void Rebuild()
    {
        var host = _host ?? AppHost.Current;
        if (_read() is not { } week || week.PlannedMinutes <= 0) { Content = null; IsVisible = false; return; }
        IsVisible = true;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10), Tag = "projectWeekRing" };
        row.Children.Add(new DayRing { Diameter = 22, Segments = DailyServices.Segments(host, week.Ring), CapacityMinutes = week.PlannedMinutes, VerticalAlignment = VerticalAlignment.Center });
        var text = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines!.Add(new Run(week.Figure) { FontWeight = FontWeight.SemiBold });
        text.Inlines.Add(new Run(" " + week.Rest));
        text.Res(TextBlock.ForegroundProperty, "TextSecondary");
        row.Children.Add(text);
        ToolTip.SetTip(row, week.ShareLine ?? week.AccessibilityLabel);
        Avalonia.Automation.AutomationProperties.SetName(row, week.AccessibilityLabel);
        Content = row;
    }
}
