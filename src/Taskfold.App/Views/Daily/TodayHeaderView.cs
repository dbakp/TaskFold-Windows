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
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// What sits above the Today list: the day ring with its figures, the "Plan your day" / "Shut down" prompt, the Now/Next card
/// and, once the day is cleared, the quiet "A clear day." line.
/// </summary>
public sealed class TodayHeaderView : UserControl
{
    readonly AppHost _host = AppHost.Current;
    readonly StackPanel _root = new() { Spacing = 10, Margin = new Thickness(0, 2, 0, 8) };
    readonly Border _nowHost = new();
    TextBlock? _nowRemaining;
    string _nowSignature = "";
    DayRing? _ring;

    public TodayHeaderView()
    {
        FocusService.Instance.EnsureAttached();
        Celebration.Start();
        Content = _root;
        AttachedToVisualTree += (_, _) =>
        {
            _host.DataChanged += Build;
            FocusService.Instance.Changed += UpdateNow;
            Celebration.RingClosed += Pulse;
            Build();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _host.DataChanged -= Build;
            FocusService.Instance.Changed -= UpdateNow;
            Celebration.RingClosed -= Pulse;
        };
    }

    static Control Icon(Symbol symbol, double size = 14) => new SymbolIcon { Symbol = symbol, FontSize = size };

    void Build()
    {
        _root.Children.Clear();
        var now = DateTimeOffset.Now;
        var hours = DailyServices.Hours(_host);
        var ring = DailyServices.Ring(_host);
        var showRing = _host.Settings.Bool(AppSettings.ShowDayRing, true);

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 14 };
        if (showRing)
        {
            _ring = new DayRing { Diameter = 64, Segments = DailyServices.Segments(_host, ring), CapacityMinutes = ring.HasWorkingHours ? ring.FreeMinutes : 0, VerticalAlignment = VerticalAlignment.Center, Tag = "dayRing" };
            top.Children.Add(_ring);
        }
        var figures = Figures(ring, hours);
        Grid.SetColumn(figures, 1);
        top.Children.Add(figures);
        var side = Trailing(ring, hours, Prompt(now, hours, ring));
        Grid.SetColumn(side, 2);
        top.Children.Add(side);
        _root.Children.Add(top);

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
        var top = new TextBlock { FontSize = 15 };
        top.Inlines!.Add(new Avalonia.Controls.Documents.Run(hero.Figure.Lead) { FontWeight = FontWeight.SemiBold });
        top.Inlines.Add(new Avalonia.Controls.Documents.Run(hero.Figure.Rest));
        top.Res(TextBlock.ForegroundProperty, hero.Figure.LeadIsAlert ? "Crimson" : "TextPrimary");
        stack.Children.Add(top);
        if (hero.Meta.Length > 0) stack.Children.Add(Ui.Text(hero.Meta, "secondary", size: 12.5));
        if (ring.TaskCount > 0) stack.Children.Add(Ui.Text($"{ring.DoneCount} of {ring.TaskCount} {(ring.TaskCount == 1 ? "task" : "tasks")} done", "meta"));
        return stack;
    }

    Control Trailing(TodayRing ring, WorkingHours? hours, Control? prompt)
    {
        var stack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        if (hours is null)
        {
            var set = Ui.Button("Set hours", () => Shell.Run("app.settings"), "link");
            ToolTip.SetTip(set, "Sets your working hours so the ring can show free time");
            stack.Children.Add(set);
        }
        if (prompt is not null) stack.Children.Add(prompt);
        return stack;
    }

    // ---- Plan / Shut down prompts ----

    Control? Prompt(DateTimeOffset now, WorkingHours? hours, TodayRing ring)
    {
        var state = DayPlan.State(_host.Rows("view_orders"), _host.UserId, Wire.Day(_host.Today));
        var hasWork = ring.TaskCount > ring.DoneCount || _host.Rows("tasks").Any(t => !Row.Completed(t) && Row.MayComplete(t) && Row.Due(t) is { } d && d <= _host.Today);
        var prompt = DayPlan.Prompt(state, now, hours, hasWork, _host.Zone, DayPlan.CompletedCount(_host.Rows("tasks"), _host.Today, _host.Zone));
        if (prompt is null) return null;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        switch (prompt)
        {
            case DayPlanPrompt.Plan:
                row.Children.Add(Chip("Plan your day", Symbol.Sparkle, true, () => Shell.Run("plan.day")));
                break;
            case DayPlanPrompt.Shutdown:
                row.Children.Add(Chip("Shut down", Symbol.WeatherMoon, true, () => Shell.Run("plan.shutdown")));
                break;
            case DayPlanPrompt.Planned:
                row.Children.Add(Ui.Text("Day planned", "meta"));
                row.Children.Add(Ui.Button("Review plan", () => Shell.Run("plan.day"), "link"));
                break;
            case DayPlanPrompt.ShutDown:
                row.Children.Add(Chip("Shut down", Symbol.WeatherMoon, false, () => Shell.Run("plan.shutdown")));
                row.Children.Add(Ui.Text(DayPlan.ClosingLine(Wire.Day(_host.Today)), "meta"));
                break;
        }
        return row;
    }

    static Control Chip(string text, Symbol symbol, bool prominent, Action click)
    {
        var b = new Button { Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Icon(symbol), new TextBlock { Text = text, FontWeight = FontWeight.Medium } } } };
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
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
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
            if (n.Time is { } time) text.Children.Add(Ui.Text((n.InProgress ? "Started " : "At ") + time[..Math.Min(5, time.Length)], "secondary", size: 12));
            var id = n.TaskId;
            actions.Children.Add(Ui.Button("Start focus", () => DailyFeature.FocusOn(id), "quiet", Icon(Symbol.Timer)));
        }
        var icon = Icon(symbol, 18); icon.VerticalAlignment = VerticalAlignment.Center;
        icon.Res(Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty, "TextSecondary");
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1); grid.Children.Add(text);
        Grid.SetColumn(actions, 2); grid.Children.Add(actions);
        _nowHost.Child = Ui.Card(grid, 12);
    }

    // ---- A clear day ----

    Control? Clear(TodayRing ring)
    {
        var model = Shell.Model;
        if (model is null || model.Rows.OfType<TaskLine>().Any()) return null;
        if (CraftMoments.DayDone(new CraftRing(ring.PlannedMinutes, ring.DoneMinutes, ring.TaskCount, ring.DoneCount)) is { } done)
        {
            var line = new TextBlock { FontSize = 14, Margin = new Thickness(0, 6, 0, 0) }.Res(TextBlock.ForegroundProperty, "TextSecondary");
            line.Inlines!.Add(new Avalonia.Controls.Documents.Run(done.Lead) { FontWeight = FontWeight.SemiBold });
            line.Inlines.Add(new Avalonia.Controls.Documents.Run(done.Rest));
            return line;
        }
        var inbox = _host.Rows("tasks").Count(t => Row.MayComplete(t) && !Row.Completed(t) && t.StrOr("project_id").Length == 0 && t.IsNull("due_date"));
        var someday = _host.Rows("view_orders").FirstOrDefault(r => r.Id() == Planning.SomedayKey) is { } row ? Planning.Ids(row, _host.UserId).Count : 0;
        var words = CraftMoments.EmptyToday(inbox, someday);
        var stack = new StackPanel { Spacing = 6, Margin = new Thickness(0, 12, 0, 0) };
        stack.Children.Add(Ui.Text(words.Title, "emptyTitle"));
        stack.Children.Add(Ui.Text(words.Line, "secondary"));
        var links = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        if (words.OffersInbox) links.Children.Add(Ui.Button("Open Inbox", () => Shell.Run("go.inbox"), "link"));
        if (words.OffersSomeday) links.Children.Add(Ui.Button("Pick from Someday", () => Shell.Go(new ShellSection(SectionKind.Someday)), "link"));
        if (links.Children.Count > 0) stack.Children.Add(links);
        return stack;
    }

    // ---- The ring closes ----

    void Pulse()
    {
        if (_ring is not { } ring) return;
        ring.RenderTransformOrigin = RelativePoint.Center;
        ring.Transitions = [new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(CraftMoments.RingClosePlan(false).CloseDuration * 1000 / 2) }];
        ring.RenderTransform = TransformOperations.Parse("scale(1.18)");
        DispatcherTimer.RunOnce(() => ring.RenderTransform = TransformOperations.Parse("scale(1)"), TimeSpan.FromMilliseconds(320));
    }
}
