using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Taskfold.App.Preview;
using Taskfold.App.Services;
using Taskfold.Core;

namespace Taskfold.App.Views.Detail;

/// <summary>A holiday service that answers from memory (fictional dates), for previews and the self test. It never reaches the network.</summary>
public sealed class FakeHolidayService : IHolidayService
{
    public readonly List<string> Asked = [];
    public bool Offline;

    /// <inheritdoc />
    public Task<byte[]> GetAsync(string address, CancellationToken cancel = default)
    {
        Asked.Add(address);
        if (Offline) throw new HolidayFailure("The holiday service is unavailable.");
        var year = int.Parse(address[(address.LastIndexOf('/') + 1)..]);
        var json = $$"""
            [{"date":"{{year}}-01-01","name":"New Year's Day","countryCode":"DK","nationalHoliday":true,"subdivisionCodes":null,"holidayTypes":["Public"]},
             {"date":"{{year}}-04-17","name":"Maundy Thursday","countryCode":"DK","nationalHoliday":true,"subdivisionCodes":null,"holidayTypes":["Public"]},
             {"date":"{{year}}-06-05","name":"Constitution Day","countryCode":"DK","nationalHoliday":false,"subdivisionCodes":["DK-84"],"holidayTypes":["Public"]},
             {"date":"{{year}}-12-25","name":"Christmas Day","countryCode":"DK","nationalHoliday":true,"subdivisionCodes":null,"holidayTypes":["Public"]}]
            """;
        return Task.FromResult(Encoding.UTF8.GetBytes(json));
    }
}

/// <summary>Preview screens of the holiday review and of a reminder that skips holidays.</summary>
public static class HolidayPreviews
{
    static Window Frame(Control content, double w, double h)
        => new() { Width = w, Height = h, Content = new Border { Background = K.Brush("Surface"), Child = content } };

    public static IEnumerable<(string Name, Func<Window> Make)> Screens()
    {
        yield return ("holiday-review", () =>
        {
            HolidayServices.Service = new FakeHolidayService(); HolidayServices.ResetCache();
            var view = new HolidayReviewView(new HolidayReviewDraft(null, 2026, "DK", "Denmark"), _ => { });
            var window = Frame(view, 540, 900);
            Preview.SelfTests.Qa.Until(() => !view.Loading && view.Draft.Days is not null);
            view.Draft.Reviewed = true;
            return window;
        });
        yield return ("holiday-review-file", () =>
        {
            var view = new HolidayReviewView(new HolidayReviewDraft(null, 2026), _ => { });
            view.Draft.ChooseSourceKind(HolidaySourceKind.File);
            return Frame(view, 540, 760);
        });
        yield return ("reminder-holidays", () =>
        {
            var host = Fixtures.Host(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "taskfold-preview-holidays-" + Environment.ProcessId));
            FeatureRegistry.Register();
            var snapshot = CountryHolidayCalendar.Snapshot(new FakeHolidayService().GetAsync("x/DK/2026").Result, 2026, "DK");
            var policy = CountryHolidayCalendar.Policy(snapshot, "Denmark", ReminderHolidayMode.NextDay, true)!;
            var schedule = ReminderCalendarSchedule.Make("every Monday and Friday", "08:45", Wire.Day(host.Today), host.ZoneId)!;
            var spec = ReminderSpec.Recurring(schedule).SettingHolidayPolicy(policy)!;
            var sheet = new ReminderSheet(ReminderDraft.Editing(spec, host.Zone, DateTimeOffset.Now), host.Zone, _ => Task.FromResult<string?>(null));
            return Frame(sheet, 520, 760);
        });
    }
}
