using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using FluentIcons.Common;
using Taskfold.App.Controls;
using Taskfold.App.Models;
using Taskfold.Core;

namespace Taskfold.App.Views.Rituals;

/// <summary>
/// Weekly Review. Six steps (Inbox, Slipped last week, Estimates, Next actions, Someday, Next week), each skippable; nothing is saved
/// until you act. Every step reuses an existing flow: Review Inbox, Reschedule Smartly, add a next action, the Someday review and the
/// capacity numbers.
/// </summary>
public sealed class WeeklyReviewView : RitualView
{
    enum Phase { Intro, Step, Done }

    Phase _phase = Phase.Intro;
    int _stepIndex;
    List<WeeklyReviewStep> _steps = new();
    WeeklyReviewProgress _progress = new();
    int _inboxAtStart;
    readonly HashSet<string> _keptIdeas = new(), _skippedProjects = new();
    (string Message, bool Undoable, Action<WeeklyReviewProgress> Revert)? _last;
    string? _confirmDelete, _nextActionFor, _failure;
    string _draft = "";
    bool _stamped;

    /// <param name="step">Opens at this step (0-based, over the steps that have work); null opens the intro.</param>
    public WeeklyReviewView(int? step = null)
    {
        if (step is { } s) { Begin(); _stepIndex = Math.Clamp(s, 0, _steps.Count - 1); _phase = Phase.Step; }
        Start();
    }

    // ---- Readings ----

    static int InboxCount => RitualData.Tasks.Count(InboxReviewRequest.Eligible);
    static List<JsonObject> Slipped => WeeklyReview.Slipped(RitualData.Tasks.ToList(), RitualData.TodayKey, RitualData.EveningIds, RitualData.Zone, RitualData.Editable);
    List<JsonObject> ProjectsWithout => WeeklyReview.ProjectsWithoutNextAction(RitualData.Rows("projects").ToList(), RitualData.Tasks.ToList(),
        Planning.ListedSomeday(RitualData.Rows("view_orders"), RitualData.Account), RitualData.Account, RitualData.Zone).Where(p => !_skippedProjects.Contains(p.Id())).ToList();
    List<JsonObject> StaleIdeas
    {
        get
        {
            var state = RitualData.Planning_;
            var someday = Planning.SomedayTasks(RitualData.Tasks, state, RitualData.Zone);
            var stale = Planning.StaleIds(someday, RitualData.Instant, RitualData.Zone).ToHashSet();
            return someday.Where(t => stale.Contains(t.Id()) && !_keptIdeas.Contains(t.Id())).ToList();
        }
    }
    static EstimateAccuracy? Accuracy => Daily.EstimateInsightCard.Reading(RitualData.Host, RitualData.Instant);
    static bool EstimatesReliable => Accuracy is not null;

    void Begin()
    {
        _inboxAtStart = InboxCount;
        _steps = WeeklyReview.Steps(_inboxAtStart, Slipped.Count, EstimatesReliable, ProjectsWithout.Count, StaleIdeas.Count);
        _progress = new(); _last = null; _keptIdeas.Clear(); _skippedProjects.Clear(); _stamped = false; _stepIndex = 0;
    }

    // ---- Build ----

    protected override Control Build()
    {
        Control header = Kit.Header("Weekly review", null, _phase == Phase.Intro ? null : Close, _phase == Phase.Done ? "Done" : "Close");
        Control body = _phase switch { Phase.Intro => Intro(), Phase.Step => StepPage(), _ => DoneScreen() };
        if (_phase != Phase.Done && _last is { } last && (!last.Undoable || RitualData.Actions.CanUndo))
        {
            var bar = Kit.Row(12, Kit.Text(last.Message, "note"), Kit.Btn("Undo", UndoLast, "quiet", Symbol.ArrowUndo));
            body = Kit.Stack(16, body, bar);
        }
        return Kit.Frame(header, body, Footer(), 640);
    }

    Control? Footer()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        if (_phase == Phase.Intro)
        {
            var cancel = Kit.Btn("Cancel", Close); var start = Kit.Btn("Start Review", () => { Begin(); _phase = Phase.Step; Rebuild(); }, "primary");
            Grid.SetColumn(cancel, 1); cancel.HorizontalAlignment = HorizontalAlignment.Right; cancel.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(start, 2);
            grid.Children.Add(cancel); grid.Children.Add(start);
            return grid;
        }
        if (_phase != Phase.Step) return null;
        var work = HasWork(_steps[_stepIndex]);
        var final = _stepIndex + 1 == _steps.Count;
        grid.Children.Add(Kit.Btn("Back", Back));
        var next = work ? Kit.Btn("Skip", () => Leave(true)) : Kit.Btn(final ? "Finish" : "Next", () => Leave(false), "primary");
        Grid.SetColumn(next, 2); grid.Children.Add(next);
        return grid;
    }

    bool HasWork(WeeklyReviewStep step) => step switch
    {
        WeeklyReviewStep.Inbox => InboxCount > 0,
        WeeklyReviewStep.Slipped => Slipped.Count > 0,
        WeeklyReviewStep.Projects => ProjectsWithout.Count > 0,
        WeeklyReviewStep.Someday => StaleIdeas.Count > 0,
        _ => false,
    };

    // ---- Intro ----

    Control Intro()
    {
        var week = WeeklyReviewReadings.Week(RitualData.Tasks.ToList(), RitualData.Events, RitualData.Hours, RitualData.Instant, RitualData.Zone);
        var stack = Kit.Stack(18,
            Kit.Stack(4, Kit.Text("A quiet look at your week", "emptyTitle"), Kit.Secondary("About five minutes. Skip anything that doesn’t need you.")),
            WeekCard(week),
            Kit.Text(WeeklyReview.StatusText(WeeklyReview.LastReviewed(RitualData.Rows("view_orders").ToList(), RitualData.Account), RitualData.Instant, RitualData.Zone), "meta").Ink("TextSecondary"));
        var rows = Kit.Stack(2);
        foreach (var step in new[] { WeeklyReviewStep.Inbox, WeeklyReviewStep.Slipped, WeeklyReviewStep.Estimates, WeeklyReviewStep.Projects, WeeklyReviewStep.Someday, WeeklyReviewStep.NextWeek })
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("32,*,Auto"), MinHeight = 40 };
            var icon = Kit.Icon(StepIcon(step), 20, "TextSecondary"); icon.HorizontalAlignment = HorizontalAlignment.Left;
            var title = Kit.Text(step.Title()); title.VerticalAlignment = VerticalAlignment.Center;
            var detail = Kit.Text(IntroDetail(step), "note"); detail.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(icon); Grid.SetColumn(title, 1); grid.Children.Add(title); Grid.SetColumn(detail, 2); grid.Children.Add(detail);
            rows.Children.Add(grid);
        }
        stack.Children.Add(rows);
        stack.Children.Add(Reminder());
        return stack;
    }

    static Symbol StepIcon(WeeklyReviewStep step) => step switch
    {
        WeeklyReviewStep.Inbox => Symbol.MailInbox, WeeklyReviewStep.Slipped => Symbol.ArrowRedo, WeeklyReviewStep.Estimates => Symbol.Timer,
        WeeklyReviewStep.Projects => Symbol.Folder, WeeklyReviewStep.Someday => Symbol.WeatherMoon, _ => Symbol.Calendar,
    };

    string IntroDetail(WeeklyReviewStep step)
    {
        static string Count(int n, string one, string many) => n == 0 ? "Empty" : n == 1 ? $"1 {one}" : $"{n} {many}";
        switch (step)
        {
            case WeeklyReviewStep.Inbox: return Count(InboxCount, "task", "tasks");
            case WeeklyReviewStep.Slipped: return Count(Slipped.Count, "task", "tasks");
            case WeeklyReviewStep.Estimates: return EstimatesReliable ? "Ready" : "After a week of estimates";
            case WeeklyReviewStep.Projects: return Count(ProjectsWithout.Count, "project", "projects");
            case WeeklyReviewStep.Someday: return Count(StaleIdeas.Count, "idea", "ideas");
            default:
                var planned = WeeklyReviewReadings.Load(RitualData.Tasks.ToList(), RitualData.Events, RitualData.Hours, RitualData.Instant, RitualData.Zone).TaskCount;
                return planned == 0 ? "Empty" : planned == 1 ? "1 task" : $"{planned} tasks";
        }
    }

    Control WeekCard(WeekSummary week)
    {
        var stack = Kit.Stack(12, Kit.Text(week.Caption, "chip").Ink("TextSecondary"));
        if (week.IsEmpty) { stack.Children.Add(Kit.Note(week.EmptyLine)); return Kit.Card(stack, 16); }
        var figure = Kit.Row(8, Kit.Text(week.Figure, "inspectorTitle"), Kit.Text(week.Rest, "note"));
        ((Control)figure.Children[1]).VerticalAlignment = VerticalAlignment.Bottom;
        stack.Children.Add(figure);
        var rings = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*") };
        foreach (var day in week.Days)
        {
            var segments = day.Ring.Segments.Select(s => new Controls.RingSegment(s.Minutes, ProjectPalette.Hue(RitualData.Project(s.ProjectId)?.Str("color"), s.ProjectId).Pair, s.Done)).ToList();
            var ring = new DayRing { Diameter = 44, Segments = segments, CapacityMinutes = Math.Max(day.Ring.FreeMinutes, day.Ring.PlannedMinutes), HorizontalAlignment = HorizontalAlignment.Center };
            var letter = Kit.Text(day.Letter, "chip").Ink(day.IsToday ? "Accent" : "TextSecondary"); letter.HorizontalAlignment = HorizontalAlignment.Center;
            if (day.IsToday) letter.FontWeight = Avalonia.Media.FontWeight.Bold;
            { var cell = Kit.Stack(4, ring, letter); Grid.SetColumn(cell, rings.Children.Count); rings.Children.Add(cell); }
        }
        stack.Children.Add(rings);
        if (week.Sentence is { } sentence) stack.Children.Add(Kit.Text(sentence, "note"));
        return Kit.Card(stack, 16);
    }

    Control Reminder()
    {
        var settings = RitualData.Host.Settings;
        var on = settings.Bool("weeklyReviewReminder");
        var toggle = new ToggleSwitch { IsChecked = on, Content = "Remind me weekly", OnContent = "Remind me weekly", OffContent = "Remind me weekly" };
        toggle.IsCheckedChanged += (_, _) => { settings.Set("weeklyReviewReminder", toggle.IsChecked == true); Rebuild(); };
        var stack = Kit.Stack(8, toggle);
        if (on)
        {
            var days = new[] { "Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday" };
            var weekday = new ComboBox { ItemsSource = days, SelectedIndex = Math.Clamp(settings.Int("weeklyReviewReminderWeekday", WeeklyReview.DefaultReminderWeekday) - 1, 0, 6), MinWidth = 160 };
            weekday.SelectionChanged += (_, _) => { if (weekday.SelectedIndex >= 0) settings.Set("weeklyReviewReminderWeekday", weekday.SelectedIndex + 1); };
            var minutes = settings.Int("weeklyReviewReminderMinutes", WeeklyReview.DefaultReminderMinutes);
            var time = new TimePicker { SelectedTime = TimeSpan.FromMinutes(minutes), MinuteIncrement = 5, ClockIdentifier = "24HourClock" };
            time.SelectedTimeChanged += (_, e) => { if (e.NewTime is { } t) settings.Set("weeklyReviewReminderMinutes", (int)t.TotalMinutes); };
            stack.Children.Add(Kit.Row(12, weekday, time));
        }
        var host = Kit.Stack(0, new Border { Height = 1 }.Fill("Separator"), Kit.Gap(10), stack);
        return host;
    }

    // ---- Flow ----

    void Leave(bool skipping)
    {
        var step = _steps[_stepIndex];
        if (skipping) _progress.Skipped++;
        if (step == WeeklyReviewStep.Inbox) _progress.InboxCleared = Math.Max(0, _inboxAtStart - InboxCount);
        _last = null;
        if (_stepIndex + 1 < _steps.Count) _stepIndex++; else _phase = Phase.Done;
        Rebuild();
    }

    void Back() { _last = null; if (_stepIndex > 0) _stepIndex--; else _phase = Phase.Intro; Rebuild(); }

    Control StepPage()
    {
        var step = _steps[_stepIndex];
        var head = Kit.Stack(6, Kit.Text($"Step {_stepIndex + 1} of {_steps.Count}", "chip").Ink("TextSecondary"), Kit.Text(step.Title(), "emptyTitle"),
            Kit.Capsule((double)(_stepIndex + 1) / _steps.Count, false, 4));
        var content = step switch
        {
            WeeklyReviewStep.Inbox => InboxStep(),
            WeeklyReviewStep.Slipped => SlippedStep(),
            WeeklyReviewStep.Estimates => EstimatesStep(),
            WeeklyReviewStep.Projects => ProjectsStep(),
            WeeklyReviewStep.Someday => SomedayStep(),
            _ => NextWeekStep(),
        };
        if (_failure is not null) content = Kit.Stack(8, content, Kit.Text(_failure, "meta").Ink("Danger"));
        return Kit.Stack(18, head, content);
    }

    /// <summary>3. Estimates: the insight card that Insights shows.</summary>
    static Control EstimatesStep()
    {
        if (Daily.EstimateInsightCard.Build(Accuracy) is { } card)
            return Kit.Stack(12, card, Kit.Secondary("Keep this in mind when you give next week’s tasks an estimate."));
        return Kit.Secondary("There aren’t enough finished tasks with Focus time yet. This appears once you have a few.");
    }

    static Control Clear(string text) => Kit.Row(8, Kit.Icon(Symbol.CheckmarkCircle, 18, "Success"), Kit.Text(text));

    Control InboxStep()
    {
        var count = InboxCount;
        if (count == 0) return Clear("Inbox zero. Nothing waiting to be sorted.");
        return Kit.Stack(10, Kit.Secondary(count == 1 ? "1 task is waiting in your Inbox. Keep it, move it to a project or finish it." : $"{count} tasks are waiting in your Inbox. Keep, move or finish each one."),
            Kit.Btn("Review Inbox", () => ShowOver(new InboxReviewView(InboxReviewBatch.All)), "primary", Symbol.MailInbox));
    }

    Control SlippedStep()
    {
        var rows = Slipped;
        if (rows.Count == 0) return Clear("Nothing slipped. Last week’s tasks are all handled.");
        var stack = Kit.Stack(10,
            Kit.Secondary(rows.Count == 1 ? "1 task was planned last week and is still open." : $"{rows.Count} tasks were planned last week and are still open."),
            Kit.Btn($"Reschedule all ({rows.Count})", () => ShowOver(new SmartRescheduleView(rows.Select(r => r.Id()).ToHashSet())
            {
                Applied = n => { _progress.Rescheduled += n; _last = (n == 1 ? "Rescheduled 1 task" : $"Rescheduled {n} tasks", true, p => p.Rescheduled = Math.Max(0, p.Rescheduled - n)); },
            }), "primary", Symbol.CalendarClock),
            Kit.Text("You review the plan before anything moves, and can undo it.", "meta").Ink("TextSecondary"));
        foreach (var task in rows.Take(20)) stack.Children.Add(SlippedRow(task));
        if (rows.Count > 20) stack.Children.Add(Kit.Text($"and {rows.Count - 20} more, included in Reschedule all", "meta").Ink("TextSecondary"));
        return stack;
    }

    Control SlippedRow(JsonObject task)
    {
        var day = TaskPlanner.PlannedDay(task, RitualData.Zone);
        var texts = Kit.Stack(2, Kit.Text(task.StrOr("title").Length == 0 ? "Untitled" : task.StrOr("title")).Medium(),
            Kit.Text("Planned " + RitualData.ShortDay(day) + (Planning.IsRepeating(task) ? " · Repeats" : ""), "meta").Ink("TextSecondary"));
        var buttons = Kit.Row(8);
        if (!Planning.IsRepeating(task)) buttons.Children.Add(Kit.Btn("Someday", () => MoveToSomeday(task), "quiet", Symbol.WeatherMoon));
        if (_confirmDelete == task.Id())
        {
            buttons.Children.Add(Kit.Text("Delete this task?", "note").Mid());
            buttons.Children.Add(Kit.Btn("Delete", () => Delete(task), "primary"));
            buttons.Children.Add(Kit.Btn("Cancel", () => { _confirmDelete = null; Rebuild(); }));
        }
        else buttons.Children.Add(Kit.Btn("Delete", () => { _confirmDelete = task.Id(); Rebuild(); }, "quiet", Symbol.Delete));
        return Kit.Tray(Kit.Stack(10, texts, buttons), 12);
    }

    void MoveToSomeday(JsonObject task) => Do(async () =>
    {
        if (!await RitualData.ToSomeday([task])) { _failure = "That could not be saved."; return; }
        _failure = null; _progress.MovedToSomeday++;
        _last = ($"Moved “{task.StrOr("title")}” to Someday", true, p => p.MovedToSomeday = Math.Max(0, p.MovedToSomeday - 1));
    });

    void Delete(JsonObject task) => Do(async () =>
    {
        _confirmDelete = null;
        if (!await RitualData.Actions.DeleteAsync([task])) { _failure = "That could not be saved."; return; }
        _failure = null; _progress.Deleted++;
        _last = ($"Deleted “{task.StrOr("title")}”", true, p => p.Deleted = Math.Max(0, p.Deleted - 1));
    });

    Control ProjectsStep()
    {
        var rows = ProjectsWithout;
        if (rows.Count == 0) return Clear("Every active project has a next action.");
        var stack = Kit.Stack(10, Kit.Secondary("These projects have no open task without a date, so nothing is ready to pick up. Add one small next action."));
        foreach (var project in rows)
        {
            var card = Kit.Stack(10, Kit.Row(8, Kit.Icon(Symbol.Folder, 16, "TextSecondary"), Kit.Text(project.StrOr("name")).Medium()));
            if (_nextActionFor == project.Id())
            {
                var box = new TextBox { Text = _draft, Watermark = "What is the next action for " + project.StrOr("name") + "?" };
                box.TextChanged += (_, _) => _draft = box.Text ?? "";
                box.KeyDown += (_, e) => { if (e.Key == Avalonia.Input.Key.Enter) { AddNext(project); e.Handled = true; } };
                card.Children.Add(box);
                card.Children.Add(Kit.Row(8, Kit.Btn("Add", () => AddNext(project), "primary"), Kit.Btn("Cancel", () => { _nextActionFor = null; Rebuild(); })));
                Avalonia.Threading.Dispatcher.UIThread.Post(() => box.Focus(), Avalonia.Threading.DispatcherPriority.Background);
            }
            else card.Children.Add(Kit.Row(8, Kit.Btn("Add next action", () => { _draft = ""; _nextActionFor = project.Id(); Rebuild(); }, "quiet", Symbol.Add),
                Kit.Btn("Not now", () => { _skippedProjects.Add(project.Id()); Rebuild(); })));
            stack.Children.Add(Kit.Tray(card, 12));
        }
        return stack;
    }

    void AddNext(JsonObject project) => Do(async () =>
    {
        if (string.IsNullOrWhiteSpace(_draft)) return;
        var made = await RitualData.Actions.AddAsync(_draft, new JsonObject { ["project_id"] = project.Id() });
        if (made is null) { _failure = "That could not be saved."; return; }
        _failure = null; _draft = ""; _nextActionFor = null; _progress.ProjectsFixed++; _skippedProjects.Add(project.Id());
    });

    Control SomedayStep()
    {
        var rows = StaleIdeas;
        if (rows.Count == 0) return Clear("Someday is light. Nothing has waited too long.");
        var stack = Kit.Stack(10, Kit.Secondary("These ideas have waited over a month. Schedule what is ready, delete what is not, or keep it for later."));
        foreach (var task in rows.Take(20))
        {
            var created = TaskPlanning.Instant(task.StrOr("created_at")) is { } at ? "Added " + RitualData.ShortDay(Civil.Key(Civil.Today(at, RitualData.Zone))) : "";
            var texts = Kit.Stack(2, Kit.Text(task.StrOr("title").Length == 0 ? "Untitled" : task.StrOr("title")).Medium(), created.Length > 0 ? Kit.Text(created, "meta").Ink("TextSecondary") : null);
            var buttons = Kit.Row(8, Kit.Btn("Keep", () => { _keptIdeas.Add(task.Id()); _progress.SomedayReviewed++; Rebuild(); }, "quiet", Symbol.WeatherMoon),
                Kit.MenuButton(Kit.Row(6, Kit.Icon(Symbol.Calendar, 16), Kit.Text("Schedule")), new (string, Action, bool)[]
                {
                    ("Tomorrow", () => ScheduleIdea(task, RitualData.Today.AddDays(1)), false),
                    ("Next Monday", () => ScheduleIdea(task, NextMonday()), false),
                }, ghost: false));
            if (_confirmDelete == task.Id())
            {
                buttons.Children.Add(Kit.Text("Delete this task?", "note").Mid());
                buttons.Children.Add(Kit.Btn("Delete", () => Delete(task), "primary"));
                buttons.Children.Add(Kit.Btn("Cancel", () => { _confirmDelete = null; Rebuild(); }));
            }
            else buttons.Children.Add(Kit.Btn("Delete", () => { _confirmDelete = task.Id(); Rebuild(); }, "quiet", Symbol.Delete));
            stack.Children.Add(Kit.Tray(Kit.Stack(10, texts, buttons), 12));
        }
        if (rows.Count > 20) stack.Children.Add(Kit.Text($"and {rows.Count - 20} more in Someday", "meta").Ink("TextSecondary"));
        return stack;
    }

    static DateOnly NextMonday() { var t = RitualData.Today; var d = ((int)DayOfWeek.Monday - (int)t.DayOfWeek + 7) % 7; return t.AddDays(d == 0 ? 7 : d); }

    void ScheduleIdea(JsonObject task, DateOnly day) => Do(async () =>
    {
        var edits = Planning.RemoveFromSomeday([task.Id()], RitualData.Tasks, RitualData.Rows("view_orders"), RitualData.Account, RitualData.TodayKey, RitualData.Zone).ToList();
        edits.Add(RitualData.PatchEdit(task, SmartReschedule.DayFields(task, Civil.Key(day), RitualData.Zone)));
        if (!await RitualData.RunAsync(edits, "Schedule Task")) { _failure = "That could not be saved."; return; }
        _failure = null; _progress.SomedayReviewed++;
        _last = ($"Scheduled “{task.StrOr("title")}”", true, p => p.SomedayReviewed = Math.Max(0, p.SomedayReviewed - 1));
    });

    Control NextWeekStep()
    {
        var load = WeeklyReviewReadings.Load(RitualData.Tasks.ToList(), RitualData.Events, RitualData.Hours, RitualData.Instant, RitualData.Zone);
        var stack = Kit.Stack(12, Kit.Text(load.Message(), "inspectorTitle"));
        foreach (var day in load.Days) stack.Children.Add(DayRow(day));
        if (load.UnestimatedCount > 0)
            stack.Children.Add(Kit.Text(load.UnestimatedCount == 1 ? "1 task has no estimate, so the real load may be higher." : $"{load.UnestimatedCount} tasks have no estimate, so the real load may be higher.", "meta").Ink("TextSecondary"));
        return stack;
    }

    Control DayRow(WeeklyDayLoad day)
    {
        var name = $"{DueDateDisplay.WeekdayName(day.Date)} {day.Date.Day}";
        var detail = day.State switch { WeeklyDayLoad.LoadState.Off => "Day off", WeeklyDayLoad.LoadState.Clear => "Clear", _ => day.Totals.CapacityLabel };
        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(Kit.Text(name).Medium());
        var d = Kit.Text(detail, "note"); Grid.SetColumn(d, 1); head.Children.Add(d);
        var stack = Kit.Stack(4, head, Kit.Capsule(day.State is WeeklyDayLoad.LoadState.Off or WeeklyDayLoad.LoadState.Clear ? 0 : day.Totals.Fraction, day.State is WeeklyDayLoad.LoadState.Over or WeeklyDayLoad.LoadState.Full));
        if (day.Totals.OverNote is { } over) stack.Children.Add(Kit.Text(over, "meta").Ink("Caution"));
        return stack;
    }

    // ---- Done ----

    Control DoneScreen()
    {
        var stack = Kit.Stack(14, Kit.Icon(Symbol.CheckmarkCircle, 44, "Accent"), Kit.Text(_progress.Headline, "displayTitle"));
        if (_progress.IsEmpty) stack.Children.Add(Kit.Secondary(_progress.Summary));
        else foreach (var line in _progress.Lines) stack.Children.Add(Kit.Text(line));
        if (_progress.Skipped > 0)
            stack.Children.Add(Kit.Text(_progress.Skipped == 1 ? "You skipped 1 step. It will be here next time." : $"You skipped {_progress.Skipped} steps. They will be here next time.", "meta").Ink("TextSecondary"));
        stack.Children.Add(Kit.Btn("Close", Close, "primary"));
        if (!_stamped)
        {
            _stamped = true;
            Do(async () => { await RitualData.Actions.SendAsync([WeeklyReview.MarkReviewed(RitualData.Instant, RitualData.Rows("view_orders").ToList(), RitualData.Account)]); });
        }
        return Kit.Card(stack, 26);
    }

    void UndoLast()
    {
        if (_last is not { } last) return;
        Do(async () =>
        {
            if (last.Undoable) await RitualData.Actions.UndoAsync();
            last.Revert(_progress); _last = null;
        });
    }
}

static class TextExtras
{
    public static TextBlock Medium(this TextBlock t) { t.FontWeight = Avalonia.Media.FontWeight.Medium; return t; }
    public static TextBlock Mid(this TextBlock t) { t.VerticalAlignment = VerticalAlignment.Center; return t; }
}
