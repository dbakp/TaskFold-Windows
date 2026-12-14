using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Daily;

/// <summary>
/// The productivity goals editor (the Mac's <c>ProductivityGoalsEditor</c>): daily and weekly goals with switches, active days,
/// the week's first day, the saved time zone and vacation mode with an optional end date. The draft logic is Core's
/// <see cref="GoalsDraft"/>; this view only holds the controls and writes through the normal write path.
/// </summary>
public sealed class GoalsEditor : UserControl
{
    static readonly string[] Weekdays = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];
    readonly AppHost _host;
    MomentumGoals _goals;
    JsonNode? _baseline;
    bool _reviewing;
    JsonNode? _latest;
    readonly Action _saved;
    readonly ToggleSwitch _daily = new() { Tag = "dailyGoalEnabled" };
    readonly ToggleSwitch _weekly = new() { Tag = "weeklyGoalEnabled" };
    readonly NumericUpDown _dailyTarget = new() { Minimum = 1, Maximum = 10000, FormatString = "0", Width = 120, Tag = "dailyGoalTarget" };
    readonly NumericUpDown _weeklyTarget = new() { Minimum = 1, Maximum = 10000, FormatString = "0", Width = 120, Tag = "weeklyGoalTarget" };
    readonly Dictionary<int, CheckBox> _days = new();
    readonly ComboBox _weekStart = new() { Tag = "goalWeekStart", Width = 160 };
    readonly ComboBox _zone = new() { Tag = "goalTimeZone", Width = 240, MaxDropDownHeight = 320 };
    readonly ToggleSwitch _vacation = new() { Tag = "vacationModeEnabled" };
    readonly ToggleSwitch _hasEnd = new() { Tag = "vacationHasEnd" };
    readonly CalendarDatePicker _end = new() { Tag = "vacationEndDate", Width = 180 };
    readonly TextBlock _message = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Tag = "goalDraftError" };
    readonly StackPanel _dailyRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    readonly StackPanel _weeklyRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    readonly StackPanel _vacationRow = new() { Spacing = 6 };
    readonly StackPanel _endRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    readonly StackPanel _form = new() { Spacing = 10 };
    readonly StackPanel _changed = new() { Spacing = 6, Tag = "goalsChangedElsewhere" };
    readonly StackPanel _review = new() { Spacing = 10, IsVisible = false, Tag = "goalsReview" };
    readonly TextBlock _draftSummary = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Tag = "goalsReviewDraft" };
    readonly TextBlock _latestSummary = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Tag = "goalsReviewLatest" };
    readonly TextBlock _reviewMessage = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap, Tag = "goalReviewError" };
    Button _keep = null!;

    /// <summary>The Momentum card's "Set a daily goal": brings this editor into view and puts the keyboard on its daily goal switch.</summary>
    public void RevealDailyGoal()
    {
        this.BringIntoView();
        _daily.Focus(Avalonia.Input.NavigationMethod.Tab);
    }

    public GoalsEditor(AppHost host, MomentumGoals goals, Action saved)
    {
        _host = host; _goals = goals; _saved = saved;
        _baseline = Stored()?.DeepClone();
        foreach (var day in Enumerable.Range(1, 7)) _days[day] = new CheckBox { Content = Weekdays[day - 1], Tag = "goalWeekday-" + day };
        _weekStart.ItemsSource = Weekdays;
        Load(goals);

        var stack = _form;
        stack.Children.Add(Ui.Text("Goals", "sectionHeader"));
        stack.Children.Add(Switch("Daily goal", _daily));
        _dailyRow.Children.Add(Ui.Text("Daily completions", size: 13)); _dailyRow.Children.Add(_dailyTarget); stack.Children.Add(_dailyRow);
        stack.Children.Add(Switch("Weekly goal", _weekly));
        _weeklyRow.Children.Add(Ui.Text("Weekly completions", size: 13)); _weeklyRow.Children.Add(_weeklyTarget); stack.Children.Add(_weeklyRow);
        stack.Children.Add(Ui.Text("Only your recorded completions count. Reopening a task corrects its original day. Recurring task occurrences count separately; checklist items do not.", "meta", wrap: true));

        stack.Children.Add(Ui.Text("Active days", "sectionHeader"));
        var days = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var day in Enumerable.Range(1, 7)) { _days[day].Margin = new Thickness(0, 0, 12, 0); days.Children.Add(_days[day]); }
        stack.Children.Add(days);
        stack.Children.Add(Ui.Text("Inactive days are rest days, with no daily target. Work completed on a rest day still counts towards the weekly goal.", "meta", wrap: true));

        stack.Children.Add(Ui.Text("Calendar", "sectionHeader"));
        stack.Children.Add(Row("Week starts", _weekStart));
        stack.Children.Add(Row("Time zone", _zone));
        stack.Children.Add(Ui.Text("This time zone is saved with your goals so your devices use the same day and week. Task dates stay as planned.", "meta", wrap: true));

        stack.Children.Add(Ui.Text("Vacation mode", "sectionHeader"));
        stack.Children.Add(Switch("Vacation mode", _vacation));
        _vacationRow.Children.Add(Switch("End date", _hasEnd));
        _endRow.Children.Add(Ui.Text("Back on", size: 13)); _endRow.Children.Add(_end); _vacationRow.Children.Add(_endRow);
        stack.Children.Add(_vacationRow);
        stack.Children.Add(Ui.Text("Streaks pause and goal celebrations stay quiet. Days off never count against you, and it turns off by itself after the end date.", "meta", wrap: true));

        _changed.Children.Add(Ui.Text("Changed on another device", "sectionHeader"));
        var reviewLatest = Ui.Button("Review latest goals", () => OpenReview(), "quiet"); reviewLatest.HorizontalAlignment = HorizontalAlignment.Left; reviewLatest.Tag = "reviewLatestGoals";
        _changed.Children.Add(reviewLatest);
        _changed.IsVisible = false;
        stack.Children.Add(_changed);
        _message.Res(TextBlock.ForegroundProperty, "Crimson");
        stack.Children.Add(_message);
        var save = Ui.Button("Save goals", Save, "quiet"); save.HorizontalAlignment = HorizontalAlignment.Left; save.Tag = "saveProductivityGoals";
        stack.Children.Add(save);
        BuildReview();
        var holder = new StackPanel { Spacing = 0 };
        holder.Children.Add(_form); holder.Children.Add(_review);
        Content = Ui.Card(holder, 16);
        AttachedToVisualTree += (_, _) => { _host.DataChanged += CheckForChanges; CheckForChanges(); };
        DetachedFromVisualTree += (_, _) => _host.DataChanged -= CheckForChanges;

        foreach (var toggle in new[] { _daily, _weekly, _vacation, _hasEnd }) toggle.IsCheckedChanged += (_, _) => Refresh();
        Refresh();
    }

    /// <summary>Fills the controls from stored goals.</summary>
    void Load(MomentumGoals goals)
    {
        _goals = goals;
        var now = DateTimeOffset.Now;
        var draft = GoalsDraft.From(goals, now);
        _daily.IsChecked = draft.Daily; _dailyTarget.Value = draft.DailyTarget;
        _weekly.IsChecked = draft.Weekly; _weeklyTarget.Value = draft.WeeklyTarget;
        _weekStart.SelectedIndex = Math.Clamp(draft.WeekStart, 1, 7) - 1;
        _zone.ItemsSource = GoalsDraft.ZoneChoices(draft.TimeZone); _zone.SelectedItem = draft.TimeZone;
        _vacation.IsChecked = draft.Vacation;
        var today = Civil.Today(now, goals.Zone);
        _hasEnd.IsChecked = draft.VacationUntil is not null;
        _end.DisplayDateStart = today.ToDateTime(TimeOnly.MinValue);
        _end.SelectedDate = (Civil.Parse(draft.VacationUntil) ?? Civil.AddDays(today, 7) ?? today).ToDateTime(TimeOnly.MinValue);
        foreach (var day in Enumerable.Range(1, 7)) _days[day].IsChecked = draft.ActiveDays.Contains(day);
        _message.Text = "";
        Refresh();
    }

    JsonNode? Stored() => _host.Find("view_preferences", "insights")?["productivity_goals"];

    /// <summary>Shows "Changed on another device" while the stored goals differ from what this editor opened with.</summary>
    public void CheckForChanges() => _changed.IsVisible = !_reviewing && GoalsReview.ChangedSince(_baseline, Stored());

    /// <summary>Opens the review of the latest synced goals against this editor's draft.</summary>
    public void ShowReview() => OpenReview();

    void BuildReview()
    {
        _review.Children.Add(Ui.Text("Review goals", "sectionHeader"));
        _review.Children.Add(Ui.Text("My draft", "meta"));
        _review.Children.Add(_draftSummary);
        _review.Children.Add(Ui.Text("Latest synced choice", "meta"));
        _review.Children.Add(_latestSummary);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _keep = Ui.Button("Keep my goals", KeepMine, "primary"); _keep.Tag = "keepDraftGoals";
        var use = Ui.Button("Use latest in editor", UseLatest, "quiet"); use.Tag = "useLatestGoals";
        buttons.Children.Add(_keep); buttons.Children.Add(use);
        _review.Children.Add(buttons);
        _reviewMessage.Res(TextBlock.ForegroundProperty, "Crimson");
        _review.Children.Add(_reviewMessage);
    }

    void OpenReview(string note = "")
    {
        _latest = Stored()?.DeepClone();
        _reviewing = true;
        _form.IsVisible = false; _review.IsVisible = true; _changed.IsVisible = false;
        _reviewMessage.Text = note;
        string? draftText = null;
        try { draftText = GoalsReview.Summary(Draft().Apply(_goals, DateTimeOffset.Now).Document()); } catch (MomentumFailureException) { }
        _draftSummary.Text = draftText ?? GoalsReview.FixDraft;
        _latestSummary.Text = GoalsReview.Summary(_latest);
        _keep.IsEnabled = draftText is not null && GoalsReview.IsReadable(_latest);
    }

    void CloseReview()
    {
        _reviewing = false; _latest = null;
        _review.IsVisible = false; _form.IsVisible = true;
        CheckForChanges();
    }

    void UseLatest()
    {
        if (!GoalsReview.Matches(_latest, Stored())) { CloseReview(); _message.Text = GoalsReview.ChangedAgain; return; }
        if (!GoalsReview.IsReadable(_latest)) { _reviewMessage.Text = GoalsReview.NeedsNewerVersion; return; }
        _baseline = _latest?.DeepClone();
        CloseReview();
        Load(DailyServices.Goals(_host));
    }

    async void KeepMine()
    {
        try
        {
            if (!GoalsReview.Matches(_latest, Stored())) { OpenReview(GoalsReview.ChangedAgain); return; }
            var desired = GoalsReview.KeepingKnownFields(Draft().Apply(_goals, DateTimeOffset.Now).Document(), _latest);
            _reviewMessage.Text = "";
            if (await TaskActions.Current.SendAsync([MutationCapture.ProductivityGoals(_host.UserId, desired, _host.Find("view_preferences", "insights"))])) { CloseReview(); _saved(); }
        }
        catch (MomentumFailureException e) { _reviewMessage.Text = e.Message; }
    }

    static Control Switch(string label, ToggleSwitch toggle)
    {
        toggle.OnContent = null; toggle.OffContent = null;
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(Ui.Text(label, size: 13).With(t => t.VerticalAlignment = VerticalAlignment.Center));
        Grid.SetColumn(toggle, 1); row.Children.Add(toggle);
        return row;
    }

    static Control Row(string label, Control field)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(Ui.Text(label, size: 13).With(t => t.VerticalAlignment = VerticalAlignment.Center));
        Grid.SetColumn(field, 1); row.Children.Add(field);
        return row;
    }

    void Refresh()
    {
        _dailyRow.IsVisible = _daily.IsChecked == true;
        _weeklyRow.IsVisible = _weekly.IsChecked == true;
        _vacationRow.IsVisible = _vacation.IsChecked == true;
        _endRow.IsVisible = _vacation.IsChecked == true && _hasEnd.IsChecked == true;
    }

    GoalsDraft Draft() => new(_daily.IsChecked == true, (int)(_dailyTarget.Value ?? 0), _weekly.IsChecked == true, (int)(_weeklyTarget.Value ?? 0),
        _days.Where(p => p.Value.IsChecked == true).Select(p => p.Key).ToHashSet(), _weekStart.SelectedIndex + 1, _zone.SelectedItem as string ?? _goals.TimeZone,
        _vacation.IsChecked == true, _hasEnd.IsChecked == true && _end.SelectedDate is { } d ? Civil.Key(DateOnly.FromDateTime(d)) : null);

    async void Save()
    {
        try
        {
            var next = Draft().Apply(_goals, DateTimeOffset.Now);
            var previous = _host.Find("view_preferences", "insights");
            _message.Text = "";
            // Goals that changed on another device while this editor was open are never replaced silently: review them first.
            if (GoalsReview.ChangedSince(_baseline, Stored())) { _message.Text = GoalsReview.ChangedWhileEditing; CheckForChanges(); return; }
            if (await TaskActions.Current.SendAsync([MutationCapture.ProductivityGoals(_host.UserId, next.Document(), previous)])) _saved();
        }
        catch (MomentumFailureException e) { _message.Text = e.Message; }
    }
}
