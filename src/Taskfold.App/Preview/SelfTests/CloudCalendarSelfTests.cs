using System;
using System.Linq;
using Avalonia.Controls;
using Taskfold.App.Preview;
using Taskfold.App.Services;
using Taskfold.App.Views.Settings;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>Google and Outlook calendars in Settings: the "Not set up in this build" state, signing in (all fakes: no browser, no network), the per-calendar toggles and the time-blocks switch.</summary>
internal static class CloudCalendarSelfTests
{
    public static void Run()
    {
        try
        {
            Group("cloud calendars", NotSetUp);
            Group("cloud calendars", SignedIn);
            Group("cloud calendars", TimeBlocks);
        }
        finally { CalendarServices.Stop(); CalendarServices.Clear(); }
    }

    static void NotSetUp()
    {
        var host = Filled();
        var (_, kit) = CloudCalendarPreviews.Install(host, false);
        var section = new CloudCalendarsSection();
        var window = Show(Ui.Page(section), 760, 900);
        Pump(6);
        Check(CloudCalendarsSection.ButtonText(CloudProvider.Google) == "Not set up in this build" && CloudCalendarsSection.ButtonText(CloudProvider.Microsoft) == "Not set up in this build", "without a client id both buttons read \"Not set up in this build\"");
        Check(HasText(section, "not set up in this build") && HasText(section, "README"), "a short explanation points at the README");
        var button = All<Button>(section).FirstOrDefault(b => b.Content as string == "Not set up in this build");
        Check(button is { IsEnabled: false }, "the button is disabled");
        Check(kit.Opened.Count == 0, "nothing opens the browser");
        Check(All<ToggleSwitch>(section).Any(t => !t.IsEnabled && t.IsChecked != true), "time blocks cannot be switched on before signing in");
        Close(window);
    }

    static void SignedIn()
    {
        var host = Filled();
        var (_, kit) = CloudCalendarPreviews.Install(host, true);
        var section = new CloudCalendarsSection();
        var window = Show(Ui.Page(section), 760, 1000);
        Pump(6);
        Check(CloudCalendarsSection.ButtonText(CloudProvider.Google) == "Sign in", "with a client id the button reads Sign in");
        kit.Granted = string.Join(' ', CloudProvider.Google.ReadScopes());
        CloudCalendarServices.ConnectAsync(CloudProvider.Google).GetAwaiter().GetResult();
        Pump(8);
        Check(kit.Opened.Count == 1 && kit.Opened[0].Contains("calendar.readonly") && !kit.Opened[0].Contains("calendar.events"), "the browser opens with read-only scopes");
        Check(CloudCalendarsSection.ButtonText(CloudProvider.Google) == "Sign out" && HasText(section, "alex@example.invalid"), "the account is shown with a Sign out button");
        Check(HasText(section, "Family") && HasText(section, "Holidays in Denmark"), "the calendars are listed with switches");
        var hub = CalendarServices.Hub;
        var today = host.Today;
        Check(hub.PlannerEventsOn(today, host.Zone).Any(e => e.CalendarId == "google:alex@example.invalid"), "events of the default calendar reach the planner");
        CloudCalendarServices.SetSelected(CloudProvider.Google, "alex@example.invalid", false);
        Pump(6);
        Check(!hub.PlannerEventsOn(today, host.Zone).Any(e => e.CalendarId.StartsWith("google:")), "turning a calendar off removes its events");
        Check(host.Settings.String(CloudCalendarSource.SettingsKey, "").Length > 0 && !host.Settings.String(CloudCalendarSource.SettingsKey, "").Contains("preview-refresh"), "only calendar choices are stored in settings, no token");
        CloudCalendarServices.Disconnect(CloudProvider.Google);
        Pump(6);
        Check(CloudCalendarsSection.ButtonText(CloudProvider.Google) == "Sign in" && !HasText(section, "Family"), "signing out forgets the account and its calendars");
        Close(window);
    }

    static void TimeBlocks()
    {
        var host = Filled();
        var (api, kit) = CloudCalendarPreviews.Install(host, true);
        kit.Granted = string.Join(' ', CloudProvider.Google.ReadScopes());
        CloudCalendarServices.ConnectAsync(CloudProvider.Google).GetAwaiter().GetResult();
        var blocks = CloudCalendarServices.Blocks!;
        blocks.Bind("selftest-account");
        var section = new CloudCalendarsSection();
        var window = Show(Ui.Page(section), 760, 1100);
        Pump(6);
        var toggle = All<ToggleSwitch>(section).Last();
        Check(toggle.IsEnabled && toggle.IsChecked != true, "time blocks are off by default and can be switched on once signed in");
        Check(kit.Opened.Count == 1, "no write access has been asked for yet");
        kit.Granted = string.Join(' ', CloudProvider.Google.WriteScopes());
        blocks.EnableAsync("google").GetAwaiter().GetResult();
        Check(kit.Opened.Count == 2 && kit.Opened[1].Contains("calendar.events"), "write access is requested only when it is switched on");
        blocks.ChooseCalendarAsync("google:family").GetAwaiter().GetResult();
        blocks.SyncAsync(host.Rows("tasks").ToList()).GetAwaiter().GetResult();
        Pump(8);
        Check(HasText(section, "Last updated") && HasText(section, "Family"), "the section shows when the calendar was last updated");
        var planned = host.Rows("tasks").Count(t => Planning.Eligible(t) && Row.DurationMinutes(t) is not null && TaskPlanning.Start(t, host.Zone) is not null);
        Check(planned == 0 || api.Marked.Values.SelectMany(x => x).Any(), "planned tasks became events in the chosen calendar");
        Close(window);
    }

}
