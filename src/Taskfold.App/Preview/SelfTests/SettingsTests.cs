using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Taskfold.App.Models;
using Taskfold.App.Services;
using Taskfold.App.Views;
using Taskfold.App.Views.Daily;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Every Settings tab, and that each preference is written where it belongs (AppSettings on the device, synced rows for the account) and takes effect.</summary>
internal static class SettingsTests
{
    public static void Run()
    {
        Group("settings", Tabs);
        Group("settings", General);
        Group("settings", Desktop);
        Group("settings", Planning);
        Group("settings", Reminders);
        Group("settings", Appearance);
        Group("settings", LocalAccount);
        Group("settings", EmptyWorkspace);
    }

    /// <summary>The smallest layout block that holds the row title and a control of the wanted kind.</summary>
    static T? InRow<T>(Visual root, string title) where T : class
        => All<Grid>(root).Where(g => All<TextBlock>(g).Any(t => t.Text == title) && All<T>(g).Any())
            .OrderBy(g => g.GetVisualDescendants().Count()).Select(g => All<T>(g).First()).FirstOrDefault();

    static void Pick(ComboBox box, string label)
    {
        var items = box.ItemsSource!.Cast<string>().ToList();
        var index = items.IndexOf(label);
        Check(index >= 0, "the choice \"" + label + "\" is offered (" + string.Join(", ", items.Take(12)) + ")");
        if (index >= 0) { box.SelectedIndex = index; Pump(); }
    }

    static (SettingsView View, Window Window) Open(SettingsTab tab)
    {
        var view = new SettingsView(tab);
        var window = Show(view, 700, 760);
        Pump(6);
        return (view, window);
    }

    static void Tabs()
    {
        Filled(Fixtures.AddDaily);
        foreach (SettingsTab tab in Enum.GetValues<SettingsTab>())
        {
            var (view, window) = Open(tab);
            Check(view.Tab == tab && Texts(view).Count() > 3, $"the {tab} tab constructs with content");
            Close(window);
        }
        var (v, w) = Open(SettingsTab.General);
        var nav = First<ListBox>(v, l => Avalonia.Automation.AutomationProperties.GetName(l) == "Settings pages");
        Check(nav is not null && nav.ItemCount == SettingsView.Pages.Length, "the sidebar is a list of every settings page");
        foreach (var page in SettingsView.Pages)
        {
            Check(nav is not null && nav.ItemsSource!.Cast<SettingsView.Page>().Any(p => p.Title == page.Title), $"the sidebar lists {page.Title}");
            if (nav is null) continue;
            nav.SelectedItem = page; Pump();
            Check(v.Tab == page.Tab && All<TextBlock>(v).Any(t => t.Classes.Contains("contentTitle") && t.Text == page.Title),$"choosing {page.Title} opens that page under its title");
        }
        Check(string.Join(",", SettingsView.Pages.Select(p => p.Title)) == "General,Appearance,Desktop,Planning,Reminders,Calendars,Account,Data,Privacy,Agents,About", "the pages come in the planned order");
        Close(w);
        NoThrow("About view constructs", () => { var a = new AboutView(); var win = Show(a); Pump(); Close(win); });
        About();
        NoThrow("SettingsWindow opens, reselects and closes", () =>
        {
            SettingsWindow.Open(SettingsTab.Appearance); Pump();
            var win = SettingsWindow.Instance;
            Check(win is not null && win.View.Tab == SettingsTab.Appearance, "SettingsWindow.Open shows the requested tab");
            SettingsWindow.Open(SettingsTab.Privacy); Pump();
            Check(SettingsWindow.Instance == win && win!.View.Tab == SettingsTab.Privacy, "opening again reuses the window");
            win!.Close(); Pump();
            Check(SettingsWindow.Instance is null, "closing clears the instance");
        });
    }

    sealed class FakeChecker(UpdateInfo? result) : IUpdateChecker
    {
        public int Calls;
        public System.Threading.Tasks.Task<UpdateInfo?> CheckAsync(System.Threading.CancellationToken ct) { Calls++; return System.Threading.Tasks.Task.FromResult(result); }
    }

    static void About()
    {
        Check(AboutView.ReleasesUrl == "https://github.com/dbakp/TaskFold-Windows/releases", "the release link points at the Windows repository");
        Check(!AboutView.ReleasesUrl.Contains("MacOS", StringComparison.OrdinalIgnoreCase) && !AboutView.HelpUrl.Contains("MacOS", StringComparison.OrdinalIgnoreCase), "no About link points at the Mac repository");
        Check(Licences.All.Any(l => l.Package.StartsWith("Avalonia")) && Licences.All.All(l => l.Licence.Length > 0), "the licence list names Avalonia and every entry has a licence");
        var saved = UpdateCheckers.Current;
        try
        {
            UpdateCheckers.Current = null;
            var view = new AboutView(embedded: true); var win = Show(view); Pump();
            Check(Texts(view).Any(t => t.Contains(AboutView.Version)), "About shows the assembly version");
            var button = First<Button>(view, b => b.Content as string == "Check for updates") ?? All<Button>(view).FirstOrDefault(b => Texts(b).Contains("Check for updates"));
            Check(button is not null, "About has a Check for updates button");
            button?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); Pump();
            Check(Texts(view).Any(t => t.Contains("aren\u2019t available")), "with no checker the button explains updates are unavailable");
            var fake = new FakeChecker(null); UpdateCheckers.Current = fake;
            button?.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Check(Until(() => fake.Calls == 1 && Texts(view).Any(t => t.Contains("up to date"))), "a fake checker reporting nothing shows up to date");
            Close(win);
        }
        finally { UpdateCheckers.Current = saved; }
    }

    static void General()
    {
        var host = Filled(Fixtures.AddDaily);
        var settings = host.Settings;
        var (view, window) = Open(SettingsTab.General);

        Pick(InRow<ComboBox>(view, "Start view")!, "Inbox");
        Check(settings.String(AppSettings.DefaultView, "") == "inbox", "Start view is stored in AppSettings");
        Check(host.Rows("view_preferences").All(r => !r.ToJsonString().Contains("defaultView")), "and not in a synced row");
        var main = Main(host);
        Check(First<WorkspaceView>(main)!.Model.Section.Scope?.PreferenceKey == "inbox", "a fresh window opens on the chosen start view, whatever section was last used");
        Close(main);

        Pick(InRow<ComboBox>(view, "First day of the week")!, "Sunday");
        Check(settings.String(WeekStart.Key, "") == "sunday" && WeekStart.Get(settings) == DayOfWeek.Sunday, "First day of the week is stored and read back");

        var sound = InRow<ToggleSwitch>(view, "Play sound on completion")!;
        sound.IsChecked = false; Pump();
        Check(!settings.Bool(AppSettings.PlayCompletionSound, true), "the completion sound switch is stored");
        // The starter project action.
        var starter = ButtonNamed(view, "Show starter project");
        Check(starter is not null, "General offers Show starter project");
        Close(window);
    }

    static void Desktop()
    {
        var host = Filled(Fixtures.AddDaily);
        var settings = host.Settings;
        var (view, window) = Open(SettingsTab.Desktop);
        var tray = InRow<ToggleSwitch>(view, "Show in the notification area")!;
        tray.IsChecked = false; Pump();
        Check(!settings.Bool(AppSettings.ShowInTray, true), "the tray switch is stored");
        var tooltip = InRow<ToggleSwitch>(view, "Show the current task in the tray tooltip");
        Check(tooltip is not null, "Desktop offers the tray tooltip switch");
        Check(InRow<ToggleSwitch>(view, "Open at sign-in") is not null, "Desktop offers Open at sign-in");
        Check(ButtonNamed(view, "Clear") is not null && ButtonNamed(view, "Reset") is not null, "the Quick Add shortcut can be cleared or reset");
        Close(window);
    }

    static void Planning()
    {
        var host = Filled(Fixtures.AddDaily);
        var settings = host.Settings;
        var (view, window) = Open(SettingsTab.Planning);

        // Working hours go to the synced planner row, not to AppSettings.
        Pick(InRow<ComboBox>(view, "Start")!, "08:00");
        Pick(InRow<ComboBox>(view, "End")!, "18:30");
        Check(Until(() => DailyServices.Hours(host) is { } h && h.Start == 480 && h.End == 1110), "working hours are written to the planner row (" + DailyServices.Hours(host)?.Start + "-" + DailyServices.Hours(host)?.End + ")");
        Check(!settings.Has("working_hours") && !settings.Has("workingHours"), "and not to AppSettings");
        Check(host.Find("view_preferences", "planner")?["productivity_goals"] is null && host.Find("view_preferences", "insights")?["productivity_goals"] is not null, "goals stay in their own insights row, apart from the hours");
        var ring = DailyServices.Ring(host);
        Check(ring.Segments is not null, "the day ring reads the new hours");
        var endBox = InRow<ComboBox>(view, "End")!;
        Pick(InRow<ComboBox>(view, "Start")!, "19:00");
        Check(HasText(view, "End must be later than start."), "an end before the start is refused with a message");
        Check(DailyServices.Hours(host)!.Start == 480, "and the stored hours are unchanged");

        Pick(InRow<ComboBox>(view, "Next week means")!, "Wednesday");
        Check(Until(() => PreferenceEdits.ReadDateWords(host.Find("view_preferences", DatePhrasePreferences.RecordId))?.NextWeek == 4), "Next week means is written to the date-words row");
        Pick(InRow<ComboBox>(view, "Weekend starts")!, "Friday");
        Check(Until(() => PreferenceEdits.ReadDateWords(host.Find("view_preferences", DatePhrasePreferences.RecordId))?.Weekend == 6), "Weekend starts is written to the same row");
        Check(PreferenceEdits.ReadDateWords(host.Find("view_preferences", DatePhrasePreferences.RecordId))?.NextWeek == 4, "changing the weekend keeps next week");
        Close(window);
    }

    static void Reminders()
    {
        var host = Filled();
        var settings = host.Settings;
        var (view, window) = Open(SettingsTab.Reminders);
        var master = InRow<ToggleSwitch>(view, "Task reminders")!;
        master.IsChecked = false; Pump();
        Check(!settings.Bool(AppSettings.RemindersEnabled, true), "the reminders switch is stored in AppSettings");
        master.IsChecked = true; Pump();

        Pick(InRow<ComboBox>(view, "Automatic reminder")!, ReminderAutomatic.Label(15));
        Check(Until(() => ReminderAutomatic.Minutes(ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId)?.Obj("settings")) == 15), "the automatic reminder is written to the synced reminder row");
        Pick(InRow<ComboBox>(view, "Snooze for")!, ReminderSnooze.Label(30));
        Check(Until(() => ReminderSnooze.Minutes(ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId)?.Obj("settings")) == 30), "the snooze delay is written to the same row");
        Check(ReminderAutomatic.Minutes(ReminderSnooze.RowFor(host.Rows(ReminderSnooze.Table), host.UserId)?.Obj("settings")) == 15, "and keeps the automatic reminder");
        Check(!settings.Has("snooze") && !settings.Has("automaticReminder"), "neither is in AppSettings");

        // A new task with a time gets the automatic reminder.
        var made = Wait(TaskActions.Current.AddAsync("Dentist", new JsonObject { ["due_date"] = Day(host, 1), ["due_time"] = "10:00" }));
        Pump();
        var dentist = Task(host, "Dentist");
        Check(dentist is not null && dentist.ToJsonString().Contains("reminder"), "a task given a time gets the automatic reminder");
        Close(window);
    }

    static void Appearance()
    {
        var host = Filled();
        var settings = host.Settings;
        var app = Application.Current!;
        var (view, window) = Open(SettingsTab.Appearance);

        Click(ButtonNamed(view, "Dark")!);
        Check(settings.String(AppSettings.Appearance, "") == "dark" && app.RequestedThemeVariant == ThemeVariant.Dark, "Dark is stored and applied to the app");
        Click(ButtonNamed(view, "Light")!);
        Check(settings.String(AppSettings.Appearance, "") == "light" && app.RequestedThemeVariant == ThemeVariant.Light, "Light is stored and applied");
        Click(ButtonNamed(view, "System")!);
        Check(app.RequestedThemeVariant == ThemeVariant.Default, "System follows the OS");
        Click(ButtonNamed(view, "Light")!);

        Click(ButtonNamed(view, "Compact")!);
        Check(settings.String(AppSettings.Density, "") == "compact", "density is stored");
        var ring = InRow<ToggleSwitch>(view, "Day ring")!;
        ring.IsChecked = false; Pump();
        Check(!settings.Bool(AppSettings.ShowDayRing, true), "the day ring switch is stored");

        var before = app.Resources["Accent"];
        var swatches = All<Button>(view).Where(b => b.Tag is string).ToList();
        Check(swatches.Count >= 8, "eight accent presets are shown (" + swatches.Count + ")");
        var other = swatches.First(b => (string)b.Tag! != "rose");
        Click(other);
        Check(settings.String(AppSettings.Accent, "") == (string)other.Tag! && !Equals(app.Resources["Accent"], before), "choosing an accent stores it and recolours the app");
        Click(swatches.First(b => (string)b.Tag! == "rose"));
        Check(settings.String(AppSettings.Accent, "") == "rose", "the brand accent can be restored");

        var hex = First<TextBox>(view, b => b.PlaceholderText == "#RRGGBB")!;
        Type(hex, "#2F7DE1"); Click(ButtonNamed(view, "Use colour")!);
        Check(settings.String(AppSettings.Accent, "").StartsWith("custom:") && settings.String(AppSettings.SavedAccents, "").Length > 0, "a custom hex colour becomes the accent and is kept in Recent");
        Type(hex, "banana"); Click(ButtonNamed(view, "Use colour")!);
        Check(HasText(view, "Enter a colour like"), "an invalid colour is refused with a hint");
        Close(window);

        settings.Set(AppSettings.Appearance, "light"); settings.Set(AppSettings.Accent, "rose"); AppTheme.Apply(settings);
    }

    static void LocalAccount()
    {
        var host = Filled();
        var (view, window) = Open(SettingsTab.Account);
        Check(HasText(view, "Not signed in") && HasText(view, "only on this PC"), "the local account tab says tasks stay on this PC");
        bool Offers(string label) => All<Button>(view).Any(b => b.IsVisible && string.Equals(FirstText(b).TrimEnd('…', '.'), label, StringComparison.OrdinalIgnoreCase));
        Check(Offers("Sign in to sync") && Offers("Create account"), "it offers to sign in or create an account");
        Check(!HasText(view, "Signed in as"), "and shows no signed-in identity");
        Close(window);
    }

    static void EmptyWorkspace()
    {
        Empty();
        foreach (SettingsTab tab in Enum.GetValues<SettingsTab>())
        {
            SettingsView? view = null;
            if (NoThrow($"{tab} tab constructs with no rows", () => view = new SettingsView(tab)))
            { var w = Show(view!, 700, 760); Pump(); Check(Texts(view!).Any(), $"{tab} has content on an empty workspace"); Close(w); }
        }
    }
}
