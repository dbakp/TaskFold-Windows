using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>The compact focus timer: clock, progress, pause/resume, finish, add time, and the Pomodoro break states.</summary>
public sealed class FocusPanel : UserControl
{
    readonly FocusService _service = FocusService.Instance;

    public FocusPanel()
    {
        _service.EnsureAttached();
        AttachedToVisualTree += (_, _) => { _service.Changed += Rebuild; Rebuild(); };
        DetachedFromVisualTree += (_, _) => _service.Changed -= Rebuild;
    }

    void Rebuild()
    {
        var now = FocusService.Now;
        var session = _service.Active ?? _service.Session;
        var cycle = _service.Cycle;
        var rounds = _service.Settings.RoundsBeforeLongBreak;
        var stack = new StackPanel { Spacing = 10 };

        if (session is null && cycle is null)
        {
            stack.Children.Add(Ui.Text("Focus", "sectionHeader"));
            stack.Children.Add(Ui.Text("No session running. Start one from a task or from Focus in the Plan menu.", "secondary", wrap: true));
            Content = stack;
            return;
        }

        string label, status, clock; double progress; var buttons = new List<Control>();
        var taskId = cycle?.TaskId ?? session!.TaskId;
        var title = _service.TitleOf(taskId);

        if (cycle is { Phase: not PomodoroPhase.Work } brk)
        {
            var minutes = _service.Settings.Minutes(brk.Phase);
            if (brk.Stage == PomodoroStage.Ready)
            {
                label = "Break time"; clock = DailyText.Clock(minutes * 60); progress = 0;
                status = (brk.Phase == PomodoroPhase.LongBreak ? $"Round {rounds} of {rounds} done. " : $"Round {brk.Round} of {rounds} done. ") + $"Take a {minutes} minute break.";
                buttons.Add(Ui.Button("Start break", _service.StartBreak, "primary"));
                buttons.Add(Ui.Button("Skip", _service.SkipBreak, "quiet"));
            }
            else
            {
                var c = brk.Clock!;
                label = brk.Phase.Title(); clock = DailyText.Clock(c.Remaining(now)); progress = c.DurationSeconds == 0 ? 0 : (double)c.Elapsed(now) / (c.DurationSeconds * 1000.0);
                status = brk.Stage == PomodoroStage.Paused ? "Paused" : "Step away for a moment. Your task is waiting.";
                buttons.Add(Ui.Button(brk.Stage == PomodoroStage.Paused ? "Resume break" : "Pause break", brk.Stage == PomodoroStage.Paused ? _service.ResumeBreak : _service.PauseBreak, "primary"));
                buttons.Add(Ui.Button("Skip", _service.SkipBreak, "quiet"));
            }
            buttons.Add(Ui.Button("End", () => _ = _service.FinishAsync(), "quiet"));
        }
        else if (cycle is { Stage: PomodoroStage.Ready } wait)
        {
            label = "Back to work"; clock = DailyText.Clock(_service.Settings.WorkMinutes * 60); progress = 0;
            status = $"Round {wait.Round} of {rounds} is next. Start it when you are ready.";
            buttons.Add(Ui.Button("Back to work", () => _ = _service.BackToWorkAsync(), "primary"));
            buttons.Add(Ui.Button("End", () => _ = _service.FinishAsync(), "quiet"));
        }
        else
        {
            var s = session!;
            var done = s.Finished(now);
            var paused = s.Status == FocusStatus.Paused;
            clock = DailyText.Clock(s.Remaining(now));
            progress = s.DurationSeconds == 0 ? 0 : (double)s.Elapsed(now) / (s.DurationSeconds * 1000.0);
            label = done ? "Time well spent" : cycle is not null ? cycle.Label(rounds) + (paused ? " · Paused" : "") : paused ? "Paused" : "Focus";
            status = done ? "Your timer is finished. Complete the task when its work is done, or start another session." : "";
            if (done)
            {
                buttons.Add(Ui.Button("Complete task", CompleteTask, "primary"));
                buttons.Add(Ui.Button("Add 5 min", () => _ = _service.AddTimeAsync(5), "quiet"));
            }
            else
            {
                buttons.Add(Ui.Button(paused ? "Resume" : "Pause", () => _ = paused ? _service.ResumeAsync() : _service.PauseAsync(), "primary"));
                buttons.Add(Ui.Button("Add 5 min", () => _ = _service.AddTimeAsync(5), "quiet"));
            }
            buttons.Add(Ui.Button("Finish", () => _ = _service.FinishAsync(), "quiet"));
        }

        stack.Children.Add(Ui.Text(label, "meta"));
        stack.Children.Add(Ui.Text(title, size: 15, weight: FontWeight.SemiBold));
        var clockText = Ui.Text(clock, size: 40, weight: FontWeight.SemiBold);
        stack.Children.Add(clockText);
        stack.Children.Add(Bar(Math.Clamp(progress, 0, 1)));
        if (status.Length > 0) stack.Children.Add(Ui.Text(status, "secondary", wrap: true));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        row.Children.AddRange(buttons); foreach (var b in buttons) if (b is Button bb) bb.MinWidth = 72;
        stack.Children.Add(row);
        stack.Children.Add(Ui.Button("Start another session…", () => Features.DailyFeature.OpenSheet(taskId), "link").With(b => b.HorizontalAlignment = HorizontalAlignment.Left));
        if (_service.Mode == PomodoroMode.Pomodoro && _service.Tally.RoundsOn(Wire.Day(AppHost.Current.Today)) is var n and > 0)
            stack.Children.Add(Ui.Text(PomodoroTally.Spoken(n) + " today", "meta"));
        Content = stack;
    }

    static Control Bar(double fraction)
    {
        var track = new Grid { Height = 8 };
        track.Children.Add(new Border { CornerRadius = new CornerRadius(4) }.Res(Border.BackgroundProperty, "SurfaceSunken"));
        var fill = new Border { CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Left }.Res(Border.BackgroundProperty, "Crimson");
        track.Children.Add(fill);
        track.SizeChanged += (_, e) => fill.Width = e.NewSize.Width * fraction;
        return track;
    }

    async void CompleteTask()
    {
        var id = _service.Session?.TaskId ?? _service.Cycle?.TaskId;
        if (id is not null && AppHost.Current.Find("tasks", id) is { } task && !task.Bool("completed")) await TaskActions.Current.ToggleAsync(task);
        await _service.FinishAsync();
    }
}

/// <summary>A small always-on-top window holding the focus timer. Open while a session runs; closes itself when it ends.</summary>
public sealed class FocusWindow : Window
{
    static FocusWindow? _open;

    public static void Ensure()
    {
        if (_open is { } w) { w.Activate(); return; }
        _open = new FocusWindow();
        if (Shell.Window is { } owner && owner.IsVisible) _open.Show(owner); else _open.Show();
    }

    FocusWindow()
    {
        Title = "Focus"; Width = 320; SizeToContent = SizeToContent.Height; CanResize = false; Topmost = true; ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new Border { Padding = new Thickness(20, 18, 20, 20), Child = new FocusPanel() };
        FocusService.Instance.Changed += OnChanged;
        Closed += (_, _) => { FocusService.Instance.Changed -= OnChanged; _open = null; };
    }

    void OnChanged() { if (!FocusService.Instance.IsActive) Close(); }
}

/// <summary>The "Focus session" sheet: choose a task, a length (or Pomodoro) and start.</summary>
public sealed class FocusSheet : UserControl
{
    readonly FocusService _service = FocusService.Instance;
    readonly TextBox _search = new() { Watermark = "Search tasks", Name = "FocusTaskSearch" };
    readonly ListBox _tasks = new() { Height = 168, Name = "FocusTaskChoices" };
    readonly TextBlock _none = new() { Text = "No matching tasks. Try another task, project or section name.", TextWrapping = TextWrapping.Wrap, IsVisible = false };
    readonly StackPanel _replace = new() { Spacing = 8, IsVisible = false };
    string? _taskId;
    readonly NumericUpDown _minutes = new() { Minimum = 1, Maximum = 180, Increment = 5, Value = 25, FormatString = "0", Width = 120 };
    readonly RadioButton _single = new() { Content = "Focus", GroupName = "mode" };
    readonly RadioButton _pomodoro = new() { Content = "Pomodoro", GroupName = "mode" };
    readonly StackPanel _lengthHost = new() { Spacing = 8 };
    readonly Button _start = new();
    readonly CheckBox _auto = new() { Content = "Start the next interval automatically" };
    readonly NumericUpDown _work = Spin(1, 180, 5), _short = Spin(1, 60, 1), _long = Spin(1, 120, 5), _rounds = Spin(2, 8, 1);

    static NumericUpDown Spin(int min, int max, int step) => new() { Minimum = min, Maximum = max, Increment = step, FormatString = "0", Width = 120 };

    public FocusSheet(string? taskId = null)
    {
        var host = AppHost.Current;
        var open = host.Rows("tasks").Where(t => Row.MayComplete(t) && !Row.Completed(t)).ToList();
        var projects = host.Rows("projects").ToList(); var sections = host.Rows("sections").ToList();
        // The task the sheet starts on: the one asked for, else the first overdue or due one, else the first by title.
        var first = open.OrderBy(t => Row.Due(t) is { } d && d <= host.Today ? 0 : 1).ThenBy(t => t.StrOr("due_date"), StringComparer.Ordinal).FirstOrDefault();
        _taskId = open.Any(t => t.Id() == taskId) ? taskId : first?.Id();
        _tasks.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<FocusTaskChoice>((c, _) =>
        {
            var stack = new StackPanel { Spacing = 1, Margin = new Thickness(2, 3) };
            stack.Children.Add(new TextBlock { Text = c?.Title ?? "", TextTrimming = TextTrimming.CharacterEllipsis });
            if (!string.IsNullOrEmpty(c?.Context)) stack.Children.Add(Ui.Text(c!.Context, "meta").With(t => t.TextTrimming = TextTrimming.CharacterEllipsis));
            return stack;
        });
        void Fill()
        {
            var choices = FocusTaskCatalog.Choices(open, projects, sections, _search.Text);
            _tasks.ItemsSource = choices;
            _tasks.SelectedItem = choices.FirstOrDefault(c => c.Id == _taskId) ?? choices.FirstOrDefault();
            _none.IsVisible = choices.Count == 0;
        }
        _search.TextChanged += (_, _) => { HideReplace(); Fill(); };
        _search.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Down or Key.Up && _tasks.ItemCount > 0)
            {
                var at = Math.Clamp(Math.Max(_tasks.SelectedIndex, 0) + (e.Key == Key.Down ? 1 : -1), 0, _tasks.ItemCount - 1);
                _tasks.SelectedIndex = at; _tasks.ScrollIntoView(_tasks.SelectedItem!); e.Handled = true;
            }
            else if (e.Key == Key.Enter) { e.Handled = true; _ = TryStart(); }
        };
        Fill();
        AttachedToVisualTree += (_, _) => _search.Focus();

        var s = _service.Settings;
        _work.Value = s.WorkMinutes; _short.Value = s.ShortBreakMinutes; _long.Value = s.LongBreakMinutes; _rounds.Value = s.RoundsBeforeLongBreak; _auto.IsChecked = s.AutoStart;
        (_service.Mode == PomodoroMode.Pomodoro ? _pomodoro : _single).IsChecked = true;
        _minutes.Value = _service.SuggestedMinutes((_tasks.SelectedItem as FocusTaskChoice)?.Id);

        _single.IsCheckedChanged += (_, _) => Layout();
        _pomodoro.IsCheckedChanged += (_, _) => Layout();
        _tasks.SelectionChanged += (_, _) =>
        {
            if (_tasks.SelectedItem is FocusTaskChoice c) { _taskId = c.Id; HideReplace(); if (_single.IsChecked == true) _minutes.Value = _service.SuggestedMinutes(c.Id); }
        };
        _start.Classes.Add("primary"); _start.HorizontalAlignment = HorizontalAlignment.Stretch; _start.HorizontalContentAlignment = HorizontalAlignment.Center;
        _start.Click += async (_, _) => await TryStart();
        _replace.Children.Add(Ui.Text("Replace the current session?", size: 14, weight: FontWeight.SemiBold));
        _replace.Children.Add(Ui.Text("The current timer will be replaced. Your task stays unchanged.", "secondary", wrap: true));
        _replace.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children =
        {
            Ui.Button("Start new session", () => _ = Start(), "primary").With(b => b.Name = "ReplaceSession"),
            Ui.Button("Cancel", HideReplace, "quiet"),
        } });

        var root = new StackPanel { Spacing = 14, Margin = new Thickness(28, 24, 28, 24) };
        root.Children.Add(Ui.Text("Start a focus session", "inspectorTitle", wrap: true));
        root.Children.Add(Ui.Text("Your next session", "sectionHeader"));
        root.Children.Add(_search);
        root.Children.Add(_tasks);
        root.Children.Add(_none);
        root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16, Children = { _single, _pomodoro } });
        root.Children.Add(_lengthHost);
        root.Children.Add(_replace);
        root.Children.Add(_start);
        Content = root;
        Layout();
    }

    void Layout()
    {
        _lengthHost.Children.Clear();
        var pomodoro = _pomodoro.IsChecked == true;
        _start.Content = pomodoro ? "Start Pomodoro" : "Start focus";
        if (!pomodoro)
        {
            var chips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            foreach (var m in new[] { 15, 25, 45, 60, 90 }) chips.Children.Add(Ui.Button(DayPlan.Duration(m), () => _minutes.Value = m, "quiet"));
            _lengthHost.Children.Add(Ui.Text("Length in minutes", "sectionHeader"));
            _lengthHost.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { _minutes } });
            _lengthHost.Children.Add(chips);
            return;
        }
        _lengthHost.Children.Add(Ui.Text("Pomodoro settings", "sectionHeader"));
        foreach (var (name, spin) in new[] { ("Work", _work), ("Short break", _short), ("Long break", _long), ("Rounds before a long break", _rounds) })
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            row.Children.Add(Ui.Text(name, size: 13).With(t => t.VerticalAlignment = VerticalAlignment.Center));
            Grid.SetColumn(spin, 1); row.Children.Add(spin);
            _lengthHost.Children.Add(row);
        }
        _lengthHost.Children.Add(_auto);
        _lengthHost.Children.Add(Ui.Text("Saved on this device. Only the work timer syncs, as an ordinary Focus session; breaks stay here.", "meta", wrap: true));
    }

    void HideReplace() { _replace.IsVisible = false; _start.IsVisible = true; }

    /// <summary>Starts at once, or asks first when a timer is already running (the Mac's "Replace the current session?").</summary>
    async System.Threading.Tasks.Task TryStart()
    {
        if (_tasks.SelectedItem is not FocusTaskChoice) { Shell.Toast?.Invoke("Add an open task to start focusing."); return; }
        if (_service.Session is { Status: not FocusStatus.Stopped } running && !running.Finished(FocusService.Now) || _service.Cycle is not null)
        { _replace.IsVisible = true; _start.IsVisible = false; return; }
        await Start();
    }

    async System.Threading.Tasks.Task Start()
    {
        if (_tasks.SelectedItem is not FocusTaskChoice task) { Shell.Toast?.Invoke("Add an open task to start focusing."); return; }
        var pomodoro = _pomodoro.IsChecked == true;
        if (pomodoro)
        {
            _service.Configure(new PomodoroSettings((int)(_work.Value ?? 25), (int)(_short.Value ?? 5), (int)(_long.Value ?? 15), (int)(_rounds.Value ?? 4), _auto.IsChecked == true));
            _service.SetMode(PomodoroMode.Pomodoro);
        }
        else _service.SetMode(PomodoroMode.Single);
        var minutes = pomodoro ? _service.Settings.WorkMinutes : (int)(_minutes.Value ?? 25);
        if (await _service.StartAsync(task.Id, minutes, pomodoro)) { Shell.CloseDialog(this); FocusWindow.Ensure(); }
    }
}
