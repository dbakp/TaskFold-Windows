using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>One square of a habit's week strip or heatmap, drawn the way the Mac draws it.</summary>
public sealed class HabitCell : Control
{
    public HabitDayState State { get; }
    readonly double _size;

    public HabitCell(HabitDayState state, double size = 16)
    {
        State = state; _size = size;
        Width = size; Height = size;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(0.5, 0.5, _size - 1, _size - 1);
        var round = Math.Max(3, _size / 5);
        var accent = Ui.Brush(this, "Crimson");
        switch (State)
        {
            case HabitDayState.Done:
                context.DrawRectangle(accent, null, rect, round, round);
                if (_size >= 16)
                {
                    var tick = new Pen(Brushes.White, Math.Max(1.5, _size / 10), lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
                    context.DrawLine(tick, new Point(_size * 0.27, _size * 0.52), new Point(_size * 0.43, _size * 0.68));
                    context.DrawLine(tick, new Point(_size * 0.43, _size * 0.68), new Point(_size * 0.74, _size * 0.34));
                }
                break;
            case HabitDayState.Pending: context.DrawRectangle(null, new Pen(accent, 2), rect, round, round); break;
            case HabitDayState.Missed: context.DrawRectangle(Ui.Brush(this, "SurfaceSunken"), null, rect, round, round); break;
            case HabitDayState.NotScheduled: context.DrawRectangle(null, new Pen(Ui.Brush(this, "TextTertiary", 1), 0.75, new DashStyle([2, 2], 0)), rect, round, round); break;
            case HabitDayState.Vacation: context.DrawRectangle(Ui.Brush(this, "Crimson", 0.25), null, rect, round, round); break;
            case HabitDayState.Untracked: context.DrawRectangle(Ui.Brush(this, "SurfaceSunken", 0.45), null, rect, round, round); break;
            default: context.DrawRectangle(null, new Pen(Ui.Brush(this, "Separator"), 0.75), rect, round, round); break;
        }
    }
}

/// <summary>The Habits section: tracked recurring tasks with streaks, a week strip, check-in, and a history detail.</summary>
public sealed class HabitsView : UserControl
{
    readonly AppHost _host = AppHost.Current;
    string? _detail;

    public HabitsView()
    {
        AttachedToVisualTree += (_, _) => { _host.DataChanged += Build; Build(); };
        DetachedFromVisualTree += (_, _) => _host.DataChanged -= Build;
        Tag = "habits";
    }

    List<HabitReading> Readings()
    {
        var tasks = _host.Rows("tasks").ToList();
        var calendar = DailyServices.Calendar(_host);
        var vacations = DailyServices.Goals(_host).AllVacationRanges.Select(r => new HabitVacationRange(r.From, r.Until)).ToList();
        var ids = Habits.Pruned(Habits.Ids(_host.Rows(Habits.Table), _host.UserId), tasks, _host.UserId);
        return ids.Select(id => Habits.Read(id, tasks, calendar, DateTimeOffset.Now, vacations, CultureInfo.GetCultureInfo("en-GB"), DailyServices.HabitRules))
            .Where(r => r is not null).Select(r => r!).ToList();
    }

    void Build()
    {
        var readings = Readings();
        var root = new StackPanel { MaxWidth = 860, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(28, 6, 28, 60), Spacing = 12 };
        if (_detail is { } id && readings.FirstOrDefault(r => r.HabitId == id) is { } one) { root.Children.Add(Detail(one)); Content = new ScrollViewer { Content = root }; return; }
        _detail = null;

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 8, 0, 4) };
        var titles = new StackPanel { Spacing = 2 };
        titles.Children.Add(Ui.Text("Habits", "contentTitle"));
        titles.Children.Add(Ui.Text(readings.Count == 1 ? "1 habit" : $"{readings.Count} habits", "secondary"));
        head.Children.Add(titles);
        var add = Ui.Button("New habit", () => _ = HabitEditor.ShowAsync(null), "primary", new SymbolIcon { Symbol = Symbol.Add, FontSize = 14 });
        add.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(add, 1); head.Children.Add(add);
        root.Children.Add(head);

        if (readings.Count == 0)
        {
            var empty = new StackPanel { Spacing = 6, Margin = new Thickness(0, 24, 0, 0) };
            empty.Children.Add(Ui.Text("No habits yet", "emptyTitle"));
            empty.Children.Add(Ui.Text("Habits are repeating tasks you want to keep a streak on. Every check-in is just completing today's task.", "secondary", wrap: true));
            root.Children.Add(empty);
        }
        for (var i = 0; i < readings.Count; i++) root.Children.Add(Card(readings[i], readings, i));
        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
    }

    // ---- Card ----

    Control Card(HabitReading r, List<HabitReading> all, int index)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 20 };
        var check = CheckButton(r);
        check.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(check);

        var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Ui.Text(r.Title, size: 15, weight: FontWeight.SemiBold));
        text.Children.Add(Ui.Text(r.Schedule, "secondary", size: 12));
        var streak = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        if (r.CurrentStreak.Length > 0)
        {
            var chip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            var bolt = new SymbolIcon { Symbol = Symbol.Flash, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
            bolt.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "Crimson");
            chip.Children.Add(bolt);
            chip.Children.Add(Ui.Text($"{r.CurrentStreak.Length}-day streak", size: 12, weight: FontWeight.Medium, brush: "Crimson"));
            streak.Children.Add(chip);
        }
        else streak.Children.Add(Ui.Text("No streak yet", "tertiary", size: 12));
        if (r.BestStreak.Length > 0) streak.Children.Add(Ui.Text("Best " + r.BestStreak.Length, "meta"));
        // One stats line: the streak, the best one and the month's rate (the exact count is the tooltip and the history page).
        var month = Ui.Text(r.MonthRate is { } rate ? $"{rate}% this month" : "Not enough days this month", "meta");
        if (r.MonthRate is not null) ToolTip.SetTip(month, $"{r.MonthDone} of {r.MonthScheduled} scheduled days this month");
        streak.Children.Add(month);
        text.Children.Add(streak);
        Grid.SetColumn(text, 1); grid.Children.Add(text);

        var week = WeekStrip(r);
        week.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(week, 2); grid.Children.Add(week);

        var card = Ui.Card(grid, 14);
        card.Cursor = new Cursor(StandardCursorType.Hand);
        var streakName = r.CurrentStreak.Length > 0 ? $"{r.CurrentStreak.Length}-day streak" : "no streak yet";
        Avalonia.Automation.AutomationProperties.SetName(card, $"{r.Title}, {r.Schedule}, {streakName}, " + (r.DoneToday ? "done today" : r.CanCheckIn ? "not checked in today" : "not scheduled today"));
        card.PointerReleased += (_, e) => { if (e.InitialPressMouseButton == Avalonia.Input.MouseButton.Left && e.Source is not Button && !IsInside<Button>(e.Source)) { _detail = r.HabitId; Build(); } };
        card.ContextRequested += (_, e) => { Menu(card, r, all, index); e.Handled = true; };
        return card;
    }

    static bool IsInside<T>(object? source) where T : class
    {
        for (var v = source as Avalonia.Visual; v is not null; v = v.GetVisualParent()) if (v is T) return true;
        return false;
    }

    static Control WeekStrip(HabitReading r)
    {
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var last = r.Week.Count - 1;
        for (var i = 0; i < r.Week.Count; i++)
        {
            var day = r.Week[i];
            var isToday = i == last;
            var col = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center };
            // The initial is a visual cue only; the cell carries the full day and state for screen readers. Today's initial is bold with an underline mark.
            var initial = Ui.Text(day.Date.ToString("ddd", CultureInfo.CurrentCulture)[..1].ToUpper(CultureInfo.CurrentCulture), "meta", size: 12, weight: isToday ? FontWeight.Bold : null).With(t => t.HorizontalAlignment = HorizontalAlignment.Center);
            Avalonia.Automation.AutomationProperties.SetAccessibilityView(initial, Avalonia.Automation.AccessibilityView.Raw);
            col.Children.Add(initial);
            col.Children.Add(new HabitCell(day.State, 28));
            col.Children.Add(new Border { Height = 2, Width = 12, CornerRadius = new CornerRadius(1), HorizontalAlignment = HorizontalAlignment.Center, IsVisible = true, Opacity = isToday ? 1 : 0 }.Res(Border.BackgroundProperty, "Crimson"));
            var name = (isToday ? "Today, " : "") + day.Date.ToString("dddd d MMM", CultureInfo.CurrentCulture) + ", " + day.State.Spoken();
            ToolTip.SetTip(col, name);
            Avalonia.Automation.AutomationProperties.SetName(col, name);
            strip.Children.Add(col);
        }
        return strip;
    }

    Control CheckButton(HabitReading r)
    {
        var done = r.DoneToday;
        var label = done ? "Done today" : r.CanCheckIn ? "Check in" : r.OccurrenceId is null ? "Series finished" : "Not scheduled today";
        var button = new Button { Padding = new Thickness(10, 6), MinWidth = 120, HorizontalContentAlignment = HorizontalAlignment.Center, IsEnabled = r.CanCheckIn || done };
        var icon = new SymbolIcon { Symbol = done ? Symbol.CheckmarkCircle : Symbol.Circle, FontSize = 16 };
        button.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { icon, new TextBlock { Text = label, FontSize = 13, FontWeight = FontWeight.Medium } } };
        button.Classes.Add("quiet");
        if (r.CanCheckIn || done) icon.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "Crimson");
        if (done)
        {
            // Done reads as done, not disabled: tinted fill, crimson check, full-strength label; nothing to click.
            button.Res(Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, "CrimsonTint");
            button.IsHitTestVisible = false; button.Focusable = false;
        }
        else if (r.CanCheckIn)
        {
            button.BorderThickness = new Thickness(1);
            button.Res(Avalonia.Controls.Primitives.TemplatedControl.BorderBrushProperty, "Crimson");
        }
        if (r.CanCheckIn) button.Click += async (_, _) => await CheckIn(r);
        return button;
    }

    async System.Threading.Tasks.Task CheckIn(HabitReading r)
    {
        if (r.OccurrenceId is { } id && _host.Find("tasks", id) is { } task) await TaskActions.Current.ToggleAsync(task);
    }

    void Menu(Control anchor, HabitReading r, List<HabitReading> all, int index)
    {
        var menu = new ContextMenu();
        MenuItem Item(string header, Action run, bool enabled = true) => new() { Header = header, IsEnabled = enabled, Command = new Relay(run) };
        menu.Items.Add(Item("Check in", () => _ = CheckIn(r), r.CanCheckIn));
        menu.Items.Add(Item("Show history", () => { _detail = r.HabitId; Build(); }));
        menu.Items.Add(Item("Edit habit…", () => _ = HabitEditor.ShowAsync(r.HabitId)));
        if (r.OccurrenceId is { } open) menu.Items.Add(Item("Open task", () => Shell.OpenTask?.Invoke(open)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Move up", () => Move(all, index, -1), index > 0));
        menu.Items.Add(Item("Move down", () => Move(all, index, 1), index < all.Count - 1));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Stop tracking", () => _ = Stop(r)));
        menu.Open(anchor);
    }

    void Move(List<HabitReading> all, int index, int by)
    {
        var ids = all.Select(r => r.HabitId).ToList();
        var to = Math.Clamp(index + by, 0, ids.Count - 1);
        (ids[index], ids[to]) = (ids[to], ids[index]);
        _ = TaskActions.Current.SendAsync(Habits.Reorder(ids, _host.Rows("tasks"), _host.Rows(Habits.Table), _host.UserId));
    }

    async System.Threading.Tasks.Task Stop(HabitReading r)
    {
        if (_host.Find("tasks", r.HabitId) is not { } task) return;
        await TaskActions.Current.SendAsync(Habits.SetTracked(task, false, _host.Rows("tasks"), _host.Rows(Habits.Table), _host.UserId, DailyServices.HabitRules));
        _detail = null;
    }

    // ---- Detail ----

    Control Detail(HabitReading r)
    {
        var stack = new StackPanel { Spacing = 14, Margin = new Thickness(0, 8, 0, 0) };
        var back = Ui.Button("Habits", () => { _detail = null; Build(); }, "link", new SymbolIcon { Symbol = Symbol.ChevronLeft, FontSize = 12 });
        back.HorizontalAlignment = HorizontalAlignment.Left;
        stack.Children.Add(back);
        stack.Children.Add(Ui.Text(r.Title, "contentTitle", wrap: true));
        stack.Children.Add(Ui.Text(r.Schedule + (r.TrackedSince is { } since ? " · History since " + since : ""), "secondary", wrap: true));

        var tiles = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 10 };
        void Tile(int col, string title, string value, string caption)
        {
            var s = new StackPanel { Spacing = 2 };
            s.Children.Add(Ui.Text(title, "meta"));
            s.Children.Add(Ui.Text(value, size: 26, weight: FontWeight.SemiBold));
            s.Children.Add(Ui.Text(caption, "meta"));
            var card = Ui.Card(s, 12); Grid.SetColumn(card, col); tiles.Children.Add(card);
        }
        Tile(0, "Streak", r.CurrentStreak.Length.ToString(), r.CurrentStreak.Since is { } cs ? "since " + cs : r.CurrentStreak.Length == 1 ? "day" : "days");
        Tile(1, "Best", r.BestStreak.Length.ToString(), r.BestStreak.Since is { } bs ? "since " + bs : r.BestStreak.Length == 1 ? "day" : "days");
        Tile(2, "This month", r.MonthRate is { } m ? m + "%" : "–", r.MonthScheduled == 0 ? "no days judged yet" : $"{r.MonthDone} of {r.MonthScheduled} days");
        stack.Children.Add(tiles);

        if (r.CanCheckIn) { var b = Ui.Button("Check in for today", () => _ = CheckIn(r), "primary", new SymbolIcon { Symbol = Symbol.CheckmarkCircle, FontSize = 16 }); b.HorizontalAlignment = HorizontalAlignment.Left; stack.Children.Add(b); }

        stack.Children.Add(Ui.Text("Last 12 weeks", "sectionHeader"));
        stack.Children.Add(Heatmap(r));

        stack.Children.Add(Ui.Text("Recent check-ins", "sectionHeader"));
        if (r.Recent.Count == 0) stack.Children.Add(Ui.Text("Nothing checked in yet. Completing today's task counts as a check-in.", "secondary", wrap: true));
        foreach (var c in r.Recent.Take(8))
            stack.Children.Add(Ui.Text(DateOnly.ParseExact(c.Day, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToString("dddd d MMMM", CultureInfo.GetCultureInfo("en-GB")), size: 13));
        return stack;
    }

    static Control Heatmap(HabitReading r)
    {
        var outer = new StackPanel { Spacing = 8 };
        var grid = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        var letters = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 4, 0) };
        if (r.Heatmap.Count > 0)
            foreach (var d in r.Heatmap[0].Days) letters.Children.Add(Ui.Text(d.Date.ToString("ddd", CultureInfo.InvariantCulture)[..1], "meta", size: 12).With(t => { t.Height = 20; t.Width = 14; }));
        grid.Children.Add(letters);
        foreach (var week in r.Heatmap)
        {
            var col = new StackPanel { Spacing = 3 };
            foreach (var day in week.Days) { var cell = new HabitCell(day.State, 20); ToolTip.SetTip(cell, day.Id + " · " + day.State.Spoken()); col.Children.Add(cell); }
            grid.Children.Add(col);
        }
        outer.Children.Add(grid);
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
        foreach (var (state, name) in new[] { (HabitDayState.Done, "Done"), (HabitDayState.Missed, "Missed"), (HabitDayState.NotScheduled, "Not scheduled"), (HabitDayState.Vacation, "Vacation") })
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            item.Children.Add(new HabitCell(state, 12));
            item.Children.Add(Ui.Text(name, "meta", size: 12));
            legend.Children.Add(item);
        }
        outer.Children.Add(legend);
        return outer;
    }
}

static class ControlExtensions
{
    public static T With<T>(this T control, Action<T> set) { set(control); return control; }
}

/// <summary>Create or edit a habit: a repeating task that is tracked for streaks.</summary>
public sealed class HabitEditor : UserControl
{
    readonly string? _habit;
    readonly TextBox _title = new() { PlaceholderText = "Read 20 pages", FontSize = 15 };
    readonly ComboBox _schedule = new() { ItemsSource = new[] { "Every day", "Every weekday", "Choose days" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
    readonly List<CheckBox> _days = new();
    readonly StackPanel _daysHost = new() { Orientation = Orientation.Horizontal, Spacing = 8, IsVisible = false };
    readonly TextBlock _error = new() { FontSize = 12 };

    public static System.Threading.Tasks.Task ShowAsync(string? habitId)
        => Shell.ShowDialogAsync(new HabitEditor(habitId), habitId is null ? "New habit" : "Edit habit", 460, 380);

    HabitEditor(string? habit)
    {
        _habit = habit;
        var host = AppHost.Current;
        var names = new[] { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        for (var i = 0; i < 7; i++) { var box = new CheckBox { Content = names[i], IsChecked = i is >= 1 and <= 5, Tag = i }; _days.Add(box); _daysHost.Children.Add(box); }
        _schedule.SelectionChanged += (_, _) => _daysHost.IsVisible = _schedule.SelectedIndex == 2;
        _error.Res(TextBlock.ForegroundProperty, "Crimson");

        var existing = habit is null ? null : Habits.OpenOccurrence(habit, host.Rows("tasks")) ?? host.Find("tasks", habit);
        if (existing is { } task)
        {
            _title.Text = task.StrOr("title");
            var p = task.Obj("recurrence_pattern");
            var days = p is null ? [] : HabitRecurrence.DaysOfWeek(p);
            if (p?.StrOr("type") == "weekly" && days.Count > 0 && days.Count < 7)
            {
                if (days.SequenceEqual([1, 2, 3, 4, 5])) _schedule.SelectedIndex = 1;
                else { _schedule.SelectedIndex = 2; foreach (var b in _days) b.IsChecked = days.Contains((int)b.Tag!); }
            }
        }

        var root = new StackPanel { Spacing = 12, Margin = new Thickness(28, 24, 28, 24) };
        root.Children.Add(Ui.Text(habit is null ? "New habit" : "Edit habit", "inspectorTitle"));
        root.Children.Add(Ui.Text("Habits are repeating tasks you want to keep a streak on. Every check-in is just completing today's task.", "secondary", wrap: true));
        root.Children.Add(Ui.Text("Name", "sectionHeader")); root.Children.Add(_title);
        root.Children.Add(Ui.Text("Repeats", "sectionHeader")); root.Children.Add(_schedule); root.Children.Add(_daysHost);
        root.Children.Add(_error);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Ui.Button("Cancel", () => Shell.CloseDialog(this), "quiet"));
        buttons.Children.Add(Ui.Button(habit is null ? "Add habit" : "Save", () => _ = Save(), "primary"));
        root.Children.Add(buttons);
        Content = root;
    }

    JsonObject Pattern()
    {
        var p = new JsonObject { ["type"] = "daily", ["interval"] = 1 };
        if (_schedule.SelectedIndex == 1) { p["type"] = "weekly"; p["daysOfWeek"] = new JsonArray(1, 2, 3, 4, 5); }
        else if (_schedule.SelectedIndex == 2)
        {
            var chosen = _days.Where(b => b.IsChecked == true).Select(b => (int)b.Tag!).ToList();
            if (chosen.Count is > 0 and < 7) { p["type"] = "weekly"; p["daysOfWeek"] = new JsonArray(chosen.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()); }
        }
        return p;
    }

    async System.Threading.Tasks.Task Save()
    {
        var host = AppHost.Current; var actions = TaskActions.Current;
        var title = (_title.Text ?? "").Trim();
        if (title.Length == 0) { _error.Text = "Give the habit a name."; return; }
        try
        {
            var pattern = Pattern();
            if (!Recurrence.Valid(pattern)) { _error.Text = "Choose at least one day."; return; }
            var rows = host.Rows("tasks").ToList();
            if (_habit is null)
            {
                var row = MutationCapture.NewTask(host.UserId, null, host.Today);
                row["title"] = title; row["priority"] = 4; row["is_recurring"] = true; row["recurrence_pattern"] = pattern;
                row = TaskPlanning.Fields(row, null, host.Zone) is { } planned ? Merge(row, planned) : row;
                var insert = MutationCapture.Prepare(RowEdit.Insert(row).ToMutation(), null);
                var tracked = Habits.SetTracked(row, true, rows, host.Rows(Habits.Table), host.UserId, DailyServices.HabitRules);
                if (await actions.SendAsync([insert, .. tracked])) { Shell.Toast?.Invoke("Habit added"); Shell.CloseDialog(this); }
            }
            else
            {
                var open = Habits.OpenOccurrence(_habit, rows) ?? host.Find("tasks", _habit);
                if (open is null) { Shell.CloseDialog(this); return; }
                await actions.PatchAsync(open, new JsonObject { ["title"] = title, ["recurrence_pattern"] = pattern, ["is_recurring"] = true }, "Edited habit");
                Shell.CloseDialog(this);
            }
        }
        catch (Exception e) when (e is FeatureFailure or PlannerFailure or InvalidOperationException) { _error.Text = e.Message; }
    }

    static JsonObject Merge(JsonObject row, JsonObject fields)
    {
        var copy = row.Clone();
        foreach (var (k, v) in fields) copy[k] = v?.DeepClone();
        return copy;
    }
}
