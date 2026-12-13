using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using FluentIcons.Common;
using Taskfold.Core;

namespace Taskfold.App.Views.Rituals;

/// <summary>
/// Reschedule Overdue Smartly: overdue work spread over the next working days by priority, nearest deadline and oldest date,
/// grouped by day with a capacity bar. Nothing changes until Apply, which is one undo group.
/// </summary>
public sealed class SmartRescheduleView : RitualView
{
    readonly ISet<string>? _only;
    SmartReschedule.Plan _plan = new();
    Dictionary<string, JsonObject> _tasks = new();
    int _workingDays = SmartReschedule.DefaultWorkingDays;
    bool _applied;
    string? _error;

    /// <summary>Called with how many tasks moved, after the write succeeded.</summary>
    public Action<int>? Applied { get; set; }

    public SmartRescheduleView(ISet<string>? only = null)
    {
        _only = only;
        Replan();
        Start();
    }

    void Replan()
    {
        var events = RitualData.Events.Select(e => new RescheduleEvent(e.Id, e.CalendarId, e.Start, e.End, e.AllDay)).ToList();
        _plan = SmartReschedule.MakePlan(RitualData.Tasks, events, RitualData.RescheduleHours, _workingDays, RitualData.Instant, RitualData.Zone,
            RitualData.EveningIds, _only, RitualData.Editable);
        var planned = _plan.Placements.Select(p => p.TaskId).Concat(_plan.UnplacedTasks.Select(u => u.TaskId)).ToHashSet();
        _tasks = RitualData.Tasks.Where(t => planned.Contains(t.Id())).GroupBy(t => t.Id()).ToDictionary(g => g.Key, g => g.First());
    }

    protected override Control Build()
    {
        var header = Kit.Header("Find a time", null, Close, "Cancel");
        var body = Kit.Stack(14);
        if (_plan.IsEmpty && _plan.ReadOnlyCount == 0) body.Children.Add(Kit.Note("Nothing is overdue right now."));
        else
        {
            body.Children.Add(Kit.Text($"Overdue tasks are spread over your next {_plan.WorkingDays} working days, using free time from your working hours. Nothing changes until you apply.", "note"));
            if (_plan.UnplacedMessage is { } message)
            {
                var box = Kit.Stack(8, Kit.Row(8, Kit.Icon(Symbol.Warning, 16, "Caution"), Kit.Text(message)));
                if (_plan.CanExtend) box.Children.Add(Kit.Btn($"Extend to {SmartReschedule.ExtendedWorkingDays} days", () => { _workingDays = SmartReschedule.ExtendedWorkingDays; Replan(); Rebuild(); }));
                body.Children.Add(Kit.Card(box, 14));
            }
            foreach (var day in _plan.Days.Where(d => d.WorkingMinutes > 0 || _plan.PlacementsOn(d.DayKey).Count > 0)) body.Children.Add(DaySection(day));
            if (_plan.UnplacedTasks.Count > 0) body.Children.Add(StayingOverdue());
            if (_plan.ReadOnlyCount > 0)
                body.Children.Add(Kit.Text($"{_plan.ReadOnlyCount} overdue {(_plan.ReadOnlyCount == 1 ? "task is" : "tasks are")} shared with you as read-only, so {(_plan.ReadOnlyCount == 1 ? "it stays" : "they stay")} as {(_plan.ReadOnlyCount == 1 ? "it is" : "they are")}.", "note"));
        }
        if (_error is not null) body.Children.Add(Kit.Text(_error, "meta").Ink("Danger"));
        var count = _plan.IncludedCount;
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        footer.Children.Add(Kit.Text(count == 0 ? "" : $"{count} {(count == 1 ? "task" : "tasks")} will move. You can undo it.", "meta").Ink("TextSecondary"));
        ((Control)footer.Children[0]).VerticalAlignment = VerticalAlignment.Center;
        var apply = Kit.Btn("Apply", Apply, "primary", enabled: !_applied && count > 0);
        Grid.SetColumn(apply, 1); footer.Children.Add(apply);
        return Kit.Frame(header, body, footer, 640);
    }

    Control DaySection(SmartReschedule.Day day)
    {
        var load = _plan.IncludedLoad(day.DayKey); var over = _plan.IsOver(day.DayKey); var off = day.WorkingMinutes == 0;
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(Kit.Text(RitualData.DayTitle(day.Date), "sectionHeader"));
        var sum = Kit.Text(_plan.Summary(day.DayKey), "meta").Ink("TextSecondary"); Grid.SetColumn(sum, 1); head.Children.Add(sum);
        var stack = Kit.Stack(6, head);
        if (off) stack.Children.Add(Kit.Text("Not a working day", "meta").Ink("TextSecondary"));
        else
        {
            stack.Children.Add(Kit.Capsule(day.FreeMinutes > 0 ? (double)load / day.FreeMinutes : load > 0 ? 1 : 0, over));
            stack.Children.Add(Kit.Text($"{DayPlan.Duration(load)} of {DayPlan.Duration(day.FreeMinutes)} free" + (over ? $" · over by {DayPlan.Duration(load - day.FreeMinutes)}" : ""), "meta").Ink(over ? "Caution" : "TextSecondary"));
        }
        stack.Children.Add(Kit.Gap(2));
        var placements = _plan.PlacementsOn(day.DayKey);
        if (placements.Count == 0) stack.Children.Add(Kit.Text("Nothing moved here", "note"));
        foreach (var p in Ordered(placements)) stack.Children.Add(PlacementRow(p));
        return Kit.Card(stack, 16);
    }

    List<SmartReschedule.Placement> Ordered(List<SmartReschedule.Placement> placements)
    {
        var rank = SmartReschedule.Prioritised(placements.Select(p => _tasks.GetValueOrDefault(p.TaskId)).Where(t => t is not null).Select(t => t!).ToList(), RitualData.Zone)
            .Select((t, i) => (t.Id(), i)).GroupBy(x => x.Item1).ToDictionary(g => g.Key, g => g.First().i);
        return placements.OrderBy(p => rank.GetValueOrDefault(p.TaskId)).ThenBy(p => p.TaskId, StringComparer.Ordinal).ToList();
    }

    Control PlacementRow(SmartReschedule.Placement p)
    {
        _tasks.TryGetValue(p.TaskId, out var task);
        var excluded = _plan.Excluded.Contains(p.TaskId);
        var title = task?.StrOr("title") is { Length: > 0 } t ? t : "Task";
        var titleText = Kit.Text(title).Ink(excluded ? "TextSecondary" : "TextPrimary");
        if (excluded) titleText.TextDecorations = Avalonia.Media.TextDecorations.Strikethrough;
        var texts = Kit.Stack(3, titleText, Kit.Text(Meta(p, task, excluded), "meta").Ink("TextSecondary"));
        if (p.AfterDeadline) texts.Children.Add(Kit.Row(5, Kit.Icon(Symbol.Warning, 13, "Caution"), Kit.Text("After its deadline", "meta").Ink("Caution")));
        var check = Kit.RoundCheck(!excluded, () => { _plan.SetExcluded(p.TaskId, !excluded); Rebuild(); });
        var items = new List<(string, Action, bool)>();
        foreach (var target in _plan.MoveTargets(p.TaskId))
        {
            var d = target;
            items.Add((RitualData.DayTitle(d.Date), () => { _plan.Move(p.TaskId, d.DayKey, task?.Str("deadline_date")); Rebuild(); }, d.DayKey == p.Day));
        }
        items.Add((excluded ? "Include" : "Keep overdue", () => { _plan.SetExcluded(p.TaskId, !excluded); Rebuild(); }, false));
        var menu = Kit.MenuButton(Kit.Icon(Symbol.MoreHorizontal, 16), items);
        menu.VerticalAlignment = VerticalAlignment.Top;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        check.VerticalAlignment = VerticalAlignment.Top;
        row.Children.Add(check); Grid.SetColumn(texts, 1); row.Children.Add(texts); Grid.SetColumn(menu, 2); row.Children.Add(menu);
        return row;
    }

    static string Meta(SmartReschedule.Placement p, JsonObject? task, bool excluded)
    {
        var parts = new List<string>();
        if (task is not null && Row.Priority(task) < 4) parts.Add(PriorityLabel.Long(Row.Priority(task)));
        parts.Add(DayPlan.Duration(p.Minutes) + (p.Guessed ? " (assumed)" : ""));
        if (task?.StrOr("due_time") is { Length: > 0 } clock) parts.Add("at " + clock);
        if (p.RepeatSkipped is { } skipped) parts.Add($"Repeats · skips {skipped} missed {(skipped == 1 ? "date" : "dates")}");
        if (task?.StrOr("deadline_date") is { Length: > 0 } deadline) parts.Add("Deadline " + RitualData.ShortDay(deadline));
        if (task is not null && TaskPlanner.PlannedDay(task, RitualData.Zone) is { Length: > 0 } was) parts.Add("Was " + RitualData.ShortDay(was));
        if (excluded) parts.Add("Stays overdue");
        return string.Join(" · ", parts);
    }

    Control StayingOverdue()
    {
        var stack = Kit.Stack(10, Kit.Section("Staying overdue"));
        foreach (var item in _plan.UnplacedTasks)
        {
            _tasks.TryGetValue(item.TaskId, out var task);
            var texts = Kit.Stack(2, Kit.Text(task?.StrOr("title") ?? "Task"), Kit.Text(item.Reason.Message(), "meta").Ink("TextSecondary"));
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(texts);
            if (item.Reason != SmartReschedule.Reason.RecurringBeyondWindow)
            {
                var items = _plan.Days.Where(d => d.WorkingMinutes > 0).Select(d => (RitualData.DayTitle(d.Date),
                    (Action)(() => { _plan.Place(item.TaskId, d.DayKey, task is null ? SmartReschedule.DefaultEstimateMinutes : Row.DurationMinutes(task) ?? SmartReschedule.DefaultEstimateMinutes,
                        task is null || Row.DurationMinutes(task) is null, task?.Str("deadline_date")); Rebuild(); }), false)).ToList();
                var menu = Kit.MenuButton(Kit.Icon(Symbol.CalendarAdd, 16), items);
                Grid.SetColumn(menu, 1); row.Children.Add(menu);
            }
            stack.Children.Add(row);
        }
        return Kit.Card(stack, 16);
    }

    void Apply()
    {
        if (_applied) return;
        _applied = true;
        Do(async () =>
        {
            var current = RitualData.Tasks.Where(t => SmartReschedule.IsOverdue(t, RitualData.TodayKey, RitualData.Zone) && RitualData.Editable(t)).ToList();
            var changes = SmartReschedule.FieldChanges(_plan, current, RitualData.Zone);
            if (changes.Count == 0) { Applied?.Invoke(0); Close(); return; }
            if (!await RitualData.RunAsync(changes.Select(c => RitualData.PatchEdit(c.Task, c.Fields)), "Reschedule smartly")) { _applied = false; _error = "That could not be saved. Try again."; return; }
            Toast(changes.Count == 1 ? "1 task rescheduled" : $"{changes.Count} tasks rescheduled");
            Applied?.Invoke(changes.Count);
            Close();
        });
    }
}
