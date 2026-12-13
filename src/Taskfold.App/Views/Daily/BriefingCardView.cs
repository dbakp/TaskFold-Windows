using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FluentIcons.Common;
using Taskfold.App.Features;
using Taskfold.App.Services;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// Your day at a glance: the morning card before the cut-off and the wrap-up card after working hours, under the Today header.
/// Every fact comes from <see cref="Briefing"/>; this draws it and wires the buttons to flows that already exist (Schedule My Day,
/// Plan Your Day, Move to Someday, Shut Down). One card at a time, no notification, no model, as on the Mac.
/// </summary>
public sealed class BriefingCardView : UserControl
{
    readonly AppHost _host = AppHost.Current;
    readonly Border _slot = new();
    readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromSeconds(60) };
    string _signature = "\u0001";

    /// <summary>Previews and self tests replace the calendar's events; the real app has no device calendar on Windows.</summary>
    public static Func<IReadOnlyList<PlannerEvent>>? EventSource { get; set; }
    /// <summary>The seam for a future calendar-events source. Until one exists the agenda line reads working hours.</summary>
    public static Func<bool> CalendarConnected { get; set; } = () => Taskfold.App.Services.CalendarServices.Subscriptions().Any(s => s.Visible);

    public BriefingCardView()
    {
        Content = _slot;
        AttachedToVisualTree += (_, _) => { _host.DataChanged += Refresh; _tick.Tick += OnTick; _tick.Start(); Refresh(); };
        DetachedFromVisualTree += (_, _) => { _host.DataChanged -= Refresh; _tick.Tick -= OnTick; _tick.Stop(); };
    }

    void OnTick(object? sender, EventArgs e) => Refresh();

    /// <summary>What the card would show right now, from the stored rows.</summary>
    public static BriefingOutcome Current(AppHost host, DateTimeOffset now)
    {
        var zone = host.Zone;
        var today = Civil.Key(Civil.Today(now, zone));
        var tasks = host.Rows("tasks");
        var account = host.UserId;
        var shared = tasks.Where(t => !Row.Completed(t) && t.StrOr("due_date").Length > 0 && string.CompareOrdinal(t.StrOr("due_date"), today) < 0 && IsShared(host, t))
            .Select(t => t.Id()).ToHashSet();
        var connected = CalendarConnected();
        return Briefing.Outcome(new BriefingInputs
        {
            Tasks = tasks, Events = EventSource?.Invoke() ?? (connected ? Taskfold.App.Views.Rituals.RitualData.Events : []), CalendarConnected = connected, Hours = Hours(host),
            State = DayPlan.State(host.Rows("view_orders"), account, today), Dismissed = Briefing.Dismissed(host.Rows("view_orders"), account, today),
            Vacation = DailyServices.Goals(host).VacationStatusAt(now) is VacationStatus.On,
            CompletedToday = DayPlan.CompletedCount(tasks, Civil.Today(now, zone), zone), SharedTaskIds = shared, Now = now, Zone = zone,
            Culture = System.Globalization.CultureInfo.CurrentCulture,
        });
    }

    static WorkingHours? Hours(AppHost host)
        => DailyServices.PlannerRow(host) is null ? new WorkingHours() : DailyServices.Hours(host);

    static bool IsShared(AppHost host, System.Text.Json.Nodes.JsonObject task)
        => task.StrOr("project_id") is { Length: > 0 } pid && host.Find("projects", pid) is { } project && MemberDirectory.IsShared(project, host.Snapshot, host.UserId);

    void Refresh()
    {
        var now = RitualData.Instant;
        var outcome = Current(_host, now);
        var signature = outcome.Morning?.ToString() + "|" + outcome.WrapUp?.ToString() + "|" + outcome.Hidden;
        if (signature == _signature) return;
        _signature = signature;
        _slot.Child = outcome.Morning is { } m ? Morning(m) : outcome.WrapUp is { } w ? WrapUp(w) : null;
        _slot.IsVisible = _slot.Child is not null;
    }

    // ---- Cards ----

    static Border Surface(Control child) => Rituals.Kit.Card(child, 14, "Cell", 12);

    static Control LineText(BriefingLine line)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14 };
        foreach (var segment in line.Segments)
        {
            var run = new Avalonia.Controls.Documents.Run(segment.Text);
            if (segment.Strong || segment.Alert) run.FontWeight = FontWeight.SemiBold;
            if (segment.Alert) run.Foreground = Ui.Brand(new BrandPair(0xB25E00, 0xF2A33A));
            text.Inlines!.Add(run);
        }
        text.Res(TextBlock.ForegroundProperty, "TextPrimary");
        return text;
    }

    static Control IconRow(Symbol symbol, Control content)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*"), ColumnSpacing = 4 };
        var icon = Rituals.Kit.Icon(symbol, 14, "TextSecondary"); icon.VerticalAlignment = VerticalAlignment.Top; icon.Margin = new Thickness(0, 2, 0, 0);
        grid.Children.Add(icon);
        Grid.SetColumn(content, 1); grid.Children.Add(content);
        return grid;
    }

    Control Morning(BriefingMorning card)
    {
        var title = new TextBlock { Text = card.Title, FontSize = 14, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        title.Res(TextBlock.ForegroundProperty, "TextPrimary");
        var notToday = Ui.Button("Hide for today", Dismiss, "ghost");
        ToolTip.SetTip(notToday, "Hide this until tomorrow");
        Avalonia.Automation.AutomationProperties.SetName(notToday, "Not today: hide this until tomorrow");
        notToday.Tag = "briefingNotToday";
        // The title, the dismiss and the primary action share one row, so the card is a title and two lines tall.
        var primary = Rituals.Kit.Btn(card.ActionTitle.Replace("My Day", "my day"), () => Run(card), "primary");
        primary.VerticalAlignment = VerticalAlignment.Center; primary.Tag = "briefingPrimary";
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { notToday, primary } };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        head.Children.Add(title); Grid.SetColumn(actions, 1); head.Children.Add(actions);

        // The ring row above already gives the working hours, so the agenda line is only for a connected calendar's events.
        var rows = new StackPanel { Spacing = 8 };
        if (card.Agenda is { } agenda && CalendarConnected()) rows.Children.Add(IconRow(Symbol.Calendar, LineText(agenda)));
        rows.Children.Add(IconRow(Symbol.Clock, LineText(card.Plan)));
        if (card.Drop is { } drop) rows.Children.Add(DropRow(drop));

        var stack = Rituals.Kit.Stack(10, head, rows);
        stack.Tag = "briefingMorningCard";
        Avalonia.Automation.AutomationProperties.SetName(stack, card.Spoken);
        return Surface(stack);
    }

    Control DropRow(BriefingDrop drop)
    {
        var title = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 14, MaxLines = 2 };
        title.Inlines!.Add(new Avalonia.Controls.Documents.Run("Consider dropping "));
        title.Inlines.Add(new Avalonia.Controls.Documents.Run(drop.Title.Length == 0 ? "an untitled task" : drop.Title) { FontWeight = FontWeight.SemiBold });
        title.Res(TextBlock.ForegroundProperty, "TextPrimary");
        var detail = Ui.Text(drop.Detail, size: 14, brush: "TextSecondary");
        var text = new StackPanel { Spacing = 1, Children = { title, detail } };
        var someday = Rituals.Kit.Btn("Someday", () => MoveToSomeday(drop), "quiet");
        someday.VerticalAlignment = VerticalAlignment.Center; someday.Tag = "briefingSomeday";
        ToolTip.SetTip(someday, "Move this task to Someday. Undo is in the bar that appears.");
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("22,*,Auto"), ColumnSpacing = 4 };
        var icon = Rituals.Kit.Icon(Symbol.ArrowDown, 14, "Accent"); icon.VerticalAlignment = VerticalAlignment.Top; icon.Margin = new Thickness(0, 2, 0, 0);
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Grid.SetColumn(someday, 2); grid.Children.Add(someday);
        return grid;
    }

    Control WrapUp(BriefingWrapUp card)
    {
        var title = new TextBlock { Text = card.Title, FontSize = 14, FontWeight = FontWeight.SemiBold };
        title.Res(TextBlock.ForegroundProperty, "TextPrimary");
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, Ui.Text(card.Detail, size: 14, brush: "TextSecondary") } };
        var shut = Rituals.Kit.Btn(card.Action, () => Shell.Run("plan.shutdown"), "primary");
        shut.VerticalAlignment = VerticalAlignment.Center; shut.Tag = "briefingShutDown";
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12, Tag = "briefingWrapUpCard" };
        grid.Children.Add(text); Grid.SetColumn(shut, 1); grid.Children.Add(shut);
        Avalonia.Automation.AutomationProperties.SetName(grid, card.Spoken);
        return Surface(grid);
    }

    // ---- Actions ----

    void Dismiss()
    {
        var today = Civil.Key(Civil.Today(RitualData.Instant, _host.Zone));
        try { _ = TaskActions.Current.SendAsync(Briefing.MarkDismissed(_host.Rows("view_orders"), _host.UserId, today)); }
        catch (BreakdownFailureException e) { Shell.Toast?.Invoke(e.Message); }
    }

    void MoveToSomeday(BriefingDrop drop)
    {
        if (_host.Find("tasks", drop.TaskId) is { } task) _ = TaskActions.Current.SomedayAsync([task], true);
    }

    void Run(BriefingMorning card)
    {
        if (card.Action == BriefingAction.ScheduleMyDay) { Shell.Run("plan.schedule"); return; }
        // "Plan My Day" opens at Estimate when nothing planned today has an estimate yet.
        var today = DayPlan.TodayTasks(_host.Rows("tasks"), card.Day, _host.Zone);
        var start = today.Count > 0 && today.All(t => Row.DurationMinutes(t) is null) ? DayPlanStep.Estimate : (DayPlanStep?)null;
        _ = Shell.ShowDialogAsync(new PlanDayView(false, start), "Plan your day", 880, 680);
    }
}
