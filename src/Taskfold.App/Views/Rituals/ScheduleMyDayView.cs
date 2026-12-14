using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.Core;

namespace Taskfold.App.Views.Rituals;

/// <summary>
/// Schedule My Day (Ctrl+Alt+S): a proposed start time for every estimated task, shown as dashed ghost blocks on the day's
/// timeline. You review it, take tasks out, then Apply (one undo group). No device calendar on Windows, so only your working hours and
/// timed tasks shape the day.
/// </summary>
public sealed class ScheduleMyDayView : RitualView
{
    SchedulePlan _plan;
    bool _includeEvening, _applied;
    string? _error;

    /// <summary>What "Add estimates…" does; by default it closes this view and opens Plan Your Day.</summary>
    public Action? AddEstimates { get; set; }

    public ScheduleMyDayView()
    {
        _plan = Make(new List<string>());
        Start();
    }

    List<JsonObject> Today => SchedulePlan.TodayTasks(RitualData.Tasks, RitualData.TodayKey, RitualData.Zone);

    SchedulePlan Make(List<string> removed)
    {
        var plan = SchedulePlan.Make(RitualData.Tasks, RitualData.Events, RitualData.Today, RitualData.Hours, RitualData.Zone, RitualData.EveningIds, _includeEvening, RitualData.Instant);
        foreach (var id in removed) plan = plan.Removing(id);
        return plan;
    }

    bool Proposing => _plan.State == SchedulePlan.PlanState.Proposal;

    protected override Control Build()
    {
        var header = BuildHeader();
        var body = Kit.Stack(14);
        if (_plan.State is SchedulePlan.PlanState.NothingToPlan) body.Children.Add(Kit.Note("Nothing to schedule today. Give tasks today's date and an estimate, then try again."));
        else if (_plan.State == SchedulePlan.PlanState.NothingFits) body.Children.Add(Kit.Note("Nothing fits in the hours that are left."));
        if (_plan.OverlapNotice is { } notice && Proposing)
            body.Children.Add(Kit.Row(6, Kit.Icon(Symbol.Warning, 14, "Caution"), Kit.Text(notice.Replace(" · Re-fit", ""), "meta").Ink("Caution"), Kit.Link("Re-fit", Refit)));
        if (_error is not null) body.Children.Add(Kit.Text(_error, "meta").Ink("Danger"));
        var shown = DayPlan.Applying(_plan.AsFit, Today, RitualData.Zone);
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,260") };
        var ghosts = _plan.Blocks.Select(b => b.TaskId).ToHashSet();
        layout.Children.Add(DayTimeline.Make(RitualData.Today, shown, RitualData.Events, RitualData.Hours, RitualData.Zone, ghosts));
        var side = Panel();
        Grid.SetColumn(side, 2); layout.Children.Add(side);
        body.Children.Add(layout);
        return Kit.Frame(header, body, null, 820);
    }

    Control BuildHeader()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        var title = Kit.Stack(2, Kit.Text("Schedule my day", "contentTitle"), Kit.Text(_plan.Headline, "note").Ink("TextSecondary"));
        grid.Children.Add(title);
        var discard = Kit.Btn(Proposing ? "Discard" : "Close", Close); discard.VerticalAlignment = VerticalAlignment.Center; discard.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(discard, 1); grid.Children.Add(discard);
        Button action;
        if (Proposing) action = Kit.Btn("Apply", Apply, "primary", enabled: !_applied);
        else if (_plan.State == SchedulePlan.PlanState.NeedsEstimates) action = Kit.Btn("Add estimates…", () => { Close(); { if (AddEstimates is { } add) add(); else Services.Shell.Run("plan.day"); } }, "primary");
        else action = Kit.Btn("", () => { });
        action.VerticalAlignment = VerticalAlignment.Center; action.IsVisible = Proposing || _plan.State == SchedulePlan.PlanState.NeedsEstimates;
        Grid.SetColumn(action, 2); grid.Children.Add(action);
        return grid;
    }

    Control Panel()
    {
        var stack = Kit.Stack(10, Kit.Text("Proposal", "sectionHeader"));
        var byId = RitualData.Tasks.GroupBy(t => t.Id()).ToDictionary(g => g.Key, g => g.First());
        foreach (var block in _plan.Blocks)
        {
            byId.TryGetValue(block.TaskId, out var task);
            var project = RitualData.Project(task?.Str("project_id"));
            var times = $"{_plan.Clock(block.Start)}–{_plan.Clock(block.End)} · {SchedulePlan.Duration(block.Minutes)}";
            var texts = Kit.Stack(2, Kit.Text(task?.StrOr("title") ?? "Task", "meta"), Kit.Text(times, "badge").Ink(_plan.IsFlagged(block.TaskId) ? "Caution" : "TextSecondary"));
            var dot = new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Fill = ShellModel.ProjectBrush(project), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            var remove = Kit.IconButton(Symbol.Dismiss, "Take out of the proposal", () => { var id = block.TaskId; _plan = _plan.Removing(id); Rebuild(); });
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
            row.Children.Add(dot); Grid.SetColumn(texts, 1); row.Children.Add(texts); Grid.SetColumn(remove, 2); row.Children.Add(remove);
            stack.Children.Add(Kit.Tray(row, 8));
        }
        var held = Today.Count(t => RitualData.EveningIds.Contains(t.Id()));
        if (held > 0 || _includeEvening)
        {
            var toggle = new CheckBox { Content = Kit.Stack(1, Kit.Text("Also place This Evening tasks", "meta"), Kit.Text($"{(held == 1 ? "1 task" : $"{held} tasks")} · after working hours, until 22:00", "badge").Ink("TextSecondary")), IsChecked = _includeEvening };
            toggle.IsCheckedChanged += (_, _) => { _includeEvening = toggle.IsChecked == true; _plan = Make(_plan.Removed.ToList()); Rebuild(); };
            stack.Children.Add(toggle);
        }
        if (_plan.DidntFit.Count > 0)
        {
            var items = _plan.DidntFit.Where(d => d.Reason != DayPlanSkip.NoEstimate || !Proposing).ToList();
            if (items.Count > 0)
            {
                stack.Children.Add(Kit.Gap(4));
                stack.Children.Add(Kit.Text($"Didn't fit · {items.Count}", "sectionHeader").Ink("TextSecondary"));
                foreach (var item in items)
                {
                    byId.TryGetValue(item.TaskId, out var t);
                    var lines = Kit.Stack(1, Kit.Text(t?.StrOr("title") ?? "Task", "meta"), Kit.Text(item.Reason.Message(), "badge").Ink("TextSecondary"));
                    if (t is not null)
                    {
                        // Each task that did not fit can go to tomorrow or to Someday on its own (the Mac's links).
                        var tomorrow = Kit.Link("Tomorrow", () => MoveTomorrow([t])); tomorrow.Tag = "scheduleTomorrow-" + item.TaskId;
                        var someday = Kit.Link("Someday", () => MoveSomeday(t)); someday.Tag = "scheduleSomeday-" + item.TaskId; someday.IsEnabled = RitualData.CanSomeday(t);
                        lines.Children.Add(Kit.Row(6, tomorrow, Kit.Text("·", "badge").Ink("TextSecondary"), someday));
                    }
                    stack.Children.Add(lines);
                }
                var fixable = items.Where(i => i.Reason != DayPlanSkip.NoEstimate && byId.ContainsKey(i.TaskId)).Select(i => byId[i.TaskId]).ToList();
                if (fixable.Count > 0) stack.Children.Add(Kit.Link("Move all to tomorrow", () => MoveTomorrow(fixable)));
            }
        }
        return stack;
    }

    void Refit()
    {
        _plan = _plan.Refitted(RitualData.Instant, RitualData.Tasks.ToList(), RitualData.Events, RitualData.EveningIds, _includeEvening);
        Rebuild();
    }

    void MoveTomorrow(List<JsonObject> tasks)
        => Do(async () => { await RitualData.ToDay(tasks, RitualData.Today.AddDays(1), "Move to tomorrow"); _plan = Make(_plan.Removed.ToList()); });

    void MoveSomeday(JsonObject task)
        => Do(async () => { await RitualData.ToSomeday([task]); _plan = Make(_plan.Removed.ToList()); });

    void Apply()
    {
        if (_applied || !Proposing) return;
        _applied = true;
        Do(async () =>
        {
            var changes = _plan.Changes(Today);
            if (changes.Count == 0) { Close(); return; }
            if (!await RitualData.RunAsync(changes.Select(c => RitualData.PatchEdit(c.Task, c.Fields)), "Schedule my day")) { _applied = false; _error = "That could not be saved. Try again."; return; }
            Toast(changes.Count == 1 ? "Scheduled 1 task" : $"Scheduled {changes.Count} tasks");
            Close();
        });
    }

    protected override void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return;
        if (e.Key == Key.Enter && Proposing) { Apply(); e.Handled = true; }
    }
}
