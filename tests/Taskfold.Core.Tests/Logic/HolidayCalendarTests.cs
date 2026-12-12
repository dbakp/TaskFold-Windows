using System.Text;
using System.Text.Json.Nodes;

namespace Taskfold.Core.Tests;

/// <summary>The holiday review: calendar files, the country service's responses, policies built from them, and keeping later years loaded. No network.</summary>
public class HolidayCalendarTests
{
    static byte[] Ics(params string[] events)
        => Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nX-WR-CALNAME:Office closed\r\n" + string.Concat(events) + "END:VCALENDAR\r\n");

    static string Event(string uid, string start, string summary = "Day off", string extra = "")
        => $"BEGIN:VEVENT\r\nUID:{uid}\r\nDTSTART;VALUE=DATE:{start}\r\nSUMMARY:{summary}\r\n{extra}END:VEVENT\r\n";

    static HolidayCalendarFile Review(int year, params string[] events) => HolidayCalendarFile.Parse(Ics(events), year);

    static string Dates(HolidayCalendarFile file) => string.Join(",", file.Days.Select(d => d.Date));

    // ---- Calendar files ----

    [Fact]
    public void An_all_day_event_becomes_an_excluded_date_with_its_name()
    {
        var file = Review(2026, Event("a", "20260101", "New Year\\, office closed"));
        Assert.Equal("2026-01-01", Dates(file));
        Assert.Equal("New Year, office closed", file.Days[0].Names[0]);
        Assert.Equal("Office closed", file.Name);
        Assert.Equal(64, file.Digest.Length);
    }

    [Fact]
    public void Events_outside_the_year_are_ignored_and_multi_day_events_are_clipped()
    {
        var file = Review(2026, Event("a", "20251231"), Event("b", "20261230", "Break", "DTEND;VALUE=DATE:20270105\r\n"));
        Assert.Equal("2026-12-30,2026-12-31", Dates(file));
        Assert.Equal("2026-12-30,2026-12-31", Dates(Review(2026, Event("c", "20261230", "Break", "DURATION:P1W\r\n"))));
    }

    [Fact]
    public void A_yearly_rule_expands_into_the_year_and_exdates_and_rdates_apply()
    {
        var rule = Review(2026, Event("a", "20200101", "New Year", "RRULE:FREQ=YEARLY\r\n"));
        Assert.Equal("2026-01-01", Dates(rule));
        var minus = Review(2026, Event("a", "20200101", "New Year", "RRULE:FREQ=YEARLY\r\nEXDATE;VALUE=DATE:20260101\r\nRDATE;VALUE=DATE:20260301\r\n"));
        Assert.Equal("2026-03-01", Dates(minus));
    }

    [Fact]
    public void An_ordinal_weekday_rule_finds_the_right_day()
    {
        // Fourth Thursday of November 2026 is the 26th; last Monday of May 2026 is the 25th.
        Assert.Equal("2026-11-26", Dates(Review(2026, Event("a", "20201126", "Thanksgiving", "RRULE:FREQ=YEARLY;BYMONTH=11;BYDAY=4TH\r\n"))));
        Assert.Equal("2026-05-25", Dates(Review(2026, Event("a", "20200525", "Memorial Day", "RRULE:FREQ=YEARLY;BYMONTH=5;BYDAY=-1MO\r\n"))));
        Assert.Equal("2026-09-01,2026-09-30", Dates(Review(2026, Event("a", "20200901", "Month ends", "RRULE:FREQ=YEARLY;BYMONTH=9;BYMONTHDAY=1,-1\r\n"))));
    }

    [Fact]
    public void A_set_position_rule_and_a_count_are_honoured()
    {
        Assert.Equal("2026-04-30", Dates(Review(2026, Event("a", "20260430", "Last weekday", "RRULE:FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1;COUNT=1\r\n"))));
        Assert.Equal("2026-01-01,2026-01-02", Dates(Review(2026, Event("a", "20260101", "Two days", "RRULE:FREQ=DAILY;COUNT=2\r\n"))));
    }

    [Fact]
    public void A_cancelled_event_is_skipped_and_a_tentative_one_refused()
    {
        Assert.Equal("", Dates(Review(2026, Event("a", "20260101", "Off", "STATUS:CANCELLED\r\n"))));
        Assert.Throws<HolidayFailure>(() => Review(2026, Event("a", "20260101", "Off", "STATUS:TENTATIVE\r\n")));
    }

    [Theory]
    [InlineData("BEGIN:VCALENDAR\r\nVERSION:1.0\r\nEND:VCALENDAR\r\n")]
    [InlineData("not a calendar")]
    [InlineData("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nMETHOD:REQUEST\r\nEND:VCALENDAR\r\n")]
    [InlineData("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VTODO\r\nEND:VTODO\r\nEND:VCALENDAR\r\n")]
    [InlineData("BEGIN:VCALENDAR\r\nVERSION:2.0\r\n")]
    public void A_file_that_is_not_a_published_calendar_is_refused(string text)
        => Assert.Throws<HolidayFailure>(() => HolidayCalendarFile.Parse(Encoding.UTF8.GetBytes(text), 2026));

    [Fact]
    public void Timed_events_overrides_and_repeated_identities_are_refused()
    {
        Assert.Throws<HolidayFailure>(() => Review(2026, "BEGIN:VEVENT\r\nUID:a\r\nDTSTART:20260101T090000Z\r\nEND:VEVENT\r\n"));
        Assert.Throws<HolidayFailure>(() => Review(2026, Event("a", "20260101", "Off", "RECURRENCE-ID;VALUE=DATE:20260101\r\n")));
        Assert.Throws<HolidayFailure>(() => Review(2026, Event("a", "20260101"), Event("a", "20260102")));
        Assert.Throws<HolidayFailure>(() => Review(2026, "BEGIN:VEVENT\r\nDTSTART;VALUE=DATE:20260101\r\nEND:VEVENT\r\n"));
        Assert.Throws<HolidayFailure>(() => Review(2026, Event("a", "20260101", "Off", "RRULE:FREQ=HOURLY\r\n")));
        Assert.Throws<HolidayFailure>(() => Review(2026, Event("a", "20260101", "Off", "DTEND;VALUE=DATE:20270101\r\nDURATION:P1D\r\n")));
    }

    [Fact]
    public void Size_year_and_text_limits_are_enforced()
    {
        Assert.Throws<HolidayFailure>(() => HolidayCalendarFile.Parse(new byte[HolidayCalendarFile.MaximumBytes + 1], 2026));
        Assert.Throws<HolidayFailure>(() => HolidayCalendarFile.Parse(Ics(), 0));
        Assert.Throws<HolidayFailure>(() => HolidayCalendarFile.Parse([0xFF, 0xFE, 0x00], 2026));
        Assert.Throws<HolidayFailure>(() => Review(2026, Event("a", "20260101", "Bad\\xescape")));
    }

    [Fact]
    public void Folded_lines_are_joined_and_a_byte_order_mark_is_ignored()
    {
        var folded = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nBEGIN:VEVENT\r\nUID:a\r\nDTSTART;VALUE=DATE:20260101\r\nSUMMARY:Very long\r\n  name\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(folded)).ToArray();
        Assert.Equal("Very long name", HolidayCalendarFile.Parse(bytes, 2026).Days[0].Names[0]);
    }

    [Fact]
    public void A_reviewed_file_makes_a_policy_with_its_choices()
    {
        var file = Review(2026, Event("a", "20260101", "New Year"), Event("b", "20261225", "Christmas"));
        var policy = file.Policy("Office closed", "Workshop", ReminderHolidayMode.NextDay, true)!;
        Assert.Equal(2026, policy.FirstYear);
        Assert.Equal(["2026-01-01", "2026-12-25"], policy.Dates);
        Assert.Equal(ReminderHolidayMode.NextDay, policy.Mode);
        Assert.True(policy.AvoidWeekends);
        Assert.Null(policy.Origin);
        Assert.Equal(file.Digest, policy.Digest);
        Assert.Null(file.Policy("  ", "Workshop", ReminderHolidayMode.Skip, false));
    }

    // ---- Country calendars ----

    const string Denmark = """
        [{"date":"2026-01-01","name":"New Year's Day","countryCode":"DK","nationalHoliday":true,"subdivisionCodes":null,"holidayTypes":["Public"]},
         {"date":"2026-06-05","name":"Constitution Day","countryCode":"DK","nationalHoliday":false,"subdivisionCodes":["DK-84"],"holidayTypes":["Public"]},
         {"date":"2026-05-01","name":"Workers' Day","countryCode":"DK","nationalHoliday":true,"subdivisionCodes":null,"holidayTypes":["Observance"]}]
        """;

    static CountryHolidaySnapshot DK(int year = 2026) => CountryHolidayCalendar.Snapshot(Encoding.UTF8.GetBytes(Denmark.Replace("2026", year.ToString())), year, "DK");

    [Fact]
    public void A_country_response_keeps_public_holidays_and_regions()
    {
        var snapshot = DK();
        Assert.Equal(["DK-84"], snapshot.Subdivisions);
        Assert.Equal(["2026-01-01"], snapshot.Days(null).Select(d => d.Date));
        Assert.Equal(["2026-01-01", "2026-06-05"], snapshot.Days("DK-84").Select(d => d.Date));
        Assert.Equal(["New Year's Day"], snapshot.Days(null)[0].Names);
    }

    [Fact]
    public void A_country_response_that_does_not_match_the_request_is_refused()
    {
        var bytes = Encoding.UTF8.GetBytes(Denmark);
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Snapshot(bytes, 2027, "DK"));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Snapshot(bytes, 2026, "SE"));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Snapshot(bytes, 2026, "dk"));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Snapshot(Encoding.UTF8.GetBytes("{}"), 2026, "DK"));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Snapshot(Encoding.UTF8.GetBytes("""[{"date":"2026-01-01","name":"X","countryCode":"DK","nationalHoliday":false,"subdivisionCodes":null,"holidayTypes":["Public"]}]"""), 2026, "DK"));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Snapshot(Encoding.UTF8.GetBytes("""[{"date":"2026-01-01","name":"X","countryCode":"DK","nationalHoliday":true,"subdivisionCodes":null,"holidayTypes":["Strange"]}]"""), 2026, "DK"));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Snapshot(Encoding.UTF8.GetBytes("not json"), 2026, "DK"));
    }

    [Fact]
    public void The_country_list_is_read_sorted_and_checked()
    {
        var list = CountryHolidayCalendar.Countries(Encoding.UTF8.GetBytes("""[{"countryCode":"SE","name":"Sweden"},{"countryCode":"DK","name":"Denmark"}]"""));
        Assert.Equal(["Denmark", "Sweden"], list.Select(c => c.Name));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Countries(Encoding.UTF8.GetBytes("[]")));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Countries(Encoding.UTF8.GetBytes("""[{"countryCode":"DK","name":"A"},{"countryCode":"DK","name":"B"}]""")));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Countries(Encoding.UTF8.GetBytes("""[{"countryCode":"dk","name":"A"}]""")));
    }

    [Fact]
    public void Addresses_carry_only_the_country_and_year()
    {
        Assert.Equal("https://nagerholidays.com/api/v4/Holidays/DK/2026", CountryHolidayCalendar.Address("DK", 2026));
        Assert.Equal("https://nagerholidays.com/api/v4/Countries/Available", CountryHolidayCalendar.Address());
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Address("../x", 2026));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Address("DK", null));
        Assert.Throws<HolidayFailure>(() => CountryHolidayCalendar.Address("DK", 0));
    }

    [Fact]
    public void A_country_policy_is_nationwide_with_an_origin()
    {
        var policy = CountryHolidayCalendar.Policy(DK(), "Denmark")!;
        Assert.Equal("Denmark · Nationwide", policy.Region);
        Assert.Equal("Denmark", policy.PlaceName);
        Assert.Equal("Nager.Holidays", policy.Source);
        Assert.Equal(new CountryHolidayOrigin[] { policy.Origin! }, new[] { CountryHolidayOrigin.FromRaw(new JsonObject { ["provider"] = "nager-v4", ["country"] = "DK" })! });
        Assert.Equal(["2026-01-01"], policy.Dates);
        Assert.Equal("DK", CountryHolidayCalendar.Policy(DK(), " ")!.Region[..2]);
        var moved = CountryHolidayCalendar.Policy(DK(), "Denmark", ReminderHolidayMode.NextDay, true)!;
        Assert.Equal(ReminderHolidayMode.NextDay, moved.Mode);
        Assert.True(moved.AvoidWeekends);
    }

    // ---- Services, cache, loading ----

    sealed class Fake : IHolidayService
    {
        public readonly List<string> Asked = [];
        public bool Offline;
        public Task<byte[]> GetAsync(string address, CancellationToken cancel = default)
        {
            Asked.Add(address);
            if (Offline) throw new HolidayFailure("offline");
            var year = int.Parse(address[(address.LastIndexOf('/') + 1)..]);
            return Task.FromResult(Encoding.UTF8.GetBytes(Denmark.Replace("2026", year.ToString())));
        }
    }

    [Fact]
    public async Task The_service_is_asked_through_the_interface()
    {
        var fake = new Fake();
        var snapshot = await HolidayFetching.SnapshotAsync(fake, "DK", 2027);
        Assert.Equal(2027, snapshot.Year);
        Assert.Equal(["https://nagerholidays.com/api/v4/Holidays/DK/2027"], fake.Asked);
    }

    [Fact]
    public async Task The_cache_asks_once_and_waits_after_a_failure()
    {
        var cache = new HolidaySnapshotCache(TimeSpan.FromMinutes(5));
        var fake = new Fake();
        var now = new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);
        Task<CountryHolidaySnapshot> Load(string c, int y) => HolidayFetching.SnapshotAsync(fake, c, y);
        await cache.SnapshotAsync("DK", 2026, Load, now);
        await cache.SnapshotAsync("DK", 2026, Load, now.AddMinutes(1));
        Assert.Single(fake.Asked);

        fake.Offline = true;
        await Assert.ThrowsAsync<HolidayFailure>(() => cache.SnapshotAsync("DK", 2027, Load, now));
        Assert.Equal(2, fake.Asked.Count);
        await Assert.ThrowsAsync<HolidayFailure>(() => cache.SnapshotAsync("DK", 2027, Load, now.AddMinutes(1)));
        Assert.Equal(2, fake.Asked.Count); // waited
        fake.Offline = false;
        cache.ForgetFailures();
        Assert.Equal(2027, (await cache.SnapshotAsync("DK", 2027, Load, now.AddMinutes(2))).Year);
    }

    static (ReminderHolidaySchedule Schedule, JsonObject Task) CountryReminder()
    {
        var policy = CountryHolidayCalendar.Policy(DK(), "Denmark")!;
        var spec = ReminderSpec.Recurring(ReminderCalendarSchedule.Make("every day", "09:00", "2026-01-01", "Europe/Copenhagen")!).SettingHolidayPolicy(policy)!;
        var task = new JsonObject { ["id"] = "90000000-0000-4000-8000-000000000002", ["title"] = "Water the plants", ["reminder_specs"] = new JsonArray(spec.Raw.DeepClone()) };
        return (spec.HolidaySchedule!, task);
    }

    [Fact]
    public async Task A_country_policy_loads_the_years_a_reminder_reaches()
    {
        var (schedule, _) = CountryReminder();
        var now = RT.At("2026-06-01T12:00:00Z");
        Assert.Equal([2027], HolidayYearCoverage.Missing(schedule, now));
        var fake = new Fake();
        var (policy, failed) = await HolidayYearLoading.LoadingAsync(schedule, now, (c, y) => HolidayFetching.SnapshotAsync(fake, c, y));
        Assert.Empty(failed);
        Assert.Equal([2026, 2027], policy!.CoveredYears);
        Assert.Equal(["2027-01-01"], policy.LaterYears[0].Dates);
    }

    [Fact]
    public async Task A_year_that_fails_to_load_is_reported_and_nothing_changes()
    {
        var (schedule, _) = CountryReminder();
        var fake = new Fake { Offline = true };
        var (policy, failed) = await HolidayYearLoading.LoadingAsync(schedule, RT.At("2026-06-01T12:00:00Z"), (c, y) => HolidayFetching.SnapshotAsync(fake, c, y));
        Assert.Null(policy);
        Assert.Equal([2027], failed);
    }

    [Fact]
    public async Task Refreshing_a_task_rewrites_only_its_country_policy_rows()
    {
        var (_, task) = CountryReminder();
        var now = RT.At("2026-06-01T12:00:00Z");
        Assert.True(HolidayYearCoverage.NeedsRefresh(task, now));
        var fake = new Fake();
        var (updated, failed) = await HolidayYearLoading.RefreshingAsync(task, now, (c, y) => HolidayFetching.SnapshotAsync(fake, c, y));
        Assert.Empty(failed);
        Assert.NotNull(updated);
        Assert.False(HolidayYearCoverage.NeedsRefresh(updated!, now));
        Assert.Equal("Water the plants", updated!["title"]!.GetValue<string>());
        var again = await HolidayYearLoading.RefreshingAsync(updated, now, (c, y) => HolidayFetching.SnapshotAsync(fake, c, y));
        Assert.Null(again.Task);
    }

    [Fact]
    public async Task The_default_policy_takes_the_chosen_year_and_extends_to_the_later_years()
    {
        var fake = new Fake();
        var schedule = ReminderCalendarSchedule.Make("every day", "09:00", "2026-01-01", "Europe/Copenhagen")!;
        var policy = await HolidayDefaults.PolicyAsync("DK", "Denmark", 2026, ReminderHolidayMode.NextDay, true, (c, y) => HolidayFetching.SnapshotAsync(fake, c, y), schedule, RT.At("2026-06-01T12:00:00Z"));
        Assert.Equal(ReminderHolidayMode.NextDay, policy.Mode);
        Assert.Equal([2026, 2027], policy.CoveredYears);
        var plain = await HolidayDefaults.PolicyAsync("DK", "Denmark", 2026, ReminderHolidayMode.Skip, false, (c, y) => HolidayFetching.SnapshotAsync(fake, c, y));
        Assert.Equal([2026], plain.CoveredYears);
    }

    [Fact]
    public void Defaults_read_and_write_the_mode_and_list_countries_by_name()
    {
        Assert.Equal(ReminderHolidayMode.NextDay, HolidayDefaults.Mode("next-day"));
        Assert.Equal(ReminderHolidayMode.Skip, HolidayDefaults.Mode(null));
        Assert.Equal("next-day", HolidayDefaults.Key(ReminderHolidayMode.NextDay));
        var regions = HolidayDefaults.Regions([("SE", "Sweden"), ("DK", "Denmark"), ("xx", "Bad"), ("DK", "Danmark"), ("NO", " ")]);
        Assert.Equal(["Denmark", "Sweden"], regions.Select(r => r.Name));
    }
}
