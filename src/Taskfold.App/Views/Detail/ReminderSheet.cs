using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using FluentIcons.Common;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// The add/edit reminder sheet (Swift <c>ReminderSpecEditor</c>). Every reminder kind the Mac edits is editable here: relative to the
/// plan, a fixed time, an independent calendar schedule (version 2) and an elapsed-interval schedule (version 3), each with
/// Enabled and Time Sensitive. All state lives in <see cref="ReminderDraft"/>; this view only binds to it.
/// </summary>
public sealed class ReminderSheet : UserControl
{
    readonly ReminderDraft _draft;
    readonly TimeZoneInfo _device;
    readonly Func<ReminderSpec, Task<string?>> _save;
    readonly Func<DateTimeOffset> _now;
    readonly List<ToggleButton> _kindButtons = new();
    readonly StackPanel _body = new() { Spacing = 10 };
    readonly TextBlock _message = new() { Foreground = K.Brush("Crimson"), TextWrapping = TextWrapping.Wrap, IsVisible = false };
    readonly Button _done;
    readonly StackPanel _live = new() { Spacing = 4 };
    bool _building;

    /// <summary>Creates the sheet. <paramref name="save"/> stores the finished row and returns a message, or null once it is saved.</summary>
    public ReminderSheet(ReminderDraft draft, TimeZoneInfo device, Func<ReminderSpec, Task<string?>> save, Func<DateTimeOffset>? now = null)
    {
        _draft = draft; _device = device; _save = save; _now = now ?? (() => DateTimeOffset.Now);
        _done = K.Btn("Done", () => _ = DoneAsync(), "primary");
        var cancel = K.Btn("Cancel", Close, "quiet");

        var kinds = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        for (var i = 0; i < ReminderDraft.Kinds.Length; i++)
        {
            var kind = ReminderDraft.Kinds[i];
            var button = new ToggleButton { Content = ReminderDraft.KindNames[i], IsChecked = draft.Kind == kind, MinWidth = 84, HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => { draft.Kind = kind; Build(); };
            _kindButtons.Add(button); kinds.Children.Add(button);
        }

        var enabled = new ToggleSwitch { IsChecked = draft.Enabled, OnContent = null, OffContent = null };
        enabled.IsCheckedChanged += (_, _) => { draft.Enabled = enabled.IsChecked == true; Update(); };
        var sensitive = new ToggleSwitch { IsChecked = draft.TimeSensitive, OnContent = null, OffContent = null };
        sensitive.IsCheckedChanged += (_, _) => draft.TimeSensitive = sensitive.IsChecked == true;

        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(cancel, 1); Grid.SetColumn(_done, 2);
        footer.Children.Add(cancel); footer.Children.Add(_done);

        var panel = new StackPanel { Spacing = 12, Margin = new Thickness(20) };
        panel.Children.Add(K.Text(draft.IsNew ? "Add reminder" : "Edit reminder", "sectionHeader"));
        panel.Children.Add(K.Text("When", "meta", "TextSecondary"));
        panel.Children.Add(kinds);
        panel.Children.Add(K.Split(K.Text("Enabled"), enabled));
        panel.Children.Add(_body);
        panel.Children.Add(K.Divider());
        panel.Children.Add(K.Split(K.Text("Time Sensitive"), sensitive));
        panel.Children.Add(K.Text("For a task that needs your attention at this time. Requires Allow Time Sensitive reminders on this device. May interrupt Focus when permitted by system settings; does not override Silent mode or guarantee delivery.", "meta", "TextSecondary"));
        panel.Children.Add(_message);
        panel.Children.Add(footer);
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AddHandler(KeyDownEvent, (_, e) => { if (e.Key == Avalonia.Input.Key.Escape) { Close(); e.Handled = true; } }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Build();
    }

    /// <summary>The draft (for the self test).</summary>
    internal ReminderDraft Draft => _draft;
    /// <summary>True when Done is available.</summary>
    internal bool CanSave => _done.IsEnabled;
    /// <summary>The refusal message on screen, or null.</summary>
    internal string? CurrentMessage => _message.IsVisible ? _message.Text : null;

    /// <summary>Selects another kind (as the picker does).</summary>
    internal void ChooseKind(string kind)
    {
        _draft.Kind = kind; Build();
    }

    /// <summary>Saves the reminder (the Done button).</summary>
    internal async Task DoneAsync()
    {
        var (spec, error) = _draft.Build(_now(), _device);
        if (spec is null) { Say(error); return; }
        var refused = await _save(spec);
        if (refused is null) Close(); else Say(refused);
    }

    void Close() => Shell.CloseDialog(this);

    void Say(string? text) { _message.Text = text ?? ""; _message.IsVisible = !string.IsNullOrEmpty(text); }

    // ---- Controls per kind ----

    void Build()
    {
        _building = true;
        for (var i = 0; i < _kindButtons.Count; i++) _kindButtons[i].IsChecked = ReminderDraft.Kinds[i] == _draft.Kind;
        _body.Children.Clear();
        _live.Children.Clear();
        switch (_draft.Kind)
        {
            case "relative": BuildRelative(); break;
            case "absolute": BuildAbsolute(); break;
            case "recurring": BuildRecurring(); break;
            default: BuildInterval(); break;
        }
        _body.Children.Add(_live);
        _building = false;
        Update();
    }

    /// <summary>Refreshes the previews and the Done button after any change.</summary>
    void Update()
    {
        if (_building) return;
        Say(null);
        var now = _now();
        _done.IsEnabled = _draft.CanSave(now);
        _live.Children.Clear();
        switch (_draft.Kind)
        {
            case "absolute":
                _live.Children.Add(K.Text(_device.Id + ". This reminder stays at the same instant when the task moves or you travel.", "meta", "TextSecondary"));
                if (_draft.Enabled && _draft.Date <= now) _live.Children.Add(K.Text("Choose a future time, or turn this reminder off.", null, "Crimson"));
                break;
            case "recurring": UpdateRecurring(now); break;
            case "interval": UpdateInterval(now); break;
            default:
                _live.Children.Add(K.Text("Uses elapsed minutes before or after the task’s planned time. A date without a time uses 8:00 AM in this device’s time zone.", "meta", "TextSecondary"));
                break;
        }
    }

    static DateTime Dt(DateTimeOffset instant, TimeZoneInfo zone)
        => TimeZoneInfo.ConvertTime(instant, zone).DateTime;

    void SetDate(DateOnly day, TimeSpan time, TimeZoneInfo zone)
    {
        if (Civil.WallTime(day, time.Hours, time.Minutes, zone) is { } instant) _draft.Date = instant;
    }

    void BuildRelative()
    {
        var direction = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var before = new ToggleButton { Content = "Before", IsChecked = _draft.Before, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        var after = new ToggleButton { Content = "After", IsChecked = !_draft.Before, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        before.Click += (_, _) => { _draft.Before = true; before.IsChecked = true; after.IsChecked = false; Update(); };
        after.Click += (_, _) => { _draft.Before = false; before.IsChecked = false; after.IsChecked = true; Update(); };
        direction.Children.Add(before); direction.Children.Add(after);

        var minutes = new NumericUpDown { Minimum = 0, Maximum = 10080, Increment = 5, Value = _draft.Minutes, FormatString = "0", Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        minutes.ValueChanged += (_, _) => { if (!_building) { _draft.Minutes = (int)(minutes.Value ?? 0); Update(); } };
        var presets = new WrapPanel();
        foreach (var value in new[] { 0, 5, 10, 15, 30, 60, 120, 1440, 10080 })
        {
            var text = value == 0 ? "At planned time" : value < 60 ? value + " minutes" : value % 1440 == 0 ? value / 1440 + (value == 1440 ? " day" : " days") : value % 60 == 0 ? value / 60 + (value == 60 ? " hour" : " hours") : value + " minutes";
            var button = K.Btn(text, () => { minutes.Value = value; }, "quiet small");
            button.Margin = new Thickness(0, 0, 6, 6); presets.Children.Add(button);
        }
        _body.Children.Add(K.Text("Direction", "meta", "TextSecondary")); _body.Children.Add(direction);
        _body.Children.Add(K.Text("Offset (minutes)", "meta", "TextSecondary")); _body.Children.Add(minutes); _body.Children.Add(presets);
    }

    void BuildAbsolute()
    {
        var local = Dt(_draft.Date, _device);
        var date = new CalendarDatePicker { SelectedDate = local.Date, HorizontalAlignment = HorizontalAlignment.Left };
        var time = new TimePicker { SelectedTime = local.TimeOfDay, MinuteIncrement = 5 };
        void Changed() { if (_building || date.SelectedDate is not { } d || time.SelectedTime is not { } t) return; SetDate(DateOnly.FromDateTime(d), t, _device); Update(); }
        date.SelectedDateChanged += (_, _) => Changed();
        time.SelectedTimeChanged += (_, _) => Changed();
        _body.Children.Add(K.Text("Remind me", "meta", "TextSecondary")); _body.Children.Add(K.Wrap(8, date, time));
    }

    void BuildRecurring()
    {
        var zone = Civil.Zone(_draft.SourceZone) ?? TimeZoneInfo.Utc;
        var start = ReminderCivilDay.Parse(_draft.StartDay)?.ToDateOnly() ?? DateOnly.FromDateTime(DateTime.Today);
        var date = new CalendarDatePicker { SelectedDate = start.ToDateTime(TimeOnly.MinValue), HorizontalAlignment = HorizontalAlignment.Left };
        var parts = _draft.RepeatTime.Split(':');
        var clock = new TimePicker { SelectedTime = new TimeSpan(int.TryParse(parts[0], out var h) ? h : 9, parts.Length > 1 && int.TryParse(parts[1], out var m) ? m : 0, 0), MinuteIncrement = 5 };
        var rule = new TextBox { Text = _draft.RepeatText, Watermark = "every Saturday" };
        date.SelectedDateChanged += (_, _) => { if (!_building && date.SelectedDate is { } d) { SetDate(DateOnly.FromDateTime(d), new TimeSpan(12, 0, 0), zone); Update(); } };
        clock.SelectedTimeChanged += (_, _) => { if (!_building && clock.SelectedTime is { } t) { _draft.RepeatTime = $"{t.Hours:00}:{t.Minutes:00}"; Update(); } };
        rule.TextChanged += (_, _) => { if (!_building) { _draft.RepeatText = rule.Text ?? ""; Update(); } };

        var suggestions = new MenuFlyout();
        foreach (var phrase in ReminderDraft.RepeatSuggestions)
        {
            var item = new MenuItem { Header = char.ToUpperInvariant(phrase[0]) + phrase[1..] };
            item.Click += (_, _) => rule.Text = phrase;
            suggestions.Items.Add(item);
        }
        var suggest = new Button { Content = "Repeat suggestions", Flyout = suggestions, HorizontalAlignment = HorizontalAlignment.Left };
        suggest.Classes.Add("quiet"); suggest.Classes.Add("small");

        var zoneText = K.Text(_draft.SourceZone.Replace('_', ' '), null, weight: Weight.Medium);
        var chooseZone = K.Btn("Time zone…", () => { }, "quiet small");
        chooseZone.Flyout = ZonePicker(zoneText);
        var zoneRow = K.Split(K.Stack(0, K.Text("Time zone", "meta", "TextSecondary"), zoneText), chooseZone);
        _body.Children.Add(K.Text("Starts", "meta", "TextSecondary")); _body.Children.Add(date);
        _body.Children.Add(K.Text("At", "meta", "TextSecondary")); _body.Children.Add(clock);
        _body.Children.Add(K.Text("Repeat rule", "meta", "TextSecondary")); _body.Children.Add(rule); _body.Children.Add(suggest);
        _body.Children.Add(zoneRow);
        if (_draft.SourceZone != _device.Id && ReminderTimeZones.Valid(_device.Id))
            _body.Children.Add(K.Btn("Use current time zone", () => ChooseZone(_device.Id), "quiet small"));
        BuildHolidays();
        _body.Children.Add(K.Text("Keeps this clock time in the saved time zone when you travel, independently of the task’s plan. The task must remain open. Completing the task cancels its remaining alerts. Completion-based rules (every!) belong to the task’s repeat setting.", "meta", "TextSecondary"));
    }

    // ---- Holidays ----

    readonly TextBlock _holidayNote = K.Text("", "meta", "TextSecondary");
    bool _holidayBusy;

    /// <summary>Skip holidays: a toggle that starts from the device's default country, and the review of the dates a reminder skips.</summary>
    void BuildHolidays()
    {
        var policy = _draft.HolidayPolicy;
        var skip = new ToggleSwitch { IsChecked = policy is not null, OnContent = null, OffContent = null, IsEnabled = !_holidayBusy };
        skip.IsCheckedChanged += (_, _) => { if (!_building) _ = SetSkipHolidaysAsync(skip.IsChecked == true); };
        _body.Children.Add(K.Divider());
        _body.Children.Add(K.Split(K.Text("Skip holidays"), skip));
        if (policy is null)
        {
            _body.Children.Add(K.Text("Alerts that fall on a public holiday are skipped or moved. Choose a country in Settings \u25B8 Planning, or review dates here.", "meta", "TextSecondary"));
        }
        else
        {
            _body.Children.Add(K.Text("Holiday dates \u00B7 " + (policy.Origin is null ? policy.FirstYear.ToString(CultureInfo.InvariantCulture) : policy.PlaceName), null, weight: Weight.Medium));
            _body.Children.Add(K.Text(policy.Source + " \u00B7 " + policy.Region + " \u00B7 " + (policy.Mode == ReminderHolidayMode.Skip ? "Skip excluded dates" : "Move to next available day"), "meta", "TextSecondary"));
            _holidayNote.Text = HolidayYearCoverage.Footer(policy, _draft.RecurringSchedule, _now());
            _body.Children.Add(_holidayNote);
            _body.Children.Add(K.Btn("Review holiday dates\u2026", () => _ = ReviewHolidaysAsync(), "quiet small"));
        }
    }

    /// <summary>Turns holiday skipping on (the default country's dates, or the review when none is chosen) or off.</summary>
    internal async Task SetSkipHolidaysAsync(bool on)
    {
        if (!on) { _draft.HolidayPolicy = null; Say(null); Build(); return; }
        var defaults = HolidayServices.Defaults(AppHost.Current.Settings);
        if (defaults.Country.Length == 0) { await ReviewHolidaysAsync(); Build(); return; }
        _holidayBusy = true; Build(); Say("Fetching public holidays\u2026");
        string? error = null;
        try
        {
            var now = _now();
            var year = ReminderCivilDay.Current(now, _draft.RecurringSchedule?.Zone ?? _device)?.Year ?? now.Year;
            _draft.HolidayPolicy = await HolidayDefaults.PolicyAsync(defaults.Country, defaults.Name, year, defaults.Mode, defaults.Weekends, HolidayServices.Fetch(retrying: true), _draft.RecurringSchedule, now);
        }
        catch (Exception) { error = "Couldn\u2019t fetch public holidays. Check your connection and try again, or review the dates from a calendar file. Your reminder is unchanged."; }
        _holidayBusy = false; Build(); Say(error);
    }

    /// <summary>Opens the review of the holiday dates.</summary>
    internal async Task ReviewHolidaysAsync()
    {
        var defaults = HolidayServices.Defaults(AppHost.Current.Settings);
        var now = _now();
        var year = ReminderCivilDay.Current(now, _draft.RecurringSchedule?.Zone ?? _device)?.Year ?? now.Year;
        var draft = new HolidayReviewDraft(_draft.HolidayPolicy, year, defaults.Country, defaults.Name, defaults.Mode, defaults.Weekends);
        await HolidayReviewView.ShowAsync(this, draft, policy =>
        {
            _draft.HolidayPolicy = policy;
            if (policy is not null) HolidayServices.Adopt(AppHost.Current.Settings, policy);
            Build();
        });
    }

    /// <summary>Moves the repeat to another time zone, keeping its civil day (refused when that day does not exist there).</summary>
    internal void ChooseZone(string zone)
    {
        try { _draft.ChooseZone(zone); Build(); }
        catch (ReminderZoneException e) { Say(e.Message); }
    }

    Flyout ZonePicker(TextBlock label)
    {
        var search = new TextBox { Watermark = "City or time zone" };
        var list = new ListBox { MaxHeight = 280, Width = 320 };
        void Fill() => list.ItemsSource = ReminderTimeZones.Choices(_draft.SourceZone, search.Text ?? "").Select(z => z.Replace('_', ' ')).ToList();
        Fill();
        search.TextChanged += (_, _) => Fill();
        var flyout = new Flyout { Content = K.Stack(6, search, list) };
        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedItem is not string chosen) return;
            var id = ReminderTimeZones.Choices(_draft.SourceZone, search.Text ?? "").FirstOrDefault(z => z.Replace('_', ' ') == chosen);
            list.SelectedItem = null;
            if (id is null) return;
            flyout.Hide();
            ChooseZone(id);
        };
        return flyout;
    }

    void UpdateRecurring(DateTimeOffset now)
    {
        if (_draft.RecurringSchedule is { } schedule && _draft.CalendarDates(now, 1).Count > 0)
        {
            _live.Children.Add(K.Text(schedule.Summary, null, weight: Weight.Medium));
            _live.Children.Add(K.Text("Upcoming alerts", "sectionHeader"));
            var rows = ReminderClockPreview.Rows(schedule, now, _device, 5, CultureInfo.CurrentCulture, _draft.CalendarDates(now, 5));
            for (var i = 0; i < rows.Count; i++)
            {
                _live.Children.Add(K.Text((i == 0 ? "Next · " : "") + rows[i].SourceText + " · " + _draft.SourceZone.Replace('_', ' ')));
                if (rows[i].DeviceText is { } device) _live.Children.Add(K.Text("On this device · " + device + " · " + _device.Id.Replace('_', ' '), "meta", "TextSecondary"));
            }
            if (ReminderClockPreview.ClocksChange(rows)) _live.Children.Add(K.Text("Clocks change during these dates. The saved time zone still controls each alert.", "meta", "TextSecondary"));
        }
        else if (_draft.RecurringSchedule is not null && !_draft.Enabled)
            _live.Children.Add(K.Text("This schedule has ended. Its settings will be saved with delivery off.", "meta", "TextSecondary"));
        else
            _live.Children.Add(K.Text("Enter a calendar rule with a future occurrence. Try every Saturday, every 2 weeks on Monday and Friday, or every month on last Friday. Add until YYYY-MM-DD or for 5 occurrences if needed.", "meta", "Crimson"));
    }

    void BuildInterval()
    {
        var local = Dt(_draft.Date, _device);
        var date = new CalendarDatePicker { SelectedDate = local.Date, HorizontalAlignment = HorizontalAlignment.Left };
        var time = new TimePicker { SelectedTime = local.TimeOfDay, MinuteIncrement = 5 };
        void Start() { if (_building || date.SelectedDate is not { } d || time.SelectedTime is not { } t) return; SetDate(DateOnly.FromDateTime(d), t, _device); Update(); }
        date.SelectedDateChanged += (_, _) => Start(); time.SelectedTimeChanged += (_, _) => Start();

        var minutes = new TextBox { Text = _draft.IntervalText, Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Watermark = "Minutes" };
        minutes.TextChanged += (_, _) => { if (!_building) { _draft.IntervalText = minutes.Text ?? ""; Update(); } };
        var suggestions = new MenuFlyout();
        foreach (var value in ReminderDraft.IntervalSuggestions)
        {
            var item = new MenuItem { Header = ReminderIntervalSchedule.IntervalDescription(value) };
            item.Click += (_, _) => minutes.Text = value.ToString(CultureInfo.InvariantCulture);
            suggestions.Items.Add(item);
        }
        var suggest = new Button { Content = "Interval suggestions", Flyout = suggestions, HorizontalAlignment = HorizontalAlignment.Left };
        suggest.Classes.Add("quiet"); suggest.Classes.Add("small");

        var limited = new ToggleSwitch { IsChecked = _draft.LimitedCount, OnContent = null, OffContent = null };
        var count = new TextBox { Text = _draft.CountText, Width = 120, HorizontalAlignment = HorizontalAlignment.Left, IsVisible = _draft.LimitedCount, Watermark = "Total alerts" };
        var countNote = K.Text("1 to 999 alerts, including the first. Missed alerts still count.", "meta", "TextSecondary"); countNote.IsVisible = _draft.LimitedCount;
        limited.IsCheckedChanged += (_, _) => { if (_building) return; _draft.LimitedCount = limited.IsChecked == true; count.IsVisible = countNote.IsVisible = _draft.LimitedCount; Update(); };
        count.TextChanged += (_, _) => { if (!_building) { _draft.CountText = count.Text ?? ""; Update(); } };

        var endOn = new ToggleSwitch { IsChecked = _draft.LimitedEnd, OnContent = null, OffContent = null };
        var endLocal = Dt(_draft.End, _device);
        var endDate = new CalendarDatePicker { SelectedDate = endLocal.Date, HorizontalAlignment = HorizontalAlignment.Left };
        var endTime = new TimePicker { SelectedTime = endLocal.TimeOfDay, MinuteIncrement = 5 };
        var endRow = K.Wrap(8, endDate, endTime); endRow.IsVisible = _draft.LimitedEnd;
        void End() { if (_building || endDate.SelectedDate is not { } d || endTime.SelectedTime is not { } t) return; if (Civil.WallTime(DateOnly.FromDateTime(d), t.Hours, t.Minutes, _device) is { } at) { _draft.End = at; Update(); } }
        endDate.SelectedDateChanged += (_, _) => End(); endTime.SelectedTimeChanged += (_, _) => End();
        endOn.IsCheckedChanged += (_, _) => { if (_building) return; _draft.LimitedEnd = endOn.IsChecked == true; endRow.IsVisible = _draft.LimitedEnd; Update(); };

        _body.Children.Add(K.Text("First alert", "meta", "TextSecondary")); _body.Children.Add(K.Wrap(8, date, time));
        _body.Children.Add(K.Text("Minutes between alerts", "meta", "TextSecondary")); _body.Children.Add(minutes); _body.Children.Add(suggest);
        _body.Children.Add(K.Text("5 to 10,080 minutes. Alerts stay this far apart when clocks change or you travel.", "meta", "TextSecondary"));
        _body.Children.Add(K.Divider());
        _body.Children.Add(K.Split(K.Text("Limit number of alerts"), limited)); _body.Children.Add(count); _body.Children.Add(countNote);
        _body.Children.Add(K.Split(K.Text("End at a date and time"), endOn)); _body.Children.Add(endRow);
        _body.Children.Add(K.Text("When both limits are set, the earlier limit wins.", "meta", "TextSecondary"));
    }

    void UpdateInterval(DateTimeOffset now)
    {
        _live.Children.Add(K.Text("Upcoming alerts", "sectionHeader"));
        if (_draft.IntervalSchedule is { } schedule)
        {
            _live.Children.Add(K.Text(schedule.Summary, null, weight: Weight.Medium));
            var next = schedule.Dates(now, 5);
            if (next.Count == 0) _live.Children.Add(K.Text(_draft.Enabled ? "This schedule has ended. Choose a future alert or turn it off." : "This schedule has ended. It will be saved with delivery off.", "meta", "TextSecondary"));
            foreach (var value in next) _live.Children.Add(K.Text(TimeZoneInfo.ConvertTime(value, _device).ToString("MMM d, yyyy", CultureInfo.CurrentCulture) + ", " + TimeFormat.Short(TimeZoneInfo.ConvertTime(value, _device).DateTime)));
            _live.Children.Add(K.Text("Shown in " + _device.Id, "meta", "TextSecondary"));
        }
        else _live.Children.Add(K.Text("Choose an interval from 5 to 10,080 whole minutes, 1 to 999 alerts if limited, and an end at or after the first alert.", "meta", "Crimson"));
        _live.Children.Add(K.Text("Uses elapsed time, independently of the task’s plan. Completing this task cancels its remaining alerts. A repeating task carries the same schedule to its next task, without restarting the count. Missed alerts do not arrive in a burst.", "meta", "TextSecondary"));
    }
}
