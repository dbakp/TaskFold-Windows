using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Taskfold.App.Controls;
using Taskfold.App.Features;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views.Drag;
using Taskfold.App.Views.Rituals;
using Taskfold.Core;
using System.Text.Json.Nodes;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// What sits above the Today list: the day ring with its figures, the "Plan your day" / "Shut down" prompt, the Now/Next card
/// and, once the day is cleared, the quiet "A clear day." line.
/// </summary>
public sealed class TodayHeaderView : UserControl
{
    readonly AppHost _host = AppHost.Current;
    readonly StackPanel _root = new() { Spacing = 8, Margin = new Thickness(0, 2, 0, 4) };
    readonly Border _nowHost = new();
    TextBlock? _nowRemaining;
    string _nowSignature = "";
    DayRing? _ring;
    // Static: the header is rebuilt with the list, and the ring has to remember what it last showed to ease from it (stale after a few seconds).
    static Dictionary<string, bool>? _ringState;
    static DateTime _ringStateAt;
    Grid? _top;
    bool _previewing;
    string _promptKey = "";
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(60) };

    /// <summary>The header on screen (one at a time); the plan tray and its commands act on it.</summary>
    public static TodayHeaderView? Current { get; private set; }
    /// <summary>Whether the plan tray ("Plan into the ring") is open.</summary>
    public static bool TrayShown { get; private set; }

    /// <summary>Opens or closes the plan tray (null: toggles). The Today header redraws itself.</summary>
    public static void SetTray(bool? shown = null)
    {
        TrayShown = shown ?? !TrayShown;
        Current?.Build();
    }

    public TodayHeaderView()
    {
        FocusService.Instance.EnsureAttached();
        Celebration.Start();
        Content = _root;
        AttachedToVisualTree += (_, _) =>
        {
            Current = this;
            _host.DataChanged += Build;
            CalendarServices.Changed += Build;
            FocusService.Instance.Changed += UpdateNow;
            Celebration.RingClosed += Pulse;
            _clock.Tick += OnClock; _clock.Start();
            Build();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (Current == this) Current = null;
            _host.DataChanged -= Build;
            CalendarServices.Changed -= Build;
            FocusService.Instance.Changed -= UpdateNow;
            Celebration.RingClosed -= Pulse;
            _clock.Tick -= OnClock; _clock.Stop();
        };
    }

    // The prompt depends on the clock (working-hours boundary), not only on data: re-read it every minute, like the card.
    void OnClock(object? sender, EventArgs e)
    {
        if (!_previewing && PromptKey() != _promptKey) Build();
    }

    static Control Icon(Symbol symbol, double size = 14) => new SymbolIcon { Symbol = symbol, FontSize = size };

    void Build()
    {
        _root.Children.Clear();
        var now = RitualData.Instant;
        var hours = DailyServices.Hours(_host);
        var ring = DailyServices.Ring(_host);
        var showRing = _host.Settings.Bool(AppSettings.ShowDayRing, true);

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 14, Background = Brushes.Transparent };   // transparent, so the whole header takes the right-click
        if (showRing)
        {
            _ring = new DayRing { Diameter = 64, Segments = DailyServices.Segments(_host, ring), CapacityMinutes = ring.HasWorkingHours ? ring.FreeMinutes : 0, VerticalAlignment = VerticalAlignment.Center, Tag = "dayRing" };
            top.Children.Add(_ring);
            Settle(_ring);
        }
        else _ring = null;
        var figures = new Border { Child = Figures(ring, hours), Tag = "figures" };
        Grid.SetColumn(figures, 1);
        top.Children.Add(figures);
        var side = Trailing(ring, hours, Prompt(now, hours, ring));
        Grid.SetColumn(side, 2);
        top.Children.Add(side);
        _top = top;
        // With no working hours the capsule beside the ring says "Set hours" (the Mac's setWorkingHours button); the ring's own menu offers the same.
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = hours is null ? "Set working hours…" : "Change working hours…", Command = new Relay(OpenWorkingHours) });
        top.ContextMenu = menu;
        _previewing = false;
        _root.Children.Add(top);
        if (Overbooked(ring) is { } fix) _root.Children.Add(fix);
        if (MomentumChips() is { } momentum) _root.Children.Add(momentum);
        if (TrayShown) _root.Children.Add(Tray());
        _root.Children.Add(new BriefingCardView());

        _nowSignature = "";
        _root.Children.Add(_nowHost);
        UpdateNow();

        if (Clear(ring) is { } clear) _root.Children.Add(clear);
        if (Celebration.ConsumePulse()) Dispatcher.UIThread.Post(Pulse, DispatcherPriority.Background);
    }

    // ---- The ring's figures: the Mac's hero line ----

    Control Figures(TodayRing ring, WorkingHours? hours)
    {
        var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        if (ring.PlannedMinutes <= 0)
        {
            var line = new TextBlock { TextWrapping = TextWrapping.Wrap }.Res(TextBlock.ForegroundProperty, "TextSecondary");
            line.FontSize = 13;
            line.Inlines!.Add(new Avalonia.Controls.Documents.Run("Add estimates like "));
            line.Inlines.Add(new Avalonia.Controls.Documents.Run("30m") { FontWeight = FontWeight.SemiBold });
            line.Inlines.Add(new Avalonia.Controls.Documents.Run(" to see your day fill up."));
            stack.Children.Add(line);
            if (ring.TaskCount > 0) stack.Children.Add(Ui.Text(DailyText.Summary(ring), "meta"));
            return stack;
        }
        var hero = DayPlan.HeroFigure(ring);
        var top = new TextBlock { FontSize = 20 };
        top.Inlines!.Add(new Avalonia.Controls.Documents.Run(hero.Figure.Lead) { FontWeight = FontWeight.SemiBold });
        top.Inlines.Add(new Avalonia.Controls.Documents.Run(hero.Figure.Rest));
        top.Res(TextBlock.ForegroundProperty, hero.Figure.LeadIsAlert ? "Crimson" : "TextPrimary");
        stack.Children.Add(top);
        // One line under the figure: what is free and how far along the day is.
        var done = ring.TaskCount > 0 ? $"{ring.DoneCount} of {ring.TaskCount} {(ring.TaskCount == 1 ? "task" : "tasks")} done" : "";
        var meta = hero.Meta.Length > 0 && done.Length > 0 ? hero.Meta + " · " + done : hero.Meta.Length > 0 ? hero.Meta : done;
        if (meta.Length > 0) stack.Children.Add(Ui.Text(meta, "secondary", size: 12, wrap: true));
        return stack;
    }

    /// <summary>Working hours live in Settings ▸ Planning.</summary>
    internal static Action OpenWorkingHoursAction { get; set; } = () => Taskfold.App.Views.Settings.SettingsWindow.Open(Taskfold.App.Views.Settings.SettingsTab.Planning);
    static void OpenWorkingHours() => OpenWorkingHoursAction();

    Control Trailing(TodayRing ring, WorkingHours? hours, Control? prompt)
    {
        var stack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        if (prompt is not null) stack.Children.Add(prompt);
        // Without working hours the ring has nothing to fill, so the capsule asks for them first (the Mac swaps "Plan" for "Set hours").
        var needsHours = !TrayShown && !ring.HasWorkingHours;
        var planning = needsHours
            ? Ui.Button("Set hours", OpenWorkingHours, "quiet", Icon(Symbol.Clock))
            : Ui.Button(TrayShown ? "Done planning" : "Plan into the ring", () => Shell.Run(TrayShown ? "plan.ring.done" : "plan.ring"), "quiet", Icon(Symbol.CalendarAdd));
        ToolTip.SetTip(planning, needsHours ? "Sets your working hours so the ring can show free time"
            : "The ring is your day: planned work against your free hours. This lists what you could plan for today; click one, or drag it onto the ring (Ctrl+Shift+P).");
        planning.Tag = needsHours ? "setHours" : "planRing";
        stack.Children.Add(planning);
        return stack;
    }

    // ---- Fix it… ----

    /// <summary>The tasks "Fix it…" would move to tomorrow (empty when the day is within its hours).</summary>
    public List<JsonObject> FixTasks() => RingPlanning.Fix(_host.Rows("tasks").ToList(), DailyServices.Ring(_host), _host.Today, _host.Zone);

    Control? Overbooked(TodayRing ring)
    {
        if (!ring.IsOver) return null;
        var fix = FixTasks();
        if (DayPlan.OverflowSuggestion(fix) is not { } suggestion) return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Tag = "fixRow" };
        row.Children.Add(Ui.Text(suggestion, "secondary", size: 12));
        var button = Ui.Button("Move to tomorrow", () => _ = TaskDropActions.Current.FixOverbookedAsync(), "quiet");
        button.Tag = "fixIt";
        row.Children.Add(button);
        return row;
    }

    // ---- Dragging onto the ring ----

    /// <summary>Whether a point (in this header's coordinates) is over the ring and its figures, where a drop plans the task.</summary>
    public bool HitsRing(Point inHeader)
    {
        if (_top is null) return false;
        var origin = _top.TranslatePoint(new Point(0, 0), this);
        return origin is { } o && new Rect(o, _top.Bounds.Size).Contains(inHeader);
    }

    /// <summary>The day ring control on screen, or null when the ring is switched off.</summary>
    public DayRing? Ring => _ring;

    /// <summary>The ring's value: done minutes over planned minutes (0 when no ring is shown).</summary>
    public double RingProgress => _ring?.Progress ?? 0;

    /// <summary>The centre of the day ring in <paramref name="relativeTo"/>'s coordinates, or null when the ring is not on screen.</summary>
    public Point? RingCenterIn(Visual relativeTo)
    {
        if (_ring is not { IsVisible: true } ring || !ring.IsEffectivelyVisible || ring.Bounds.Width <= 0) return null;
        return ring.TranslatePoint(new Point(ring.Bounds.Width / 2, ring.Bounds.Height / 2), relativeTo);
    }

    /// <summary>
    /// A task completed (or reopened) since the ring was last drawn: the segment eases from its old look to its new one, once any mark flying in
    /// from the list has landed. The ring's value is already the new one (<see cref="DayRing.Progress"/>); only what is on screen eases.
    /// </summary>
    void Settle(DayRing ring)
    {
        var state = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in ring.Segments ?? []) if (s.TaskId is not null && !s.Ghost) state[s.TaskId] = s.Done;
        var before = DateTime.UtcNow - _ringStateAt < TimeSpan.FromSeconds(5) ? _ringState : null;
        if (Motion.Reduced || before is null || !state.Any(kv => before.TryGetValue(kv.Key, out var was) && was != kv.Value)) { _ringState = state; _ringStateAt = DateTime.UtcNow; return; }
        // The remembered look stays what was last SHOWN until the settle has run, so a second rebuild in between still eases from it.
        _ringStateAt = DateTime.UtcNow;
        ring.Previous = before;
        ring.Settle = 0;
        // After every handler of this data change has run, so a flight launched by the list is already counted.
        Dispatcher.UIThread.Post(() => Motion.WhenLanded(() =>
        {
            if (!ReferenceEquals(ring, _ring) || ring.Settle >= 1) return;
            ring.Transitions = [Motion.Double(DayRing.SettleProperty, Motion.Settle)];
            ring.Settle = 1;
            _ringState = state; _ringStateAt = DateTime.UtcNow;
        }), DispatcherPriority.Background);
    }

    /// <summary>Lifts the ring segment of the task whose row the pointer is over (null lets go).</summary>
    public void Lift(string? taskId) { if (_ring is { } ring) ring.LiftedId = taskId; }

    /// <summary>
    /// Previews the drop of these tasks: the ring takes the estimate as a ghost segment, grows a little and the figures show the day after.
    /// False when none of them can be planned (the ring stays as it is).
    /// </summary>
    public bool ShowDropPreview(IEnumerable<string> ids)
    {
        var plannable = RingPlanning.Plannable(ids, _host.Rows("tasks").ToList(), _host.Today, _host.Zone);
        if (RingPlanning.Preview(DailyServices.Ring(_host), plannable) is not { } preview) { ClearDropPreview(); return false; }
        if (_ring is { } ring)
        {
            ring.Segments = DailyServices.Segments(_host, preview.Ring, preview.GhostId);
            ring.CapacityMinutes = preview.Ring.HasWorkingHours ? preview.Ring.FreeMinutes : 0;
            ring.RenderTransformOrigin = RelativePoint.Center;
            ring.RenderTransform = TransformOperations.Parse("scale(1.08)");
            ToolTip.SetTip(ring, preview.Tooltip);
        }
        if (_top?.Children.OfType<Border>().FirstOrDefault(b => Equals(b.Tag, "figures")) is { } host)
        {
            var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var top = new TextBlock { FontSize = 20 };
            top.Inlines!.Add(new Avalonia.Controls.Documents.Run(preview.Hero.Figure.Lead) { FontWeight = FontWeight.SemiBold });
            top.Inlines.Add(new Avalonia.Controls.Documents.Run(preview.Hero.Figure.Rest));
            top.Res(TextBlock.ForegroundProperty, preview.Hero.Figure.LeadIsAlert ? "Crimson" : "TextPrimary");
            stack.Children.Add(top);
            stack.Children.Add(Ui.Text(preview.Tooltip, "secondary", size: 12));
            host.Child = stack;
        }
        _previewing = true;
        return true;
    }

    /// <summary>Whether a drop preview is showing.</summary>
    public bool IsPreviewing => _previewing;
    /// <summary>The preview's text (the line under the figure), for the self test.</summary>
    public string PreviewText => _top?.Children.OfType<Border>().FirstOrDefault(b => Equals(b.Tag, "figures"))?.Child is StackPanel s ? string.Join(" | ", s.Children.OfType<TextBlock>().Select(t => t.Text ?? string.Concat(t.Inlines!.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text)))) : "";

    /// <summary>Puts the ring and the figures back.</summary>
    public void ClearDropPreview()
    {
        if (!_previewing) return;
        _previewing = false;
        Build();
    }

    // ---- The plan tray ----

    Control Tray()
    {
        var candidates = DayPlan.PlanCandidates(_host.Rows("tasks").ToList(), _host.Today, _host.Zone, SomedayIds());
        var stack = new StackPanel { Spacing = 6, Tag = "planTray" };
        stack.Children.Add(Ui.Text("Plan into the ring", "meta"));
        if (candidates.IsEmpty)
        {
            stack.Children.Add(Ui.Text("Nothing waiting. New Inbox tasks, tomorrow's work and things that have waited a while show up here.", "secondary", size: 12, wrap: true));
            return Ui.Card(stack, 12);
        }
        stack.Children.Add(Ui.Text("Click a task to plan it for today, or drag it onto the ring.", "secondary", size: 12, wrap: true));
        void Section(string title, List<JsonObject> tasks)
        {
            if (tasks.Count == 0) return;
            stack.Children.Add(Ui.Text(title, "meta"));
            foreach (var task in tasks) stack.Children.Add(TrayRow(task));
        }
        Section("Inbox", candidates.Inbox);
        Section("Tomorrow", candidates.Tomorrow);
        Section("Waiting a while", candidates.Waiting);
        return Ui.Card(stack, 12);
    }

    ISet<string> SomedayIds()
        => _host.Rows("view_orders").FirstOrDefault(r => r.Id() == Planning.SomedayKey) is { } row ? Planning.Ids(row, _host.UserId).ToHashSet() : new HashSet<string>();

    Control TrayRow(JsonObject task)
    {
        var id = task.Id();
        var minutes = Row.DurationMinutes(task);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
        grid.Children.Add(Ui.Text(Row.Title(task), size: 13.5));
        if (minutes is > 0) { var m = Ui.Text(DayPlan.Duration(minutes.Value), "meta"); Grid.SetColumn(m, 1); grid.Children.Add(m); }
        var row = new Border { Padding = new Thickness(8, 5), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand), Child = grid, Tag = "trayRow:" + id };
        Point? pressed = null; bool dragging = false;
        row.PointerPressed += (_, e) => { if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) { pressed = e.GetPosition(this); dragging = false; e.Pointer.Capture(row); } };
        row.PointerMoved += (_, e) =>
        {
            if (pressed is not { } from) return;
            var at = e.GetPosition(this);
            if (!dragging && (at - from).X * (at - from).X + (at - from).Y * (at - from).Y < 25) return;
            dragging = true;
            if (HitsRing(at)) ShowDropPreview([id]); else ClearDropPreview();
        };
        row.PointerReleased += async (_, e) =>
        {
            if (pressed is null) return;
            var at = e.GetPosition(this);
            var drag = dragging; pressed = null; dragging = false;
            e.Pointer.Capture(null);
            if (drag) { var over = HitsRing(at); ClearDropPreview(); if (!over) return; }
            await TaskDropActions.Current.PlanIntoTodayAsync([id]);
        };
        return row;
    }

    // ---- Plan / Shut down prompts ----

    /// <summary>
    /// The prompt for the clock and whether the wrap-up card is showing. As on the Mac the header's "Shut down" capsule steps aside while
    /// the wrap-up card offers its own button, so only one is on screen; header and card read the same clock.
    /// </summary>
    (DayPlanPrompt? Prompt, bool WrapUpShowing) PromptState(DateTimeOffset now, WorkingHours? hours, TodayRing ring)
    {
        var state = DayPlan.State(_host.Rows("view_orders"), _host.UserId, Wire.Day(_host.Today));
        var hasWork = ring.TaskCount > ring.DoneCount || _host.Rows("tasks").Any(t => !Row.Completed(t) && Row.MayComplete(t) && Row.Due(t) is { } d && d <= _host.Today);
        var prompt = DayPlan.Prompt(state, now, hours, hasWork, _host.Zone, DayPlan.CompletedCount(_host.Rows("tasks"), _host.Today, _host.Zone));
        var card = BriefingCardView.Current(_host, now);
        var wrapUp = (prompt == DayPlanPrompt.Shutdown && card.WrapUp is not null) || (prompt == DayPlanPrompt.Plan && card.Morning is not null);
        return (prompt, wrapUp);
    }

    string PromptKey()
    {
        var (prompt, wrapUp) = PromptState(RitualData.Instant, DailyServices.Hours(_host), DailyServices.Ring(_host));
        return prompt + "|" + wrapUp;
    }

    Control? Prompt(DateTimeOffset now, WorkingHours? hours, TodayRing ring)
    {
        var (prompt, wrapUp) = PromptState(now, hours, ring);
        _promptKey = prompt + "|" + wrapUp;
        if (prompt is null || wrapUp) return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        switch (prompt)
        {
            case DayPlanPrompt.Plan:
                row.Children.Add(Chip("Plan your day", null, true, () => Shell.Run("plan.day")));
                break;
            case DayPlanPrompt.Shutdown:
                row.Children.Add(Chip("Shut down", Symbol.WeatherMoon, true, () => Shell.Run("plan.shutdown")));
                break;
            case DayPlanPrompt.Planned:
                row.Children.Add(Ui.Text("Day planned", "meta"));
                row.Children.Add(Ui.Button("Review plan", () => Shell.Run("plan.day"), "ghost"));
                break;
            case DayPlanPrompt.ShutDown:
                row.Children.Add(Chip("Shut down", Symbol.WeatherMoon, false, () => Shell.Run("plan.shutdown")));
                row.Children.Add(Ui.Text(DayPlan.ClosingLine(Wire.Day(_host.Today)), "meta"));
                break;
        }
        return row;
    }

    // ---- Habits and streak chips (the Mac's HabitsChip and StreakChip) ----

    /// <summary>"Habits 2/4" while a tracked habit is due today, and "7-day streak" once a daily goal has run two days. Null when there is nothing to show.</summary>
    Control? MomentumChips()
    {
        var chips = new WrapPanel { Orientation = Orientation.Horizontal, Tag = "momentumChips" };
        try
        {
            var tasks = _host.Rows("tasks").ToList();
            var ids = Habits.Pruned(Habits.Ids(_host.Rows(Habits.Table), _host.UserId), tasks, _host.UserId);
            if (Habits.Today(ids, tasks, Wire.Day(_host.Today), DailyServices.Calendar(_host)) is { } habits)
            {
                var chip = SummaryChip(habits.Label, Symbol.ArrowSync, "TextSecondary", "SurfaceSunken", () => Shell.Go(new ShellSection(SectionKind.Habits)), "Habits, " + habits.Done + " of " + habits.Total + " done today. Opens Habits.");
                chip.Tag = "habitsChip";
                chips.Children.Add(chip);
            }
            var goals = DailyServices.Goals(_host);
            var now = DateTimeOffset.Now;
            var summary = Taskfold.Core.Momentum.Summary(InsightsSource.Read(_host, goals, now).Momentum, goals, now);
            if (summary.ChipText is { } text)
            {
                var paused = summary.Vacation is not VacationStatus.Off;
                var chip = SummaryChip(text, paused ? Symbol.WeatherMoon : Symbol.Flash, "Crimson", "CrimsonTint", () => Shell.Run("view.insights"), text + ". Opens Insights.");
                chip.Tag = "streakChip";
                chips.Children.Add(chip);
            }
        }
        catch (Exception) { }
        return chips.Children.Count == 0 ? null : chips;
    }

    static Button SummaryChip(string text, Symbol symbol, string foreground, string background, Action click, string tip)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var icon = Icon(symbol, 13); icon.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, foreground);
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeight.Medium, MaxLines = 1 }.Res(TextBlock.ForegroundProperty, foreground));
        var b = new Button { Content = content, Padding = new Thickness(10, 3), Margin = new Thickness(0, 0, 8, 0), CornerRadius = new CornerRadius(12), MinHeight = 24, VerticalContentAlignment = VerticalAlignment.Center };
        b.Res(Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty, background);
        b.Click += (_, _) => click();
        ToolTip.SetTip(b, tip);
        Avalonia.Automation.AutomationProperties.SetName(b, tip);
        return b;
    }

    static Control Chip(string text, Symbol? symbol, bool prominent, Action click)
    {
        var b = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { new TextBlock { Text = text, FontWeight = FontWeight.Medium } } } };
        if (symbol is { } sym) ((StackPanel)b.Content!).Children.Insert(0, Icon(sym));
        b.Classes.Add(prominent ? "primary" : "quiet");
        b.Click += (_, _) => click();
        return b;
    }

    // ---- Now / Next ----

    NowNextItem Resolve(DateTimeOffset now)
    {
        var tasks = _host.Rows("tasks").ToList();
        if (FocusService.Instance.Active is { } s && tasks.FirstOrDefault(t => string.Equals(t.Id(), s.TaskId, StringComparison.OrdinalIgnoreCase)) is { } task && !s.Finished(now))
            return NowNextItem.OfFocus(new NowNextFocus(task.Id(), task.StrOr("title"), s.Remaining(now), s.Status == FocusStatus.Paused));
        return NowNext.Resolve(null, tasks, now, _host.Zone);
    }

    void UpdateNow()
    {
        var now = DateTimeOffset.Now;
        var item = Resolve(now);
        var focus = FocusService.Instance;
        var cycleBreak = focus.Cycle is { Phase: not PomodoroPhase.Work } c ? c : null;
        var signature = item.Kind + "|" + NowNext.TaskId(item) + "|" + (item.Focus?.Paused ?? false) + "|" + (item.Next?.InProgress ?? false) + "|" + (cycleBreak?.Stage.ToString() ?? "") + (focus.Active?.Finished(now) ?? false);
        if (signature == _nowSignature)
        {
            if (_nowRemaining is not null && item.Focus is { } f) _nowRemaining.Text = (f.Paused ? "Paused · " : "") + NowNext.RemainingText(f.Remaining) + " left";
            return;
        }
        _nowSignature = signature;
        _nowRemaining = null;
        if (item.Kind == NowNextItem.ItemKind.Clear && cycleBreak is null) { _nowHost.Child = null; _nowHost.IsVisible = false; return; }
        _nowHost.IsVisible = true;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12, VerticalAlignment = VerticalAlignment.Center };
        var text = new StackPanel { Spacing = 8, Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        Symbol symbol;
        if (cycleBreak is not null)
        {
            symbol = Symbol.DrinkCoffee;
            text.Children.Add(Ui.Text(cycleBreak.Stage == PomodoroStage.Ready ? "Break time" : cycleBreak.Phase.Title(), "meta"));
            text.Children.Add(Ui.Text(focus.TitleOf(cycleBreak.TaskId), size: 14, weight: FontWeight.Medium));
            actions.Children.Add(Ui.Button("Open", FocusWindow.Ensure, "quiet"));
        }
        else if (item.Kind == NowNextItem.ItemKind.Focus)
        {
            var f = item.Focus!;
            symbol = Symbol.Timer;
            text.Children.Add(Ui.Text("Focusing", "meta"));
            text.Children.Add(Ui.Text(f.Title, size: 14, weight: FontWeight.Medium));
            _nowRemaining = Ui.Text((f.Paused ? "Paused · " : "") + NowNext.RemainingText(f.Remaining) + " left", "secondary", size: 12);
            text.Children.Add(_nowRemaining);
            actions.Children.Add(Ui.Button(f.Paused ? "Resume" : "Pause", () => _ = f.Paused ? focus.ResumeAsync() : focus.PauseAsync(), "quiet"));
            actions.Children.Add(Ui.Button("Finish", () => _ = focus.FinishAsync(), "quiet"));
        }
        else
        {
            var n = item.Next!;
            symbol = n.InProgress ? Symbol.Play : Symbol.Clock;
            text.Children.Add(Ui.Text(n.InProgress ? "Now" : "Next", "meta"));
            text.Children.Add(Ui.Text(n.Title, size: 14, weight: FontWeight.Medium));
            if (n.Time is { } time) text.Children.Add(Ui.Text((n.InProgress ? "Started " : "At ") + (TimeFormat.Short(time) ?? time), "secondary", size: 12));
            var id = n.TaskId;
            actions.Children.Add(Ui.Button("Start focus", () => DailyFeature.FocusOn(id), "quiet", Icon(Symbol.Timer)));
        }
        var icon = Icon(symbol, 18); icon.VerticalAlignment = VerticalAlignment.Center;
        icon.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "TextSecondary");
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Grid.SetColumn(actions, 2); grid.Children.Add(actions);
        grid.MinHeight = 36;
        _nowHost.Child = grid;
        _nowHost.Padding = new Thickness(0, 4);
        _nowHost.BorderThickness = new Thickness(0, 1);
        _nowHost.Res(Border.BorderBrushProperty, "Separator");
    }

    // ---- A clear day ----

    /// <summary>
    /// The empty list below says what state Today is in ("All done for today", "Nothing planned") and offers the next step; the header
    /// only adds the two shortcuts that need data of its own: the Inbox and Someday, when they hold something.
    /// </summary>
    Control? Clear(TodayRing ring)
    {
        var model = Shell.Model;
        if (model is null || model.Rows.OfType<TaskLine>().Any()) return null;
        if (CraftMoments.DayDone(new CraftRing(ring.PlannedMinutes, ring.DoneMinutes, ring.TaskCount, ring.DoneCount)) is not null) return null;
        var inbox = _host.Rows("tasks").Count(t => Row.MayComplete(t) && !Row.Completed(t) && t.StrOr("project_id").Length == 0 && t.IsNull("due_date"));
        var someday = _host.Rows("view_orders").FirstOrDefault(r => r.Id() == Planning.SomedayKey) is { } row ? Planning.Ids(row, _host.UserId).Count : 0;
        var words = CraftMoments.EmptyToday(inbox, someday);
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Margin = new Thickness(0, 6, 0, 0) };
        if (words.OffersInbox) links.Children.Add(Ui.Button($"Open Inbox ({inbox})", () => Shell.Run("go.inbox"), "link"));
        if (words.OffersSomeday) links.Children.Add(Ui.Button("Pick from Someday", () => Shell.Go(new ShellSection(SectionKind.Someday)), "link"));
        return links.Children.Count > 0 ? links : null;
    }

    // ---- The ring closes ----

    void Pulse()
    {
        if (_ring is not { } ring || Motion.Reduced) return;
        // The pulse belongs to the moment the last mark lands in the ring.
        Motion.WhenLanded(() => PulseNow(ring));
    }

    void PulseNow(DayRing ring)
    {
        if (!ReferenceEquals(ring, _ring)) ring = _ring ?? ring;
        ring.RenderTransformOrigin = RelativePoint.Center;
        ring.Transitions = [new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(CraftMoments.RingClosePlan(false).CloseDuration * 1000 / 2) }];
        ring.RenderTransform = TransformOperations.Parse("scale(1.18)");
        DispatcherTimer.RunOnce(() => ring.RenderTransform = TransformOperations.Parse("scale(1)"), TimeSpan.FromMilliseconds(320));
    }
}
