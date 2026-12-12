using System.Text;

namespace Taskfold.Core.Tests;

public class HolidayReviewDraftTests
{
    const string Denmark = """
        [{"date":"2026-01-01","name":"New Year's Day","countryCode":"DK","nationalHoliday":true,"subdivisionCodes":null,"holidayTypes":["Public"]},
         {"date":"2026-06-05","name":"Constitution Day","countryCode":"DK","nationalHoliday":false,"subdivisionCodes":["DK-84"],"holidayTypes":["Public"]}]
        """;

    static CountryHolidaySnapshot Snapshot(int year = 2026) => CountryHolidayCalendar.Snapshot(Encoding.UTF8.GetBytes(Denmark.Replace("2026", year.ToString())), year, "DK");

    static HolidayCalendarFile File(int year = 2026)
        => HolidayCalendarFile.Parse(Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nX-WR-CALNAME:Office\r\nBEGIN:VEVENT\r\nUID:a\r\nDTSTART;VALUE=DATE:" + year + "0301\r\nSUMMARY:Closed\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n"), year);

    [Fact]
    public void A_new_review_starts_from_the_device_defaults_and_has_nothing_to_apply()
    {
        var draft = new HolidayReviewDraft(null, 2026, "DK", "Denmark", ReminderHolidayMode.NextDay, true);
        Assert.Equal(HolidaySourceKind.Country, draft.SourceKind);
        Assert.Equal("DK", draft.Country);
        Assert.Equal(ReminderHolidayMode.NextDay, draft.Mode);
        Assert.True(draft.AvoidWeekends);
        Assert.Equal(2026, draft.Year);
        Assert.Null(draft.Days);
        Assert.Null(draft.Proposal);
        Assert.False(draft.CanApply);
    }

    [Fact]
    public void A_loaded_country_calendar_must_be_reviewed_before_it_can_apply()
    {
        var draft = new HolidayReviewDraft(null, 2026, "DK", "Denmark");
        draft.ApplyCountryCalendar(Snapshot());
        Assert.Equal(["2026-01-01"], draft.Days!.Select(d => d.Date));
        Assert.Equal("Nager.Holidays", draft.Source);
        Assert.Equal("Denmark · Nationwide", draft.Region);
        Assert.NotNull(draft.Proposal);
        Assert.False(draft.CanApply);
        draft.Reviewed = true;
        Assert.True(draft.CanApply);
        Assert.Equal("DK", draft.Proposal!.Origin!.Country);
    }

    [Fact]
    public void Choosing_a_region_adds_its_holidays_and_asks_for_a_new_review()
    {
        var draft = new HolidayReviewDraft(null, 2026, "DK", "Denmark");
        draft.ApplyCountryCalendar(Snapshot());
        draft.Reviewed = true;
        draft.ChooseSubdivision("DK-84");
        Assert.False(draft.Reviewed);
        Assert.Equal(["2026-01-01", "2026-06-05"], draft.Days!.Select(d => d.Date));
        Assert.Equal("Denmark · DK-84", draft.Region);
        Assert.Equal("DK-84", draft.Proposal!.Origin!.Subdivision);
    }

    [Fact]
    public void A_region_the_new_calendar_does_not_have_is_dropped()
    {
        var draft = new HolidayReviewDraft(null, 2026, "DK", "Denmark");
        draft.ApplyCountryCalendar(Snapshot());
        draft.ChooseSubdivision("DK-84");
        draft.ApplyCountryCalendar(CountryHolidayCalendar.Snapshot(Encoding.UTF8.GetBytes("""[{"date":"2026-01-01","name":"X","countryCode":"DK","nationalHoliday":true,"subdivisionCodes":null,"holidayTypes":["Public"]}]"""), 2026, "DK"));
        Assert.Equal("", draft.Subdivision);
    }

    [Fact]
    public void Changing_the_year_or_country_drops_what_was_loaded()
    {
        var draft = new HolidayReviewDraft(null, 2026, "DK", "Denmark");
        draft.ApplyCountryCalendar(Snapshot());
        draft.Reviewed = true;
        draft.ChooseYear("2027");
        Assert.Null(draft.Days);
        Assert.False(draft.Reviewed);
        draft.ChooseYear("2026");
        Assert.Null(draft.Days); // the earlier response is not trusted for a new request

        draft.ApplyCountryCalendar(Snapshot());
        draft.ChooseCountry("SE", "Sweden");
        Assert.Null(draft.CountryCalendar);
        Assert.Null(draft.Days);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("10000")]
    [InlineData("20x6")]
    [InlineData("-5")]
    public void A_bad_year_has_nothing_to_review(string year)
    {
        var draft = new HolidayReviewDraft(null, 2026, "DK", "Denmark");
        draft.ChooseYear(year);
        Assert.Null(draft.Year);
        Assert.Null(draft.Days);
    }

    [Fact]
    public void An_existing_policy_shows_its_saved_dates_until_the_source_changes()
    {
        var saved = CountryHolidayCalendar.Policy(Snapshot(), "Denmark", ReminderHolidayMode.NextDay, true)!;
        var draft = new HolidayReviewDraft(saved, 2026);
        Assert.Equal(HolidaySourceKind.Country, draft.SourceKind);
        Assert.Equal("DK", draft.Country);
        Assert.Equal("Denmark", draft.CountryName);
        Assert.Equal(["2026-01-01"], draft.Days!.Select(d => d.Date));
        Assert.Empty(draft.Days![0].Names);
        Assert.Equal(saved.Digest, draft.Proposal!.Digest);
        Assert.Equal(ReminderHolidayMode.NextDay, draft.Mode);
        draft.Mode = ReminderHolidayMode.Skip;
        draft.Reviewed = true;
        Assert.Equal(ReminderHolidayMode.Skip, draft.Proposal!.Mode);

        draft.ChooseYear("2027");
        Assert.Null(draft.Days);
    }

    [Fact]
    public void A_calendar_file_policy_reviews_as_a_file_and_takes_the_files_name()
    {
        var saved = File().Policy("Office", "Workshop", ReminderHolidayMode.Skip, false)!;
        var draft = new HolidayReviewDraft(saved, 2026);
        Assert.Equal(HolidaySourceKind.File, draft.SourceKind);
        Assert.Equal("", draft.Country);

        draft.ChooseSourceKind(HolidaySourceKind.Country);
        Assert.Equal(HolidaySourceKind.Country, draft.SourceKind);
        draft.ChooseSourceKind(HolidaySourceKind.File);
        Assert.Null(draft.Days);

        draft.Source = "";
        draft.ApplyFile(File(), "");
        Assert.Equal("Office", draft.Source);
        Assert.Equal(["2026-03-01"], draft.Days!.Select(d => d.Date));
        Assert.Null(draft.Proposal!.Origin);
        Assert.False(draft.CanApply);
        draft.Region = "Workshop";
        draft.Reviewed = true;
        Assert.True(draft.CanApply);

        draft.Source = "My own name";
        draft.ApplyFile(File(), "Different");
        Assert.Equal("My own name", draft.Source);
    }

    [Fact]
    public void A_file_policy_needs_a_name_and_region()
    {
        var draft = new HolidayReviewDraft(null, 2026);
        draft.ChooseSourceKind(HolidaySourceKind.File);
        draft.ApplyFile(File(), "");
        draft.Region = "";
        draft.Reviewed = true;
        Assert.Null(draft.Proposal);
        Assert.False(draft.CanApply);
    }
}
