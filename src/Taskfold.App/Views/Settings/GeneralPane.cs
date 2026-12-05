using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Taskfold.App.Platform;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Settings;

/// <summary>Device preference: which weekday calendars start on. Stored in settings.json as <c>firstWeekday</c>.</summary>
public static class WeekStart
{
    public const string Key = "firstWeekday";

    /// <summary>The weekday the calendar starts on: the chosen one, or Monday/Sunday following the system culture.</summary>
    public static DayOfWeek Get(AppSettings settings) => settings.String(Key, "auto") switch
    {
        "sunday" => DayOfWeek.Sunday, "monday" => DayOfWeek.Monday, "saturday" => DayOfWeek.Saturday,
        _ => CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek,
    };
}

/// <summary>Settings ▸ General.</summary>
public static class GeneralPane
{
    static AppHost Host => AppHost.Current;

    public static Control Build(Action rebuild)
    {
        var host = Host;
        var settings = host.Settings;
        var open = host.Mode != AccountMode.SignedOut;

        var startViews = new List<(string, string)>
        {
            ("Today", "today"), ("Inbox", "inbox"), ("Upcoming", "upcoming"), ("All tasks", "all"), ("Completed", "completed"), ("Calendar", "calendar"),
        };
        startViews.AddRange(OrganizationOrder.Sorted(host.Rows("projects").Where(p => !p.Bool("is_archived"))).Select(p => (p.StrOr("name"), "project:" + p.Id())));
        startViews.AddRange(host.Rows("labels").OrderBy(l => l.StrOr("name"), StringComparer.CurrentCultureIgnoreCase).Select(l => ("#" + l.StrOr("name"), "label:" + l.Id())));

        var basics = Ui.Card(
            Ui.Row("Start view", "Where Taskfold opens.", Ui.Combo(startViews, settings.String(AppSettings.DefaultView, "today"), v => settings.Set(AppSettings.DefaultView, v), 180)),
            Ui.Row("Play sound on completion", null, Ui.Switch(settings.Bool(AppSettings.PlayCompletionSound, true), v => settings.Set(AppSettings.PlayCompletionSound, v))),
            Ui.Row("First day of the week", "Calendars and the week view start here.", Ui.Combo(
                [("Follow Windows", "auto"), ("Monday", "monday"), ("Sunday", "sunday"), ("Saturday", "saturday")], settings.String(WeekStart.Key, "auto"), v => settings.Set(WeekStart.Key, v), 160)));

        var system = Ui.Card(
            QuickAddRow(settings),
            Ui.Row("Show in the notification area", "Keeps Taskfold in the tray when you close the window.", Ui.Switch(settings.Bool(AppSettings.ShowInTray, true), v => settings.Set(AppSettings.ShowInTray, v))),
            Ui.Row("Show the current task in the tray tooltip", null, Ui.Switch(settings.Bool(AppSettings.ShowTrayTitle, TrayTitle.ShowTaskByDefault), v => settings.Set(AppSettings.ShowTrayTitle, v))),
            OpenAtLoginRow(settings));

        var page = new List<Control?> { basics, system };
        if (open) { page.Add(Ui.Heading("Working hours")); page.Add(WorkingHoursCard()); page.Add(Ui.Heading("Date words")); page.Add(DateWordsCard()); }
        else page.Add(Ui.Note("Open a workspace to change working hours and date preferences."));
        page.Add(new CalendarsSection()); // device-local: works signed out too
        page.Add(Ui.Card(Ui.ActionRow("Show Starter Project", () => Shell.Run("help.starter"), enabled: open)));
        return Ui.Page(page.ToArray());
    }

    // ---- Quick add shortcut ----

    static Control QuickAddRow(AppSettings settings)
    {
        QuickAddShortcut? Current() => settings.Has(AppSettings.QuickAddShortcut) ? QuickAddShortcutStore.FromJson(settings.Node(AppSettings.QuickAddShortcut)) : QuickAddShortcut.Default;
        var message = Ui.Note("");
        message.IsVisible = false;
        var recorder = new Button { MinWidth = 120, HorizontalContentAlignment = HorizontalAlignment.Center, Focusable = true };
        recorder.Classes.Add("quiet");
        var recording = false;
        void Show() { recorder.Content = recording ? "Press a shortcut…" : Current()?.DisplayString ?? "Not set"; }
        void Save(QuickAddShortcut? shortcut) { settings.Set(AppSettings.QuickAddShortcut, QuickAddShortcutStore.ToJson(shortcut)); Show(); }
        recorder.Click += (_, _) => { recording = true; message.IsVisible = false; Show(); recorder.Focus(); };
        recorder.LostFocus += (_, _) => { if (recording) { recording = false; Show(); } };
        recorder.KeyDown += (_, e) =>
        {
            if (!recording) return;
            e.Handled = true;
            if (e.Key == Key.Escape) { recording = false; Show(); return; }
            if (!AvaloniaShortcutMapper.TryFromKeyEvent(e.Key, e.KeyModifiers, out var shortcut)) return;
            if (shortcut.Problem is { } problem) { message.Text = problem.Message; message.IsVisible = true; return; }
            recording = false; message.IsVisible = false; Save(shortcut);
        };
        Show();
        var clear = Ui.Action("Clear", () => Save(null), "link");
        var reset = Ui.Action("Reset to " + QuickAddShortcut.Default.DisplayString, () => { message.IsVisible = false; Save(QuickAddShortcut.Default); }, "link");
        var controls = new StackPanel { Spacing = 8, Children = { new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children = { recorder, clear, reset } }, message } };
        return Combine(Ui.Row("Quick Add from anywhere", "A shortcut that opens a small capture window over any app."), controls);
    }

    static Control Combine(Grid row, Control below)
    {
        var stack = new StackPanel { Children = { row } };
        below.Margin = new Thickness(14, 0, 14, 12);
        stack.Children.Add(below);
        return stack;
    }

    // ---- Open at login ----

    static Control OpenAtLoginRow(AppSettings settings)
    {
        var note = Ui.Note("");
        var startup = PlatformServices.CreateStartupRegistration();
        var exe = PlatformServices.ExecutablePath;
        var on = settings.Bool(AppSettings.OpenAtLogin, false);
        string Status(bool enabled)
        {
            if (!OperatingSystem.IsWindows()) return "Available on Windows.";
            if (enabled && !startup.IsApprovedByUser) return "Windows has turned this off in Task Manager ▸ Startup apps. Turn it back on there, or switch this off and on again.";
            return enabled ? "Taskfold starts quietly in the tray when you sign in to Windows." : "";
        }
        note.Text = Status(on); note.IsVisible = note.Text.Length > 0;
        var toggle = Ui.Switch(on, v =>
        {
            try
            {
                if (v && exe is not null) startup.Enable(exe); else if (!v) startup.Disable();
                settings.Set(AppSettings.OpenAtLogin, v);
                note.Text = Status(v);
            }
            catch (Exception e) { note.Text = "Could not change this: " + e.Message; }
            note.IsVisible = note.Text.Length > 0;
        });
        var row = Ui.Row("Open at login", null, toggle);
        note.Margin = new Thickness(14, -6, 14, 10);
        return new StackPanel { Children = { row, note } };
    }

    // ---- Working hours ----

    static string Time(int minutes) => $"{minutes / 60:00}:{minutes % 60:00}";

    static Control WorkingHoursCard()
    {
        var host = Host;
        var row = host.Find("view_preferences", PreferenceEdits.PlannerRecord);
        var hours = PreferenceEdits.ReadWorkingHours(row);
        if (hours is null) return Ui.Card(Ui.Body(Ui.Text("These working hours are unsupported. Update Taskfold before changing them.", "note")));
        var start = hours.Start; var end = hours.End; var days = hours.Weekdays.ToHashSet();
        var error = Ui.Text("End must be later than start.", "note"); error.IsVisible = false; error.Res(TextBlock.ForegroundProperty, "Danger");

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
            var box = new ToggleButton { Content = names[d - 1], IsChecked = days.Contains(d), Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(10, 5), CornerRadius = new CornerRadius(8) }.Accented();
            box.IsCheckedChanged += (_, _) => { if (box.IsChecked == true) days.Add(d); else days.Remove(d); Save(); };
            dayRow.Children.Add(box);
        }
        return Ui.Card(
            Ui.Row("Start", null, startBox), Ui.Row("End", null, endBox),
            Ui.Body(new StackPanel { Spacing = 6, Children = { dayRow, error, Ui.Note("Working hours sync across devices and use each device’s local clock.") } }));
    }

    static Control DateWordsCard()
    {
        var host = Host;
        var words = PreferenceEdits.ReadDateWords(host.Find("view_preferences", DatePhrasePreferences.RecordId));
        if (words is null) return Ui.Card(Ui.Body(Ui.Text("These date preferences are unsupported. Update Taskfold before changing them.", "note")));
        IEnumerable<(string, string)> Days() => Enumerable.Range(1, 7).Select(d => (PreferenceEdits.WeekdayName(d), d.ToString(CultureInfo.InvariantCulture)));
        void Save(string field, string value)
        {
            var row = PreferenceEdits.DateWordsRow(host.Find("view_preferences", DatePhrasePreferences.RecordId), host.UserId, field, int.Parse(value, CultureInfo.InvariantCulture));
            if (row is not null) _ = TaskActions.Current.SaveRowAsync("view_preferences", row);
        }
        var saved = host.Mode == AccountMode.Local ? "Saved in this local workspace." : "Saved to your account and synced across devices.";
        return Ui.Card(
            Ui.Row("Next week means", null, Ui.Combo(Days(), words.NextWeek.ToString(CultureInfo.InvariantCulture), v => Save("next_week", v), 140)),
            Ui.Row("Weekend starts", null, Ui.Combo(Days(), words.Weekend.ToString(CultureInfo.InvariantCulture), v => Save("weekend", v), 140)),
            Ui.Body(new StackPanel { Spacing = 4, Children = { Ui.Note("Next week chooses the next future occurrence. This weekend includes today if it is your chosen day; next weekend skips one occurrence. These choices apply to quick entry, rescheduling and relative filters. Existing task dates stay fixed."), Ui.Note(saved) } }));
    }
}
