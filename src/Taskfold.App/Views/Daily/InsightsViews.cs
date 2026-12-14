using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>The Momentum card: calm score out of 100, level, streaks and the last seven days.</summary>
public sealed class MomentumCard : UserControl
{
    public MomentumCard(AppHost host, InsightsReading reading, MomentumGoals goals, Action? setGoal = null)
    {
        var now = DateTimeOffset.Now;
        var summary = Momentum.Summary(reading.Momentum, goals, now);
        var stack = new StackPanel { Spacing = 12 };

        var head = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        head.Children.Add(Ui.Text("Momentum", "sectionHeader"));
        if (summary.Vacation is VacationStatus.On on)
        {
            var chip = Ui.Text(on.Until is { } until ? "On vacation until " + Short(until) : "On vacation", "meta"); Grid.SetColumn(chip, 1); head.Children.Add(chip);
        }
        stack.Children.Add(head);

        if (!summary.HasDailyGoal)
        {
            stack.Children.Add(Ui.Text("Set a daily goal to start a streak and see your Momentum build.", "secondary", wrap: true));
            if (setGoal is not null) { var b = Ui.Button("Set a daily goal", setGoal, "link"); b.HorizontalAlignment = HorizontalAlignment.Left; stack.Children.Add(b); }
            stack.Children.Add(Level(summary));
            Content = Ui.Card(stack, 16);
            return;
        }

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 18 };
        top.Children.Add(new ArcGauge((summary.Score ?? 0) / 100.0, summary.Score?.ToString() ?? "–", "of 100"));
        var side = Level(summary); Grid.SetColumn(side, 1); side.VerticalAlignment = VerticalAlignment.Center; top.Children.Add(side);
        stack.Children.Add(top);

        var tiles = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*"), ColumnSpacing = 8 };
        Tile(tiles, 0, "Daily streak", summary.DailyStreak.Length, "days");
        Tile(tiles, 1, "Longest", summary.LongestDailyStreak.Length, "days");
        Tile(tiles, 2, "Weekly streak", summary.WeeklyStreak.Length, summary.HasWeeklyGoal ? "weeks" : "no weekly goal");
        stack.Children.Add(tiles);

        stack.Children.Add(Ui.Text("Last 7 days", "meta"));
        var week = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*") };
        foreach (var (day, i) in summary.Week.Select((d, i) => (d, i))) { var cell = WeekDay(day); Grid.SetColumn(cell, i); week.Children.Add(cell); }
        stack.Children.Add(week);
        Content = Ui.Card(stack, 16);
    }

    internal static string ShortDay(string key) => Short(key);
    static string Short(string key) => Civil.Parse(key) is { } d ? d.ToString("d MMM", CultureInfo.InvariantCulture) : key;

    static StackPanel Level(MomentumSummary s)
    {
        var level = s.Level;
        var stack = new StackPanel { Spacing = 5 };
        stack.Children.Add(Ui.Text(level.Name, size: 17, weight: FontWeight.SemiBold));
        stack.Children.Add(new ProgressBar2(level.Progress));
        stack.Children.Add(Ui.Text(level.Next is { } n ? $"{level.Remaining ?? 0} to {n.Name}" : "Highest level reached", "meta"));
        stack.Children.Add(Ui.Text($"{s.TotalCompletions} completions", "meta"));
        return stack;
    }

    static void Tile(Grid grid, int col, string title, int value, string caption)
    {
        var s = new StackPanel { Spacing = 1, Margin = new Thickness(0, 2) };
        s.Children.Add(Ui.Text(title, "meta"));
        s.Children.Add(Ui.Text(value.ToString(CultureInfo.InvariantCulture), size: 22, weight: FontWeight.SemiBold));
        s.Children.Add(Ui.Text(caption, "meta", size: 12));
        Grid.SetColumn(s, col); grid.Children.Add(s);
    }

    static Control WeekDay(MomentumDay day)
    {
        var s = new StackPanel { Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center };
        var met = day.State == MomentumDayState.Met;
        var dot = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(met ? 0 : 1.5), HorizontalAlignment = HorizontalAlignment.Center };
        switch (day.State)
        {
            case MomentumDayState.Met: dot.Res(Border.BackgroundProperty, "Crimson"); break;
            case MomentumDayState.Pending: dot.Res(Border.BorderBrushProperty, "Crimson"); break;
            case MomentumDayState.Missed: dot.Res(Border.BackgroundProperty, "SurfaceSunken"); dot.BorderThickness = new Thickness(0); break;
            case MomentumDayState.Vacation: dot.Res(Border.BackgroundProperty, "CrimsonTint"); dot.BorderThickness = new Thickness(0); break;
            default: dot.Res(Border.BorderBrushProperty, "Separator"); break;
        }
        s.Children.Add(Ui.Text(day.Date.ToString("ddd", CultureInfo.InvariantCulture)[..1], "meta", size: 12).With(t => t.HorizontalAlignment = HorizontalAlignment.Center));
        s.Children.Add(dot);
        s.Children.Add(Ui.Text(day.Count.ToString(CultureInfo.InvariantCulture), "meta", size: 12).With(t => t.HorizontalAlignment = HorizontalAlignment.Center));
        var target = day.Target is { } tg ? $"{day.Count} of {tg}" : day.Count.ToString(CultureInfo.InvariantCulture);
        ToolTip.SetTip(s, day.State switch
        {
            MomentumDayState.Met => "Goal met, " + target, MomentumDayState.Missed => "Goal not met, " + target, MomentumDayState.Pending => "In progress, " + target,
            MomentumDayState.Rest => "Rest day", MomentumDayState.Vacation => "On vacation", MomentumDayState.Untracked => "No recorded history", _ => "No daily goal",
        });
        return s;
    }
}

/// <summary>Insights: progress against goals, Momentum, a chart of recorded completions and the goals editor.</summary>
public sealed class InsightsView : UserControl
{
    readonly AppHost _host = AppHost.Current;
    int _window = 7;
    InsightsScope _scope = InsightsScope.Mine;

    public InsightsView(int window = 7, InsightsScope scope = InsightsScope.Mine) { _window = window; _scope = scope; Build(); }

    void Build()
    {
        var goals = DailyServices.Goals(_host);
        var now = DateTimeOffset.Now;
        var reading = InsightsSource.Read(_host, goals, now);
        var root = new StackPanel { Spacing = 16, Margin = new Thickness(28, 24, 28, 28), MaxWidth = 640 };
        root.Children.Add(Ui.Text("Insights", "contentTitle"));

        if (!reading.HasHistory)
        {
            root.Children.Add(Ui.Text("No recorded history yet", "emptyTitle").With(t => t.Tag = "insightsNoHistory"));
            root.Children.Add(Ui.Text(_host.Mode == AccountMode.Local ? "Complete a task to start recording progress on this device." : "Sync your workspace to load its recorded activity.", "secondary", wrap: true));
            root.Children.Add(Goals(goals));
            Content = new ScrollViewer { Content = root };
            return;
        }

        if (reading.Reliable)
        {
            var cards = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
            var today = Progress("Today", reading.Today, goals.Target(Civil.Today(now, goals.Zone)), goals.DailyTarget > 0 && goals.Target(Civil.Today(now, goals.Zone)) is null ? "Rest day" : goals.DailyTarget == 0 ? "Daily goal off" : "Daily goal");
            var week = Progress("This week", reading.Week, goals.WeeklyTarget > 0 ? goals.WeeklyTarget : null, goals.WeeklyTarget == 0 ? "Weekly goal off" : "Weekly goal");
            Grid.SetColumn(week, 1); cards.Children.Add(today); cards.Children.Add(week);
            root.Children.Add(cards);
            // The goals editor is further down this same page: "Set a daily goal" takes the user to it (the Mac opens its editor).
            root.Children.Add(new MomentumCard(_host, reading, goals, () => _goalsEditor?.RevealDailyGoal()));
            if (VacationBanner(goals, now) is { } banner) root.Children.Add(banner);
        }

        if (EstimateInsightCard.Build(EstimateInsightCard.Reading(_host, now)) is { } estimates) root.Children.Add(estimates);

        if (_host.Snapshot.Pending.Count > 0 && _host.Mode == AccountMode.Cloud)
            root.Children.Add(Ui.Text("Saved task changes appear in Insights after sync. Your goal choice can be saved while offline.", "meta", wrap: true).With(t => t.Tag = "insightsPending"));

        if (!reading.Reliable)
        {
            root.Children.Add(Ui.Text("Activity needs a refresh", "emptyTitle").With(t => t.Tag = "insightsNeedsRefresh"));
            root.Children.Add(Ui.Text("Some history could not be read. It is preserved; refresh before relying on totals.", "secondary", wrap: true));
            if (_host.Mode == AccountMode.Cloud)
            {
                var refresh = Ui.Button("Refresh workspace", () => { _host.SyncNow(); _ = _host.RefreshActivityAsync(true); }, "quiet");
                refresh.HorizontalAlignment = HorizontalAlignment.Left; root.Children.Add(refresh);
            }
        }
        else
        {
            var shown = _scope == InsightsScope.Workspace && reading.Workspace is { } ws ? ws : reading;
            root.Children.Add(Ui.Text("Recorded completions", "sectionHeader"));
            var controls = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var scope = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var (label, value) in new[] { ("Mine", InsightsScope.Mine), ("Workspace", InsightsScope.Workspace) })
            {
                var button = Ui.Button(label, () => { _scope = value; Build(); }, _scope == value ? "primary" : "quiet"); button.Tag = "insightsScope" + label;
                scope.Children.Add(button);
            }
            controls.Children.Add(scope);
            var seg = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var n in new[] { 7, 28 })
                seg.Children.Add(Ui.Button(n + " days", () => { _window = n; Build(); }, _window == n ? "primary" : "quiet"));
            Grid.SetColumn(seg, 1); controls.Children.Add(seg);
            root.Children.Add(controls);
            root.Children.Add(Ui.Card(new BarChart(shown.Last(_window), goals.DailyTarget > 0 ? goals.DailyTarget : null) { Tag = "insightsChart" }, 16));
            root.Children.Add(Ui.Text($"{shown.Sum(_window)} recorded completions in the last {_window} days{(_scope == InsightsScope.Workspace ? ", including other people's work you can see" : "")}. Rest days are muted.", "meta").With(t => t.Tag = "insightsWindowCount"));
        }

        if (reading.Source?.HistoryIncomplete == true)
            root.Children.Add(Ui.Text("Partial history. Available completions are shown; missing history is not treated as zero.", "meta", wrap: true).With(t => t.Tag = "insightsHistoryPartial"));
        if (reading.RecordedFrom is { } since)
            root.Children.Add(Ui.Text($"Tracking since {since.ToOffset(goals.Zone.GetUtcOffset(since)).ToString("d MMM yyyy", CultureInfo.CurrentCulture)}. Earlier days can be incomplete; recorded backdated completions are included.", "meta", wrap: true).With(t => t.Tag = "insightsHistoryCoverage"));

        root.Children.Add(Goals(goals));
        root.Children.Add(Ui.Text("A completion counts once per task occurrence. Reopening removes its credit from the original day; changing its completion time moves that credit. Weekly goals include completions on rest days. Totals cover currently accessible recorded work.", "meta", wrap: true));
        if (_host.Mode == AccountMode.Local) root.Children.Add(Ui.Text("History and goals are saved on this device.", "meta"));
        Content = new ScrollViewer { Content = root };
    }

    static Control Progress(string title, int count, int? target, string detail)
    {
        var s = new StackPanel { Spacing = 6 };
        s.Children.Add(Ui.Text(title, "meta"));
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        line.Children.Add(Ui.Text(count.ToString(CultureInfo.InvariantCulture), size: 28, weight: FontWeight.SemiBold));
        if (target is { } t) line.Children.Add(Ui.Text("of " + t, "secondary", size: 14).With(x => x.VerticalAlignment = VerticalAlignment.Bottom));
        s.Children.Add(line);
        if (target is { } tt && tt > 0) s.Children.Add(new ProgressBar2(count / (double)tt));
        s.Children.Add(Ui.Text(detail, "meta"));
        return Ui.Card(s, 14);
    }

    GoalsEditor? _goalsEditor;
    Control Goals(MomentumGoals goals) => _goalsEditor = new GoalsEditor(_host, goals, Build);

    Control? VacationBanner(MomentumGoals goals, DateTimeOffset now)
    {
        if (goals.VacationStatusAt(now) is not VacationStatus.On on) return null;
        var text = new StackPanel { Spacing = 2 };
        text.Children.Add(Ui.Text(on.Until is { } until ? "On vacation until " + MomentumCard.ShortDay(until) : "On vacation", size: 13.5, weight: FontWeight.SemiBold).With(t => t.Tag = "vacationStatus"));
        text.Children.Add(Ui.Text("Streaks are paused and goal celebrations stay quiet.", "meta", wrap: true));
        var turnOff = Ui.Button("Turn off", async () =>
        {
            var next = goals.Copy(); next.EndVacation(now);
            if (await TaskActions.Current.SendAsync([MutationCapture.ProductivityGoals(_host.UserId, next.Validated().Document(), _host.Find("view_preferences", "insights"))])) Build();
        }, "quiet");
        turnOff.Tag = "turnOffVacation";
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        row.Children.Add(text); Grid.SetColumn(turnOff, 1); row.Children.Add(turnOff);
        turnOff.VerticalAlignment = VerticalAlignment.Center;
        return new Border { Tag = "vacationBanner", Child = Ui.Card(row, 14) };
    }
}

/// <summary>Project pulse: where one project stands, how it moved this week, and what needs attention.</summary>
public sealed class PulseView : UserControl
{
    readonly AppHost _host = AppHost.Current;
    string? _project;

    public PulseView(string? projectId = null)
    {
        _project = projectId ?? OrganizationOrder.Sorted(_host.Rows("projects").Where(p => !p.Bool("is_archived"))).FirstOrDefault()?.Id();
        Build();
    }

    void Build()
    {
        var projects = OrganizationOrder.Sorted(_host.Rows("projects").Where(p => !p.Bool("is_archived"))).ToList();
        var root = new StackPanel { Spacing = 16, Margin = new Thickness(28, 24, 28, 28), MaxWidth = 640 };
        root.Children.Add(Ui.Text("Project pulse", "contentTitle"));
        var picker = new ComboBox { ItemsSource = projects, SelectedItem = projects.FirstOrDefault(p => p.Id() == _project), HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Choose a project" };
        picker.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<JsonObject>((p, _) =>
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            row.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = DailyServices.ProjectBrush(_host, p?.Id()), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = p?.StrOr("name") ?? "" });
            return row;
        });
        picker.SelectionChanged += (_, _) => { if (picker.SelectedItem is JsonObject p && p.Id() != _project) { _project = p.Id(); Build(); } };
        root.Children.Add(picker);

        if (projects.FirstOrDefault(p => p.Id() == _project) is not { } project)
        {
            root.Children.Add(Ui.Text("Choose a project", "emptyTitle"));
            root.Children.Add(Ui.Text("See the work, what moved this week and what needs attention.", "secondary", wrap: true));
            Content = new ScrollViewer { Content = root };
            return;
        }

        var pulse = ProjectPulse.Read(project, _host.Rows("tasks"), DateTimeOffset.Now, _host.Zone, _host.Rows(TaskActivity.Table), _host.Rows(TaskActivity.EpochTable));
        var summary = new StackPanel { Spacing = 8 };
        summary.Children.Add(Ui.Text("Current project tasks", "meta"));
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        line.Children.Add(Ui.Text(pulse.Completed.ToString(CultureInfo.InvariantCulture), size: 28, weight: FontWeight.SemiBold));
        line.Children.Add(Ui.Text($"of {pulse.Total} done", "secondary", size: 14).With(t => t.VerticalAlignment = VerticalAlignment.Bottom));
        summary.Children.Add(line);
        summary.Children.Add(new ProgressBar2(pulse.Progress));
        summary.Children.Add(Ui.Text($"{pulse.Open} open", "meta"));
        root.Children.Add(Ui.Card(summary, 16));

        var tiles = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*"), ColumnSpacing = 10 };
        Stat(tiles, 0, "Overdue", pulse.Overdue, pulse.Overdue > 0);
        Stat(tiles, 1, "Due this week", pulse.DueSoon, false);
        if (pulse.Activity?.HasHistory == true)
        {
            Stat(tiles, 2, "Added", pulse.Added7, false);
            Stat(tiles, 3, "Completed", pulse.Completed7, false);
        }
        root.Children.Add(tiles);

        if (pulse.Activity?.HasHistory == true) root.Children.Add(Ui.Card(new BarChart(pulse.Last7, null, 120), 16));

        root.Children.Add(Ui.Text("Needs attention", "sectionHeader"));
        root.Children.Add(Ui.Text("Open tasks planned before today or with a deadline in the next 7 days.", "meta", wrap: true));
        if (pulse.Attention.Count == 0) root.Children.Add(Ui.Text("No overdue plans or near deadlines.", "secondary"));
        foreach (var item in pulse.Attention.Take(5))
        {
            var row = new StackPanel { Spacing = 1 };
            row.Children.Add(Ui.Text(item.Title, size: 13.5, weight: FontWeight.Medium, brush: "TextPrimary"));
            row.Children.Add(Ui.Text(item.Line, "meta", brush: item.Overdue ? "Crimson" : null));
            var button = new Button { Content = row, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
            button.Classes.Add("ghost");
            var id = item.TaskId;
            button.Click += (_, _) => { Shell.CloseDialog(this); Shell.OpenTask?.Invoke(id); };
            root.Children.Add(button);
        }
        if (pulse.Attention.Count > 5) root.Children.Add(Ui.Text($"{pulse.Attention.Count - 5} more in this project", "meta"));
        root.Children.Add(new PulseActivityPanel(_host, project, pulse, id => { Shell.CloseDialog(this); Shell.OpenTask?.Invoke(id); }));
        Content = new ScrollViewer { Content = root };
    }

    static void Stat(Grid grid, int col, string title, int value, bool alert)
    {
        var s = new StackPanel { Spacing = 2 };
        s.Children.Add(Ui.Text(title, "meta", size: 12));
        s.Children.Add(Ui.Text(value.ToString(CultureInfo.InvariantCulture), size: 22, weight: FontWeight.SemiBold, brush: alert ? "Crimson" : "TextPrimary"));
        var card = Ui.Card(s, 12); Grid.SetColumn(card, col); grid.Children.Add(card);
    }
}
