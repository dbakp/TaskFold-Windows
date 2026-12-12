using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Settings ▸ Planning: working hours and the meaning of "next week" and "weekend". Both are saved with the workspace.</summary>
public static class PlanningPane
{
    static AppHost Host => AppHost.Current;

    public static Control Build()
    {
        if (Host.Mode == AccountMode.SignedOut)
            return Ui.TitledPage("Planning", Ui.Card(Ui.Body(Ui.Note("Open a workspace to change working hours and date words."))));
        return Ui.TitledPage("Planning", Ui.Heading("Working hours"), WorkingHoursCard(), Ui.Heading("Date words"), DateWordsCard(), Ui.Heading("Holidays"), HolidaysCard());
    }

    /// <summary>The country a new "Skip holidays" reminder starts from, and what it does on a holiday. Device preferences (Mac: Settings, Planning, Holidays).</summary>
    static Control HolidaysCard()
    {
        var settings = Host.Settings;
        var defaults = HolidayServices.Defaults(settings);
        var countries = new System.Collections.Generic.List<(string, string)> { ("None", "") };
        var known = HolidayServices.Countries();
        countries.AddRange(known.Select(c => (c.Name, c.Code)));
        if (defaults.Country.Length > 0 && known.All(c => c.Code != defaults.Country)) countries.Add((defaults.Name.Length > 0 ? defaults.Name : defaults.Country, defaults.Country));
        return Ui.Card(
            Ui.Row("Country", "Public holidays for new reminders that skip holidays. Only the country and year are sent to the holiday service.",
                Ui.Combo(countries, defaults.Country, code =>
                {
                    settings.Set(HolidayDefaults.CountryKey, code);
                    settings.Set(HolidayDefaults.NameKey, countries.FirstOrDefault(c => c.Item2 == code).Item1 is { } name && code.Length > 0 ? name : "");
                }, 220)),
            Ui.Row("On a holiday", "What a reminder does when one of its alerts falls on a holiday.",
                Ui.Combo([("Skip alert", "skip"), ("Move to next available day", "next-day")], HolidayDefaults.Key(defaults.Mode), v => settings.Set(HolidayDefaults.ModeKey, v), 220)),
            Ui.Row("Also avoid Saturday and Sunday", "Treat weekends like holidays for these reminders.", Ui.Switch(defaults.Weekends, v => settings.Set(HolidayDefaults.WeekendsKey, v))),
            Ui.Body(Ui.Note("Turn on Skip holidays in a repeating reminder, or review its dates there. Holiday dates are saved with the reminder and work offline; later years load when you are online.")));
    }

    static string Time(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}";

    static Control WorkingHoursCard()
    {
        var host = Host;
        var row = host.Find("view_preferences", PreferenceEdits.PlannerRecord);
        var hours = PreferenceEdits.ReadWorkingHours(row);
        if (hours is null) return Ui.Card(Ui.Body(Ui.Note("These working hours are unsupported. Update Taskfold before changing them.")));
        var start = hours.Start; var end = hours.End; var days = hours.Weekdays.ToHashSet();
        var error = Ui.Note("End must be later than start."); error.IsVisible = false; error.Res(TextBlock.ForegroundProperty, "Danger");

        void Save()
        {
            error.IsVisible = start >= end;
            if (start >= end || days.Count == 0) return;
            var current = host.Find("view_preferences", PreferenceEdits.PlannerRecord);
            if (PreferenceEdits.WorkingHoursRow(current, host.UserId, new WorkingHours(start, end, days)) is { } next)
                _ = TaskActions.Current.SaveRowAsync("view_preferences", next);
        }
        IEnumerable<(string, string)> Options(int from, int to, int keep) => Enumerable.Range(0, 97).Select(i => i * 15).Where(m => m >= from && m <= to || m == keep).Distinct().OrderBy(m => m).Select(m => (Time(m), m.ToString(CultureInfo.InvariantCulture)));
        var startBox = Ui.Combo(Options(0, 1425, start), start.ToString(CultureInfo.InvariantCulture), v => { start = int.Parse(v, CultureInfo.InvariantCulture); Save(); }, 100);
        var endBox = Ui.Combo(Options(15, 1440, end), end.ToString(CultureInfo.InvariantCulture), v => { end = int.Parse(v, CultureInfo.InvariantCulture); Save(); }, 100);

        var dayRow = new WrapPanel { Orientation = Orientation.Horizontal };
        var names = CultureInfo.CurrentCulture.DateTimeFormat.AbbreviatedDayNames;
        foreach (var d in new[] { 2, 3, 4, 5, 6, 7, 1 })
        {
            var box = new ToggleButton { Content = names[d - 1], IsChecked = days.Contains(d), Margin = new Avalonia.Thickness(0, 0, 6, 6), Padding = new Avalonia.Thickness(10, 5), CornerRadius = new Avalonia.CornerRadius(8) }.Accented();
            box.IsCheckedChanged += (_, _) => { if (box.IsChecked == true) days.Add(d); else days.Remove(d); Save(); };
            dayRow.Children.Add(box);
        }
        return Ui.Card(
            Ui.Row("Start", "Your working day begins.", startBox),
            Ui.Row("End", "Your working day ends.", endBox),
            Ui.Body(new StackPanel { Spacing = 6, Children = { dayRow, error, Ui.Note("Working hours sync across devices and use each device’s local clock.") } }));
    }

    static Control DateWordsCard()
    {
        var host = Host;
        var words = PreferenceEdits.ReadDateWords(host.Find("view_preferences", DatePhrasePreferences.RecordId));
        if (words is null) return Ui.Card(Ui.Body(Ui.Note("These date words are unsupported. Update Taskfold before changing them.")));
        IEnumerable<(string, string)> Days() => Enumerable.Range(1, 7).Select(d => (PreferenceEdits.WeekdayName(d), d.ToString(CultureInfo.InvariantCulture)));
        void Save(string field, string value)
        {
            var row = PreferenceEdits.DateWordsRow(host.Find("view_preferences", DatePhrasePreferences.RecordId), host.UserId, field, int.Parse(value, CultureInfo.InvariantCulture));
            if (row is not null) _ = TaskActions.Current.SaveRowAsync("view_preferences", row);
        }
        var saved = host.Mode == AccountMode.Local ? "Saved in this local workspace." : "Saved to your account and synced across devices.";
        return Ui.Card(
            Ui.Row("Next week means", "The weekday that “next week” points to.", Ui.Combo(Days(), words.NextWeek.ToString(CultureInfo.InvariantCulture), v => Save("next_week", v), 140)),
            Ui.Row("Weekend starts", "The weekday that “weekend” points to.", Ui.Combo(Days(), words.Weekend.ToString(CultureInfo.InvariantCulture), v => Save("weekend", v), 140)),
            Ui.Body(new StackPanel { Spacing = 4, Children = { Ui.Note("Used by Quick Add, rescheduling and filters. Existing task dates stay as they are."), Ui.Note(saved) } }));
    }
}
