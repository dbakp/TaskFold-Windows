using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using FluentIcons.Common;
using Taskfold.App.Models;
using Taskfold.Core;

namespace Taskfold.App.Views.Rituals;

/// <summary>
/// Plan Your Day (Ctrl+Alt+P) and Review This Week (Ctrl+Alt+W). Triage one card at a time (T today, M tomorrow, D pick a date,
/// Space complete, Right skip), then for the day: Estimate, Time-block and Done. Each decision is its own undoable change.
/// </summary>
public sealed class PlanDayView : RitualView
{
    readonly bool _week;
    readonly List<JsonObject> _queue;
    int _index;
    DayPlanStep _step;
    readonly Dictionary<string, string> _handled = new();
    string? _highlight, _customFor, _feedback;
    string _customText = "";
    Button? _pickButton;
    bool _picking;
    DateTime _picked = DateTime.Today;
    bool _plannedMarked;

    public PlanDayView(bool week = false, DayPlanStep? start = null)
    {
        _week = week;
        _queue = RitualData.TriageQueue(week);
        _step = week ? DayPlanStep.Triage : start ?? (_queue.Count == 0 ? DayPlanStep.Estimate : DayPlanStep.Triage);
        Start();
        if (_step == DayPlanStep.Done) MarkPlanned();
    }

    bool Guided => !_week;
    bool InTriage => !Guided || _step == DayPlanStep.Triage;
    List<JsonObject> Today => RitualData.DayTasks();
    List<DayPlanStep> Eligible => DayPlan.EligibleSteps(_queue.Count, Today);
    JsonObject? Current => _index < _queue.Count ? RitualData.Live(_queue[_index].Id()) ?? _queue[_index] : null;
    string Title => _week ? "Review this week" : "Plan your day";

    // ---- Build ----

    protected override Control Build()
    {
        var header = Header();
        Control body = InTriage ? TriageBody() : _step switch
        {
            DayPlanStep.Estimate => EstimateBody(),
            DayPlanStep.TimeBlock => TimeBlockBody(),
            _ => DoneBody(),
        };
        return Kit.Frame(header, body, InTriage ? null : Footer(), _step == DayPlanStep.TimeBlock ? 820 : 640, centerVertically: InTriage && Current is not null);
    }

    Control Header()
    {
        var current = Current;
        var trailing = Guided && _step != DayPlanStep.Triage ? _step.AccessibilityLabel().Replace(", ", " · ")
            : current is null ? "All planned" : $"{Math.Min(_index + 1, _queue.Count)} of {_queue.Count}";
        var head = Kit.Header(Title, trailing, Close, Guided && _step != DayPlanStep.Triage ? "Close" : current is null ? "Done" : "Close");
        var stack = Kit.Stack(10, head);
        if (Guided) stack.Children.Add(Kit.Steps(DayPlanSteps.All.Select(s => s.Title()).ToList(), (int)_step));
        if (InTriage && !Guided) stack.Children.Add(Kit.Capsule((double)Math.Min(_index, _queue.Count) / Math.Max(1, _queue.Count), false, 5));
        head.Margin = new Thickness(0);
        return stack;
    }

    // ---- Triage ----

    Control TriageBody()
    {
        var stack = Kit.Stack(16);
        stack.Margin = new Thickness(0, 8, 0, 0);
        if (Current is { } task)
        {
            stack.Children.Add(Card(task));
            stack.Children.Add(Actions(task));
        }
        else stack.Children.Add(Summary());
        if (_feedback is not null) stack.Children.Add(Kit.Note(_feedback));
        return stack;
    }

    Control Card(JsonObject task)
    {
        var meta = Kit.Row(10);
        if (Row.Priority(task) < 4) meta.Children.Add(Kit.Row(4, Kit.Icon(Symbol.Flag, 13, "Crimson"), Kit.Text(PriorityLabel.Short(Row.Priority(task)), "chip").Ink("Crimson")));
        if (RitualData.Project(task.Str("project_id")) is { } project)
            meta.Children.Add(Kit.Row(5, new Avalonia.Controls.Shapes.Ellipse { Width = 8, Height = 8, Fill = ShellModel.ProjectBrush(project), VerticalAlignment = VerticalAlignment.Center }, Kit.Text(project.StrOr("name"), "chip").Ink("TextSecondary")));
        var due = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        if (Civil.Parse(TaskPlanner.PlannedDay(task, RitualData.Zone)) is { } day)
        {
            var overdue = Civil.DaysBetween(day, RitualData.Today);
            var ink = overdue > 0 ? "Danger" : "TextSecondary";
            due.Children.Add(Kit.Row(5, Kit.Icon(overdue > 0 ? Symbol.Warning : Symbol.Calendar, 13, ink), Kit.Text(RitualData.ShortDay(Civil.Key(day)), "chip").Ink(ink)));
            if (overdue > 0) due.Children.Add(Kit.Text(overdue == 1 ? "1 day overdue" : $"{overdue} days overdue", "chip").Ink("Danger"));
        }
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(meta); Grid.SetColumn(due, 1); top.Children.Add(due);
        var title = Kit.Text(task.StrOr("title").Length == 0 ? "Untitled task" : task.StrOr("title"));
        title.FontSize = 19; title.FontWeight = Avalonia.Media.FontWeight.SemiBold;
        var content = Kit.Stack(12, top, title);
        if (task.StrOr("description") is { Length: > 0 } note) { var t = Kit.Secondary(note); t.MaxLines = 5; t.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis; content.Children.Add(t); }
        var children = RitualData.Tasks.Where(t => t.StrOr("parent_id") == task.Id()).ToList();
        if (children.Count > 0) content.Children.Add(Kit.Row(6, Kit.Icon(Symbol.CheckmarkCircle, 13, "TextSecondary"), Kit.Text($"{children.Count(Row.Completed)} of {children.Count} subtasks done", "chip").Ink("TextSecondary")));
        var card = Kit.Card(content, 22, "Cell", 16);
        card.MinHeight = 120;
        return card;
    }

    Control Actions(JsonObject task)
    {
        var tiles = new UniformGrid { Rows = 1, Columns = 5 };
        void Add(Control c) { c.Margin = new Thickness(0, 0, 8, 0); tiles.Children.Add(c); }
        Add(Kit.Tile("Today", Symbol.WeatherSunny, "T", () => Advance("Today", t => Schedule(t, RitualData.Today)), true));
        Add(Kit.Tile("Tomorrow", Symbol.WeatherSunnyLow, "M", () => Advance("Tomorrow", t => Schedule(t, RitualData.Today.AddDays(1)))));
        _pickButton = Kit.Tile("Pick date", Symbol.Calendar, "D", () => { });
        _pickButton.Flyout = PickFlyout();
        Add(_pickButton);
        Add(Kit.Tile("Complete", Symbol.CheckmarkCircle, "Space", () => Advance("Complete", async t => { await RitualData.Actions.ToggleAsync(t); return true; })));
        Add(Kit.Tile("Skip", Symbol.ArrowRight, "→", () => Advance("Skip", _ => System.Threading.Tasks.Task.FromResult(true))));
        var stack = Kit.Stack(10, tiles);
        if (Guided)
        {
            var mini = new UniformGrid { Rows = 1, Columns = 2 };
            mini.Children.Add(Mini("This Evening", Symbol.WeatherMoon, "E", RitualData.CanEvening(task), () => Advance("This Evening", t => RitualData.ToEvening([t]))));
            mini.Children.Add(Mini("Someday", Symbol.WeatherMoon, "S", RitualData.CanSomeday(task), () => Advance("Someday", t => RitualData.ToSomeday([t]))));
            stack.Children.Add(mini);
            // The two ways around triage sit in one row under the tiles, as buttons rather than loose links.
            var ways = Kit.Row(8);
            if (RitualData.Tasks.Count(IsOverdueEditable) >= 3)
                ways.Children.Add(Kit.Btn("Reschedule overdue tasks smartly…", () => ShowOver(new SmartRescheduleView(), DropRescheduled), "ghost"));
            ways.Children.Add(Kit.Btn("Skip triage, go to estimates", () => Go(DayPlan.Next(DayPlanStep.Triage, Eligible)), "ghost", Symbol.ArrowRight));
            stack.Children.Add(ways);
        }
        return stack;
    }

    static bool IsOverdueEditable(JsonObject t) => Planning.Eligible(t) && RitualData.Editable(t) && SmartReschedule.IsOverdue(t, RitualData.TodayKey, RitualData.Zone);

    Control Mini(string title, Symbol icon, string key, bool enabled, Action click)
    {
        var b = new Button
        {
            Content = Kit.Row(8, Kit.Icon(icon, 15, "TextPrimary"), Kit.Text(title, "chip"), Kit.KeyCap(key)),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, IsEnabled = enabled, MinHeight = 36, Margin = new Thickness(0, 0, 8, 0),
        };
        b.Classes.Add("quiet");
        b.Click += (_, _) => click();
        return b;
    }

    FlyoutBase PickFlyout()
    {
        var calendar = new Avalonia.Controls.Calendar { SelectedDate = _picked, DisplayDate = _picked };
        var flyout = new Flyout { Placement = PlacementMode.Bottom };
        flyout.Content = Kit.Stack(10, calendar, Kit.Row(8,
            Kit.Btn("Cancel", () => flyout.Hide()),
            Kit.Btn("Schedule", () =>
            {
                flyout.Hide();
                if (calendar.SelectedDate is { } d) Advance("Scheduled", t => Schedule(t, DateOnly.FromDateTime(d)));
            }, "primary")));
        flyout.Opened += (_, _) => _picking = true;
        flyout.Closed += (_, _) => _picking = false;
        return flyout;
    }

    static System.Threading.Tasks.Task<bool> Schedule(JsonObject task, DateOnly day) => RitualData.ToDay([task], day, "Scheduled for " + RitualData.ShortDay(Civil.Key(day)));

    async void Advance(string label, Func<JsonObject, System.Threading.Tasks.Task<bool>> perform)
    {
        if (Current is not { } shown) return;
        var live = RitualData.Live(shown.Id());
        if (live is null || Row.Completed(live)) { _feedback = "This task changed. Close planning and reopen the current list."; Rebuild(); return; }
        if (!await perform(live)) { _feedback = "This decision could not be saved. Try again."; Rebuild(); return; }
        _feedback = null;
        _handled[shown.Id()] = label;
        _index++;
        Rebuild();
    }

    void DropRescheduled()
    {
        // Tasks Smart reschedule moved are no longer overdue, so they leave the queue.
        _queue.RemoveAll(task =>
        {
            var before = TaskPlanner.PlannedDay(task, RitualData.Zone);
            if (before.Length == 0 || string.CompareOrdinal(before, RitualData.TodayKey) >= 0 || RitualData.Live(task.Id()) is not { } now) return false;
            return string.CompareOrdinal(TaskPlanner.PlannedDay(now, RitualData.Zone), RitualData.TodayKey) >= 0;
        });
        _index = Math.Min(_index, _queue.Count);
    }

    Control Summary()
    {
        var counts = _handled.Values.GroupBy(v => v).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}").ToList();
        var stack = Kit.Stack(12,
            Kit.Icon(Symbol.CheckmarkCircle, 40, "Accent"),
            Kit.Text(Guided ? "Triage complete" : "Your week is reviewed", "emptyTitle"),
            Kit.Secondary(counts.Count == 0 ? "Nothing needed a decision." : string.Join(" · ", counts)));
        foreach (var c in stack.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
        if (Guided)
        {
            stack.Children.Add(Center(Kit.Btn("Estimate your day", () => Go(DayPlan.Next(DayPlanStep.Triage, Eligible)), "primary")));
            stack.Children.Add(Center(Kit.Link("Finish for now", Close)));
        }
        else stack.Children.Add(Center(Kit.Btn("Done", Close, "primary")));
        return Kit.Card(stack, 26);
    }

    static Control Center(Control c) { c.HorizontalAlignment = HorizontalAlignment.Center; return c; }

    // ---- Estimate ----

    Control EstimateBody()
    {
        var tasks = Today;
        var pending = DayPlan.WithoutEstimate(tasks);
        var estimated = tasks.Where(t => Row.DurationMinutes(t) is not null).ToList();
        var stack = Kit.Stack(16, Kit.Heading("How long will each one take?"), CapacityCard());
        if (tasks.Count == 0) stack.Children.Add(Kit.Note("Nothing is planned for today yet."));
        else if (pending.Count == 0) stack.Children.Add(Kit.Row(8, Kit.Icon(Symbol.CheckmarkCircle, 16, "Success"), Kit.Text("Everything has an estimate.")));
        else
        {
            stack.Children.Add(Kit.Section("Needs an estimate"));
            var hot = pending.FirstOrDefault(t => t.Id() == _highlight) ?? pending[0];
            foreach (var t in pending) stack.Children.Add(EstimateRow(t, t.Id() == hot.Id()));
        }
        if (estimated.Count > 0)
        {
            stack.Children.Add(Kit.Section("Estimated"));
            foreach (var t in estimated) stack.Children.Add(EstimateRow(t, false));
        }
        stack.Children.Add(Kit.Text("1–4 pick 15m, 30m, 1h or 2h for the highlighted task · 5 custom · ↑↓ move · Enter next step", "meta").Ink("TextTertiary"));
        return stack;
    }

    Control CapacityCard()
    {
        var totals = DayPlan.Totals(RitualData.Tasks, RitualData.Events, RitualData.Today, RitualData.Hours, RitualData.Zone);
        var stack = Kit.Stack(8,
            Kit.Text("Today's capacity", "sectionHeader"),
            Kit.Text(totals.CapacityLabel, "meta").Ink("TextSecondary"),
            Kit.Capsule(totals.Fraction, totals.IsOver, 8));
        if (totals.OverNote is { } over) stack.Children.Add(Kit.Row(6, Kit.Icon(Symbol.Hourglass, 14, "Caution"), Kit.Text(over, "meta").Ink("Caution")));
        else if (totals.UnestimatedCount > 0) stack.Children.Add(Kit.Text(totals.UnestimatedCount == 1 ? "1 task has no estimate yet." : $"{totals.UnestimatedCount} tasks have no estimate yet.", "meta").Ink("TextSecondary"));
        return Kit.Card(stack, 16);
    }

    Control EstimateRow(JsonObject task, bool highlighted)
    {
        var minutes = Row.DurationMinutes(task);
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        if (Row.Priority(task) < 4) { var f = Kit.Icon(Symbol.Flag, 13, "Crimson"); f.Margin = new Thickness(0, 0, 8, 0); top.Children.Add(f); }
        var title = Kit.Text(task.StrOr("title"));
        Grid.SetColumn(title, 1); top.Children.Add(title);
        if (minutes is { } m) { var d = Kit.Text(Kit.Dur(m), "badge").Ink("TextSecondary"); Grid.SetColumn(d, 2); top.Children.Add(d); }
        var chips = new WrapPanel { Orientation = Orientation.Horizontal };
        for (var i = 0; i < DayPlan.Chips.Length; i++)
        {
            var value = DayPlan.Chips[i];
            chips.Children.Add(Chip(Kit.Dur(value), i + 1, minutes == value, () => { _highlight = task.Id(); SetEstimate(task, value); }));
        }
        chips.Children.Add(Chip("Custom", 5, minutes is { } c && !DayPlan.Chips.Contains(c), () => BeginCustom(task)));
        var stack = Kit.Stack(8, top, chips);
        if (_customFor == task.Id())
        {
            var box = new TextBox { Text = _customText, Watermark = "Minutes", Width = 120 };
            box.TextChanged += (_, _) => _customText = box.Text ?? "";
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitCustom(); e.Handled = true; } };
            stack.Children.Add(Kit.Row(8, box, Kit.Btn("Set", CommitCustom, "primary"), Kit.Btn("Cancel", () => { _customFor = null; Rebuild(); })));
            Avalonia.Threading.Dispatcher.UIThread.Post(() => box.Focus());
        }
        var border = new Border { Child = stack, Padding = new Thickness(12), CornerRadius = new CornerRadius(10) }.Fill(highlighted ? "SelectionFill" : "Tray");
        if (highlighted) border.Stroke("Accent");
        border.PointerPressed += (_, _) => { _highlight = task.Id(); Rebuild(); };
        return border;
    }

    Control Chip(string title, int key, bool selected, Action click)
    {
        var b = new Button
        {
            Content = Kit.Row(5, Kit.Text(title, "chip").Ink(selected ? "OnAccent" : "TextPrimary"), Kit.Text(key.ToString(), "badge").Ink(selected ? "OnAccent" : "TextSecondary")),
            Margin = new Thickness(0, 0, 8, 6), MinWidth = 72, MinHeight = 32, HorizontalContentAlignment = HorizontalAlignment.Center, CornerRadius = new CornerRadius(10),
        };
        b.Dyn(Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, selected ? "Accent" : "Cell");
        b.Dyn(Avalonia.Controls.Primitives.TemplatedControl.BorderBrushProperty, "Separator");
        b.Click += (_, _) => click();
        return b;
    }

    void BeginCustom(JsonObject task) { _highlight = task.Id(); _customFor = task.Id(); _customText = Row.DurationMinutes(task)?.ToString() ?? ""; Rebuild(); }

    void CommitCustom()
    {
        var task = Today.FirstOrDefault(t => t.Id() == _customFor);
        _customFor = null;
        if (task is null) { Rebuild(); return; }
        if (!int.TryParse(_customText.Trim(), out var minutes) || minutes is < 1 or > 10080) { _feedback = "Choose an estimate between 1 minute and 7 days."; Rebuild(); return; }
        SetEstimate(task, minutes);
    }

    void SetEstimate(JsonObject task, int minutes) => Do(async () => { await RitualData.SetEstimate(task, minutes); _feedback = null; });

    void ApplyChip(int index)
    {
        var pending = DayPlan.WithoutEstimate(Today);
        if (pending.Count == 0) return;
        var target = pending.FirstOrDefault(t => t.Id() == _highlight) ?? pending[0];
        if (index >= DayPlan.Chips.Length) { BeginCustom(target); return; }
        var at = pending.FindIndex(t => t.Id() == target.Id());
        var next = pending.Skip(at + 1).FirstOrDefault() ?? pending.FirstOrDefault(t => t.Id() != target.Id());
        _highlight = next?.Id();
        SetEstimate(target, DayPlan.Chips[index]);
    }

    void MoveHighlight(int delta)
    {
        var pending = DayPlan.WithoutEstimate(Today);
        if (pending.Count == 0) return;
        var at = Math.Max(0, pending.FindIndex(t => t.Id() == _highlight));
        _highlight = pending[Math.Clamp(at + delta, 0, pending.Count - 1)].Id();
        Rebuild();
    }

    // ---- Time-block ----

    Control TimeBlockBody()
    {
        var tasks = Today;
        var totals = DayPlan.Totals(RitualData.Tasks, RitualData.Events, RitualData.Today, RitualData.Hours, RitualData.Zone);
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(Kit.Heading("Fit it in"));
        var cap = Kit.Text(totals.CapacityLabel, "meta").Ink("TextSecondary"); cap.VerticalAlignment = VerticalAlignment.Bottom;
        Grid.SetColumn(cap, 1); head.Children.Add(cap);
        var ready = tasks.Any(t => Row.DurationMinutes(t) is not null && !DayPlan.IsTimed(t, RitualData.Zone));
        var handoffText = Kit.Text(ready ? "Schedule my day proposes a time for every task you estimated, around your meetings. You review it before anything moves."
            : "Everything estimated already has a time. Place the rest by hand below.", "meta").Ink("TextSecondary");
        var handoff = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        handoff.Children.Add(handoffText);
        var go = Kit.Btn("Schedule my day", () => ShowOver(new ScheduleMyDayView(), null), "primary", null, ready);
        go.Margin = new Thickness(12, 0, 0, 0); go.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(go, 1); handoff.Children.Add(go);
        var stack = Kit.Stack(14, head, Kit.Tray(handoff));
        if (_feedback is not null) stack.Children.Add(Kit.Tray(Kit.Row(8, Kit.Icon(Symbol.CheckmarkCircle, 15, "TextSecondary"), Kit.Text(_feedback, "meta").Ink("TextSecondary"))));
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("*,16,250") };
        layout.Children.Add(DayTimeline.Make(RitualData.Today, tasks, RitualData.Events, RitualData.Hours, RitualData.Zone));
        var unscheduled = Unscheduled(tasks);
        Grid.SetColumn(unscheduled, 2); layout.Children.Add(unscheduled);
        stack.Children.Add(layout);
        return stack;
    }

    Control Unscheduled(List<JsonObject> tasks)
    {
        var open = tasks.Where(t => !DayPlan.IsTimed(t, RitualData.Zone)).ToList();
        var stack = Kit.Stack(8, Kit.Section(open.Count == 0 ? "Everything has a time" : "Unscheduled"));
        foreach (var task in open)
        {
            var minutes = Row.DurationMinutes(task);
            var texts = Kit.Stack(2, Kit.Text(task.StrOr("title"), "meta"), Kit.Text(minutes is { } m ? Kit.Dur(m) : "No estimate", "badge").Ink("TextSecondary"));
            var line = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            line.Children.Add(texts);
            var place = new Button { Content = Kit.Icon(Symbol.Clock, 15), Width = 32, Height = 32, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center };
            place.Classes.Add("quiet");
            ToolTip.SetTip(place, "Place at a time");
            place.Flyout = PlaceFlyout(task);
            Grid.SetColumn(place, 1); line.Children.Add(place);
            stack.Children.Add(Kit.Tray(line, 10));
        }
        if (open.Count > 0) stack.Children.Add(Kit.Text("Pick a time for each, or let Schedule my day do it", "meta").Ink("TextTertiary"));
        return stack;
    }

    FlyoutBase PlaceFlyout(JsonObject task)
    {
        var suggested = DayPlan.FirstSlot(task, RitualData.Tasks, RitualData.Events, RitualData.Today, RitualData.Hours, RitualData.Zone, RitualData.Instant)
            ?? RitualData.Hours?.Interval(RitualData.Today, RitualData.Zone)?.Start ?? PlannerClock.StartOfDay(RitualData.Today, RitualData.Zone).AddHours(9);
        var local = TimeZoneInfo.ConvertTime(suggested, RitualData.Zone);
        var picker = new TimePicker { SelectedTime = new TimeSpan(local.Hour, local.Minute, 0), MinuteIncrement = 5, ClockIdentifier = "24HourClock" };
        var flyout = new Flyout { Placement = PlacementMode.Left };
        flyout.Content = Kit.Stack(10, Kit.Text(task.StrOr("title"), "sectionHeader"), picker, Kit.Row(8, Kit.Btn("Cancel", () => flyout.Hide()),
            Kit.Btn("Place", () => { flyout.Hide(); if (picker.SelectedTime is { } t) Place(task, t); }, "primary")));
        return flyout;
    }

    void Place(JsonObject task, TimeSpan time)
    {
        if (Civil.WallTime(RitualData.Today, time.Hours, time.Minutes, RitualData.Zone) is not { } start) return;
        var fit = new DayPlanFit();
        fit.Placements.Add(new DayPlanPlacement(task.Id(), start, Row.DurationMinutes(task) ?? 0));
        var changes = DayPlan.FieldChanges(fit, [task], RitualData.Zone);
        Do(async () =>
        {
            if (changes.Count == 0) { _feedback = "That time can’t be used."; return; }
            if (await RitualData.RunAsync(changes.Select(c => RowEdit.Patch(c.Task, c.Fields)), "Place task")) _feedback = "Placed at " + RitualData.Clock12(start);
        });
    }

    // ---- Done ----

    Control DoneBody()
    {
        var tasks = Today;
        var finish = DayPlan.FinishesAround(tasks, RitualData.Zone) is { } f ? RitualData.Clock12(f) : null;
        var planned = tasks.Sum(t => Row.DurationMinutes(t) ?? 0);
        var stack = Kit.Stack(14,
            Kit.Icon(Symbol.CheckmarkCircle, 40, "Accent"),
            Kit.Text("Your day is planned", "emptyTitle"),
            Kit.Text(DayPlan.SummaryLine(tasks.Count, planned, finish), "note"));
        var untimed = tasks.Count(t => !DayPlan.IsTimed(t, RitualData.Zone));
        if (untimed > 0) stack.Children.Add(Kit.Text(untimed == 1 ? "1 task has no set time. Fit it in as the day goes." : $"{untimed} tasks have no set time. Fit them in as the day goes.", "meta").Ink("TextSecondary"));
        var totals = DayPlan.Totals(RitualData.Tasks, RitualData.Events, RitualData.Today, RitualData.Hours, RitualData.Zone);
        if (totals.OverNote is { } over) stack.Children.Add(Kit.Row(6, Kit.Icon(Symbol.Hourglass, 14, "Caution"), Kit.Text(over, "meta").Ink("Caution")));
        foreach (var c in stack.Children) c.HorizontalAlignment = HorizontalAlignment.Center;
        if (tasks.FirstOrDefault(t => !Row.Completed(t)) is { } firstTask)
            stack.Children.Add(Center(Kit.Btn("Start first focus session", () => { Close(); Taskfold.App.Features.DailyFeature.FocusOn(firstTask.Id()); }, "primary")));
        stack.Children.Add(Center(Kit.Btn("Close", Close)));
        return Kit.Card(stack, 28);
    }

    // ---- Steps ----

    Control Footer()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        if (_step != DayPlanStep.Done && DayPlan.Previous(_step, Eligible) is { } prev) grid.Children.Add(Kit.Btn("Back", () => Go(prev)));
        if (_step != DayPlanStep.Done)
        {
            var next = DayPlan.Next(_step, Eligible);
            var b = Kit.Btn(next == DayPlanStep.Done ? "Finish" : "Next", () => Go(next), "primary");
            Grid.SetColumn(b, 2); grid.Children.Add(b);
        }
        else
        {
            var undo = Kit.Btn("Undo", () => _ = RitualData.Actions.UndoAsync(), "quiet", Symbol.ArrowUndo, RitualData.Actions.CanUndo);
            grid.Children.Add(undo);
        }
        return grid;
    }

    void Go(DayPlanStep target)
    {
        _step = target; _feedback = null; _customFor = null;
        if (target == DayPlanStep.Done) MarkPlanned();
        Rebuild();
    }

    /// <summary>Remembers that today was planned, with the ids in time order. Not an undoable change.</summary>
    void MarkPlanned()
    {
        if (_plannedMarked) return;
        _plannedMarked = true;
        var tasks = Today;
        var ordered = tasks.Where(t => DayPlan.IsTimed(t, RitualData.Zone)).OrderBy(t => TaskPlanning.Start(t, RitualData.Zone)).Concat(tasks.Where(t => !DayPlan.IsTimed(t, RitualData.Zone))).Select(t => t.Id());
        try { Do(async () => { await RitualData.QuietAsync(DayPlan.MarkPlanned(ordered, RitualData.Rows("view_orders"), RitualData.Account, RitualData.TodayKey)); }); }
        catch (PlannerFailure) { }
    }

    // ---- Keys ----

    protected override void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Source is TextBox || e.KeyModifiers != KeyModifiers.None) return;
        if (InTriage)
        {
            if (Current is not { } task || _picking) return;
            switch (e.Key)
            {
                case Key.T: Advance("Today", t => Schedule(t, RitualData.Today)); break;
                case Key.M: Advance("Tomorrow", t => Schedule(t, RitualData.Today.AddDays(1))); break;
                case Key.D: _pickButton?.Flyout?.ShowAt(_pickButton); break;
                case Key.Space: Advance("Complete", async t => { await RitualData.Actions.ToggleAsync(t); return true; }); break;
                case Key.Right: Advance("Skip", _ => System.Threading.Tasks.Task.FromResult(true)); break;
                case Key.E when Guided && RitualData.CanEvening(task): Advance("This Evening", t => RitualData.ToEvening([t])); break;
                case Key.S when Guided && RitualData.CanSomeday(task): Advance("Someday", t => RitualData.ToSomeday([t])); break;
                default: return;
            }
            e.Handled = true;
            return;
        }
        if (_step == DayPlanStep.Estimate && _customFor is null)
        {
            if (e.Key is >= Key.D1 and <= Key.D5) { ApplyChip(e.Key - Key.D1); e.Handled = true; }
            else if (e.Key is >= Key.NumPad1 and <= Key.NumPad5) { ApplyChip(e.Key - Key.NumPad1); e.Handled = true; }
            else if (e.Key == Key.Up) { MoveHighlight(-1); e.Handled = true; }
            else if (e.Key == Key.Down) { MoveHighlight(1); e.Handled = true; }
        }
        if (e.Key == Key.Enter && _step != DayPlanStep.Done && _customFor is null) { Go(DayPlan.Next(_step, Eligible)); e.Handled = true; }
    }
}
