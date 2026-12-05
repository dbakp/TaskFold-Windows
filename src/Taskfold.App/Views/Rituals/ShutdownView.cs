using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using FluentIcons.Common;
using Taskfold.Core;

namespace Taskfold.App.Views.Rituals;

/// <summary>Shut Down Day (Ctrl+Alt+E): what got done, what is still open and where each leftover goes, then close the day.</summary>
public sealed class ShutdownView : RitualView
{
    readonly List<string> _ids;
    readonly Dictionary<string, (string Label, Symbol Icon)> _decisions = new();
    List<string> _last = new();
    string? _feedback;
    bool _closed;

    public ShutdownView(bool closed = false)
    {
        var planned = RitualData.PlanState.PlannedIds;
        _ids = DayPlan.OpenForShutdown(RitualData.Tasks, planned, RitualData.TodayKey, RitualData.Zone).Select(t => t.Id()).ToList();
        _closed = closed;
        Start();
    }

    List<JsonObject> Open => _ids.Select(RitualData.Live).Where(t => t is not null && !Row.Completed(t!)).Select(t => t!).ToList();
    List<JsonObject> Undecided => Open.Where(t => !_decisions.ContainsKey(t.Id())).ToList();

    protected override Control Build()
    {
        var header = Kit.Header("Shut down", null, Close, _closed ? "Done" : "Close");
        return Kit.Frame(header, _closed ? Closing() : Review(), _closed ? null : Footer(), 620);
    }

    Control Review()
    {
        var done = DayPlan.CompletedCount(RitualData.Tasks, RitualData.Today, RitualData.Zone);
        var summary = Kit.Card(Kit.Row(12, Kit.Icon(Symbol.CheckmarkCircle, 26, "Success"),
            Kit.Stack(2, Kit.Text($"Done today: {done}", "sectionHeader"),
                Kit.Text(done == 0 ? "Some days are for the work that does not show." : "Look at what you moved forward.", "meta").Ink("TextSecondary"))), 16);
        var stack = Kit.Stack(14, summary);
        var open = Open;
        if (open.Count == 0)
        {
            stack.Children.Add(Kit.Row(8, Kit.Icon(Symbol.CheckmarkCircle, 16, "TextSecondary"), Kit.Text("Nothing planned for today is still open.", "note")));
            return stack;
        }
        var undecided = Undecided;
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(Kit.Section(undecided.Count == 0 ? "All decided" : $"Still open ({undecided.Count})"));
        var all = Kit.Btn("Move all to tomorrow", MoveAllTomorrow, "quiet", enabled: undecided.Count > 0);
        Grid.SetColumn(all, 1); head.Children.Add(all);
        stack.Children.Add(head);
        foreach (var task in open) stack.Children.Add(RowFor(task));
        return stack;
    }

    Control RowFor(JsonObject task)
    {
        var minutes = Row.DurationMinutes(task);
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(Kit.Text(task.StrOr("title").Length == 0 ? "Untitled task" : task.StrOr("title")));
        if (minutes is { } m) { var d = Kit.Text(Kit.Dur(m), "badge").Ink("TextSecondary"); Grid.SetColumn(d, 1); top.Children.Add(d); }
        var stack = Kit.Stack(10, top);
        if (_decisions.TryGetValue(task.Id(), out var decision))
            stack.Children.Add(Kit.Row(6, Kit.Icon(decision.Icon, 14, "TextSecondary"), Kit.Text(decision.Label, "meta").Ink("TextSecondary")));
        else
        {
            var actions = new WrapPanel { Orientation = Orientation.Horizontal };
            actions.Children.Add(Action("Tomorrow", Symbol.WeatherSunnyLow, true, () => Decide([task], "Moved to tomorrow", Symbol.Calendar, t => RitualData.ToDay(t, RitualData.Today.AddDays(1), "Move to Tomorrow"))));
            var pick = Action("Pick a date", Symbol.Calendar, true, () => { });
            pick.Flyout = PickFlyout(task);
            actions.Children.Add(pick);
            actions.Children.Add(Action("This Evening", Symbol.WeatherMoon, RitualData.CanEvening(task), () => Decide([task], "Kept for this evening", Symbol.WeatherMoon, RitualData.ToEvening)));
            actions.Children.Add(Action("Someday", Symbol.WeatherMoon, RitualData.CanSomeday(task), () => Decide([task], "Moved to Someday", Symbol.WeatherMoon, RitualData.ToSomeday)));
            actions.Children.Add(Action("Keep", Symbol.Checkmark, true, () => { _decisions[task.Id()] = ("Kept for today", Symbol.Checkmark); _last = [task.Id()]; _feedback = null; Rebuild(); }));
            stack.Children.Add(actions);
        }
        return Kit.Tray(stack, 12);
    }

    static Button Action(string title, Symbol icon, bool enabled, Action click)
    {
        var b = Kit.Btn(title, click, "quiet", icon, enabled);
        b.Margin = new Thickness(0, 0, 8, 6); b.MinHeight = 32; b.Padding = new Thickness(10, 5);
        return b;
    }

    FlyoutBase PickFlyout(JsonObject task)
    {
        var calendar = new Avalonia.Controls.Calendar { SelectedDate = DateTime.Today.AddDays(1), DisplayDate = DateTime.Today.AddDays(1) };
        var flyout = new Flyout { Placement = PlacementMode.Bottom };
        flyout.Content = Kit.Stack(10, calendar, Kit.Row(8, Kit.Btn("Cancel", () => flyout.Hide()), Kit.Btn("Move", () =>
        {
            flyout.Hide();
            if (calendar.SelectedDate is not { } d) return;
            var day = DateOnly.FromDateTime(d);
            Decide([task], "Moved to " + RitualData.ShortDay(Civil.Key(day)), Symbol.Calendar, t => RitualData.ToDay(t, day, "Reschedule"));
        }, "primary")));
        return flyout;
    }

    void MoveAllTomorrow()
        => Decide(Undecided, "Moved to tomorrow", Symbol.Calendar, t => RitualData.ToDay(t, RitualData.Today.AddDays(1), "Move All to Tomorrow"));

    void Decide(List<JsonObject> tasks, string label, Symbol icon, Func<List<JsonObject>, System.Threading.Tasks.Task<bool>> write)
    {
        if (tasks.Count == 0) return;
        Do(async () =>
        {
            if (!await write(tasks)) { _feedback = "That change could not be saved. Try again."; return; }
            foreach (var t in tasks) _decisions[t.Id()] = (label, icon);
            _last = tasks.Select(t => t.Id()).ToList(); _feedback = null;
        });
    }

    Control Footer()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        var left = Kit.Row(10);
        if (_last.Count > 0 && RitualData.Actions.CanUndo)
            left.Children.Add(Kit.Btn("Undo", UndoLast, "quiet", Symbol.ArrowUndo));
        grid.Children.Add(left);
        if (_feedback is not null) { var t = Kit.Text(_feedback, "meta").Ink("TextSecondary"); t.VerticalAlignment = VerticalAlignment.Center; t.Margin = new Thickness(12, 0); Grid.SetColumn(t, 1); grid.Children.Add(t); }
        var close = Kit.Btn("Close the day", CloseDay, "primary"); close.Padding = new Thickness(18, 8);
        Grid.SetColumn(close, 2); grid.Children.Add(close);
        return grid;
    }

    void UndoLast()
    {
        var ids = _last;
        Do(async () => { await RitualData.Actions.UndoAsync(); foreach (var id in ids) _decisions.Remove(id); _last = new(); _feedback = "Undone"; });
    }

    void CloseDay()
    {
        Do(async () =>
        {
            var edits = DayPlan.MarkShutdown(RitualData.Rows("view_orders"), RitualData.Account, RitualData.TodayKey);
            if (await RitualData.QuietAsync(edits)) _closed = true; else _feedback = "Could not close the day.";
        });
    }

    Control Closing()
    {
        var line = Kit.Text(DayPlan.ClosingLine(RitualData.TodayKey), "emptyTitle");
        line.TextAlignment = Avalonia.Media.TextAlignment.Center;
        var stack = Kit.Stack(14, Kit.Icon(Symbol.WeatherMoon, 44, "Accent"), line);
        foreach (var c in stack.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
        var done = Kit.Btn("Done", Close, "primary"); done.HorizontalAlignment = HorizontalAlignment.Center; done.MinWidth = 160;
        stack.Children.Add(done);
        return Kit.Card(stack, 28);
    }
}
