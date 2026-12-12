using System;
using System.Linq;
using System.Text;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Taskfold.App.Services;
using Taskfold.App.Views.Detail;
using Taskfold.Core;
using static Taskfold.App.Preview.SelfTests.Qa;

namespace Taskfold.App.Preview.SelfTests;

/// <summary>The holiday review and the reminder's Skip holidays control, against an in-memory service (no network).</summary>
internal static class HolidayTests
{
    public static void Run() => Group("holidays", Review);

    static void Review()
    {
        var fake = new FakeHolidayService();
        HolidayServices.Service = fake; HolidayServices.ResetCache();
        ReminderHolidayPolicy? applied = null; var calls = 0;
        var view = new HolidayReviewView(new HolidayReviewDraft(null, 2026, "DK", "Denmark"), p => { applied = p; calls++; });
        var window = new Window { Width = 540, Height = 900, Content = view };
        window.Show(); Pump();
        Check(Until(() => !view.Loading && view.Draft.Days is not null), "a new review loads the default country's dates");
        Check(fake.Asked.Count == 1 && fake.Asked[0].EndsWith("/Holidays/DK/2026"), "only the country and year are asked for");
        Check(view.Draft.Days!.Count == 3, "nationwide holidays are listed");
        Check(!view.CanApply, "Apply waits for the coverage review");
        view.Draft.Reviewed = true; Pump();
        Check(view.Draft.CanApply, "the draft can apply once reviewed");

        fake.Offline = true;
        _ = view.FetchCountryAsync();
        Check(Until(() => view.CurrentMessage is not null), "a failed fetch says so");
        Check(view.Draft.Days is null && !view.CanApply, "a failed fetch leaves nothing to apply");
        fake.Offline = false;

        _ = view.FetchCountryAsync();
        Check(Until(() => view.Draft.Days is not null && !view.Loading), "refreshing loads the dates again");
        Check(view.CurrentMessage is null, "the message clears when loading works");
        Close(window);

        // Switching to a file: a calendar imported through the picker hook.
        var ics = Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nX-WR-CALNAME:Office\r\nBEGIN:VEVENT\r\nUID:a\r\nDTSTART;VALUE=DATE:20260302\r\nSUMMARY:Closed\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
        var file = new HolidayReviewView(new HolidayReviewDraft(null, 2026), p => { applied = p; calls++; }, () => System.Threading.Tasks.Task.FromResult<byte[]?>(ics));
        file.Draft.ChooseSourceKind(HolidaySourceKind.File);
        var fw = new Window { Width = 540, Height = 900, Content = file };
        fw.Show(); Pump();
        _ = file.ImportAsync();
        Check(Until(() => file.Draft.Imported is not null), "a calendar file is read");
        Check(file.Draft.Source == "Office", "the file's name becomes the calendar name");
        file.Draft.Region = "Workshop"; file.Draft.Reviewed = true; Pump();
        Check(file.Draft.CanApply && file.Draft.Proposal!.Origin is null, "a file policy has no country origin");
        Close(fw);
    }
}
