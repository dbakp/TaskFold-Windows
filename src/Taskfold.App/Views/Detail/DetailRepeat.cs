using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;
using AvCalendar = Avalonia.Controls.Calendar;

namespace Taskfold.App.Views.Detail;

public sealed partial class TaskDetailView
{
    static readonly string[] Frequencies = ["daily", "weekly", "monthly", "yearly", "custom"];
    static readonly string[] FrequencyNames = ["Daily", "Weekly", "Monthly", "Yearly", "Custom days"];
    static readonly string[] MonthNames = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames.Take(12).ToArray();
    static readonly string[] DayNames = CultureInfo.InvariantCulture.DateTimeFormat.DayNames;

    void Repeat(JsonObject fields, string label = "Updated repeat") => _ = Actions.PatchAsync(Task!, fields, label);

    ToggleButton Choice(string text, bool on, Action<bool> changed, double width = 36)
    {
        var button = new ToggleButton { Content = text, IsChecked = on, Width = width, Padding = new Thickness(0, 5), HorizontalContentAlignment = HorizontalAlignment.Center, FontSize = 12 };
        button.IsCheckedChanged += (_, _) => changed(button.IsChecked == true);
        return button;
    }

    // ---- Repeat editor (writes is_recurring / recurrence_pattern like the Mac RecurrenceFields) ----

    Control RepeatEditor(JsonObject task)
    {
        var panel = K.Stack(8);
        var recurring = task.Bool("is_recurring");
        var toggle = new ToggleSwitch { IsChecked = recurring, OnContent = null, OffContent = null };
        toggle.IsCheckedChanged += (_, _) =>
        {
            var current = Task ?? task;
            if (toggle.IsChecked == current.Bool("is_recurring")) return;
            Repeat(toggle.IsChecked == true ? RecurrenceEditor.Enable(current, Today) : RecurrenceEditor.Disable(current), toggle.IsChecked == true ? "Repeat on" : "Repeat off");
        };
        panel.Children.Add(K.Split(K.Text("Repeat task", null), toggle));
        if (!recurring) return panel;

        var rule = Recurrence.Effective(task);
        var type = rule.StrOr("type");
        var due = Row.Due(task) ?? Today;
        var reading = RecurrenceEditor.Reading(task, Today);
        var summary = K.Text(reading.Summary, null, reading.Valid ? "TextPrimary" : "Crimson", Weight.Medium);
        panel.Children.Add(summary);
        if (!reading.Valid) panel.Children.Add(K.Text("This repeat rule is not one every Taskfold app can follow. Change any setting below to replace it.", "meta", "Crimson"));

        panel.Children.Add(K.Text("Frequency", "meta", "TextSecondary"));
        panel.Children.Add(K.Combo(FrequencyNames, Math.Max(0, Array.IndexOf(Frequencies, type)), i => Repeat(RecurrenceEditor.SetType(Recurrence.Effective(Task!), Frequencies[i], Row.Due(Task!) ?? Today))));

        var interval = new NumericUpDown { Minimum = 1, Maximum = 365, FormatString = "0", Value = RecurrenceEditor.Interval(rule), Width = 130, HorizontalAlignment = HorizontalAlignment.Left };
        interval.ValueChanged += (_, e) => { if (e.NewValue is { } v && (int)v != RecurrenceEditor.Interval(Recurrence.Effective(Task!))) Repeat(RecurrenceEditor.SetInterval(Recurrence.Effective(Task!), (int)v)); };
        panel.Children.Add(K.Split(K.Text($"Every {RecurrenceEditor.Interval(rule)} {RecurrenceEditor.Unit(rule)}", null), interval));

        var fromCompletion = Row.FlagOf(rule["fromCompletion"]);
        var from = new CheckBox { Content = "Repeat from completion", IsChecked = fromCompletion };
        from.IsCheckedChanged += (_, _) => { if (from.IsChecked == true != Row.FlagOf(Recurrence.Effective(Task!)["fromCompletion"])) Repeat(RecurrenceEditor.SetFromCompletion(Recurrence.Effective(Task!), from.IsChecked == true)); };
        panel.Children.Add(from);
        panel.Children.Add(K.Text(fromCompletion ? "Wait the full interval from completion, then use the next chosen weekday or calendar day." : "Keep the planned rhythm. Missed dates are skipped when you complete the task late.", "meta", "TextSecondary"));

        var follows = RecurrenceEditor.FollowsCompletionDay(rule);
        if (fromCompletion && type is "monthly" or "yearly")
        {
            var follow = new CheckBox { Content = "Use completion calendar day", IsChecked = follows };
            follow.IsCheckedChanged += (_, _) => Repeat(RecurrenceEditor.SetFollowsCompletionDay(Recurrence.Effective(Task!), follow.IsChecked == true, Row.Due(Task!) ?? Today));
            panel.Children.Add(follow);
        }

        if (type == "weekly")
        {
            var chosen = RecurrenceEditor.Weekdays(rule);
            var row = new UniformGrid { Columns = 7 };
            foreach (var d in new[] { 1, 2, 3, 4, 5, 6, 0 })
            {
                var day = d;
                var b = Choice(DayNames[day][..3], chosen.Contains(day), on => Repeat(RecurrenceEditor.ToggleWeekday(Recurrence.Effective(Task!), day, on)), 46);
                b.Margin = new Thickness(0, 0, 2, 0);
                row.Children.Add(b);
            }
            panel.Children.Add(row);
            panel.Children.Add(K.Text("With no weekdays selected, repeat every chosen number of weeks from the task’s date.", "meta", "TextSecondary"));
        }
        if (type == "monthly" && !follows)
        {
            var mode = RecurrenceEditor.MonthlyMode(rule);
            panel.Children.Add(K.Text("Repeat on", "meta", "TextSecondary"));
            var modes = new[] { "day", "dates", "weekday" };
            panel.Children.Add(K.Combo(new[] { "Day of month", "Multiple dates", "Weekday of month" }, Array.IndexOf(modes, mode), i => Repeat(RecurrenceEditor.SetMonthlyMode(Recurrence.Effective(Task!), modes[i], Row.Due(Task!) ?? Today))));
            if (mode == "dates")
            {
                var days = Row.ListOf(rule["daysOfMonth"]).Select(n => Recurrence.Number(n, 1, 31)).Where(n => n is not null).Select(n => n!.Value).ToHashSet();
                var grid = new UniformGrid { Columns = 7 };
                for (var n = 1; n <= 31; n++)
                {
                    var day = n;
                    var b = Choice(n.ToString(CultureInfo.InvariantCulture), days.Contains(n), on =>
                    {
                        var now = Row.ListOf(Recurrence.Effective(Task!)["daysOfMonth"]).Select(x => Recurrence.Number(x, 1, 31)).Where(x => x is not null).Select(x => x!.Value).ToHashSet();
                        if (on) now.Add(day); else now.Remove(day);
                        Repeat(RecurrenceEditor.SetMonthDates(Recurrence.Effective(Task!), now));
                    }, 38);
                    b.Margin = new Thickness(0, 0, 2, 2);
                    grid.Children.Add(b);
                }
                panel.Children.Add(grid);
                panel.Children.Add(K.Text("Choose at least one date. Short months use their last day; dates landing on the same day count once.", "meta", "TextSecondary"));
            }
            else if (mode == "weekday")
            {
                var ordinals = new[] { 1, 2, 3, 4, 5, -1 };
                panel.Children.Add(K.Text("Which", "meta", "TextSecondary"));
                panel.Children.Add(K.Combo(ordinals.Select(o => Recurrence.Ordinals[o]), Math.Max(0, Array.IndexOf(ordinals, Recurrence.Number(rule["weekdayOrdinal"], -1, 5) ?? 1)), i => Repeat(RecurrenceEditor.SetOrdinal(Recurrence.Effective(Task!), ordinals[i]))));
                panel.Children.Add(K.Text("Weekday", "meta", "TextSecondary"));
                panel.Children.Add(K.Combo(DayNames, Recurrence.Number(rule["weekday"], 0, 6) ?? 0, i => Repeat(RecurrenceEditor.SetWeekday(Recurrence.Effective(Task!), i))));
            }
        }
        if (type == "yearly" && !follows)
        {
            panel.Children.Add(K.Text("Month", "meta", "TextSecondary"));
            panel.Children.Add(K.Combo(MonthNames, (Recurrence.Number(rule["monthOfYear"], 1, 12) ?? due.Month) - 1, i => Repeat(RecurrenceEditor.SetMonth(Recurrence.Effective(Task!), i + 1))));
        }
        if (type is "monthly" or "yearly" && !follows && rule.IsNull("weekdayOrdinal") && rule.IsNull("daysOfMonth"))
        {
            var day = new NumericUpDown { Minimum = 1, Maximum = 31, FormatString = "0", Value = Recurrence.Number(rule["dayOfMonth"], 1, 31) ?? due.Day, Width = 130, HorizontalAlignment = HorizontalAlignment.Left };
            day.ValueChanged += (_, e) => { if (e.NewValue is { } v) Repeat(RecurrenceEditor.SetDayOfMonth(Recurrence.Effective(Task!), (int)v)); };
            panel.Children.Add(K.Split(K.Text("Day of month", null), day));
        }

        // End date and occurrence limit.
        var hasEnd = rule.StrOr("endDate").Length > 0;
        var end = new ToggleSwitch { IsChecked = hasEnd, OnContent = null, OffContent = null };
        end.IsCheckedChanged += (_, _) =>
        {
            var current = Recurrence.Effective(Task!);
            if (end.IsChecked == true == (current.StrOr("endDate").Length > 0)) return;
            Repeat(RecurrenceEditor.SetEnd(current, end.IsChecked == true ? Row.Due(Task!) ?? Today : null));
        };
        panel.Children.Add(K.Split(K.Text("End date", null), end));
        if (hasEnd)
        {
            var picker = new CalendarDatePicker { SelectedDate = Civil.Parse(rule.Str("endDate")) is { } e0 ? Dt(e0) : null, HorizontalAlignment = HorizontalAlignment.Left };
            picker.SelectedDateChanged += (_, _) => { if (picker.SelectedDate is { } d) Repeat(RecurrenceEditor.SetEnd(Recurrence.Effective(Task!), DateOnly.FromDateTime(d))); };
            panel.Children.Add(picker);
        }
        var count = Recurrence.Number(rule["count"], 1, int.MaxValue);
        var limit = new ToggleSwitch { IsChecked = count is not null, OnContent = null, OffContent = null };
        limit.IsCheckedChanged += (_, _) =>
        {
            var current = Recurrence.Effective(Task!);
            if (limit.IsChecked == true == (Recurrence.Number(current["count"], 1, int.MaxValue) is not null)) return;
            Repeat(RecurrenceEditor.SetCount(current, limit.IsChecked == true ? 10 : null));
        };
        panel.Children.Add(K.Split(K.Text("Limit occurrences", null), limit));
        if (count is { } c)
        {
            var box = new NumericUpDown { Minimum = 1, Maximum = 999, FormatString = "0", Value = c, Width = 130, HorizontalAlignment = HorizontalAlignment.Left };
            box.ValueChanged += (_, e) => { if (e.NewValue is { } v) Repeat(RecurrenceEditor.SetCount(Recurrence.Effective(Task!), (int)v)); };
            panel.Children.Add(K.Split(K.Text($"{c} occurrences remaining", "note"), box));
        }
        panel.Children.Add(K.Text("Completing creates one next occurrence. Shorter months use their last day; months without a fifth chosen weekday are skipped. The occurrence limit includes this task.", "meta", "TextSecondary"));

        if (reading.Upcoming.Count > 0)
        {
            panel.Children.Add(K.Text("If completed today: " + reading.Upcoming[0].ToString("D", CultureInfo.CurrentCulture), "meta", "TextSecondary"));
            panel.Children.Add(K.Text("Upcoming occurrences", null, weight: Weight.SemiBold));
            for (var i = 0; i < reading.Upcoming.Count; i++)
                panel.Children.Add(K.Text($"{i + 1}. {reading.Upcoming[i].ToString("ddd d MMM yyyy", CultureInfo.CurrentCulture)}", "meta"));
            if (task.StrOr("due_time").Length > 0) panel.Children.Add(K.Text("Task time: " + Clock(task.StrOr("due_time")) + " · " + Host.ZoneId, "meta", "TextSecondary"));
        }
        else if (reading.Valid) panel.Children.Add(K.Text("No next occurrence within this rule’s limits.", "meta", "TextSecondary"));
        return panel;
    }

    // ---- Reminders ----

    Control ReminderEditor(JsonObject task, List<ReminderSpec> specs)
    {
        var panel = K.Stack(6);
        var hasPlan = Row.Due(task) is not null;
        if (specs.Count == 0) panel.Children.Add(K.Text("No reminders yet.", "note"));
        foreach (var spec in specs)
        {
            var captured = spec;
            var label = captured.LabelIn(Host.Zone) + (captured.Enabled ? "" : " (off)");
            var line = K.Split(K.Text(label, captured.Enabled ? null : "tertiary", wrap: true), K.IconBtn(FluentIcons.Common.Symbol.Dismiss, "Remove reminder", () => RemoveReminder(captured)));
            panel.Children.Add(line);
        }
        panel.Children.Add(K.Divider());
        panel.Children.Add(K.Text("Add a reminder", null, weight: Weight.SemiBold));
        if (!hasPlan) panel.Children.Add(K.Text("Give the task a date to remind relative to it, or choose an exact time below.", "meta", "TextSecondary"));
        var quick = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var (text, minutes) in new[] { ("At planned time", 0), ("5 min before", -5), ("10 min before", -10), ("30 min before", -30), ("1 hour before", -60), ("1 day before", -1440) })
        {
            var m = minutes;
            var b = K.Btn(text, () => AddReminder(ReminderSpec.Relative(m, m == 0 ? ReminderSpec.PlannedId : null)));
            b.IsEnabled = hasPlan; b.Margin = new Thickness(0, 0, 6, 6);
            quick.Children.Add(b);
        }
        panel.Children.Add(quick);
        panel.Children.Add(K.Text("At an exact time", "meta", "TextSecondary"));
        var date = new CalendarDatePicker { SelectedDate = Dt(Row.Due(task) ?? Today), HorizontalAlignment = HorizontalAlignment.Left };
        var time = new TimePicker { SelectedTime = new TimeSpan(9, 0, 0), MinuteIncrement = 5 };
        panel.Children.Add(K.Wrap(8, date, time));
        panel.Children.Add(K.Btn("Add at this time", () =>
        {
            if (date.SelectedDate is not { } d || time.SelectedTime is not { } t) return;
            var at = Civil.WallTime(DateOnly.FromDateTime(d), t.Hours, t.Minutes, Host.Zone);
            if (at is { } instant) AddReminder(ReminderSpec.Absolute(instant, null, Host.ZoneId));
        }, "quiet small"));
        return panel;
    }

    void AddReminder(ReminderSpec spec)
    {
        var task = Task;
        if (task is null) return;
        var copy = task.Clone();
        if (spec.Id == ReminderSpec.PlannedId)
        {
            // The planned-time reminder is a built-in row: turning it on is re-enabling it.
            if (!ReminderSpec.SetPlanned(true, copy)) { Shell.Toast?.Invoke("That reminder is already set."); return; }
        }
        else if (!ReminderSpec.Append(spec, copy)) { Shell.Toast?.Invoke("That reminder is already set, or the limit of " + ReminderSpec.Maximum + " is reached."); return; }
        _ = Actions.PatchAsync(task, new JsonObject { ["reminder_specs"] = copy["reminder_specs"]?.DeepClone() }, "Added reminder");
    }

    void RemoveReminder(ReminderSpec spec)
    {
        var task = Task;
        if (task is null) return;
        var copy = task.Clone();
        if (spec.Id == ReminderSpec.PlannedId) ReminderSpec.SetPlanned(false, copy);
        else
        {
            var rows = ReminderSpec.Rows(task).Where(r => ReminderSpec.FromRow(r)?.Id != spec.Id).ToList();
            var array = new JsonArray();
            foreach (var r in rows) array.Add(r?.DeepClone());
            copy["reminder_specs"] = array;
        }
        _ = Actions.PatchAsync(task, new JsonObject { ["reminder_specs"] = copy["reminder_specs"]?.DeepClone() }, "Removed reminder");
    }
}
