using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Preview;

/// <summary>
/// An offline stand-in for the network: answers subscription addresses from invented iCalendar text (or fails on request), so
/// previews and self tests run the real parser, expander and source without ever making a request. The addresses are invented
/// and use the reserved <c>.invalid</c> domain.
/// </summary>
internal sealed class PreviewFeeds : IIcsFetcher
{
    public const string WorkAddress = "https://calendar.example.invalid/feeds/work-0001.ics";
    public const string FamilyAddress = "https://calendar.example.invalid/feeds/family-0002.ics";

    readonly Dictionary<string, string> _feeds = new();
    public HashSet<string> Failing { get; } = new();
    public List<string?> SeenValidators { get; } = new();
    public int Requests { get; private set; }

    public PreviewFeeds(AppHost host)
    {
        _feeds[WorkAddress] = Work(host.Today, host.Zone);
        _feeds[FamilyAddress] = Family(host.Today, host.Zone);
    }

    public void Set(string address, string ics) => _feeds[address] = ics;

    public Task<IcsFetchResult> FetchAsync(CalendarSubscription subscription, string? etag, string? lastModified, CancellationToken cancel)
    {
        Requests++;
        SeenValidators.Add(etag);
        if (Failing.Contains(subscription.Location) || !_feeds.TryGetValue(subscription.Location, out var text))
            return Task.FromResult(new IcsFetchResult(IcsFetchOutcome.Failed, Problem: "The calendar could not be reached."));
        return Task.FromResult(new IcsFetchResult(IcsFetchOutcome.Updated, text, "\"fixture-1\""));
    }

    static string Stamp(DateOnly day, int hour, int minute, TimeZoneInfo zone) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + $"T{hour:00}{minute:00}00";

    static string Event(string uid, string title, DateOnly day, int h1, int m1, int h2, int m2, TimeZoneInfo zone, string extra = "")
        => $"BEGIN:VEVENT\r\nUID:{uid}@fixture.invalid\r\nSUMMARY:{title}\r\nDTSTART;TZID={zone.Id}:{Stamp(day, h1, m1, zone)}\r\nDTEND;TZID={zone.Id}:{Stamp(day, h2, m2, zone)}\r\n{extra}END:VEVENT\r\n";

    /// <summary>The invented "Work" calendar around <paramref name="today"/>.</summary>
    public static string Work(DateOnly today, TimeZoneInfo zone)
    {
        var s = new StringBuilder("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Fixture//Work//EN\r\nX-WR-CALNAME:Work\r\n");
        s.Append(Event("standup", "Daily stand-up", today.AddDays(-7), 8, 0, 8, 15, zone, "RRULE:FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR\r\n"));
        s.Append(Event("planning", "Planning sync", today, 9, 30, 10, 30, zone));
        s.Append(Event("review", "Design review", today, 10, 0, 11, 0, zone));
        s.Append(Event("lunch", "Team lunch", today, 12, 30, 13, 30, zone));
        s.Append(Event("dentist", "Dentist", today, 17, 0, 17, 45, zone, "CLASS:PRIVATE\r\n"));
        s.Append(Event("focus", "Focus time (marked free)", today, 15, 0, 16, 0, zone, "TRANSP:TRANSPARENT\r\n"));
        s.Append(Event("quarterly", "Quarterly review prep", today.AddDays(1), 13, 30, 15, 0, zone));
        s.Append(Event("offsite", "Roadmap offsite", today.AddDays(3), 9, 0, 16, 0, zone));
        s.Append("END:VCALENDAR\r\n");
        return s.ToString();
    }

    /// <summary>The invented "Family" calendar around <paramref name="today"/>.</summary>
    public static string Family(DateOnly today, TimeZoneInfo zone)
    {
        var s = new StringBuilder("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Fixture//Family//EN\r\nX-WR-CALNAME:Family\r\n");
        s.Append($"BEGIN:VEVENT\r\nUID:birthday@fixture.invalid\r\nSUMMARY:Mira's birthday\r\nDTSTART;VALUE=DATE:{today.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)}\r\nDTEND;VALUE=DATE:{today.AddDays(1).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)}\r\nTRANSP:OPAQUE\r\nEND:VEVENT\r\n");
        s.Append(Event("choir", "Choir rehearsal", today.AddDays(1), 18, 30, 20, 0, zone));
        s.Append(Event("pickup", "School pick-up", today, 15, 30, 16, 15, zone));
        s.Append("END:VCALENDAR\r\n");
        return s.ToString();
    }
}

/// <summary>Preview screens and fixtures for calendar events and the multi-day card columns (offline: invented feeds, no network).</summary>
internal static class CalendarPreviews
{
    /// <summary>
    /// Installs the real subscription source on <paramref name="host"/> with two invented subscriptions, reads them through the real
    /// parser, and returns the fake network. <paramref name="showTitles"/> false leaves every event reading Busy.
    /// </summary>
    public static PreviewFeeds Install(AppHost host, bool showTitles = true, bool failFamilyAfterSuccess = false)
    {
        var feeds = new PreviewFeeds(host);
        var subs = new List<CalendarSubscription>
        {
            new("cal-work", "Work", PreviewFeeds.WorkAddress, "#3B82F6"),
            new("cal-family", "Family", PreviewFeeds.FamilyAddress, "#10B981"),
        };
        host.Settings.Set(CalendarSubscriptions.SettingsKey, CalendarSubscriptions.ToJson(subs));
        var clock = DateTimeOffset.Now.AddHours(failFamilyAfterSuccess ? -3 : 0);
        CalendarServices.Clock = () => clock;
        CalendarServices.Initialize(host, feeds, null);
        CalendarServices.Ics!.RefreshAsync().GetAwaiter().GetResult();
        if (failFamilyAfterSuccess)
        {
            clock = DateTimeOffset.Now;
            feeds.Failing.Add(PreviewFeeds.FamilyAddress);
            CalendarServices.Ics.RefreshAsync().GetAwaiter().GetResult();
        }
        CalendarServices.SetShowTitles(showTitles);
        return feeds;
    }

    static string Dir(string name) => System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-" + name + Environment.ProcessId);

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        Func<Window> Calendar(string mode, bool showTitles = true) => () =>
        {
            var host = Fixtures.Host(Dir("cal-" + mode));
            Fixtures.AddPlanning(host);
            Views.Calendar.CalendarSection.Reset();
            host.Settings.Set(AppSettings.Section, "calendar");
            host.Settings.Set(AppSettings.CalendarMode, mode);
            FeatureRegistry.Register();
            Install(host, showTitles);
            return new MainWindow();
        };
        yield return ("calendar-day-events", Calendar("day"));
        yield return ("calendar-day-events-busy", Calendar("day", showTitles: false));
        yield return ("calendar-5day", Calendar("5day"));

        yield return ("settings-calendars", () =>
        {
            var host = Fixtures.Host(Dir("settings-cal"));
            FeatureRegistry.Register();
            Install(host, true, failFamilyAfterSuccess: true);
            var frame = new Border { Child = new Views.Settings.SettingsView(Views.Settings.SettingsTab.Calendars) };
            frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("Ground"));
            return new Window { Width = 960, Height = 760, Content = frame };
        });

        yield return ("today-events", () =>
        {
            var host = Fixtures.DailyHost(Dir("today-cal"));
            host.Settings.Set(AppSettings.Section, "today");
            FeatureRegistry.Register();
            Install(host);
            return new MainWindow();
        });

        yield return ("plan-day-events", () =>
        {
            var host = Fixtures.Host(Dir("plan-cal"));
            Fixtures.AddRitualData(host);
            FeatureRegistry.Register();
            Install(host);
            var zone = host.Zone;
            Views.Rituals.RitualData.Clock = () => new DateTimeOffset(host.Today.ToDateTime(new TimeOnly(8, 0)), zone.GetUtcOffset(host.Today.ToDateTime(new TimeOnly(8, 0))));
            var frame = new Border { Child = new Views.Rituals.PlanDayView(start: DayPlanStep.TimeBlock) };
            frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("Ground"));
            return new Window { Width = 880, Height = 680, Content = frame };
        });
    }
}
