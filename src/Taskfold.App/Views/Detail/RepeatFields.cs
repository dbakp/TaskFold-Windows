using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Taskfold.App.Services;
using Taskfold.Core;

using Weight = Avalonia.Media.FontWeight;

namespace Taskfold.App.Views.Detail;

/// <summary>
/// The repeat controls (Swift <c>RecurrenceFields</c>) as a function of a task record: <c>live</c> returns the record as it is now and
/// <c>repeat</c> receives the fields a control changes. The inspector patches the task with them; the shared-task repeat sheet merges them into its draft.
/// </summary>
public static class RepeatFields
{
    static readonly string[] Frequencies = ["daily", "weekly", "monthly", "yearly", "custom"];
    static readonly string[] FrequencyNames = ["Daily", "Weekly", "Monthly", "Yearly", "Custom days"];
    static readonly string[] MonthNames = CultureInfo.InvariantCulture.DateTimeFormat.MonthNames.Take(12).ToArray();
    static readonly string[] DayNames = CultureInfo.InvariantCulture.DateTimeFormat.DayNames;

    static DateTime Dt(DateOnly d) => d.ToDateTime(TimeOnly.MinValue);

    static string Clock(string value)
    {
        var parts = value.Split(':');
        return parts.Length >= 2 && int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m)
            ? DateTime.Today.AddHours(h).AddMinutes(m).ToString("t", CultureInfo.CurrentCulture) : value;
    }

    static ToggleButton Choice(string text, bool on, Action<bool> changed, double width = 36)
    {
        var button = new ToggleButton { Content = text, IsChecked = on, Width = width, Padding = new Thickness(0, 5), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, FontSize = 12 };
        button.IsCheckedChanged += (_, _) => changed(button.IsChecked == true);
        return button;
    }
    public static Control Build(JsonObject task, Func<JsonObject> live, Action<JsonObject, string> repeat, DateOnly today, string zoneId, bool? habit = null, Action<bool>? setHabit = null)
    {
        void Repeat(JsonObject fields, string label = "Updated repeat") => repeat(fields, label);
        var panel = K.Stack(8);
        var recurring = task.Bool("is_recurring");
        var toggle = new ToggleSwitch { IsChecked = recurring, OnContent = null, OffContent = null };
        toggle.IsCheckedChanged += (_, _) =>
        {
            var current = live();
            if (toggle.IsChecked == current.Bool("is_recurring")) return;
            Repeat(toggle.IsChecked == true ? RecurrenceEditor.Enable(current, today) : RecurrenceEditor.Disable(current), toggle.IsChecked == true ? "Repeat on" : "Repeat off");
        };
        panel.Children.Add(K.Split(K.Text("Repeat task", null), toggle));
        if (!recurring) return panel;

        // The Mac's "Track as habit" switch (only for a saved repeating task that is, or could be, a habit).
        if (habit is { } tracked && setHabit is not null)
        {
            var track = new ToggleSwitch { IsChecked = tracked, OnContent = null, OffContent = null, Name = "TrackHabit" };
            track.IsCheckedChanged += (_, _) => setHabit(track.IsChecked == true);   // no comparison with the state at build time: the editor stays open across toggles
            panel.Children.Add(K.Split(K.Text("Track as habit", null), track));
            panel.Children.Add(K.Text("Shows streaks and a history in Habits. The task keeps repeating as usual.", "meta", "TextSecondary"));
        }

        var rule = Recurrence.Effective(task);
        var type = rule.StrOr("type");
        var due = Row.Due(task) ?? today;
        var reading = RecurrenceEditor.Reading(task, today);
        var summary = K.Text(reading.Summary, null, reading.Valid ? "TextPrimary" : "Crimson", Weight.Medium);
        panel.Children.Add(summary);
        if (!reading.Valid) panel.Children.Add(K.Text("This repeat rule is not one every Taskfold app can follow. Change any setting below to replace it.", "meta", "Crimson"));

        panel.Children.Add(K.Text("Frequency", "meta", "TextSecondary"));
        panel.Children.Add(K.Combo(FrequencyNames, Math.Max(0, Array.IndexOf(Frequencies, type)), i => Repeat(RecurrenceEditor.SetType(Recurrence.Effective(live()), Frequencies[i], Row.Due(live()) ?? today))));

        var interval = new NumericUpDown { Minimum = 1, Maximum = 365, FormatString = "0", Value = RecurrenceEditor.Interval(rule), Width = 130, HorizontalAlignment = HorizontalAlignment.Left };
        interval.ValueChanged += (_, e) => { if (e.NewValue is { } v && (int)v != RecurrenceEditor.Interval(Recurrence.Effective(live()))) Repeat(RecurrenceEditor.SetInterval(Recurrence.Effective(live()), (int)v)); };
        panel.Children.Add(K.Split(K.Text($"Every {RecurrenceEditor.Interval(rule)} {RecurrenceEditor.Unit(rule)}", null), interval));

        var fromCompletion = Row.FlagOf(rule["fromCompletion"]);
        var from = new CheckBox { Content = "Repeat from completion", IsChecked = fromCompletion };
        from.IsCheckedChanged += (_, _) => { if (from.IsChecked == true != Row.FlagOf(Recurrence.Effective(live())["fromCompletion"])) Repeat(RecurrenceEditor.SetFromCompletion(Recurrence.Effective(live()), from.IsChecked == true)); };
        panel.Children.Add(from);
        panel.Children.Add(K.Text(fromCompletion ? "Wait the full interval from completion, then use the next chosen weekday or calendar day." : "Keep the planned rhythm. Missed dates are skipped when you complete the task late.", "meta", "TextSecondary"));

        var follows = RecurrenceEditor.FollowsCompletionDay(rule);
        if (fromCompletion && type is "monthly" or "yearly")
        {
            var follow = new CheckBox { Content = "Use completion calendar day", IsChecked = follows };
            follow.IsCheckedChanged += (_, _) => Repeat(RecurrenceEditor.SetFollowsCompletionDay(Recurrence.Effective(live()), follow.IsChecked == true, Row.Due(live()) ?? today));
            panel.Children.Add(follow);
        }

        if (type == "weekly")
        {
            var chosen = RecurrenceEditor.Weekdays(rule);
            var row = new UniformGrid { Columns = 7 };
            foreach (var d in new[] { 1, 2, 3, 4, 5, 6, 0 })
            {
                var day = d;
                var b = Choice(DayNames[day][..3], chosen.Contains(day), on => Repeat(RecurrenceEditor.ToggleWeekday(Recurrence.Effective(live()), day, on)), double.NaN);   // the seven share the row, so it fits any picker width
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
            panel.Children.Add(K.Combo(new[] { "Day of month", "Multiple dates", "Weekday of month" }, Array.IndexOf(modes, mode), i => Repeat(RecurrenceEditor.SetMonthlyMode(Recurrence.Effective(live()), modes[i], Row.Due(live()) ?? today))));
            if (mode == "dates")
            {
                var days = Row.ListOf(rule["daysOfMonth"]).Select(n => Recurrence.Number(n, 1, 31)).Where(n => n is not null).Select(n => n!.Value).ToHashSet();
                var grid = new UniformGrid { Columns = 7 };
                for (var n = 1; n <= 31; n++)
                {
                    var day = n;
                    var b = Choice(n.ToString(CultureInfo.InvariantCulture), days.Contains(n), on =>
                    {
                        var now = Row.ListOf(Recurrence.Effective(live())["daysOfMonth"]).Select(x => Recurrence.Number(x, 1, 31)).Where(x => x is not null).Select(x => x!.Value).ToHashSet();
                        if (on) now.Add(day); else now.Remove(day);
                        Repeat(RecurrenceEditor.SetMonthDates(Recurrence.Effective(live()), now));
                    }, double.NaN);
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
                panel.Children.Add(K.Combo(ordinals.Select(o => Recurrence.Ordinals[o]), Math.Max(0, Array.IndexOf(ordinals, Recurrence.Number(rule["weekdayOrdinal"], -1, 5) ?? 1)), i => Repeat(RecurrenceEditor.SetOrdinal(Recurrence.Effective(live()), ordinals[i]))));
                panel.Children.Add(K.Text("Weekday", "meta", "TextSecondary"));
                panel.Children.Add(K.Combo(DayNames, Recurrence.Number(rule["weekday"], 0, 6) ?? 0, i => Repeat(RecurrenceEditor.SetWeekday(Recurrence.Effective(live()), i))));
            }
        }
        if (type == "yearly" && !follows)
        {
            panel.Children.Add(K.Text("Month", "meta", "TextSecondary"));
            panel.Children.Add(K.Combo(MonthNames, (Recurrence.Number(rule["monthOfYear"], 1, 12) ?? due.Month) - 1, i => Repeat(RecurrenceEditor.SetMonth(Recurrence.Effective(live()), i + 1))));
        }
        if (type is "monthly" or "yearly" && !follows && rule.IsNull("weekdayOrdinal") && rule.IsNull("daysOfMonth"))
        {
            var day = new NumericUpDown { Minimum = 1, Maximum = 31, FormatString = "0", Value = Recurrence.Number(rule["dayOfMonth"], 1, 31) ?? due.Day, Width = 130, HorizontalAlignment = HorizontalAlignment.Left };
            day.ValueChanged += (_, e) => { if (e.NewValue is { } v && (int)v != (Recurrence.Number(Recurrence.Effective(live())["dayOfMonth"], 1, 31) ?? due.Day)) Repeat(RecurrenceEditor.SetDayOfMonth(Recurrence.Effective(live()), (int)v)); };
            panel.Children.Add(K.Split(K.Text("Day of month", null), day));
        }

        // End date and occurrence limit.
        var hasEnd = rule.StrOr("endDate").Length > 0;
        var end = new ToggleSwitch { IsChecked = hasEnd, OnContent = null, OffContent = null };
        end.IsCheckedChanged += (_, _) =>
        {
            var current = Recurrence.Effective(live());
            if (end.IsChecked == true == (current.StrOr("endDate").Length > 0)) return;
            Repeat(RecurrenceEditor.SetEnd(current, end.IsChecked == true ? Row.Due(live()) ?? today : null));
        };
        panel.Children.Add(K.Split(K.Text("End date", null), end));
        if (hasEnd)
        {
            var picker = new CalendarDatePicker { SelectedDate = Civil.Parse(rule.Str("endDate")) is { } e0 ? Dt(e0) : null, HorizontalAlignment = HorizontalAlignment.Left };
            picker.SelectedDateChanged += (_, _) => { if (picker.SelectedDate is { } d && DateOnly.FromDateTime(d) != Civil.Parse(Recurrence.Effective(live()).Str("endDate"))) Repeat(RecurrenceEditor.SetEnd(Recurrence.Effective(live()), DateOnly.FromDateTime(d))); };
            panel.Children.Add(picker);
        }
        var count = Recurrence.Number(rule["count"], 1, int.MaxValue);
        var limit = new ToggleSwitch { IsChecked = count is not null, OnContent = null, OffContent = null };
        limit.IsCheckedChanged += (_, _) =>
        {
            var current = Recurrence.Effective(live());
            if (limit.IsChecked == true == (Recurrence.Number(current["count"], 1, int.MaxValue) is not null)) return;
            Repeat(RecurrenceEditor.SetCount(current, limit.IsChecked == true ? 10 : null));
        };
        limit.Margin = new Thickness(8, 0, 0, 0);
        panel.Children.Add(K.Split(K.Text("Limit occurrences", null), limit));
        if (count is { } c)
        {
            var box = new NumericUpDown { Minimum = 1, Maximum = 999, FormatString = "0", Value = c, Width = 130, HorizontalAlignment = HorizontalAlignment.Left };
            box.ValueChanged += (_, e) => { if (e.NewValue is { } v && (int)v != Recurrence.Number(Recurrence.Effective(live())["count"], 1, int.MaxValue)) Repeat(RecurrenceEditor.SetCount(Recurrence.Effective(live()), (int)v)); };
            panel.Children.Add(K.Split(K.Text($"{c} occurrences remaining", "note"), box));
        }
        panel.Children.Add(K.Text("Completing creates one next occurrence. Shorter months use their last day; months without a fifth chosen weekday are skipped. The occurrence limit includes this task.", "meta", "TextSecondary"));

        if (reading.Upcoming.Count > 0)
        {
            panel.Children.Add(K.Text("If completed today: " + reading.Upcoming[0].ToString("D", CultureInfo.CurrentCulture), "meta", "TextSecondary"));
            panel.Children.Add(K.Text("Upcoming occurrences", null, weight: Weight.SemiBold));
            for (var i = 0; i < reading.Upcoming.Count; i++)
                panel.Children.Add(K.Text($"{i + 1}. {reading.Upcoming[i].ToString("ddd d MMM yyyy", CultureInfo.CurrentCulture)}", "meta"));
            if (task.StrOr("due_time").Length > 0) panel.Children.Add(K.Text("Task time: " + Clock(task.StrOr("due_time")) + " · " + zoneId, "meta", "TextSecondary"));
        }
        else if (reading.Valid) panel.Children.Add(K.Text("No next occurrence within this rule’s limits.", "meta", "TextSecondary"));
        return panel;
    }
}
